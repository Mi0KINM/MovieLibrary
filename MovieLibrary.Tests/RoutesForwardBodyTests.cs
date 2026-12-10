using System.Text.Json;
using Xunit;

namespace MovieLibrary.Tests;

public class RoutesForwardBodyTests
{
    private const string Full7 = """
        {"routes":{"censored":["dmm","javdb"],"uncensored":["javbus"],"chinese":["hhdzz"],
        "western":["porndb"],"fc2":["fc2ppvdb"],"amateur":["dmm"],"hentai":["dmm"]}}
        """;

    private static Dictionary<string, List<string>> ParseForward(string? json)
    {
        Assert.NotNull(json);
        using var doc = JsonDocument.Parse(json!);
        var routes = doc.RootElement.GetProperty("routes");
        var dict = new Dictionary<string, List<string>>();
        foreach (var p in routes.EnumerateObject())
            dict[p.Name] = p.Value.EnumerateArray().Select(e => e.GetString()!).ToList();
        return dict;
    }

    [Fact]
    public void 合法七类原样重建()
    {
        var dict = ParseForward(Api.BuildRoutesForwardBody(Full7, out var err));
        Assert.Null(err);
        Assert.Equal(7, dict.Count);
        Assert.Equal(new[] { "dmm", "javdb" }, dict["censored"]);
        Assert.Equal(["porndb"], dict["western"]);
    }

    [Fact]
    public void 空数组允许通过_仅丢白名单外键()
    {
        var json = """{"routes":{"censored":[],"fc2":["dmm"],"hentai":["x"],"chinese":["y"],"uncensored":["z"],"western":["w"],"amateur":["a"],"evil":{"drop":"me"}}}""";
        var fwd = Api.BuildRoutesForwardBody(json, out var err);
        Assert.Null(err);
        var dict = ParseForward(fwd);
        Assert.Equal(7, dict.Count);
        Assert.Empty(dict["censored"]);
        Assert.False(fwd!.Contains("evil"));
        Assert.False(fwd.Contains("drop"));
    }

    [Theory]
    [InlineData("", "请求体为空")]
    [InlineData("   ", "请求体为空")]
    [InlineData("not json", "合法 JSON")]
    [InlineData("[1,2]", "routes")]
    [InlineData("{}", "routes")]
    [InlineData("""{"routes":[]}""", "routes")]
    [InlineData("""{"routes":{"censored":"javdb","fc2":[],"chinese":[],"western":[],"amateur":[],"hentai":[],"uncensored":[]}}""", "数组")]
    [InlineData("""{"routes":{"censored":[1],"fc2":[],"chinese":[],"western":[],"amateur":[],"hentai":[],"uncensored":[]}}""", "非字符串")]
    [InlineData("""{"routes":{"censored":["  ; "],"fc2":[],"chinese":[],"western":[],"amateur":[],"hentai":[],"uncensored":[]}}""", "空源名")]
    public void 结构非法返回null并给原因(string body, string expectKeyword)
    {
        Assert.Null(Api.BuildRoutesForwardBody(body, out var err));
        Assert.Contains(expectKeyword, err);
    }

    [Fact]
    public void routes空对象视为无可转发()
    {
        Assert.Null(Api.BuildRoutesForwardBody("""{"routes":{}}""", out var err));
        Assert.Contains("没有可转发", err);
    }

    [Fact]
    public void 源名清洗_去空格大小写与非法字符()
    {
        var json = """{"routes":{"censored":[" JAVDB.com ","dmm\r\n;x"],"fc2":[],"chinese":[],"western":[],"amateur":[],"hentai":[],"uncensored":[]}}""";
        var dict = ParseForward(Api.BuildRoutesForwardBody(json, out var err));
        Assert.Null(err);
        Assert.Equal(new[] { "javdb.com", "dmmx" }, dict["censored"]);
    }

    [Fact]
    public void 超长请求体拒绝()
    {
        var big = "{\"routes\":{\"censored\":[\"" + new string('a', 70000) + "\"]}}";
        Assert.Null(Api.BuildRoutesForwardBody(big, out var err));
        Assert.Contains("过大", err);
    }
}
