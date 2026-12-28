using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MovieLibrary;

// ── phash 封面查重（P2-4）─────────────────────────────────────────────────
// 64 位 dHash（9x8 灰度梯度）在缩略图管线顺手计算：MakeThumbnail 返回哈希，
// 封面内容写入点（刮削落盘/手动上传/文件夹导入）把它存进 movies.phash（NULL=未计算）。
// 存量库靠 StartPhashBackfill 后台补齐（Interlocked 单例、自带连接、逐片计算）。
// 比对不裸 O(n²)：64 位切 4 段 16 位分桶，同桶才互为候选（鸽笼原理：hamming≤6 时
// 4 段中至少有一段完全相同），候选对再算全量 hamming，阈值 6，并查集成组。
public static partial class Api
{
    private const int PhashHammingMax = 6;
    private static int _phashRunning;
    private static int _phashTotal;
    private static int _phashDone;

    internal static ulong DHashFrom(Image<Rgba32> img)
    {
        using var small = img.Clone(ctx => ctx.Resize(9, 8, KnownResamplers.Box));
        ulong h = 0;
        var bit = 0;
        for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                if (LumaOf(small[x, y]) > LumaOf(small[x + 1, y])) h |= 1UL << bit;
                bit++;
            }
        return h;
    }

    private static int LumaOf(Rgba32 p) => (299 * p.R + 587 * p.G + 114 * p.B) / 1000;

    // 从文件算 phash：与 MakeThumbnail 同款解码上限防护；失败返回 null（调用侧保持 phash 缺失，回填下轮再试）
    internal static ulong? ComputePhashFile(string path)
    {
        try
        {
            var info = SixLabors.ImageSharp.Image.Identify(path);
            if (info is null || (long)info.Width * info.Height > MaxDecodePixels) return null;
            using var img = SixLabors.ImageSharp.Image.Load<Rgba32>(path);
            return DHashFrom(img);
        }
        catch { return null; }
    }

    internal static void UpdateMoviePhash(SqliteConnection conn, int movieId, ulong? phash)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET phash=$p WHERE id=$id";
        cmd.Parameters.AddWithValue("$p", phash is { } p ? (object)unchecked((long)p) : DBNull.Value);
        cmd.Parameters.AddWithValue("$id", movieId);
        cmd.ExecuteNonQuery();
    }

    // 存量回填：扫 phash IS NULL 且有封面的影片，从封面文件计算。进度存静态字段供前端轮询。
    internal static (bool started, int total) StartPhashBackfill(Db db, string postersDir)
    {
        var ids = new List<(int id, string poster)>();
        using (var conn = db.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, poster FROM movies WHERE deleted_at IS NULL AND poster <> '' AND phash IS NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add((r.GetInt32(0), r.GetString(1)));
        }
        if (Interlocked.CompareExchange(ref _phashRunning, 1, 0) != 0) return (false, Volatile.Read(ref _phashTotal));
        Volatile.Write(ref _phashTotal, ids.Count);
        Volatile.Write(ref _phashDone, 0);
        _ = Task.Run(() =>
        {
            try
            {
                using var conn = db.Open();
                foreach (var (id, poster) in ids)
                {
                    try
                    {
                        var file = FileFromUrl(postersDir, poster);
                        if (file is not null && File.Exists(file))
                        {
                            var ph = ComputePhashFile(file);
                            if (ph is { } v) UpdateMoviePhash(conn, id, v);
                        }
                    }
                    catch { }
                    Volatile.Write(ref _phashDone, Volatile.Read(ref _phashDone) + 1);
                }
            }
            catch (Exception ex) { Log.Warn("phash 回填失败：" + RootMsg(ex)); }
            finally { Interlocked.Exchange(ref _phashRunning, 0); }
        });
        return (true, ids.Count);
    }

    internal sealed record PhashItem(int Id, string Code, string Title, string Poster, ulong Hash);

    // 4 段 16 位分桶找候选对 → hamming ≤ 阈值 → 并查集成组。返回 (组列表, 参与影片数)。
    internal static List<List<(PhashItem A, PhashItem B, int Dist)>> FindDuplicateCovers(List<PhashItem> items)
    {
        var parent = new int[items.Count];
        for (var i = 0; i < items.Count; i++) parent[i] = i;
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[b] = a; }

        var pairDist = new Dictionary<(int, int), int>();
        for (var band = 0; band < 4; band++)
        {
            var buckets = new Dictionary<ushort, List<int>>();
            for (var i = 0; i < items.Count; i++)
            {
                var key = (ushort)(items[i].Hash >> (band * 16));
                if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = [];
                list.Add(i);
            }
            foreach (var bucket in buckets.Values)
            {
                if (bucket.Count < 2 || bucket.Count > 64) continue;   // 超大桶（纯色封面聚集）跳过，避免退化 O(n²)
                for (var a = 0; a < bucket.Count; a++)
                    for (var b = a + 1; b < bucket.Count; b++)
                    {
                        var i = bucket[a]; var j = bucket[b];
                        if (pairDist.ContainsKey((i, j))) continue;
                        var dist = System.Numerics.BitOperations.PopCount(items[i].Hash ^ items[j].Hash);
                        if (dist <= PhashHammingMax) { pairDist[(i, j)] = dist; Union(i, j); }
                    }
            }
        }
        var groups = new Dictionary<int, List<(PhashItem, PhashItem, int)>>();
        foreach (var ((i, j), dist) in pairDist)
        {
            var root = Find(i);
            if (!groups.TryGetValue(root, out var g)) groups[root] = g = [];
            g.Add((items[i], items[j], dist));
        }
        // 同组影片去重展开：pair 列表转成成员集合（组内传递闭包已由并查集保证）
        var result = new List<List<(PhashItem A, PhashItem B, int Dist)>>();
        foreach (var g in groups.Values)
        {
            var seen = new HashSet<int>();
            var members = new List<PhashItem>();
            foreach (var (a, b, _) in g)
            {
                if (seen.Add(a.Id)) members.Add(a);
                if (seen.Add(b.Id)) members.Add(b);
            }
            if (members.Count < 2) continue;
            var pairs = new List<(PhashItem, PhashItem, int)>();
            for (var a = 0; a < members.Count; a++)
                for (var b = a + 1; b < members.Count; b++)
                {
                    var dist = System.Numerics.BitOperations.PopCount(members[a].Hash ^ members[b].Hash);
                    pairs.Add((members[a], members[b], dist));
                }
            result.Add(pairs);
        }
        return result.OrderByDescending(g => g.Count).ToList();
    }

    internal static List<PhashItem> LoadPhashItems(SqliteConnection conn)
    {
        var items = new List<PhashItem>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, code, title, poster, phash FROM movies WHERE deleted_at IS NULL AND poster <> '' AND phash IS NOT NULL";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            items.Add(new PhashItem(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), unchecked((ulong)r.GetInt64(4))));
        return items;
    }

    internal static void MapPhashEndpoints(WebApplication app, Db db, string postersDir)
    {
        app.MapGet("/api/phash/status", () =>
        {
            long missing;
            using (var conn = db.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND poster <> '' AND phash IS NULL";
                missing = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }
            return Results.Ok(new
            {
                running = Volatile.Read(ref _phashRunning) == 1,
                total = Volatile.Read(ref _phashTotal),
                done = Volatile.Read(ref _phashDone),
                missing
            });
        });

        app.MapPost("/api/phash/backfill", () =>
        {
            var (started, total) = StartPhashBackfill(db, postersDir);
            return Results.Ok(new { ok = true, started, total });
        });
    }
}
