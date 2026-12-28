using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// ── 番号清单池（P1-1）─────────────────────────────────────────────────────
// 扩库链路的蓄水层：手动粘贴 / 新番雷达 / 演员补全 / 订阅追新都往池里落番号，
// 池负责与库内查重、按需入队（吃每小时配额），状态机 pending → queued → done（入库）/ dropped（放弃）。
public static partial class Api
{
    private static readonly string[] PoolSources = ["manual", "radar", "actor", "subscribe", "import"];
    private record PoolAddInput(string? Codes, string? Source, string? Note);
    private record PoolEnqueueInput(long[]? Ids);
    private record PoolStatusInput(string? Status);
    private record RadarScanInput(string? Source, int? Limit);
    private record ActorWorksInput(string? Name, int? Limit);

    // 惰性对账：池内活跃行的番号已出现在库里（任何入队/刮削/导入路径入库都算）→ 标 done 并记 movie_id。
    // 挂在 GET 前跑而不是钩子式回写：入库点太多（刮削、导入、手动、恢复），读侧收敛一次就够，幂等。
    // 批量落池共享核心（pool/add 与 /api/radar/scan 同一实现）：codes 已拆分并 NormCode 归一。
    internal static (int added, int inLib, int dupPool) AddCodesToPool(Db db, IList<string> codes, string source, string note)
    {
        int added = 0, inLib = 0, dupPool = 0;
        using var conn = db.Open();
        SyncPoolDone(conn);
        // 死号账本（P2-5）：明确放弃过的番号不再落池，雷达/订阅/手动都拦（重试死号时才会从账本删除）
        var dead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var dc = conn.CreateCommand())
        {
            dc.CommandText = "SELECT code FROM dead_codes";
            using var r = dc.ExecuteReader();
            while (r.Read()) dead.Add(r.GetString(0));
        }
        using var tx = conn.BeginTransaction();
        foreach (var code in codes)
        {
            if (dead.Contains(code)) { dupPool++; continue; }
            var movie = FindActiveMovieByCode(conn, code);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            if (movie is { } mv)
            {
                cmd.CommandText = """
                    INSERT INTO code_pool(code, source, status, note, movie_id)
                    VALUES($c,$s,'done',$n,$m)
                    ON CONFLICT(code) WHERE status IN('pending','queued') DO NOTHING
                    """;
                cmd.Parameters.AddWithValue("$m", mv.Id);
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO code_pool(code, source, status, note) VALUES($c,$s,'pending',$n)
                    ON CONFLICT(code) WHERE status IN('pending','queued') DO NOTHING
                    """;
            }
            cmd.Parameters.AddWithValue("$c", code);
            cmd.Parameters.AddWithValue("$s", source);
            cmd.Parameters.AddWithValue("$n", note);
            if (cmd.ExecuteNonQuery() == 0) dupPool++;
            else if (movie is not null) inLib++;
            else added++;
        }
        tx.Commit();
        return (added, inLib, dupPool);
    }

    private static async Task<string> RadarFetchAsync(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var resp = await SidecarHttp.GetAsync(url, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var msg = "discover HTTP " + (int)resp.StatusCode;
            try
            {
                using var d = System.Text.Json.JsonDocument.Parse(body);
                if (d.RootElement.TryGetProperty("error", out var e)) msg += ": " + e.GetString();
            }
            catch { }
            throw new HttpRequestException(msg);
        }
        return body;
    }

    // 雷达抓取共享核心（radar 端点与每日例程同一实现）：sidecar 不可达先拉起再重试一次，
    // 解析 /v1/discover 的 JSON，番号 NormCode 后去重返回；err 非空即失败（status 为对应 HTTP 码）。
    internal static async Task<(string? err, int status, List<string> codes, int pages)> FetchDiscoverAsync(Db db, string source, int limit)
    {
        var url = SidecarBase(db) + "/v1/discover?source=" + Uri.EscapeDataString(source) + "&limit=" + limit;
        string body;
        try
        {
            body = await RadarFetchAsync(url);
        }
        catch
        {
            if (await EnsureSidecarRunningAsync(db) is null)
                return ("sidecar 不可达且拉起失败", 502, [], 0);
            try { body = await RadarFetchAsync(url); }
            catch (Exception e) { return ("discover 请求失败: " + e.Message, 502, [], 0); }
        }
        var codes = new List<string>();
        var pages = 0;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "discover 失败" : "discover 失败";
                return (err, 502, [], 0);
            }
            if (root.TryGetProperty("pages", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.Number) pages = pEl.GetInt32();
            if (root.TryGetProperty("items", out var arr))
                foreach (var it in arr.EnumerateArray())
                    if (it.TryGetProperty("code", out var cEl))
                    {
                        var c = NormCode(cEl.GetString() ?? "");
                        if (c.Length > 0 && c.Length <= 60) codes.Add(c);
                    }
        }
        catch (Exception e) { return ("解析 discover 响应失败: " + e.Message, 502, [], 0); }
        return (null, 200, codes.Distinct(StringComparer.Ordinal).ToList(), pages);
    }

    // 入队共享核心（pool/enqueue 端点与每日例程同一实现）：pending（或指定 ids）逐条 INSERT
    // scrape_jobs（force=0，正常吃配额与判重延后），行标 queued 记 job_id；达阈值先走批前在线备份。
    // 返回 (扫到的行数, 实际入队数)——两者可能不等（并发下别的请求先入了队）。
    internal static (int rows, int enqueued) EnqueuePool(Db db, long[]? ids)
    {
        using var conn = db.Open();
        SyncPoolDone(conn);
        string sql = "SELECT id, code FROM code_pool WHERE status='pending'";
        if (ids is { Length: > 0 }) sql += $" AND id IN({string.Join(",", ids.Select((_, i) => "$i" + i))})";
        sql += " ORDER BY id LIMIT 20000";

        var rows = new List<(long id, string code)>();
        using (var c = conn.CreateCommand())
        {
            c.CommandText = sql;
            if (ids is { Length: > 0 })
                for (var i = 0; i < ids.Length; i++) c.Parameters.AddWithValue("$i" + i, ids[i]);
            using var r = c.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
        }
        if (rows.Count == 0) return (0, 0);

        BackupBeforeBatch(db, rows.Count);
        int enqueued = 0;
        foreach (var (id, code) in rows)
        {
            long jobId;
            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = "INSERT INTO scrape_jobs(code, status, force) VALUES($c,'queued',0); SELECT last_insert_rowid();";
                ins.Parameters.AddWithValue("$c", code);
                jobId = Convert.ToInt64(ins.ExecuteScalar());
            }
            using var up = conn.CreateCommand();
            up.CommandText = "UPDATE code_pool SET status='queued', job_id=$j, updated_at=datetime('now','localtime') WHERE id=$id AND status='pending'";
            up.Parameters.AddWithValue("$j", jobId);
            up.Parameters.AddWithValue("$id", id);
            enqueued += up.ExecuteNonQuery();
        }
        KickJobsRunner(db);
        return (rows.Count, enqueued);
    }

    internal static void SyncPoolDone(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE code_pool SET
                status = 'done',
                movie_id = (SELECT m.id FROM movies m
                            WHERE m.code = code_pool.code AND m.deleted_at IS NULL AND m.code <> ''
                            LIMIT 1),
                updated_at = datetime('now','localtime')
            WHERE status IN('pending','queued')
              AND EXISTS(SELECT 1 FROM movies m
                         WHERE m.code = code_pool.code AND m.deleted_at IS NULL AND m.code <> '')
            """;
        cmd.ExecuteNonQuery();
    }

    internal static void MapPoolEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/pool", (string? status, string? q, int? offset) =>
        {
            using var conn = db.Open();
            SyncPoolDone(conn);

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT status, COUNT(*) FROM code_pool GROUP BY status";
                using var r = c.ExecuteReader();
                while (r.Read()) counts[r.GetString(0)] = r.GetInt32(1);
            }

            var filter = status is "pending" or "queued" or "done" or "dropped" ? status : "";
            var sql = "SELECT id, code, source, status, note, movie_id, job_id, created_at FROM code_pool WHERE 1=1";
            if (filter.Length > 0) sql += " AND status = $st";
            var search = (q ?? "").Trim();
            if (search.Length > 0) sql += " AND instr(upper(code), $uq) > 0";
            sql += " ORDER BY id DESC LIMIT 500 OFFSET $off";

            var items = new List<object>();
            using (var c = conn.CreateCommand())
            {
                c.CommandText = sql;
                if (filter.Length > 0) c.Parameters.AddWithValue("$st", filter);
                if (search.Length > 0) c.Parameters.AddWithValue("$uq", search.ToUpperInvariant());
                c.Parameters.AddWithValue("$off", offset is > 0 ? offset.Value : 0);
                using var r = c.ExecuteReader();
                while (r.Read())
                    items.Add(new
                    {
                        id = r.GetInt64(0),
                        code = r.GetString(1),
                        source = r.GetString(2),
                        status = r.GetString(3),
                        note = r.GetString(4),
                        movieId = r.IsDBNull(5) ? null : (long?)r.GetInt64(5),
                        jobId = r.IsDBNull(6) ? null : (long?)r.GetInt64(6),
                        createdAt = r.GetString(7)
                    });
            }
            return Results.Ok(new
            {
                items,
                counts = new
                {
                    pending = counts.GetValueOrDefault("pending"),
                    queued = counts.GetValueOrDefault("queued"),
                    done = counts.GetValueOrDefault("done"),
                    dropped = counts.GetValueOrDefault("dropped")
                }
            });
        });

        // 批量落池：按行/逗号/空白切分，逐号 NormCode；库内已有 → 直接落 done（记 movie_id），
        // 池内活跃重复 → 跳过（唯一部分索引兜底），其余落 pending。返回三段计数供 UI 汇报。
        app.MapPost("/api/pool/add", (PoolAddInput input) =>
        {
            var raw = input.Codes ?? "";
            if (raw.Length == 0) return Results.BadRequest(new { ok = false, message = "番号列表为空" });
            if (raw.Length > 200_000) return Results.BadRequest(new { ok = false, message = "单次粘贴过大（>200KB），请分批" });
            var source = PoolSources.Contains(input.Source ?? "") ? input.Source! : "manual";
            var note = (input.Note ?? "").Trim();
            if (note.Length > 200) note = note[..200];

            var codes = raw.Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(NormCode)
                .Where(c => c.Length > 0 && c.Length <= 60)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (codes.Count == 0) return Results.BadRequest(new { ok = false, message = "没有解析出有效番号" });

            var (added, inLib, dupPool) = AddCodesToPool(db, codes, source, note);
            return Results.Ok(new { ok = true, added, inLib, dupPool, total = codes.Count });
        });

        // 新番雷达（P1-2）：调 sidecar /v1/discover 扫站点最新列表（现仅 javbus，dv cookie 过年龄门），
        // 番号经 NormCode 后复用 AddCodesToPool 落池 source=radar；已在库的自动落 done。
        app.MapPost("/api/radar/scan", async (RadarScanInput? input) =>
        {
            var src = string.IsNullOrWhiteSpace(input?.Source) ? "javbus" : input.Source!.Trim().ToLowerInvariant();
            var limit = Math.Clamp(input?.Limit ?? 60, 1, 300);
            var (err, status, codes, pages) = await FetchDiscoverAsync(db, src, limit);
            if (err is not null) return Results.Json(new { ok = false, message = err }, statusCode: status);
            if (codes.Count == 0) return Results.Ok(new { ok = true, found = 0, added = 0, inLib = 0, dupPool = 0, pages, message = "没有扫到番号" });
            var (rAdded, rInLib, rDup) = AddCodesToPool(db, codes, "radar", "");
            return Results.Ok(new { ok = true, found = codes.Count, added = rAdded, inLib = rInLib, dupPool = rDup, pages });
        });

        // 演员作品补全（P1-3）：sidecar /v1/actor-works 按 javdb 演员页扫全部作品番号，
        // 落池 source='actor'、note=演员名；已在库自动 done，池内活跃重复跳过。
        app.MapPost("/api/actor-works/scan", async (ActorWorksInput? input) =>
        {
            var name = (input?.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > 100) return Results.BadRequest(new { ok = false, message = "演员名为空或过长" });
            var limit = Math.Clamp(input?.Limit ?? 800, 1, 3000);
            var url = SidecarBase(db) + "/v1/actor-works?name=" + Uri.EscapeDataString(name) + "&limit=" + limit;
            string body;
            try
            {
                body = await RadarFetchAsync(url);
            }
            catch (Exception e1)
            {
                if (await EnsureSidecarRunningAsync(db) is null)
                    return Results.Json(new { ok = false, message = "sidecar 不可达且拉起失败" }, statusCode: 502);
                try { body = await RadarFetchAsync(url); }
                catch (Exception e2) { return Results.Json(new { ok = false, message = "actor-works 请求失败: " + (e2.Message.Length > 4 ? e2.Message : e1.Message) }, statusCode: 502); }
            }
            var codes = new List<string>();
            string? err = null;
            var pages = 0;
            string? actorUrl = null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                    err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "扫描失败" : "扫描失败";
                else
                {
                    if (root.TryGetProperty("pages", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.Number) pages = pEl.GetInt32();
                    if (root.TryGetProperty("actor_url", out var uEl)) actorUrl = uEl.GetString();
                    if (root.TryGetProperty("items", out var arr))
                        foreach (var it in arr.EnumerateArray())
                            if (it.TryGetProperty("code", out var cEl))
                            {
                                var c = NormCode(cEl.GetString() ?? "");
                                if (c.Length > 0 && c.Length <= 60) codes.Add(c);
                            }
                }
            }
            catch (Exception e) { err = "解析 actor-works 响应失败: " + e.Message; }
            if (err is not null) return Results.Json(new { ok = false, message = err }, statusCode: 502);
            codes = codes.Distinct(StringComparer.Ordinal).ToList();
            var note = name.Length > 200 ? name[..200] : name;
            if (codes.Count == 0) return Results.Ok(new { ok = true, found = 0, added = 0, inLib = 0, dupPool = 0, pages, actorUrl, message = "该演员没有扫到作品" });
            var (aAdded, aInLib, aDup) = AddCodesToPool(db, codes, "actor", note);
            return Results.Ok(new { ok = true, found = codes.Count, added = aAdded, inLib = aInLib, dupPool = aDup, pages, actorUrl });
        });

        // 入队：pending（或指定 ids）逐条 INSERT scrape_jobs（force=0，正常吃配额与判重延后），
        // 行标 queued 记 job_id。达阈值先走批前在线备份，入队后踢 runner。核心在 EnqueuePool（例程共用）。
        app.MapPost("/api/pool/enqueue", (PoolEnqueueInput input) =>
        {
            var (rows, enqueued) = EnqueuePool(db, input.Ids);
            if (rows == 0) return Results.Ok(new { ok = true, enqueued = 0, message = "没有待入队的番号" });
            return Results.Ok(new { ok = true, enqueued });
        });

        // dropped（放弃）/ pending（恢复）。放弃 queued 行时顺手取消其任务（还在排队才取消得动）
        app.MapPost("/api/pool/{id:int}/status", (int id, PoolStatusInput input) =>
        {
            var st = input.Status;
            if (st is not ("dropped" or "pending")) return Results.BadRequest(new { ok = false, message = "目标状态不合法" });
            using var conn = db.Open();
            long jobId = -1;
            string cur = "";
            using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT status, COALESCE(job_id,-1) FROM code_pool WHERE id=$id";
                c.Parameters.AddWithValue("$id", id);
                using var r = c.ExecuteReader();
                if (!r.Read()) return Results.NotFound();
                cur = r.GetString(0);
                jobId = r.GetInt64(1);
            }
            if (cur == st) return Results.Ok(new { ok = true, status = st });
            if (st == "dropped" && cur == "queued" && jobId >= 0)
            {
                using var jc = conn.CreateCommand();
                jc.CommandText = "SELECT status FROM scrape_jobs WHERE id=$j";
                jc.Parameters.AddWithValue("$j", jobId);
                var jst = jc.ExecuteScalar() as string;
                if (jst is "queued" or "hold" or "dup") MarkJobCancelled(conn, (int)jobId);
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE code_pool SET status=$s, updated_at=datetime('now','localtime') WHERE id=$id";
            cmd.Parameters.AddWithValue("$s", st);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, status = st });
        });

        app.MapDelete("/api/pool/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM code_pool WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        // 清掉终态行（done/dropped），池子回到只剩活跃条目
        app.MapPost("/api/pool/clear", () =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM code_pool WHERE status IN('done','dropped')";
            var n = cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, cleared = n });
        });
    }
}
