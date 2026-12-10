using Xunit;

namespace MovieLibrary.Tests;

public class SourceHealthQueryTests
{
    [Fact]
    public void BuildSourcesHealthQuery_全空返回空串() =>
        Assert.Equal("", Api.BuildSourcesHealthQuery(null, null, null));

    [Theory]
    [InlineData("1", "?refresh=1")]
    [InlineData("true", "?refresh=1")]
    [InlineData("yes", "?refresh=1")]
    [InlineData("0", "")]
    [InlineData("abc", "")]
    [InlineData("", "")]
    public void BuildSourcesHealthQuery_refresh只认白名单(string? refresh, string expected) =>
        Assert.Equal(expected, Api.BuildSourcesHealthQuery(refresh, null, null));

    [Theory]
    [InlineData("all", "?scope=all")]
    [InlineData("used", "")]
    [InlineData("ALL", "")]
    public void BuildSourcesHealthQuery_scope只认all(string? scope, string expected) =>
        Assert.Equal(expected, Api.BuildSourcesHealthQuery(null, null, scope));

    [Fact]
    public void BuildSourcesHealthQuery_拼接顺序refresh_scope_source() =>
        Assert.Equal("?refresh=1&scope=all&source=javdb",
            Api.BuildSourcesHealthQuery("1", "javdb", "all"));

    [Fact]
    public void BuildSourcesHealthQuery_source剥离白名单外字符() =>
        Assert.Equal("?source=javdb-2_x.ac", Api.BuildSourcesHealthQuery(null, "javdb-2_x.a; c\r\n", null));

    [Fact]
    public void BuildSourcesHealthQuery_source清洗后为空则不拼() =>
        Assert.Equal("?refresh=1", Api.BuildSourcesHealthQuery("1", ";;; ", null));
}
