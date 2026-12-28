using System.Collections.Concurrent;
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
    // ── 刮削配置 ──────────────────────────────────────────
    private const string AmaneBaseKey = "amane_base";
    private const string AmaneTokenKey = "amane_token";
    private const string AmaneExeKey = "amane_exe";
    private const string CoverCropKey = "cover_crop";
    private const string ScrapeContentTypeKey = "scrape_content_type";
    private const string AmaneDefaultBase = "http://127.0.0.1:18000";
    private record ScrapeConfigInput(string? AmaneBaseUrl, string? AmaneToken, string? AmaneExe, int? Concurrency, string? Backend, string? SidecarBaseUrl, string? ScrapeContentType, int? HourlyQuota, string? FieldPriority);
    private record ScrapeSamplesInput(string[]? Urls);
    private record MergeMediaInput(string[]? CoverUrls, string[]? StillUrls, bool ReplaceStills, string[]? ExtraCoverUrls = null);

    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    private static string NormalizeBase(string? url)
    {
        var u = (url ?? "").Trim().TrimEnd('/');
        if (u.Length == 0) return "";
        if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            u = "http://" + u;
        return u;
    }

    private static string RootMsg(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex.Message;
    }

    private static bool IsLoopbackHost(string? h) =>
        h is "127.0.0.1" or "localhost" or "[::1]" or "::1";

    // /api/meta 版本化缓存：任何写请求或后台刮削入库 Bump 版本，读命中直接返回
    private static long _metaVersion;
    private sealed record MetaCache(long Ver, object Payload);
    private static void BumpMeta() => Interlocked.Increment(ref _metaVersion);

    private sealed record ScrapeLookupResult(
        bool Found, string Message = "", string Code = "", string Title = "", int? Year = null,
        string Director = "", string Cast = "", string Company = "", string Series = "",
        string OriginalTitle = "", string Label = "", string Source = "", string ReleaseDate = "",
        int? Duration = null, string Review = "", string[]? Tags = null, string CoverDataUrl = "",
        string[]? SampleUrls = null, string SourceUrl = "")
    {
        // 溯源与失败分类：不进位置构造器，避免动既有失败路径的调用点
        public string FieldSources { get; init; } = "{}";
        public string ScrapeReport { get; init; } = "{}";
        public string ErrorKind { get; init; } = "";
    }

    private record ScrapeAutoInput(string? Code, string? ContentType = "");

    private record ScrapeJobsInput(string[]? Codes, bool Force = false);

    private record ScrapeJobsClearInput(string? Status);

    private sealed record ScrapeAutoResult(bool Ok, string Code, string Title, string Message, int Samples, int Covers, bool Updated, int MovieId, string ErrorKind = "");

    private static async Task<ScrapeAutoResult> ScrapeAutoAsync(Db db, string q, string contentType = "", CancellationToken tok = default)
    {
        if (q.Length < 2) return new ScrapeAutoResult(false, q, "", "番号无效", 0, 0, false, -1);
        var lk = await LookupAsync(db, q, ContentTypeOrGlobal(db, contentType), tok);
        if (!lk.Found) return new ScrapeAutoResult(false, q, "", lk.Message, 0, 0, false, -1, lk.ErrorKind);
        tok.ThrowIfCancellationRequested();
        try
        {
            using var conn = db.Open();
            long dupId = -1;
            using (var dup = conn.CreateCommand())
            {
                // code<>'' 让参数化查询能命中 ux_movies_code_active 部分索引（见 FindActiveMovieByCode 注释）
                dup.CommandText = "SELECT id FROM movies WHERE deleted_at IS NULL AND code=$code COLLATE NOCASE AND code <> '' LIMIT 1";
                dup.Parameters.AddWithValue("$code", q);
                var v = dup.ExecuteScalar();
                if (v is not null && v is not DBNull) dupId = Convert.ToInt64(v);
            }
            var tags = lk.Tags ?? [];
            var id = -1;
            var updated = false;
            var oldPoster = "";
            if (dupId < 0)
            {
                try
                {
                    using var tx = conn.BeginTransaction();
                    id = (int)InsertMovie(conn, new MovieInput(lk.Title, lk.Year, lk.Director, lk.Cast, lk.Company, lk.Series, lk.Code, lk.ReleaseDate, lk.Duration, 0, lk.Review, tags, "", lk.OriginalTitle, lk.Label, lk.Source, ""), null);
                    tx.Commit();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    // 并发刮削同番号：唯一索引兜底后转为更新已有记录
                    var existing = FindActiveMovieByCode(conn, q);
                    if (existing is null)
                        return new ScrapeAutoResult(false, q, lk.Title, "番号冲突，请重试", 0, 0, false, -1);
                    dupId = existing.Value.Id;
                }
            }
            if (dupId >= 0)
            {
                id = (int)dupId;
                var old = GetMovie(conn, id);
                if (old is null)
                    return new ScrapeAutoResult(false, q, lk.Title, "同番号影片已不存在，请重试", 0, 0, false, -1);
                oldPoster = old.Poster;
                // 字段锁：手工修正过的值不被站点数据打回。演员侧早有同机制，影片侧此前没有，
                // 于是任何一次重刮（单片重刮、retry-all、死号复查窗口）都会把改对的
                // 标题/演员/发行日无条件冲掉，而批前备份只能整库回滚，救不了单条。
                var locked = new HashSet<string>(old.LockedFields ?? [], StringComparer.Ordinal);
                var mergedTags = locked.Contains("tags")
                    ? old.Tags
                    : old.Tags.Concat(tags).Where(t => t.Length > 0).Distinct().ToArray();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE movies SET title=$title, year=$year, director=$director,
                        cast=$cast, company=$company, series=$series,
                        original_title=$original_title, label=$label, source=$source,
                        code=$code, release_date=$release_date, duration=$duration,
                        rating=$rating, review=$review, comment=$comment, poster=$poster, thumb=$thumb WHERE id=$id
                    """;
                BindInput(conn, cmd, new MovieInput(
                    locked.Contains("title") ? old.Title : lk.Title,
                    locked.Contains("year") ? old.Year : lk.Year,
                    locked.Contains("director") ? old.Director : lk.Director,
                    locked.Contains("cast") ? old.Cast : lk.Cast,
                    locked.Contains("company") ? old.Company : lk.Company,
                    locked.Contains("series") ? old.Series : lk.Series,
                    locked.Contains("code") ? old.Code : lk.Code,
                    locked.Contains("releaseDate") ? old.ReleaseDate : lk.ReleaseDate,
                    locked.Contains("duration") ? old.Duration : lk.Duration,
                    old.Rating, old.Review, mergedTags, old.Poster,
                    locked.Contains("originalTitle") ? old.OriginalTitle : lk.OriginalTitle,
                    locked.Contains("label") ? old.Label : lk.Label,
                    locked.Contains("source") ? old.Source : lk.Source,
                    old.Comment));
                cmd.Parameters["$thumb"].Value = old.Thumb;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
                ReplaceTags(conn, id, mergedTags);
                // 关联表跟「实际落库的 cast」同步，而不是跟刮削结果同步，锁定 cast 时才不会写入站点值
                ReplaceActors(conn, id, cmd.Parameters["$cast"].Value as string);
                tx.Commit();
                updated = true;
            }
            if (id < 0) return new ScrapeAutoResult(false, q, lk.Title, "入库失败", 0, 0, false, -1);
            // 自动打标规则（P2-3）：入库/更新后按条件引擎补标签/系列，尊重字段锁，失败不阻塞刮削
            try { ApplyAutoRules(conn, id); } catch (Exception ex) { Log.Info("自动打标失败：" + RootMsg(ex)); }
            // 刮削溯源：把字段来源映射与各站抓取报告落到 movies 行（列不进列表 DTO，避免 14000 级别下列表膨胀）
            if (lk.FieldSources.Length > 2 || lk.ScrapeReport.Length > 2)
            {
                using var srcCmd = conn.CreateCommand();
                srcCmd.CommandText = "UPDATE movies SET field_sources=$fs, scrape_report=$sr WHERE id=$id";
                srcCmd.Parameters.AddWithValue("$fs", lk.FieldSources);
                srcCmd.Parameters.AddWithValue("$sr", lk.ScrapeReport);
                srcCmd.Parameters.AddWithValue("$id", id);
                srcCmd.ExecuteNonQuery();
            }
            // 封面落盘（base64 解码 + 缩略图生成，全程用自己的连接）与剧照下载（网络，内部并发 6）
            // 互不依赖，并行跑。AddSamplesAsync 留在当前线程独占 conn——SqliteConnection
            // 不是线程安全的，两个任务共用一个连接会炸。
            var coverTask = lk.CoverDataUrl.Length > 0 && oldPoster.Length == 0
                ? SaveCoverFromDataUrlAsync(db, id, lk.CoverDataUrl)
                : null;
            var samples = await AddSamplesAsync(conn, id, lk.SampleUrls ?? [], AmaneBase(db), AmaneToken(db), tok);
            var covers = coverTask is not null && await coverTask ? 1 : 0;
            BumpMeta();
            KickActorAutoScrape(db, lk.Cast);
            return new ScrapeAutoResult(true, q, lk.Title, updated ? "已更新同番号条目" : "已入库", samples, covers, updated, id);
        }
        catch (OperationCanceledException) when (tok.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ScrapeAutoResult(false, q, "", RootMsg(ex), 0, 0, false, -1);
        }
    }

    private static int _jobsRunner;
    private const string JobsConcurrencyKey = "scrape_concurrency";
    private const string JobsPausedKey = "scrape_paused";
    private const int DefaultJobsConcurrency = 4;
    private const int MaxJobsConcurrency = 8;

    // 暂停只是 MovieLibrary 侧停止认领，不打断在途请求，也不动 Amane/sidecar 自身的 worker
    private static int _jobsPaused;
    internal static bool JobsPaused => Volatile.Read(ref _jobsPaused) == 1;

    internal static void LoadJobsPaused(Db db) =>
        Volatile.Write(ref _jobsPaused, db.GetSetting(JobsPausedKey, "") == "1" ? 1 : 0);

    internal static void SetJobsPaused(Db db, bool paused)
    {
        Volatile.Write(ref _jobsPaused, paused ? 1 : 0);
        db.SetSetting(JobsPausedKey, paused ? "1" : "0");
    }

    // running 任务的合作式取消入口：任务 id → 取消令牌，只在本进程内有意义
    private static readonly ConcurrentDictionary<int, CancellationTokenSource> _jobCancels = new();

    private static bool CancelToken(CancellationTokenSource cts)
    {
        try { cts.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }

    internal static bool CancelRunningJob(int id) => _jobCancels.TryGetValue(id, out var cts) && CancelToken(cts);

    private static int JobsConcurrency(Db db) =>
        int.TryParse(db.GetSetting(JobsConcurrencyKey, ""), out var n) && n >= 1
            ? Math.Min(n, MaxJobsConcurrency)
            : DefaultJobsConcurrency;

    // 每小时配额：滚动 60 分钟窗口内最多认领的任务数（平滑限速，不是整点突发一批），0=不限（默认，旧行为不变）。
    // 窗口计数基于 scrape_jobs.started_at（认领时落库），重启不清零；满员时 worker 异步等待最老一条滑出窗口。
    private const string HourlyQuotaKey = "scrape_hourly_quota";
    internal const int MaxHourlyQuota = 3600;

    internal static int HourlyQuotaOf(SqliteConnection conn) =>
        int.TryParse(SettingRaw(conn, HourlyQuotaKey), out var n) && n > 0
            ? Math.Min(n, MaxHourlyQuota)
            : 0;

    internal static int HourlyQuota(Db db)
    {
        using var conn = db.Open();
        return HourlyQuotaOf(conn);
    }

    // 返回 0=窗口有空位可认领；>0=需等待的秒数（最老认领滑出窗口的剩余时间，单轮封顶 30s 以响应暂停与配额修改）
    internal static int QuotaWaitSeconds(SqliteConnection conn, int quota)
    {
        if (quota <= 0) return 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COALESCE(strftime('%s', MIN(started_at)) + 3600 - strftime('%s', 'now', 'localtime'), 0)
            FROM scrape_jobs
            WHERE started_at <> '' AND started_at >= datetime('now', 'localtime', '-1 hour')
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.GetInt32(0) < quota) return 0;
        return Math.Clamp(r.GetInt32(1), 1, 30);
    }

    // Amane 侧 worker 池默认 10 并发，串行跑队列等于只用一个槽
    private static void KickJobsRunner(Db db)
    {
        if (JobsPaused) return;
        // 瞬时失败的到期自动重排搭 jobs 轮询（前端每 2 秒 GET /api/scrape/jobs）驱动，内部 30s 节流。
        // 放在 paused 早退之后：暂停期间连扫描都不发生，绝不偷偷重排；resume 端点会再 Kick，届时补跑
        AutoRetryDuePass(db);
        if (Interlocked.CompareExchange(ref _jobsRunner, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(Enumerable.Range(0, JobsConcurrency(db)).Select(_ => Task.Run(() => JobWorkerLoopAsync(db))));
            }
            finally
            {
                Interlocked.Exchange(ref _jobsRunner, 0);
            }
            // 标志清零后再查一次：与提交任务的新插入交错时，插入方与本方总有一边能看到待跑行
            if (JobsPaused) return;
            using var chk = db.Open();
            using var c2 = chk.CreateCommand();
            c2.CommandText = "SELECT 1 FROM scrape_jobs WHERE status IN('queued','running') LIMIT 1";
            if (c2.ExecuteScalar() is not null) KickJobsRunner(db);
            else await ProcessDupJobs(db); // 队列排空：统一处理重复番号挂起任务的剧照补全
        });
    }

    private static async Task JobWorkerLoopAsync(Db db)
    {
        while (!JobsPaused)
        {
            (int id, string code)? claim;
            try
            {
                claim = await ClaimWithQuotaAsync(db);
            }
            catch (Exception ex)
            {
                Log.Info("刮削队列认领失败：" + RootMsg(ex));
                return;
            }
            if (claim is null) return;
            var (id, code) = claim.Value;
            // 本地判重（纯查库，不打站点）：番号已在库 → 挂起为 dup，批次排空后统一查剧照补全。
            // force=1（详情页手动重刮）不延后，仍走完整元数据重刮
            int dupMovie = -1;
            try
            {
                using var dconn = db.Open();
                dupMovie = TryDeferDupJob(dconn, id, code);
            }
            catch (Exception ex)
            {
                Log.Info($"刮削任务 #{id} 判重失败，按正常刮削处理：" + RootMsg(ex));
            }
            if (dupMovie >= 0) continue;
            var cts = new CancellationTokenSource();
            _jobCancels[id] = cts;
            var cancelled = false;
            ScrapeAutoResult res;
            try
            {
                res = await ScrapeAutoAsync(db, code, "", cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                res = new ScrapeAutoResult(false, code, "", "已取消", 0, 0, false, -1);
            }
            catch (Exception ex)
            {
                res = new ScrapeAutoResult(false, code, "", RootMsg(ex), 0, 0, false, -1);
            }
            finally
            {
                _jobCancels.TryRemove(id, out _);
                cts.Dispose();
            }
            try
            {
                if (cancelled) { using var conn = db.Open(); MarkJobCancelled(conn, id); }
                else await FinishJobAsync(db, id, res);
            }
            catch (Exception ex)
            {
                Log.Info($"刮削任务 #{id} 状态写回失败：" + RootMsg(ex));
            }
        }
    }

    // 排队行的单独挂起：认领只看 status='queued'，置成 hold 即被 worker 跳过
    internal static bool ToggleJobHold(SqliteConnection conn, int id)
    {
        using var chk = conn.CreateCommand();
        chk.CommandText = "SELECT status FROM scrape_jobs WHERE id=$id";
        chk.Parameters.AddWithValue("$id", id);
        var st = chk.ExecuteScalar() as string;
        if (st is not "queued" and not "hold") return false;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = st == "queued"
            ? "UPDATE scrape_jobs SET status='hold' WHERE id=$id AND status='queued'"
            : "UPDATE scrape_jobs SET status='queued' WHERE id=$id AND status='hold'";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    // ── 批量刮削的重复番号延后处理 ──────────────────────────────────────────
    // 认领后、网络 lookup 前本地判重：番号已在库 → 任务挂起为 dup（不打站点、不刮元数据），
    // started_at 清回空串把配额槽位退掉（没发生元数据刮削就不该占每小时配额）。
    // 队列排空后由 ProcessDupJobs 统一检查剧照完整性并补全。返回挂起的 movie_id，-1=未挂起。
    internal static int TryDeferDupJob(SqliteConnection conn, int jobId, string code)
    {
        using (var chk = conn.CreateCommand())
        {
            chk.CommandText = "SELECT force FROM scrape_jobs WHERE id=$id AND status='running'";
            chk.Parameters.AddWithValue("$id", jobId);
            var v = chk.ExecuteScalar();
            if (v is null or DBNull || Convert.ToInt64(v) == 1) return -1;
        }
        var existing = FindActiveMovieByCode(conn, NormCode(code));
        if (existing is null) return -1;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status='dup', movie_id=$m, message='重复番号：批次结束后检查剧照', started_at=''
            WHERE id=$id AND status='running' AND force=0
            """;
        cmd.Parameters.AddWithValue("$m", existing.Value.Id);
        cmd.Parameters.AddWithValue("$id", jobId);
        return cmd.ExecuteNonQuery() > 0 ? (int)existing.Value.Id : -1;
    }

    private static int _dupPass;

    // 批次排空后统一处理 dup 任务：pending_samples 非空 → 补下失败剧照；空 → 视为完整跳过。
    // 只拉图不刮元数据，不占每小时配额（与设置页批量补下同口径）；暂停即中止，
    // dup 行持久在库，resume / 下次排空 / 重启后前端轮询踢 runner 都会续跑。幂等：
    // 补下成功后 pending 清空，重复处理只会得到「剧照完整，跳过」。
    internal static async Task ProcessDupJobs(Db db)
    {
        if (Interlocked.CompareExchange(ref _dupPass, 1, 0) != 0) return;
        var touched = false;
        try
        {
            while (!JobsPaused)
            {
                (int job, int movie)? next = null;
                using (var conn = db.Open())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT id, COALESCE(movie_id,-1) FROM scrape_jobs WHERE status='dup' ORDER BY id LIMIT 1";
                    using var r = cmd.ExecuteReader();
                    if (r.Read()) next = (r.GetInt32(0), r.GetInt32(1));
                }
                if (next is null) break;
                await ProcessOneDupJobAsync(db, next.Value.job, next.Value.movie);
                touched = true;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _dupPass, 0);
        }
        if (touched) BumpMeta();
    }

    private static async Task ProcessOneDupJobAsync(Db db, int jobId, int movieId)
    {
        try
        {
            using var conn = db.Open();
            var movie = movieId >= 0 ? GetMovie(conn, movieId) : null;
            if (movie is null)
            {
                MarkDupJobDone(conn, jobId, "", 0, "影片已删除，跳过");
                return;
            }
            if (ReadPendingSamples(conn, movieId).Length == 0)
            {
                MarkDupJobDone(conn, jobId, movie.Title, 0, "剧照完整，跳过");
                return;
            }
            var added = await AddSamplesAsync(conn, movieId, [], AmaneBase(db), AmaneToken(db));
            var remain = ReadPendingSamples(conn, movieId).Length;
            MarkDupJobDone(conn, jobId, movie.Title, added,
                remain > 0 ? $"已补 {added} 张剧照，仍缺 {remain}" : $"已补 {added} 张剧照");
        }
        catch (Exception ex)
        {
            // 补下异常（网络全断等）落 fail 列，用户可见可手动重试；重试再入队时番号仍在库会重新挂 dup
            Log.Info($"挂起任务 #{jobId} 补剧照失败：" + RootMsg(ex));
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE scrape_jobs SET status='fail', message=$m, finished_at=datetime('now','localtime') WHERE id=$id AND status='dup'";
                cmd.Parameters.AddWithValue("$m", "补剧照失败：" + RootMsg(ex));
                cmd.Parameters.AddWithValue("$id", jobId);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
    }

    private static void MarkDupJobDone(SqliteConnection conn, int jobId, string title, int stills, string message)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status='done', title=$t, stills=$s, message=$m, updated=0,
                finished_at=datetime('now','localtime')
            WHERE id=$id AND status='dup'
            """;
        cmd.Parameters.AddWithValue("$t", title);
        cmd.Parameters.AddWithValue("$s", stills);
        cmd.Parameters.AddWithValue("$m", message);
        cmd.Parameters.AddWithValue("$id", jobId);
        cmd.ExecuteNonQuery();
    }

    // 失败列「全部恢复」：与单条 retry 同一套字段重置，fail 与 cancelled 一起回队列；
    // error_kind='not_found'（番号在各站确实查无）不重试，避免每天重刮一批注定落空的死号；
    // 'route_disabled'（该类型路由被清空）是配置问题，重排无意义，恢复路由后由用户手动重刮
    // 死号复查窗口（天）：settings dead_retry_days，默认 7，0 = 永不复查（旧行为）。
    // 存在意义：sidecar 已能把"搜索未命中"(not_found) 与"命中页面解析为空"(parse_error) 拆开，
    // 但 amane 有 6 个爬虫覆写了 fetch（caribbeancom/d2pass/h4610/heyzo/r18dev/theporndb），
    // 它们把 404 与解析失败一律收敛成 return None，这一支上真死号与站点改版仍然同形。
    // 给死号加按天数的复查窗口，避免一次源站改版造成的误判被永久固化。
    internal static int DeadRetryDays(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key='dead_retry_days'";
        var v = cmd.ExecuteScalar();
        if (v is null || v is DBNull) return 7;
        return int.TryParse(v.ToString(), out var d) && d >= 0 ? d : 7;
    }

    internal static int RequeueFailedJobs(SqliteConnection conn)
    {
        var days = DeadRetryDays(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = days > 0
            ? """
              UPDATE scrape_jobs SET status='queued', covers=0, stills=0, message='', error_kind='', finished_at=''
              WHERE status IN('fail','cancelled') AND (
                    error_kind NOT IN('not_found','route_disabled')
                 OR (error_kind='not_found' AND finished_at<>''
                     AND datetime(finished_at) <= datetime('now','localtime','-'||$days||' days')))
              """
            : "UPDATE scrape_jobs SET status='queued', covers=0, stills=0, message='', error_kind='', finished_at='' WHERE status IN('fail','cancelled') AND error_kind NOT IN('not_found','route_disabled')";
        if (days > 0) cmd.Parameters.AddWithValue("$days", days);
        var n = cmd.ExecuteNonQuery();
        // 手动「全部恢复」= 用户主动接管，且瞬时类 fail 行本就全被本方法重排：
        // 自动重试计数整体清零，之后仍失败的任务拿到全新退避预算
        lock (_autoRetryLock) SaveAutoRetryCounts(conn, []);
        return n;
    }

    // UI 已把已取消并入失败计数，故清空 "fail" 一次删两类
    internal static int ClearJobsByStatus(SqliteConnection conn, string st)
    {
        // 行删掉后到期扫描再也见不到它们，同步摘除自动重试登记，防 settings JSON 只增不减
        var ids = new List<string>();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = st == "fail"
                ? "SELECT id FROM scrape_jobs WHERE status IN('fail','cancelled')"
                : "SELECT id FROM scrape_jobs WHERE status=$s";
            if (st != "fail") sel.Parameters.AddWithValue("$s", st);
            using var r = sel.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt32(0).ToString());
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = st == "fail"
            ? "DELETE FROM scrape_jobs WHERE status IN('fail','cancelled')"
            : "DELETE FROM scrape_jobs WHERE status=$s";
        if (st != "fail") cmd.Parameters.AddWithValue("$s", st);
        var removed = cmd.ExecuteNonQuery();
        if (ids.Count > 0)
            lock (_autoRetryLock)
            {
                var counts = LoadAutoRetryCounts(conn);
                if (ids.Any(counts.Remove)) SaveAutoRetryCounts(conn, counts);
            }
        return removed;
    }

    // ── 瞬时失败自动重试（指数退避 + 次数上限）──────────────────────────────
    // 只自动重排 timeout / rate_limited：这两类是"过会儿再试大概率能成"。network 含
    // cloudflare_blocked/ip_banned 等形态，短时间内重发等于加压封禁；parse 是站点改版信号，
    // 几分钟内不会自愈——两者都留给手动「全部恢复」。not_found（死号）与 route_disabled（配置
    // 问题）绝不自动重试，与 RequeueFailedJobs 语义一致（那边还有 dead_retry_days 复查窗口兜底）。
    // 开关 settings auto_retry_transient（"0"=关，缺省开）；每任务上限 settings auto_retry_max（默认 2）。
    // 默认参数刻意保守（每天 200-300 番号小批扩库，自动重试不能变成源站压力放大器）：
    // 每任务最多 2 次、退避 5min→10min（finished_at + 300*2^(n-1) 秒）、到顶后停止自动重试留给手点。
    private static readonly string[] ScrapeTransientKinds = ["timeout", "rate_limited"];
    private const string AutoRetryKey = "auto_retry_transient";
    private const string AutoRetryMaxKey = "auto_retry_max";
    private const int AutoRetryBaseSec = 300;
    // rate_limited 全局冷却：源站开始限流你的那一刻立刻重发大概率还是 429（与 sidecar
    // SIDECAR_HTTP_RETRIES 从 1 改 0 同理），所以不按任务逐条重排，而是把所有瞬时失败的
    // 自动重排窗口整体延后 10 分钟；冷却期内再有 rate_limited 失败会继续顺延窗口
    private const string AutoRetryRlUntilKey = "auto_retry_rl_until";
    private const int AutoRetryRlCooldownSec = 600;
    // 计数落 settings JSON dict {任务id: ±已安排次数}（scrape_jobs 没有 attempts 列，也不加列）：
    // 正数 = 已登记、等到期重排；负数 = 该次重试已放行，预算是否耗尽由 |值| 与 max 比较。
    // 放行时翻负是关键：否则"到顶后仍 fail"的行会被到期扫描再次重排，形成无限循环
    private const string AutoRetryCountsKey = "auto_retry_counts";
    private static readonly object _autoRetryLock = new();
    private static long _autoRetryLastPassMs;

    private static string SettingRaw(SqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string ?? "";
    }

    private static void SetSettingRaw(SqliteConnection conn, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private static bool AutoRetryEnabled(SqliteConnection conn) => SettingRaw(conn, AutoRetryKey) != "0";

    private static int AutoRetryMaxOf(SqliteConnection conn) =>
        int.TryParse(SettingRaw(conn, AutoRetryMaxKey), out var n) && n >= 0 ? n : 2;

    private static Dictionary<string, int> LoadAutoRetryCounts(SqliteConnection conn)
    {
        var raw = SettingRaw(conn, AutoRetryCountsKey);
        if (raw.Length == 0) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, int>>(raw) ?? []; }
        catch { return []; }
    }

    private static void SaveAutoRetryCounts(SqliteConnection conn, Dictionary<string, int> counts) =>
        SetSettingRaw(conn, AutoRetryCountsKey, counts.Count > 0 ? JsonSerializer.Serialize(counts) : "");

    // 失败写回后登记自动重试：瞬时类且预算未耗尽才计数，退避到期由 AutoRetryDuePass 放行。
    // 调用方（FinishJobAsync）刚写完 finished_at，退避基准即此刻
    private static void ScheduleAutoRetry(SqliteConnection conn, int id, string errorKind)
    {
        if (!ScrapeTransientKinds.Contains(errorKind)) return;
        lock (_autoRetryLock)
        {
            if (!AutoRetryEnabled(conn)) return;
            var counts = LoadAutoRetryCounts(conn);
            var key = id.ToString();
            var n = Math.Abs(counts.GetValueOrDefault(key));
            if (n >= AutoRetryMaxOf(conn)) return; // 到顶：停止自动重试，留给手动「全部恢复」
            counts[key] = n + 1;
            SaveAutoRetryCounts(conn, counts);
            if (errorKind == "rate_limited")
                SetSettingRaw(conn, AutoRetryRlUntilKey,
                    DateTimeOffset.Now.AddSeconds(AutoRetryRlCooldownSec).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void ClearAutoRetryCount(SqliteConnection conn, int id)
    {
        lock (_autoRetryLock)
        {
            var counts = LoadAutoRetryCounts(conn);
            if (counts.Remove(id.ToString())) SaveAutoRetryCounts(conn, counts);
        }
    }

    // 到期扫描：只认 counts 里登记过的行——功能启用前的历史 fail 行不动，避免首跑一次性重排风暴。
    // 30s 节流；rate_limited 全局冷却未到期时整批等待（见 AutoRetryRlUntilKey 注释）
    private static void AutoRetryDuePass(Db db)
    {
        var nowMs = Environment.TickCount64;
        if (nowMs - Volatile.Read(ref _autoRetryLastPassMs) < 30_000) return;
        Volatile.Write(ref _autoRetryLastPassMs, nowMs);
        lock (_autoRetryLock)
        {
            using var conn = db.Open();
            if (!AutoRetryEnabled(conn)) return;
            var counts = LoadAutoRetryCounts(conn);
            if (counts.Count == 0) return;
            if (long.TryParse(SettingRaw(conn, AutoRetryRlUntilKey), out var rlUntil) &&
                DateTimeOffset.Now.ToUnixTimeSeconds() < rlUntil) return;
            var max = AutoRetryMaxOf(conn);
            var ids = counts.Keys.Where(k => int.TryParse(k, out _)).ToList();
            if (ids.Count == 0) { SaveAutoRetryCounts(conn, []); return; }
            var now = DateTime.Now;
            var due = new List<int>();
            var prune = new List<string>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = $"SELECT id, status, error_kind, finished_at FROM scrape_jobs WHERE id IN({string.Join(",", ids)})";
                using var r = sel.ExecuteReader();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (r.Read())
                {
                    var id = r.GetInt32(0);
                    var key = id.ToString();
                    seen.Add(key);
                    var status = r.GetString(1);
                    var kind = r.GetString(2);
                    var s = counts.GetValueOrDefault(key);
                    // 在途/待跑行保留登记，等本轮结果出来再由 ScheduleAutoRetry 或下方终态分支处理
                    if (status is "queued" or "running" or "hold") continue;
                    if (status == "fail" && s > 0 && s <= max && ScrapeTransientKinds.Contains(kind))
                    {
                        // finished_at 是触发本次登记的失败时刻；解析不出按早已到期处理
                        var fin = DateTime.TryParse(r.GetString(3), out var f) ? f : DateTime.MinValue;
                        if (now - fin >= TimeSpan.FromSeconds(AutoRetryBaseSec * Math.Pow(2, s - 1))) due.Add(id);
                        continue;
                    }
                    // 终态（成功/取消）或失败类别已非瞬时（如手动重试后变成 not_found）：登记无意义
                    if (status is "done" or "cancelled" || (status == "fail" && !ScrapeTransientKinds.Contains(kind)))
                        prune.Add(key);
                    // fail+瞬时且 s<0 = 预算已放完，保留负数登记，防单条「重试」端点刷新预算绕出死循环
                }
                foreach (var k in counts.Keys)
                    if (!seen.Contains(k)) prune.Add(k); // 行已被单条删除端点移除
            }
            var requeued = 0;
            foreach (var id in due)
            {
                using var cmd = conn.CreateCommand();
                // WHERE 带 status/error_kind 双保险：与手动「全部恢复」或单条重试交错时不重复放行
                cmd.CommandText = """
                    UPDATE scrape_jobs SET status='queued', covers=0, stills=0, message='', error_kind='', finished_at=''
                    WHERE id=$id AND status='fail' AND error_kind IN('timeout','rate_limited')
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                if (cmd.ExecuteNonQuery() > 0)
                {
                    counts[id.ToString()] = -counts[id.ToString()];
                    requeued++;
                }
            }
            foreach (var k in prune) counts.Remove(k);
            if (requeued > 0 || prune.Count > 0) SaveAutoRetryCounts(conn, counts);
            if (requeued > 0) Log.Info($"自动重排 {requeued} 个瞬时失败刮削任务（timeout/rate_limited，每任务上限 {max} 次）");
        }
    }

    // 排队中与无令牌可中断的僵尸 running 行直接落终态；有令牌的 running 由 worker 写回
    internal static void MarkJobCancelled(SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status='cancelled', message='已取消', finished_at=datetime('now','localtime')
            WHERE id=$id AND status IN('queued','hold','running','dup')
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // UPDATE...RETURNING 单语句完成出队与置位，并发 worker 不会认领到同一行
    internal static async Task<(int id, string code)?> ClaimJobAsync(Db db)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status='running', started_at=datetime('now','localtime')
            WHERE id = (SELECT id FROM scrape_jobs WHERE status='queued' ORDER BY id LIMIT 1)
            RETURNING id, code
            """;
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return (r.GetInt32(0), r.GetString(1));
    }

    private static readonly SemaphoreSlim _quotaGate = new(1, 1);

    // 配额检查与认领在同一把锁内完成：多 worker 同时过闸会整体超出配额（最多超并发数），认领串行化后窗口计数才精确
    private static async Task<(int id, string code)?> ClaimWithQuotaAsync(Db db)
    {
        while (!JobsPaused)
        {
            int waitSec;
            await _quotaGate.WaitAsync();
            try
            {
                using var conn = db.Open();
                waitSec = QuotaWaitSeconds(conn, HourlyQuotaOf(conn));
                if (waitSec == 0) return await ClaimJobAsync(db);
            }
            finally { _quotaGate.Release(); }
            await Task.Delay(TimeSpan.FromSeconds(waitSec));
        }
        return null;
    }

    private static async Task FinishJobAsync(Db db, int id, ScrapeAutoResult res)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status=$s, covers=$c, stills=$st, title=$t, message=$m,
                updated=$u, movie_id=$mid, error_kind=$ek, finished_at=datetime('now','localtime') WHERE id=$id AND status='running'
            """;
        cmd.Parameters.AddWithValue("$s", res.Ok ? "done" : "fail");
        cmd.Parameters.AddWithValue("$c", res.Covers);
        cmd.Parameters.AddWithValue("$st", res.Samples);
        cmd.Parameters.AddWithValue("$t", res.Title);
        cmd.Parameters.AddWithValue("$m", res.Message);
        cmd.Parameters.AddWithValue("$u", res.Updated ? 1 : 0);
        cmd.Parameters.AddWithValue("$mid", res.MovieId < 0 ? DBNull.Value : res.MovieId);
        // 成功无错误类别；失败时若未细分（如非 sidecar 路径或异常）归为 unknown，仍可被"全部恢复"重试
        var errorKind = res.Ok ? "" : (res.ErrorKind.Length > 0 ? res.ErrorKind : "unknown");
        cmd.Parameters.AddWithValue("$ek", errorKind);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
        // 自动重试记账：成功清登记；瞬时失败登记退避重排（只有 timeout/rate_limited 会被收下）。
        // cancelled 不走这里（MarkJobCancelled），取消是用户意图，不自动重试
        if (res.Ok) ClearAutoRetryCount(conn, id);
        else ScheduleAutoRetry(conn, id, errorKind);
    }

    // 前端每 2 秒轮询一次，载荷必须与队列长度解耦：活动与失败优先返回，已完成只给最近若干条，
    // 总数与各态计数走一次 GROUP BY，避免批量跑时把整张任务表搬给浏览器。
    internal const int JobsListLimit = 300;

    internal static object BuildJobsPayload(SqliteConnection conn)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT status, COUNT(*) FROM scrape_jobs GROUP BY status";
            using var r = cmd.ExecuteReader();
            while (r.Read()) counts[r.GetString(0)] = r.GetInt32(1);
        }
        var items = new List<object>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, code, status, covers, stills, title, message, updated, movie_id, created_at, finished_at, error_kind
                FROM scrape_jobs
                ORDER BY CASE status WHEN 'running' THEN 0 WHEN 'queued' THEN 1 WHEN 'hold' THEN 2 WHEN 'dup' THEN 3 WHEN 'fail' THEN 4 WHEN 'cancelled' THEN 5 ELSE 6 END, id DESC
                LIMIT $lim
                """;
            cmd.Parameters.AddWithValue("$lim", JobsListLimit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                items.Add(new
                {
                    id = r.GetInt32(0),
                    code = r.GetString(1),
                    status = r.GetString(2),
                    covers = r.GetInt32(3),
                    stills = r.GetInt32(4),
                    title = r.GetString(5),
                    message = r.GetString(6),
                    updated = r.GetInt32(7) == 1,
                    movieId = r.IsDBNull(8) ? (int?)null : r.GetInt32(8),
                    createdAt = r.GetString(9),
                    finishedAt = r.GetString(10),
                    errorKind = r.IsDBNull(11) ? "" : r.GetString(11)
                });
        }
        var running = counts.GetValueOrDefault("running");
        var queued = counts.GetValueOrDefault("queued");
        var hold = counts.GetValueOrDefault("hold");
        var dup = counts.GetValueOrDefault("dup");
        var done = counts.GetValueOrDefault("done");
        // 已取消不单列计数，与失败合并成一个数字（行内仍按 status 区分展示）
        var fail = counts.GetValueOrDefault("fail") + counts.GetValueOrDefault("cancelled");
        int windowCount;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM scrape_jobs WHERE started_at <> '' AND started_at >= datetime('now','localtime','-1 hour')";
            windowCount = Convert.ToInt32(cmd.ExecuteScalar());
        }
        return new
        {
            items,
            paused = JobsPaused,
            counts = new { running, queued, hold, dup, done, fail },
            total = counts.Values.Sum(),
            quota = HourlyQuotaOf(conn),
            windowCount
        };
    }

    private static string PostersDirStatic = "";
    // 演员头像与 posters 同级（{数据目录}/actors，URL /actors/...）：头像命名空间独立，不再混在封面目录里
    internal static string ActorsDirStatic = "";

    private static int _importRunner;

    private static void KickImportRunner(Db db, string postersDir)
    {
        if (Interlocked.CompareExchange(ref _importRunner, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    int id; string root, foldersJson;
                    using (var conn = db.Open())
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT id, root, folders FROM import_jobs WHERE status='running' ORDER BY id LIMIT 1";
                        using var r = cmd.ExecuteReader();
                        if (!r.Read()) return;
                        id = r.GetInt32(0);
                        root = r.GetString(1);
                        foldersJson = r.GetString(2);
                    }
                    RunImportJob(db, postersDir, id, root, foldersJson);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    using var conn = db.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE import_jobs SET status='fail', message=$m, finished_at=datetime('now','localtime') WHERE status='running'";
                    cmd.Parameters.AddWithValue("$m", RootMsg(ex));
                    cmd.ExecuteNonQuery();
                }
                catch { }
            }
            finally
            {
                Interlocked.Exchange(ref _importRunner, 0);
            }
            try
            {
                using var chk = db.Open();
                using var c2 = chk.CreateCommand();
                c2.CommandText = "SELECT 1 FROM import_jobs WHERE status='running' LIMIT 1";
                if (c2.ExecuteScalar() is not null) KickImportRunner(db, postersDir);
            }
            catch { }
        });
    }

    private static void RunImportJob(Db db, string postersDir, int id, string root, string foldersJson)
    {
        string[] folders;
        try { folders = JsonSerializer.Deserialize<string[]>(foldersJson) ?? []; }
        catch { folders = []; }
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var done = 0;
        var errors = new List<string>();
        var status = "done";
        try
        {
            using var conn = db.Open();
            foreach (var folder in folders)
            {
                using (var c = db.Open())
                using (var chk = c.CreateCommand())
                {
                    chk.CommandText = "SELECT cancel FROM import_jobs WHERE id=$id";
                    chk.Parameters.AddWithValue("$id", id);
                    if (chk.ExecuteScalar() is long l && l == 1) { status = "canceled"; break; }
                }
                using (var c = db.Open())
                using (var up = c.CreateCommand())
                {
                    up.CommandText = "UPDATE import_jobs SET current=$cur, done_count=$d, errors=$e WHERE id=$id";
                    up.Parameters.AddWithValue("$cur", Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                    up.Parameters.AddWithValue("$d", done);
                    up.Parameters.AddWithValue("$e", JsonSerializer.Serialize(errors));
                    up.Parameters.AddWithValue("$id", id);
                    up.ExecuteNonQuery();
                }
                var err = ImportOneFolder(db, postersDir, conn, rootFull, folder);
                if (err is null) done++;
                else errors.Add(err);
            }
        }
        catch (Exception ex)
        {
            status = "fail";
            errors.Add(RootMsg(ex));
        }
        using (var fin = db.Open())
        using (var cmd = fin.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE import_jobs SET status=$s, done_count=$d, current='', message=$m, errors=$e,
                    finished_at=datetime('now','localtime') WHERE id=$id
            """;
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$d", done);
            cmd.Parameters.AddWithValue("$m", status switch
            {
                "fail" => errors.LastOrDefault() ?? "导入失败",
                "canceled" => "已取消",
                _ => ""
            });
            cmd.Parameters.AddWithValue("$e", JsonSerializer.Serialize(errors));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        BumpMeta();
    }

    private static string? ImportOneFolder(Db db, string postersDir, SqliteConnection conn, string rootFull, string folder)
    {
        var dir = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        if (Path.GetDirectoryName(dir)?.Replace('\\', '/') != rootFull.Replace('\\', '/'))
            return folder + "：不是扫描根目录的直接子文件夹";
        var imgs = ListImages(dir);
        var nfo = TryParseNfo(dir);
        var samples = ListSampleImages(dir);
        var pool = imgs.Count > 0 ? imgs : samples;
        if (pool.Count == 0) return folder + "：没有图片";
        try
        {
            using var tx = conn.BeginTransaction();
            var folderName = Path.GetFileName(dir);
            var cover = PickCoverSmart(dir, pool, nfo);
            var highlights = samples.Count > 0 && imgs.Count > 0
                ? samples
                : pool.Where(f => f != cover).ToList();
            var input2 = new MovieInput(
                nfo?.Title ?? folderName,
                nfo?.Year,
                nfo?.Director,
                nfo?.Cast,
                nfo?.Company,
                nfo?.Series,
                NormCode(nfo?.Code ?? ParseCode(folderName)),
                nfo?.ReleaseDate,
                nfo?.Duration,
                0,
                nfo?.Plot,
                nfo?.Tags,
                "",
                nfo?.OriginalTitle,
                nfo?.Label,
                null);
            var id = -1;
            try { id = (int)InsertMovie(conn, input2, null); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19 && !string.IsNullOrEmpty(input2.Code))
            {
                var dup = FindActiveMovieByCode(conn, input2.Code);
                return folder + "：番号 " + input2.Code + " 已存在"
                    + (dup is null ? "，已跳过" : $"（影片 #{dup.Value.Id}《{dup.Value.Title}》），已跳过");
            }
            var movieFolder = PosterFolderOf(input2.Code, id);
            var movieDir = Path.Combine(postersDir, movieFolder);
            Directory.CreateDirectory(movieDir);
            var ts = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            var coverExt = Path.GetExtension(cover).ToLowerInvariant();
            var coverName = $"poster_{ts}{coverExt}";
            File.Copy(cover, Path.Combine(movieDir, coverName), true);
            string thumbUrl;
            ulong? phash = null;
            try
            {
                var thumbName = ThumbNameFor(coverName);
                var pc = PrefixCropFor(db, input2.Code);
                phash = MakeThumbnail(Path.Combine(movieDir, coverName), Path.Combine(movieDir, thumbName), pc?.X, pc?.W, pc?.Rot ?? 0);
                thumbUrl = $"/posters/{movieFolder}/" + thumbName;
            }
            catch
            {
                thumbUrl = $"/posters/{movieFolder}/" + coverName;
                phash = ComputePhashFile(Path.Combine(movieDir, coverName));
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE movies SET poster=$poster, thumb=$thumb, phash=$ph WHERE id=$id";
                cmd.Parameters.AddWithValue("$poster", $"/posters/{movieFolder}/" + coverName);
                cmd.Parameters.AddWithValue("$thumb", thumbUrl);
                cmd.Parameters.AddWithValue("$ph", phash is { } pv ? (object)unchecked((long)pv) : DBNull.Value);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            var sort = 0;
            foreach (var img in highlights.Where(f => f != cover))
            {
                var ext = Path.GetExtension(img).ToLowerInvariant();
                var name = $"hl_{ts}_{sort}{ext}";
                File.Copy(img, Path.Combine(movieDir, name), true);
                InsertAttachmentRow(conn, new AttachmentDto(0, id, ext == ".gif" ? "gif" : "image", $"/posters/{movieFolder}/" + name, sort));
                sort++;
            }
            try { ApplyAutoRules(conn, id); } catch { }
            tx.Commit();
            return null;
        }
        catch (Exception ex)
        {
            return folder + "：" + ex.Message;
        }
    }

    private static object ImportJobDto(int id, SqliteDataReader r) => new
    {
        id,
        root = r.GetString(1),
        status = r.GetString(2),
        total = r.GetInt32(3),
        doneCount = r.GetInt32(4),
        current = r.GetString(5),
        message = r.GetString(6),
        errors = JsonErrors(r.GetString(7)),
        createdAt = r.GetString(8),
        finishedAt = r.GetString(9)
    };

    private static string[] JsonErrors(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }

    private static async Task<ScrapeLookupResult> LookupAsync(Db db, string q, string contentType = "", CancellationToken tok = default)
    {
        if (await SidecarActiveAsync(db)) return await SidecarLookupAsync(db, q, contentType, tok);
        return await AmaneLookup(db, q, tok);
    }

    private static async Task<int> AddSamplesAsync(SqliteConnection conn, int id, string[] urls, string amaneBase, string amaneToken, CancellationToken tok = default)
    {
        // 存量 pending（历次下载失败的 URL）并入本轮下载列表：重刮/补录/批量补下都能补旧缺，
        // 即使元数据侧已不再返回这些 URL
        var oldPending = ReadPendingSamples(conn, id);
        var list = urls.Concat(oldPending)
            .Where(u => !string.IsNullOrWhiteSpace(u) && u.StartsWith("http"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (list.Length == 0) return 0;
        var existing = ReadAttachments(conn, id);
        var sort = existing.Length;
        // savedUrls 只含已落库附件；downloaded 是它的可变副本，兼做本轮尝试去重（两者不能共用，否则失败 URL 会被自己挤掉）
        var savedUrls = new HashSet<string>(existing.Select(a => a.SourceUrl).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
        var downloaded = new HashSet<string>(savedUrls, StringComparer.OrdinalIgnoreCase);
        string? code;
        using (var cq = conn.CreateCommand())
        {
            cq.CommandText = "SELECT code FROM movies WHERE id=$id";
            cq.Parameters.AddWithValue("$id", id);
            code = cq.ExecuteScalar() as string;
        }
        var folder = PosterFolderOf(code, id);
        var dir = Path.Combine(PostersDirStatic, folder);
        Directory.CreateDirectory(dir);
        // 重复剧照检测按文件尺寸初筛：只有尺寸与已有文件撞上时才读盘算 SHA1。
        // 原实现对目录内每个文件无条件 ReadAllBytes+SHA1，重刮已有影片时白读几 MB 纯 IO；
        // 而 FileInfo.Length 只取元数据，尺寸相同是小概率事件，绝大多数调用零读盘。
        var filesBySize = new Dictionary<long, List<string>>();
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            long len;
            try { len = new FileInfo(f).Length; } catch { continue; }
            if (!filesBySize.TryGetValue(len, out var fl)) filesBySize[len] = fl = [];
            fl.Add(f);
        }
        var hashesBySize = new Dictionary<long, HashSet<string>>();
        // 同尺寸集合内含本次新落盘的哈希，故本批下载的多张图之间仍互相去重（与原行为等价）
        HashSet<string> HashesFor(long size)
        {
            if (hashesBySize.TryGetValue(size, out var s)) return s;
            s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (filesBySize.TryGetValue(size, out var fl))
                foreach (var f in fl)
                    try { s.Add(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(f)))); } catch { }
            hashesBySize[size] = s;
            return s;
        }
        var added = 0;
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failed = new List<string>();
        var pending = list.Where(u => downloaded.Add(u)).ToArray();
        using var sem = new SemaphoreSlim(6);
        var fetches = pending.Select(async u =>
        {
            await sem.WaitAsync(tok);
            try
            {
                if (u.StartsWith(amaneBase, StringComparison.OrdinalIgnoreCase))
                    return (u, bytes: (byte[]?)await AmaneGetBytesAsync(u, amaneToken, tok));
                // sidecar /v1/image 同为回环代理地址，无 token 直取；非回环外链维持不下载
                if (Uri.TryCreate(u, UriKind.Absolute, out var uu) && IsLoopbackHost(uu.Host))
                    return (u, bytes: (await DownloadRemoteImage(u)).bytes);
                return (u, bytes: (byte[]?)[]);
            }
            catch (OperationCanceledException) when (tok.IsCancellationRequested) { throw; }
            catch { return (u, bytes: (byte[]?)null); }
            finally { sem.Release(); }
        });
        var fetched = await Task.WhenAll(fetches);
        foreach (var (u, bytes) in fetched)
        {
            tok.ThrowIfCancellationRequested();
            // 失败（超时/限流/非回环外链跳过）记账：未成功的 URL 进 pending 清单，等重刮或批量补下自动重试
            if (bytes is null || bytes.Length == 0) { failed.Add(u); continue; }
            // 同图（内容哈希重复）已存在视为已解决：再下也还是跳过，不留 pending
            if (!HashesFor(bytes.Length).Add(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)))) { resolved.Add(u); continue; }
            var ext = ExtFromBytes(bytes);
            var name = $"hl_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{sort}{ext}";
            await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes);
            InsertAttachmentRow(conn, new AttachmentDto(0, id, ext == ".gif" ? "gif" : "image", $"/posters/{folder}/" + name, sort, u));
            sort++;
            added++;
            resolved.Add(u);
        }
        // 新 pending = (旧 pending ∪ 本轮失败) − 本轮已解决 − 已落附件的 URL；全部成功写回 '[]'。
        // 取消（tok）抛异常时不落账：旧 pending 原样保留，下次补下仍在
        WritePendingSamples(conn, id, MergePendingSamples(oldPending, failed, resolved, savedUrls));
        return added;
    }

    // ===== 缺失剧照记账：movies.pending_samples（JSON URL 数组）=====
    internal static string[] ParsePendingList(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }

    internal static string[] ReadPendingSamples(SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT pending_samples FROM movies WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        return ParsePendingList(cmd.ExecuteScalar() as string ?? "");
    }

    private static void WritePendingSamples(SqliteConnection conn, int id, string[] pending)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET pending_samples=$p WHERE id=$id";
        cmd.Parameters.AddWithValue("$p", pending.Length == 0 ? "[]" : JsonSerializer.Serialize(pending));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // 纯函数供单测直调：新 pending = (旧 ∪ 失败) − 已解决 − 已落库，保序去重、只留 http URL
    internal static string[] MergePendingSamples(string[] oldPending, IEnumerable<string> failed, IEnumerable<string> resolved, IEnumerable<string> saved)
    {
        var drop = new HashSet<string>(resolved, StringComparer.OrdinalIgnoreCase);
        foreach (var u in saved) if (u.Length > 0) drop.Add(u);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var u in oldPending.Concat(failed))
            if (u.StartsWith("http") && !drop.Contains(u) && seen.Add(u)) result.Add(u);
        return result.ToArray();
    }

    internal static List<int> PendingSampleMovieIds(SqliteConnection conn)
    {
        var ids = new List<int>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM movies WHERE deleted_at IS NULL AND pending_samples NOT IN('', '[]') ORDER BY id";
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt32(0));
        return ids;
    }

    // ===== 批量补下缺失剧照：与 StartRegenThumbs 同款后台任务壳（Interlocked 单例、自带连接、进度轮询）=====
    // 只重新下载图片、不动元数据，不走 scrape_jobs 也不占每小时配额；影片间串行、片内沿用并发 6
    private static int _samplesRetryRunning, _samplesRetryTotal, _samplesRetryDone, _samplesRetryAdded;
    private static string _samplesRetryStartedAt = "", _samplesRetryFinishedAt = "";

    internal static object SamplesRetryStatus => new
    {
        running = Volatile.Read(ref _samplesRetryRunning) == 1,
        total = _samplesRetryTotal,
        done = _samplesRetryDone,
        added = _samplesRetryAdded,
        startedAt = _samplesRetryStartedAt,
        finishedAt = _samplesRetryFinishedAt,
    };

    internal static (bool started, int total) StartSamplesRetry(Db db)
    {
        List<int> ids;
        using (var conn = db.Open()) ids = PendingSampleMovieIds(conn);
        if (Volatile.Read(ref _samplesRetryRunning) == 1) return (false, Volatile.Read(ref _samplesRetryTotal));
        if (ids.Count == 0) return (false, 0);
        if (Interlocked.CompareExchange(ref _samplesRetryRunning, 1, 0) != 0) return (false, Volatile.Read(ref _samplesRetryTotal));
        _samplesRetryTotal = ids.Count;
        _samplesRetryDone = 0;
        _samplesRetryAdded = 0;
        _samplesRetryStartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        _samplesRetryFinishedAt = "";
        _ = Task.Run(async () =>
        {
            var added = 0;
            try
            {
                var amaneBase = AmaneBase(db);
                var amaneToken = AmaneToken(db);
                // 自带连接：请求作用域的那个在 POST 返回后就没了；逐片串行复用（顺序访问，非并发）
                using var conn = db.Open();
                foreach (var id in ids)
                {
                    try { added += await AddSamplesAsync(conn, id, [], amaneBase, amaneToken); }
                    catch (Exception ex) { Log.Info($"补下影片 #{id} 剧照失败：" + RootMsg(ex)); }
                    _samplesRetryAdded = added;
                    Interlocked.Increment(ref _samplesRetryDone);
                }
            }
            catch (Exception ex) { Log.Error("批量补下剧照失败", ex); }
            finally
            {
                _samplesRetryFinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                Interlocked.Exchange(ref _samplesRetryRunning, 0);
                Log.Info($"批量补下剧照完成：{added} 张（共 {_samplesRetryTotal} 部影片）");
            }
        });
        return (true, ids.Count);
    }

    // 返回是否真正落盘封面：数据 URL 非法/空字节/异常时早退返回 false，调用方据此计数，避免 covers 虚增
    private static async Task<bool> SaveCoverFromDataUrlAsync(Db db, int id, string dataUrl)
    {
        try
        {
            var comma = dataUrl.IndexOf(',');
            if (comma < 0) return false;
            var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            if (bytes.Length == 0) return false;
            var ext = ExtFromBytes(bytes);
            // 先查番号与裁切参数再定目录：封面必须落在规范目录（番号命名）下
            string? code;
            double? mx = null, mw = null;
            int? mr = null;
            using (var cq = db.Open())
            using (var cmd0 = cq.CreateCommand())
            {
                cmd0.CommandText = "SELECT code,crop_x,crop_w,crop_rot FROM movies WHERE id=$id";
                cmd0.Parameters.AddWithValue("$id", id);
                using var cr = cmd0.ExecuteReader();
                if (cr.Read())
                {
                    code = cr.IsDBNull(0) ? null : cr.GetString(0);
                    mx = cr.IsDBNull(1) ? null : cr.GetDouble(1);
                    mw = cr.IsDBNull(2) ? null : cr.GetDouble(2);
                    mr = cr.IsDBNull(3) ? null : cr.GetInt32(3);
                }
                else code = null;
            }
            var folder = PosterFolderOf(code, id);
            var dir = Path.Combine(PostersDirStatic, folder);
            Directory.CreateDirectory(dir);
            var name = $"poster_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
            await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes);
            string thumbUrl;
            ulong? phash = null;
            try
            {
                var ec = EffectiveCrop(mx, mw, mr, db, code);
                var thumbName = ThumbNameFor(name);
                phash = MakeThumbnail(Path.Combine(dir, name), Path.Combine(dir, thumbName), ec.X, ec.W, ec.Rot);
                thumbUrl = $"/posters/{folder}/" + thumbName;
            }
            catch
            {
                thumbUrl = $"/posters/{folder}/" + name;
                phash = ComputePhashFile(Path.Combine(dir, name));
            }
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET poster=$p, thumb=$t, phash=$ph WHERE id=$id";
            cmd.Parameters.AddWithValue("$p", $"/posters/{folder}/" + name);
            cmd.Parameters.AddWithValue("$t", thumbUrl);
            cmd.Parameters.AddWithValue("$ph", phash is { } pv ? (object)unchecked((long)pv) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch { return false; }
    }

}
