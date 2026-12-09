using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using Image = SixLabors.ImageSharp.Image;

namespace MovieLibrary.Tests;

public class ThumbnailTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static readonly Rgba32 Red = new(200, 30, 30, 255);
    private static readonly Rgba32 Blue = new(30, 60, 200, 255);

    private string MakeSource(string name, int w, int h, Rgba32 color)
    {
        using var img = new Image<Rgba32>(w, h, color);
        var p = System.IO.Path.Combine(_dir.Path, name);
        if (name.EndsWith(".webp")) img.SaveAsWebp(p); else if (name.EndsWith(".png")) img.SaveAsPng(p); else img.SaveAsJpeg(p);
        return p;
    }

    private string MakeTwoTone(string name, int w, int h)
    {
        using var img = new Image<Rgba32>(w, h);
        img.ProcessPixelRows(acc =>
        {
            for (var y = 0; y < h; y++)
            {
                var row = acc.GetRowSpan(y);
                for (var x = 0; x < w; x++) row[x] = x < w / 2 ? Blue : Red;
            }
        });
        var p = System.IO.Path.Combine(_dir.Path, name);
        img.SaveAsPng(p);
        return p;
    }

    private static void AssertCloseColor(Rgba32 actual, Rgba32 expected)
    {
        Assert.True(Math.Abs(actual.R - expected.R) < 12 && Math.Abs(actual.G - expected.G) < 12 && Math.Abs(actual.B - expected.B) < 12,
            $"实际 ({actual.R},{actual.G},{actual.B}) 与期望 ({expected.R},{expected.G},{expected.B}) 相差过大");
    }

    [Fact]
    public void 横版封面_默认右裁046_输出368宽不补白()
    {
        var src = MakeSource("cover.jpg", 800, 539, Red);
        var dest = System.IO.Path.Combine(_dir.Path, "thumb.jpg");
        Api.MakeThumbnail(src, dest);
        using var t = Image.Load<Rgba32>(dest);
        Assert.Equal(368, t.Width);
        Assert.Equal(539, t.Height); // 800x539 满足 w*5>=h*6，裁右 0.46 后 368x539
        AssertCloseColor(t[184, 268], Red);
    }

    [Fact]
    public void 竖版封面_不裁_不足536补白垂直居中()
    {
        var src = MakeSource("tall.png", 500, 600, Blue);
        var dest = System.IO.Path.Combine(_dir.Path, "thumb_tall.jpg");
        Api.MakeThumbnail(src, dest);
        using var t = Image.Load<Rgba32>(dest);
        Assert.Equal(368, t.Width);
        Assert.Equal(536, t.Height); // 等比高 442 不足 536，画布补足
        AssertCloseColor(t[184, 5], new Rgba32(255, 255, 255, 255));  // 上补白
        AssertCloseColor(t[184, 268], Blue);                           // 居中内容
        AssertCloseColor(t[184, 530], new Rgba32(255, 255, 255, 255)); // 下补白
    }

    [Fact]
    public void webp源可正常解码生成缩略图()
    {
        var src = MakeSource("cover.webp", 800, 539, Red);
        var dest = System.IO.Path.Combine(_dir.Path, "thumb.webp");
        Api.MakeThumbnail(src, dest);
        using var t = Image.Load<Rgba32>(dest);
        Assert.Equal(368, t.Width);
        Assert.Equal(539, t.Height);
        AssertCloseColor(t[184, 268], Red);
    }

    [Fact]
    public void 显式窗口按cropX_cropW取窗口()
    {
        // 左蓝右红双色图：窗口取左半时应全蓝，默认右裁时应全红
        var src = MakeTwoTone("two.png", 800, 539);
        var destLeft = System.IO.Path.Combine(_dir.Path, "thumb_left.jpg");
        Api.MakeThumbnail(src, destLeft, 0, 0.5);
        using var tl = Image.Load<Rgba32>(destLeft);
        Assert.Equal(368, tl.Width);
        Assert.Equal(536, tl.Height); // 400 宽窗口等比 -> 496 高，不足 536 补白到 536
        AssertCloseColor(tl[184, 268], Blue);

        var destRight = System.IO.Path.Combine(_dir.Path, "thumb_right.jpg");
        Api.MakeThumbnail(src, destRight); // 默认裁右 0.46：left=432 起，全在红区
        using var tr = Image.Load<Rgba32>(destRight);
        AssertCloseColor(tr[184, 268], Red);
    }

    [Fact]
    public void cropW为1时全宽缩放横版也补白()
    {
        var src = MakeSource("wide.jpg", 800, 539, Red);
        var dest = System.IO.Path.Combine(_dir.Path, "thumb_w1.jpg");
        Api.MakeThumbnail(src, dest, 0, 1.0);
        using var t = Image.Load<Rgba32>(dest);
        Assert.Equal(368, t.Width);
        Assert.Equal(536, t.Height); // 800 全宽等比高 248 -> 补白到 536
        AssertCloseColor(t[184, 5], new Rgba32(255, 255, 255, 255));
        AssertCloseColor(t[184, 268], Red);
    }

    [Fact]
    public void 裁切重生成从标准名推进到首个修订号()
    {
        Assert.Equal("thumb_cover_r2.jpg", Api.ReserveThumbName(_dir.Path, "thumb_cover.jpg"));
    }

    [Fact]
    public void 修订号单调递增不复用旧名()
    {
        Assert.Equal("thumb_cover_r3.jpg", Api.ReserveThumbName(_dir.Path, "thumb_cover_r2.jpg"));
        Assert.Equal("thumb_cover_r7.jpg", Api.ReserveThumbName(_dir.Path, "thumb_cover_r6.jpg"));
    }

    [Fact]
    public void 修订名已被占用时继续向后找()
    {
        File.WriteAllText(System.IO.Path.Combine(_dir.Path, "thumb_cover_r2.jpg"), "x");
        Assert.Equal("thumb_cover_r3.jpg", Api.ReserveThumbName(_dir.Path, "thumb_cover.jpg"));
    }

    [Fact]
    public void 时间戳后缀不误判为修订号()
    {
        Assert.Equal("thumb_poster_1795591245291_r2.jpg",
            Api.ReserveThumbName(_dir.Path, "thumb_poster_1795591245291.jpg"));
    }
}
