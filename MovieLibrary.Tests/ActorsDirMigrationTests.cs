using Xunit;

namespace MovieLibrary.Tests;

public class ActorsDirMigrationTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TempDir _posters = new();
    private readonly TempDir _actors = new();

    public void Dispose() { _db.Dispose(); _posters.Dispose(); _actors.Dispose(); }

    private void SeedLegacy()
    {
        var legacy = Path.Combine(_posters.Path, "actors");
        Directory.CreateDirectory(Path.Combine(legacy, "hash1"));
        File.WriteAllBytes(Path.Combine(legacy, "hash1", "a.jpg"), [1, 2]);
        File.WriteAllBytes(Path.Combine(legacy, "loose.jpg"), [3]);
        _db.Exec("INSERT INTO actor_info(name,aliases,avatar) VALUES('演员1','[]','/posters/actors/hash1/a.jpg')");
        _db.Exec("INSERT INTO actor_info(name,aliases,avatar) VALUES('演员2','[]','/posters/actors/loose.jpg')");
        _db.Exec("INSERT INTO actor_info(name,aliases,avatar) VALUES('演员3','[]','')");
    }

    [Fact]
    public void 迁移_搬目录与散文件_重写URL_删空旧目录_写标记()
    {
        SeedLegacy();
        Assert.True(Api.MigrateActorsDir(_db.Db, _posters.Path, _actors.Path));
        Assert.False(Directory.Exists(Path.Combine(_posters.Path, "actors")));
        Assert.True(File.Exists(Path.Combine(_actors.Path, "hash1", "a.jpg")));
        Assert.True(File.Exists(Path.Combine(_actors.Path, "loose.jpg")));
        Assert.Equal("/actors/hash1/a.jpg", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员1'"));
        Assert.Equal("/actors/loose.jpg", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员2'"));
        Assert.Equal("", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员3'"));
        Assert.Equal("1", _db.Db.GetSetting("actors_dir_migrated"));
    }

    [Fact]
    public void 迁移幂等_标记后二次运行直接返回false()
    {
        SeedLegacy();
        Api.MigrateActorsDir(_db.Db, _posters.Path, _actors.Path);
        Assert.False(Api.MigrateActorsDir(_db.Db, _posters.Path, _actors.Path));
        Assert.Equal("/actors/hash1/a.jpg", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员1'"));
    }

    [Fact]
    public void 迁移_目标同名冲突跳过搬移_源保留()
    {
        SeedLegacy();
        Directory.CreateDirectory(Path.Combine(_actors.Path, "hash1"));
        File.WriteAllBytes(Path.Combine(_actors.Path, "hash1", "other.jpg"), [9]);
        Api.MigrateActorsDir(_db.Db, _posters.Path, _actors.Path);
        // 冲突目录没被覆盖，源也还在（旧目录因非空不删），其 URL 保持旧前缀仍可解析
        Assert.False(File.Exists(Path.Combine(_actors.Path, "hash1", "a.jpg")));
        Assert.True(File.Exists(Path.Combine(_posters.Path, "actors", "hash1", "a.jpg")));
        Assert.Equal("/posters/actors/hash1/a.jpg", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员1'"));
        // 无冲突的散文件正常搬走并重写
        Assert.True(File.Exists(Path.Combine(_actors.Path, "loose.jpg")));
        Assert.Equal("/actors/loose.jpg", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员2'"));
        Assert.Equal("1", _db.Db.GetSetting("actors_dir_migrated"));
    }

    [Fact]
    public void 迁移_无旧目录也归一手改旧URL()
    {
        _db.Exec("INSERT INTO actor_info(name,aliases,avatar) VALUES('演员9','[]','/posters/actors/x/b.jpg')");
        Assert.False(Api.MigrateActorsDir(_db.Db, _posters.Path, _actors.Path));
        Assert.Equal("/actors/x/b.jpg", _db.Scalar("SELECT avatar FROM actor_info WHERE name='演员9'"));
        Assert.Equal("1", _db.Db.GetSetting("actors_dir_migrated"));
    }
}
