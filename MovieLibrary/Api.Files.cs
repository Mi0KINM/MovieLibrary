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

    // 删除即真删：记录连同封面目录、剧照文件、标签关联一并抹掉，不再经过回收站
    private static bool HardDeleteMovie(SqliteConnection conn, string postersDir, int id)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM movies WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return false;
        }
        // 建表带 ON DELETE CASCADE，但连接未显式开 foreign_keys，子表仍显式清干净
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM movie_tags WHERE movie_id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM attachments WHERE movie_id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        var dir = Path.Combine(postersDir, id.ToString());
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (Exception ex) { Log.Error($"影片 #{id} 封面目录删除失败", ex); }
        return true;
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
