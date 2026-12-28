using Xunit;

namespace MovieLibrary.Tests;

// P1-4 每日例程调度器：配置读取/校验与例程执行记账的纯后端单测
public class ScheduleTests
{
    [Fact]
    public void SchedTimeOf_默认与非法回落()
    {
        using var db = new TempDb();
        Assert.Equal("03:00", Api.SchedTimeOf(db.Db));            // 未设置 → 默认
        db.Db.SetSetting("sched_time", "23:59");
        Assert.Equal("23:59", Api.SchedTimeOf(db.Db));
        db.Db.SetSetting("sched_time", "24:00");
        Assert.Equal("03:00", Api.SchedTimeOf(db.Db));            // 非法 → 回落默认
        db.Db.SetSetting("sched_time", " 07:30 ");
        Assert.Equal("07:30", Api.SchedTimeOf(db.Db));            // 容忍空白
        db.Db.SetSetting("sched_time", "abc");
        Assert.Equal("03:00", Api.SchedTimeOf(db.Db));
    }

    [Fact]
    public void SchedStepsOf_默认_过滤未知_非法回落()
    {
        using var db = new TempDb();
        Assert.Equal(["enqueue", "samples", "backup"], Api.SchedStepsOf(db.Db));   // 未设置 → 默认三步
        db.Db.SetSetting("sched_steps", """["radar","enqueue"]""");
        Assert.Equal(["radar", "enqueue"], Api.SchedStepsOf(db.Db));
        db.Db.SetSetting("sched_steps", """["enqueue","hack","enqueue","backup"]""");
        Assert.Equal(["enqueue", "backup"], Api.SchedStepsOf(db.Db));              // 未知步骤剔除、去重
        db.Db.SetSetting("sched_steps", "[]");
        Assert.Equal(["enqueue", "samples", "backup"], Api.SchedStepsOf(db.Db));   // 清空 → 回落默认
        db.Db.SetSetting("sched_steps", "not json");
        Assert.Equal(["enqueue", "samples", "backup"], Api.SchedStepsOf(db.Db));   // 损坏 → 回落默认
    }

    [Fact]
    public void SchedStepsOf_subscribe步在白名单且排在enqueue前()
    {
        using var db = new TempDb();
        db.Db.SetSetting("sched_steps", """["enqueue","subscribe","hack"]""");
        Assert.Equal(["subscribe", "enqueue"], Api.SchedStepsOf(db.Db));           // 未知剔除、固定顺序
    }

    [Fact]
    public async Task ScanSubscriptions_空表零扫描不触网()
    {
        using var db = new TempDb();
        var (total, ok, added) = await Api.ScanSubscriptionsAsync(db.Db);
        Assert.Equal((0, 0, 0), (total, ok, added));
        // 建表迁移已跑：subscriptions 表存在且可插行
        db.Exec("INSERT INTO subscriptions(kind, name) VALUES('actor','测试演员')");
        db.Exec("INSERT INTO subscriptions(kind, name) VALUES('actor','测试演员') ON CONFLICT(kind, name) DO UPDATE SET enabled=1");
        using var conn = db.Open();
        using var c = conn.CreateCommand();
        c.CommandText = "SELECT COUNT(*) FROM subscriptions";
        Assert.Equal(1L, (long)c.ExecuteScalar()!);                                // upsert 不重复建行
    }

    [Fact]
    public async Task RunDailyRoutine_备份步骤_记账进日志()
    {
        using var db = new TempDb();
        db.Db.SetSetting("auto_backup_keep", "90");       // 共享临时目录，放宽裁剪避免误删其它测试产物
        db.Db.SetSetting("sched_steps", """["backup"]""");
        var entry = await Api.RunDailyRoutineAsync(db.Db, "manual");

        Assert.Equal("manual", (string)entry["trigger"]!);
        var steps = entry["steps"]!.AsArray();
        Assert.Single(steps);
        Assert.Equal("backup", (string)steps[0]!["step"]!);
        Assert.True((bool)steps[0]!["ok"]!);

        // sched_log 落了同一条记录（最新在前）
        var log = System.Text.Json.Nodes.JsonNode.Parse(db.Db.GetSetting("sched_log", ""))!.AsArray();
        Assert.Single(log);
        Assert.Equal("manual", (string)log[0]!["trigger"]!);

        // 再跑一次：日志最新在前，共两条
        await Api.RunDailyRoutineAsync(db.Db, "schedule");
        log = System.Text.Json.Nodes.JsonNode.Parse(db.Db.GetSetting("sched_log", ""))!.AsArray();
        Assert.Equal(2, log.Count);
        Assert.Equal("schedule", (string)log[0]!["trigger"]!);
    }
}
