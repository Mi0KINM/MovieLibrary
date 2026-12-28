using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// ── P3 体验增强 ────────────────────────────────────────────────────────────
// 批量编辑器（P3-2）、自定义合集（P3-3）、观看记录/最久没看（P3-4）、
// 统计仪表盘（P3-5）、厂牌层级树（P3-6）。
// 批量编辑尊重字段锁：锁 tags 的影片不动标签、锁 series 的不动系列；
// rating 不在锁白名单（与刮削口径一致）总是可改。逐片独立提交，与 batch-delete 同款。
public static partial class Api
{
    private record BatchEditInput(int[]? Ids, double? SetRating, bool ClearRating, string[]? AddTags, string[]? RemoveTags, string? SetSeries, bool ClearSeries);
    private record CollectionInput(string? Name, string? Note);
    private record CollectionItemsInput(int[]? Ids);

    internal static int BatchEditMovies(Db db, int[] ids, double? setRating, bool clearRating, string[]? addTags, string[]? removeTags, string? setSeries, bool clearSeries)
    {
        using var conn = db.Open();
        var changed = 0;
        foreach (var id in ids.Distinct())
        {
            string locksJson = "", series = "";
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT locked_fields, series FROM movies WHERE id=$id AND deleted_at IS NULL";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) continue;
                locksJson = r.GetString(0); series = r.GetString(1);
            }
            var locked = new HashSet<string>(ParseLocks(locksJson), StringComparer.Ordinal);
            var hit = false;
            if (setRating is not null || clearRating)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE movies SET rating=$v WHERE id=$id";
                cmd.Parameters.AddWithValue("$v", clearRating ? 0d : Math.Clamp(setRating!.Value, 0d, 5d));
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
                hit = true;
            }
            if ((addTags is { Length: > 0 } || removeTags is { Length: > 0 }) && !locked.Contains("tags"))
            {
                var keep = new List<string>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT tag FROM movie_tags WHERE movie_id=$id";
                    cmd.Parameters.AddWithValue("$id", id);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) keep.Add(r.GetString(0));
                }
                if (removeTags is { Length: > 0 })
                {
                    var drop = new HashSet<string>(removeTags, StringComparer.OrdinalIgnoreCase);
                    keep = keep.Where(t => !drop.Contains(t)).ToList();
                }
                var adds = (addTags ?? []).Where(t => t.Trim().Length > 0).ToArray();
                // ReplaceTags 内部 NormalizeTags：新增标签同样过 tag_rules 词典映射并去重
                ReplaceTags(conn, id, [.. keep, .. adds]);
                hit = true;
            }
            if ((setSeries is { Length: > 0 } || clearSeries) && !locked.Contains("series"))
            {
                var v = clearSeries || string.IsNullOrWhiteSpace(setSeries) ? "" : MapSeries(conn, setSeries.Trim());
                if (!string.Equals(v, series, StringComparison.Ordinal))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE movies SET series=$s WHERE id=$id";
                    cmd.Parameters.AddWithValue("$s", v);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                    hit = true;
                }
            }
            if (hit) changed++;
        }
        if (changed > 0) BumpMeta();
        return changed;
    }

    internal static void MapP3Endpoints(WebApplication app, Db db)
    {
        // ===== P3-2 批量编辑 =====
        app.MapPost("/api/movies/batch-edit", (BatchEditInput input) =>
        {
            var ids = (input.Ids ?? []).Where(i => i > 0).Distinct().ToArray();
            if (ids.Length == 0) return Results.BadRequest(new { ok = false, message = "没有选择影片" });
            if (ids.Length > 20000) return Results.BadRequest(new { ok = false, message = "单次数量过大" });
            var changed = BatchEditMovies(db, ids, input.SetRating, input.ClearRating, input.AddTags, input.RemoveTags, input.SetSeries, input.ClearSeries);
            return Results.Ok(new { ok = true, movies = ids.Length, changed });
        });

        // ===== P3-4 观看记录（详情抽屉打开时打点，sort=unseen 的数据源）=====
        app.MapPost("/api/movies/{id:int}/viewed", (int id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET last_viewed=datetime('now','localtime') WHERE id=$id AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        // ===== P3-3 自定义合集 =====
        app.MapGet("/api/collections", () =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT c.id, c.name, c.note, c.created_at, COUNT(ci.movie_id) AS n,
                       COALESCE((SELECT m.poster FROM collection_items ci2 JOIN movies m ON m.id=ci2.movie_id
                                 WHERE ci2.collection_id=c.id AND m.deleted_at IS NULL AND m.poster<>''
                                 ORDER BY ci2.sort LIMIT 1), '') AS cover
                FROM collections c LEFT JOIN collection_items ci ON ci.collection_id=c.id
                GROUP BY c.id ORDER BY c.name COLLATE NOCASE
                """;
            var items = new List<object>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                items.Add(new { id = r.GetInt64(0), name = r.GetString(1), note = r.GetString(2), createdAt = r.GetString(3), count = r.GetInt64(4), cover = r.GetString(5) });
            return Results.Ok(new { items });
        });

        app.MapPost("/api/collections", (CollectionInput input) =>
        {
            var name = (input.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > 60) return Results.BadRequest(new { ok = false, message = "合集名为空或过长" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO collections(name, note) VALUES($n,$t); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$t", (input.Note ?? "").Trim());
            long id;
            try { id = Convert.ToInt64(cmd.ExecuteScalar()); }
            catch (SqliteException) { return Results.Conflict(new { ok = false, message = "同名合集已存在" }); }
            return Results.Ok(new { ok = true, id });
        });

        app.MapPut("/api/collections/{id:int}", (int id, CollectionInput input) =>
        {
            var name = (input.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > 60) return Results.BadRequest(new { ok = false, message = "合集名为空或过长" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE collections SET name=$n, note=$t WHERE id=$id";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$t", (input.Note ?? "").Trim());
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return Results.NotFound();
            return Results.Ok(new { ok = true });
        });

        app.MapDelete("/api/collections/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM collection_items WHERE collection_id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            using var c2 = conn.CreateCommand();
            c2.CommandText = "DELETE FROM collections WHERE id=$id";
            c2.Parameters.AddWithValue("$id", id);
            c2.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/collections/{id:int}/items", (int id) =>
        {
            using var conn = db.Open();
            string name = "", note = "";
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name, note FROM collections WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return Results.NotFound();
                name = r.GetString(0); note = r.GetString(1);
            }
            using var mc = conn.CreateCommand();
            mc.CommandText = """
                SELECT m.* FROM movies m JOIN collection_items ci ON ci.movie_id=m.id
                WHERE ci.collection_id=$id AND m.deleted_at IS NULL ORDER BY ci.sort, ci.movie_id
                """;
            mc.Parameters.AddWithValue("$id", id);
            var items = ReadMovies(conn, mc);
            return Results.Ok(new { name, note, items });
        });

        app.MapPost("/api/collections/{id:int}/items", (int id, CollectionItemsInput input) =>
        {
            var ids = (input.Ids ?? []).Where(i => i > 0).Distinct().ToArray();
            if (ids.Length == 0) return Results.BadRequest(new { ok = false, message = "没有选择影片" });
            using var conn = db.Open();
            int maxSort;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(MAX(sort),0) FROM collection_items WHERE collection_id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                maxSort = Convert.ToInt32(cmd.ExecuteScalar());
            }
            var added = 0;
            foreach (var mid in ids)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT OR IGNORE INTO collection_items(collection_id, movie_id, sort) VALUES($c,$m,$s)";
                ins.Parameters.AddWithValue("$c", id);
                ins.Parameters.AddWithValue("$m", mid);
                ins.Parameters.AddWithValue("$s", ++maxSort);
                added += ins.ExecuteNonQuery();
            }
            return Results.Ok(new { ok = true, added, skipped = ids.Length - added });
        });

        app.MapDelete("/api/collections/{id:int}/items/{movieId:int}", (int id, int movieId) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM collection_items WHERE collection_id=$c AND movie_id=$m";
            cmd.Parameters.AddWithValue("$c", id);
            cmd.Parameters.AddWithValue("$m", movieId);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/collections/{id:int}/reorder", (int id, CollectionItemsInput input) =>
        {
            var ids = input.Ids ?? [];
            using var conn = db.Open();
            for (var i = 0; i < ids.Length; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE collection_items SET sort=$s WHERE collection_id=$c AND movie_id=$m";
                cmd.Parameters.AddWithValue("$s", i + 1);
                cmd.Parameters.AddWithValue("$c", id);
                cmd.Parameters.AddWithValue("$m", ids[i]);
                cmd.ExecuteNonQuery();
            }
            return Results.Ok(new { ok = true });
        });

        // ===== P3-5 统计仪表盘 =====
        app.MapGet("/api/stats/dashboard", () =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            List<object> Top(string sql)
            {
                cmd.CommandText = sql;
                var list = new List<object>();
                using var r = cmd.ExecuteReader();
                while (r.Read()) list.Add(new { name = r.GetString(0), count = r.GetInt64(1) });
                return list;
            }
            var companies = Top("SELECT company, COUNT(*) FROM movies WHERE deleted_at IS NULL AND company<>'' GROUP BY company ORDER BY COUNT(*) DESC LIMIT 20");
            var labels = Top("SELECT label, COUNT(*) FROM movies WHERE deleted_at IS NULL AND label<>'' GROUP BY label ORDER BY COUNT(*) DESC LIMIT 20");
            var actors = Top("SELECT a.name, COUNT(*) FROM movie_actors a JOIN movies m ON m.id=a.movie_id WHERE m.deleted_at IS NULL GROUP BY a.name ORDER BY COUNT(*) DESC LIMIT 20");
            cmd.CommandText = "SELECT year, COUNT(*) FROM movies WHERE deleted_at IS NULL AND year IS NOT NULL AND year>0 GROUP BY year ORDER BY year";
            var years = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) years.Add(new { year = r.GetInt32(0), count = r.GetInt64(1) });
            // 库增长曲线：按月入库数 + 累计
            cmd.CommandText = "SELECT substr(created_at,1,7), COUNT(*) FROM movies WHERE deleted_at IS NULL AND created_at<>'' GROUP BY 1 ORDER BY 1";
            var growth = new List<object>();
            long cum = 0;
            using (var r = cmd.ExecuteReader())
                while (r.Read()) { cum += r.GetInt64(1); growth.Add(new { ym = r.GetString(0), n = r.GetInt64(1), cum }); }
            // 刮削命中率趋势：按天 done/fail（近 30 个有活动的天，正序返回）
            cmd.CommandText = """
                SELECT substr(finished_at,1,10) d, SUM(status='done'), SUM(status='fail')
                FROM scrape_jobs WHERE finished_at<>'' GROUP BY d ORDER BY d DESC LIMIT 30
                """;
            var trend = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    var ok = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                    var fail = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                    trend.Add(new { d = r.GetString(0), ok, fail, rate = ok + fail > 0 ? Math.Round(100.0 * ok / (ok + fail), 1) : 0 });
                }
            trend.Reverse();
            return Results.Ok(new { companies, labels, actors, years, growth, hitTrend = trend });
        });

        // ===== P3-6 厂牌层级树：label 按 company（母公司/制作商）两级聚合 =====
        app.MapGet("/api/meta/labeltree", () =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT company, label, COUNT(*) FROM movies
                WHERE deleted_at IS NULL AND label<>'' GROUP BY company, label
                """;
            var byCompany = new Dictionary<string, (long total, List<object> labels)>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    var company = r.GetString(0);
                    var n = r.GetInt64(2);
                    if (!byCompany.TryGetValue(company, out var g)) g = (0, []);
                    // 元组是值类型：累加后必须写回字典，否则 total 永远是 0
                    g.total += n;
                    g.labels.Add(new { name = r.GetString(1), count = n });
                    byCompany[company] = g;
                }
            var items = byCompany.OrderByDescending(kv => kv.Value.total)
                .Select(kv => new { company = kv.Key.Length > 0 ? kv.Key : "（未知制作商）", total = kv.Value.total, labels = kv.Value.labels })
                .ToList();
            return Results.Ok(new { items });
        });
    }
}
