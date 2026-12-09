using Xunit;

namespace MovieLibrary.Tests;

public class SeriesRuleTests
{
    [Fact]
    public void ApplySeriesRules_更新存量_记规则_重链旧规则()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO movies(id,title,series) VALUES(1,'t','OLD')");
        db.Exec("INSERT INTO movies(id,title,series) VALUES(2,'t2','OLD')");
        db.Exec("INSERT INTO movies(id,title,series) VALUES(3,'t3','KEEP')");
        db.Exec("INSERT INTO series_rules(source,target) VALUES('X','OLD')");
        using var conn = db.Open();

        var moved = Api.ApplySeriesRules(conn, "OLD", "NEW");

        Assert.Equal(2, moved);
        Assert.Equal(new[] { "NEW", "NEW", "KEEP" }, db.Column("SELECT series FROM movies ORDER BY id"));
        Assert.Equal("NEW", db.Scalar("SELECT target FROM series_rules WHERE source='OLD'"));
        Assert.Equal("NEW", db.Scalar("SELECT target FROM series_rules WHERE source='X'"));
    }

    [Fact]
    public void MapSeries_大小写不敏感套用规则_撤销后不再映射()
    {
        using var db = new TempDb();
        using var conn = db.Open();
        db.Exec("INSERT INTO series_rules(source,target) VALUES('ABP Series','ABP 系列')");

        Assert.Equal("ABP 系列", Api.MapSeries(conn, " abp series "));
        Assert.Equal("SDMU Series", Api.MapSeries(conn, "SDMU Series"));
        Assert.Equal("", Api.MapSeries(conn, null));

        db.Exec("DELETE FROM series_rules WHERE source='ABP Series'");
        Assert.Equal("abp series", Api.MapSeries(conn, "abp series"));
    }
}
