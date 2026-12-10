using Xunit;

namespace MovieLibrary.Tests;

// 阶段④：content_type 归一化、透传拼 URL、显式>全局>自动 的判定链，以及 route_disabled 不参与批量恢复
public class ContentTypeTests
{
    [Theory]
    [InlineData("censored")]
    [InlineData("uncensored")]
    [InlineData("chinese")]
    [InlineData("western")]
    [InlineData("fc2")]
    [InlineData("amateur")]
    [InlineData("hentai")]
    public void 白名单七类原样通过(string ct)
    {
        Assert.Equal(ct, Api.NormalizeContentType(ct));
    }

    [Theory]
    [InlineData(" CENSORED ", "censored")]
    [InlineData("Fc2", "fc2")]
    [InlineData("Western", "western")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("japanese", "")]
    [InlineData("censured", "")]
    [InlineData("censored,fc2", "")]
    [InlineData("all", "")]
    public void 大小写空格归一且白名单外置空(string? raw, string want)
    {
        Assert.Equal(want, Api.NormalizeContentType(raw));
    }

    [Fact]
    public void 未指定或非法类型不拼参数()
    {
        Assert.Equal("http://127.0.0.1:18999/v1/metadata?code=ABP-340",
            Api.BuildMetadataUrl("http://127.0.0.1:18999", "ABP-340", ""));
        Assert.Equal("http://127.0.0.1:18999/v1/metadata?code=ABP-340",
            Api.BuildMetadataUrl("http://127.0.0.1:18999", "ABP-340", "nonsense"));
    }

    [Fact]
    public void 显式类型拼进请求参数()
    {
        Assert.Equal("http://127.0.0.1:18999/v1/metadata?code=ABP-340&content_type=fc2",
            Api.BuildMetadataUrl("http://127.0.0.1:18999", "ABP-340", "FC2"));
        Assert.Equal("http://127.0.0.1:18999/v1/metadata?code=SSIS-123&content_type=uncensored",
            Api.BuildMetadataUrl("http://127.0.0.1:18999", "SSIS-123", " uncensored "));
    }

    [Fact]
    public void 番号特殊字符转义()
    {
        var url = Api.BuildMetadataUrl("http://h:1", "ABP 340#1", "censored");
        Assert.Equal("http://h:1/v1/metadata?code=ABP%20340%231&content_type=censored", url);
    }

    [Fact]
    public void 显式类型优先于全局设置()
    {
        using var t = new TempDb();
        t.Db.SetSetting("scrape_content_type", "western");
        Assert.Equal("fc2", Api.ContentTypeOrGlobal(t.Db, "fc2"));
    }

    [Fact]
    public void 无显式类型回退全局设置()
    {
        using var t = new TempDb();
        t.Db.SetSetting("scrape_content_type", "uncensored");
        Assert.Equal("uncensored", Api.ContentTypeOrGlobal(t.Db, ""));
        Assert.Equal("uncensored", Api.ContentTypeOrGlobal(t.Db, null));
        Assert.Equal("uncensored", Api.ContentTypeOrGlobal(t.Db, "bogus"));
    }

    [Fact]
    public void 全局未设置时返回空走原生推断()
    {
        using var t = new TempDb();
        Assert.Equal("", Api.ContentTypeOrGlobal(t.Db, ""));
        t.Db.SetSetting("scrape_content_type", "not-a-type");
        Assert.Equal("", Api.ContentTypeOrGlobal(t.Db, null));
    }

    [Fact]
    public void 恢复排队跳过死号与路由禁用()
    {
        using var t = new TempDb();
        t.Exec("""
            INSERT INTO scrape_jobs(code,status,error_kind) VALUES
              ('A-1','fail','not_found'),
              ('A-2','fail','route_disabled'),
              ('A-3','fail','timeout'),
              ('A-4','fail',''),
              ('A-5','cancelled','rate_limited'),
              ('A-6','cancelled','route_disabled'),
              ('A-7','done','');
            """);
        using var conn = t.Open();
        var n = Api.RequeueFailedJobs(conn);
        Assert.Equal(3, n);
        Assert.Equal(["A-3", "A-4", "A-5"], t.Column("SELECT code FROM scrape_jobs WHERE status='queued' ORDER BY code"));
        Assert.Equal(["A-1", "A-2", "A-6", "A-7"], t.Column("SELECT code FROM scrape_jobs WHERE status<>'queued' ORDER BY code"));
    }
}
