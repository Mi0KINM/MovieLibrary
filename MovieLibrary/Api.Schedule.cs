using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MovieLibrary;

// ── 每日例程调度器（P1-4）─────────────────────────────────────────────────
// 每天定点把既有后台能力串成一条例程：雷达落池 → 池入队 → 补剧照 → 在线备份 → 只读体检。
// 只做编排与记账，每一步都复用现有实现（FetchDiscoverAsync/EnqueuePool/StartSamplesRetry/
// RunAutoBackup/RunLibraryCheckup），不新增任何刮削或写库逻辑。
// 配置全部存 settings（sched_* 键），默认关闭；触发判定与自动备份同款：后台循环每分钟检查，
// 当日未跑过且当前时刻落在 [设定时间, 设定时间+2h] 窗口内才触发（错过窗口的当天不补跑，
// 避免用户中午开机时突然被凌晨的例程灌一批任务）。
public static partial class Api
{
    private const string SchedEnabledKey = "sched_enabled";
    private const string SchedTimeKey = "sched_time";
    private const string SchedStepsKey = "sched_steps";
    private const string SchedRadarLimitKey = "sched_radar_limit";
    private const string SchedLastKey = "sched_last";
    private const string SchedLogKey = "sched_log";
    private const int SchedLogKeep = 20;
    private static readonly string[] SchedStepAll = ["radar", "subscribe", "enqueue", "samples", "backup", "checkup"];
    private static readonly string[] SchedStepDefault = ["enqueue", "samples", "backup"];
    private static readonly Regex SchedTimeRx = new(@"^([01]\d|2[0-3]):[0-5]\d$", RegexOptions.Compiled);
    private static int _routineRunning;

    private record ScheduleConfigInput(bool? Enabled, string? Time, string[]? Steps, int? RadarLimit);

    internal static string SchedTimeOf(Db db)
    {
        var t = db.GetSetting(SchedTimeKey, "03:00").Trim();
        return SchedTimeRx.IsMatch(t) ? t : "03:00";
    }

    internal static List<string> SchedStepsOf(Db db)
    {
        try
        {
            var arr = JsonNode.Parse(db.GetSetting(SchedStepsKey, ""))?.AsArray();
            if (arr is null) return [.. SchedStepDefault];
            var list = arr.Select(n => n?.GetValue<string>() ?? "")
                .Where(s => SchedStepAll.Contains(s))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => Array.IndexOf(SchedStepAll, s))   // 读侧也按固定顺序：手改库/旧数据同样保证执行顺序
                .ToList();
            return list.Count > 0 ? list : [.. SchedStepDefault];
        }
        catch { return [.. SchedStepDefault]; }
    }

    private static int SchedRadarLimitOf(Db db) =>
        int.TryParse(db.GetSetting(SchedRadarLimitKey, "60"), out var l) ? Math.Clamp(l, 1, 300) : 60;

    private static JsonArray SchedLogOf(Db db)
    {
        try { return JsonNode.Parse(db.GetSetting(SchedLogKey, ""))?.AsArray() ?? []; }
        catch { return []; }
    }

    // 单步执行：返回 (ok, detail)。任何异常都收进来变成 fail 而不是炸掉整条例程。
    private static async Task<(bool ok, string detail)> RunSchedStepAsync(Db db, string step)
    {
        switch (step)
        {
            case "radar":
            {
                var (err, _, codes, _) = await FetchDiscoverAsync(db, "javbus", SchedRadarLimitOf(db));
                if (err is not null) return (false, err);
                if (codes.Count == 0) return (true, "没有新番");
                var (added, inLib, dup) = AddCodesToPool(db, codes, "radar", "例程");
                return (true, $"扫到 {codes.Count} · 入池 {added} · 已在库 {inLib} · 池内重复 {dup}");
            }
            case "subscribe":
            {
                var (total, okCount, added) = await ScanSubscriptionsAsync(db);
                if (total == 0) return (true, "没有启用的订阅");
                return (okCount > 0, $"订阅 {total} · 成功 {okCount} · 新入池 {added}");
            }
            case "enqueue":
            {
                var (rows, enqueued) = EnqueuePool(db, null);
                return (true, rows == 0 ? "没有待入队番号" : $"入队 {enqueued} 条");
            }
            case "samples":
            {
                var (started, total) = StartSamplesRetry(db);
                return (true, started ? $"批量补剧照已启动 · {total} 部待补" : "上一批补剧照仍在进行，跳过");
            }
            case "backup":
            {
                var path = RunAutoBackup(db, force: true);
                return path is not null
                    ? (true, "备份完成 " + Path.GetFileName(path))
                    : (false, "备份失败或被跳过");
            }
            case "checkup":
            {
                var rep = RunLibraryCheckup(db, PostersDirStatic, false);
                var json = System.Text.Json.JsonSerializer.Serialize(rep);
                return (true, json.Length > 400 ? json[..400] + "…" : json);
            }
            default:
                return (false, "未知步骤");
        }
    }

    // 跑一遍完整例程并把结果记进 sched_log（最新在前，保留 SchedLogKeep 条）。
    // 调用方负责 Interlocked 占坑；trigger = "schedule"（定时）或 "manual"（设置页立即运行）。
    internal static async Task<JsonObject> RunDailyRoutineAsync(Db db, string trigger)
    {
        var t0 = DateTime.Now;
        var results = new JsonArray();
        foreach (var step in SchedStepsOf(db))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool ok; string detail;
            try { (ok, detail) = await RunSchedStepAsync(db, step); }
            catch (Exception e) { ok = false; detail = e.Message; }
            sw.Stop();
            results.Add(new JsonObject { ["step"] = step, ["ok"] = ok, ["detail"] = detail, ["ms"] = sw.ElapsedMilliseconds });
        }
        var entry = new JsonObject
        {
            ["at"] = t0.ToString("yyyy-MM-dd HH:mm:ss"),
            ["trigger"] = trigger,
            ["steps"] = results
        };
        try
        {
            var log = SchedLogOf(db);
            log.Insert(0, JsonNode.Parse(entry.ToJsonString()));
            while (log.Count > SchedLogKeep) log.RemoveAt(log.Count - 1);
            db.SetSetting(SchedLogKey, log.ToJsonString());
        }
        catch (Exception e) { Log.Warn("例程日志写入失败：" + e.Message); }
        return entry;
    }

    internal static void StartScheduleLoop(Db db) => _ = Task.Run(async () =>
    {
        while (true)
        {
            try
            {
                if (db.GetSetting(SchedEnabledKey, "0") == "1")
                {
                    var now = DateTime.Now;
                    var today = now.ToString("yyyy-MM-dd");
                    if (db.GetSetting(SchedLastKey, "") != today
                        && TimeSpan.TryParseExact(SchedTimeOf(db), @"hh\:mm", null, out var tod))
                    {
                        var cur = now.TimeOfDay;
                        if (cur >= tod && cur <= tod + TimeSpan.FromHours(2)
                            && Interlocked.CompareExchange(ref _routineRunning, 1, 0) == 0)
                        {
                            // 先占日再跑：例程中途崩掉也不会在窗口内反复重试灌任务
                            db.SetSetting(SchedLastKey, today);
                            try { await RunDailyRoutineAsync(db, "schedule"); }
                            finally { Interlocked.Exchange(ref _routineRunning, 0); }
                        }
                    }
                }
            }
            catch (Exception e) { Log.Warn("例程调度循环异常：" + e.Message); }
            await Task.Delay(TimeSpan.FromMinutes(1));
        }
    });

    internal static void MapScheduleEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/schedule/config", () => Results.Ok(new
        {
            enabled = db.GetSetting(SchedEnabledKey, "0") == "1",
            time = SchedTimeOf(db),
            steps = SchedStepsOf(db),
            radarLimit = SchedRadarLimitOf(db),
            last = db.GetSetting(SchedLastKey, ""),
            running = Volatile.Read(ref _routineRunning) == 1,
            log = SchedLogOf(db)
        }));

        app.MapPut("/api/schedule/config", (ScheduleConfigInput input) =>
        {
            if (input.Enabled is { } en) db.SetSetting(SchedEnabledKey, en ? "1" : "0");
            if (input.Time is { } t)
            {
                t = t.Trim();
                if (!SchedTimeRx.IsMatch(t)) return Results.BadRequest(new { ok = false, message = "时间格式须为 HH:mm（24 小时制）" });
                db.SetSetting(SchedTimeKey, t);
            }
            if (input.Steps is { } st)
            {
                // 按 SchedStepAll 的固定顺序落库：执行顺序与 UI 展示顺序一致，不随勾选先后变化
                var clean = st.Where(s => SchedStepAll.Contains(s)).Distinct(StringComparer.Ordinal)
                    .OrderBy(s => Array.IndexOf(SchedStepAll, s)).ToArray();
                db.SetSetting(SchedStepsKey, JsonSerializer.Serialize(clean));
            }
            if (input.RadarLimit is { } rl) db.SetSetting(SchedRadarLimitKey, Math.Clamp(rl, 1, 300).ToString());
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/schedule/run", async () =>
        {
            if (Interlocked.CompareExchange(ref _routineRunning, 1, 0) != 0)
                return Results.Json(new { ok = false, message = "例程已在运行中" }, statusCode: 409);
            try { return Results.Ok(await RunDailyRoutineAsync(db, "manual")); }
            finally { Interlocked.Exchange(ref _routineRunning, 0); }
        });
    }
}
