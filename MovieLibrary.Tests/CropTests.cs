using SixLabors.ImageSharp;
using Xunit;

namespace MovieLibrary.Tests;

public class CropTests
{
    [Fact]
    public void LoadCropRules_新格式_旧数字格式_非法值()
    {
        using var db = new TempDb();
        db.Db.SetSetting("cover_crop",
            """{"abp":{"w":0.46,"x":0.1},"FC2":0.5,"BAD":{"w":2},"NEG":{"w":-1},"":{"w":0.5},"OK2":{"w":0.6},"ROT":{"w":0.5,"rot":90}}""");
        var rules = Api.LoadCropRules(db.Db);
        Assert.Equal((0.1, 0.46, 0), rules["ABP"]);    // 键归一大写，{w,x} 直读，无 rot 为 0
        Assert.Equal((0.5, 0.5, 0), rules["FC2"]);     // 旧数字格式视为右对齐 x=1-w
        Assert.Equal((0.4, 0.6, 0), rules["OK2"]);     // 无 x 时默认右对齐
        Assert.Equal((0.5, 0.5, 90), rules["ROT"]);    // rot 直读
        Assert.False(rules.ContainsKey("BAD"));        // w>1 非法跳过
        Assert.False(rules.ContainsKey("NEG"));        // w<=0 非法跳过
        Assert.False(rules.ContainsKey(""));           // 空前缀跳过
    }

    [Fact]
    public void LoadCropRules_损坏JSON返回空表()
    {
        using var db = new TempDb();
        db.Db.SetSetting("cover_crop", "not json");
        Assert.Empty(Api.LoadCropRules(db.Db));
    }

    [Fact]
    public void PrefixCropFor_最长前缀优先且大小写不敏感()
    {
        using var db = new TempDb();
        db.Db.SetSetting("cover_crop", """{"AB":{"w":0.8},"ABP":{"w":0.46,"x":0.2}}""");
        Assert.Equal((0.2, 0.46, 0), Api.PrefixCropFor(db.Db, "ABP-340"));
        Assert.Equal((0.2, 0.46, 0), Api.PrefixCropFor(db.Db, "abp-340"));
        var ab = Api.PrefixCropFor(db.Db, "AB-01"); // 只命中短前缀，旧数字格式 x=1-w 有浮点尾差
        Assert.NotNull(ab);
        Assert.Equal(0.2, ab!.Value.X, 10);
        Assert.Equal(0.8, ab.Value.W, 10);
        Assert.Null(Api.PrefixCropFor(db.Db, "XYZ-1"));
        Assert.Null(Api.PrefixCropFor(db.Db, ""));
        Assert.Null(Api.PrefixCropFor(db.Db, null));
    }

    [Fact]
    public void EffectiveCrop_单片覆盖优先于前缀规则()
    {
        using var db = new TempDb();
        db.Db.SetSetting("cover_crop", """{"ABP":{"w":0.46,"x":0.2}}""");
        // 单片窗口生效，x 缺省右对齐
        Assert.Equal((0.6, 0.4, 0), Api.EffectiveCrop(null, 0.4, null, db.Db, "ABP-340"));
        // 单片 x 越界钳制到 [0, 1-w]
        Assert.Equal((0.0, 0.4, 0), Api.EffectiveCrop(-1, 0.4, null, db.Db, "ABP-340"));
        // 无单片 -> 落到前缀规则
        Assert.Equal((0.2, 0.46, 0), Api.EffectiveCrop(null, null, null, db.Db, "ABP-340"));
        // 都没有 -> X/W 为 null（走默认启发式），rot 仍为 0
        Assert.Equal(((double?)null, (double?)null, 0), Api.EffectiveCrop(null, null, null, db.Db, "XYZ-1"));
    }

    [Fact]
    public void EffectiveCrop_旋转单片优先_未设回落规则_显式0覆盖()
    {
        using var db = new TempDb();
        db.Db.SetSetting("cover_crop", """{"ABP":{"w":0.46,"x":0.2,"rot":90}}""");
        Assert.Equal(90, Api.EffectiveCrop(null, null, null, db.Db, "ABP-340").Rot);   // 单片未设回落规则
        Assert.Equal(180, Api.EffectiveCrop(null, null, 180, db.Db, "ABP-340").Rot);    // 单片优先
        Assert.Equal(0, Api.EffectiveCrop(null, null, 0, db.Db, "ABP-340").Rot);        // 显式 0 覆盖规则
        Assert.Equal(270, Api.EffectiveCrop(null, null, -90, db.Db, "ABP-340").Rot);    // 负角归一
        Assert.Equal(0, Api.EffectiveCrop(null, null, null, db.Db, "XYZ-1").Rot);       // 无规则为 0
    }

    [Fact]
    public void MakeThumbnail_旋转先于裁切_产出尺寸随旋转变化()
    {
        using var dir = new TempDir();
        var src = Path.Combine(dir.Path, "src.png");
        // 200x100 横图：不旋转走横版默认裁右侧 46%；旋转 90° 后变 100x200 竖图不裁
        using (var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(200, 100))
            img.SaveAsPng(src);
        var plain = Path.Combine(dir.Path, "plain.jpg");
        var rotated = Path.Combine(dir.Path, "rot.jpg");
        Api.MakeThumbnail(src, plain);
        Api.MakeThumbnail(src, rotated, null, null, 90);
        var p = SixLabors.ImageSharp.Image.Identify(plain);
        var r = SixLabors.ImageSharp.Image.Identify(rotated);
        Assert.Equal((496, 539), (p.Width, p.Height));
        Assert.Equal((270, 539), (r.Width, r.Height));
    }
}
