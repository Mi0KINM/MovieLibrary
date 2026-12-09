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
}
