using Xunit;

namespace MovieLibrary.Tests;

public class CodeTests
{
    [Theory]
    [InlineData("ABP-340", "ABP-340")]
    [InlineData("abp340", "ABP-340")]
    [InlineData("  mip00123  ", "MIP-00123")]
    [InlineData("ABCDEF-12", "ABCDEF-12")]
    public void ParseCode_提取并规范化番号(string input, string expected) =>
        Assert.Equal(expected, Api.ParseCode(input));

    [Theory]
    [InlineData("")]
    [InlineData("X")]
    [InlineData("259LUXU-1826")]
    [InlineData("[ABP-340] 标题")]
    [InlineData("纯中文标题")]
    public void ParseCode_无法匹配时返回空(string input) =>
        Assert.Equal("", Api.ParseCode(input));

    [Fact]
    public void NormCode_去空白转大写()
    {
        Assert.Equal("ABP-340", Api.NormCode(" abp-340 "));
        Assert.Equal("", Api.NormCode(null));
    }

    [Theory]
    [InlineData("FC2-PPV-4869465", "FC2-PPV-4869465")]
    [InlineData("FC2-4869465", "FC2-PPV-4869465")]
    [InlineData("fc2ppv4869465", "FC2-PPV-4869465")]
    [InlineData("FC2PPV-4869465", "FC2-PPV-4869465")]
    [InlineData("  fc2 ppv 4869465  ", "FC2-PPV-4869465")]
    [InlineData("FC2_4869465", "FC2-PPV-4869465")]
    public void NormCode_FC2各写法归一为PPV规范形(string input, string expected) =>
        Assert.Equal(expected, Api.NormCode(input));

    [Theory]
    [InlineData("ABP-340")]
    [InlineData("HFC2-4869465")]
    [InlineData("FC2-PPV-12")]
    public void NormCode_非FC2家族或位数不足时不归一(string input) =>
        Assert.Equal(input, Api.NormCode(input));
}
