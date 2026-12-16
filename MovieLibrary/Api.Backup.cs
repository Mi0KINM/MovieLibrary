using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// ── 批量刮削安全网：批前在线备份 + 批次度量报告 ────────────────────────────
// 面向"每日 200-300 番号小批纯刮削扩库"的目标：每批开始前把 movies.db 在线备份一份，
// 跑完给一份可核对、可回灌失败的批次报告。备份走 SQLite online backup API
// （SqliteConnection.BackupDatabase，等价于 Python sqlite3.backup()），服务不停、不产 -wal/-shm 半成品。
public static partial class Api
{
    private const string PreBatchBackupKey = "prebatch_backup";     // settings，默认开（缺省视为 "1"）
    private const string PreBatchBackupMinKey = "prebatch_backup_min"; // 触发阈值（番号数），默认 20
    private const int DefaultPreBatchBackupMin = 20;
    private static int _backupInFlight;

    private static bool PreBatchBackupEnabled(Db db) => db.GetSetting(PreBatchBackupKey, "1") != "0";
    private static int PreBatchBackupMin(Db db) =>
        int.TryParse(db.GetSetting(PreBatchBackupMinKey, ""), out var n) && n >= 0 ? n : DefaultPreBatchBackupMin;

    // 批前在线备份：仅当本批番号数达阈值且开关开启时执行；同步跑在插入任务之前，确保备份的是"批前"状态。
    // 只备份 movies.db（元数据是批量刮削的真正风险面），posters 逐文件新写、破坏性低，不在此快照范围。
    // 返回备份文件路径；关闭/未达阈值/并发中/失败均返回 null（失败只记日志，绝不阻断刮削）。
    internal static string? BackupBeforeBatch(Db db, int codeCount)
    {
        if (!PreBatchBackupEnabled(db) || codeCount < PreBatchBackupMin(db)) return null;
        if (Interlocked.CompareExchange(ref _backupInFlight, 1, 0) != 0) return null;
        try
        {
            var dataDir = Path.GetDirectoryName(db.DbPath)!;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var sub = Path.Combine(dataDir, "backups", $"batch-{stamp}");
            Directory.CreateDirectory(sub);
            var dest = Path.Combine(sub, "movies.db");

            using (var src = db.Open())
            using (var dst = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = dest, ForeignKeys = false, Pooling = false }.ToString()))
            {
                dst.Open();
                src.BackupDatabase(dst); // online backup：整库原子复制，含 WAL 内容
                // 备份产物要能当独立单文件库用：折叠 WAL 后切回 DELETE 日志模式，
                // 这样关闭连接时 SQLite 自己清掉 -wal/-shm，不残留半成品（对齐既有备份约定）。
                using (var cp = dst.CreateCommand())
                {
                    cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                    cp.ExecuteNonQuery();
                }
                using (var jm = dst.CreateCommand())
                {
                    jm.CommandText = "PRAGMA journal_mode=DELETE";
                    jm.ExecuteScalar();
                }
            }

            // 完整性校验：备份文件自身 integrity_check，非 ok 则删除并回 null（避免留下坏备份）
            using (var chk = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = dest, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                chk.Open();
                using var c = chk.CreateCommand();
                c.CommandText = "PRAGMA integrity_check";
                var res = c.ExecuteScalar() as string;
                if (!string.Equals(res, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warn("批前备份完整性校验未通过（" + res + "），已丢弃备份");
                    try { File.Delete(dest); } catch { }
                    return null;
                }
            }

            // 随行一份极简 manifest：备份时间、库内影片数、本批番号数，便于事后对账
            long movieCount;
            using (var mc = db.Open())
            using (var c = mc.CreateCommand())
            {
                c.CommandText = "SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL";
                movieCount = Convert.ToInt64(c.ExecuteScalar());
            }
            File.WriteAllText(Path.Combine(sub, "manifest.txt"),
                $"backup_at\t{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}\n" +
                $"source\t{db.DbPath}\n" +
                $"movies\t{movieCount}\n" +
                $"batch_codes\t{codeCount}\n");

            // 末道清理：DELETE 模式下正常不会残留，保险起见扫掉任何 -wal/-shm/-journal，交付单文件备份
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                try { File.Delete(dest + suffix); } catch { }

            Log.Info($"批前备份完成：{dest}（本批 {codeCount} 个番号，库内 {movieCount} 片）");
            return dest;
        }
        catch (Exception ex)
        {
            Log.Warn("批前备份失败，本批继续：" + RootMsg(ex));
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _backupInFlight, 0);
        }
    }

    // 批次报告：从 scrape_jobs 聚合成功率、error_kind 分布、每项耗时 P50/P95、封面/剧照计数、
    // 按站命中率，并列出可回灌的失败番号。供"每日小批"跑完核对，以及把失败清单再喂回队列重试。
    // days>0 时只统计最近 N 天：全历史均值会被老批次稀释，看不出"今天这批"和"某站是不是刚挂了"。
    internal static object BuildScrapeReport(Db db, int days = 0)
    {
        using var conn = db.Open();
        var since = days > 0
            ? DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : "";
        var win = since.Length > 0;
        string W(string prefix) => win ? $" AND {prefix}created_at >= $since" : "";
        void Bind(SqliteCommand c) { if (win) c.Parameters.AddWithValue("$since", since); }

        var byStatus = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT status, COUNT(*) FROM scrape_jobs WHERE 1=1" + W("") + " GROUP BY status";
            Bind(c);
            using var r = c.ExecuteReader();
            while (r.Read()) byStatus[r.GetString(0)] = r.GetInt32(1);
        }

        var byErrorKind = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT error_kind, COUNT(*) FROM scrape_jobs WHERE status IN('fail','cancelled')" + W("") + " GROUP BY error_kind";
            Bind(c);
            using var r = c.ExecuteReader();
            while (r.Read()) byErrorKind[r.IsDBNull(0) ? "unknown" : (r.GetString(0) == "" ? "unknown" : r.GetString(0))] = r.GetInt32(1);
        }

        // 每项墙钟耗时（创建→结束）：done/fail/cancelled 且 finished_at 非空的行；队列等待也计入，反映真实吞吐
        var wall = new List<double>();
        double coversTotal = 0, stillsTotal = 0;
        int doneCount = byStatus.GetValueOrDefault("done");
        using (var c = conn.CreateCommand())
        {
            c.CommandText = """
                SELECT created_at, finished_at, covers, stills FROM scrape_jobs
                WHERE status IN('done','fail','cancelled') AND finished_at <> ''
                """ + W("") ;
            Bind(c);
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                var ms = JobLatencyMs(r.GetString(0), r.GetString(1));
                if (ms >= 0) wall.Add(ms);
                coversTotal += r.GetInt32(2);
                stillsTotal += r.GetInt32(3);
            }
        }

        // 纯刮削耗时与按站命中：都出自 movies.scrape_report，一次扫描同时喂两组指标。
        // scrapeMs 不含队列等待与图片下载，看站点侧快慢；按站聚合是调 routes 与判断
        // 站点 cookie 是否失效（成功率突然归零）的直接依据——数据早就落库了，此前没被汇总。
        var scrapeMs = new List<double>();
        var sites = new Dictionary<string, SiteTally>(StringComparer.Ordinal);
        using (var c = conn.CreateCommand())
        {
            c.CommandText = """
                SELECT m.scrape_report FROM movies m
                JOIN scrape_jobs j ON j.movie_id = m.id AND j.status = 'done'
                WHERE m.scrape_report <> '{}'
                """ + W("j.");
            Bind(c);
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                try
                {
                    using var doc = JsonDocument.Parse(r.GetString(0));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("totalMs", out var tm) && tm.ValueKind == JsonValueKind.Number)
                        scrapeMs.Add(tm.GetDouble());
                    if (!root.TryGetProperty("perSite", out var ps) || ps.ValueKind != JsonValueKind.Array) continue;
                    foreach (var e in ps.EnumerateArray())
                    {
                        var site = e.TryGetProperty("site", out var sn) ? sn.GetString() ?? "" : "";
                        if (site.Length == 0) continue;
                        var status = e.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                        // unregistered = 该站不属这个内容类型，压根没发请求，不能计入分母
                        if (status == "unregistered") continue;
                        if (!sites.TryGetValue(site, out var t)) sites[site] = t = new SiteTally();
                        t.Queried++;
                        if (status == "ok") t.Ok++;
                        else if (status == "empty") t.Empty++;
                        else
                        {
                            t.Error++;
                            var reason = e.TryGetProperty("reason", out var rs) ? rs.GetString() ?? "" : "";
                            if (reason.Length > 0) t.Reasons[reason] = t.Reasons.GetValueOrDefault(reason) + 1;
                        }
                        if (e.TryGetProperty("ms", out var msEl) && msEl.ValueKind == JsonValueKind.Number)
                            t.Ms.Add(msEl.GetDouble());
                    }
                }
                catch { }
            }
        }

        var finished = doneCount + byStatus.GetValueOrDefault("fail") + byStatus.GetValueOrDefault("cancelled");
        var hitRate = finished > 0 ? Math.Round((double)doneCount / finished * 100, 1) : 0.0;

        // 失败可回灌清单：排除 not_found（死号）与 route_disabled（路由禁用，属配置问题）；连同全部失败行供人工核对，截断防大
        var retryableCodes = new List<string>();
        var failedItems = new List<object>();
        using (var c = conn.CreateCommand())
        {
            c.CommandText = """
                SELECT code, error_kind, message FROM scrape_jobs
                WHERE status IN('fail','cancelled')
                """ + W("") + " ORDER BY id DESC LIMIT 500";
            Bind(c);
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                var code = r.GetString(0);
                var ek = r.IsDBNull(1) ? "unknown" : (r.GetString(1) == "" ? "unknown" : r.GetString(1));
                failedItems.Add(new { code, errorKind = ek, message = r.IsDBNull(2) ? "" : r.GetString(2) });
                if (ek != "not_found" && ek != "route_disabled") retryableCodes.Add(code);
            }
        }

        return new
        {
            window = new { days, since },
            totals = new
            {
                all = byStatus.Values.Sum(),
                queued = byStatus.GetValueOrDefault("queued"),
                running = byStatus.GetValueOrDefault("running"),
                hold = byStatus.GetValueOrDefault("hold"),
                done = doneCount,
                fail = byStatus.GetValueOrDefault("fail"),
                cancelled = byStatus.GetValueOrDefault("cancelled")
            },
            finished,
            hitRate,
            errorKinds = byErrorKind,
            wallMs = Percentiles(wall),
            scrapeMs = Percentiles(scrapeMs),
            covers = new { total = (int)coversTotal, avgPerDone = doneCount > 0 ? Math.Round(coversTotal / doneCount, 2) : 0 },
            stills = new { total = (int)stillsTotal, avgPerDone = doneCount > 0 ? Math.Round(stillsTotal / doneCount, 2) : 0 },
            // 按查询量降序：最常被打的站排前面，命中率异常一眼能看到
            sites = sites.OrderByDescending(kv => kv.Value.Queried).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new
                {
                    site = kv.Key,
                    queried = kv.Value.Queried,
                    ok = kv.Value.Ok,
                    empty = kv.Value.Empty,
                    error = kv.Value.Error,
                    hitRate = Math.Round((double)kv.Value.Ok / kv.Value.Queried * 100, 1),
                    ms = Percentiles(kv.Value.Ms),
                    reasons = kv.Value.Reasons.OrderByDescending(r => r.Value).Take(5)
                        .ToDictionary(r => r.Key, r => r.Value)
                }).ToList(),
            retryable = retryableCodes.Count,
            retryableCodes,
            failedItems
        };
    }

    private sealed class SiteTally
    {
        public int Queried, Ok, Empty, Error;
        public List<double> Ms = [];
        public Dictionary<string, int> Reasons = new(StringComparer.Ordinal);
    }

    // created_at / finished_at 均为 datetime('now','localtime') 的 "yyyy-MM-dd HH:mm:ss"；任一无效返回 -1
    private static double JobLatencyMs(string created, string finished)
    {
        if (!DateTime.TryParseExact(created, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var a)) return -1;
        if (!DateTime.TryParseExact(finished, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var b)) return -1;
        var ms = (b - a).TotalMilliseconds;
        return ms < 0 ? -1 : ms;
    }

    private static object Percentiles(List<double> xs)
    {
        if (xs.Count == 0) return new { sample = 0 };
        xs.Sort();
        double At(double p) => xs.Count == 1 ? xs[0] : xs[(int)Math.Round(p * (xs.Count - 1))];
        return new
        {
            sample = xs.Count,
            avg = Math.Round(xs.Average(), 1),
            p50 = Math.Round(At(0.50), 1),
            p95 = Math.Round(At(0.95), 1),
            max = Math.Round(xs[^1], 1)
        };
    }

    // 端点注册（由 Api.MapAll 调用；这里独立成方法便于按 partial 组织）
    internal static void MapBatchEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/scrape/report", (int? days) => Results.Ok(BuildScrapeReport(db, days is > 0 and <= 3650 ? days.Value : 0)));
    }
}
