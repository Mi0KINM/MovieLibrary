using Xunit;

namespace MovieLibrary.Tests;

public class DupDeferTests
{
    private static int InsertJob(Microsoft.Data.Sqlite.SqliteConnection conn, string code, string status, int force = 0, string startedAt = "")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO scrape_jobs(code, status, force, started_at, movie_id) VALUES($c,$s,$f,$sa,NULL)";
        cmd.Parameters.AddWithValue("$c", code);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$f", force);
        cmd.Parameters.AddWithValue("$sa", startedAt);
        cmd.ExecuteNonQuery();
        using var id = conn.CreateCommand();
        id.CommandText = "SELECT MAX(id) FROM scrape_jobs";
        return Convert.ToInt32(id.ExecuteScalar());
    }

    private static (string status, string message, int stills, long? movieId, string startedAt) JobRow(Microsoft.Data.Sqlite.SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, message, stills, movie_id, started_at FROM scrape_jobs WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return (r.GetString(0), r.GetString(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4));
    }

    [Fact]
    public void TryDeferDupJob_已在库挂起并退掉配额槽位()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,code) VALUES(5,'示例','ABP-340')");
        using var conn = db.Db.Open();
        var jobId = InsertJob(conn, "ABP-340", "running", 0, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Assert.Equal(5, Api.TryDeferDupJob(conn, jobId, "abp-340"));   // 番号先过 NormCode 再匹配
        var row = JobRow(conn, jobId);
        Assert.Equal("dup", row.status);
        Assert.Equal(5, row.movieId);
        Assert.Equal("", row.startedAt);                              // 配额窗口按 started_at<>'' 计数，清空即退槽
        Assert.Equal(0, Api.QuotaWaitSeconds(conn, 1));
    }

    [Fact]
    public void TryDeferDupJob_不在库或强制重刮不挂起()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,code) VALUES(5,'示例','ABP-340')");
        using var conn = db.Db.Open();
        var j1 = InsertJob(conn, "ZZZ-999", "running");
        Assert.Equal(-1, Api.TryDeferDupJob(conn, j1, "ZZZ-999"));    // 库中无此番号 → 正常刮削
        Assert.Equal("running", JobRow(conn, j1).status);
        var j2 = InsertJob(conn, "ABP-340", "running", force: 1);
        Assert.Equal(-1, Api.TryDeferDupJob(conn, j2, "ABP-340"));    // 详情页强制重刮不延后
        Assert.Equal("running", JobRow(conn, j2).status);
        var j3 = InsertJob(conn, "ABP-340", "queued");
        Assert.Equal(-1, Api.TryDeferDupJob(conn, j3, "ABP-340"));    // 只处理已认领（running）的行
        Assert.Equal("queued", JobRow(conn, j3).status);
    }

    [Fact]
    public async Task ProcessDupJobs_剧照完整跳过()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,code,pending_samples) VALUES(5,'示例','ABP-340','[]')");
        using (var conn = db.Db.Open()) InsertJob(conn, "ABP-340", "dup");
        db.Exec("UPDATE scrape_jobs SET movie_id=5 WHERE status='dup'");
        await Api.ProcessDupJobs(db.Db);
        using var c2 = db.Db.Open();
        using var chk = c2.CreateCommand();
        chk.CommandText = "SELECT COUNT(*) FROM scrape_jobs WHERE status='dup'";
        Assert.Equal(0, Convert.ToInt32(chk.ExecuteScalar()));          // dup 行已清零
        using var done = c2.CreateCommand();
        done.CommandText = "SELECT status, message, stills, title FROM scrape_jobs ORDER BY id DESC LIMIT 1";
        using var r = done.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("done", r.GetString(0));
        Assert.Contains("剧照完整", r.GetString(1));
        Assert.Equal(0, r.GetInt32(2));
        Assert.Equal("示例", r.GetString(3));                         // 完成行带上库内标题
    }

    [Fact]
    public async Task ProcessDupJobs_影片已删除跳过()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,code,deleted_at) VALUES(5,'示例','ABP-340',datetime('now','localtime'))");
        using (var conn = db.Db.Open())
        {
            var j = InsertJob(conn, "ABP-340", "dup");
            using var up = conn.CreateCommand();
            up.CommandText = "UPDATE scrape_jobs SET movie_id=5 WHERE id=$id";
            up.Parameters.AddWithValue("$id", j);
            up.ExecuteNonQuery();
        }
        await Api.ProcessDupJobs(db.Db);
        using var c2 = db.Db.Open();
        using var chk = c2.CreateCommand();
        chk.CommandText = "SELECT status, message FROM scrape_jobs WHERE movie_id=5";
        using var r = chk.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("done", r.GetString(0));
        Assert.Contains("影片已删除", r.GetString(1));
    }

    [Fact]
    public async Task ProcessDupJobs_缺剧照则补下_仍失败保留pending()
    {
        using var db = new TempDb();
        // 回环丢弃端口，连接立刻被拒 → 下载失败 → pending 保留、任务落 done 并如实报「仍缺」
        db.Exec("""INSERT INTO movies(id,title,code,pending_samples) VALUES(5,'示例','ABP-340','["http://127.0.0.1:9/a.jpg"]')""");
        using (var conn = db.Db.Open())
        {
            var j = InsertJob(conn, "ABP-340", "dup");
            using var up = conn.CreateCommand();
            up.CommandText = "UPDATE scrape_jobs SET movie_id=5 WHERE id=$id";
            up.Parameters.AddWithValue("$id", j);
            up.ExecuteNonQuery();
        }
        await Api.ProcessDupJobs(db.Db);
        using var c2 = db.Db.Open();
        Assert.Equal(new[] { "http://127.0.0.1:9/a.jpg" }, Api.ReadPendingSamples(c2, 5));
        using var chk = c2.CreateCommand();
        chk.CommandText = "SELECT status, message, stills FROM scrape_jobs WHERE movie_id=5";
        using var r = chk.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("done", r.GetString(0));
        Assert.Contains("仍缺 1", r.GetString(1));
        Assert.Equal(0, r.GetInt32(2));
    }
}
