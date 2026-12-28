using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// ── 订阅追新（P1-5）───────────────────────────────────────────────────────
// Whisparr 式「关注某演员/厂牌，其新作自动进池」：subscriptions 表存订阅对象，
// 扫描时演员走 sidecar /v1/actor-works（javdb 演员页）、厂牌走 /v1/label-works
// （javdb maker 搜索精确命中 + maker 页翻页），番号 NormCode 后落池 source='subscribe'。
// 落池核心 AddCodesToPool 天然幂等：已在库→done、池内活跃→跳过，只有真新作留 pending，
// 所以「追新」不需要自己记已见集合——库与池就是账本。触发点：手动扫描（单条/全部）与
// 每日例程的 subscribe 步（Api.Schedule.cs）。
public static partial class Api
{
    private static readonly string[] SubKinds = ["actor", "label"];
    private record SubAddInput(string? Kind, string? Name);
    private record SubScanInput(long? Id);

    // 扫单条订阅：返回 (ok, 摘要, 扫到数, 新入池数)。sidecar 不可达先拉起再重试一次（与雷达同款）。
    internal static async Task<(bool ok, string message, int found, int added)> ScanSubscriptionAsync(Db db, string kind, string name)
    {
        var path = (kind == "label" ? "/v1/label-works?name=" : "/v1/actor-works?name=")
            + Uri.EscapeDataString(name) + "&limit=800";
        var url = SidecarBase(db) + path;
        string body;
        try
        {
            body = await RadarFetchAsync(url);
        }
        catch (Exception e1)
        {
            if (await EnsureSidecarRunningAsync(db) is null)
                return (false, "sidecar 不可达且拉起失败", 0, 0);
            try { body = await RadarFetchAsync(url); }
            catch (Exception e2) { return (false, "请求失败: " + (e2.Message.Length > 4 ? e2.Message : e1.Message), 0, 0); }
        }
        var codes = new List<string>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "扫描失败" : "扫描失败";
                return (false, err, 0, 0);
            }
            if (root.TryGetProperty("items", out var arr))
                foreach (var it in arr.EnumerateArray())
                    if (it.TryGetProperty("code", out var cEl))
                    {
                        var c = NormCode(cEl.GetString() ?? "");
                        if (c.Length > 0 && c.Length <= 60) codes.Add(c);
                    }
        }
        catch (Exception e) { return (false, "解析响应失败: " + e.Message, 0, 0); }
        codes = codes.Distinct(StringComparer.Ordinal).ToList();
        if (codes.Count == 0) return (true, "没有扫到作品", 0, 0);
        var note = name.Length > 200 ? name[..200] : name;
        var (added, inLib, dup) = AddCodesToPool(db, codes, "subscribe", note);
        return (true, $"扫到 {codes.Count} · 新入池 {added} · 已在库 {inLib} · 池内重复 {dup}", codes.Count, added);
    }

    private static void UpdateSubScanResult(Db db, long id, bool ok, string message)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE subscriptions SET last_scan=datetime('now','localtime'), last_result=$r WHERE id=$id";
        cmd.Parameters.AddWithValue("$r", (ok ? "" : "失败：") + message);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // 扫全部启用订阅（例程 subscribe 步与「扫描全部」共用）：逐条串行，单条失败不中断。
    internal static async Task<(int total, int ok, int added)> ScanSubscriptionsAsync(Db db)
    {
        var rows = new List<(long id, string kind, string name)>();
        using (var conn = db.Open())
        using (var c = conn.CreateCommand())
        {
            c.CommandText = "SELECT id, kind, name FROM subscriptions WHERE enabled=1 ORDER BY id";
            using var r = c.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        int ok = 0, added = 0;
        foreach (var (id, kind, name) in rows)
        {
            var (sok, msg, _, a) = await ScanSubscriptionAsync(db, kind, name);
            if (sok) { ok++; added += a; }
            UpdateSubScanResult(db, id, sok, msg);
        }
        return (rows.Count, ok, added);
    }

    internal static void MapSubscribeEndpoints(WebApplication app, Db db)
    {
        app.MapGet("/api/subscriptions", () =>
        {
            var items = new List<object>();
            using var conn = db.Open();
            using var c = conn.CreateCommand();
            c.CommandText = "SELECT id, kind, name, enabled, last_scan, last_result, created_at FROM subscriptions ORDER BY id DESC";
            using var r = c.ExecuteReader();
            while (r.Read())
                items.Add(new
                {
                    id = r.GetInt64(0),
                    kind = r.GetString(1),
                    name = r.GetString(2),
                    enabled = r.GetInt64(3) != 0,
                    lastScan = r.GetString(4),
                    lastResult = r.GetString(5),
                    createdAt = r.GetString(6)
                });
            return Results.Ok(new { items });
        });

        // 添加（upsert）：同 kind+name 已存在则重新启用并刷新名字大小写，不重复建行
        app.MapPost("/api/subscriptions/add", (SubAddInput input) =>
        {
            var kind = (input.Kind ?? "").Trim().ToLowerInvariant();
            if (!SubKinds.Contains(kind)) return Results.BadRequest(new { ok = false, message = "订阅类型须为 actor 或 label" });
            var name = (input.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > 100) return Results.BadRequest(new { ok = false, message = "名称为空或过长（≤100）" });
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO subscriptions(kind, name) VALUES($k,$n)
                ON CONFLICT(kind, name) DO UPDATE SET enabled=1
                """;
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$n", name);
            var existed = cmd.ExecuteNonQuery() == 0;
            return Results.Ok(new { ok = true, existed });
        });

        app.MapPost("/api/subscriptions/{id:long}/toggle", (long id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE subscriptions SET enabled = 1 - enabled WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return Results.NotFound();
            using var q = conn.CreateCommand();
            q.CommandText = "SELECT enabled FROM subscriptions WHERE id=$id";
            q.Parameters.AddWithValue("$id", id);
            return Results.Ok(new { ok = true, enabled = Convert.ToInt64(q.ExecuteScalar()) != 0 });
        });

        app.MapDelete("/api/subscriptions/{id:long}", (long id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM subscriptions WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        // 扫描：带 id 扫单条，不带扫全部启用订阅。逐条串行（sidecar 内部自带限流），
        // 结果写回 last_scan/last_result 并随响应回传。
        app.MapPost("/api/subscriptions/scan", async (SubScanInput? input) =>
        {
            if (input?.Id is { } id)
            {
                string kind = "", name = "";
                using (var conn = db.Open())
                using (var c = conn.CreateCommand())
                {
                    c.CommandText = "SELECT kind, name FROM subscriptions WHERE id=$id";
                    c.Parameters.AddWithValue("$id", id);
                    using var r = c.ExecuteReader();
                    if (!r.Read()) return Results.NotFound();
                    kind = r.GetString(0);
                    name = r.GetString(1);
                }
                var (ok, msg, found, added) = await ScanSubscriptionAsync(db, kind, name);
                UpdateSubScanResult(db, id, ok, msg);
                return ok
                    ? Results.Ok(new { ok = true, message = msg, found, added })
                    : Results.Json(new { ok = false, message = msg }, statusCode: 502);
            }
            var (total, okCount, addedAll) = await ScanSubscriptionsAsync(db);
            return Results.Ok(new { ok = true, total, success = okCount, added = addedAll, message = total == 0 ? "没有启用的订阅" : $"订阅 {total} · 成功 {okCount} · 新入池 {addedAll}" });
        });
    }
}
