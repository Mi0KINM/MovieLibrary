using System.Text.Json;
using Xunit;

namespace MovieLibrary.Tests;

public class AmaneCoverTests
{
    private static JsonElement Meta(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void AmaneCoverCandidates_全幅thumb优先于裁切poster()
    {
        var meta = Meta("""
            {"thumb_url":"/api/resources/thumb.jpg","poster_url":"https://x/p.jpg",
             "thumb_urls":["https://t1.jpg","https://t2.jpg"],
             "poster_urls":["https://p1.jpg","https://t1.jpg"]}
            """);
        Assert.Equal(new[]
        {
            "/api/resources/thumb.jpg", "https://t1.jpg", "https://t2.jpg", "https://x/p.jpg", "https://p1.jpg"
        }, Api.AmaneCoverCandidates(meta));
    }

    [Fact]
    public void AmaneCoverCandidates_无thumb时退回poster()
    {
        Assert.Equal(new[] { "https://x/p.jpg" },
            Api.AmaneCoverCandidates(Meta("""{"poster_url":"https://x/p.jpg","thumb_urls":[]}""")));
    }

    [Fact]
    public void AmaneCoverCandidates_缺字段与空串不产出候选()
    {
        Assert.Empty(Api.AmaneCoverCandidates(Meta("""{"title":"x"}""")));
        Assert.Empty(Api.AmaneCoverCandidates(Meta("""{"poster_url":"","thumb_urls":[""]}""")));
    }
}
