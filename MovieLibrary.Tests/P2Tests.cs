using SixLabors.ImageSharp.Processing;
using Xunit;

namespace MovieLibrary.Tests;

// P2 大库整理五件套的纯后端单测：词典播种、演员合并别名、自动打标、phash 分桶、死号账本
public class P2Tests
{
    private static int InsertMovie(TempDb db, string sqlValues)
    {
        db.Exec($"INSERT INTO movies(title, year, director, cast, company, series, original_title, label, source, code, release_date, duration, rating, review, comment, poster, thumb) VALUES({sqlValues})");
        using var conn = db.Open();
        using var c = conn.CreateCommand();
        c.CommandText = "SELECT MAX(id) FROM movies";
        return Convert.ToInt32(c.ExecuteScalar());
    }

    private static object? Scalar(Microsoft.Data.Sqlite.SqliteConnection conn, string sql)
    {
        using var c = conn.CreateCommand();
        c.CommandText = sql;
        return c.ExecuteScalar();
    }

    [Fact]
    public void TagDict_无重复键_播种幂等_不覆盖用户规则()
    {
        using var db = new TempDb();
        // 访问字典即触发构造：集合初始化器里有重复键会直接抛 ArgumentException
        Assert.True(Api.TagDict.Count > 100);

        // 用户先建过一条与词典同 source 的规则 → 播种不得覆盖
        db.Exec("INSERT INTO tag_rules(source, target) VALUES('素人', '自定义素人')");
        var seeded = Api.SeedTagDict(db.Db);
        Assert.True(seeded > 100);
        using (var conn = db.Open())
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT target FROM tag_rules WHERE source='素人'";
            Assert.Equal("自定义素人", (string)c.ExecuteScalar()!);
            c.CommandText = "SELECT COUNT(*) FROM tag_rules";
            Assert.True(Convert.ToInt64(c.ExecuteScalar()) >= seeded + 1);
        }
        Assert.Equal(0, Api.SeedTagDict(db.Db));   // 版本已记，二次播种零动作
    }

    [Fact]
    public void 演员合并_改写关联表与cast_别名收敛后续写入()
    {
        using var db = new TempDb();
        var id = InsertMovie(db, "'测试片', 2020, '', '水原明梨, 别人', '', '', '', '', '', 'T-1', '', 100, 0, '', '', '', ''");
        using (var conn = db.Open())
        {
            Api.ReplaceActors(conn, id, "水原明梨, 别人");
        }

        var (ok, msg, movies) = Api.MergeActors(db.Db, "水原明梨", "Akari Mizuhara");
        Assert.True(ok, msg);
        Assert.Equal(1, movies);

        using (var conn = db.Open())
        {
            Assert.Equal(1L, (long)Scalar(conn, $"SELECT COUNT(*) FROM movie_actors WHERE movie_id={id} AND name='Akari Mizuhara'")!);
            Assert.Equal(0L, (long)Scalar(conn, "SELECT COUNT(*) FROM movie_actors WHERE name='水原明梨'")!);
            Assert.Equal("Akari Mizuhara, 别人", (string)Scalar(conn, $"SELECT \"cast\" FROM movies WHERE id={id}")!);
            Assert.Equal("Akari Mizuhara", (string)Scalar(conn, "SELECT canonical FROM actor_aliases WHERE alias='水原明梨'")!);
        }

        // 之后再刮回旧艺名：ReplaceActors 在 chokepoint 自动收敛到规范名
        using (var conn = db.Open())
        {
            Api.ReplaceActors(conn, id, "水原明梨");
            Assert.Equal("Akari Mizuhara", (string)Scalar(conn, $"SELECT name FROM movie_actors WHERE movie_id={id}")!);
        }

        // 链式压平：把规范名再合并到第三个名字，旧别名重链
        var (ok2, _, _) = Api.MergeActors(db.Db, "Akari Mizuhara", "最终名");
        Assert.True(ok2);
        using (var conn = db.Open())
        {
            Assert.Equal("最终名", (string)Scalar(conn, "SELECT canonical FROM actor_aliases WHERE alias='水原明梨'")!);
            Api.ReplaceActors(conn, id, "水原明梨");
            Assert.Equal("最终名", (string)Scalar(conn, $"SELECT name FROM movie_actors WHERE movie_id={id}")!);
        }
    }

    [Fact]
    public void 演员合并_资料互补_目标值优先()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO actor_info(name, birthday, cup, overview) VALUES('旧名', '2000-01-01', 'G', '旧简介')");
        db.Exec("INSERT INTO actor_info(name, birthday) VALUES('新名', '1999-09-09')");
        var (ok, _, _) = Api.MergeActors(db.Db, "旧名", "新名");
        Assert.True(ok);
        using var conn = db.Open();
        using var c = conn.CreateCommand();
        c.CommandText = "SELECT birthday, cup, overview FROM actor_info WHERE name='新名'";
        using (var r = c.ExecuteReader())
        {
            Assert.True(r.Read());
            Assert.Equal("1999-09-09", r.GetString(0));   // 目标已有值优先
            Assert.Equal("G", r.GetString(1));             // 空缺用来源补
            Assert.Equal("旧简介", r.GetString(2));
        }
        c.CommandText = "SELECT COUNT(*) FROM actor_info WHERE name='旧名'";
        Assert.Equal(0L, (long)c.ExecuteScalar()!);
    }

    [Fact]
    public void 自动规则_条件命中加标签_系列仅补空_尊重字段锁()
    {
        using var db = new TempDb();
        var id = InsertMovie(db, "'片1', 2024, '', '三上悠亜, 共演者', '', '', '', 'S1 NO.1 STYLE', '', 'ABC-123', '', 120, 0, '', '', '', ''");
        db.Exec("INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES('tags','cast_has','三上悠亜','三上悠亜合集')");
        db.Exec("INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES('series','label_is','S1 NO.1 STYLE','S1系列')");
        db.Exec("INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES('tags','code_prefix','ABC','ABC前缀标')");
        db.Exec("INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES('tags','cast_has','不存在的人','永不命中')");
        db.Exec("INSERT INTO auto_rules(field, cond_kind, cond_value, act_value, enabled) VALUES('tags','cast_has','共演者','停用规则', 0)");

        using (var conn = db.Open())
        {
            var changed = Api.ApplyAutoRules(conn, id);
            Assert.Equal(3, changed);   // 两标签 + 一系列
            var tags = new List<string>();
            using var c = conn.CreateCommand();
            c.CommandText = "SELECT tag FROM movie_tags WHERE movie_id=$id";
            c.Parameters.AddWithValue("$id", id);
            using (var r = c.ExecuteReader()) { while (r.Read()) tags.Add(r.GetString(0)); }
            Assert.Contains("三上悠亜合集", tags);
            Assert.Contains("ABC前缀标", tags);
            Assert.DoesNotContain("永不命中", tags);
            Assert.DoesNotContain("停用规则", tags);
            c.CommandText = "SELECT series FROM movies WHERE id=$id";
            Assert.Equal("S1系列", (string)c.ExecuteScalar()!);

            // 再跑一次零改动（幂等）
            Assert.Equal(0, Api.ApplyAutoRules(conn, id));

            // 字段锁：锁 tags + series 后新规则不生效
            c.CommandText = "UPDATE movies SET locked_fields='[\"tags\",\"series\"]', series='' WHERE id=$id";
            c.ExecuteNonQuery();
            c.CommandText = "INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES('tags','cast_has','三上悠亜','锁后新标')";
            c.ExecuteNonQuery();
            c.CommandText = "INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES('series','label_is','S1 NO.1 STYLE','锁后系列')";
            c.ExecuteNonQuery();
            Assert.Equal(0, Api.ApplyAutoRules(conn, id));
        }
    }

    [Fact]
    public void phash_分桶分组_阈值内外()
    {
        var baseHash = 0xABCD1234_567890EFUL;
        var items = new List<Api.PhashItem>
        {
            new(1, "A-1", "片1", "/posters/A-1/p.jpg", baseHash),
            new(2, "A-2", "片2", "/posters/A-2/p.jpg", baseHash ^ 0b11),                       // 距离 2 → 同组
            new(3, "B-1", "片3", "/posters/B-1/p.jpg", baseHash ^ (0x7FUL << 48)),              // 高段距离 7 且与 item2 距离 9 → 不同组
            new(4, "C-1", "片4", "/posters/C-1/p.jpg", 0x00000000_0000FFFFUL),
        };
        var groups = Api.FindDuplicateCovers(items);
        Assert.Single(groups);
        var ids = groups[0].SelectMany(p => new[] { p.A.Id, p.B.Id }).Distinct().OrderBy(i => i).ToArray();
        Assert.Equal([1, 2], ids);
    }

    [Fact]
    public void phash_同图零距离_梯度稳定()
    {
        using var img1 = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(32, 32);
        img1.Mutate(ctx => ctx.BackgroundColor(SixLabors.ImageSharp.Color.White));
        using var img2 = img1.Clone();
        Assert.Equal(Api.DHashFrom(img1), Api.DHashFrom(img2));
        Assert.Equal(0UL, Api.DHashFrom(img1));   // 纯白无梯度 → 全零
    }

    [Fact]
    public void 死号账本_放弃挡落池_清单聚合()
    {
        using var db = new TempDb();
        db.Exec("INSERT INTO scrape_jobs(code, status, error_kind, message, finished_at) VALUES('ABC-999','fail','not_found','javdb: 查无此号','2026-12-28 10:00:00')");
        db.Exec("INSERT INTO scrape_jobs(code, status, error_kind, message, finished_at) VALUES('ABC-999','fail','not_found','javdb: 查无此号','2026-12-28 11:00:00')");
        db.Exec("INSERT INTO scrape_jobs(code, status, error_kind, message, finished_at) VALUES('DEF-001','fail','timeout','超时','2026-12-28 11:00:00')");

        var list = Api.LoadDeadCodes(db.Db);
        Assert.Single(list);   // timeout 不算死号
        Assert.Equal("ABC-999", list[0].Code);
        Assert.Equal(2, list[0].Attempts);
        Assert.False(list[0].Abandoned);

        // 放弃 → 池拦截（dupPool 计数，不落 pending）
        db.Exec("INSERT OR IGNORE INTO dead_codes(code, note) VALUES('ABC-999', '测试放弃')");
        var (added, inLib, dup) = Api.AddCodesToPool(db.Db, ["ABC-999", "NEW-001"], "radar", "");
        Assert.Equal(1, added);    // NEW-001 正常落池
        Assert.Equal(1, dup);      // ABC-999 被账本挡住
        Assert.Equal(0, inLib);

        list = Api.LoadDeadCodes(db.Db);
        Assert.True(list[0].Abandoned);

        // 重试语义：删账本行后落池恢复畅通
        db.Exec("DELETE FROM dead_codes WHERE code='ABC-999'");
        var (added2, _, _) = Api.AddCodesToPool(db.Db, ["ABC-999"], "manual", "");
        Assert.Equal(1, added2);
    }
}
