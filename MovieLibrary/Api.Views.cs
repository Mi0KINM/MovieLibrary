using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MovieLibrary;

// ── 保存视图（P0-3）与全局即搜（P0-4）─────────────────────────────────────
public static partial class Api
{
    private record ViewInput(string? Name, string? State);

    internal static void MapViewEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/views", () =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, state, created_at FROM saved_views ORDER BY id";
            var list = new List<object>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new { id = r.GetInt64(0), name = r.GetString(1), state = r.GetString(2), createdAt = r.GetString(3) });
            return Results.Ok(list);
        });

        // 按名字 upsert：同名保存即覆盖，视图数量天然有限，不做分页
        app.MapPost("/api/views", (ViewInput input) =>
        {
            var name = (input.Name ?? "").Trim();
            var state = (input.State ?? "").Trim();
            if (name.Length is 0 or > 40) return Results.BadRequest(new { ok = false, message = "视图名需为 1-40 字" });
            if (state.Length is 0 or > 4000) return Results.BadRequest(new { ok = false, message = "视图状态不合法" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO saved_views(name, state) VALUES($n,$s)
                ON CONFLICT(name) DO UPDATE SET state=$s
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$s", state);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, name });
        });

        app.MapDelete("/api/views/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM saved_views WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        // Ctrl+K 即搜：番号前缀 > 标题子串 > 演员前缀 > 标签子串，各段截断防大。
        // instr 免 LIKE 转义（用户输入含 % _ 时不炸语义）；演员段 42k 行级全扫可接受。
        app.MapGet("/api/quicksearch", (string? q) =>
        {
            var s = (q ?? "").Trim();
            if (s.Length == 0) return Results.Ok(new { movies = Array.Empty<object>(), actors = Array.Empty<object>(), tags = Array.Empty<object>() });
            if (s.Length > 60) s = s[..60];
            var uq = s.ToUpperInvariant();
            using var conn = db.Open();

            var movies = new List<object>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT id, code, title, poster, thumb, year, rating FROM movies
                    WHERE deleted_at IS NULL AND (instr(upper(code), $uq) = 1 OR instr(upper(title), $uq) > 0)
                    ORDER BY CASE WHEN instr(upper(code), $uq) = 1 THEN 0 ELSE 1 END, created_at DESC
                    LIMIT 8
                    """;
                cmd.Parameters.AddWithValue("$uq", uq);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    movies.Add(new { id = r.GetInt64(0), code = r.GetString(1), title = r.GetString(2), poster = r.GetString(3), thumb = r.GetString(4), year = r.IsDBNull(5) ? (int?)null : r.GetInt32(5), rating = r.IsDBNull(6) ? 0 : r.GetInt32(6) });
            }

            var actors = new List<object>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT name, COUNT(DISTINCT movie_id) n FROM movie_actors
                    WHERE instr(upper(name), $uq) = 1
                    GROUP BY name ORDER BY n DESC LIMIT 6
                    """;
                cmd.Parameters.AddWithValue("$uq", uq);
                using var r = cmd.ExecuteReader();
                while (r.Read()) actors.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            }

            var tags = new List<object>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT t.name, COUNT(mt.movie_id) n FROM tags t
                    LEFT JOIN movie_tags mt ON mt.tag = t.name
                    WHERE NOT EXISTS(SELECT 1 FROM tag_hidden h WHERE h.name = t.name)
                      AND instr(upper(t.name), $uq) > 0
                    GROUP BY t.name ORDER BY n DESC LIMIT 6
                    """;
                cmd.Parameters.AddWithValue("$uq", uq);
                using var r = cmd.ExecuteReader();
                while (r.Read()) tags.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            }

            return Results.Ok(new { movies, actors, tags });
        });
    }
}
