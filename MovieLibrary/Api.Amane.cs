using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Color = SixLabors.ImageSharp.Color;
using Rectangle = SixLabors.ImageSharp.Rectangle;
using Size = SixLabors.ImageSharp.Size;

namespace MovieLibrary;

public static partial class Api
{
    // ── Amane 刮削后端 ────────────────────────────────────
    private static string AmaneBase(Db db) => db.GetSetting(AmaneBaseKey, AmaneDefaultBase);

    // 用户未在设置里覆盖 token 时，自动读 Amane 桌面版数据目录里的 token 文件
    private static string AmaneToken(Db db)
    {
        var t = db.GetSetting(AmaneTokenKey, "").Trim();
        if (t.Length > 0) return t;
        try
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Amane", "token");
            if (File.Exists(p)) return File.ReadAllText(p).Trim();
        }
        catch { }
        return "";
    }

    // 在常见安装位置探测 Amane.exe：Downloads / LocalAppData\Programs / Program Files 下的 Amane* 目录，取最新的一份
    private static string? FindAmaneExe()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        string? best = null;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "Amane*"))
                    foreach (var exe in Directory.EnumerateFiles(dir, "Amane.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }))
                        if (best is null || File.GetLastWriteTimeUtc(exe) > File.GetLastWriteTimeUtc(best)) best = exe;
            }
            catch { }
        }
        return best;
    }

    // Amane 服务状态：并发 worker 与演员补刮都会探测，健康结果短暂缓存；拉起过程串行，避免重复启动进程
    private static DateTime _amaneHealthyAt = DateTime.MinValue;
    private static readonly SemaphoreSlim AmaneGate = new(1, 1);

    // 服务未运行时尝试自动拉起并等待就绪；返回 null 表示可用，否则为错误消息
    private static async Task<string?> EnsureAmaneRunningAsync(Db db)
    {
        if (DateTime.UtcNow - _amaneHealthyAt < TimeSpan.FromSeconds(30)) return null;
        await AmaneGate.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _amaneHealthyAt < TimeSpan.FromSeconds(30)) return null;
            var baseU = AmaneBase(db);
            async Task<bool> Healthy()
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var req = AmaneRequest(HttpMethod.Get, baseU + "/api/health", AmaneToken(db));
                    using var resp = await Http.SendAsync(req, cts.Token);
                    return resp.IsSuccessStatusCode;
                }
                catch { return false; }
            }
            if (await Healthy())
            {
                _amaneHealthyAt = DateTime.UtcNow;
                return null;
            }
            var exe = db.GetSetting(AmaneExeKey, "").Trim();
            if (exe.Length == 0 || !File.Exists(exe)) exe = FindAmaneExe() ?? "";
            if (exe.Length == 0)
                return "无法连接 Amane，且未在本机找到 Amane.exe（可在刮削设置中指定程序路径）";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
                });
            }
            catch (Exception ex)
            {
                return "自动启动 Amane 失败：" + RootMsg(ex);
            }
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(1000);
                if (await Healthy())
                {
                    _amaneHealthyAt = DateTime.UtcNow;
                    return null;
                }
            }
            return "已尝试自动启动 Amane，但服务未在 30 秒内就绪，请稍后重试";
        }
        finally
        {
            AmaneGate.Release();
        }
    }

    private static HttpRequestMessage AmaneRequest(HttpMethod method, string url, string token, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (token.Length > 0) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (jsonBody is not null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return req;
    }

    private static async Task<byte[]> AmaneGetBytesAsync(string url, string token)
    {
        try
        {
            using var req = AmaneRequest(HttpMethod.Get, url, token);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return [];
            return await resp.Content.ReadAsByteArrayAsync();
        }
        catch { return []; }
    }

    private static async Task<ScrapeLookupResult> AmaneLookup(Db db, string q)
    {
        var baseU = AmaneBase(db);
        var token = AmaneToken(db);
        var notReady = await EnsureAmaneRunningAsync(db);
        if (notReady is not null) return new ScrapeLookupResult(false, notReady);
        JsonElement meta;
        try
        {
            using var createReq = AmaneRequest(HttpMethod.Post, baseU + "/api/tasks", token,
                JsonSerializer.Serialize(new { type = "scrape", number = q }));
            using var createResp = await Http.SendAsync(createReq);
            if (createResp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return new ScrapeLookupResult(false, "Amane token 不正确（401/403），请在刮削设置中检查");
            if (!createResp.IsSuccessStatusCode)
                return new ScrapeLookupResult(false, $"Amane 返回 {(int)createResp.StatusCode}");
            using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            var taskId = GetStr(createDoc.RootElement, "id") ?? "";
            if (taskId.Length == 0) return new ScrapeLookupResult(false, "Amane 未返回任务 ID");
            // 首刮约 21s、缓存命中约 2.2s：300ms 起步指数退避到 1.5s，轮询上限 3 分钟
            var deadline = DateTime.UtcNow.AddSeconds(180);
            var step = 300;
            string metaId = "";
            while (true)
            {
                await Task.Delay(step);
                step = Math.Min(step * 2, 1500);
                using var tReq = AmaneRequest(HttpMethod.Get, $"{baseU}/api/tasks/{Uri.EscapeDataString(taskId)}", token);
                using var tResp = await Http.SendAsync(tReq);
                if (!tResp.IsSuccessStatusCode) continue;
                using var tDoc = JsonDocument.Parse(await tResp.Content.ReadAsStringAsync());
                var status = GetStr(tDoc.RootElement, "status") ?? "";
                if (status is "done" or "completed" or "success")
                {
                    metaId = tDoc.RootElement.TryGetProperty("result", out var res) ? GetStr(res, "metadata_id") ?? "" : "";
                    break;
                }
                if (status is "failed" or "error" or "cancelled")
                {
                    var err = GetStr(tDoc.RootElement, "error") ?? GetStr(tDoc.RootElement, "message") ?? "";
                    return new ScrapeLookupResult(false, string.IsNullOrEmpty(err) ? $"Amane 刮削失败（{status}）" : err);
                }
                if (DateTime.UtcNow > deadline) return new ScrapeLookupResult(false, "Amane 刮削超时（3 分钟）");
            }
            if (metaId.Length == 0) return new ScrapeLookupResult(false, "Amane 任务未返回元数据");
            using var mReq = AmaneRequest(HttpMethod.Get, $"{baseU}/api/metadata/{Uri.EscapeDataString(metaId)}", token);
            using var mResp = await Http.SendAsync(mReq);
            if (!mResp.IsSuccessStatusCode) return new ScrapeLookupResult(false, $"读取 Amane 元数据失败（{(int)mResp.StatusCode}）");
            using var mDoc = JsonDocument.Parse(await mResp.Content.ReadAsStringAsync());
            meta = mDoc.RootElement.TryGetProperty("metadata", out var mm) ? mm.Clone() : mDoc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            _amaneHealthyAt = DateTime.MinValue;
            return new ScrapeLookupResult(false, "无法连接 Amane：" + RootMsg(ex));
        }
        return await AmaneMapResult(baseU, token, meta);
    }

    private static async Task<ScrapeLookupResult> AmaneMapResult(string baseU, string token, JsonElement meta)
    {
        var title = GetStr(meta, "title") ?? "";
        var release = GetStr(meta, "release") ?? "";
        int? year = null;
        if (release.Length >= 4 && int.TryParse(release[..4], out var yr) && yr > 0) year = yr;
        int? duration = null;
        if (int.TryParse(ExtractNumber(GetStr(meta, "runtime") ?? ""), out var di) && di > 0) duration = di;
        var originalTitle = title.Any(c => c >= 0x3040 && c <= 0x30FF) ? title : "";
        var source = "";
        if (meta.TryGetProperty("field_sources", out var fs) && fs.ValueKind == JsonValueKind.Object)
            source = GetStr(fs, "title") ?? "";
        if (source.Length == 0) source = "amane";
        var sourceUrl = "";
        if (meta.TryGetProperty("source_urls", out var su))
        {
            if (su.ValueKind == JsonValueKind.Array) sourceUrl = su.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            else if (su.ValueKind == JsonValueKind.Object) sourceUrl = su.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
        }

        // 剧照：优先 Amane 择优的 extrafanart；为空时合并各站点分组
        var samples = AmaneStrings(meta, "extrafanart");
        if (samples.Length == 0 && meta.TryGetProperty("extrafanart_urls", out var ef) && ef.ValueKind == JsonValueKind.Object)
            samples = ef.EnumerateObject().SelectMany(p => AmaneStrings(p.Value)).Where(u => u.StartsWith("http")).Distinct().ToArray();
        // 剧照走 Amane proxy 直接下载：上游缺图时 proxy 返 404，AddSamplesAsync 按空字节跳过，
        // 不再先做一轮探测（同一批 URL 少付一次往返，失败图从两轮变一轮）
        var sampleUrls = samples.Select(u => $"{baseU}/api/resources/proxy?url={Uri.EscapeDataString(u)}").Distinct().ToArray();

        var coverBytes = await PickCoverBytesAsync(baseU, token, meta);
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
            SourceUrl: sourceUrl);
    }

    // Amane 用词与直觉相反：thumb 是未裁切的全幅封套（约 800x538），poster 是右侧正面裁切图。
    // 详情页大 cover 要存全幅，小 cover 由 MakeThumbnail 按裁切规则现算，故 thumb 优先、poster 兜底。
    internal static List<string> AmaneCoverCandidates(JsonElement meta)
    {
        var list = new List<string>();
        void Add(string u)
        {
            if (u.Length > 0 && !list.Contains(u, StringComparer.Ordinal)) list.Add(u);
        }
        Add(GetStr(meta, "thumb_url") ?? "");
        foreach (var u in AmaneStrings(meta, "thumb_urls")) Add(u);
        Add(GetStr(meta, "poster_url") ?? "");
        foreach (var u in AmaneStrings(meta, "poster_urls")) Add(u);
        return list;
    }

    private const int MaxCoverTries = 6;

    // 物化资源（"/" 开头）直连 Amane，外链走 proxy；试到横版全幅为止，竖版仅兜底
    private static async Task<byte[]> PickCoverBytesAsync(string baseU, string token, JsonElement meta)
    {
        var portrait = Array.Empty<byte>();
        foreach (var u in AmaneCoverCandidates(meta).Take(MaxCoverTries))
        {
            var url = u.StartsWith('/') ? baseU + u : $"{baseU}/api/resources/proxy?url={Uri.EscapeDataString(u)}";
            var bytes = await AmaneGetBytesAsync(url, token);
            if (bytes.Length == 0) continue;
            if (IsFullCover(bytes)) return bytes;
            if (portrait.Length == 0) portrait = bytes;
        }
        return portrait;
    }

    // 横竖判定与 MakeThumbnail 的裁切启发式同阈值，避免存进来的全幅又被当成裁切图不裁
    private static bool IsFullCover(byte[] bytes)
    {
        try
        {
            var info = SixLabors.ImageSharp.Image.Identify(bytes);
            return info is not null && (long)info.Width * 5 >= (long)info.Height * 6;
        }
        catch { return false; }
    }

    private static string[] AmaneStrings(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            string? s = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Object => GetStr(el, "name") ?? GetStr(el, "title"),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
        }
        return list.Distinct().ToArray();
    }

    private static string[] AmaneStrings(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array) return [];
        return arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray();
    }

    private static string AmaneSeriesName(JsonElement meta)
    {
        if (!meta.TryGetProperty("series", out var s)) return "";
        return s.ValueKind switch
        {
            JsonValueKind.String => s.GetString() ?? "",
            JsonValueKind.Object => GetStr(s, "name") ?? GetStr(s, "title") ?? "",
            _ => ""
        };
    }

    private static string? GetStr(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return null;
        var s = p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static string ExtractNumber(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0) break;
        }
        return sb.ToString();
    }

    // 演员名额外按空格/全角逗号拆：刮削源常把多主演塞进一个空格分隔的字符串；演员名均为中日文不含空格，误拆风险低
    private static readonly char[] ActorSep = { ',', '，', '、', '/', ';', '|', ' ' };

    private static string[] SplitActors(string s) =>
        s.Split(ActorSep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static readonly string[] ActorLockableFields =
        { "birthday", "height", "bust", "waist", "hip", "cup", "aliases", "gender", "birthplace", "overview", "avatar" };

    private sealed record ActorInfoRow(
        bool Exists, string Birthday, string Height, string Bust, string Waist, string Hip, string Cup,
        string Review, string[] Aliases, string Avatar, string Gender, string Birthplace, string Overview,
        string ProviderIds, string SourceUrls, int? AmaneId, string[] LockedFields);

    private static ActorInfoRow ReadActorInfoRow(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT birthday,height,bust,waist,hip,cup,review,aliases,avatar,gender,birthplace,overview,provider_ids,source_urls,amane_id,locked_fields FROM actor_info WHERE name=$n";
        cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return new ActorInfoRow(false, "", "", "", "", "", "", "", [], "", "", "", "", "{}", "{}", null, []);
        string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
        var prov = S(12); if (prov.Length == 0) prov = "{}";
        var src = S(13); if (src.Length == 0) src = "{}";
        int? amaneId = r.IsDBNull(14) ? null : (int?)r.GetInt64(14);
        return new ActorInfoRow(true, S(0), S(1), S(2), S(3), S(4), S(5), S(6),
            JsonStrArr(S(7)), S(8), S(9), S(10), S(11), prov, src, amaneId, JsonStrArr(S(15)));
    }

    private static string[] JsonStrArr(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }

    private static object JsonObj(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(); }
        catch { return new Dictionary<string, string>(); }
    }

    private static string SafeActorDirName(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name)
            sb.Append(ch == ' ' || Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch);
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "unknown" : s;
    }

    private static async Task<(byte[] bytes, string ext)> DownloadRemoteImage(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return ([], ".jpg");
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            return bytes.Length == 0 ? ([], ".jpg") : (bytes, ExtFromBytes(bytes));
        }
        catch { return ([], ".jpg"); }
    }

}
