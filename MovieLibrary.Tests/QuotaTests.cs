using Xunit;

namespace MovieLibrary.Tests;

public class QuotaTests
{
    private static void InsertJob(Microsoft.Data.Sqlite.SqliteConnection conn, string code, string status, string startedAtAgo)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = startedAtAgo.Length > 0
            ? "INSERT INTO scrape_jobs(code, status, started_at) VALUES($c, $s, datetime('now','localtime',$ago))"
            : "INSERT INTO scrape_jobs(code, status) VALUES($c, $s)";
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$s", status);
        if (startedAtAgo.Length > 0) cmd.Parameters.AddWithValue("$ago", startedAtAgo);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void HourlyQuota_未设为不限_解析钳制()
    {
        using var db = new TempDb();
        Assert.Equal(0, Api.HourlyQuota(db.Db));               // 未设置 = 不限（旧行为）
        db.Db.SetSetting("scrape_hourly_quota", "300");
        Assert.Equal(300, Api.HourlyQuota(db.Db));
        db.Db.SetSetting("scrape_hourly_quota", "99999");
        Assert.Equal(Api.MaxHourlyQuota, Api.HourlyQuota(db.Db)); // 超上限钳到 3600
        db.Db.SetSetting("scrape_hourly_quota", "-5");
        Assert.Equal(0, Api.HourlyQuota(db.Db));               // 负数视为不限
        db.Db.SetSetting("scrape_hourly_quota", "abc");
        Assert.Equal(0, Api.HourlyQuota(db.Db));               // 非法值视为不限
    }

    [Fact]
    public void QuotaWaitSeconds_配额为0恒直通()
    {
        using var db = new TempDb();
        using var conn = db.Db.Open();
        InsertJob(conn, "ABP-340", "done", "-5 minutes");
        InsertJob(conn, "ABP-341", "done", "-5 minutes");
        Assert.Equal(0, Api.QuotaWaitSeconds(conn, 0));
    }

    [Fact]
    public void QuotaWaitSeconds_窗口未满为0_满员返回等待_窗口外不计()
    {
        using var db = new TempDb();
        using var conn = db.Db.Open();
        InsertJob(conn, "ABP-340", "done", "-5 minutes");
        InsertJob(conn, "ABP-341", "fail", "-10 minutes");
        InsertJob(conn, "ABP-342", "done", "-2 hours");        // 滑出窗口，不计入
        Assert.Equal(0, Api.QuotaWaitSeconds(conn, 3));        // 2 < 3 有空位
        var wait = Api.QuotaWaitSeconds(conn, 2);              // 满员：最老 -10min 约 50 分钟后滑出
        Assert.InRange(wait, 1, 30);                           // 单轮封顶 30s
    }

    [Fact]
    public void QuotaWaitSeconds_迁移前旧行started_at为空不计入()
    {
        using var db = new TempDb();
        using var conn = db.Db.Open();
        InsertJob(conn, "ABP-340", "done", "");                // 旧行：started_at 默认空串
        Assert.Equal(0, Api.QuotaWaitSeconds(conn, 1));
    }

    [Fact]
    public async Task ClaimJob_写started_at_计入滚动窗口()
    {
        using var db = new TempDb();
        using (var conn = db.Db.Open()) InsertJob(conn, "MISM-459", "queued", "");
        var claim = await Api.ClaimJobAsync(db.Db);
        Assert.NotNull(claim);
        Assert.Equal("MISM-459", claim!.Value.code);
        using var c2 = db.Db.Open();
        using var chk = c2.CreateCommand();
        chk.CommandText = "SELECT status, started_at FROM scrape_jobs WHERE id=$id";
        chk.Parameters.AddWithValue("$id", claim.Value.id);
        using var r = chk.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("running", r.GetString(0));
        Assert.False(string.IsNullOrEmpty(r.GetString(1)));    // 认领时刻已落库
        Assert.InRange(Api.QuotaWaitSeconds(c2, 1), 1, 30);    // 刚认领 1 条 → 配额 1 已满
        Assert.Equal(0, Api.QuotaWaitSeconds(c2, 2));          // 配额 2 仍有空位
    }
}
