using System.Text.Json;
using Xunit;

namespace MovieLibrary.Tests;

public class JobsTests : IDisposable
{
    private readonly TempDb _db = new();

    public void Dispose() => _db.Dispose();

    private void Seed(string status, int n, int? firstId = null)
    {
        using var conn = _db.Open();
        for (var i = 0; i < n; i++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = firstId is null
                ? "INSERT INTO scrape_jobs(code,status,movie_id) VALUES($c,$s,$m)"
                : "INSERT INTO scrape_jobs(id,code,status,movie_id) VALUES($id,$c,$s,$m)";
            if (firstId is not null) cmd.Parameters.AddWithValue("$id", firstId.Value + i);
            cmd.Parameters.AddWithValue("$c", status + "-" + i);
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$m", status == "done" ? 7 : (object)DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    private JsonElement Payload()
    {
        using var conn = _db.Open();
        return JsonSerializer.SerializeToElement(Api.BuildJobsPayload(conn));
    }

    [Fact]
    public void 空队列返回空列表与零计数()
    {
        var p = Payload();
        Assert.Empty(p.GetProperty("items").EnumerateArray());
        Assert.Equal(0, p.GetProperty("total").GetInt32());
        var c = p.GetProperty("counts");
        Assert.Equal(0, c.GetProperty("running").GetInt32());
        Assert.Equal(0, c.GetProperty("done").GetInt32());
    }

    [Fact]
    public void 计数按状态聚合且与列表长度解耦()
    {
        Seed("running", 2);
        Seed("queued", 3);
        Seed("done", 5);
        Seed("fail", 1);
        var p = Payload();
        var c = p.GetProperty("counts");
        Assert.Equal(2, c.GetProperty("running").GetInt32());
        Assert.Equal(3, c.GetProperty("queued").GetInt32());
        Assert.Equal(5, c.GetProperty("done").GetInt32());
        Assert.Equal(1, c.GetProperty("fail").GetInt32());
        Assert.Equal(11, p.GetProperty("total").GetInt32());
        Assert.Equal(11, p.GetProperty("items").EnumerateArray().Count());
    }

    [Fact]
    public void 列表按活动失败优先再按id倒序()
    {
        Seed("done", 2, 1);    // id 1,2
        Seed("queued", 2, 11); // id 11,12
        Seed("fail", 2, 21);   // id 21,22
        Seed("running", 1, 31);
        var items = Payload().GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(new[] { "running", "queued", "queued", "fail", "fail", "done", "done" },
            items.Select(j => j.GetProperty("status").GetString()).ToArray());
        // 同状态内新任务在前
        Assert.Equal(12, items[1].GetProperty("id").GetInt32());
        Assert.Equal(22, items[3].GetProperty("id").GetInt32());
        Assert.Equal(2, items[5].GetProperty("id").GetInt32());
    }

    [Fact]
    public void 列表条数受上限约束但计数保持全量()
    {
        Seed("done", Api.JobsListLimit + 50);
        var p = Payload();
        Assert.Equal(Api.JobsListLimit, p.GetProperty("items").EnumerateArray().Count());
        Assert.Equal(Api.JobsListLimit + 50, p.GetProperty("counts").GetProperty("done").GetInt32());
        Assert.Equal(Api.JobsListLimit + 50, p.GetProperty("total").GetInt32());
    }

    [Fact]
    public void 截断后仍保留全部活动任务()
    {
        Seed("done", Api.JobsListLimit + 20);
        Seed("running", 3);
        var items = Payload().GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(Api.JobsListLimit, items.Count);
        Assert.Equal(3, items.Count(j => j.GetProperty("status").GetString() == "running"));
        Assert.Equal(Api.JobsListLimit + 23, Payload().GetProperty("total").GetInt32());
    }

    [Fact]
    public void 未完成任务的movieId为空()
    {
        Seed("queued", 1);
        Seed("done", 1);
        var items = Payload().GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("movieId").ValueKind);
        Assert.Equal(7, items[1].GetProperty("movieId").GetInt32());
    }

    [Fact]
    public void 已取消并入失败计数且排在失败之后()
    {
        Seed("fail", 2, 21);
        Seed("cancelled", 3, 31);
        Seed("done", 1, 1);
        var p = Payload();
        var c = p.GetProperty("counts");
        Assert.Equal(5, c.GetProperty("fail").GetInt32());
        Assert.False(c.TryGetProperty("cancelled", out _));
        Assert.Equal(6, p.GetProperty("total").GetInt32());
        Assert.Equal(new[] { "fail", "fail", "cancelled", "cancelled", "cancelled", "done" },
            p.GetProperty("items").EnumerateArray().Select(j => j.GetProperty("status").GetString()).ToArray());
    }

    [Fact]
    public void 全部恢复把失败与已取消一起排回队列()
    {
        Seed("fail", 2, 71);
        Seed("cancelled", 1, 73);
        Seed("done", 1, 74);
        _db.Exec("UPDATE scrape_jobs SET message='刮削失败', finished_at='2026-12-09 10:00:00', covers=3, stills=9 WHERE status IN('fail','cancelled')");
        _db.Exec("UPDATE scrape_jobs SET message='已入库', finished_at='2026-12-09 09:00:00' WHERE status='done'");
        using var conn = _db.Open();
        Assert.Equal(3, Api.RequeueFailedJobs(conn));
        Assert.Equal("queued|queued|queued|done", string.Join("|", _db.Column("SELECT status FROM scrape_jobs ORDER BY id")));
        Assert.Equal("|||已入库", string.Join("|", _db.Column("SELECT message FROM scrape_jobs ORDER BY id")));
        Assert.Equal(1, _db.Column("SELECT finished_at FROM scrape_jobs ORDER BY id").Count(s => s.Length > 0));
        Assert.Equal(0, _db.Column("SELECT covers + stills FROM scrape_jobs WHERE status='queued'").Select(int.Parse).Sum());
        Assert.Equal(0, Payload().GetProperty("counts").GetProperty("fail").GetInt32());
        // 再点一次没有可恢复的行
        Assert.Equal(0, Api.RequeueFailedJobs(conn));
    }

    [Fact]
    public void 清空失败连带清除已取消()
    {
        Seed("fail", 2, 81);
        Seed("cancelled", 1, 83);
        Seed("done", 1, 84);
        using var conn = _db.Open();
        Assert.Equal(3, Api.ClearJobsByStatus(conn, "fail"));
        Assert.Equal("done", string.Join("|", _db.Column("SELECT status FROM scrape_jobs ORDER BY id")));
        Assert.Equal(1, Api.ClearJobsByStatus(conn, "done"));
        Assert.Empty(_db.Column("SELECT id FROM scrape_jobs"));
    }

    [Fact]
    public void 取消只改写未完成任务()
    {
        Seed("queued", 1, 41);
        Seed("running", 1, 42);
        Seed("done", 1, 43);
        using (var conn = _db.Open())
        {
            Api.MarkJobCancelled(conn, 41);
            Api.MarkJobCancelled(conn, 42);
            Api.MarkJobCancelled(conn, 43);
        }
        Assert.Equal("cancelled|cancelled|done", string.Join("|", _db.Column("SELECT status FROM scrape_jobs ORDER BY id")));
        Assert.Equal("已取消|已取消|", string.Join("|", _db.Column("SELECT message FROM scrape_jobs ORDER BY id")));
    }

    [Fact]
    public void 无令牌的任务取消返回否() => Assert.False(Api.CancelRunningJob(99999));

    [Fact]
    public void 暂缓只作用于排队与暂缓行()
    {
        Seed("queued", 1, 51);
        Seed("running", 1, 52);
        Seed("done", 1, 53);
        using var conn = _db.Open();
        Assert.True(Api.ToggleJobHold(conn, 51));
        Assert.False(Api.ToggleJobHold(conn, 52));
        Assert.False(Api.ToggleJobHold(conn, 53));
        Assert.Equal("hold|running|done", string.Join("|", _db.Column("SELECT status FROM scrape_jobs ORDER BY id")));
        Assert.True(Api.ToggleJobHold(conn, 51));
        Assert.Equal("queued|running|done", string.Join("|", _db.Column("SELECT status FROM scrape_jobs ORDER BY id")));
    }

    [Fact]
    public void 暂缓计入计数且排在排队之后()
    {
        Seed("queued", 2, 11);
        Seed("hold", 1, 21);
        Seed("fail", 1, 31);
        var p = Payload();
        Assert.Equal(1, p.GetProperty("counts").GetProperty("hold").GetInt32());
        Assert.Equal(new[] { "queued", "queued", "hold", "fail" },
            p.GetProperty("items").EnumerateArray().Select(j => j.GetProperty("status").GetString()).ToArray());
    }

    [Fact]
    public void 取消覆盖暂缓行()
    {
        Seed("hold", 1, 61);
        using var conn = _db.Open();
        Api.MarkJobCancelled(conn, 61);
        Assert.Equal("cancelled", _db.Column("SELECT status FROM scrape_jobs WHERE id=61")[0]);
    }

    [Fact]
    public void 暂停标志持久化并按设置恢复()
    {
        Api.SetJobsPaused(_db.Db, false);
        Assert.False(Payload().GetProperty("paused").GetBoolean());
        Api.SetJobsPaused(_db.Db, true);
        Assert.Equal("1", _db.Scalar("SELECT value FROM settings WHERE key='scrape_paused'"));
        Assert.True(Payload().GetProperty("paused").GetBoolean());
        // 启动时的恢复路径：标志取自 settings，未写过的库视为未暂停
        using var other = new TempDb();
        Api.LoadJobsPaused(other.Db);
        Assert.False(Api.JobsPaused);
        Api.LoadJobsPaused(_db.Db);
        Assert.True(Api.JobsPaused);
        Api.SetJobsPaused(_db.Db, false);
    }
}
