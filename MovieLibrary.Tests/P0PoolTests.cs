using Xunit;

namespace MovieLibrary.Tests;

// P0（字段优先级 / 自动备份 / 保存视图）与 P1-1（番号池）的后端单测
public class P0PoolTests
{
    [Fact]
    public void NormFieldPriorityJson_规范化与拒绝()
    {
        Assert.Equal("", Api.NormFieldPriorityJson(""));
        Assert.Equal("", Api.NormFieldPriorityJson("   "));
        Assert.Equal("", Api.NormFieldPriorityJson("{}"));
        Assert.Equal("""{"release":["dmm","javdb"]}""",
            Api.NormFieldPriorityJson("""{ "Release": [ "DMM", "javdb", "dmm" ] }"""));   // 键小写、站点小写、去重
        Assert.Null(Api.NormFieldPriorityJson("[]"));                                        // 非对象
        Assert.Null(Api.NormFieldPriorityJson("""{"title":"dmm"}"""));                       // 值非数组
        Assert.Null(Api.NormFieldPriorityJson("""{"title":[]}"""));                          // 空数组
        Assert.Null(Api.NormFieldPriorityJson("""{"title":["dmm",3]}"""));                   // 元素非字符串
        Assert.Null(Api.NormFieldPriorityJson("not json"));
    }

    [Fact]
    public void BuildMetadataUrl_拼接字段优先级()
    {
        var u = Api.BuildMetadataUrl("http://127.0.0.1:18999", "ABP-340", "censored", """{"release":["dmm"]}""");
        Assert.Contains("code=ABP-340", u);
        Assert.Contains("content_type=censored", u);
        Assert.Contains("&field_priority=" + Uri.EscapeDataString("""{"release":["dmm"]}"""), u);
        // 空与非法值都不拼参数
        Assert.DoesNotContain("field_priority", Api.BuildMetadataUrl("http://x", "A-1", "", ""));
        Assert.DoesNotContain("field_priority", Api.BuildMetadataUrl("http://x", "A-1", "", "bad json"));
    }

    [Fact]
    public void RunAutoBackup_首备成功_同日去重_force突破()
    {
        using var db = new TempDb();
        db.Db.SetSetting("auto_backup_keep", "90");   // 共享临时目录，放宽裁剪避免误删其它测试产物
        var p1 = Api.RunAutoBackup(db.Db);
        Assert.NotNull(p1);
        Assert.True(File.Exists(p1));
        Assert.Null(Api.RunAutoBackup(db.Db));                    // 同日第二次跳过
        Thread.Sleep(1100);                                       // 文件名按秒取戳，跨秒才不与首备同名
        var p2 = Api.RunAutoBackup(db.Db, force: true);           // 手动触发无视去重
        Assert.NotNull(p2);
        Assert.NotEqual(p1, p2);
        // 备份产物是独立可用的单文件库，且无 WAL 边车残留
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(p1)!, Path.GetFileName(p1) + "*-wal"));
        foreach (var p in new[] { p1!, p2! }) try { File.Delete(p); } catch { }
    }

    [Fact]
    public void SyncPoolDone_入库番号自动转done并记movie_id()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,code) VALUES(5,'示例','ABP-340')");
        db.Exec("INSERT INTO code_pool(code, source, status) VALUES('ABP-340','manual','queued')");
        db.Exec("INSERT INTO code_pool(code, source, status) VALUES('ZZZ-999','manual','pending')");
        using var conn = db.Db.Open();
        Api.SyncPoolDone(conn);
        using var c = conn.CreateCommand();
        c.CommandText = "SELECT status, COALESCE(movie_id,-1) FROM code_pool WHERE code='ABP-340'";
        using var r = c.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("done", r.GetString(0));
        Assert.Equal(5, r.GetInt64(1));
        using var c2 = conn.CreateCommand();
        c2.CommandText = "SELECT status FROM code_pool WHERE code='ZZZ-999'";
        Assert.Equal("pending", c2.ExecuteScalar() as string);    // 不在库的保持 pending
    }

    [Fact]
    public void CodePool_活跃行番号唯一_终态行不占坑()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO code_pool(code, status) VALUES('ABP-340','done')");
        db.Exec("INSERT INTO code_pool(code, status) VALUES('ABP-340','pending') ON CONFLICT(code) WHERE status IN('pending','queued') DO NOTHING");
        using var conn = db.Db.Open();
        using var c = conn.CreateCommand();
        c.CommandText = "SELECT COUNT(*) FROM code_pool WHERE code='ABP-340'";
        Assert.Equal(2, Convert.ToInt32(c.ExecuteScalar()));      // done 行不挡新 pending
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            db.Exec("INSERT INTO code_pool(code, status) VALUES('ABP-340','queued')"));   // 两条活跃行冲突
    }
}
