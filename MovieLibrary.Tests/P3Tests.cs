using Xunit;

namespace MovieLibrary.Tests;

// P3 体验增强：批量编辑（字段锁口径）、合集表语义、最久没看排序
public class P3Tests
{
    private static int InsertMovie(TempDb db, string sqlValues)
    {
        db.Exec($"INSERT INTO movies(title, year, director, cast, company, series, original_title, label, source, code, release_date, duration, rating, review, comment, poster, thumb) VALUES({sqlValues})");
        return Convert.ToInt32(db.Scalar("SELECT MAX(id) FROM movies"));
    }

    private const string V = "'t', 2024, '', '', '', '', '', '', '', 'P3TEST-1', '', 0, 0, '', '', '', ''";

    [Fact]
    public void BatchEdit_RespectsLocks_AndAppliesRatingTagsSeries()
    {
        using var db = new TempDb();
        var a = InsertMovie(db, V);
        var b = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-2"));
        db.Exec($"UPDATE movies SET locked_fields='[\"tags\",\"series\"]' WHERE id={b}");
        db.Exec($"INSERT INTO movie_tags(movie_id, tag) VALUES({b}, '旧标签')");

        var changed = Api.BatchEditMovies(db.Db, [a, b], 4.5, false, ["新标签"], [], "系列X", false);

        Assert.Equal(2, changed); // rating 不在锁白名单，b 也算改动
        Assert.Equal(4.5, Convert.ToDouble(db.Scalar($"SELECT rating FROM movies WHERE id={a}")));
        Assert.Equal(4.5, Convert.ToDouble(db.Scalar($"SELECT rating FROM movies WHERE id={b}")));
        Assert.Equal("系列X", db.Scalar($"SELECT series FROM movies WHERE id={a}"));
        Assert.Equal("", db.Scalar($"SELECT series FROM movies WHERE id={b}")); // 锁 series 不动
        var tagsA = db.Column($"SELECT tag FROM movie_tags WHERE movie_id={a} ORDER BY tag");
        Assert.Equal(["新标签"], tagsA);
        var tagsB = db.Column($"SELECT tag FROM movie_tags WHERE movie_id={b} ORDER BY tag");
        Assert.Equal(["旧标签"], tagsB); // 锁 tags 不动
    }

    [Fact]
    public void BatchEdit_RemoveTags_CaseInsensitive_AndClearRating()
    {
        using var db = new TempDb();
        var a = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-3"));
        db.Exec($"UPDATE movies SET rating=3 WHERE id={a}");
        db.Exec($"INSERT INTO movie_tags(movie_id, tag) VALUES({a}, 'Cosplay'), ({a}, '保持')");

        Api.BatchEditMovies(db.Db, [a], null, true, [], ["cosplay"], null, false);

        Assert.Equal(0d, Convert.ToDouble(db.Scalar($"SELECT rating FROM movies WHERE id={a}")));
        Assert.Equal(["保持"], db.Column($"SELECT tag FROM movie_tags WHERE movie_id={a}"));
    }

    [Fact]
    public void Collections_Table_DedupAndAppend()
    {
        using var db = new TempDb();
        var m1 = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-4"));
        var m2 = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-5"));
        db.Exec("INSERT INTO collections(name) VALUES('测试合集')");
        var cid = Convert.ToInt64(db.Scalar("SELECT id FROM collections"));

        // INSERT OR IGNORE：同片重复加入不产生第二行（端点靠它去重）
        db.Exec($"INSERT OR IGNORE INTO collection_items(collection_id, movie_id, sort) VALUES({cid},{m1},1)");
        db.Exec($"INSERT OR IGNORE INTO collection_items(collection_id, movie_id, sort) VALUES({cid},{m1},9)");
        db.Exec($"INSERT OR IGNORE INTO collection_items(collection_id, movie_id, sort) VALUES({cid},{m2},2)");
        Assert.Equal(2L, Convert.ToInt64(db.Scalar($"SELECT COUNT(*) FROM collection_items WHERE collection_id={cid}")));
        Assert.Equal(1L, Convert.ToInt64(db.Scalar($"SELECT sort FROM collection_items WHERE movie_id={m1}")));

        // 列表按 sort 排序取片
        var order = db.Column($"SELECT m.code FROM movies m JOIN collection_items ci ON ci.movie_id=m.id WHERE ci.collection_id={cid} ORDER BY ci.sort, ci.movie_id");
        Assert.Equal(["P3TEST-4", "P3TEST-5"], order);
    }

    [Fact]
    public void UnseenSort_NeverViewedFirst_ThenOldestViewed()
    {
        using var db = new TempDb();
        var a = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-6")); // 从没看过（默认 ''）
        var b = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-7"));
        var c = InsertMovie(db, V.Replace("P3TEST-1", "P3TEST-8"));
        db.Exec($"UPDATE movies SET last_viewed='2026-06-01 00:00:00' WHERE id={b}");
        db.Exec($"UPDATE movies SET last_viewed='2026-01-01 00:00:00' WHERE id={c}");
        Assert.Equal("", db.Scalar($"SELECT last_viewed FROM movies WHERE id={a}"));

        // 与 Api.cs sort=unseen 同款排序串
        var order = db.Column($"SELECT id FROM movies ORDER BY last_viewed ASC, id DESC");
        Assert.Equal(a, int.Parse(order[0]));
        Assert.Equal(c, int.Parse(order[1])); // 更久没看的排前
        Assert.Equal(b, int.Parse(order[2]));
    }
}
