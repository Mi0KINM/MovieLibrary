using Xunit;

namespace MovieLibrary.Tests;

public class PosterFolderTests
{
    [Fact]
    public void 有番号时目录名取番号_无番号回落id()
    {
        Assert.Equal("ABP-340", Api.PosterFolderOf("ABP-340", 42));
        Assert.Equal("FC2-PPV-1234567", Api.PosterFolderOf("FC2-PPV-1234567", 42));
        Assert.Equal("42", Api.PosterFolderOf("", 42));
        Assert.Equal("42", Api.PosterFolderOf(null, 42));
        Assert.Equal("42", Api.PosterFolderOf("   ", 42));
    }

    [Fact]
    public void windows非法字符替换为下划线_尾部点空格去除()
    {
        Assert.Equal("AB_340", Api.PosterFolderOf("AB:340", 1));
        Assert.Equal("A_B_C_D_E_F_G_H_I", Api.PosterFolderOf(@"A\B/C*D?E""F<G>H|I", 1));
        Assert.Equal("ABC-123", Api.PosterFolderOf("ABC-123...  ", 1));
        Assert.Equal("___", Api.PosterFolderOf(":::", 1)); // 全非法字符 → 全下划线（合法目录名；生产番号必过 NormCode 不会出现）
    }

    [Fact]
    public void 超长番号截断到100字符()
    {
        var folder = Api.PosterFolderOf(new string('A', 150), 1);
        Assert.Equal(100, folder.Length);
    }

    [Fact]
    public void FolderFromUrls取第一个带目录段的URL_全空回落id()
    {
        Assert.Equal("ABP-340", Api.FolderFromUrls(7, "/posters/ABP-340/poster_1.jpg", "/posters/7/thumb.jpg"));
        Assert.Equal("7", Api.FolderFromUrls(7, "", "https://example.com/x.jpg"));
        Assert.Equal("9", Api.FolderFromUrls(9, null, "", "/posters/9")); // 无目录段不算
    }
}

public class PosterFolderMigrationTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TempDir _posters = new();

    public void Dispose() { _db.Dispose(); _posters.Dispose(); }

    private string MakeMovieFiles(int id, string folder, string code)
    {
        var dir = Path.Combine(_posters.Path, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "poster_1.jpg"), "img");
        File.WriteAllText(Path.Combine(dir, "thumb_poster_1.jpg"), "img");
        _db.Exec($"INSERT INTO movies(id,title,code,poster,thumb) VALUES({id},'t','{code}','/posters/{folder}/poster_1.jpg','/posters/{folder}/thumb_poster_1.jpg')");
        _db.Exec($"INSERT INTO attachments(movie_id,kind,path,note,source_url,sort) VALUES({id},'image','/posters/{folder}/hl_1.jpg','','',0)");
        File.WriteAllText(Path.Combine(dir, "hl_1.jpg"), "img");
        return dir;
    }

    [Fact]
    public void 迁移把id目录改名为番号目录并重写三处URL()
    {
        var oldDir = MakeMovieFiles(42, "42", "ABP-340");
        var moved = Api.MigratePosterFolders(_db.Db, _posters.Path);
        Assert.True(moved);
        Assert.False(Directory.Exists(oldDir));
        var newDir = Path.Combine(_posters.Path, "ABP-340");
        Assert.True(File.Exists(Path.Combine(newDir, "poster_1.jpg")));
        Assert.True(File.Exists(Path.Combine(newDir, "hl_1.jpg")));
        Assert.Equal("/posters/ABP-340/poster_1.jpg", _db.Scalar("SELECT poster FROM movies WHERE id=42"));
        Assert.Equal("/posters/ABP-340/thumb_poster_1.jpg", _db.Scalar("SELECT thumb FROM movies WHERE id=42"));
        Assert.Equal("/posters/ABP-340/hl_1.jpg", _db.Scalar("SELECT path FROM attachments WHERE movie_id=42"));
        Assert.Equal("1", _db.Scalar("SELECT value FROM settings WHERE key='poster_folders_migrated'"));
    }

    [Fact]
    public void 迁移幂等_完成标记后二次运行不再动()
    {
        MakeMovieFiles(42, "42", "ABP-340");
        Assert.True(Api.MigratePosterFolders(_db.Db, _posters.Path));
        Assert.False(Api.MigratePosterFolders(_db.Db, _posters.Path)); // 标记已写，短路
        Assert.True(Directory.Exists(Path.Combine(_posters.Path, "ABP-340")));
    }

    [Fact]
    public void 无番号与目标被占的影片维持原目录()
    {
        // 无番号：poster 前缀本来就是 id，不满足 code<>'' 查询条件，不动
        _db.Exec("INSERT INTO movies(id,title,code,poster,thumb) VALUES(1,'t','','/posters/1/p.jpg','')");
        Directory.CreateDirectory(Path.Combine(_posters.Path, "1"));
        // 目标目录已被别的影片占用：跳过并保持 URL 原样
        MakeMovieFiles(2, "2", "ABC-001");
        Directory.CreateDirectory(Path.Combine(_posters.Path, "ABC-001"));
        Api.MigratePosterFolders(_db.Db, _posters.Path);
        Assert.True(Directory.Exists(Path.Combine(_posters.Path, "2")));
        Assert.Equal("/posters/1/p.jpg", _db.Scalar("SELECT poster FROM movies WHERE id=1"));
        Assert.Equal("/posters/2/poster_1.jpg", _db.Scalar("SELECT poster FROM movies WHERE id=2"));
    }

    [Fact]
    public void 改名助手目录不存在时静默返回false()
    {
        using var conn = _db.Open();
        Assert.False(Api.TryRenamePosterFolder(conn, _posters.Path, 1, "nope", "ABP-340"));
    }
}
