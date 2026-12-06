using Xunit;

namespace MovieLibrary.Tests;

public class NfoTests
{
    private const string FullNfo = """
        <?xml version="1.0" encoding="utf-8"?>
        <movie>
          <title>测试标题</title>
          <originaltitle>Original Title</originaltitle>
          <year>2024</year>
          <director>导演A</director>
          <studio>厂牌S</studio>
          <maker>厂牌M</maker>
          <label>LabelL</label>
          <series>系列X</series>
          <premiered>2024-05-01</premiered>
          <runtime>120</runtime>
          <plot>剧情简介</plot>
          <genre>G1</genre>
          <genre>G2</genre>
          <tag>G2</tag>
          <tag>G3</tag>
          <actor><name> 演员1 </name></actor>
          <actor><name>演员2</name></actor>
          <actor><name>演员1</name></actor>
          <uniqueid>abp-340</uniqueid>
          <poster>C:\somewhere\cover.jpg</poster>
        </movie>
        """;

    [Fact]
    public void TryParseNfo_全字段解析()
    {
        using var dir = new TempDir();
        dir.Write("movie.nfo", FullNfo);
        var nfo = Api.TryParseNfo(dir.Path);
        Assert.NotNull(nfo);
        Assert.Equal("测试标题", nfo!.Title);
        Assert.Equal("Original Title", nfo.OriginalTitle);
        Assert.Equal(2024, nfo.Year);
        Assert.Equal("导演A", nfo.Director);
        Assert.Equal("厂牌S", nfo.Company); // studio 优先于 maker/label
        Assert.Equal("LabelL", nfo.Label);
        Assert.Equal("系列X", nfo.Series);
        Assert.Equal("abp-340", nfo.Code); // 无 id 时取 uniqueid，保持原文不做大写归一
        Assert.Equal("2024-05-01", nfo.ReleaseDate);
        Assert.Equal(120, nfo.Duration);
        Assert.Equal("剧情简介", nfo.Plot);
        Assert.Equal("演员1, 演员2", nfo.Cast); // 去空白、去重、逗号连接
        Assert.Equal(new[] { "G1", "G2", "G3" }, nfo.Tags); // genre+tag 合并去重
        Assert.Equal("cover.jpg", nfo.PosterFile); // 只留文件名
    }

    [Fact]
    public void TryParseNfo_优先读取movie_nfo()
    {
        using var dir = new TempDir();
        dir.Write("aaa.nfo", "<movie><title>AAA</title></movie>");
        dir.Write("movie.nfo", "<movie><title>BBB</title></movie>");
        Assert.Equal("BBB", Api.TryParseNfo(dir.Path)?.Title);
    }

    [Fact]
    public void TryParseNfo_无movie_nfo时按文件名序取第一个()
    {
        using var dir = new TempDir();
        dir.Write("bbb.nfo", "<movie><title>BBB</title></movie>");
        dir.Write("aaa.nfo", "<movie><title>AAA</title></movie>");
        Assert.Equal("AAA", Api.TryParseNfo(dir.Path)?.Title);
    }

    [Fact]
    public void TryParseNfo_损坏或无nfo返回null()
    {
        using var broken = new TempDir();
        broken.Write("movie.nfo", "<<< not xml >>>");
        Assert.Null(Api.TryParseNfo(broken.Path));

        using var empty = new TempDir();
        Assert.Null(Api.TryParseNfo(empty.Path));
    }

    [Fact]
    public void TryParseNfo_非正数年份与时长视为null()
    {
        using var dir = new TempDir();
        dir.Write("movie.nfo", "<movie><title>T</title><year>0</year><runtime>-5</runtime></movie>");
        var nfo = Api.TryParseNfo(dir.Path);
        Assert.Null(nfo!.Year);
        Assert.Null(nfo.Duration);
    }
}
