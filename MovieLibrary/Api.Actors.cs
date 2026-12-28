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
    // ===== 演员头像自动本地化：缺失才从 Gfriends 静默下载到本地，失败回退热链，不打扰用户 =====
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _avatarInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static long _lastAvatarBatchTicks;

    // 单个演员：详情页加载时触发，去重后后台下载
    private static void KickAvatarLocalize(Db db, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_avatarInFlight.TryAdd(name, 0)) return; // 已在下载/排队
        _ = Task.Run(async () =>
        {
            try { await LocalizeOneAsync(db, name); }
            catch { }
            finally { _avatarInFlight.TryRemove(name, out _); }
        });
    }

    // 下载并落库；avatar 已有值（含用户上传）时绝不覆盖。成功返回 true 并失效 meta 缓存
    private static async Task<bool> LocalizeOneAsync(Db db, string name)
    {
        var url = GfriendsIndex.Lookup(name);
        if (string.IsNullOrEmpty(url)) return false;
        var (bytes, ext) = await DownloadRemoteImage(url);
        if (bytes.Length == 0) return false;
        var dirName = SafeActorDirName(name);
        var dir = Path.Combine(ActorsDirStatic, dirName);
        Directory.CreateDirectory(dir);
        var fname = $"avatar_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
        await File.WriteAllBytesAsync(Path.Combine(dir, fname), bytes);
        var av = $"/actors/{dirName}/{fname}";
        int changed;
        using (var conn = db.Open())
        using (var cmd = conn.CreateCommand())
        {
            // 仅在 avatar 为空时写入，避免竞态覆盖用户上传/已本地化的头像
            cmd.CommandText = """
                INSERT INTO actor_info(name,avatar) VALUES($n,$a)
                ON CONFLICT(name) DO UPDATE SET avatar=CASE WHEN avatar='' THEN $a ELSE avatar END
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$a", av);
            changed = cmd.ExecuteNonQuery();
        }
        if (changed > 0) BumpMeta();
        return true;
    }

    private static List<string> AllActorNames(Db db)
    {
        var names = new List<string>();
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT m.cast FROM movies m WHERE m.deleted_at IS NULL AND m.cast <> ''";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            foreach (var part in r.GetString(0).Split('/', '、', ',', '，', ' '))
            { var n = part.Trim(); if (n.Length > 0 && seen.Add(n)) names.Add(n); }
        return names;
    }

    private static HashSet<string> ActorsWithLocalAvatar(Db db)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM actor_info WHERE avatar <> ''";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    // 分批同步存量/新增：取缺失本地头像且 Gfriends 有图的前 batch 个，低并发+间隔慢慢下
    private static async Task<(int downloaded, int failed)> LocalizeAvatarBatchAsync(Db db, int batch, int concurrency, int delayMs)
    {
        var have = ActorsWithLocalAvatar(db);
        var targets = new List<string>();
        foreach (var n in AllActorNames(db))
        {
            if (targets.Count >= batch) break;
            if (have.Contains(n) || _avatarInFlight.ContainsKey(n)) continue;
            if (!string.IsNullOrEmpty(GfriendsIndex.Lookup(n))) targets.Add(n);
        }
        if (targets.Count == 0) return (0, 0);
        int downloaded = 0, failed = 0;
        using var sem = new SemaphoreSlim(concurrency);
        var tasks = targets.Select(async name =>
        {
            await sem.WaitAsync();
            if (!_avatarInFlight.TryAdd(name, 0)) { sem.Release(); return; }
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                if (await LocalizeOneAsync(db, name)) Interlocked.Increment(ref downloaded);
                else Interlocked.Increment(ref failed);
            }
            catch { Interlocked.Increment(ref failed); }
            finally { _avatarInFlight.TryRemove(name, out _); sem.Release(); }
        });
        await Task.WhenAll(tasks);
        return (downloaded, failed);
    }

    // 打开列表/首页时去抖触发一批（2 分钟最多一次），避免频繁 meta 请求反复扫描
    private static void KickAvatarBatchDebounced(Db db)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastAvatarBatchTicks);
        if (now - last < TimeSpan.TicksPerMinute * 2) return;
        if (Interlocked.CompareExchange(ref _lastAvatarBatchTicks, now, last) != last) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (GfriendsIndex.IsStale) await GfriendsIndex.RefreshAsync();
                await LocalizeAvatarBatchAsync(db, 30, 4, 150);
            }
            catch { }
        });
    }

    // 常驻后台：启动后延迟首扫，之后每 6 小时慢慢补齐历史存量与新增演员
    private static int _avatarLoopStarted;

    internal static void StartAvatarLocalization(Db db)
    {
        // 幂等守卫：Program.cs 的端口重试循环里每次 Api.Build 都会调本方法，
        // 无守卫时最多叠加 6 个 while(true) 循环，头像本地化与 Gfriends 索引刷新流量翻 6 倍。
        if (System.Threading.Interlocked.Exchange(ref _avatarLoopStarted, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            while (true)
            {
                try
                {
                    if (GfriendsIndex.IsStale) await GfriendsIndex.RefreshAsync();
                    await LocalizeAvatarBatchAsync(db, 60, 4, 200);
                }
                catch { }
                await Task.Delay(TimeSpan.FromHours(6));
            }
        });
    }

    private static async Task<(List<JsonElement> items, string? err)> AmaneActorSearch(string baseU, string token, string name)
    {
        try
        {
            var url = $"{baseU}/api/actors?search={Uri.EscapeDataString(name)}&limit=20";
            using var req = AmaneRequest(HttpMethod.Get, url, token);
            using var resp = await Http.SendAsync(req);
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return ([], "Amane token 不正确（401/403），请在刮削设置中检查");
            if (!resp.IsSuccessStatusCode) return ([], $"Amane 返回 {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var arr = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var it) ? it : root;
            var items = new List<JsonElement>();
            if (arr.ValueKind == JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray()) items.Add(e.Clone());
            // 精确同名优先：只保留 name 完全相等的候选
            var exact = items.Where(e => string.Equals(GetStr(e, "name") ?? "", name, StringComparison.OrdinalIgnoreCase)).ToList();
            return (exact.Count > 0 ? exact : items, null);
        }
        catch (Exception ex) { return ([], "无法连接 Amane：" + RootMsg(ex)); }
    }

    private static async Task<string?> AmaneActorScrapeAndWait(string baseU, string token, int actorId)
    {
        try
        {
            using var createReq = AmaneRequest(HttpMethod.Post, baseU + "/api/tasks/batch/submit", token,
                JsonSerializer.Serialize(new { submissions = new[] { new { type = "actor_scrape", actor_id = actorId } } }));
            using var createResp = await Http.SendAsync(createReq);
            if (!createResp.IsSuccessStatusCode) return $"提交演员刮削任务失败（{(int)createResp.StatusCode}）";
            using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            string taskId = "";
            if (createDoc.RootElement.TryGetProperty("task_ids", out var tids) && tids.ValueKind == JsonValueKind.Array)
            {
                var first = tids.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Number) taskId = first.GetInt32().ToString();
                else if (first.ValueKind == JsonValueKind.String) taskId = first.GetString() ?? "";
            }
            if (taskId.Length == 0) return "Amane 未返回任务 ID";
            var deadline = DateTime.UtcNow.AddSeconds(180);
            var step = 300;
            while (true)
            {
                await Task.Delay(step);
                step = Math.Min(step * 2, 1500);
                using var tReq = AmaneRequest(HttpMethod.Get, $"{baseU}/api/tasks/{Uri.EscapeDataString(taskId)}", token);
                using var tResp = await Http.SendAsync(tReq);
                if (!tResp.IsSuccessStatusCode) continue;
                using var tDoc = JsonDocument.Parse(await tResp.Content.ReadAsStringAsync());
                var status = GetStr(tDoc.RootElement, "status") ?? "";
                if (status is "done" or "completed" or "success") return null;
                if (status is "failed" or "error" or "cancelled")
                {
                    var err = GetStr(tDoc.RootElement, "error") ?? "";
                    return err.Length > 0 ? err : $"Amane 演员刮削失败（{status}）";
                }
                if (DateTime.UtcNow > deadline) return "Amane 演员刮削超时（3 分钟）";
            }
        }
        catch (Exception ex) { return "无法连接 Amane：" + RootMsg(ex); }
    }

    private static async Task<(JsonElement actor, string? err)> AmaneActorDetail(string baseU, string token, int actorId)
    {
        try
        {
            using var req = AmaneRequest(HttpMethod.Get, $"{baseU}/api/actors/{actorId}", token);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (default, $"读取 Amane 演员详情失败（{(int)resp.StatusCode}）");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return (doc.RootElement.Clone(), null);
        }
        catch (Exception ex) { return (default, "无法连接 Amane：" + RootMsg(ex)); }
    }

    private static async Task<(byte[] bytes, string ext)> AmaneActorAvatarBytes(string baseU, string token, string imageUrl)
    {
        var proxyUrl = $"{baseU}/api/resources/proxy?url={Uri.EscapeDataString(imageUrl)}";
        var bytes = await AmaneGetBytesAsync(proxyUrl, token);
        if (bytes.Length == 0) (bytes, _) = await DownloadRemoteImage(imageUrl);
        return bytes.Length == 0 ? ([], ".jpg") : (bytes, ExtFromBytes(bytes));
    }

    // 冲突策略：仅覆盖未锁字段；amane_id/provider_ids/source_urls 始终更新（不可锁）
    private static (List<string> updated, List<string> lockedSkipped, string avatarUrl) ApplyAmaneActor(
        Db db, string name, JsonElement actor, byte[]? avatarBytes, string avatarExt)
    {
        using var conn = db.Open();
        var old = ReadActorInfoRow(conn, name);
        var locked = new HashSet<string>(old.LockedFields, StringComparer.Ordinal);
        var updated = new List<string>();
        var skipped = new List<string>();

        string Scrape(string field, string? val)
        {
            val = (val ?? "").Trim();
            if (val.Length == 0) return field switch
            {
                "birthday" => old.Birthday, "height" => old.Height, "bust" => old.Bust, "waist" => old.Waist,
                "hip" => old.Hip, "cup" => old.Cup, "gender" => old.Gender, "birthplace" => old.Birthplace,
                "overview" => old.Overview, _ => ""
            };
            if (locked.Contains(field)) { skipped.Add(field); return field switch
            {
                "birthday" => old.Birthday, "height" => old.Height, "bust" => old.Bust, "waist" => old.Waist,
                "hip" => old.Hip, "cup" => old.Cup, "gender" => old.Gender, "birthplace" => old.Birthplace,
                "overview" => old.Overview, _ => ""
            }; }
            updated.Add(field);
            return val;
        }

        var birthday = Scrape("birthday", GetStr(actor, "birthday"));
        var height = Scrape("height", GetStr(actor, "height"));
        var bust = Scrape("bust", GetStr(actor, "bust"));
        var waist = Scrape("waist", GetStr(actor, "waist"));
        var hip = Scrape("hip", GetStr(actor, "hip"));
        var cup = Scrape("cup", GetStr(actor, "cup"));
        var gender = Scrape("gender", GetStr(actor, "gender"));
        var birthplace = Scrape("birthplace", GetStr(actor, "birthplace"));
        var overview = Scrape("overview", GetStr(actor, "overview"));

        var aliasesArr = AmaneStrings(actor, "aliases");
        string aliasesJson;
        if (aliasesArr.Length == 0) aliasesJson = JsonSerializer.Serialize(old.Aliases);
        else if (locked.Contains("aliases")) { skipped.Add("aliases"); aliasesJson = JsonSerializer.Serialize(old.Aliases); }
        else { updated.Add("aliases"); aliasesJson = JsonSerializer.Serialize(aliasesArr); }

        var amaneId = actor.TryGetProperty("id", out var idp) && idp.ValueKind == JsonValueKind.Number ? idp.GetInt32() : (int?)null;
        var providerIds = actor.TryGetProperty("provider_ids", out var pv) && pv.ValueKind == JsonValueKind.Object ? pv.GetRawText() : old.ProviderIds;
        var sourceUrls = actor.TryGetProperty("source_urls", out var su) ? su.GetRawText() : old.SourceUrls;

        // 头像：仅未锁且有字节时落本地
        var avatarUrl = old.Avatar;
        if (avatarBytes is { Length: > 0 } && !locked.Contains("avatar"))
        {
            var dirName = SafeActorDirName(name);
            var dir = Path.Combine(ActorsDirStatic, dirName);
            Directory.CreateDirectory(dir);
            var fname = $"avatar_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{avatarExt}";
            File.WriteAllBytes(Path.Combine(dir, fname), avatarBytes);
            if (AvatarPathFromUrl(old.Avatar) is { } oldPath)
                try { File.Delete(oldPath); } catch { }
            avatarUrl = $"/actors/{dirName}/{fname}";
            updated.Add("avatar");
        }
        else if (avatarBytes is { Length: > 0 } && locked.Contains("avatar")) skipped.Add("avatar");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO actor_info(name,birthday,height,bust,waist,hip,cup,review,aliases,avatar,gender,birthplace,overview,provider_ids,source_urls,amane_id)
            VALUES($n,$b,$h,$bu,$w,$hp,$c,$rv,$al,$av,$g,$bp,$ov,$pv,$su,$ai)
            ON CONFLICT(name) DO UPDATE SET birthday=$b,height=$h,bust=$bu,waist=$w,hip=$hp,cup=$c,review=$rv,aliases=$al,avatar=$av,gender=$g,birthplace=$bp,overview=$ov,provider_ids=$pv,source_urls=$su,amane_id=$ai
            """;
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$b", birthday);
        cmd.Parameters.AddWithValue("$h", height);
        cmd.Parameters.AddWithValue("$bu", bust);
        cmd.Parameters.AddWithValue("$w", waist);
        cmd.Parameters.AddWithValue("$hp", hip);
        cmd.Parameters.AddWithValue("$c", cup);
        cmd.Parameters.AddWithValue("$rv", old.Review);
        cmd.Parameters.AddWithValue("$al", aliasesJson);
        cmd.Parameters.AddWithValue("$av", avatarUrl);
        cmd.Parameters.AddWithValue("$g", gender);
        cmd.Parameters.AddWithValue("$bp", birthplace);
        cmd.Parameters.AddWithValue("$ov", overview);
        cmd.Parameters.AddWithValue("$pv", providerIds);
        cmd.Parameters.AddWithValue("$su", sourceUrls);
        cmd.Parameters.AddWithValue("$ai", (object?)amaneId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return (updated, skipped, avatarUrl);
    }

    private sealed record ActorScrapeResult(
        bool Ok, string Message, int? AmaneId, List<string> Updated, List<string> LockedSkipped,
        string Avatar, bool NeedChoice, object? Candidates);

    // 演员刮削共用逻辑：手动端点(autoMode=false)保留多候选时的 needChoice 交互；
    // 后台自动补刮(autoMode=true)遇到搜不到/多候选/失败一律静默跳过，不阻塞不报错。
    private static async Task<ActorScrapeResult> ScrapeActorByNameAsync(Db db, string name, bool autoMode, int? amaneIdHint = null)
    {
        if (await SidecarActiveAsync(db)) return await SidecarScrapeActorAsync(db, name, autoMode);
        var baseU = AmaneBase(db);
        var token = AmaneToken(db);
        var notReady = await EnsureAmaneRunningAsync(db);
        if (notReady is not null) return new ActorScrapeResult(false, notReady, null, [], [], "", false, null);

        int actorId;
        if (amaneIdHint is > 0)
        {
            actorId = amaneIdHint.Value;
        }
        else
        {
            var (items, err) = await AmaneActorSearch(baseU, token, name);
            if (err is not null) return new ActorScrapeResult(false, autoMode ? "" : err, null, [], [], "", false, null);
            if (items.Count == 0)
            {
                if (autoMode) return new ActorScrapeResult(false, "", null, [], [], "", false, null);
                return new ActorScrapeResult(false, "Amane 未找到该演员。请先用 Amane 刮削其任一影片，使演员进入 Amane 库后再试。", null, [], [], "", false, null);
            }
            if (items.Count > 1)
            {
                if (autoMode) return new ActorScrapeResult(false, "", null, [], [], "", false, null);
                var candidates = items.Select(e => new
                {
                    id = e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : 0,
                    name = GetStr(e, "name") ?? "",
                    count = e.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                    birthday = GetStr(e, "birthday") ?? "",
                    height = GetStr(e, "height") ?? "",
                    cup = GetStr(e, "cup") ?? "",
                    birthplace = GetStr(e, "birthplace") ?? "",
                    imageUrl = AmaneStrings(e, "image_urls").FirstOrDefault(s => s.Length > 0) ?? ""
                }).Where(c => c.id > 0).ToList();
                return new ActorScrapeResult(false, $"Amane 找到 {candidates.Count} 位同名演员，请选择", null, [], [], "", true, candidates);
            }
            actorId = items[0].TryGetProperty("id", out var id0) && id0.ValueKind == JsonValueKind.Number ? id0.GetInt32() : 0;
            if (actorId == 0) return new ActorScrapeResult(false, autoMode ? "" : "Amane 候选缺少 id", null, [], [], "", false, null);
        }

        var scrapeErr = await AmaneActorScrapeAndWait(baseU, token, actorId);
        if (scrapeErr is not null) return new ActorScrapeResult(false, autoMode ? "" : scrapeErr, null, [], [], "", false, null);
        var (actor, detailErr) = await AmaneActorDetail(baseU, token, actorId);
        if (detailErr is not null) return new ActorScrapeResult(false, autoMode ? "" : detailErr, null, [], [], "", false, null);

        byte[]? avatarBytes = null; var avatarExt = ".jpg";
        var imgUrls = AmaneStrings(actor, "image_urls");
        if (imgUrls.Length > 0) (avatarBytes, avatarExt) = await AmaneActorAvatarBytes(baseU, token, imgUrls[0]);

        var (updated, lockedSkipped, avatarUrl) = ApplyAmaneActor(db, name, actor, avatarBytes, avatarExt);
        var msg = $"已刮削，更新 {updated.Count} 个字段" + (lockedSkipped.Count > 0 ? $"；{lockedSkipped.Count} 个已锁字段保留原值" : "");
        return new ActorScrapeResult(true, msg, actorId, updated, lockedSkipped, avatarUrl, false, null);
    }

    // 判定演员是否"无资料"：无记录，或有记录但从未被 Amane 刮过（amane_id 为空且核心字段全空）
    private const int ActorAutoScrapeMaxFail = 3;
    private static bool ActorNeedsAutoScrape(Db db, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        using var conn = db.Open();
        var row = ReadActorInfoRow(conn, name);
        // 退避：自动补刮连续失败达上限的死号不再重试（手动刮削成功会重置 fail_count），
        // 避免万级片库批量刮削时同一批查无此人的演员被反复入队、白打刮削后端
        if (row.Exists)
        {
            using var fc = conn.CreateCommand();
            fc.CommandText = "SELECT fail_count FROM actor_info WHERE name=$n";
            fc.Parameters.AddWithValue("$n", name);
            var v = fc.ExecuteScalar();
            if (v is not null && v is not DBNull && Convert.ToInt32(v) >= ActorAutoScrapeMaxFail) return false;
        }
        if (!row.Exists) return true;
        if (row.AmaneId is > 0) return false;
        return row.Birthday.Length == 0 && row.Height.Length == 0 && row.Bust.Length == 0
            && row.Waist.Length == 0 && row.Hip.Length == 0 && row.Cup.Length == 0
            && row.Gender.Length == 0 && row.Birthplace.Length == 0 && row.Overview.Length == 0;
    }

    // 记录一次自动补刮结果：成功清零 fail_count，失败累加；scraped_at 留观测痕迹。
    // 仅自动补刮路径调用（手动刮削由 ApplyAmaneActor 写资料，且用户显式请求不应被退避拦截）。
    private static void RecordActorAutoScrapeAttempt(Db db, string name, bool ok)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            using var conn = db.Open();
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT OR IGNORE INTO actor_info(name) VALUES($n)";
            ins.Parameters.AddWithValue("$n", name);
            ins.ExecuteNonQuery();
            using var upd = conn.CreateCommand();
            upd.CommandText = ok
                ? "UPDATE actor_info SET scraped_at=datetime('now','localtime'), fail_count=0 WHERE name=$n"
                : "UPDATE actor_info SET scraped_at=datetime('now','localtime'), fail_count=fail_count+1 WHERE name=$n";
            upd.Parameters.AddWithValue("$n", name);
            upd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Info($"记录演员补刮退避失败（{name}）：" + RootMsg(ex)); }
    }

    // 影片刮削完成后自动补刮 cast 里尚无资料的演员：后台执行、去重、失败静默，不阻塞影片刮削响应。
    // 补刮请求先入队，等 scrape_jobs 排空再限流处理——演员任务与影片任务共用 Amane 的 worker 槽，
    // 批量刮削期间并发补刮会把影片任务挤到后面。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _actorAutoScrapeInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _actorAutoScrapeQueue = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _actorAutoScrapePending = new(StringComparer.OrdinalIgnoreCase);
    private static int _actorDrainer;
    private const int ActorAutoScrapeConcurrency = 2;
    private const int ActorAutoScrapeMaxQueueWaitSec = 600;

    private static void KickActorAutoScrape(Db db, string castStr)
    {
        if (string.IsNullOrWhiteSpace(castStr)) return;
        var added = false;
        foreach (var name in SplitActors(castStr))
        {
            if (_actorAutoScrapePending.ContainsKey(name) || _actorAutoScrapeInFlight.ContainsKey(name)) continue;
            if (!ActorNeedsAutoScrape(db, name)) continue;
            if (!_actorAutoScrapePending.TryAdd(name, 0)) continue;
            _actorAutoScrapeQueue.Enqueue(name);
            added = true;
        }
        if (added) KickActorDrainer(db);
    }

    private static void KickActorDrainer(Db db)
    {
        if (Interlocked.CompareExchange(ref _actorDrainer, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await DrainActorAutoScrapeAsync(db);
            }
            catch (Exception ex)
            {
                Log.Info("演员补刮队列失败：" + RootMsg(ex));
            }
            finally
            {
                Interlocked.Exchange(ref _actorDrainer, 0);
            }
            if (!_actorAutoScrapeQueue.IsEmpty) KickActorDrainer(db);
        });
    }

    private static async Task DrainActorAutoScrapeAsync(Db db)
    {
        while (true)
        {
            // 暂停闸门对演员补刮同样生效，否则暂停后后台仍在打刮削后端
            if (JobsPaused) return;
            // 让路给影片队列；长时间排不空（如 Amane 不可用导致任务卡住）时到点照跑，避免演员无限期不补
            var waited = 0;
            while (!JobsPaused && await JobsPendingAsync(db) && waited < ActorAutoScrapeMaxQueueWaitSec)
            {
                await Task.Delay(2000);
                waited += 2;
            }
            if (JobsPaused) return;
            var batch = TakeActorPendingBatch(ActorAutoScrapeConcurrency);
            if (batch.Count == 0) return;
            await Task.WhenAll(batch.Select(async name =>
            {
                if (!_actorAutoScrapeInFlight.TryAdd(name, 0)) return;
                try
                {
                    var r = await ScrapeActorByNameAsync(db, name, autoMode: true);
                    RecordActorAutoScrapeAttempt(db, name, r.Ok);
                    if (r.Ok) BumpMeta();
                }
                catch { }
                finally { _actorAutoScrapeInFlight.TryRemove(name, out _); }
            }));
        }
    }

    private static List<string> TakeActorPendingBatch(int max)
    {
        var list = new List<string>();
        while (list.Count < max && _actorAutoScrapeQueue.TryDequeue(out var name))
        {
            if (!_actorAutoScrapePending.TryRemove(name, out _)) continue;
            if (!_actorAutoScrapeInFlight.ContainsKey(name)) list.Add(name);
        }
        return list;
    }

    private static async Task<bool> JobsPendingAsync(Db db)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM scrape_jobs WHERE status IN('queued','running') LIMIT 1";
        return await cmd.ExecuteScalarAsync() is not null;
    }

    // ===== 演员合并与别名（P2-1）=====
    // 合并 from → to：别名表落规则（今后 ReplaceActors 自动收敛）、存量 movie_actors/movies.cast 改写、
    // actor_info 空缺字段互补、actor_category 迁移。头像文件不动——avatar URL 按文件路径解析，
    // 目录名与演员名解耦（SafeActorDirName 只在下载时用），合并后 URL 仍然有效。
    private record ActorMergeInput(string? From, string? To);

    internal static (bool ok, string message, int movies) MergeActors(Db db, string from, string to)
    {
        from = from.Trim(); to = to.Trim();
        if (from.Length == 0 || to.Length == 0) return (false, "演员名不能为空", 0);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return (false, "两个名字相同", 0);
        using var conn = db.Open();
        var aliases = LoadAliasMap(conn);
        // 目标名本身是别名时先解析到规范名，避免造出链式别名
        to = ResolveAlias(aliases, to);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return (false, "两个名字相同", 0);

        using var tx = conn.BeginTransaction();
        int movies;
        try
        {
            // 1) 关联表：把 from 的行改成 to（撞主键的影片说明两人已同片，直接丢弃 from 行），sort 保留
            using (var c = conn.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = "SELECT COUNT(*) FROM movie_actors WHERE name=$f";
                c.Parameters.AddWithValue("$f", from);
                movies = Convert.ToInt32(c.ExecuteScalar());
            }
            using (var c = conn.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = """
                    INSERT OR IGNORE INTO movie_actors(movie_id, name, sort)
                    SELECT movie_id, $t, sort FROM movie_actors WHERE name=$f;
                    DELETE FROM movie_actors WHERE name=$f;
                    """;
                c.Parameters.AddWithValue("$t", to);
                c.Parameters.AddWithValue("$f", from);
                c.ExecuteNonQuery();
            }
            // 2) 显示用 cast 字符串改写（关联表才是检索口径，这里只保证抽屉/列表显示不残留旧名）
            var casts = new List<(int id, string cast)>();
            using (var c = conn.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = "SELECT id, \"cast\" FROM movies WHERE deleted_at IS NULL AND instr(\"cast\", $f) > 0";
                c.Parameters.AddWithValue("$f", from);
                using var r = c.ExecuteReader();
                while (r.Read()) casts.Add((r.GetInt32(0), r.GetString(1)));
            }
            foreach (var (id, cast) in casts)
            {
                var names = SplitCastNames(cast)
                    .Select(n => string.Equals(n, from, StringComparison.OrdinalIgnoreCase) ? to : n)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                using var c = conn.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "UPDATE movies SET \"cast\"=$c WHERE id=$id";
                c.Parameters.AddWithValue("$c", string.Join(", ", names));
                c.Parameters.AddWithValue("$id", id);
                c.ExecuteNonQuery();
            }
            // 3) 别名规则：from→to 落表，历史上指向 from 的别名重链到 to（写入侧永远保持单层）
            using (var c = conn.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = """
                    UPDATE actor_aliases SET canonical=$t WHERE canonical=$f;
                    INSERT INTO actor_aliases(alias, canonical) VALUES($f, $t)
                    ON CONFLICT(alias) DO UPDATE SET canonical=$t;
                    """;
                c.Parameters.AddWithValue("$t", to);
                c.Parameters.AddWithValue("$f", from);
                c.ExecuteNonQuery();
            }
            // 4) actor_info 合并：to 缺什么用 from 补什么（手工修过的值优先保留），aliases 取并集，然后删 from 行
            var src = ReadActorInfoRow(conn, from);
            var dst = ReadActorInfoRow(conn, to);
            if (src.Exists)
            {
                string Pick(string d, string s) => d.Length > 0 ? d : s;
                var mergedAliases = dst.Aliases.Concat(src.Aliases)
                    .Where(a => a.Length > 0 && !string.Equals(a, to, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                using var c = conn.CreateCommand();
                c.Transaction = tx;
                c.CommandText = """
                    INSERT INTO actor_info(name,birthday,height,bust,waist,hip,cup,review,aliases,avatar,gender,birthplace,overview,provider_ids,source_urls,amane_id,locked_fields,scraped_at,fail_count)
                    VALUES($n,$b,$h,$bu,$w,$hp,$c2,$rv,$al,$av,$g,$bp,$ov,$pv,$su,$ai,$lf,'',0)
                    ON CONFLICT(name) DO UPDATE SET
                        birthday=$b,height=$h,bust=$bu,waist=$w,hip=$hp,cup=$c2,review=$rv,aliases=$al,
                        avatar=$av,gender=$g,birthplace=$bp,overview=$ov,provider_ids=$pv,source_urls=$su,amane_id=$ai
                    """;
                c.Parameters.AddWithValue("$n", to);
                c.Parameters.AddWithValue("$b", Pick(dst.Birthday, src.Birthday));
                c.Parameters.AddWithValue("$h", Pick(dst.Height, src.Height));
                c.Parameters.AddWithValue("$bu", Pick(dst.Bust, src.Bust));
                c.Parameters.AddWithValue("$w", Pick(dst.Waist, src.Waist));
                c.Parameters.AddWithValue("$hp", Pick(dst.Hip, src.Hip));
                c.Parameters.AddWithValue("$c2", Pick(dst.Cup, src.Cup));
                c.Parameters.AddWithValue("$rv", Pick(dst.Review, src.Review));
                c.Parameters.AddWithValue("$al", JsonSerializer.Serialize(mergedAliases));
                c.Parameters.AddWithValue("$av", Pick(dst.Avatar, src.Avatar));
                c.Parameters.AddWithValue("$g", Pick(dst.Gender, src.Gender));
                c.Parameters.AddWithValue("$bp", Pick(dst.Birthplace, src.Birthplace));
                c.Parameters.AddWithValue("$ov", Pick(dst.Overview, src.Overview));
                c.Parameters.AddWithValue("$pv", dst.ProviderIds.Length > 2 ? dst.ProviderIds : src.ProviderIds);
                c.Parameters.AddWithValue("$su", dst.SourceUrls.Length > 2 ? dst.SourceUrls : src.SourceUrls);
                c.Parameters.AddWithValue("$ai", (object?)(dst.AmaneId ?? src.AmaneId) ?? DBNull.Value);
                // to 已有行时 upsert 分支不带 locked_fields/scraped_at/fail_count，原值保留；
                // to 无行时继承 from 的字段锁，scraped_at 置空（有 amane_id 时自动补刮仍会跳过）
                c.Parameters.AddWithValue("$lf", dst.Exists ? "[]" : JsonSerializer.Serialize(src.LockedFields));
                c.ExecuteNonQuery();
                using (var d = conn.CreateCommand())
                {
                    d.Transaction = tx;
                    d.CommandText = "DELETE FROM actor_info WHERE name=$f";
                    d.Parameters.AddWithValue("$f", from);
                    d.ExecuteNonQuery();
                }
            }
            // 5) 演员分类迁移
            using (var c = conn.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = """
                    INSERT OR IGNORE INTO actor_category(name, cat) SELECT $t, cat FROM actor_category WHERE name=$f;
                    DELETE FROM actor_category WHERE name=$f;
                    """;
                c.Parameters.AddWithValue("$t", to);
                c.Parameters.AddWithValue("$f", from);
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex)
        {
            tx.Rollback();
            return (false, "合并失败：" + RootMsg(ex), 0);
        }
        BumpMeta();
        return (true, $"已把 {from} 合并到 {to}，涉及 {movies} 部影片", movies);
    }

    internal static void MapActorAliasEndpoints(WebApplication app, Db db)
    {
        app.MapPost("/api/actors/merge", (ActorMergeInput input) =>
        {
            var (ok, message, movies) = MergeActors(db, input.From ?? "", input.To ?? "");
            return ok ? Results.Ok(new { ok = true, message, movies })
                      : Results.BadRequest(new { ok = false, message });
        });

        app.MapGet("/api/actor-aliases", () =>
        {
            var items = new List<object>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT a.alias, a.canonical, a.created_at,
                       (SELECT COUNT(*) FROM movie_actors m WHERE m.name = a.canonical) AS works
                FROM actor_aliases a ORDER BY a.created_at DESC, a.alias LIMIT 2000
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                items.Add(new { alias = r.GetString(0), canonical = r.GetString(1), createdAt = r.GetString(2), works = r.GetInt32(3) });
            return Results.Ok(new { items });
        });

        // 解除别名只删规则，不回改历史数据（已合并的作品保持现状，需要时再反向合并）
        app.MapDelete("/api/actor-aliases/{alias}", (string alias) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM actor_aliases WHERE alias=$a";
            cmd.Parameters.AddWithValue("$a", Uri.UnescapeDataString(alias));
            cmd.ExecuteNonQuery();
            BumpMeta();
            return Results.Ok(new { ok = true });
        });
    }

}
