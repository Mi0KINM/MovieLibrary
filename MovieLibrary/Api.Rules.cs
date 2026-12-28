using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// ── 自动打标规则（P2-3）──────────────────────────────────────────────────
// 条件引擎：「演员含X / 厂牌是Y / 制作商是Z / 番号前缀P / 标签含T」→「加标签A / 补系列S」。
// 挂在三个写入口：刮削写回、影片编辑保存、文件夹导入；另有 apply-all 对全库补跑。
// 尊重字段锁：锁了 tags 的影片不加标签，锁了 series 的不补系列。
// 标签动作走 ReplaceTags（其内部 NormalizeTags 会再过 tag_rules，动作值同样被词典映射）。
// 系列动作只在当前 series 为空时生效——已有系列（刮削来的或手工填的）不覆盖。
public static partial class Api
{
    internal static readonly string[] AutoRuleFields = ["tags", "series"];
    internal static readonly string[] AutoRuleConds = ["cast_has", "label_is", "company_is", "code_prefix", "tag_has"];

    private record AutoRuleInput(string? Field, string? CondKind, string? CondValue, string? ActValue);

    internal sealed record AutoRule(long Id, string Field, string CondKind, string CondValue, string ActValue);

    private static List<AutoRule> LoadAutoRules(SqliteConnection conn)
    {
        var list = new List<AutoRule>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, field, cond_kind, cond_value, act_value FROM auto_rules WHERE enabled=1";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new AutoRule(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    // 对单片应用全部启用规则，返回改动数（加中的标签数 + 系列是否补上）。无规则/无匹配零写入。
    internal static int ApplyAutoRules(SqliteConnection conn, int movieId)
    {
        var rules = LoadAutoRules(conn);
        if (rules.Count == 0) return 0;

        string cast = "", label = "", company = "", code = "", series = "", locksJson = "";
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT \"cast\", label, company, code, series, locked_fields FROM movies WHERE id=$id AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$id", movieId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return 0;
            cast = r.GetString(0); label = r.GetString(1); company = r.GetString(2);
            code = r.GetString(3); series = r.GetString(4); locksJson = r.GetString(5);
        }
        var locked = new HashSet<string>(ParseLocks(locksJson), StringComparer.Ordinal);
        var castNames = SplitCastNames(cast);
        var tags = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT tag FROM movie_tags WHERE movie_id=$id";
            cmd.Parameters.AddWithValue("$id", movieId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) tags.Add(r.GetString(0));
        }
        var tagSet = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);

        var adds = new List<string>();
        string? newSeries = null;
        foreach (var rule in rules)
        {
            var cv = rule.CondValue.Trim();
            if (cv.Length == 0) continue;
            var hit = rule.CondKind switch
            {
                "cast_has" => castNames.Any(n => string.Equals(n, cv, StringComparison.OrdinalIgnoreCase)),
                "label_is" => string.Equals(label.Trim(), cv, StringComparison.OrdinalIgnoreCase),
                "company_is" => string.Equals(company.Trim(), cv, StringComparison.OrdinalIgnoreCase),
                "code_prefix" => code.Trim().StartsWith(cv.Trim().ToUpperInvariant(), StringComparison.Ordinal),
                "tag_has" => tagSet.Contains(NormTag(cv)),
                _ => false
            };
            if (!hit) continue;
            if (rule.Field == "tags" && !locked.Contains("tags"))
            {
                var t = NormTag(rule.ActValue);
                if (t.Length > 0 && tagSet.Add(t)) adds.Add(rule.ActValue);
            }
            else if (rule.Field == "series" && !locked.Contains("series") && newSeries is null && series.Trim().Length == 0)
            {
                newSeries = MapSeries(conn, rule.ActValue);
            }
        }

        var changed = 0;
        if (adds.Count > 0)
        {
            ReplaceTags(conn, movieId, [.. tags, .. adds]);
            changed += adds.Count;
        }
        if (newSeries is not null && newSeries.Length > 0)
        {
            using var up = conn.CreateCommand();
            up.CommandText = "UPDATE movies SET series=$s WHERE id=$id";
            up.Parameters.AddWithValue("$s", newSeries);
            up.Parameters.AddWithValue("$id", movieId);
            up.ExecuteNonQuery();
            changed++;
        }
        return changed;
    }

    internal static void MapAutoRuleEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/auto-rules", () =>
        {
            var items = new List<object>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, field, cond_kind, cond_value, act_value, enabled, created_at FROM auto_rules ORDER BY id DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                items.Add(new
                {
                    id = r.GetInt64(0),
                    field = r.GetString(1),
                    condKind = r.GetString(2),
                    condValue = r.GetString(3),
                    actValue = r.GetString(4),
                    enabled = r.GetInt64(5) == 1,
                    createdAt = r.GetString(6)
                });
            return Results.Ok(new { items });
        });

        app.MapPost("/api/auto-rules", (AutoRuleInput input) =>
        {
            var field = (input.Field ?? "tags").Trim();
            var condKind = (input.CondKind ?? "").Trim();
            var condValue = (input.CondValue ?? "").Trim();
            var actValue = (input.ActValue ?? "").Trim();
            if (!AutoRuleFields.Contains(field)) return Results.BadRequest(new { ok = false, message = "动作字段不合法" });
            if (!AutoRuleConds.Contains(condKind)) return Results.BadRequest(new { ok = false, message = "条件类型不合法" });
            if (condValue.Length == 0 || condValue.Length > 100) return Results.BadRequest(new { ok = false, message = "条件值为空或过长" });
            if (actValue.Length == 0 || actValue.Length > 100) return Results.BadRequest(new { ok = false, message = "动作值为空或过长" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO auto_rules(field, cond_kind, cond_value, act_value) VALUES($f,$k,$v,$a); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$f", field);
            cmd.Parameters.AddWithValue("$k", condKind);
            cmd.Parameters.AddWithValue("$v", condValue);
            cmd.Parameters.AddWithValue("$a", actValue);
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            BumpMeta();
            return Results.Ok(new { ok = true, id });
        });

        app.MapPost("/api/auto-rules/{id:long}/toggle", (long id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE auto_rules SET enabled = 1 - enabled WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return Results.NotFound();
            BumpMeta();
            return Results.Ok(new { ok = true });
        });

        app.MapDelete("/api/auto-rules/{id:long}", (long id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM auto_rules WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            BumpMeta();
            return Results.Ok(new { ok = true });
        });

        // 全库补跑：新建/修改规则后对存量影片一次性生效。规则数少、逐片一条 SELECT，万级库秒级完成。
        app.MapPost("/api/auto-rules/apply-all", () =>
        {
            using var conn = db.Open();
            var ids = new List<int>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM movies WHERE deleted_at IS NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read()) ids.Add(r.GetInt32(0));
            }
            var changed = 0;
            var movies = 0;
            foreach (var id in ids)
            {
                var n = ApplyAutoRules(conn, id);
                if (n > 0) { changed += n; movies++; }
            }
            if (changed > 0) BumpMeta();
            return Results.Ok(new { ok = true, movies, changed });
        });
    }
}
