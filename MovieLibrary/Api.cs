using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MovieLibrary;

public static class Api
{
    public static WebApplication Build(Db db, string postersDir, int port = 0)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();

        var embedded = new EmbeddedFileProvider(Assembly.GetExecutingAssembly(), "MovieLibrary.wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = embedded });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = embedded });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(postersDir),
            RequestPath = "/posters"
        });

        app.MapGet("/api/movies", (string? q, string? tag, string? series, double? minRate, int? year, string? sort, int page, int pageSize) =>
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var where = new List<string>();
            var pars = new List<SqliteParameter>();
            void Add(string cond, string name, object? value)
            {
                where.Add(cond);
                pars.Add(new SqliteParameter(name, value ?? DBNull.Value));
            }
            if (!string.IsNullOrWhiteSpace(q))
                Add("(m.title LIKE $q OR m.director LIKE $q OR m.cast LIKE $q OR m.company LIKE $q OR m.series LIKE $q OR m.review LIKE $q)", "$q", $"%{q.Trim()}%");
            if (!string.IsNullOrWhiteSpace(tag))
                Add("EXISTS(SELECT 1 FROM movie_tags t WHERE t.movie_id=m.id AND t.tag=$tag)", "$tag", tag);
            if (!string.IsNullOrWhiteSpace(series))
                Add("m.series = $series", "$series", series);
            if (minRate is > 0)
                Add("m.rating >= $minRate", "$minRate", minRate.Value);
            if (year.HasValue)
                Add("m.year = $year", "$year", year.Value);
            var order = sort switch
            {
                "rating" => "m.rating DESC, m.id DESC",
                "year" => "m.year DESC, m.id DESC",
                "title" => "m.title COLLATE NOCASE ASC, m.id DESC",
                _ => "m.id DESC"
            };
            var whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";
            using var conn = db.Open();
            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(*) FROM movies m {whereSql}";
            countCmd.Parameters.AddRange(pars.ToArray());
            var total = Convert.ToInt32(countCmd.ExecuteScalar());

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT m.* FROM movies m {whereSql} ORDER BY {order} LIMIT $limit OFFSET $offset";
            foreach (var p in pars) cmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
            cmd.Parameters.AddWithValue("$limit", pageSize);
            cmd.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
            var items = ReadMovies(conn, cmd);
            return Results.Ok(new { items, total, page, pageSize });
        });

        app.MapGet("/api/movies/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            return movie is null ? Results.NotFound() : Results.Ok(movie);
        });

        app.MapPost("/api/movies", (MovieInput input) =>
        {
            if (string.IsNullOrWhiteSpace(input.Title)) return Results.BadRequest("片名不能为空");
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            var id = InsertMovie(conn, input, null);
            tx.Commit();
            return Results.Ok(GetMovie(conn, (int)id));
        });

        app.MapPut("/api/movies/{id:int}", (int id, MovieInput input) =>
        {
            if (string.IsNullOrWhiteSpace(input.Title)) return Results.BadRequest("片名不能为空");
            using var conn = db.Open();
            var old = GetMovie(conn, id);
            if (old is null) return Results.NotFound();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE movies SET title=$title, year=$year, director=$director,
                    cast=$cast, company=$company, series=$series,
                    rating=$rating, review=$review, poster=$poster, thumb=$thumb WHERE id=$id
                """;
            BindInput(cmd, input);
            var newPoster = input.Poster?.Trim() ?? "";
            var thumb = newPoster == old.Poster ? old.Thumb : newPoster;
            cmd.Parameters["$thumb"].Value = thumb;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            ReplaceTags(conn, id, input.Tags);
            tx.Commit();
            if (newPoster != old.Poster) DeletePosterFiles(old, postersDir);
            return Results.Ok(GetMovie(conn, id));
        });

        app.MapDelete("/api/movies/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            if (movie is null) return Results.NotFound();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM movies WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(movie);
        });

        app.MapPost("/api/movies/restore", (MovieDto movie) =>
        {
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO movies(id,title,year,director,cast,company,series,rating,review,poster,thumb,created_at)
                VALUES($id,$title,$year,$director,$cast,$company,$series,$rating,$review,$poster,$thumb,$created)
                """;
            cmd.Parameters.AddWithValue("$id", movie.Id);
            cmd.Parameters.AddWithValue("$title", movie.Title);
            cmd.Parameters.AddWithValue("$year", (object?)movie.Year ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$director", movie.Director);
            cmd.Parameters.AddWithValue("$cast", movie.Cast);
            cmd.Parameters.AddWithValue("$company", movie.Company);
            cmd.Parameters.AddWithValue("$series", movie.Series);
            cmd.Parameters.AddWithValue("$rating", movie.Rating);
            cmd.Parameters.AddWithValue("$review", movie.Review);
            cmd.Parameters.AddWithValue("$poster", movie.Poster);
            cmd.Parameters.AddWithValue("$thumb", movie.Thumb);
            cmd.Parameters.AddWithValue("$created", movie.CreatedAt);
            cmd.ExecuteNonQuery();
            ReplaceTags(conn, movie.Id, movie.Tags);
            foreach (var a in movie.Attachments)
                InsertAttachmentRow(conn, a);
            tx.Commit();
            return Results.Ok(GetMovie(conn, movie.Id));
        });

        app.MapGet("/api/meta", () =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT tag, COUNT(*) AS n FROM movie_tags GROUP BY tag ORDER BY n DESC, tag;
                """;
            var tags = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tags.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            cmd.CommandText = "SELECT DISTINCT year FROM movies WHERE year IS NOT NULL ORDER BY year DESC";
            var years = new List<int>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) years.Add(r.GetInt32(0));
            cmd.CommandText = "SELECT DISTINCT series FROM movies WHERE series <> '' ORDER BY series COLLATE NOCASE";
            var series = new List<string>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) series.Add(r.GetString(0));
            cmd.CommandText = "SELECT COUNT(*), COALESCE(AVG(NULLIF(rating,0)),0) FROM movies";
            long total = 0; double avg = 0;
            using (var r = cmd.ExecuteReader())
                if (r.Read()) { total = r.GetInt64(0); avg = r.GetDouble(1); }
            cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE created_at LIKE $prefix";
            cmd.Parameters.AddWithValue("$prefix", DateTime.Now.Year + "%");
            var thisYear = Convert.ToInt32(cmd.ExecuteScalar());
            return Results.Ok(new { tags, years, series, stats = new { total, avg = Math.Round(avg, 2), thisYear } });
        });

        app.MapPost("/api/movies/{id:int}/poster", async (int id, HttpRequest request) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            if (movie is null) return Results.NotFound();
            if (!request.HasFormContentType) return Results.BadRequest("需要 multipart 表单");
            var form = await request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file is null || file.Length == 0) return Results.BadRequest("缺少文件");
            if (file.Length > 20 * 1024 * 1024) return Results.BadRequest("图片不能超过 20MB");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp"))
                return Results.BadRequest("不支持的图片格式");
            var name = $"poster_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
            var dir = Path.Combine(postersDir, id.ToString());
            Directory.CreateDirectory(dir);
            var fullPath = Path.Combine(dir, name);
            await using (var fs = File.Create(fullPath))
                await file.CopyToAsync(fs);
            string thumbUrl;
            try
            {
                var thumbName = $"thumb_{name}";
                MakeThumbnail(fullPath, Path.Combine(dir, thumbName));
                thumbUrl = $"/posters/{id}/" + thumbName;
            }
            catch
            {
                thumbUrl = $"/posters/{id}/" + name;
            }
            DeletePosterFiles(movie, postersDir);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET poster=$poster, thumb=$thumb WHERE id=$id";
            cmd.Parameters.AddWithValue("$poster", "/posters/" + id + "/" + name);
            cmd.Parameters.AddWithValue("$thumb", thumbUrl);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { poster = "/posters/" + id + "/" + name, thumb = thumbUrl });
        }).DisableAntiforgery();

        app.MapDelete("/api/movies/{id:int}/poster", (int id) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            if (movie is null) return Results.NotFound();
            DeletePosterFiles(movie, postersDir);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET poster='', thumb='' WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok();
        });

        app.MapGet("/api/movies/{id:int}/attachments", (int id) =>
        {
            using var conn = db.Open();
            return Results.Ok(ReadAttachments(conn, id));
        });

        app.MapPost("/api/movies/{id:int}/attachments", async (int id, HttpRequest request) =>
        {
            using var conn = db.Open();
            if (GetMovie(conn, id) is null) return Results.NotFound();
            if (!request.HasFormContentType) return Results.BadRequest("需要 multipart 表单");
            var form = await request.ReadFormAsync();
            if (form.Files.Count == 0) return Results.BadRequest("缺少文件");
            var sort = ReadAttachments(conn, id).Length;
            var added = new List<AttachmentDto>();
            foreach (var file in form.Files)
            {
                if (file.Length == 0) continue;
                if (file.Length > 20 * 1024 * 1024) return Results.BadRequest("单个文件不能超过 20MB");
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp"))
                    return Results.BadRequest("不支持的图片格式");
                var name = $"hl_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{sort}{ext}";
                var dir = Path.Combine(postersDir, id.ToString());
                Directory.CreateDirectory(dir);
                await using (var fs = File.Create(Path.Combine(dir, name)))
                    await file.CopyToAsync(fs);
                var dto = new AttachmentDto(0, id, ext == ".gif" ? "gif" : "image", $"/posters/{id}/" + name, sort);
                dto = dto with { Id = InsertAttachmentRow(conn, dto) };
                added.Add(dto);
                sort++;
            }
            return Results.Ok(added);
        }).DisableAntiforgery();

        app.MapPost("/api/movies/{id:int}/attachments/reorder", (int id, int[] ids) =>
        {
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            for (var i = 0; i < ids.Length; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE attachments SET sort=$sort WHERE id=$aid AND movie_id=$mid";
                cmd.Parameters.AddWithValue("$sort", i);
                cmd.Parameters.AddWithValue("$aid", ids[i]);
                cmd.Parameters.AddWithValue("$mid", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return Results.Ok(ReadAttachments(conn, id));
        });

        app.MapDelete("/api/attachments/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            var a = GetAttachment(conn, id);
            if (a is null) return Results.NotFound();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM attachments WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(a);
        });

        app.MapPost("/api/attachments/restore", (AttachmentDto a) =>
        {
            using var conn = db.Open();
            InsertAttachmentRow(conn, a);
            return Results.Ok(GetAttachment(conn, a.Id));
        });

        return app;
    }

    private static int InsertAttachmentRow(SqliteConnection conn, AttachmentDto a)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = a.Id > 0
            ? """
              INSERT INTO attachments(id,movie_id,kind,path,note,sort)
              VALUES($id,$mid,$kind,$path,'',$sort);
              SELECT $id;
              """
            : """
              INSERT INTO attachments(movie_id,kind,path,note,sort)
              VALUES($mid,$kind,$path,'',$sort);
              SELECT last_insert_rowid();
              """;
        if (a.Id > 0) cmd.Parameters.AddWithValue("$id", a.Id);
        cmd.Parameters.AddWithValue("$mid", a.MovieId);
        cmd.Parameters.AddWithValue("$kind", a.Kind);
        cmd.Parameters.AddWithValue("$path", a.Path);
        cmd.Parameters.AddWithValue("$sort", a.Sort);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static AttachmentDto? GetAttachment(SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id,movie_id,kind,path,sort FROM attachments WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new AttachmentDto(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4)) : null;
    }

    public static void PurgeOrphanFiles(Db db, string postersDir)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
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
        foreach (var path in Directory.EnumerateFiles(postersDir, "*", SearchOption.AllDirectories))
            if (!referenced.Contains(RelativePath(postersDir, path)))
                try { File.Delete(path); } catch { }
        foreach (var dir in Directory.EnumerateDirectories(postersDir))
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch { }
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

    public static void MigrateToMovieFolders(Db db, string postersDir)
    {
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
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE attachments SET path=$p WHERE id=$id";
            cmd.Parameters.AddWithValue("$p", np);
            cmd.Parameters.AddWithValue("$id", a.Id);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void BindInput(SqliteCommand cmd, MovieInput input)
    {
        cmd.Parameters.AddWithValue("$title", input.Title.Trim());
        cmd.Parameters.AddWithValue("$year", (object?)input.Year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$director", input.Director?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$cast", input.Cast?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$company", input.Company?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$series", input.Series?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$rating", Math.Clamp(input.Rating, 0, 5));
        cmd.Parameters.AddWithValue("$review", input.Review ?? "");
        var poster = input.Poster?.Trim() ?? "";
        cmd.Parameters.AddWithValue("$poster", poster);
        cmd.Parameters.AddWithValue("$thumb", poster.StartsWith("/posters/") ? "" : poster);
    }

    private static long InsertMovie(SqliteConnection conn, MovieInput input, int? id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = id.HasValue
            ? """
              INSERT INTO movies(id,title,year,director,cast,company,series,rating,review,poster,thumb)
              VALUES($id,$title,$year,$director,$cast,$company,$series,$rating,$review,$poster,$thumb);
              """
            : """
              INSERT INTO movies(title,year,director,cast,company,series,rating,review,poster,thumb)
              VALUES($title,$year,$director,$cast,$company,$series,$rating,$review,$poster,$thumb);
              SELECT last_insert_rowid();
              """;
        BindInput(cmd, input);
        if (id.HasValue)
        {
            cmd.Parameters.AddWithValue("$id", id.Value);
            cmd.ExecuteNonQuery();
            ReplaceTags(conn, id.Value, input.Tags);
            return id.Value;
        }
        var newId = Convert.ToInt64(cmd.ExecuteScalar());
        ReplaceTags(conn, (int)newId, input.Tags);
        return newId;
    }

    private static void ReplaceTags(SqliteConnection conn, int movieId, string[]? tags)
    {
        using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM movie_tags WHERE movie_id=$id";
        del.Parameters.AddWithValue("$id", movieId);
        del.ExecuteNonQuery();
        if (tags is null) return;
        foreach (var tag in tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct())
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT OR IGNORE INTO movie_tags(movie_id,tag) VALUES($id,$tag)";
            ins.Parameters.AddWithValue("$id", movieId);
            ins.Parameters.AddWithValue("$tag", tag);
            ins.ExecuteNonQuery();
        }
    }

    private static List<MovieDto> ReadMovies(SqliteConnection conn, SqliteCommand cmd)
    {
        var list = new List<MovieDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new MovieDto(
                r.GetInt32(r.GetOrdinal("id")),
                r.GetString(r.GetOrdinal("title")),
                r.IsDBNull(r.GetOrdinal("year")) ? null : r.GetInt32(r.GetOrdinal("year")),
                r.GetString(r.GetOrdinal("director")),
                r.GetString(r.GetOrdinal("cast")),
                r.GetString(r.GetOrdinal("company")),
                r.GetString(r.GetOrdinal("series")),
                r.GetDouble(r.GetOrdinal("rating")),
                r.GetString(r.GetOrdinal("review")),
                r.GetString(r.GetOrdinal("poster")),
                r.GetString(r.GetOrdinal("thumb")),
                [],
                r.GetString(r.GetOrdinal("created_at")),
                []));
        }
        r.Close();
        for (var i = 0; i < list.Count; i++)
        {
            using var tagCmd = conn.CreateCommand();
            tagCmd.CommandText = "SELECT tag FROM movie_tags WHERE movie_id=$id ORDER BY tag";
            tagCmd.Parameters.AddWithValue("$id", list[i].Id);
            var tags = new List<string>();
            using (var tr = tagCmd.ExecuteReader())
                while (tr.Read()) tags.Add(tr.GetString(0));
            list[i] = list[i] with { Tags = tags.ToArray(), Attachments = ReadAttachments(conn, list[i].Id) };
        }
        return list;
    }

    private static AttachmentDto[] ReadAttachments(SqliteConnection conn, int movieId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id,movie_id,kind,path,sort FROM attachments WHERE movie_id=$id ORDER BY sort, id";
        cmd.Parameters.AddWithValue("$id", movieId);
        var list = new List<AttachmentDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new AttachmentDto(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4)));
        return list.ToArray();
    }

    private static MovieDto? GetMovie(SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT m.* FROM movies m WHERE m.id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        return ReadMovies(conn, cmd).FirstOrDefault();
    }

    private static void DeletePosterFiles(MovieDto movie, string postersDir)
    {
        foreach (var url in new[] { movie.Poster, movie.Thumb })
        {
            var rel = RelativeUrl(url);
            if (rel.Length == 0) continue;
            var path = Path.Combine(postersDir, rel.Replace('/', Path.DirectorySeparatorChar));
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    private static void MakeThumbnail(string source, string dest)
    {
        using var img = Image.FromFile(source);
        var width = Math.Min(400, img.Width);
        var height = (int)Math.Round(img.Height * (double)width / img.Width);
        using var bmp = new Bitmap(width, height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(img, 0, 0, width, height);
        }
        var jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
        bmp.Save(dest, jpegCodec, ep);
    }
}