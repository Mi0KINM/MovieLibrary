using Xunit;

namespace MovieLibrary.Tests;

public class ExportTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TempDir _posters = new();
    private readonly TempDir _actors = new();
    private readonly TempDir _out = new();

    public void Dispose() { _db.Dispose(); _posters.Dispose(); _actors.Dispose(); _out.Dispose(); }

    private void Seed()
    {
        var dir = Path.Combine(_posters.Path, "ABP-340");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "poster_1.jpg"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(dir, "thumb_poster_1.jpg"), [4, 5, 6]);
        File.WriteAllBytes(Path.Combine(dir, "hl_1.jpg"), [7, 8, 9]);
        File.WriteAllBytes(Path.Combine(dir, "hl_2.jpg"), [10, 11]);
        _db.Exec("INSERT INTO movies(id,title,original_title,year,director,cast,company,label,series,code,release_date,duration,rating,review,poster,thumb,field_sources) " +
            "VALUES(1,'标题A','Original A',2024,'导演X','演员1, 演员2','制作商M','发行商L','系列S','ABP-340','2024-05-06',120,4.5,'剧情简介','/posters/ABP-340/poster_1.jpg','/posters/ABP-340/thumb_poster_1.jpg','{}')");
        _db.Exec("INSERT INTO movie_tags(movie_id,tag) VALUES(1,'TAG-A'),(1,'TAG-B')");
        _db.Exec("INSERT INTO movie_actors(movie_id,name,sort) VALUES(1,'演员1',0),(1,'演员2',1)");
        _db.Exec("INSERT INTO attachments(movie_id,kind,path,note,source_url,sort) VALUES(1,'image','/posters/ABP-340/hl_1.jpg','','https://x/1.jpg',0)");
        _db.Exec("INSERT INTO attachments(movie_id,kind,path,note,source_url,sort) VALUES(1,'image','/posters/ABP-340/hl_2.jpg','备注','https://x/2.jpg',1)");
        _db.Exec("INSERT INTO movies(id,title,code,poster,thumb) VALUES(2,'无番号片','','','')");
        _db.Exec("INSERT INTO tags(name) VALUES('TAG-A'),('TAG-B')");
        Directory.CreateDirectory(Path.Combine(_posters.Path, "actors"));
        File.WriteAllBytes(Path.Combine(_posters.Path, "actors", "hash1.jpg"), [1]);
        _db.Exec("INSERT INTO actor_info(name,aliases,avatar,amane_id) VALUES('演员1','[\"别名1\"]','/posters/actors/hash1.jpg',777)");
    }

    [Fact]
    public void 影片包导出_导入侧Nfo解析器能原样读回()
    {
        Seed();
        var rep = new Api.ExportReport();
        Api.RunMovieExport(_db.Db, _posters.Path, _out.Path, rep, () => { });
        Assert.Equal(1, rep.Exported);
        Assert.Equal(1, rep.SkippedNoCode);   // 无番号条目不导出、报告单列
        Assert.Equal(2, rep.Stills);

        var dir = Path.Combine(_out.Path, "ABP-340");
        Assert.True(File.Exists(Path.Combine(dir, "poster.jpg")));
        Assert.True(File.Exists(Path.Combine(dir, "thumb.jpg")));
        Assert.True(File.Exists(Path.Combine(dir, "still-01.jpg")));
        Assert.True(File.Exists(Path.Combine(dir, "still-02.jpg")));
        Assert.True(File.Exists(Path.Combine(dir, "sources.json")));

        // 对称性：导出的目录直接喂给导入侧解析器
        var nfo = Api.TryParseNfo(dir);
        Assert.NotNull(nfo);
        Assert.Equal("标题A", nfo!.Title);
        Assert.Equal("ABP-340", nfo.Code);
        Assert.Equal("剧情简介", nfo.Plot);
        Assert.Equal("制作商M", nfo.Company);
        Assert.Equal("发行商L", nfo.Label);
        Assert.Equal("系列S", nfo.Series);
        Assert.Equal("2024-05-06", nfo.ReleaseDate);
        Assert.Equal(120, nfo.Duration);
        Assert.Equal(2024, nfo.Year);
        Assert.Equal("导演X", nfo.Director);
        Assert.Equal("Original A", nfo.OriginalTitle);
        Assert.Equal(new[] { "TAG-A", "TAG-B" }, nfo.Tags);
        Assert.Equal("演员1, 演员2", nfo.Cast);
        Assert.Equal("poster.jpg", nfo.PosterFile);

        var sources = File.ReadAllText(Path.Combine(dir, "sources.json"));
        Assert.Contains("https://x/1.jpg", sources);
        Assert.Contains("still-02.jpg", sources);
    }

    [Fact]
    public void 影片包重复导出_旧文件被替换不残留()
    {
        Seed();
        var rep = new Api.ExportReport();
        Api.RunMovieExport(_db.Db, _posters.Path, _out.Path, rep, () => { });
        // 删掉一条剧照后重导：still-02 属于上一轮命名模式，应被清掉而不是残留
        _db.Exec("DELETE FROM attachments WHERE sort=1");
        Api.RunMovieExport(_db.Db, _posters.Path, _out.Path, rep, () => { });
        var dir = Path.Combine(_out.Path, "ABP-340");
        Assert.True(File.Exists(Path.Combine(dir, "still-01.jpg")));
        Assert.False(File.Exists(Path.Combine(dir, "still-02.jpg")));
        Assert.Equal(2, rep.Exported);
    }

    [Fact]
    public void 数据包导出_json_csv_头像按演员名归一()
    {
        Seed();
        var rep = new Api.ExportReport();
        // 种子里的头像是迁移前旧 URL（/posters/actors/），验证旧前缀仍能从 postersDir 解析
        Api.RunDataExport(_db.Db, _posters.Path, _actors.Path, _out.Path, rep, () => { });
        Assert.Equal(1, rep.Actors);
        Assert.Equal(1, rep.Avatars);

        var lib = File.ReadAllText(Path.Combine(_out.Path, "library.json"));
        Assert.Contains("\"schemaVersion\": 1", lib);
        Assert.Contains("ABP-340", lib);
        Assert.Contains("https://x/1.jpg", lib);
        Assert.Contains("TAG-A", lib);

        var csv = File.ReadAllText(Path.Combine(_out.Path, "library.csv"));
        Assert.StartsWith("番号,标题", csv);
        Assert.Contains("ABP-340", csv);
        Assert.Contains("演员1, 演员2", csv);

        // 头像从内部哈希式目录改成可读演员名
        Assert.True(File.Exists(Path.Combine(_out.Path, "actors", "演员1.jpg")));
        var actors = File.ReadAllText(Path.Combine(_out.Path, "actors.json"));
        Assert.Contains("别名1", actors);
        Assert.Contains("\"amaneId\": 777", actors);
        Assert.Contains("演员1.jpg", actors);
    }

    [Fact]
    public void 数据包导出_新命名空间头像从同级actors目录解析()
    {
        Seed();
        File.WriteAllBytes(Path.Combine(_actors.Path, "hash2.jpg"), [2]);
        _db.Exec("INSERT INTO actor_info(name,aliases,avatar) VALUES('演员2','[]','/actors/hash2.jpg')");
        var rep = new Api.ExportReport();
        Api.RunDataExport(_db.Db, _posters.Path, _actors.Path, _out.Path, rep, () => { });
        Assert.Equal(2, rep.Actors);
        Assert.Equal(2, rep.Avatars);   // 新 /actors/ 与旧 /posters/actors/ 各解析一个
        Assert.True(File.Exists(Path.Combine(_out.Path, "actors", "演员2.jpg")));
    }

    [Fact]
    public void 导出目录指向既有资料夹_只清自有命名模式不动其它文件()
    {
        Seed();
        var dir = Path.Combine(_out.Path, "ABP-340");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "用户自己的文件.txt"), "keep");
        File.WriteAllText(Path.Combine(dir, "poster.jpg"), "stale");
        var rep = new Api.ExportReport();
        Api.RunMovieExport(_db.Db, _posters.Path, _out.Path, rep, () => { });
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dir, "用户自己的文件.txt")));
        Assert.NotEqual("stale", File.ReadAllText(Path.Combine(dir, "poster.jpg")));
    }
}
