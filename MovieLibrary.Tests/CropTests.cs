using Xunit;

namespace MovieLibrary.Tests;

public class CropTests
{
    [Fact]
    public void LoadCropRules_新格式_旧数字格式_非法值()
    {
        using var db = new TempDb();
        db.Db.SetSetting("cover_crop",
            """{"abp":{"w":0.46,"x":0.1},"FC2":0.5,"BAD":{"w":2},"NEG":{"w":-1},"":{"w":0.5},"OK2":{"w":0.6}}""");
        var rules = Api.LoadCropRules(db.Db);
        Assert.Equal((0.1, 0.46), rules["ABP"]);       // 键归一大写，{w,x} 直读
        Assert.Equal((0.5, 0.5), rules["FC2"]);        // 旧数字格式视为右对齐 x=1-w
        Assert.Equal((0.4, 0.6), rules["OK2"]);        // 无 x 时默认右对齐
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
        Assert.Equal((0.2, 0.46), Api.PrefixCropFor(db.Db, "ABP-340"));
        Assert.Equal((0.2, 0.46), Api.PrefixCropFor(db.Db, "abp-340"));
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
        Assert.Equal((0.6, 0.4), Api.EffectiveCrop(null, 0.4, db.Db, "ABP-340"));
        // 单片 x 越界钳制到 [0, 1-w]
        Assert.Equal((0.0, 0.4), Api.EffectiveCrop(-1, 0.4, db.Db, "ABP-340"));
        // 无单片 -> 落到前缀规则
        Assert.Equal((0.2, 0.46), Api.EffectiveCrop(null, null, db.Db, "ABP-340"));
        // 都没有 -> null（走默认启发式）
        Assert.Null(Api.EffectiveCrop(null, null, db.Db, "XYZ-1"));
    }
}
