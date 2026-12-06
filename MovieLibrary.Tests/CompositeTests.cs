using Xunit;

namespace MovieLibrary.Tests;

public class CompositeTests
{
    [Fact]
    public void LoadComposites_解析成员与级别()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP1','[\"A\",\"B\"]',2)");
        using var conn = db.Open();
        var comps = Api.LoadComposites(conn);
        Assert.Equal(new[] { "A", "B" }, comps["COMP1"].Members);
        Assert.Equal(2, comps["COMP1"].Level);
    }

    [Fact]
    public void ExpandTagNames_递归展开复合成员保留基础标签()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP1','[\"A\",\"B\"]',2)");
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP2','[\"COMP1\",\"D\"]',3)");
        using var conn = db.Open();
        Assert.Equal(new[] { "A", "B", "D", "C" }, Api.ExpandTagNames(conn, new[] { "COMP2", "C" }));
    }

    [Fact]
    public void ExpandTagNames_循环引用不死循环()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP3','[\"COMP4\"]',2)");
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP4','[\"COMP3\"]',3)");
        using var conn = db.Open();
        Assert.Empty(Api.ExpandTagNames(conn, new[] { "COMP3" }));
    }

    [Fact]
    public void BaseTagExists_注册表或影片标签任一存在即为真()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tags(name) VALUES('A')");
        db.Exec("INSERT INTO movies(id,title) VALUES(1,'t')");
        db.Exec("INSERT INTO movie_tags(movie_id,tag) VALUES(1,'B')");
        using var conn = db.Open();
        Assert.True(Api.BaseTagExists(conn, "A"));
        Assert.True(Api.BaseTagExists(conn, "B"));
        Assert.False(Api.BaseTagExists(conn, "Z"));
    }

    [Fact]
    public void PruneComposites_部分移除收缩成员()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP1','[\"A\",\"B\"]',2)");
        using var conn = db.Open();
        Api.PruneComposites(conn, new List<string> { "A" });
        Assert.Equal(new[] { "B" }, Api.LoadComposites(conn)["COMP1"].Members);
    }

    [Fact]
    public void PruneComposites_成员清空时级联删除自身及上层()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP1','[\"A\"]',2)");
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP2','[\"COMP1\",\"KEEP\"]',3)");
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP3','[\"COMP2\"]',3)");
        using var conn = db.Open();
        Api.PruneComposites(conn, new List<string> { "A" });
        var comps = Api.LoadComposites(conn);
        Assert.False(comps.ContainsKey("COMP1")); // 唯一成员被删 -> 自身删除
        Assert.Equal(new[] { "KEEP" }, comps["COMP2"].Members); // 还有存活成员 -> 收缩保留
        Assert.True(comps.ContainsKey("COMP3")); // COMP2 存活 -> 上层不受影响
    }

    [Fact]
    public void RemapCompositeMembers_改名映射并去重()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO tag_composites(name,members,level) VALUES('COMP1','[\"A\",\"B\"]',2)");
        using var conn = db.Open();
        Api.RemapCompositeMembers(conn, new Dictionary<string, string> { ["A"] = "B" });
        Assert.Equal(new[] { "B" }, Api.LoadComposites(conn)["COMP1"].Members);
    }
}
