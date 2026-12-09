using Microsoft.Data.Sqlite;
using Xunit;

namespace MovieLibrary.Tests;

public class TagRuleTests
{
    [Fact]
    public void NormalizeTags_大写归一_应用规则_去重去空()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_rules(source,target) VALUES('OLD','NEW')");
        using var conn = db.Open();
        var result = Api.NormalizeTags(conn, new[] { " old ", "NEW", "other", "", "  " }).ToArray();
        Assert.Equal(new[] { "NEW", "OTHER" }, result);
    }

    [Fact]
    public void ApplyTagRules_迁移影片标签_注册表_分组_规则链()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title) VALUES(1,'t')");
        db.Exec("INSERT INTO movies(id,title) VALUES(2,'t2')");
        db.Exec("INSERT INTO movie_tags(movie_id,tag) VALUES(1,'OLD'),(2,'OLD')");
        db.Exec("INSERT INTO tags(name) VALUES('OLD')");
        db.Exec("INSERT INTO tag_group(tag,grp) VALUES('OLD','G1')");
        db.Exec("INSERT INTO tag_rules(source,target) VALUES('X','OLD')");
        using var conn = db.Open();

        var moved = Api.ApplyTagRules(conn, new[] { "OLD" }, "NEW");

        Assert.Equal(2, moved);
        Assert.Equal(new[] { "NEW", "NEW" }, db.Column("SELECT tag FROM movie_tags ORDER BY movie_id"));
        Assert.Equal(new[] { "NEW" }, db.Column("SELECT name FROM tags"));
        Assert.Equal(new[] { "G1" }, db.Column("SELECT grp FROM tag_group WHERE tag='NEW'"));
        Assert.Empty(db.Column("SELECT tag FROM tag_group WHERE tag='OLD'"));
        Assert.Equal("NEW", db.Scalar("SELECT target FROM tag_rules WHERE source='OLD'"));
        // 已有规则 target=OLD 被重链到 NEW
        Assert.Equal("NEW", db.Scalar("SELECT target FROM tag_rules WHERE source='X'"));
    }

    [Fact]
    public void ApplyTagRules_源等于目标或空时跳过()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title) VALUES(1,'t')");
        db.Exec("INSERT INTO movie_tags(movie_id,tag) VALUES(1,'A')");
        using var conn = db.Open();
        Assert.Equal(0, Api.ApplyTagRules(conn, new[] { "A" }, "A"));
        Assert.Equal(0, Api.ApplyTagRules(conn, new[] { "", "  " }, "B"));
        Assert.Equal(new[] { "A" }, db.Column("SELECT tag FROM movie_tags"));
    }

    [Fact]
    public void ReplaceTags_规则归一后落库并登记()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title) VALUES(1,'t')");
        db.Exec("INSERT INTO tag_rules(source,target) VALUES('OLD','NEW')");
        using var conn = db.Open();
        Api.ReplaceTags(conn, 1, new[] { "old", "keep", "keep" });
        Assert.Equal(new[] { "KEEP", "NEW" }, db.Column("SELECT tag FROM movie_tags WHERE movie_id=1 ORDER BY tag"));
        Assert.Contains("KEEP", db.Column("SELECT name FROM tags"));
    }

    [Fact]
    public void ReplaceTags_提交缺隐藏标签时保留其关联()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title) VALUES(1,'t')");
        db.Exec("INSERT INTO movie_tags(movie_id,tag) VALUES(1,'HIDDEN'),(1,'GONE'),(1,'STAY')");
        db.Exec("INSERT INTO tag_hidden(name) VALUES('HIDDEN')");
        using var conn = db.Open();
        // 隐藏标签不出现在前端提交里，等价于只交 STAY；未隐藏的旧标签仍应被替换掉
        Api.ReplaceTags(conn, 1, new[] { "STAY" });
        Assert.Equal(new[] { "HIDDEN", "STAY" }, db.Column("SELECT tag FROM movie_tags WHERE movie_id=1 ORDER BY tag"));
        // 隐藏只管显示，同名标签再次录入照常入库
        Assert.Contains("HIDDEN", Api.NormalizeTags(conn, new[] { " hidden " }));
    }

    [Fact]
    public void 旧丢弃规则启动迁移为隐藏标签()
    {
        var seed = new TempDb();
        seed.Exec("INSERT INTO tag_rules(source,target) VALUES('ZZ',''),('KEEP','NEW')");
        SqliteConnection.ClearAllPools();
        var again = new TempDb(seed.Path);
        Assert.Contains("ZZ", again.Column("SELECT name FROM tag_hidden"));
        Assert.Equal(new[] { "KEEP" }, again.Column("SELECT source FROM tag_rules"));
        again.Dispose();
        seed.Dispose();
    }
}
