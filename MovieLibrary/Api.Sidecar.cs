using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace MovieLibrary;

// ── sidecar 刮削后端（amane scrape-only 薄封装，见仓库 sidecar/ 目录）──────────
// 与 Amane 后端并存的可选路径：本分支（v3）默认后端即 sidecar；显式设置 scrape_backend=amane 可切回；
// sidecar 不可达时自动回落 Amane 路径（降级）。不读 token、不拉起 amane exe，图片走 /v1/image 代理。
public static partial class Api
{
    private const string ScrapeBackendKey = "scrape_backend";
    private const string SidecarBaseKey = "sidecar_base";
    private const string SidecarDefaultBase = "http://127.0.0.1:18999";

    // 全局 200s 只当硬顶（/api/compare 在 Api.cs 自设 150s、site-config/test 实刮一部最长约 90s，
    // 全局收紧到 90s 会把这些合法慢调用一刀切截断）。队列刮削的快失败走 SidecarLookupAsync
    // 内 per-request 90s CTS：sidecar 内部单站上限才 25s、HTTP 20s，正常单片几秒到几十秒，
    // 90s 不回来基本就是卡死，早点归类 timeout 交给自动重试（Api.Scrape.cs ScheduleAutoRetry）
    private const int ScrapeRequestTimeoutSec = 90;
    private static readonly HttpClient SidecarHttp = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(200)
    };

    private static string BackendOf(Db db)
    {
        var v = db.GetSetting(ScrapeBackendKey, "").Trim().ToLowerInvariant();
        if (v is "sidecar" or "amane") return v;
        var env = (Environment.GetEnvironmentVariable("ML_SCRAPE_BACKEND") ?? "").Trim().ToLowerInvariant();
        return env is "sidecar" or "amane" ? env : "sidecar";
    }

    private static string SidecarBase(Db db) =>
        NormalizeBase(db.GetSetting(SidecarBaseKey, "")) is { Length: > 0 } b ? b : SidecarDefaultBase;

    // 请求级内容类型白名单：'' = 不覆盖（sidecar 按番号原生推断）；非法取值同样归 ''，绝不透传脏参数
    internal static string NormalizeContentType(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v is "censored" or "uncensored" or "chinese" or "western" or "fc2" or "amateur" or "hentai" ? v : "";
    }

    // 显式覆盖（单条刮削选择）优先于全局批量覆盖（settings scrape_content_type），两者皆空则走推断
    internal static string ContentTypeOrGlobal(Db db, string? contentType) =>
        NormalizeContentType(contentType) is { Length: > 0 } c ? c : NormalizeContentType(db.GetSetting("scrape_content_type", ""));

    // /v1/metadata 请求 URL：类型只在合法时拼入，避免 sidecar 吃非法值记 warning
    internal static string BuildMetadataUrl(string sidecarBase, string code, string? contentType, string? fieldPriority = null) =>
        $"{sidecarBase}/v1/metadata?code={Uri.EscapeDataString(code)}" +
        (NormalizeContentType(contentType) is { Length: > 0 } ct ? "&content_type=" + ct : "") +
        (NormFieldPriorityJson(fieldPriority) is { Length: > 0 } fp ? "&field_priority=" + Uri.EscapeDataString(fp) : "");

    internal const string FieldPriorityKey = "field_priority";

    // 字段级源优先级 JSON 规范化：{"release":["dmm","official"],...} → 紧凑 JSON。
    // 空/{} → ""（不拼参数，走 sidecar 默认 FIELD_PREFER）；非法 → null（调用方拒绝保存）。
    // 站点/字段名只做形状与小写收敛，不校验是否存在——sidecar 对未知名自行忽略，路由变更不用跟着改白名单。
    internal static string? NormFieldPriorityJson(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return "";
        if (s.Length > 4096) return null;
        try
        {
            using var doc = JsonDocument.Parse(s);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var outObj = new Dictionary<string, string[]>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var field = p.Name.Trim().ToLowerInvariant();
                if (field.Length is 0 or > 32 || p.Value.ValueKind != JsonValueKind.Array) return null;
                var sites = new List<string>();
                foreach (var e in p.Value.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.String) return null;
                    var site = (e.GetString() ?? "").Trim().ToLowerInvariant();
                    if (site.Length is 0 or > 32) return null;
                    if (!sites.Contains(site)) sites.Add(site);
                }
                if (sites.Count is 0 or > 12) return null;
                outObj[field] = [.. sites];
            }
            if (outObj.Count == 0) return "";
            if (outObj.Count > 20) return null;
            return JsonSerializer.Serialize(outObj);
        }
        catch { return null; }
    }

    // 健康结果缓存 10s，避免队列 worker 每单都探测
    private static DateTime _sidecarCheckedAt = DateTime.MinValue;
    private static bool _sidecarHealthy;
    private static DateTime _sidecarFallbackLoggedAt = DateTime.MinValue;

    private static async Task<bool> SidecarHealthyAsync(Db db)
    {
        if (DateTime.UtcNow - _sidecarCheckedAt < TimeSpan.FromSeconds(10)) return _sidecarHealthy;
        _sidecarHealthy = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var resp = await SidecarHttp.GetAsync(SidecarBase(db) + "/v1/health", cts.Token);
            _sidecarHealthy = resp.IsSuccessStatusCode;
        }
        catch { }
        _sidecarCheckedAt = DateTime.UtcNow;
        return _sidecarHealthy;
    }

    // 配置为 sidecar 但服务不可达时：先尝试按插件方式拉起（EnsureSidecarRunningAsync，见 Api.Plugin.cs），
    // 拉不起来才回落 amane，并发窗口内只 Warn 一次
    private static async Task<bool> SidecarActiveAsync(Db db)
    {
        if (BackendOf(db) != "sidecar") return false;
        if (await SidecarHealthyAsync(db)) return true;
        if (await EnsureSidecarRunningAsync(db) is null) return true;
        if (DateTime.UtcNow - _sidecarFallbackLoggedAt > TimeSpan.FromMinutes(1))
        {
            _sidecarFallbackLoggedAt = DateTime.UtcNow;
            Log.Warn("刮削后端配置为 sidecar，但服务不可达且自动启动失败，本次回落 Amane");
        }
        return false;
    }

    private static async Task<byte[]> SidecarGetBytesAsync(string url, CancellationToken tok = default)
    {
        try
        {
            using var resp = await SidecarHttp.GetAsync(url, tok);
            if (!resp.IsSuccessStatusCode) return [];
            return await resp.Content.ReadAsByteArrayAsync(tok);
        }
        catch (OperationCanceledException) when (tok.IsCancellationRequested) { throw; }
        catch { return []; }
    }

    // 后端无关的元数据解析：Amane 与 sidecar 共用，仅注入 URL 构造与下载函数
    private static async Task<ScrapeLookupResult> MapMetaAsync(
        JsonElement meta, Func<string, string> toDownloadUrl, Func<string, Task<byte[]>> download)
    {
        var title = GetStr(meta, "title") ?? "";
        var release = GetStr(meta, "release") ?? "";
        int? year = null;
        if (release.Length >= 4 && int.TryParse(release[..4], out var yr) && yr > 0) year = yr;
        int? duration = null;
        if (int.TryParse(ExtractNumber(GetStr(meta, "runtime") ?? ""), out var di) && di > 0) duration = di;
        var originalTitle = title.Any(c => c >= 0x3040 && c <= 0x30FF) ? title : "";
        var source = "";
        var fieldSourcesJson = "{}";
        if (meta.TryGetProperty("field_sources", out var fs) && fs.ValueKind == JsonValueKind.Object)
        {
            source = GetStr(fs, "title") ?? "";
            fieldSourcesJson = fs.GetRawText();
        }
        if (source.Length == 0) source = "amane";
        var sourceUrl = "";
        if (meta.TryGetProperty("source_urls", out var su))
        {
            if (su.ValueKind == JsonValueKind.Array) sourceUrl = su.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            else if (su.ValueKind == JsonValueKind.Object) sourceUrl = su.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
        }

        var samples = AmaneStrings(meta, "extrafanart");
        if (samples.Length == 0 && meta.TryGetProperty("extrafanart_urls", out var ef) && ef.ValueKind == JsonValueKind.Object)
            samples = ef.EnumerateObject().SelectMany(p => AmaneStrings(p.Value)).Where(u => u.StartsWith("http")).Distinct().ToArray();
        var sampleUrls = samples.Select(toDownloadUrl).Distinct().ToArray();

        // 封面候选与横竖判定与 Amane 路径同规则：thumb 系全幅优先，横版即取，竖版兜底
        byte[] portrait = [];
        foreach (var u in AmaneCoverCandidates(meta).Take(MaxCoverTries))
        {
            var bytes = await download(toDownloadUrl(u));
            if (bytes.Length == 0) continue;
            if (IsFullCover(bytes)) { portrait = bytes; break; }
            if (portrait.Length == 0) portrait = bytes;
        }
        var coverBytes = portrait;
        var coverDataUrl = coverBytes.Length > 0 ? $"data:{GuessMime(coverBytes)};base64,{Convert.ToBase64String(coverBytes)}" : "";

        return new ScrapeLookupResult(true, "",
            Code: GetStr(meta, "number") ?? "",
            Title: title,
            Year: year,
            Director: string.Join(", ", AmaneStrings(meta, "directors")),
            Cast: string.Join(", ", AmaneStrings(meta, "actors").SelectMany(SplitActors).Distinct()),
            Company: GetStr(meta, "studio") ?? "",
            Series: AmaneSeriesName(meta),
            OriginalTitle: originalTitle,
            Label: GetStr(meta, "publisher") ?? "",
            Source: source,
            ReleaseDate: release,
            Duration: duration,
            Review: GetStr(meta, "plot") ?? "",
            Tags: AmaneStrings(meta, "tags"),
            CoverDataUrl: coverDataUrl,
            SampleUrls: sampleUrls,
            SourceUrl: sourceUrl)
        { FieldSources = fieldSourcesJson };
    }

    private static async Task<ScrapeLookupResult> SidecarLookupAsync(Db db, string q, string contentType = "", CancellationToken tok = default)
    {
        var baseU = SidecarBase(db);
        JsonElement root;
        // per-request 90s：超时令牌与任务取消令牌分开判——tok 未取消而链接 CTS 触发即刮削超时，
        // 归类 timeout 而不是 network，自动重试才接得住（见 Api.Scrape.cs ScrapeTransientKinds）
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(tok);
        cts.CancelAfter(TimeSpan.FromSeconds(ScrapeRequestTimeoutSec));
        try
        {
            using var resp = await SidecarHttp.GetAsync(BuildMetadataUrl(baseU, q, contentType, db.GetSetting(FieldPriorityKey, "")), cts.Token);
            if (!resp.IsSuccessStatusCode) return new ScrapeLookupResult(false, $"sidecar 返回 {(int)resp.StatusCode}") { ErrorKind = "network" };
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            root = doc.RootElement.Clone();
        }
        catch (OperationCanceledException) when (tok.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return new ScrapeLookupResult(false, $"sidecar 刮削超时（{ScrapeRequestTimeoutSec}s 未返回）") { ErrorKind = "timeout" };
        }
        catch (Exception ex)
        {
            _sidecarCheckedAt = DateTime.MinValue;
            return new ScrapeLookupResult(false, "无法连接 sidecar：" + RootMsg(ex)) { ErrorKind = "network" };
        }
        if (!root.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
            return new ScrapeLookupResult(false, "sidecar 未返回元数据") { ErrorKind = "unknown" };
        // 路由编辑后可把某内容类型清空 = 禁用该类型刮削：独立归类，批量"全部恢复"与报告 retryable 都跳过它
        if (root.TryGetProperty("route_disabled", out var rd) && rd.ValueKind == JsonValueKind.True)
            return new ScrapeLookupResult(false, "该内容类型的路由已被清空（刮削禁用），可在设置-源配置恢复或改选内容类型") { ErrorKind = "route_disabled" };
        var report = BuildScrapeReport(root);
        var title = GetStr(meta, "title") ?? "";
        if (title.Length == 0)
        {
            var fails = "";
            if (root.TryGetProperty("per_site", out var ps) && ps.ValueKind == JsonValueKind.Array)
                fails = string.Join(" ", ps.EnumerateArray()
                    .Where(e => GetStr(e, "status") is "error" or "empty")
                    .Select(e => $"{GetStr(e, "site")}:{GetStr(e, "status")}"));
            return new ScrapeLookupResult(false, "sidecar 未刮到元数据" + (fails.Length > 0 ? $"（{fails}）" : ""))
            { ErrorKind = ClassifyErrorKind(root), ScrapeReport = report };
        }
        var mapped = await MapMetaAsync(meta,
            u => $"{baseU}/v1/image?url={Uri.EscapeDataString(u)}",
            // sidecar 是同步接口、无取消端点：取消只能断开本侧请求，服务端那次刮削会自己跑完
            u => SidecarGetBytesAsync(u, tok));
        return mapped with { ScrapeReport = report };
    }

    // 失败分类：驱动"全部恢复"跳过死号。各站 reason 都属"确实查无"(not_found/no_usable_metadata)
    // 才算 not_found；否则按出现的瞬时故障取最可重试的一类（timeout/rate_limited/network/parse）。
    private static string ClassifyErrorKind(JsonElement root)
    {
        if (!root.TryGetProperty("per_site", out var ps) || ps.ValueKind != JsonValueKind.Array) return "unknown";
        var reasons = new List<string>();
        foreach (var e in ps.EnumerateArray())
        {
            var st = GetStr(e, "status") ?? "";
            if (st is "ok") return "unknown"; // 有站成功却无 title，属异常，交给重试
            var rsn = GetStr(e, "reason") ?? "";
            if (rsn.Length > 0) reasons.Add(rsn);
        }
        if (reasons.Count == 0) return "unknown";
        bool Only(string a, string b) => reasons.All(r => r == a || r == b);
        if (Only("not_found", "no_usable_metadata")) return "not_found";
        if (reasons.Contains("timeout")) return "timeout";
        if (reasons.Contains("rate_limited")) return "rate_limited";
        if (reasons.Contains("parse_error")) return "parse";
        if (reasons.Any(r => r is "network" or "http_error" or "server_error" or "api_error"
            or "cloudflare_challenge" or "cloudflare_blocked" or "ip_banned" or "geo_restricted")) return "network";
        return "unknown";
    }

    // 数组属性里的字符串元素抽成 string[]（缺失/非数组返回空数组）
    private static string[] StrArr(JsonElement root, string name) =>
        root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    // 紧凑抓取报告：路由/内容类型/查询与失败站/per_site 摘要，落库 movies.scrape_report 供事后溯源
    private static string BuildScrapeReport(JsonElement root)
    {
        try
        {
            var perSite = new List<object>();
            if (root.TryGetProperty("per_site", out var ps) && ps.ValueKind == JsonValueKind.Array)
                foreach (var e in ps.EnumerateArray())
                    perSite.Add(new
                    {
                        site = GetStr(e, "site"),
                        status = GetStr(e, "status"),
                        reason = GetStr(e, "reason"),
                        ms = e.TryGetProperty("ms", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32() : 0
                    });
            var report = new
            {
                contentType = GetStr(root, "content_type"),
                route = StrArr(root, "route"),
                sitesQueried = StrArr(root, "sites_queried"),
                failedSites = StrArr(root, "failed_sites"),
                totalMs = root.TryGetProperty("total_ms", out var tm) && tm.ValueKind == JsonValueKind.Number ? tm.GetInt32() : 0,
                perSite
            };
            return JsonSerializer.Serialize(report);
        }
        catch { return "{}"; }
    }

    private static async Task<ActorScrapeResult> SidecarScrapeActorAsync(Db db, string name, bool autoMode)
    {
        var baseU = SidecarBase(db);
        JsonElement root;
        try
        {
            using var resp = await SidecarHttp.GetAsync($"{baseU}/v1/actor?name={Uri.EscapeDataString(name)}");
            if (!resp.IsSuccessStatusCode) return new ActorScrapeResult(false, autoMode ? "" : $"sidecar 返回 {(int)resp.StatusCode}", null, [], [], "", false, null);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            root = doc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            return new ActorScrapeResult(false, autoMode ? "" : "无法连接 sidecar：" + RootMsg(ex), null, [], [], "", false, null);
        }
        var found = root.TryGetProperty("found", out var fEl) && fEl.ValueKind == JsonValueKind.True;
        if (!found || !root.TryGetProperty("actor", out var actor) || actor.ValueKind != JsonValueKind.Object)
            return new ActorScrapeResult(false, autoMode ? "" : "sidecar 未找到该演员", null, [], [], "", false, null);

        byte[]? avatarBytes = null;
        var avatarExt = ".jpg";
        var imgUrls = AmaneStrings(actor, "image_urls");
        if (imgUrls.Length > 0)
        {
            avatarBytes = await SidecarGetBytesAsync($"{baseU}/v1/image?url={Uri.EscapeDataString(imgUrls[0])}");
            if (avatarBytes is not { Length: > 0 }) (avatarBytes, avatarExt) = await DownloadRemoteImage(imgUrls[0]);
            else avatarExt = ExtFromBytes(avatarBytes);
        }
        var (updated, lockedSkipped, avatarUrl) = ApplyAmaneActor(db, name, actor, avatarBytes is { Length: > 0 } ? avatarBytes : null, avatarExt);
        var msg = $"已刮削（sidecar），更新 {updated.Count} 个字段" + (lockedSkipped.Count > 0 ? $"；{lockedSkipped.Count} 个已锁字段保留原值" : "");
        return new ActorScrapeResult(true, msg, null, updated, lockedSkipped, avatarUrl, false, null);
    }

    // ── 网络检测透传（阶段1 只读）：/api/scrape/sources 与 /api/scrape/sources/health ──
    // sidecar 未运行时按插件方式拉起后重试；原样透传 sidecar JSON 给设置页，不在 C# 定义 DTO。
    // health 查询串组装：refresh 只认 1/true/yes，scope 只认 all，source 剥离白名单外字符
    internal static string BuildSourcesHealthQuery(string? refresh, string? source, string? scope)
    {
        var qs = "";
        if (refresh is "1" or "true" or "yes") qs += "?refresh=1";
        if (scope == "all") qs += (qs.Length > 0 ? "&" : "?") + "scope=all";
        var src = new string((source ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ',').ToArray());
        if (src.Length > 0) qs += (qs.Length > 0 ? "&" : "?") + "source=" + src;
        return qs;
    }

    private static async Task<IResult> SidecarPassthroughAsync(Db db, string pathAndQuery)
    {
        var startErr = await EnsureSidecarRunningAsync(db);
        if (startErr is not null)
            return Results.Ok(new { ok = false, message = startErr });
        try
        {
            using var resp = await SidecarHttp.GetAsync(SidecarBase(db) + pathAndQuery);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return Results.Ok(new { ok = false, message = $"sidecar 返回 {(int)resp.StatusCode}", raw = body });
            return Results.Content(body, "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            _sidecarCheckedAt = DateTime.MinValue;
            return Results.Ok(new { ok = false, message = "无法连接 sidecar：" + RootMsg(ex) });
        }
    }

    // ── 路由编辑透传（阶段③）：PUT /api/scrape/routes ──
    private static readonly string[] RouteTypeSlugs =
        ["censored", "uncensored", "chinese", "western", "fc2", "amateur", "hentai"];

    // 白名单重建请求体：只留 routes 对象、7 个类型 slug 键（其余键丢弃）、字符串数组值，
    // 源名 trim+小写+剥离白名单外字符。结构非法返回 null 并给中文原因；语义校验（源存在/
    // 类型支持/重复）由 sidecar 完成，400 原样透传。
    internal static string? BuildRoutesForwardBody(string rawJson, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawJson)) { error = "请求体为空"; return null; }
        if (rawJson.Length > 65536) { error = "请求体过大"; return null; }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(rawJson); }
        catch (JsonException) { error = "请求体不是合法 JSON"; return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("routes", out var routes) ||
                routes.ValueKind != JsonValueKind.Object)
            { error = "请求体须为 {\"routes\": {内容类型: [源]}}"; return null; }
            var dict = new Dictionary<string, List<string>>();
            foreach (var p in routes.EnumerateObject())
            {
                if (!RouteTypeSlugs.Contains(p.Name)) continue;
                if (p.Value.ValueKind != JsonValueKind.Array) { error = $"routes.{p.Name} 必须是数组"; return null; }
                var list = new List<string>();
                foreach (var e in p.Value.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.String) { error = $"routes.{p.Name} 含非字符串源"; return null; }
                    var s = new string((e.GetString() ?? "").Trim().ToLowerInvariant()
                        .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
                    if (s.Length == 0) { error = $"routes.{p.Name} 含空源名"; return null; }
                    list.Add(s);
                }
                dict[p.Name] = list;
            }
            if (dict.Count == 0) { error = "没有可转发的内容类型字段"; return null; }
            return JsonSerializer.Serialize(new { routes = dict });
        }
    }

    // PUT 转发：sidecar 400 时把 error 提升为 message 透传状态码（前端 api() 按 message 展示），
    // 其余非 200 与连接失败归 ok:false；成功后覆盖缓存让后续健康判定重探
    private static async Task<IResult> SidecarPutRoutesAsync(Db db, string json)
    {
        var startErr = await EnsureSidecarRunningAsync(db);
        if (startErr is not null) return Results.Ok(new { ok = false, message = startErr });
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await SidecarHttp.PutAsync(SidecarBase(db) + "/v1/routes", content);
            var body = await resp.Content.ReadAsStringAsync();
            var status = (int)resp.StatusCode;
            if (status == 400)
            {
                try
                {
                    using var d = JsonDocument.Parse(body);
                    if (d.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                        return Results.Json(new { ok = false, message = e.GetString() }, statusCode: 400);
                }
                catch (JsonException) { }
                return Results.Content(body, "application/json; charset=utf-8", statusCode: 400);
            }
            if (status != 200)
                return Results.Ok(new { ok = false, message = $"sidecar 返回 {status}", raw = body });
            return Results.Content(body, "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            _sidecarCheckedAt = DateTime.MinValue;
            return Results.Ok(new { ok = false, message = "无法连接 sidecar：" + RootMsg(ex) });
        }
    }

    // ── 站点凭证(Cookie)注入透传：PUT/POST /api/scrape/site-config ──
    // 与 routes 不同：cookie 值原样转发(不剥字符, 含 % = + / 等)，仅站点名归一+白名单字符；
    // 语义校验(站点存在/cookie 可解析/合并后有效)由 sidecar 完成，400 原样透传。
    internal static string? BuildSiteConfigForwardBody(string rawJson, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawJson)) { error = "请求体为空"; return null; }
        if (rawJson.Length > 65536) { error = "请求体过大"; return null; }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(rawJson); }
        catch (JsonException) { error = "请求体不是合法 JSON"; return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "请求体须为对象"; return null; }
            var root = doc.RootElement;
            if (!root.TryGetProperty("site", out var siteEl) || siteEl.ValueKind != JsonValueKind.String)
            { error = "缺少 site 字段"; return null; }
            var site = new string((siteEl.GetString() ?? "").Trim().ToLowerInvariant()
                .Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
            if (site.Length == 0 || site.Length > 64) { error = "站点名非法"; return null; }
            var outObj = new Dictionary<string, object?> { ["site"] = site };
            bool clear = root.TryGetProperty("clear", out var clearEl) &&
                (clearEl.ValueKind == JsonValueKind.True ||
                 (clearEl.ValueKind == JsonValueKind.String && clearEl.GetString() == "true"));
            if (clear) outObj["clear"] = true;
            if (root.TryGetProperty("cookie", out var ckEl))
            {
                if (ckEl.ValueKind == JsonValueKind.String)
                {
                    var ck = ckEl.GetString() ?? "";
                    if (ck.Length > 8192) { error = "cookie 过长"; return null; }
                    outObj["cookie"] = ck;  // 原样转发, 不剥字符不改大小写
                }
                else if (ckEl.ValueKind == JsonValueKind.Null) outObj["cookie"] = null;
                else { error = "cookie 必须是字符串"; return null; }
            }
            if (root.TryGetProperty("rate_limit", out var rlEl))
            {
                if (rlEl.ValueKind == JsonValueKind.Number) outObj["rate_limit"] = rlEl.GetDouble();
                else if (rlEl.ValueKind == JsonValueKind.Null) outObj["rate_limit"] = null;
                else { error = "rate_limit 必须是数字"; return null; }
            }
            if (root.TryGetProperty("proxy", out var pxEl))
            {
                if (pxEl.ValueKind == JsonValueKind.String)
                {
                    var px = pxEl.GetString() ?? "";
                    if (px.Length > 512) { error = "proxy 过长"; return null; }
                    outObj["proxy"] = px;
                }
                else if (pxEl.ValueKind == JsonValueKind.Null) outObj["proxy"] = null;
                else { error = "proxy 必须是字符串"; return null; }
            }
            if (!clear && !outObj.ContainsKey("cookie") && !outObj.ContainsKey("rate_limit") && !outObj.ContainsKey("proxy"))
            { error = "没有要保存的字段（cookie/rate_limit/proxy/clear 至少其一）"; return null; }
            return JsonSerializer.Serialize(outObj);
        }
    }

    internal static string? BuildSiteConfigTestBody(string rawJson, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawJson)) { error = "请求体为空"; return null; }
        if (rawJson.Length > 4096) { error = "请求体过大"; return null; }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(rawJson); }
        catch (JsonException) { error = "请求体不是合法 JSON"; return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { error = "请求体须为对象"; return null; }
            var root = doc.RootElement;
            if (!root.TryGetProperty("site", out var siteEl) || siteEl.ValueKind != JsonValueKind.String)
            { error = "缺少 site 字段"; return null; }
            var site = new string((siteEl.GetString() ?? "").Trim().ToLowerInvariant()
                .Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
            if (site.Length == 0 || site.Length > 64) { error = "站点名非法"; return null; }
            var outObj = new Dictionary<string, object?> { ["site"] = site };
            if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String)
            {
                var code = new string((codeEl.GetString() ?? "").Trim()
                    .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
                if (code.Length > 0 && code.Length <= 64) outObj["code"] = code;
            }
            return JsonSerializer.Serialize(outObj);
        }
    }

    private static async Task<IResult> SidecarPutSiteConfigAsync(Db db, string json)
    {
        var startErr = await EnsureSidecarRunningAsync(db);
        if (startErr is not null) return Results.Ok(new { ok = false, message = startErr });
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await SidecarHttp.PutAsync(SidecarBase(db) + "/v1/site-config", content);
            var body = await resp.Content.ReadAsStringAsync();
            var status = (int)resp.StatusCode;
            if (status == 400)
            {
                try
                {
                    using var d = JsonDocument.Parse(body);
                    if (d.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                        return Results.Json(new { ok = false, message = e.GetString() }, statusCode: 400);
                }
                catch (JsonException) { }
                return Results.Content(body, "application/json; charset=utf-8", statusCode: 400);
            }
            if (status != 200)
                return Results.Ok(new { ok = false, message = $"sidecar 返回 {status}", raw = body });
            return Results.Content(body, "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            _sidecarCheckedAt = DateTime.MinValue;
            return Results.Ok(new { ok = false, message = "无法连接 sidecar：" + RootMsg(ex) });
        }
    }

    private static async Task<IResult> SidecarTestSiteConfigAsync(Db db, string json)
    {
        var startErr = await EnsureSidecarRunningAsync(db);
        if (startErr is not null) return Results.Ok(new { ok = false, message = startErr });
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await SidecarHttp.PostAsync(SidecarBase(db) + "/v1/site-config/test", content);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return Results.Ok(new { ok = false, message = $"sidecar 返回 {(int)resp.StatusCode}", raw = body });
            return Results.Content(body, "application/json; charset=utf-8");
        }
        catch (Exception ex)
        {
            _sidecarCheckedAt = DateTime.MinValue;
            return Results.Ok(new { ok = false, message = "无法连接 sidecar：" + RootMsg(ex) });
        }
    }
}
