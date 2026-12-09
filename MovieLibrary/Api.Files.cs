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
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id,title FROM movies WHERE deleted_at IS NULL AND code=$code COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("$code", code);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), r.GetString(1)) : null;
    }

    // 软删除恢复：优先恢复仍标记为 deleted 的记录并把回收站文件移回；旧版客户端可继续 POST 完整 DTO
    private static IResult RestoreMovie(Db db, string postersDir, int id, MovieDto? fallback)
    {
        using var conn = db.Open();
        long foundId = 0;
        string code = "";
        var deleted = false;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, code, deleted_at FROM movies WHERE id=$id";
            q.Parameters.AddWithValue("$id", id);
            using var r = q.ExecuteReader();
            if (r.Read())
            {
                foundId = r.GetInt64(0);
                code = r.GetString(1);
                deleted = !r.IsDBNull(2);
            }
        }

        if (foundId != 0)
        {
            if (!deleted) return Results.Ok(GetMovie(conn, id));
            if (code.Length > 0 && FindActiveMovieByCode(conn, code) is { } conflict && conflict.Id != id)
                return Results.Conflict(new { message = $"同番号《{conflict.Title}》已存在，无法撤销", duplicateId = conflict.Id, title = conflict.Title });
            var moved = RestoreMovieFolder(postersDir, id);
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE movies SET deleted_at=NULL WHERE id=$id AND deleted_at IS NOT NULL";
                cmd.Parameters.AddWithValue("$id", id);
                if (cmd.ExecuteNonQuery() == 0)
                {
                    if (moved) MoveMovieFolderToRecycle(postersDir, id);
                    return Results.NotFound(new { message = "影片已不存在" });
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                if (moved) MoveMovieFolderToRecycle(postersDir, id);
                return Results.Conflict(new { message = "同番号影片已存在，无法撤销" });
            }
            Log.Info($"已恢复影片 #{id}，回收站文件{(moved ? "已移回" : "不存在")}");
            return Results.Ok(GetMovie(conn, id));
        }

        // 兼容旧版：记录已被硬删除时，用客户端携带的完整数据重建（文件通常已不存在）
        if (fallback is null || fallback.Id != id)
            return Results.NotFound(new { message = "影片不存在或已从回收站清理" });
        var fallbackCode = NormCode(fallback.Code);
        if (fallbackCode.Length > 0 && FindActiveMovieByCode(conn, fallbackCode) is { } dup)
            return Results.Conflict(new { message = $"同番号《{dup.Title}》已存在，无法撤销", duplicateId = dup.Id, title = dup.Title });
        try
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO movies(id,title,year,director,cast,company,series,original_title,label,source,code,release_date,duration,rating,review,comment,poster,thumb,created_at,crop_x,crop_w)
                VALUES($id,$title,$year,$director,$cast,$company,$series,$original_title,$label,$source,$code,$release_date,$duration,$rating,$review,$comment,$poster,$thumb,$created,$cx,$cw)
                """;
            cmd.Parameters.AddWithValue("$id", fallback.Id);
            cmd.Parameters.AddWithValue("$title", fallback.Title);
            cmd.Parameters.AddWithValue("$year", (object?)fallback.Year ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$director", fallback.Director);
            cmd.Parameters.AddWithValue("$cast", fallback.Cast);
            cmd.Parameters.AddWithValue("$company", fallback.Company);
            cmd.Parameters.AddWithValue("$series", MapSeries(conn, fallback.Series));
            cmd.Parameters.AddWithValue("$original_title", fallback.OriginalTitle);
            cmd.Parameters.AddWithValue("$label", fallback.Label);
            cmd.Parameters.AddWithValue("$source", fallback.Source);
            cmd.Parameters.AddWithValue("$code", fallbackCode);
            cmd.Parameters.AddWithValue("$release_date", fallback.ReleaseDate);
            cmd.Parameters.AddWithValue("$duration", fallback.Duration);
            cmd.Parameters.AddWithValue("$rating", fallback.Rating);
            cmd.Parameters.AddWithValue("$review", fallback.Review);
            cmd.Parameters.AddWithValue("$comment", fallback.Comment);
            cmd.Parameters.AddWithValue("$poster", fallback.Poster);
            cmd.Parameters.AddWithValue("$thumb", fallback.Thumb);
            cmd.Parameters.AddWithValue("$created", string.IsNullOrWhiteSpace(fallback.CreatedAt)
                ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") : fallback.CreatedAt);
            cmd.Parameters.AddWithValue("$cx", fallback.CropX is null ? DBNull.Value : fallback.CropX);
            cmd.Parameters.AddWithValue("$cw", fallback.CropW is null ? DBNull.Value : fallback.CropW);
            cmd.ExecuteNonQuery();
            ReplaceTags(conn, fallback.Id, fallback.Tags);
            foreach (var a in fallback.Attachments)
                InsertAttachmentRow(conn, a);
            tx.Commit();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return Results.Conflict(new { message = "同番号影片已存在，无法撤销" });
        }
        return Results.Ok(GetMovie(conn, id));
    }

    private const int RecycleRetentionDays = 7;

    private static string RecycleRoot(string postersDir)
    {
        var full = Path.GetFullPath(postersDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.Combine(Path.GetDirectoryName(full) ?? full, "recycle");
    }

    private static bool TryParseRecycleName(string name, out DateTime createdUtc, out int movieId)
    {
        createdUtc = default;
        movieId = 0;
        var idx = name.IndexOf('_');
        if (idx != 17) return false;
        if (!DateTime.TryParseExact(name[..idx], "yyyyMMddHHmmssfff", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out createdUtc)) return false;
        return int.TryParse(name[(idx + 1)..], out movieId) && movieId > 0;
    }

    private static string MoveMovieFolderToRecycle(string postersDir, int id)
    {
        var root = RecycleRoot(postersDir);
        Directory.CreateDirectory(root);
        var stamp = DateTime.UtcNow;
        string dest;
        do
        {
            dest = Path.Combine(root, stamp.ToString("yyyyMMddHHmmssfff") + "_" + id);
            stamp = stamp.AddMilliseconds(1);
        } while (Directory.Exists(dest));
        var src = Path.Combine(postersDir, id.ToString());
        try
        {
            if (Directory.Exists(src)) Directory.Move(src, dest);
            else Directory.CreateDirectory(dest);
        }
        catch (Exception ex)
        {
            Log.Error($"影片 #{id} 文件移入回收站失败，原文件保留", ex);
            Directory.CreateDirectory(dest);
        }
        return dest;
    }

    // 软删除：标记 deleted_at 并把封面目录移入回收站；记录不存在或已删返 null
    private static string? SoftDeleteMovie(SqliteConnection conn, string postersDir, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE movies SET deleted_at=datetime('now','localtime') WHERE id=$id AND deleted_at IS NULL";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() == 0 ? null : MoveMovieFolderToRecycle(postersDir, id);
    }

    private static bool RestoreMovieFolder(string postersDir, int id)
    {
        var root = RecycleRoot(postersDir);
        if (!Directory.Exists(root)) return false;
        var entry = Directory.EnumerateDirectories(root)
            .Where(d => TryParseRecycleName(Path.GetFileName(d), out _, out var mid) && mid == id)
            .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .FirstOrDefault();
        if (entry is null) return false;
        var dest = Path.Combine(postersDir, id.ToString());
        try
        {
            if (!Directory.Exists(dest))
            {
                Directory.Move(entry, dest);
                return true;
            }
            foreach (var file in Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(entry, file);
                var target = Path.Combine(dest, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(file, target, true);
            }
            Directory.Delete(entry, true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"影片 #{id} 回收站文件移回失败", ex);
            return false;
        }
    }

    // 清理超过保留期的回收站目录；对应记录仍是软删除状态才一并硬删除，已恢复的记录不碰
    public static void CleanupRecycleBin(Db db, string postersDir)
    {
        var root = RecycleRoot(postersDir);
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.UtcNow.AddDays(-RecycleRetentionDays);
        var removedDirs = 0;
        var removedRows = 0;
        using var conn = db.Open();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (!TryParseRecycleName(name, out var created, out var movieId))
            {
                Log.Warn("回收站存在无法识别的目录，已跳过：" + name);
                continue;
            }
            if (created >= cutoff) continue;
            string? deletedAt = null;
            var rowExists = false;
            using (var row = conn.CreateCommand())
            {
                row.CommandText = "SELECT deleted_at FROM movies WHERE id=$id";
                row.Parameters.AddWithValue("$id", movieId);
                using var r = row.ExecuteReader();
                if (r.Read())
                {
                    rowExists = true;
                    deletedAt = r.IsDBNull(0) ? null : r.GetString(0);
                }
            }
            if (rowExists && deletedAt is null)
            {
                Log.Warn($"回收站目录 {name} 对应影片已恢复，跳过清理");
                continue;
            }
            if (rowExists && DateTime.TryParseExact(deletedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var deletedLocal) && deletedLocal >= cutoff.ToLocalTime())
            {
                // 旧目录未清理干净但影片又被重新删除：以最新一次删除时间为准，避免提前硬删除
                continue;
            }
            if (rowExists)
            {
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM movies WHERE id=$id AND deleted_at IS NOT NULL";
                del.Parameters.AddWithValue("$id", movieId);
                removedRows += del.ExecuteNonQuery();
            }
            try
            {
                Directory.Delete(dir, true);
                removedDirs++;
                Log.Info($"回收站清理：已删除 {name}");
            }
            catch (Exception ex) { Log.Error($"回收站目录删除失败：{name}", ex); }
        }
        if (removedDirs > 0 || removedRows > 0)
        {
            Log.Info($"回收站清理完成：目录 {removedDirs} 个，记录 {removedRows} 条");
            BumpMeta();
        }
    }

    private const int PurgeMinMovies = 5;

    // 孤儿文件清理：空库/少量库/首次运行/刚迁移时跳过；只处理 posters/{数字id}/ 下的已知图片名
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

        var candidates = new List<(string Full, string Rel)>();
        foreach (var dir in Directory.EnumerateDirectories(postersDir))
        {
            var dirName = Path.GetFileName(dir);
            if (dirName.Length == 0 || !dirName.All(char.IsDigit)) continue;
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
        if (candidates.Count == 0)
        {
            Log.Info("孤儿文件清理：没有发现可清理文件");
            return;
        }
        Log.Info($"孤儿文件清理：准备删除 {candidates.Count} 个文件（引用 {referenced.Count} 个），清单如下");
        foreach (var c in candidates.Take(500)) Log.Info("  - " + c.Rel);
        if (candidates.Count > 500) Log.Info($"  ... 其余 {candidates.Count - 500} 个略");
        var deleted = 0;
        foreach (var (full, rel) in candidates)
        {
            try { File.Delete(full); deleted++; }
            catch (Exception ex) { Log.Error("删除孤儿文件失败：" + rel, ex); }
        }
        foreach (var dir in Directory.EnumerateDirectories(postersDir))
        {
            var dirName = Path.GetFileName(dir);
            if (dirName.Length == 0 || !dirName.All(char.IsDigit)) continue;
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
        }
        Log.Info($"孤儿文件清理完成：删除 {deleted}/{candidates.Count} 个文件");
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
                var p = av.StartsWith("/posters/")
                    ? Path.Combine(postersDir, av["/posters/".Length..].Replace('/', Path.DirectorySeparatorChar))
                    : null;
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

    private static string RelativeUrl(string url) => url.StartsWith("/posters/") ? url["/posters/".Length..] : "";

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
        double Rating, string Review, string Comment, string Poster, string Thumb, double? CropX, double? CropW);

    private static int MergeMovieGroup(SqliteConnection conn, string postersDir, string code)
    {
        var rows = new List<MovieMergeRow>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id,title,year,director,"cast",company,series,original_title,label,source,code,release_date,
                       duration,rating,review,comment,poster,thumb,crop_x,crop_w
                FROM movies WHERE deleted_at IS NULL AND UPPER(TRIM(code))=$code ORDER BY id
                """;
            cmd.Parameters.AddWithValue("$code", code);
            using var r = cmd.ExecuteReader();
            string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            while (r.Read())
                rows.Add(new MovieMergeRow(
                    r.GetInt32(0), S(1), r.IsDBNull(2) ? null : r.GetInt32(2), S(3), S(4), S(5), S(6),
                    S(7), S(8), S(9), S(10), S(11), r.GetInt32(12), r.GetDouble(13), S(14), S(15),
                    S(16), S(17), r.IsDBNull(18) ? null : r.GetDouble(18), r.IsDBNull(19) ? null : r.GetDouble(19)));
        }
        if (rows.Count < 2) return 0;
        var keeper = rows[0];
        foreach (var duplicate in rows.Skip(1))
        {
            var poster = keeper.Poster;
            var thumb = keeper.Thumb;
            if (poster.Length == 0 && duplicate.Poster.Length > 0)
                poster = MoveMovieFile(postersDir, duplicate.Id, keeper.Id, duplicate.Poster);
            if (thumb.Length == 0)
            {
                if (duplicate.Thumb.Length > 0 && duplicate.Thumb != duplicate.Poster)
                    thumb = MoveMovieFile(postersDir, duplicate.Id, keeper.Id, duplicate.Thumb);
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
                CropW = keeper.CropW ?? duplicate.CropW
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
                var np = MoveMovieFile(postersDir, duplicate.Id, keeper.Id, a.Path);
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
                var dupDir = Path.Combine(postersDir, duplicate.Id.ToString());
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
                comment=$comment, poster=$poster, thumb=$thumb, crop_x=$cx, crop_w=$cw WHERE id=$id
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
        up.Parameters.AddWithValue("$id", keeper.Id);
        up.ExecuteNonQuery();
        return rows.Count - 1;
    }

    private static string MoveMovieFile(string postersDir, int fromId, int toId, string url)
    {
        var rel = RelativeUrl(url);
        if (rel.Length == 0 || !rel.StartsWith(fromId + "/", StringComparison.Ordinal)) return url;
        var src = Path.Combine(postersDir, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(src)) return url;
        var dir = Path.Combine(postersDir, toId.ToString());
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
                do { dest = Path.Combine(dir, $"{stem}_dup{fromId}_{n++}{ext}"); } while (File.Exists(dest));
            }
            File.Move(src, dest);
            return $"/posters/{toId}/{Path.GetFileName(dest)}";
        }
        catch (Exception ex)
        {
            Log.Error($"合并影片 #{fromId} -> #{toId} 时文件迁移失败：{rel}", ex);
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

}
