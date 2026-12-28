using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// ── 死号管理页（P2-5）────────────────────────────────────────────────────
// 聚合 scrape_jobs 里 error_kind='not_found' 的失败任务（自动重试绝不碰的死号），
// 提供清单、重试、放弃与 CSV 导出。放弃落 dead_codes 账本：AddCodesToPool 会拦截，
// 雷达/订阅/手动落池都不会把已放弃的死号再灌回队列；重试即从账本删除并重新入队。
public static partial class Api
{
    private record DeadCodesInput(string?[]? Codes);

    private static List<string> CleanDeadCodes(string?[]? codes) =>
        (codes ?? []).Select(c => NormCode(c ?? "")).Where(c => c.Length > 0 && c.Length <= 60)
            .Distinct(StringComparer.Ordinal).ToList();

    // 死号清单核心（页面与导出共用）：按番号聚合失败次数与最近信息，标注当前状态
    internal static List<(string Code, int Attempts, string LastAt, string Message, bool InLib, bool Abandoned, bool Active)> LoadDeadCodes(Db db)
    {
        using var conn = db.Open();
        var rows = new List<(string code, int attempts, string lastAt, string msg)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT code COLLATE NOCASE AS c, COUNT(*) AS n, MAX(finished_at) AS lastAt, MAX(message) AS msg
                FROM scrape_jobs WHERE status='fail' AND error_kind='not_found' AND code <> ''
                GROUP BY c ORDER BY lastAt DESC LIMIT 5000
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? "" : r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3)));
        }
        var dead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT code FROM dead_codes";
            using var r = cmd.ExecuteReader();
            while (r.Read()) dead.Add(r.GetString(0));
        }
        return rows.Select(row =>
        {
            var norm = NormCode(row.code);
            var inLib = FindActiveMovieByCode(conn, norm) is not null;
            bool active;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT 1 FROM scrape_jobs WHERE code=$c AND status IN('queued','running','hold','dup') LIMIT 1";
                cmd.Parameters.AddWithValue("$c", norm);
                active = cmd.ExecuteScalar() is not null;
            }
            return (norm, row.attempts, row.lastAt, row.msg, inLib, dead.Contains(norm), active);
        }).ToList();
    }

    internal static void MapDeadEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/deadcodes", () =>
        {
            var items = LoadDeadCodes(db).Select(d => new
            {
                code = d.Code, attempts = d.Attempts, lastAt = d.LastAt, message = d.Message,
                inLib = d.InLib, abandoned = d.Abandoned, active = d.Active
            }).ToList();
            return Results.Ok(new
            {
                items,
                counts = new
                {
                    total = items.Count,
                    abandoned = items.Count(i => i.abandoned),
                    inLib = items.Count(i => i.inLib),
                    pending = items.Count(i => !i.abandoned && !i.inLib)
                }
            });
        });

        // 重试：从放弃账本删除（若在）并重新入队。已在库/仍有活跃任务的跳过；
        // force=0：若期间番号已入库，队列的本地判重会把它延后成 dup 而不是白刮
        app.MapPost("/api/deadcodes/retry", (DeadCodesInput input) =>
        {
            var codes = CleanDeadCodes(input.Codes);
            if (codes.Count == 0) return Results.BadRequest(new { ok = false, message = "番号列表为空" });
            using var conn = db.Open();
            int enqueued = 0, skipped = 0;
            foreach (var code in codes)
            {
                if (FindActiveMovieByCode(conn, code) is not null) { skipped++; continue; }
                using (var act = conn.CreateCommand())
                {
                    act.CommandText = "SELECT 1 FROM scrape_jobs WHERE code=$c AND status IN('queued','running','hold','dup') LIMIT 1";
                    act.Parameters.AddWithValue("$c", code);
                    if (act.ExecuteScalar() is not null) { skipped++; continue; }
                }
                using (var del = conn.CreateCommand())
                {
                    del.CommandText = "DELETE FROM dead_codes WHERE code=$c";
                    del.Parameters.AddWithValue("$c", code);
                    del.ExecuteNonQuery();
                }
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO scrape_jobs(code, status, force) VALUES($c,'queued',0)";
                ins.Parameters.AddWithValue("$c", code);
                ins.ExecuteNonQuery();
                enqueued++;
            }
            if (enqueued > 0) KickJobsRunner(db);
            return Results.Ok(new { ok = true, enqueued, skipped });
        });

        // 放弃：落 dead_codes 账本，池/雷达/订阅不再把它灌回来
        app.MapPost("/api/deadcodes/abandon", (DeadCodesInput input) =>
        {
            var codes = CleanDeadCodes(input.Codes);
            if (codes.Count == 0) return Results.BadRequest(new { ok = false, message = "番号列表为空" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO dead_codes(code, note) VALUES($c, $n)";
            var pC = cmd.Parameters.Add("$c", SqliteType.Text);
            cmd.Parameters.AddWithValue("$n", "死号管理页放弃");
            var n = 0;
            foreach (var code in codes) { pC.Value = code; n += cmd.ExecuteNonQuery(); }
            return Results.Ok(new { ok = true, abandoned = n });
        });

        // 撤销放弃：只删账本，不自动入队（重试按钮才入队）
        app.MapPost("/api/deadcodes/restore", (DeadCodesInput input) =>
        {
            var codes = CleanDeadCodes(input.Codes);
            if (codes.Count == 0) return Results.BadRequest(new { ok = false, message = "番号列表为空" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM dead_codes WHERE code=$c";
            var pC = cmd.Parameters.Add("$c", SqliteType.Text);
            var n = 0;
            foreach (var code in codes) { pC.Value = code; n += cmd.ExecuteNonQuery(); }
            return Results.Ok(new { ok = true, restored = n });
        });

        app.MapGet("/api/deadcodes/export", () =>
        {
            var sb = new StringBuilder();
            sb.Append("code,attempts,lastAt,inLib,abandoned,message\r\n");
            foreach (var d in LoadDeadCodes(db))
            {
                string Esc(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
                sb.Append(d.Code).Append(',').Append(d.Attempts).Append(',')
                  .Append(Esc(d.LastAt)).Append(',').Append(d.InLib ? 1 : 0).Append(',')
                  .Append(d.Abandoned ? 1 : 0).Append(',').Append(Esc(d.Message)).Append("\r\n");
            }
            // UTF-8 BOM：Excel 直开不乱码（与整库导出 CSV 同口径）
            var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return Results.File(bytes, "text/csv", "deadcodes.csv");
        });
    }
}
