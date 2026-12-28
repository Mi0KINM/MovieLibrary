using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Color = SixLabors.ImageSharp.Color;
using Rectangle = SixLabors.ImageSharp.Rectangle;
using Size = SixLabors.ImageSharp.Size;

namespace MovieLibrary;

public static partial class Api
{
    private static string GuessMime(byte[] b) => ExtFromBytes(b) switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "image/jpeg"
    };

    private static string ExtFromBytes(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
        if (b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F') return ".gif";
        if (b.Length >= 2 && b[0] == 'B' && b[1] == 'M') return ".bmp";
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return ".webp";
        return ".jpg";
    }


    private static int InsertAttachmentRow(SqliteConnection conn, AttachmentDto a)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = a.Id > 0
            ? """
              INSERT INTO attachments(id,movie_id,kind,path,note,source_url,sort)
              VALUES($id,$mid,$kind,$path,'',$surl,$sort)
              RETURNING id;
              """
            : """
              INSERT INTO attachments(movie_id,kind,path,note,source_url,sort)
              VALUES($mid,$kind,$path,'',$surl,$sort)
              RETURNING id;
              """;
        if (a.Id > 0) cmd.Parameters.AddWithValue("$id", a.Id);
        cmd.Parameters.AddWithValue("$mid", a.MovieId);
        cmd.Parameters.AddWithValue("$kind", a.Kind);
        cmd.Parameters.AddWithValue("$path", a.Path);
        cmd.Parameters.AddWithValue("$surl", a.SourceUrl);
        cmd.Parameters.AddWithValue("$sort", a.Sort);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static AttachmentDto? GetAttachment(SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id,movie_id,kind,path,sort,source_url FROM attachments WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new AttachmentDto(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5)) : null;
    }

    private static (long Id, string Title)? FindActiveMovieByCode(SqliteConnection conn, string code)
    {
        // 空番号不参与查重：既能短路无意义的查询，也让下面的条件能命中部分索引
        if (string.IsNullOrEmpty(code)) return null;
        using var cmd = conn.CreateCommand();
        // code<>'' 必须显式写：ux_movies_code_active 是 WHERE code<>'' AND deleted_at IS NULL 的
        // 部分索引，而参数化的 code=$code 无法在编译期证明非空，优化器就放弃该索引。
        // 万级库实测：补上后番号查重从全表扫 45ms 降到索引精确查找 0.00ms（每片刮削都要查一次）。
        cmd.CommandText = "SELECT id,title FROM movies WHERE deleted_at IS NULL AND code=$code COLLATE NOCASE AND code <> '' LIMIT 1";
        cmd.Parameters.AddWithValue("$code", code);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetString(1)) : null;
    }

    // ── 封面目录命名：有番号用清洗后的番号作目录名，无番号回落 id ──────────────
    // 目录名被烤进 DB URL（movies.poster/thumb、attachments.path 存 /posters/{folder}/{file}），
    // 新文件写入一律用 PosterFolderOf（规范名），搬迁/删除一律用 FolderFromUrls 从 URL 反推
    // （磁盘现状以 URL 为准——改名失败时目录可能还留在旧名下）。别再拼第二套。
    internal static string PosterFolderOf(string? code, int id)
    {
        var c = (code ?? "").Trim();
        if (c.Length == 0) return id.ToString();
        var sb = new StringBuilder(c.Length);
        foreach (var ch in c)
            sb.Append(ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(ch) ? '_' : ch);
        // Windows 目录名不允许以点/空格结尾；番号已过 NormCode（大写+FC2 收敛），正常不会触发
        var s = sb.ToString().TrimEnd('.', ' ');
        if (s.Length == 0) return id.ToString();
        return s.Length > 100 ? s[..100] : s;
    }

    // 从 URL 列表反推影片文件当前所在目录名（第一个带目录段的 /posters/ URL 说了算），全空回落 id
    internal static string FolderFromUrls(int id, params string?[] urls)
    {
        foreach (var u in urls)
        {
            var rel = RelativeUrl(u ?? "");
            var slash = rel.IndexOf('/');
            if (slash > 0) return rel[..slash];
        }
        return id.ToString();
    }

    private static void AddUrlFolder(HashSet<string> set, string? url)
    {
        var rel = RelativeUrl(url ?? "");
        var slash = rel.IndexOf('/');
        if (slash > 0) set.Add(rel[..slash]);
    }

    // 目录改名唯一出口：Directory.Move 成功后才重写三处 URL 前缀；失败保持旧目录原名、
    // URL 不动（文件仍可访问），只记日志——改名永远不阻塞编辑/恢复主流程。
    // 目标目录已存在（sanitize 折叠同名等极端情况）时放弃，回落维持现状。
    // conn 不得处于外层事务中（调用点都在 Commit 之后）。
    internal static bool TryRenamePosterFolder(SqliteConnection conn, string postersDir, int id, string fromFolder, string toFolder)
    {
        if (fromFolder.Length == 0 || string.Equals(fromFolder, toFolder, StringComparison.OrdinalIgnoreCase)) return false;
        var src = Path.Combine(postersDir, fromFolder);
        var dst = Path.Combine(postersDir, toFolder);
        if (!Directory.Exists(src)) return false;
        if (Directory.Exists(dst))
        {
            Log.Warn($"影片 #{id} 封面目录改名放弃：目标目录 {toFolder} 已存在");
            return false;
        }
        try { Directory.Move(src, dst); }
        catch (Exception ex) { Log.Warn($"影片 #{id} 封面目录改名失败 {fromFolder}→{toFolder}：" + RootMsg(ex)); return false; }
        var oldP = "/posters/" + fromFolder + "/";
        var newP = "/posters/" + toFolder + "/";
        try
        {
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                // REPLACE 只命中原样前缀（文件名无斜杠不会二次出现）；LIKE 里的 _ 通配只会放宽
                // 行内匹配，而行已被 id 钉死，无害
                cmd.CommandText = "UPDATE movies SET poster=REPLACE(poster,$o,$n), thumb=REPLACE(thumb,$o,$n) WHERE id=$id";
                cmd.Parameters.AddWithValue("$o", oldP);
                cmd.Parameters.AddWithValue("$n", newP);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE attachments SET path=REPLACE(path,$o,$n) WHERE movie_id=$id";
                cmd.Parameters.AddWithValue("$o", oldP);
                cmd.Parameters.AddWithValue("$n", newP);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex)
        {
            // 目录已挪而 URL 未改：下次启动迁移或体检还能对上（URL 前缀与实际目录不一致会被重扫）
            Log.Error($"影片 #{id} 封面目录改名后 URL 重写失败", ex);
            return false;
        }
        return true;
    }

    // 删除即真删：记录连同封面目录、剧照文件、标签关联一并抹掉，不再经过回收站
    // 真删前把行数据 + 关联表落成 tombstone，封面目录整体挪进 trashDir 而不是删掉。
    // 批前备份（Api.Backup.cs）是整库级且不含 posters，救不了单条误删；只恢复 db 行的话
    // 封面目录已被删光，等于恢复出一堆没封面的条目。
    private static bool HardDeleteMovie(SqliteConnection conn, string postersDir, int id, string? trashDir = null)
    {
        if (trashDir is not null && !WriteDeleteTombstone(conn, trashDir, id)) trashDir = null;
        // 删除前收集影片文件可能所在的全部目录名：规范目录（番号或 id）、id 目录、
        // URL 反推目录——历史上改名失败会让文件分裂在旧目录下，漏一个就留孤儿
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id.ToString() };
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT code, poster, thumb FROM movies WHERE id=$id";
            q.Parameters.AddWithValue("$id", id);
            using var r = q.ExecuteReader();
            if (!r.Read()) return false;
            folders.Add(PosterFolderOf(r.IsDBNull(0) ? "" : r.GetString(0), id));
            AddUrlFolder(folders, r.IsDBNull(1) ? "" : r.GetString(1));
            AddUrlFolder(folders, r.IsDBNull(2) ? "" : r.GetString(2));
        }
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT path FROM attachments WHERE movie_id=$id";
            q.Parameters.AddWithValue("$id", id);
            using var r = q.ExecuteReader();
            while (r.Read()) AddUrlFolder(folders, r.IsDBNull(0) ? "" : r.GetString(0));
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM movies WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return false;
        }
        // 建表带 ON DELETE CASCADE，但连接未显式开 foreign_keys，子表仍显式清干净
        foreach (var table in new[] { "movie_tags", "movie_actors", "attachments" })
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"DELETE FROM {table} WHERE movie_id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
        foreach (var folder in folders)
        {
            var dir = Path.Combine(postersDir, folder);
            try
            {
                if (trashDir is not null && Directory.Exists(dir))
                {
                    var dest = Path.Combine(trashDir, "posters", folder);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    Directory.Move(dir, dest);
                }
                else if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception ex) { Log.Error($"影片 #{id} 封面目录清理失败：{folder}", ex); }
        }
        return true;
    }

    private static bool WriteDeleteTombstone(SqliteConnection conn, string trashDir, int id)
    {
        try
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM movies WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return false;
                for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            }
            var tags = new List<string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT tag FROM movie_tags WHERE movie_id=$id ORDER BY tag";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                while (r.Read()) tags.Add(r.GetString(0));
            }
            var atts = new List<object>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT kind,path,note,source_url,sort FROM attachments WHERE movie_id=$id ORDER BY sort, id";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    atts.Add(new { kind = r.GetString(0), path = r.GetString(1), note = r.GetString(2), source_url = r.GetString(3), sort = r.GetInt32(4) });
            }
            Directory.CreateDirectory(trashDir);
            File.WriteAllText(Path.Combine(trashDir, $"movie-{id}.json"),
                JsonSerializer.Serialize(new { movie = row, tags, attachments = atts }));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"影片 #{id} 删除快照写入失败（本次删除不可恢复）：" + RootMsg(ex));
            return false;
        }
    }

    // 一次删除操作（单条或一批）共用一个回收目录，便于整批一起恢复；只保留最近 TrashKeep 份
    internal const int TrashKeep = 30;

    internal static string? NewTrashDir(Db db)
    {
        try
        {
            var backups = Path.Combine(Path.GetDirectoryName(db.DbPath)!, "backups");
            var dir = Path.Combine(backups, "delete-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            PruneTrashDirs(backups);
            return dir;
        }
        catch (Exception ex)
        {
            Log.Warn("创建删除快照目录失败，本次删除不可恢复：" + RootMsg(ex));
            return null;
        }
    }

    private static void PruneTrashDirs(string backupsDir)
    {
        try
        {
            foreach (var d in Directory.GetDirectories(backupsDir, "delete-*")
                         .OrderByDescending(p => Path.GetFileName(p), StringComparer.Ordinal)
                         .Skip(TrashKeep))
                Directory.Delete(d, true);
        }
        catch (Exception ex) { Log.Warn("清理过期删除快照失败：" + RootMsg(ex)); }
    }

    // 精确恢复：只还原指定条目，不做整库回滚（那会把快照之后的新增与编辑一起丢掉）。
    // dirName 来自请求体，只接受 backups/ 下的 delete-* 单层目录名，杜绝路径穿越。
    internal static (int Restored, int Skipped, List<string> Titles) RestoreDeletedMovies(Db db, string postersDir, string? dirName, int[] ids)
    {
        var titles = new List<string>();
        var restored = 0;
        var skipped = 0;
        var name = (dirName ?? "").Trim();
        if (!name.StartsWith("delete-", StringComparison.Ordinal) || name.Contains('/') || name.Contains('\\') || name.Contains(".."))
            return (0, ids.Length, titles);
        var backups = Path.Combine(Path.GetDirectoryName(db.DbPath)!, "backups");
        var trashDir = Path.Combine(backups, name);
        if (!Directory.Exists(trashDir)) return (0, ids.Length, titles);
        using var conn = db.Open();
        var cols = new HashSet<string>(StringComparer.Ordinal);
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(movies)";
            using var r = info.ExecuteReader();
            while (r.Read()) cols.Add(r.GetString(1));
        }
        foreach (var id in ids.Distinct())
        {
            var file = Path.Combine(trashDir, $"movie-{id}.json");
            if (!File.Exists(file)) { skipped++; continue; }
            JsonElement doc;
            try { doc = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)); }
            catch (Exception ex) { Log.Warn($"读取删除快照失败 movie-{id}.json：" + RootMsg(ex)); skipped++; continue; }
            if (!doc.TryGetProperty("movie", out var mv) || mv.ValueKind != JsonValueKind.Object) { skipped++; continue; }
            // 番号已被重新占用时不覆盖现役条目，交给用户手工比对
            using (var dup = conn.CreateCommand())
            {
                dup.CommandText = "SELECT COUNT(*) FROM movies WHERE id=$id";
                dup.Parameters.AddWithValue("$id", id);
                if (Convert.ToInt64(dup.ExecuteScalar()) > 0) { skipped++; continue; }
            }
            // 列名一律取自 PRAGMA table_info 的白名单，tombstone 里多出来的键直接忽略
            var fields = mv.EnumerateObject()
                .Where(p => cols.Contains(p.Name) && p.Name != "id")
                .ToList();
            try
            {
                using var tx = conn.BeginTransaction();
                using (var ins = conn.CreateCommand())
                {
                    ins.CommandText = $"INSERT INTO movies(id,{string.Join(",", fields.Select(f => f.Name))}) " +
                                      $"VALUES($id,{string.Join(",", fields.Select(f => "$" + f.Name))})";
                    ins.Parameters.AddWithValue("$id", id);
                    foreach (var f in fields) ins.Parameters.AddWithValue("$" + f.Name, JsonValue(f.Value));
                    ins.ExecuteNonQuery();
                }
                if (doc.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array)
                    foreach (var t in tg.EnumerateArray())
                    {
                        var tag = t.GetString();
                        if (string.IsNullOrWhiteSpace(tag)) continue;
                        using var ti = conn.CreateCommand();
                        ti.CommandText = "INSERT OR IGNORE INTO movie_tags(movie_id,tag) VALUES($id,$t)";
                        ti.Parameters.AddWithValue("$id", id);
                        ti.Parameters.AddWithValue("$t", tag);
                        ti.ExecuteNonQuery();
                    }
                var cast = mv.TryGetProperty("cast", out var cv) ? cv.GetString() : null;
                ReplaceActors(conn, id, cast);
                if (doc.TryGetProperty("attachments", out var at) && at.ValueKind == JsonValueKind.Array)
                    foreach (var a in at.EnumerateArray())
                    {
                        // 附件 id 不还原：自增 id 可能已被新附件占用，而 path 里已含 movie_id，换 id 不影响引用
                        using var ai = conn.CreateCommand();
                        ai.CommandText = "INSERT INTO attachments(movie_id,kind,path,note,source_url,sort) VALUES($id,$k,$p,$n,$s,$o)";
                        ai.Parameters.AddWithValue("$id", id);
                        ai.Parameters.AddWithValue("$k", a.TryGetProperty("kind", out var k) ? k.GetString() ?? "image" : "image");
                        ai.Parameters.AddWithValue("$p", a.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "");
                        ai.Parameters.AddWithValue("$n", a.TryGetProperty("note", out var n) ? n.GetString() ?? "" : "");
                        ai.Parameters.AddWithValue("$s", a.TryGetProperty("source_url", out var s) ? s.GetString() ?? "" : "");
                        ai.Parameters.AddWithValue("$o", a.TryGetProperty("sort", out var so) && so.ValueKind == JsonValueKind.Number ? so.GetInt32() : 0);
                        ai.ExecuteNonQuery();
                    }
                tx.Commit();
            }
            catch (Exception ex)
            {
                Log.Error($"恢复影片 #{id} 失败", ex);
                skipped++;
                continue;
            }
            // 封面目录还原：旧快照按 id 命名、新快照按番号命名，改名失败的历史快照还可能
            // 两个目录都有——按 tombstone 收出全部候选目录，存在哪个还原哪个
            var code = mv.TryGetProperty("code", out var codeEl) ? codeEl.GetString() ?? "" : "";
            var posterU = mv.TryGetProperty("poster", out var pEl) ? pEl.GetString() ?? "" : "";
            var thumbU = mv.TryGetProperty("thumb", out var tEl) ? tEl.GetString() ?? "" : "";
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { id.ToString(), PosterFolderOf(code, id) };
            AddUrlFolder(folders, posterU);
            AddUrlFolder(folders, thumbU);
            if (doc.TryGetProperty("attachments", out var at2) && at2.ValueKind == JsonValueKind.Array)
                foreach (var a in at2.EnumerateArray())
                    AddUrlFolder(folders, a.TryGetProperty("path", out var pp) ? pp.GetString() : null);
            foreach (var folder in folders)
            {
                var src = Path.Combine(trashDir, "posters", folder);
                var dst = Path.Combine(postersDir, folder);
                try
                {
                    if (Directory.Exists(src) && !Directory.Exists(dst))
                    {
                        Directory.CreateDirectory(postersDir);
                        Directory.Move(src, dst);
                    }
                }
                catch (Exception ex) { Log.Error($"影片 #{id} 封面目录恢复失败：{folder}", ex); }
            }
            // 老快照恢复出来还是 id 目录时，顺手升级到番号目录并重写 URL（失败不阻塞恢复）
            var actual = FolderFromUrls(id, posterU, thumbU);
            var target = PosterFolderOf(code, id);
            TryRenamePosterFolder(conn, postersDir, id, actual, target);
            restored++;
            titles.Add(mv.TryGetProperty("title", out var tt) ? tt.GetString() ?? ("#" + id) : "#" + id);
        }
        if (restored > 0) Log.Info($"已从 {name} 恢复 {restored} 部影片（跳过 {skipped}）");
        return (restored, skipped, titles);
    }

    private static object JsonValue(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => DBNull.Value,
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        _ => e.GetRawText()
    };

    private const int PurgeMinMovies = 5;

    // 孤儿文件清理：空库/少量库/首次运行/刚迁移时跳过；只处理影片目录（posters/ 下除 actors 外）的已知图片名
    public static void PurgeOrphanFiles(Db db, string postersDir)
    {
        if (!Directory.Exists(postersDir)) return;
        using var conn = db.Open();
        long movieCount;
        using (var cnt = conn.CreateCommand())
        {
            cnt.CommandText = "SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL";
            movieCount = Convert.ToInt64(cnt.ExecuteScalar());
        }
        if (movieCount == 0)
        {
            Log.Info("孤儿文件清理已跳过：影片库为空");
            return;
        }
        if (movieCount < PurgeMinMovies)
        {
            Log.Info($"孤儿文件清理已跳过：仅有 {movieCount} 部影片，低于保护阈值 {PurgeMinMovies}");
            return;
        }
        if (db.GetSetting("purge_initialized", "") != "1")
        {
            db.SetSetting("purge_initialized", "1");
            Log.Info("孤儿文件清理首次运行，已跳过以保护存量文件");
            return;
        }

        var candidates = ScanOrphanFiles(db, postersDir);
        if (candidates.Count == 0)
        {
            Log.Info("孤儿文件清理：没有发现可清理文件");
            return;
        }
        Log.Info($"孤儿文件清理：准备删除 {candidates.Count} 个文件，清单如下");
        foreach (var c in candidates.Take(500)) Log.Info("  - " + c.Rel);
        if (candidates.Count > 500) Log.Info($"  ... 其余 {candidates.Count - 500} 个略");
        var deleted = DeleteOrphans(postersDir, candidates);
        Log.Info($"孤儿文件清理完成：删除 {deleted}/{candidates.Count} 个文件");
    }

    // 扫描与删除拆开：启动时的自动清理带一堆保护性早退（空库/小库/首次运行），
    // 而设置页的「库体检」是用户显式点的，需要能先只看不动、再决定是否修
    public static List<(string Full, string Rel)> ScanOrphanFiles(Db db, string postersDir)
    {
        var candidates = new List<(string Full, string Rel)>();
        if (!Directory.Exists(postersDir)) return candidates;
        using var conn = db.Open();
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT poster, thumb FROM movies";
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    referenced.Add(RelativeUrl(r.GetString(0)));
                    referenced.Add(RelativeUrl(r.GetString(1)));
                }
            cmd.CommandText = "SELECT path FROM attachments";
            using (var r = cmd.ExecuteReader())
                while (r.Read()) referenced.Add(RelativeUrl(r.GetString(0)));
            cmd.CommandText = "SELECT avatar FROM actor_info WHERE avatar <> ''";
            using (var r = cmd.ExecuteReader())
                while (r.Read()) referenced.Add(RelativeUrl(r.GetString(0)));
        }

        foreach (var dir in Directory.EnumerateDirectories(postersDir))
        {
            var dirName = Path.GetFileName(dir);
            // 目录名不再限于数字 id（番号目录是任意清洗后字符串），只排除演员头像命名空间
            if (dirName.Length == 0 || dirName.Equals("actors", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var fileName = Path.GetFileName(file);
                if (!ImgExts.Contains(Path.GetExtension(fileName).ToLowerInvariant())) continue;
                if (!(fileName.StartsWith("poster_", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("thumb_", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("hl_", StringComparison.OrdinalIgnoreCase))) continue;
                var rel = RelativePath(postersDir, file);
                if (!referenced.Contains(rel)) candidates.Add((file, rel));
            }
        }
        return candidates;
    }

    // 删完顺手收掉空掉的 posters/{id}/ 目录，否则会攒出一堆空壳
    public static int DeleteOrphans(string postersDir, List<(string Full, string Rel)> candidates)
    {
        var deleted = 0;
        foreach (var (full, rel) in candidates)
        {
            try { File.Delete(full); deleted++; }
            catch (Exception ex) { Log.Error("删除孤儿文件失败：" + rel, ex); }
        }
        if (Directory.Exists(postersDir))
            foreach (var dir in Directory.EnumerateDirectories(postersDir))
            {
                var dirName = Path.GetFileName(dir);
                if (dirName.Length == 0 || dirName.Equals("actors", StringComparison.OrdinalIgnoreCase)) continue;
                try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
            }
        return deleted;
    }

    // 库体检：孤儿文件清理 / 重号合并 / 头像自愈原先只在启动时静默跑，跑完什么结果都看不到。
    // 这里把它们变成用户能先看报告、再决定修不修的入口——fix=false 时一个字节都不动。
    public static object RunLibraryCheckup(Db db, string postersDir, bool fix)
    {
        using var conn = db.Open();
        long Scalar(string sql)
        {
            using var c = conn.CreateCommand();
            c.CommandText = sql;
            return Convert.ToInt64(c.ExecuteScalar() ?? 0L);
        }
        var movieCount = Scalar("SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL");
        var noPoster = Scalar("SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND poster = ''");
        var noMeta = Scalar("SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND (duration = 0 OR release_date = '')");
        var noCode = Scalar("SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND code = ''");
        // 关联表里的悬挂行：ReplaceActors 是唯一写入口，正常不该有，有了说明哪条路径绕过了它
        var orphanActorRows = Scalar("SELECT COUNT(*) FROM movie_actors a WHERE NOT EXISTS(SELECT 1 FROM movies m WHERE m.id = a.movie_id)");

        // 重号与查重同一口径（NOCASE 折叠），列出 id 才知道要合哪几条
        var dupCodes = new List<object>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT code COLLATE NOCASE AS c, COUNT(*) AS n, group_concat(id) AS ids FROM movies WHERE deleted_at IS NULL AND code <> '' GROUP BY c HAVING n > 1 ORDER BY n DESC LIMIT 50";
            using var r = cmd.ExecuteReader();
            while (r.Read()) dupCodes.Add(new { code = r.GetString(0), count = r.GetInt32(1), ids = r.GetString(2) });
        }

        var orphans = ScanOrphanFiles(db, postersDir);

        // avatar 指向已不存在的文件：后台批量任务会重下，但「坏了多少个」此前无处可看
        var missingAvatars = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name, avatar FROM actor_info WHERE avatar <> ''";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var av = r.GetString(1);
                if (av.Length == 0) continue;
                var full = AvatarPathOf(postersDir, av);
                if (full is null || !File.Exists(full)) missingAvatars.Add(r.GetString(0));
            }
        }

        var backups = Path.Combine(Path.GetDirectoryName(db.DbPath)!, "backups");
        var trashSnapshots = Directory.Exists(backups) ? Directory.GetDirectories(backups, "delete-*").Length : 0;

        // 疑似重复封面（P2-4）：phash 分桶比对，报告分组不自动修——留给人工判断换号重发
        var phashMissing = Scalar("SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND poster <> '' AND phash IS NULL");
        var coverGroups = FindDuplicateCovers(LoadPhashItems(conn));
        var dupCovers = coverGroups.Take(50).Select(g =>
        {
            var seen = new HashSet<int>();
            var members = new List<object>();
            var maxDist = 0;
            foreach (var (a, b, d) in g)
            {
                if (d > maxDist) maxDist = d;
                if (seen.Add(a.Id)) members.Add(new { id = a.Id, code = a.Code, title = a.Title, poster = a.Poster });
                if (seen.Add(b.Id)) members.Add(new { id = b.Id, code = b.Code, title = b.Title, poster = b.Poster });
            }
            return new { maxDist, members };
        }).ToList();

        object? fixedResult = null;
        if (fix)
        {
            var deleted = DeleteOrphans(postersDir, orphans);
            var merged = MergeDuplicateMovieCodes(db, postersDir);
            RepairMissingActorAvatars(db, postersDir);
            BumpMeta();
            fixedResult = new { orphanFilesDeleted = deleted, duplicatesMerged = merged, avatarsCleared = missingAvatars.Count };
        }
        return new
        {
            movieCount,
            noPoster,
            noMeta,
            noCode,
            orphanActorRows,
            orphanFiles = orphans.Count,
            orphanSample = orphans.Take(20).Select(o => o.Rel).ToArray(),
            dupGroups = dupCodes.Count,
            dupCodes,
            missingAvatars = missingAvatars.Count,
            missingAvatarSample = missingAvatars.Take(20).ToArray(),
            trashSnapshots,
            trashKeep = TrashKeep,
            phashMissing,
            dupCoverGroups = coverGroups.Count,
            dupCovers,
            fix,
            // 不能叫 fixed：那是 C# 关键字，匿名对象成员名会直接编译不过
            applied = fixedResult
        };
    }

    // 启动自愈：把 avatar 指向已不存在文件的行清空，使后台批量任务能重新下载（修复历史被误删的头像）
    public static void RepairMissingActorAvatars(Db db, string postersDir)
    {
        var stale = new List<string>();
        using var conn = db.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name, avatar FROM actor_info WHERE avatar <> ''";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var av = r.GetString(1);
                var p = AvatarPathOf(postersDir, av);
                if (p is null || !File.Exists(p)) stale.Add(r.GetString(0));
            }
        }
        if (stale.Count == 0) return;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE actor_info SET avatar='' WHERE name=$n";
            var pn = cmd.CreateParameter(); pn.ParameterName = "$n"; cmd.Parameters.Add(pn);
            foreach (var n in stale) { pn.Value = n; cmd.ExecuteNonQuery(); }
        }
        BumpMeta();
    }

    // 启动迁移：演员头像从 posters/actors/ 搬到同级 actors/，URL 前缀 /posters/actors/ → /actors/。
    // 与 MigratePosterFolders 同款约束：每目录独立 try/catch 不包大事务，失败不写标记下次重试，幂等。
    public static bool MigrateActorsDir(Db db, string postersDir, string actorsDir)
    {
        if (db.GetSetting("actors_dir_migrated", "") == "1") return false;
        var legacy = Path.Combine(postersDir, "actors");
        int moved = 0, conflicts = 0, failed = 0, rewritten = 0;
        var movedNames = new List<string>();
        if (Directory.Exists(legacy))
        {
            Directory.CreateDirectory(actorsDir);
            foreach (var sub in Directory.EnumerateDirectories(legacy))
            {
                var name = Path.GetFileName(sub);
                var dst = Path.Combine(actorsDir, name);
                if (Directory.Exists(dst)) { conflicts++; continue; }
                try { Directory.Move(sub, dst); moved++; movedNames.Add(name); }
                catch (Exception ex) { failed++; Log.Error($"头像目录迁移失败：{name}", ex); }
            }
            foreach (var f in Directory.EnumerateFiles(legacy))
            {
                var name = Path.GetFileName(f);
                var dst = Path.Combine(actorsDir, name);
                if (File.Exists(dst)) { conflicts++; continue; }
                try { File.Move(f, dst); moved++; movedNames.Add(name); }
                catch (Exception ex) { failed++; Log.Error($"头像文件迁移失败：{name}", ex); }
            }
            try { if (!Directory.EnumerateFileSystemEntries(legacy).Any()) Directory.Delete(legacy); } catch { }
        }
        using (var conn = db.Open())
        {
            // 逐项重写确实搬走的条目：失败/冲突项保持旧 URL（旧前缀解析器仍指向 posters/actors/）
            foreach (var name in movedNames)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE actor_info SET avatar='/actors/' || substr(avatar, 17) WHERE avatar LIKE '/posters/actors/' || $n || '/%' OR avatar = '/posters/actors/' || $n";
                cmd.Parameters.AddWithValue("$n", name);
                rewritten += cmd.ExecuteNonQuery();
            }
            if (failed == 0 && conflicts == 0)
            {
                // 全量搬空：整段前缀重写，顺带把用户手改等来源的旧 URL 一并归一
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE actor_info SET avatar='/actors/' || substr(avatar, 17) WHERE avatar LIKE '/posters/actors/%'";
                rewritten += cmd.ExecuteNonQuery();
            }
        }
        if (failed == 0) db.SetSetting("actors_dir_migrated", "1");
        if (moved + rewritten > 0)
            Log.Info($"头像目录迁移：搬移 {moved} 项（目标冲突跳过 {conflicts}，失败 {failed}），重写 {rewritten} 条 avatar URL");
        return moved > 0;
    }

    private static string RelativeUrl(string url) => url.StartsWith("/posters/") ? url["/posters/".Length..] : "";

    // 演员头像目录与 posters 同级：{数据目录}/actors（postersDir 的父目录 + actors）
    internal static string ActorsDirOf(string postersDir) =>
        Path.Combine(Directory.GetParent(Path.TrimEndingDirectorySeparator(postersDir))?.FullName ?? postersDir, "actors");

    // 头像 URL → 磁盘路径（显式目录版，启动迁移/体检在 Build 之前跑，不能依赖 ActorsDirStatic）：
    // 新前缀 /actors/，兼容迁移前旧 /posters/actors/
    internal static string? AvatarPathOf(string postersDir, string url)
    {
        if (url.StartsWith("/actors/"))
            return Path.Combine(ActorsDirOf(postersDir), url["/actors/".Length..].Replace('/', Path.DirectorySeparatorChar));
        if (url.StartsWith("/posters/"))
            return Path.Combine(postersDir, url["/posters/".Length..].Replace('/', Path.DirectorySeparatorChar));
        return null;
    }

    private static string RelativePath(string postersDir, string fullPath) => Path.GetRelativePath(postersDir, fullPath).Replace('\\', '/');

    private static string? MoveIntoMovieFolder(string postersDir, int movieId, string url)
    {
        var rel = RelativeUrl(url);
        if (rel.Length == 0 || rel.Contains('/')) return null;
        var src = Path.Combine(postersDir, rel);
        if (!File.Exists(src)) return null;
        var dir = Path.Combine(postersDir, movieId.ToString());
        Directory.CreateDirectory(dir);
        File.Move(src, Path.Combine(dir, rel), true);
        return "/posters/" + movieId + "/" + rel;
    }

    // 番号唯一索引迁移：先合并存量重复（保留最早记录，补齐空字段并迁移标签/附件文件），再建活动记录唯一索引
    public static bool MergeDuplicateMovieCodes(Db db, string postersDir)
    {
        var merged = 0;
        using var conn = db.Open();
        var codes = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT UPPER(TRIM(code)) FROM movies
                WHERE deleted_at IS NULL AND TRIM(code) <> ''
                GROUP BY UPPER(TRIM(code)) HAVING COUNT(*) > 1 ORDER BY 1
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) codes.Add(r.GetString(0));
        }
        foreach (var code in codes)
        {
            using var tx = conn.BeginTransaction();
            try
            {
                merged += MergeMovieGroup(conn, postersDir, code);
                tx.Commit();
            }
            catch (Exception ex)
            {
                tx.Rollback();
                Log.Error($"合并重复番号 {code} 失败，已回滚数据库", ex);
            }
        }
        try
        {
            using var idx = conn.CreateCommand();
            idx.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS ux_movies_code_active
                ON movies(code COLLATE NOCASE) WHERE code <> '' AND deleted_at IS NULL;
                """;
            idx.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Error("创建番号唯一索引失败", ex); }
        if (merged > 0)
        {
            BumpMeta();
            Log.Info($"番号迁移：已合并 {merged} 条重复记录");
        }
        return merged > 0;
    }

    private sealed record MovieMergeRow(
        int Id, string Title, int? Year, string Director, string Cast, string Company, string Series,
        string OriginalTitle, string Label, string Source, string Code, string ReleaseDate, int Duration,
        double Rating, string Review, string Comment, string Poster, string Thumb, double? CropX, double? CropW, int? CropRot);

    private static int MergeMovieGroup(SqliteConnection conn, string postersDir, string code)
    {
        var rows = new List<MovieMergeRow>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id,title,year,director,"cast",company,series,original_title,label,source,code,release_date,
                       duration,rating,review,comment,poster,thumb,crop_x,crop_w,crop_rot
                FROM movies WHERE deleted_at IS NULL AND UPPER(TRIM(code))=$code ORDER BY id
                """;
            cmd.Parameters.AddWithValue("$code", code);
            using var r = cmd.ExecuteReader();
            string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            while (r.Read())
                rows.Add(new MovieMergeRow(
                    r.GetInt32(0), S(1), r.IsDBNull(2) ? null : r.GetInt32(2), S(3), S(4), S(5), S(6),
                    S(7), S(8), S(9), S(10), S(11), r.GetInt32(12), r.GetDouble(13), S(14), S(15),
                    S(16), S(17), r.IsDBNull(18) ? null : r.GetDouble(18), r.IsDBNull(19) ? null : r.GetDouble(19),
                    r.IsDBNull(20) ? null : r.GetInt32(20)));
        }
        if (rows.Count < 2) return 0;
        var keeper = rows[0];
        // 合并目标目录 = keeper 文件当前实际所在目录（可能是 id 目录也可能是番号目录，
        // 启动迁移稍后会统一收敛到番号），不硬编码任何一种命名
        var keeperFolder = FolderFromUrls(keeper.Id, keeper.Poster, keeper.Thumb, FirstAttachmentPath(conn, keeper.Id));
        foreach (var duplicate in rows.Skip(1))
        {
            var dupFolder = FolderFromUrls(duplicate.Id, duplicate.Poster, duplicate.Thumb, FirstAttachmentPath(conn, duplicate.Id));
            var poster = keeper.Poster;
            var thumb = keeper.Thumb;
            if (poster.Length == 0 && duplicate.Poster.Length > 0)
                poster = MoveMovieFile(postersDir, dupFolder, keeperFolder, duplicate.Poster);
            if (thumb.Length == 0)
            {
                if (duplicate.Thumb.Length > 0 && duplicate.Thumb != duplicate.Poster)
                    thumb = MoveMovieFile(postersDir, dupFolder, keeperFolder, duplicate.Thumb);
                else if (poster.Length > 0)
                    thumb = poster;
            }
            keeper = keeper with
            {
                Title = keeper.Title.Length > 0 ? keeper.Title : duplicate.Title,
                Year = keeper.Year ?? duplicate.Year,
                Director = keeper.Director.Length > 0 ? keeper.Director : duplicate.Director,
                Cast = keeper.Cast.Length > 0 ? keeper.Cast : duplicate.Cast,
                Company = keeper.Company.Length > 0 ? keeper.Company : duplicate.Company,
                Series = keeper.Series.Length > 0 ? keeper.Series : duplicate.Series,
                OriginalTitle = keeper.OriginalTitle.Length > 0 ? keeper.OriginalTitle : duplicate.OriginalTitle,
                Label = keeper.Label.Length > 0 ? keeper.Label : duplicate.Label,
                Source = keeper.Source.Length > 0 ? keeper.Source : duplicate.Source,
                ReleaseDate = keeper.ReleaseDate.Length > 0 ? keeper.ReleaseDate : duplicate.ReleaseDate,
                Duration = keeper.Duration != 0 ? keeper.Duration : duplicate.Duration,
                Rating = keeper.Rating != 0 ? keeper.Rating : duplicate.Rating,
                Review = keeper.Review.Length > 0 ? keeper.Review : duplicate.Review,
                Comment = keeper.Comment.Length > 0 ? keeper.Comment : duplicate.Comment,
                Poster = poster,
                Thumb = thumb,
                CropX = keeper.CropX ?? duplicate.CropX,
                CropW = keeper.CropW ?? duplicate.CropW,
                CropRot = keeper.CropRot ?? duplicate.CropRot
            };

            using (var tags = conn.CreateCommand())
            {
                tags.CommandText = """
                    INSERT OR IGNORE INTO movie_tags(movie_id,tag) SELECT $keep,tag FROM movie_tags WHERE movie_id=$dup;
                    DELETE FROM movie_tags WHERE movie_id=$dup;
                    """;
                tags.Parameters.AddWithValue("$keep", keeper.Id);
                tags.Parameters.AddWithValue("$dup", duplicate.Id);
                tags.ExecuteNonQuery();
            }

            var atts = new List<(int Id, string Path)>();
            using (var ac = conn.CreateCommand())
            {
                ac.CommandText = "SELECT id,path FROM attachments WHERE movie_id=$id";
                ac.Parameters.AddWithValue("$id", duplicate.Id);
                using var ar = ac.ExecuteReader();
                while (ar.Read()) atts.Add((ar.GetInt32(0), ar.GetString(1)));
            }
            foreach (var a in atts)
            {
                var np = MoveMovieFile(postersDir, dupFolder, keeperFolder, a.Path);
                using var au = conn.CreateCommand();
                au.CommandText = "UPDATE attachments SET movie_id=$keep,path=$p WHERE id=$id";
                au.Parameters.AddWithValue("$keep", keeper.Id);
                au.Parameters.AddWithValue("$p", np);
                au.Parameters.AddWithValue("$id", a.Id);
                au.ExecuteNonQuery();
            }

            using (var del = conn.CreateCommand())
            {
                del.CommandText = "DELETE FROM movies WHERE id=$id";
                del.Parameters.AddWithValue("$id", duplicate.Id);
                del.ExecuteNonQuery();
            }
            try
            {
                var dupDir = Path.Combine(postersDir, dupFolder);
                if (Directory.Exists(dupDir) && !Directory.EnumerateFileSystemEntries(dupDir).Any())
                    Directory.Delete(dupDir);
            }
            catch { }
            Log.Info($"番号 {code}：影片 #{duplicate.Id} 已合并到 #{keeper.Id}《{keeper.Title}》");
        }

        using var up = conn.CreateCommand();
        up.CommandText = """
            UPDATE movies SET title=$title, year=$year, director=$director, cast=$cast, company=$company,
                series=$series, original_title=$original_title, label=$label, source=$source, code=$code,
                release_date=$release_date, duration=$duration, rating=$rating, review=$review,
                comment=$comment, poster=$poster, thumb=$thumb, crop_x=$cx, crop_w=$cw, crop_rot=$cr WHERE id=$id
            """;
        up.Parameters.AddWithValue("$title", keeper.Title);
        up.Parameters.AddWithValue("$year", (object?)keeper.Year ?? DBNull.Value);
        up.Parameters.AddWithValue("$director", keeper.Director);
        up.Parameters.AddWithValue("$cast", keeper.Cast);
        up.Parameters.AddWithValue("$company", keeper.Company);
        up.Parameters.AddWithValue("$series", keeper.Series);
        up.Parameters.AddWithValue("$original_title", keeper.OriginalTitle);
        up.Parameters.AddWithValue("$label", keeper.Label);
        up.Parameters.AddWithValue("$source", keeper.Source);
        up.Parameters.AddWithValue("$code", code);
        up.Parameters.AddWithValue("$release_date", keeper.ReleaseDate);
        up.Parameters.AddWithValue("$duration", keeper.Duration);
        up.Parameters.AddWithValue("$rating", keeper.Rating);
        up.Parameters.AddWithValue("$review", keeper.Review);
        up.Parameters.AddWithValue("$comment", keeper.Comment);
        up.Parameters.AddWithValue("$poster", keeper.Poster);
        up.Parameters.AddWithValue("$thumb", keeper.Thumb);
        up.Parameters.AddWithValue("$cx", keeper.CropX is null ? DBNull.Value : keeper.CropX);
        up.Parameters.AddWithValue("$cw", keeper.CropW is null ? DBNull.Value : keeper.CropW);
        up.Parameters.AddWithValue("$cr", keeper.CropRot is null ? DBNull.Value : keeper.CropRot);
        up.Parameters.AddWithValue("$id", keeper.Id);
        up.ExecuteNonQuery();
        return rows.Count - 1;
    }

    private static string FirstAttachmentPath(SqliteConnection conn, int movieId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path FROM attachments WHERE movie_id=$id ORDER BY sort, id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", movieId);
        return cmd.ExecuteScalar() as string ?? "";
    }

    private static string MoveMovieFile(string postersDir, string fromFolder, string toFolder, string url)
    {
        var rel = RelativeUrl(url);
        if (rel.Length == 0 || !rel.StartsWith(fromFolder + "/", StringComparison.OrdinalIgnoreCase)) return url;
        var src = Path.Combine(postersDir, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(src)) return url;
        var dir = Path.Combine(postersDir, toFolder);
        try
        {
            Directory.CreateDirectory(dir);
            var name = Path.GetFileName(src);
            var dest = Path.Combine(dir, name);
            if (File.Exists(dest))
            {
                var stem = Path.GetFileNameWithoutExtension(name);
                var ext = Path.GetExtension(name);
                var n = 1;
                do { dest = Path.Combine(dir, $"{stem}_dup{n++}{ext}"); } while (File.Exists(dest));
            }
            File.Move(src, dest);
            return $"/posters/{toFolder}/{Path.GetFileName(dest)}";
        }
        catch (Exception ex)
        {
            Log.Error($"合并影片文件迁移失败 {fromFolder} -> {toFolder}：{rel}", ex);
            return url;
        }
    }

    public static bool MigrateToMovieFolders(Db db, string postersDir)
    {
        var movedAny = false;
        using var conn = db.Open();
        using var tx = conn.BeginTransaction();
        var movies = new List<(int Id, string Poster, string Thumb)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, poster, thumb FROM movies";
            using var r = cmd.ExecuteReader();
            while (r.Read()) movies.Add((r.GetInt32(0), r.GetString(1), r.GetString(2)));
        }
        foreach (var m in movies)
        {
            var p = MoveIntoMovieFolder(postersDir, m.Id, m.Poster);
            var t = MoveIntoMovieFolder(postersDir, m.Id, m.Thumb);
            if (p is null && t is null) continue;
            movedAny = true;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET poster=$p, thumb=$t WHERE id=$id";
            cmd.Parameters.AddWithValue("$p", p ?? m.Poster);
            cmd.Parameters.AddWithValue("$t", t ?? m.Thumb);
            cmd.Parameters.AddWithValue("$id", m.Id);
            cmd.ExecuteNonQuery();
        }
        var atts = new List<(int Id, int MovieId, string Path)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, movie_id, path FROM attachments";
            using var r = cmd.ExecuteReader();
            while (r.Read()) atts.Add((r.GetInt32(0), r.GetInt32(1), r.GetString(2)));
        }
        foreach (var a in atts)
        {
            var np = MoveIntoMovieFolder(postersDir, a.MovieId, a.Path);
            if (np is null) continue;
            movedAny = true;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE attachments SET path=$p WHERE id=$id";
            cmd.Parameters.AddWithValue("$p", np);
            cmd.Parameters.AddWithValue("$id", a.Id);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return movedAny;
    }

    // 存量封面目录迁移：posters/{id} → posters/{番号}。每片独立 try/catch、不包大事务
    // （BackfillMovieActors 的教训：包大事务会让首启直接崩掉整个应用）；有失败不写标记，
    // 下次启动重试。幂等：URL 前缀已是规范目录的影片是纯字符串比较，零磁盘访问。
    public static bool MigratePosterFolders(Db db, string postersDir)
    {
        if (db.GetSetting("poster_folders_migrated", "") == "1") return false;
        var moved = 0;
        var failed = 0;
        var conflicts = 0;
        using var conn = db.Open();
        var rows = new List<(int Id, string Code, string Poster, string Thumb)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, code, poster, thumb FROM movies WHERE deleted_at IS NULL AND code <> ''";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        }
        foreach (var m in rows)
        {
            var target = PosterFolderOf(m.Code, m.Id);
            var actual = FolderFromUrls(m.Id, m.Poster, m.Thumb, FirstAttachmentPath(conn, m.Id));
            if (string.Equals(actual, target, StringComparison.OrdinalIgnoreCase)) continue;
            var srcDir = Path.Combine(postersDir, actual);
            if (!Directory.Exists(srcDir)) continue; // 无文件可搬（无封面或文件已丢失），URL 不动
            if (Directory.Exists(Path.Combine(postersDir, target)))
            {
                // 目标目录被占（sanitize 折叠同名等极端情况）：维持 id/旧目录命名，体检可见
                conflicts++;
                continue;
            }
            if (TryRenamePosterFolder(conn, postersDir, m.Id, actual, target)) moved++;
            else failed++;
        }
        if (moved > 0 || conflicts > 0 || failed > 0)
            Log.Info($"封面目录迁移：改名 {moved} 个，目标冲突跳过 {conflicts} 个，失败 {failed} 个");
        if (failed == 0) db.SetSetting("poster_folders_migrated", "1");
        else Log.Warn("封面目录迁移存在失败项，未写完成标记，下次启动重试");
        return moved > 0;
    }

}
