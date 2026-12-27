using Xunit;

namespace MovieLibrary.Tests;

public class SamplesPendingTests
{
    [Fact]
    public void ParsePendingList_合法_非法_空()
    {
        Assert.Equal(new[] { "http://a/1.jpg" }, Api.ParsePendingList("""["http://a/1.jpg"]"""));
        Assert.Empty(Api.ParsePendingList("[]"));
        Assert.Empty(Api.ParsePendingList(""));
        Assert.Empty(Api.ParsePendingList("not json"));
    }

    [Fact]
    public void MergePendingSamples_旧并失败减已解决减已落库_保序去重()
    {
        var old = new[] { "http://a/1.jpg", "http://a/2.jpg" };
        var failed = new[] { "http://a/2.jpg", "http://a/3.jpg" };   // 2 重试仍失败，3 本轮新失败
        var resolved = new[] { "http://a/1.jpg" };                    // 1 本轮成功（或哈希重复已解决）
        var saved = new[] { "", "http://a/9.jpg" };                   // 已落附件的 source_url（含空串）
        Assert.Equal(new[] { "http://a/2.jpg", "http://a/3.jpg" },
            Api.MergePendingSamples(old, failed, resolved, saved));
    }

    [Fact]
    public void MergePendingSamples_全部成功为空_非http过滤()
    {
        Assert.Empty(Api.MergePendingSamples(["http://a/1.jpg"], [], ["http://a/1.jpg"], []));
        Assert.Empty(Api.MergePendingSamples([], ["ftp://x/1.jpg", "data:image/png"], [], []));
        // 已落库即从旧 pending 剔除（其它路径补下成功后旧账要清）
        Assert.Empty(Api.MergePendingSamples(["http://a/1.jpg"], [], [], ["http://a/1.jpg"]));
    }

    [Fact]
    public void PendingSamples_读回与选片()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,pending_samples) VALUES(1,'a','[\"http://a/1.jpg\",\"http://a/2.jpg\"]')");
        db.Exec("INSERT INTO movies(id,title,pending_samples) VALUES(2,'b','[]')");
        db.Exec("INSERT INTO movies(id,title,pending_samples,deleted_at) VALUES(3,'c','[\"http://c/1.jpg\"]',datetime('now','localtime'))");
        using var conn = db.Db.Open();
        Assert.Equal(new[] { "http://a/1.jpg", "http://a/2.jpg" }, Api.ReadPendingSamples(conn, 1));
        Assert.Empty(Api.ReadPendingSamples(conn, 2));
        // 已删除影片不进补下清单；空 '[]' 不进
        Assert.Equal([1], Api.PendingSampleMovieIds(conn));
    }

    [Fact]
    public void PendingSamples_损坏JSON读回为空不炸()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,pending_samples) VALUES(1,'a','not json')");
        using var conn = db.Db.Open();
        Assert.Empty(Api.ReadPendingSamples(conn, 1));
        // 损坏行仍会被扫描选中（NOT IN('','[]')），补下时读回为空列表 → AddSamplesAsync 早退，不致死循环
        Assert.Equal([1], Api.PendingSampleMovieIds(conn));
    }
}
