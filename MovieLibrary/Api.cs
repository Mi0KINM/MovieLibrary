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
    // meta 三分区各自的缓存槽；共享 _metaVersion（BumpMeta 统一推进），互不影响

    private static MetaCache? _metaTags, _metaActors, _metaFacets;

    public static WebApplication Build(Db db, string postersDir, int port = 0)
    {
        PostersDirStatic = postersDir;
        ActorsDirStatic = ActorsDirOf(postersDir);
        Directory.CreateDirectory(ActorsDirStatic);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();

        // 全局异常落日志：生产环境无开发者异常页，500 空响应无法排障，这里把堆栈写进 movie-library.log 后原样上抛
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error($"请求处理异常 {ctx.Request.Method} {ctx.Request.Path}", ex);
                throw;
            }
        });

        var embedded = new EmbeddedFileProvider(Assembly.GetExecutingAssembly(), "MovieLibrary.wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = embedded });
        // 前端资源打进 dll 且 URL 固定，不回源校验会让部署后的旧 app.js 继续被 WebView2 复用
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = embedded,
            OnPrepareResponse = ctx => ctx.Context.Response.Headers["Cache-Control"] = "no-cache"
        });
        // 图片文件名都带落盘时间戳，裁切重生成走 _rN 修订号，URL 即版本，可长期缓存
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(postersDir),
            RequestPath = "/posters",
            OnPrepareResponse = ctx => ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable"
        });
        // 演员头像同款策略：avatar_{时间戳}{ext} 命名，URL 即版本
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(ActorsDirStatic),
            RequestPath = "/actors",
            OnPrepareResponse = ctx => ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable"
        });

        // 本机回环白名单：拒绝非回环 Host（DNS rebinding）与跨站 Origin（恶意网页 CSRF），前端零改动
        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host;
            if (!IsLoopbackHost(host.Host)) { ctx.Response.StatusCode = 403; return; }
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin.Length > 0)
            {
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)
                    || o.Scheme != "http"
                    || !IsLoopbackHost(o.Host)
                    || o.Port != (host.Port ?? 80))
                { ctx.Response.StatusCode = 403; return; }
            }
            await next();
        });

        // 写请求成功后统一失效 meta 缓存，免逐端点手工跟踪；后台刮削任务在 ScrapeAutoAsync 内自行 Bump
        app.Use(async (ctx, next) =>
        {
            await next();
            if (ctx.Request.Method != "GET" && ctx.Response.StatusCode < 400) BumpMeta();
        });

        app.MapGet("/api/movies", (string? q, string?[] tag, string? series, string? cast, string? label, double? minRate, string? sort, int page, int pageSize, string? company,
            double? maxRate, int? yearFrom, int? yearTo, int? minDur, int? maxDur, bool? noPoster, bool? noMeta) =>
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);
            using var conn = db.Open();
            var (whereSql, pars) = BuildMovieFilter(conn, q, tag, series, cast, label, minRate, company, RangesOf(maxRate, yearFrom, yearTo, minDur, maxDur, noPoster, noMeta));
            var order = sort switch
            {
                "rating" => "m.rating DESC, m.id DESC",
                "year" => "m.year DESC, m.id DESC",
                "code" => "length(m.code), m.code COLLATE NOCASE ASC, m.id DESC",
                // 发行日/时长是 TEXT 与 INTEGER，空值排在最后（DESC 下 '' 与 0 天然垫底）
                "release" => "m.release_date DESC, m.id DESC",
                "duration" => "m.duration DESC, m.id DESC",
                "random" => "RANDOM()",
                // 最久没看：从没打开过的（空串）排最前，其余按最近打开时间升序
                "unseen" => "m.last_viewed ASC, m.id DESC",
                // created_at 而非 id：InsertMovie 支持显式 id（导入/合并/误删恢复），id 顺序不等于添加顺序
                _ => "m.created_at DESC, m.id DESC"
            };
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

        // 一键导出片库番号：纯文本每行一个，排序与列表 sort=code 一致（先按长度再按字母）
        app.MapGet("/api/export/codes", (HttpResponse resp) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT code FROM movies
                WHERE deleted_at IS NULL AND TRIM(code) <> ''
                ORDER BY length(code), code COLLATE NOCASE ASC, id DESC
                """;
            var codes = new List<string>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) codes.Add(r.GetString(0));
            resp.Headers.ContentDisposition = $"attachment; filename=\"codes-{DateTime.Now:yyyyMMdd}.txt\"";
            return Results.Text(string.Join("\r\n", codes), "text/plain; charset=utf-8");
        });

        // 批量选择的「全选」用：按当前筛选条件返回全部匹配 id（不分页）
        app.MapGet("/api/movies/ids", (string? q, string?[] tag, string? series, string? cast, string? label, double? minRate, string? company,
            double? maxRate, int? yearFrom, int? yearTo, int? minDur, int? maxDur, bool? noPoster, bool? noMeta) =>
        {
            using var conn = db.Open();
            var (whereSql, pars) = BuildMovieFilter(conn, q, tag, series, cast, label, minRate, company, RangesOf(maxRate, yearFrom, yearTo, minDur, maxDur, noPoster, noMeta));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT m.id FROM movies m {whereSql} ORDER BY m.id";
            foreach (var p in pars) cmd.Parameters.Add(new SqliteParameter(p.ParameterName, p.Value));
            var ids = new List<int>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) ids.Add(r.GetInt32(0));
            return Results.Ok(new { ids, total = ids.Count });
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
            var code = NormCode(input.Code);
            if (code.Length > 0 && FindActiveMovieByCode(conn, code) is { } dup)
                return Results.Conflict(new { duplicateId = dup.Id, title = dup.Title });
            try
            {
                using var tx = conn.BeginTransaction();
                var id = InsertMovie(conn, input, null);
                tx.Commit();
                return Results.Ok(GetMovie(conn, (int)id));
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // 唯一索引兜底：并发新增同番号时后写入者转 409，前端仍按原有合并流程处理
                if (code.Length > 0 && FindActiveMovieByCode(conn, code) is { } again)
                    return Results.Conflict(new { duplicateId = again.Id, title = again.Title });
                return Results.Conflict(new { message = "番号冲突，请重试" });
            }
        });

        app.MapPut("/api/movies/{id:int}", (int id, MovieInput input) =>
        {
            if (string.IsNullOrWhiteSpace(input.Title)) return Results.BadRequest("片名不能为空");
            using var conn = db.Open();
            var old = GetMovie(conn, id);
            if (old is null) return Results.NotFound();
            try
            {
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE movies SET title=$title, year=$year, director=$director,
                        cast=$cast, company=$company, series=$series,
                        original_title=$original_title, label=$label, source=$source,
                        code=$code, release_date=$release_date, duration=$duration,
                        rating=$rating, review=$review, comment=$comment, poster=$poster, thumb=$thumb WHERE id=$id
                    """;
                BindInput(conn, cmd, input);
                var newPoster = input.Poster?.Trim() ?? "";
                var thumb = newPoster == old.Poster ? old.Thumb : newPoster;
                cmd.Parameters["$thumb"].Value = thumb;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
                ReplaceTags(conn, id, input.Tags);
                ReplaceActors(conn, id, input.Cast);
                ApplyAutoRules(conn, id);
                tx.Commit();
                if (newPoster != old.Poster) DeletePosterFiles(old, postersDir);
                // 番号变更（含后补/清空）→ 封面目录跟随改名并重写 URL；失败不阻塞编辑（见 TryRenamePosterFolder）
                var newCode = NormCode(input.Code);
                if (!string.Equals(newCode, old.Code ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    var actual = FolderFromUrls(id, old.Poster, old.Thumb,
                        old.Attachments is { Length: > 0 } atts ? atts[0].Path : null);
                    if (TryRenamePosterFolder(conn, postersDir, id, actual, PosterFolderOf(newCode, id)))
                        Log.Info($"影片 #{id} 番号 {old.Code}→{newCode}，封面目录已改名为 {PosterFolderOf(newCode, id)}");
                }
                return Results.Ok(GetMovie(conn, id));
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                var code = NormCode(input.Code);
                if (code.Length > 0 && FindActiveMovieByCode(conn, code) is { } dup && dup.Id != id)
                    return Results.Conflict(new { message = $"番号 {code} 已被《{dup.Title}》使用", duplicateId = dup.Id, title = dup.Title });
                return Results.Conflict(new { message = "番号冲突，请重试" });
            }
        });

        app.MapDelete("/api/movies/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            if (movie is null) return Results.NotFound();
            var trash = NewTrashDir(db);
            if (!HardDeleteMovie(conn, postersDir, id, trash)) return Results.NotFound();
            BumpMeta();
            Log.Info($"已删除影片 #{id}《{movie.Title}》，记录与封面文件一并清除" + (trash is null ? "（快照不可用，本次不可恢复）" : ""));
            return Results.Ok(new { ok = true, id, restoreDir = trash is null ? null : Path.GetFileName(trash), restoreIds = new[] { id } });
        });

        // 批量删除与单片走同一真删出口，逐条独立提交，重复 id 与不存在的记录计入 skipped
        app.MapPost("/api/movies/batch-delete", (MovieIdsInput input) =>
        {
            using var conn = db.Open();
            var seen = new HashSet<int>();
            var deleted = 0;
            var skipped = 0;
            var deletedIds = new List<int>();
            // 整批共用一个回收目录：一次误操作可以一次性全部还原
            var trash = NewTrashDir(db);
            foreach (var id in input.Ids ?? [])
            {
                if (id <= 0 || !seen.Add(id)) { skipped++; continue; }
                if (!HardDeleteMovie(conn, postersDir, id, trash)) { skipped++; continue; }
                deleted++;
                deletedIds.Add(id);
                Log.Info($"批量删除影片 #{id}，记录与封面文件一并清除");
            }
            if (deleted > 0) BumpMeta();
            return Results.Ok(new { ok = true, deleted, skipped, restoreDir = deleted > 0 && trash is not null ? Path.GetFileName(trash) : null, restoreIds = deletedIds });
        });

        // 误删恢复：删除时行数据与封面目录已整体挪进 backups/delete-<stamp>/，这里精确还原指定条目，
        // 不做整库回滚——那会把快照之后的所有新增与编辑一起丢掉
        app.MapPost("/api/movies/restore", (MovieRestoreInput input) =>
        {
            var (restored, skipped, titles) = RestoreDeletedMovies(db, postersDir, input.Dir, input.Ids ?? []);
            if (restored > 0) BumpMeta();
            return restored > 0
                ? Results.Ok(new { ok = true, restored, skipped, titles })
                : Results.BadRequest(new { ok = false, skipped, message = "没有可恢复的条目：快照不存在、已过期，或记录已被重新占用" });
        });

        // 影片字段锁：与演员页同构。锁定字段在刮削写回时保持原值，手动编辑不受限制。
        // rating/review/comment 不在名单里——刮削本来就不覆盖它们，锁了是空操作。
        app.MapPost("/api/movies/{id:int}/locks", (int id, MovieLocksInput input) =>
        {
            var fields = (input.Fields ?? []).Where(f => f is not null && MovieLockableFields.Contains(f)).Select(f => f!).Distinct().ToArray();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET locked_fields=$lk WHERE id=$id AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$lk", JsonSerializer.Serialize(fields));
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return Results.NotFound();
            return Results.Ok(new { ok = true, lockedFields = fields });
        });

        // 库体检：默认只读报告，?fix=true 才真删孤儿文件 / 合并重号 / 清坏头像（见 Api.Files.cs::RunLibraryCheckup）
        app.MapPost("/api/maintenance/checkup", (bool? fix) => Results.Ok(RunLibraryCheckup(db, postersDir, fix ?? false)));

        // 导出（见 Api.Export.cs）：后台任务，POST 立即返回，进度走 GET /api/export/status。
        // dir 留空 = {数据目录}\export；kind = movies（nfo 影片包）/ data（整库数据包）/ all
        app.MapPost("/api/export/start", (ExportInput input) =>
        {
            var kind = (input.Kind ?? "all").Trim().ToLowerInvariant();
            if (kind is not ("movies" or "data" or "all"))
                return Results.BadRequest(new { ok = false, err = "kind 仅支持 movies / data / all" });
            var (started, total, dir, err) = StartExport(db, postersDir, input.Dir, kind);
            return err is not null && !started
                ? Results.BadRequest(new { ok = false, err })
                : Results.Ok(new { ok = true, started, total, dir });
        });
        app.MapGet("/api/export/status", () => Results.Ok(ExportStatus));

        // /api/meta 曾是一个巨型聚合包：任何写操作 BumpMeta 就要整包重算 + 整包重传，而包里最贵的是
        // composites（每个复合标签一次 COUNT）与 actors（每人一次 GfriendsIndex.Lookup）——万级库下这两块
        // 才是真成本，且大多数请求并不需要它们。按分区拆开后各自缓存，只重算/只传输当前 section 要的那块；
        // 版本号仍由 BumpMeta 统一推进（写请求中间件兜底），分区之间不会长期口径不一致。
        IResult MetaPartition(ref MetaCache? slot, Func<SqliteConnection, object> build)
        {
            // 用构建前读到的版本号入缓存：构建期间若有写入（版本已前进），下次请求自然失效重建
            var ver = Interlocked.Read(ref _metaVersion);
            var cached = Volatile.Read(ref slot);
            if (cached is not null && cached.Ver == ver) return Results.Ok(cached.Payload);
            using var conn = db.Open();
            var payload = build(conn);
            Volatile.Write(ref slot, new MetaCache(ver, payload));
            return Results.Ok(payload);
        }

        app.MapGet("/api/meta/tags", () => MetaPartition(ref _metaTags, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT name, n FROM (
                    SELECT mt.tag AS name, COUNT(*) AS n FROM movie_tags mt
                    JOIN movies m ON m.id = mt.movie_id
                    WHERE m.deleted_at IS NULL AND NOT EXISTS(SELECT 1 FROM tag_hidden h WHERE h.name = mt.tag)
                    GROUP BY mt.tag
                    UNION
                    SELECT name, (SELECT COUNT(*) FROM movie_tags mt JOIN movies m ON m.id = mt.movie_id
                        WHERE mt.tag = tags.name AND m.deleted_at IS NULL) AS n FROM tags
                    WHERE NOT EXISTS(SELECT 1 FROM tag_hidden h WHERE h.name = tags.name)
                ) ORDER BY n DESC, name;
                """;
            var tags = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tags.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            cmd.CommandText = "SELECT source, target FROM tag_rules WHERE TRIM(target) <> '' ORDER BY source";
            var tagRules = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tagRules.Add(new { source = r.GetString(0), target = r.GetString(1) });
            cmd.CommandText = "SELECT source, target FROM series_rules ORDER BY source";
            var seriesRules = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) seriesRules.Add(new { source = r.GetString(0), target = r.GetString(1) });
            cmd.CommandText = """
                SELECT h.name,
                    (SELECT COUNT(*) FROM movie_tags mt JOIN movies m ON m.id = mt.movie_id
                        WHERE mt.tag = h.name AND m.deleted_at IS NULL) AS n
                FROM tag_hidden h ORDER BY n DESC, h.name;
                """;
            var deletedTags = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) deletedTags.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            cmd.CommandText = "SELECT tag, grp FROM tag_group WHERE grp <> ''";
            var tagGroups = new Dictionary<string, string>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tagGroups[r.GetString(0)] = r.GetString(1);
            var tagGroupOrder = JsonSerializer.Deserialize<string[]>(db.GetSetting("tag_group_order", "[]")) ?? [];
            var composites = new List<object>();
            foreach (var (cname, c) in LoadComposites(conn))
            {
                var leaves = ExpandTagNames(conn, [cname]).ToArray();
                var (cw, cp) = BuildMovieFilter(conn, null, leaves, null, null, null, null, null);
                using var cc = conn.CreateCommand();
                cc.CommandText = $"SELECT COUNT(*) FROM movies m {cw}";
                cc.Parameters.AddRange(cp.ToArray());
                composites.Add(new { name = cname, level = c.Level, members = c.Members, count = Convert.ToInt32(cc.ExecuteScalar()) });
            }
            return new { tags, tagRules, seriesRules, deletedTags, tagGroups, tagGroupOrder, composites };
        }));

        app.MapGet("/api/meta/facets", () => MetaPartition(ref _metaFacets, conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT year FROM movies WHERE deleted_at IS NULL AND year IS NOT NULL ORDER BY year DESC";
            var years = new List<int>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) years.Add(r.GetInt32(0));
            cmd.CommandText = "SELECT DISTINCT series FROM movies WHERE deleted_at IS NULL AND series <> '' ORDER BY series COLLATE NOCASE";
            var series = new List<string>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) series.Add(r.GetString(0));
            cmd.CommandText = "SELECT series, COUNT(*) AS n FROM movies WHERE deleted_at IS NULL AND series <> '' GROUP BY series ORDER BY n DESC, series COLLATE NOCASE";
            var seriesFacets = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) seriesFacets.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            cmd.CommandText = "SELECT label, COUNT(*) AS n FROM movies WHERE deleted_at IS NULL AND label <> '' GROUP BY label ORDER BY n DESC, label COLLATE NOCASE";
            var labelFacets = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) labelFacets.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            // 制作商 facet：company 列一直有数据（刮削写入 studio），此前没有任何浏览入口，只能靠搜索框 LIKE 命中
            cmd.CommandText = "SELECT company, COUNT(*) AS n FROM movies WHERE deleted_at IS NULL AND company <> '' GROUP BY company ORDER BY n DESC, company COLLATE NOCASE";
            var companyFacets = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) companyFacets.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
            cmd.CommandText = "SELECT COUNT(*), COALESCE(AVG(NULLIF(rating,0)),0) FROM movies WHERE deleted_at IS NULL";
            long total = 0; double avg = 0;
            using (var r = cmd.ExecuteReader())
                if (r.Read()) { total = r.GetInt64(0); avg = r.GetDouble(1); }
            cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND created_at LIKE $prefix";
            cmd.Parameters.AddWithValue("$prefix", DateTime.Now.Year + "%");
            var thisYear = Convert.ToInt32(cmd.ExecuteScalar());
            return new { years, series, seriesFacets, labelFacets, companyFacets, stats = new { total, avg = Math.Round(avg, 2), thisYear } };
        }));

        // 头像本地化去抖只在演员分区触发：旧的整包 /api/meta 连打开首页都会顺带踢一次
        app.MapGet("/api/meta/actors", () => MetaPartition(ref _metaActors, conn =>
        {
            KickAvatarBatchDebounced(db);
            using var cmd = conn.CreateCommand();
            // 演员聚合走 movie_actors 关联表：与 cast 筛选同一口径（精确匹配），不再全表扫 movies.cast 在 C# 里 split
            cmd.CommandText = """
                SELECT a.name, COUNT(*) AS n FROM movie_actors a
                JOIN movies m ON m.id = a.movie_id
                WHERE m.deleted_at IS NULL
                GROUP BY a.name
                """;
            var actorAgg = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader())
                while (r.Read()) actorAgg[r.GetString(0)] = r.GetInt32(1);
            var actorCats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            cmd.CommandText = "SELECT name, cat FROM actor_category";
            using (var r = cmd.ExecuteReader())
                while (r.Read()) actorCats[r.GetString(0)] = r.GetString(1);
            var actorAvatars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            cmd.CommandText = "SELECT name, avatar FROM actor_info WHERE avatar <> ''";
            using (var r = cmd.ExecuteReader())
                while (r.Read()) actorAvatars[r.GetString(0)] = r.GetString(1);
            var actors = actorAgg.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv =>
                {
                    var local = LocalAvatarOrEmpty(actorAvatars.GetValueOrDefault(kv.Key, ""));
                    var gf = GfriendsIndex.Lookup(kv.Key);
                    return (object)new
                    {
                        name = kv.Key,
                        count = kv.Value,
                        avatar = local,
                        cover = local.Length > 0 ? local : gf,
                        cat = actorCats.GetValueOrDefault(kv.Key, "")
                    };
                }).ToList();
            return new { actors };
        }));

        app.MapPost("/api/tags/rename", (TagRenameInput input) =>
        {
            var target = NormTag(input.Target);
            if (target.Length == 0) return Results.BadRequest("目标标签名不能为空");
            using var conn = db.Open();
            if (LoadComposites(conn).ContainsKey(target)) return Results.BadRequest("目标名与复合标签重名");
            using var tx = conn.BeginTransaction();
            ApplyTagRules(conn, [NormTag(input.Source)], target);
            RemapCompositeMembers(conn, new Dictionary<string, string> { [NormTag(input.Source)] = target });
            tx.Commit();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/tags/merge", (TagMergeInput input) =>
        {
            var target = NormTag(input.Target);
            if (target.Length == 0) return Results.BadRequest("目标标签名不能为空");
            using var conn = db.Open();
            if (LoadComposites(conn).ContainsKey(target)) return Results.BadRequest("目标名与复合标签重名");
            using var tx = conn.BeginTransaction();
            ApplyTagRules(conn, input.Sources ?? [], target);
            var map = (input.Sources ?? []).Select(NormTag).Where(s => s.Length > 0 && s != target).Distinct().ToDictionary(s => s, _ => target);
            if (map.Count > 0) RemapCompositeMembers(conn, map);
            tx.Commit();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/tags/delete", (TagDeleteInput input) =>
        {
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            var comps = LoadComposites(conn);
            var hidden = new List<string>();
            var composites = new List<string>();
            foreach (var raw in input.Tags ?? [])
            {
                var t = NormTag(raw);
                if (t.Length == 0) continue;
                if (comps.ContainsKey(t)) { composites.Add(t); continue; }
                using var hid = conn.CreateCommand();
                hid.CommandText = """
                    INSERT INTO tag_hidden(name) VALUES($t)
                    ON CONFLICT(name) DO UPDATE SET hidden_at = datetime('now','localtime')
                    """;
                hid.Parameters.AddWithValue("$t", t);
                hid.ExecuteNonQuery();
                hidden.Add(t);
            }
            if (composites.Count > 0) PruneComposites(conn, composites);
            tx.Commit();
            return Results.Ok(new { ok = true, hidden = hidden.Count, composites = composites.Count });
        });

        app.MapPost("/api/tags/restore", (TagDeleteInput input) =>
        {
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            var restored = 0;
            foreach (var raw in input.Tags ?? [])
            {
                var t = NormTag(raw);
                if (t.Length == 0) continue;
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM tag_hidden WHERE name=$t";
                del.Parameters.AddWithValue("$t", t);
                restored += del.ExecuteNonQuery();
                // 关联数据一直在 movie_tags 里，但注册表可能缺行（早期版本删过），补回来才能进标签列表
                using var reg = conn.CreateCommand();
                reg.CommandText = "INSERT OR IGNORE INTO tags(name) SELECT DISTINCT tag FROM movie_tags WHERE tag=$t";
                reg.Parameters.AddWithValue("$t", t);
                reg.ExecuteNonQuery();
            }
            tx.Commit();
            return Results.Ok(new { ok = true, restored });
        });

        // 隐藏语义下唯一的真删除出口，仅限已在已删除名单里的标签，避免误删在用标签
        app.MapPost("/api/tags/purge", (TagDeleteInput input) =>
        {
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            var names = new List<string>();
            foreach (var raw in input.Tags ?? [])
            {
                var t = NormTag(raw);
                if (t.Length == 0) continue;
                using var chk = conn.CreateCommand();
                chk.CommandText = "SELECT 1 FROM tag_hidden WHERE name=$t";
                chk.Parameters.AddWithValue("$t", t);
                if (chk.ExecuteScalar() is null) continue;
                using var del = conn.CreateCommand();
                del.CommandText = """
                    DELETE FROM movie_tags WHERE tag=$t;
                    DELETE FROM tag_group WHERE tag=$t;
                    DELETE FROM tags WHERE name=$t;
                    DELETE FROM tag_rules WHERE source=$t;
                    DELETE FROM tag_hidden WHERE name=$t;
                    """;
                del.Parameters.AddWithValue("$t", t);
                del.ExecuteNonQuery();
                names.Add(t);
            }
            if (names.Count > 0) PruneComposites(conn, names);
            tx.Commit();
            return Results.Ok(new { ok = true, purged = names.Count });
        });

        app.MapPost("/api/series/rename", (TagRenameInput input) =>
        {
            var src = input.Source?.Trim() ?? "";
            var target = input.Target?.Trim() ?? "";
            if (src.Length == 0 || target.Length == 0) return Results.BadRequest("系列名不能为空");
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            var n = ApplySeriesRules(conn, src, target);
            tx.Commit();
            return Results.Ok(new { ok = true, affected = n });
        });

        app.MapPost("/api/series/delete", (TagDeleteInput input) =>
        {
            using var conn = db.Open();
            var total = 0;
            foreach (var raw in input.Tags ?? [])
            {
                var s = raw.Trim();
                if (s.Length == 0) continue;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE movies SET series='' WHERE series=$s";
                cmd.Parameters.AddWithValue("$s", s);
                total += cmd.ExecuteNonQuery();
            }
            return Results.Ok(new { ok = true, affected = total });
        });

        app.MapPost("/api/series/rule/delete", (TagRuleDeleteInput input) =>
        {
            var source = input.Source?.Trim() ?? "";
            if (source.Length == 0) return Results.BadRequest("规则来源不能为空");
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM series_rules WHERE source=$s";
            cmd.Parameters.AddWithValue("$s", source);
            var n = cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, affected = n });
        });

        app.MapPost("/api/tags/add", (TagAddInput input) =>
        {
            var tag = NormTag(input.Tag);
            if (tag.Length == 0) return Results.BadRequest("标签名不能为空");
            using var conn = db.Open();
            if (LoadComposites(conn).ContainsKey(tag)) return Results.BadRequest("该名已是复合标签");
            using var hid = conn.CreateCommand();
            hid.CommandText = "SELECT 1 FROM tag_hidden WHERE name=$t";
            hid.Parameters.AddWithValue("$t", tag);
            if (hid.ExecuteScalar() is not null) return Results.BadRequest("该标签在已删除列表中，请先在已删除页恢复");
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO tags(name) VALUES($t)";
            cmd.Parameters.AddWithValue("$t", tag);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/composites/add", (CompositeAddInput input) =>
        {
            var name = NormTag(input.Name);
            if (name.Length == 0) return Results.BadRequest("复合标签名不能为空");
            var members = (input.Members ?? []).Select(NormTag).Where(m => m.Length > 0).Distinct().ToArray();
            if (members.Length < 2) return Results.BadRequest("复合至少需要 2 个成员");
            using var conn = db.Open();
            var comps = LoadComposites(conn);
            if (comps.ContainsKey(name)) return Results.BadRequest("同名复合标签已存在");
            if (BaseTagExists(conn, name)) return Results.BadRequest("名称与基础标签重名");
            var maxLevel = 1;
            foreach (var m in members)
            {
                if (m == name) return Results.BadRequest("不能复合自身");
                if (comps.TryGetValue(m, out var c)) maxLevel = Math.Max(maxLevel, c.Level);
                else if (!BaseTagExists(conn, m)) return Results.BadRequest($"成员不存在：{m}");
            }
            var level = maxLevel + 1;
            if (level > 3) return Results.BadRequest("暂支持到 3 级：成员最高只能 2 级");
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO tag_composites(name,members,level) VALUES($n,$m,$l)";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$m", JsonSerializer.Serialize(members));
            cmd.Parameters.AddWithValue("$l", level);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, level });
        });

        app.MapPost("/api/composites/rename", (TagRenameInput input) =>
        {
            var src = NormTag(input.Source);
            var target = NormTag(input.Target);
            if (src.Length == 0 || target.Length == 0) return Results.BadRequest("名称不能为空");
            if (src == target) return Results.Ok(new { ok = true });
            using var conn = db.Open();
            var comps = LoadComposites(conn);
            if (!comps.ContainsKey(src)) return Results.BadRequest("复合标签不存在");
            if (comps.ContainsKey(target) || BaseTagExists(conn, target)) return Results.BadRequest("目标名与现有标签重名");
            using var tx = conn.BeginTransaction();
            RemapCompositeMembers(conn, new Dictionary<string, string> { [src] = target });
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE tag_composites SET name=$t WHERE name=$s";
            cmd.Parameters.AddWithValue("$t", target);
            cmd.Parameters.AddWithValue("$s", src);
            cmd.ExecuteNonQuery();
            tx.Commit();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/composites/delete", (CompositeDeleteInput input) =>
        {
            var names = (input.Names ?? []).Select(NormTag).Where(t => t.Length > 0).Distinct().ToList();
            if (names.Count == 0) return Results.Ok(new { ok = true });
            using var conn = db.Open();
            using var tx = conn.BeginTransaction();
            PruneComposites(conn, names);
            tx.Commit();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/tags/rule/delete", (TagRuleDeleteInput input) =>
        {
            var source = NormTag(input.Source);
            if (source.Length == 0) return Results.BadRequest("规则来源不能为空");
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM tag_rules WHERE source=$s";
            cmd.Parameters.AddWithValue("$s", source);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/tags/group", (TagGroupInput input) =>
        {
            var grp = input.Grp?.Trim() ?? "";
            using var conn = db.Open();
            foreach (var raw in input.Tags ?? [])
            {
                var t = NormTag(raw);
                if (t.Length == 0) continue;
                using var cmd = conn.CreateCommand();
                if (grp.Length == 0)
                {
                    cmd.CommandText = "DELETE FROM tag_group WHERE tag=$t";
                }
                else
                {
                    cmd.CommandText = "INSERT INTO tag_group(tag,grp) VALUES($t,$g) ON CONFLICT(tag) DO UPDATE SET grp=$g";
                    cmd.Parameters.AddWithValue("$g", grp);
                }
                cmd.Parameters.AddWithValue("$t", t);
                cmd.ExecuteNonQuery();
            }
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/tags/group-order", (TagGroupOrderInput input) =>
        {
            db.SetSetting("tag_group_order", JsonSerializer.Serialize(input.Order ?? []));
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/actors/category", (ActorCategoryInput input) =>
        {
            var name = input.Name?.Trim() ?? "";
            if (name.Length == 0) return Results.BadRequest("演员名不能为空");
            var cat = input.Cat?.Trim() ?? "";
            if (cat is not ("retired" or "trans")) cat = "";
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            if (cat.Length == 0)
            {
                cmd.CommandText = "DELETE FROM actor_category WHERE name=$n";
            }
            else
            {
                cmd.CommandText = "INSERT INTO actor_category(name,cat) VALUES($n,$c) ON CONFLICT(name) DO UPDATE SET cat=$c";
                cmd.Parameters.AddWithValue("$c", cat);
            }
            cmd.Parameters.AddWithValue("$n", name);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, name, cat });
        });

        app.MapPost("/api/actors/refresh-avatars", async () =>
        {
            var (count, error) = await GfriendsIndex.RefreshAsync();
            if (error != null) return Results.Ok(new { ok = false, error });
            return Results.Ok(new { ok = true, count });
        });

        app.MapGet("/api/actors/{name}", (string name) =>
        {
            using var conn = db.Open();
            var row = ReadActorInfoRow(conn, name);
            var cat = "";
            using (var cc = conn.CreateCommand())
            {
                cc.CommandText = "SELECT cat FROM actor_category WHERE name=$n";
                cc.Parameters.AddWithValue("$n", name);
                cat = cc.ExecuteScalar() as string ?? "";
            }
            using var cmd = conn.CreateCommand();
            // LIMIT 301 只为探测溢出。走 movie_actors 关联表精确匹配：既是索引查找（旧实现
            // cast LIKE '%名%' 必然全表扫，万级库约 45ms），也与演员墙的 facet 计数同口径，
            // 不会出现「墙上写 12 部、点进来 13 部」的子串误命中。
            // 高产演员一次吐上千条还会让 ReadMovies 连带 review/comment 全文与剧照全量返回，
            // 故取 301 条判断是否超 300，避免为拿总数再扫一遍。
            cmd.CommandText = """
                SELECT m.* FROM movies m WHERE m.deleted_at IS NULL
                  AND EXISTS(SELECT 1 FROM movie_actors a WHERE a.movie_id=m.id AND a.name=$name)
                ORDER BY m.release_date DESC, m.id DESC LIMIT 301
                """;
            cmd.Parameters.AddWithValue("$name", name);
            var allMovies = ReadMovies(conn, cmd);
            var moviesTruncated = allMovies.Count > 300;
            var movies = moviesTruncated ? allMovies.Take(300).ToList() : allMovies;
            var gf = GfriendsIndex.Lookup(name) ?? "";
            var localAv = LocalAvatarOrEmpty(row.Avatar);
            var cover = localAv.Length > 0 ? localAv : gf;
            // 本地头像缺失（含文件被删）且有热链时，后台静默下载落本地（不打扰本次响应）
            if (localAv.Length == 0 && gf.Length > 0) KickAvatarLocalize(db, name);
            object? info = row.Exists ? new
            {
                birthday = row.Birthday, height = row.Height, bust = row.Bust, waist = row.Waist,
                hip = row.Hip, cup = row.Cup, review = row.Review, aliases = row.Aliases,
                gender = row.Gender, birthplace = row.Birthplace, overview = row.Overview,
                amaneId = row.AmaneId, providerIds = JsonObj(row.ProviderIds), sourceUrls = JsonObj(row.SourceUrls)
            } : null;
            return Results.Ok(new { name, cat, cover, avatar = localAv, gfriends = gf, lockedFields = row.LockedFields, info, movies, moviesTruncated });
        });

        app.MapPost("/api/actors/{name}/info", (string name, ActorInfoInput input) =>
        {
            using var conn = db.Open();
            var old = ReadActorInfoRow(conn, name);
            var locked = new HashSet<string>(old.LockedFields, StringComparer.Ordinal);
            void Lock(string field, string? nv, string ov) { if (nv is not null && nv != ov) locked.Add(field); }
            Lock("birthday", input.Birthday, old.Birthday);
            Lock("height", input.Height, old.Height);
            Lock("bust", input.Bust, old.Bust);
            Lock("waist", input.Waist, old.Waist);
            Lock("hip", input.Hip, old.Hip);
            Lock("cup", input.Cup, old.Cup);
            Lock("gender", input.Gender, old.Gender);
            Lock("birthplace", input.Birthplace, old.Birthplace);
            Lock("overview", input.Overview, old.Overview);
            var aliasJson = input.Aliases is null ? null : JsonSerializer.Serialize(input.Aliases);
            if (aliasJson is not null && aliasJson != JsonSerializer.Serialize(old.Aliases)) locked.Add("aliases");

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO actor_info(name,birthday,height,bust,waist,hip,cup,review,aliases,gender,birthplace,overview,locked_fields)
                VALUES($n,$b,$h,$bu,$w,$hp,$c,$rv,$al,$g,$bp,$ov,$lk)
                ON CONFLICT(name) DO UPDATE SET birthday=$b,height=$h,bust=$bu,waist=$w,hip=$hp,cup=$c,review=$rv,aliases=$al,gender=$g,birthplace=$bp,overview=$ov,locked_fields=$lk
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$b", input.Birthday ?? old.Birthday);
            cmd.Parameters.AddWithValue("$h", input.Height ?? old.Height);
            cmd.Parameters.AddWithValue("$bu", input.Bust ?? old.Bust);
            cmd.Parameters.AddWithValue("$w", input.Waist ?? old.Waist);
            cmd.Parameters.AddWithValue("$hp", input.Hip ?? old.Hip);
            cmd.Parameters.AddWithValue("$c", input.Cup ?? old.Cup);
            cmd.Parameters.AddWithValue("$rv", input.Review ?? old.Review);
            cmd.Parameters.AddWithValue("$al", aliasJson ?? JsonSerializer.Serialize(old.Aliases));
            cmd.Parameters.AddWithValue("$g", input.Gender ?? old.Gender);
            cmd.Parameters.AddWithValue("$bp", input.Birthplace ?? old.Birthplace);
            cmd.Parameters.AddWithValue("$ov", input.Overview ?? old.Overview);
            cmd.Parameters.AddWithValue("$lk", JsonSerializer.Serialize(locked.ToArray()));
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, lockedFields = locked.ToArray() });
        });

        app.MapPost("/api/actors/{name}/locks", (string name, ActorLocksInput input) =>
        {
            var fields = (input.Fields ?? []).Where(f => f is not null && ActorLockableFields.Contains(f)).Select(f => f!).Distinct().ToArray();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO actor_info(name,locked_fields) VALUES($n,$lk)
                ON CONFLICT(name) DO UPDATE SET locked_fields=$lk
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$lk", JsonSerializer.Serialize(fields));
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, lockedFields = fields });
        });

        app.MapPost("/api/actors/{name}/avatar", async (string name, HttpRequest request) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest("需要 multipart 表单");
            var form = await request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file is null || file.Length == 0) return Results.BadRequest("缺少文件");
            if (file.Length > 20 * 1024 * 1024) return Results.BadRequest("图片不能超过 20MB");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp")) return Results.BadRequest("不支持的图片格式");
            var dirName = SafeActorDirName(name);
            var dir = Path.Combine(ActorsDirStatic, dirName);
            Directory.CreateDirectory(dir);
            var fname = $"avatar_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
            await using (var fs = File.Create(Path.Combine(dir, fname)))
                await file.CopyToAsync(fs);
            var url = $"/actors/{dirName}/{fname}";
            using var conn = db.Open();
            var old = ReadActorInfoRow(conn, name);
            if (AvatarPathFromUrl(old.Avatar) is { } oldPath)
                try { File.Delete(oldPath); } catch { }
            var locked = new HashSet<string>(old.LockedFields, StringComparer.Ordinal);
            locked.Add("avatar");
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO actor_info(name,avatar,locked_fields) VALUES($n,$a,$lk)
                ON CONFLICT(name) DO UPDATE SET avatar=$a,locked_fields=$lk
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$a", url);
            cmd.Parameters.AddWithValue("$lk", JsonSerializer.Serialize(locked.ToArray()));
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true, avatar = url, lockedFields = locked.ToArray() });
        }).DisableAntiforgery();

        app.MapPost("/api/actors/{name}/scrape", async (string name, ActorScrapeInput input) =>
        {
            var r = await ScrapeActorByNameAsync(db, name, autoMode: false, input.AmaneId);
            if (r.NeedChoice)
                return Results.Ok(new { ok = false, needChoice = true, candidates = r.Candidates, message = r.Message });
            if (!r.Ok) return Results.Ok(new { ok = false, message = r.Message });
            return Results.Ok(new { ok = true, amaneId = r.AmaneId, updated = r.Updated, lockedSkipped = r.LockedSkipped, avatar = r.Avatar, message = r.Message });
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
            var folder = PosterFolderOf(movie.Code, id);
            var dir = Path.Combine(postersDir, folder);
            Directory.CreateDirectory(dir);
            var fullPath = Path.Combine(dir, name);
            await using (var fs = File.Create(fullPath))
                await file.CopyToAsync(fs);
            string thumbUrl;
            ulong? phash = null;
            try
            {
                var thumbName = ThumbNameFor(name);
                var ec = EffectiveCrop(movie.CropX, movie.CropW, movie.CropRot, db, movie.Code);
                phash = MakeThumbnail(fullPath, Path.Combine(dir, thumbName), ec.X, ec.W, ec.Rot);
                thumbUrl = $"/posters/{folder}/" + thumbName;
            }
            catch
            {
                thumbUrl = $"/posters/{folder}/" + name;
                phash = ComputePhashFile(fullPath);
            }
            DeletePosterFiles(movie, postersDir);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET poster=$poster, thumb=$thumb, phash=$ph WHERE id=$id";
            cmd.Parameters.AddWithValue("$poster", "/posters/" + folder + "/" + name);
            cmd.Parameters.AddWithValue("$thumb", thumbUrl);
            cmd.Parameters.AddWithValue("$ph", phash is { } pv ? (object)unchecked((long)pv) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { poster = "/posters/" + folder + "/" + name, thumb = thumbUrl });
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
            if (GetMovie(conn, id) is null) return Results.NotFound();
            return Results.Ok(ReadAttachments(conn, id));
        });

        app.MapPost("/api/movies/{id:int}/attachments", async (int id, HttpRequest request) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            if (movie is null) return Results.NotFound();
            if (!request.HasFormContentType) return Results.BadRequest("需要 multipart 表单");
            var form = await request.ReadFormAsync();
            if (form.Files.Count == 0) return Results.BadRequest("缺少文件");
            var sort = ReadAttachments(conn, id).Length;
            var folder = PosterFolderOf(movie.Code, id);
            var added = new List<AttachmentDto>();
            foreach (var file in form.Files)
            {
                if (file.Length == 0) continue;
                if (file.Length > 20 * 1024 * 1024) return Results.BadRequest("单个文件不能超过 20MB");
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp"))
                    return Results.BadRequest("不支持的图片格式");
                var name = $"hl_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{sort}{ext}";
                var dir = Path.Combine(postersDir, folder);
                Directory.CreateDirectory(dir);
                await using (var fs = File.Create(Path.Combine(dir, name)))
                    await file.CopyToAsync(fs);
                var dto = new AttachmentDto(0, id, ext == ".gif" ? "gif" : "image", $"/posters/{folder}/" + name, sort);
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

        app.MapPost("/api/import/scan", (ImportScanInput input) =>
        {
            var root = input.Root?.Trim() ?? "";
            if (root.Length == 0 || !Directory.Exists(root)) return Results.BadRequest("目录不存在");
            var items = new List<object>();
            foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var imgs = ListImages(dir);
                var nfo = TryParseNfo(dir);
                var samples = ListSampleImages(dir);
                var pool = imgs.Count > 0 ? imgs : samples;
                if (pool.Count == 0 && nfo is null) continue;
                var name = Path.GetFileName(dir);
                var cover = pool.Count > 0 ? PickCoverSmart(dir, pool, nfo) : null;
                var previews = samples.Count > 0 && imgs.Count > 0
                    ? samples.Count
                    : Math.Max(0, pool.Count - (cover is null ? 0 : 1));
                items.Add(new
                {
                    folder = dir,
                    title = nfo?.Title ?? name,
                    code = NormCode(nfo?.Code ?? ParseCode(name)),
                    cover = cover is null ? "" : Path.GetFileName(cover),
                    previews,
                    hasNfo = nfo is not null
                });
            }
            return Results.Ok(new { items });
        });

        app.MapPost("/api/import/run", (ImportRunInput input) =>
        {
            var root = input.Root?.Trim() ?? "";
            if (root.Length == 0 || !Directory.Exists(root)) return Results.BadRequest("目录不存在");
            var folders = (input.Folders ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct().ToList();
            if (folders.Count == 0) return Results.BadRequest("未选择文件夹");
            int id;
            using (var conn = db.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO import_jobs(root, folders, total) VALUES($r,$f,$t) RETURNING id";
                cmd.Parameters.AddWithValue("$r", root);
                cmd.Parameters.AddWithValue("$f", JsonSerializer.Serialize(folders));
                cmd.Parameters.AddWithValue("$t", folders.Count);
                id = Convert.ToInt32(cmd.ExecuteScalar());
            }
            KickImportRunner(db, postersDir);
            return Results.Ok(new { jobId = id });
        });

        app.MapGet("/api/import/jobs", () =>
        {
            KickImportRunner(db, postersDir);
            var list = new List<object>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, root, status, total, done_count, current, message, errors, created_at, finished_at FROM import_jobs ORDER BY id DESC LIMIT 20";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(ImportJobDto(r.GetInt32(0), r));
            return Results.Ok(list);
        });

        app.MapGet("/api/import/jobs/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, root, status, total, done_count, current, message, errors, created_at, finished_at FROM import_jobs WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return Results.NotFound();
            return Results.Ok(ImportJobDto(r.GetInt32(0), r));
        });

        app.MapPost("/api/import/jobs/{id:int}/cancel", (int id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE import_jobs SET cancel=1 WHERE id=$id AND status='running'";
            cmd.Parameters.AddWithValue("$id", id);
            return Results.Ok(new { ok = cmd.ExecuteNonQuery() > 0 });
        });

        app.MapDelete("/api/import/jobs/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using var chk = conn.CreateCommand();
            chk.CommandText = "SELECT status FROM import_jobs WHERE id=$id";
            chk.Parameters.AddWithValue("$id", id);
            var st = chk.ExecuteScalar() as string;
            if (st is null) return Results.NotFound();
            if (st == "running") return Results.Conflict(new { message = "进行中任务不可删除" });
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM import_jobs WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/scrape/config", () =>
            Results.Ok(new
            {
                amaneBaseUrl = db.GetSetting(AmaneBaseKey, AmaneDefaultBase),
                amaneToken = db.GetSetting(AmaneTokenKey, ""),
                amaneExe = db.GetSetting(AmaneExeKey, ""),
                concurrency = JobsConcurrency(db),
                hourlyQuota = HourlyQuota(db),
                paused = JobsPaused,
                backend = BackendOf(db),
                sidecarBaseUrl = SidecarBase(db),
                scrapeContentType = NormalizeContentType(db.GetSetting(ScrapeContentTypeKey, "")),
                fieldPriority = db.GetSetting(FieldPriorityKey, "")
            }));

        app.MapPut("/api/scrape/config", async (ScrapeConfigInput input) =>
        {
            if (input.Backend is not null && input.Backend.Trim().ToLowerInvariant() is "amane" or "sidecar")
                db.SetSetting(ScrapeBackendKey, input.Backend.Trim().ToLowerInvariant());
            if (input.SidecarBaseUrl is not null) db.SetSetting(SidecarBaseKey, NormalizeBase(input.SidecarBaseUrl));
            if (input.AmaneBaseUrl is not null) db.SetSetting(AmaneBaseKey, NormalizeBase(input.AmaneBaseUrl) is { Length: > 0 } ab ? ab : AmaneDefaultBase);
            var amaneBase = db.GetSetting(AmaneBaseKey, AmaneDefaultBase);
            if (input.AmaneToken is not null) db.SetSetting(AmaneTokenKey, input.AmaneToken.Trim());
            if (input.AmaneExe is not null) db.SetSetting(AmaneExeKey, input.AmaneExe.Trim());
            if (input.Concurrency is int cq) db.SetSetting(JobsConcurrencyKey, Math.Clamp(cq, 1, MaxJobsConcurrency).ToString());
            if (input.HourlyQuota is int hq) db.SetSetting(HourlyQuotaKey, Math.Clamp(hq, 0, MaxHourlyQuota).ToString());
            if (input.ScrapeContentType is not null) db.SetSetting(ScrapeContentTypeKey, NormalizeContentType(input.ScrapeContentType));
            if (input.FieldPriority is not null)
            {
                var fp = NormFieldPriorityJson(input.FieldPriority);
                if (fp is null) return Results.BadRequest(new { ok = false, message = "字段优先级格式不合法（需为 字段→站点数组 的 JSON 对象）" });
                db.SetSetting(FieldPriorityKey, fp);
            }
            var concurrency = JobsConcurrency(db);
            _amaneHealthyAt = DateTime.MinValue;
            _sidecarCheckedAt = DateTime.MinValue;
            if (BackendOf(db) == "sidecar")
            {
                var sb = SidecarBase(db);
                // 切到 sidecar 时顺手按插件方式拉起，用户不必先去点“启动”
                var startErr = await EnsureSidecarRunningAsync(db);
                var sidecarOk = startErr is null;
                return Results.Ok(new
                {
                    backend = "sidecar",
                    sidecarBaseUrl = sb,
                    concurrency,
                    ok = sidecarOk,
                    message = sidecarOk ? "sidecar 连接成功" : startErr ?? "sidecar 不可达，刮削将回落 Amane"
                });
            }
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var req = AmaneRequest(HttpMethod.Get, amaneBase + "/api/health", AmaneToken(db));
                using var resp = await Http.SendAsync(req, cts.Token);
                if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    return Results.Ok(new { amaneBaseUrl = amaneBase, concurrency, ok = false, message = "Amane token 不正确（401/403）" });
                return resp.IsSuccessStatusCode
                    ? Results.Ok(new { amaneBaseUrl = amaneBase, concurrency, ok = true, message = "Amane 连接成功" })
                    : Results.Ok(new { amaneBaseUrl = amaneBase, concurrency, ok = false, message = $"Amane 返回 {(int)resp.StatusCode}" });
            }
            catch (Exception ex)
            {
                return Results.Ok(new { amaneBaseUrl = amaneBase, concurrency, ok = false, message = "无法连接：" + RootMsg(ex) });
            }
        });

        app.MapGet("/api/scrape/sources", async () => await SidecarPassthroughAsync(db, "/v1/sources"));
        app.MapGet("/api/scrape/routes", async () => await SidecarPassthroughAsync(db, "/v1/routes"));
        app.MapGet("/api/scrape/sources/health", async (HttpRequest req) =>
            await SidecarPassthroughAsync(db, "/v1/sources/health" +
                BuildSourcesHealthQuery(req.Query["refresh"], req.Query["source"], req.Query["scope"])));
        app.MapPut("/api/scrape/routes", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var forward = BuildRoutesForwardBody(await reader.ReadToEndAsync(), out var err);
            if (forward is null) return Results.Json(new { ok = false, message = err }, statusCode: 400);
            return await SidecarPutRoutesAsync(db, forward);
        });

        app.MapGet("/api/scrape/site-config", async () => await SidecarPassthroughAsync(db, "/v1/site-config"));
        app.MapPut("/api/scrape/site-config", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var forward = BuildSiteConfigForwardBody(await reader.ReadToEndAsync(), out var err);
            if (forward is null) return Results.Json(new { ok = false, message = err }, statusCode: 400);
            return await SidecarPutSiteConfigAsync(db, forward);
        });
        app.MapPost("/api/scrape/site-config/test", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var forward = BuildSiteConfigTestBody(await reader.ReadToEndAsync(), out var err);
            if (forward is null) return Results.Json(new { ok = false, message = err }, statusCode: 400);
            return await SidecarTestSiteConfigAsync(db, forward);
        });

        MapSidecarPlugin(app, db);
        MapBatchEndpoints(app, db);
        MapBackupEndpoints(app, db);
        MapViewEndpoints(app, db);
        MapPoolEndpoints(app, db);
        MapScheduleEndpoints(app, db);
        MapSubscribeEndpoints(app, db);
        MapActorAliasEndpoints(app, db);
        MapAutoRuleEndpoints(app, db);
        MapDeadEndpoints(app, db);
        MapPhashEndpoints(app, db, postersDir);
        MapP3Endpoints(app, db);

        app.MapGet("/api/cover-crop", () =>
        {
            var rules = new Dictionary<string, object>();
            foreach (var (p, (x, w, rot)) in LoadCropRules(db))
                rules[p] = new { w, x, rot };
            return Results.Ok(new { rules });
        });

        app.MapPost("/api/cover-crop", (CoverCropInput input) =>
        {
            var rules = new Dictionary<string, CropSpec>();
            foreach (var (k, spec) in input.Rules ?? [])
            {
                var p = (k ?? "").Trim().ToUpperInvariant();
                if (p.Length == 0 || spec is null) continue;
                if (spec.W <= 0 || spec.W > 1) return Results.BadRequest($"前缀 {p} 的裁切宽度无效（应在 0 到 1 之间）");
                var x = spec.X ?? 1 - spec.W;
                if (x < 0 || x > 1 - spec.W) return Results.BadRequest($"前缀 {p} 的裁切起点越界");
                if (NormRot(spec.Rot) != (spec.Rot ?? 0)) return Results.BadRequest($"前缀 {p} 的旋转角度无效（0/90/180/270）");
                rules[p] = new CropSpec(spec.W, x, NormRot(spec.Rot));
            }
            db.SetSetting(CoverCropKey, JsonSerializer.Serialize(rules, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return Results.Ok(new { rules });
        });

        // 全局重生成改为后台任务：万级库下要串行重算约 14000 张缩略图（每张解码原图 + 编码
        // JPEG），同步做会让这一个请求阻塞数分钟。POST 立即返回 total，进度走 status 轮询。
        app.MapPost("/api/cover-crop/regen", () =>
        {
            var (started, total) = StartRegenThumbs(db);
            return Results.Ok(new { ok = true, started, running = true, total });
        });

        app.MapGet("/api/cover-crop/regen/status", () => Results.Ok(RegenStatus));

        app.MapPost("/api/movies/{id:int}/crop", (int id, MovieCropInput input) =>
        {
            using var conn = db.Open();
            var movie = GetMovie(conn, id);
            if (movie is null) return Results.NotFound();
            double? x = null, w = null;
            if (input.W is not null)
            {
                if (input.W is <= 0 or > 1) return Results.BadRequest("裁切宽度无效（应在 0 到 1 之间）");
                w = input.W;
                x = Math.Clamp(input.X ?? 1 - w.Value, 0, 1 - w.Value);
            }
            var rot = NormRot(input.Rot);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE movies SET crop_x=$x, crop_w=$w, crop_rot=$r WHERE id=$id";
                cmd.Parameters.AddWithValue("$x", x is null ? DBNull.Value : x);
                cmd.Parameters.AddWithValue("$w", w is null ? DBNull.Value : w);
                cmd.Parameters.AddWithValue("$r", input.Rot is null ? DBNull.Value : rot);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            var thumbUrl = movie.Thumb;
            if (movie.Poster.Length > 0 && movie.Thumb.Length > 0)
            {
                var src = PosterPathFromUrl(movie.Poster);
                var old = PosterPathFromUrl(movie.Thumb);
                if (src is not null && old is not null && File.Exists(src)
                    && !string.Equals(Path.GetFullPath(src), Path.GetFullPath(old), StringComparison.OrdinalIgnoreCase))
                {
                    var ec = EffectiveCrop(x, w, input.Rot, db, movie.Code);
                    // 长缓存下同名覆盖不会反映到前端，重生成一律落新文件名并回写 thumb
                    var dir = Path.GetDirectoryName(old)!;
                    var newName = ReserveThumbName(dir, Path.GetFileName(old));
                    try
                    {
                        MakeThumbnail(src, Path.Combine(dir, newName), ec.X, ec.W, ec.Rot);
                        // 新 thumb 落在旧 thumb 同一目录（URL 前缀原样保留），与目录命名规则解耦
                        thumbUrl = movie.Thumb[..(movie.Thumb.LastIndexOf('/') + 1)] + newName;
                        using (var upd = conn.CreateCommand())
                        {
                            upd.CommandText = "UPDATE movies SET thumb=$t WHERE id=$id";
                            upd.Parameters.AddWithValue("$t", thumbUrl);
                            upd.Parameters.AddWithValue("$id", id);
                            upd.ExecuteNonQuery();
                        }
                        var oldName = Path.GetFileName(old);
                        if (!oldName.Equals(newName, StringComparison.OrdinalIgnoreCase)
                            && oldName.StartsWith("thumb_", StringComparison.OrdinalIgnoreCase))
                        { try { File.Delete(old); } catch { } }
                    }
                    catch { thumbUrl = movie.Thumb; }
                }
            }
            return Results.Ok(new { ok = true, cropX = x, cropW = w, cropRot = input.Rot is null ? (int?)null : rot, thumb = thumbUrl });
        });

        app.MapGet("/api/scrape/lookup", async (string? code, string? content_type) =>
        {
            var q = (code?.Trim() ?? "").ToUpperInvariant();
            if (q.Length < 2) return Results.BadRequest("请输入番号（至少 2 个字符）");
            return Results.Ok(await LookupAsync(db, q, ContentTypeOrGlobal(db, content_type)));
        });

        // 批量刮削单元：刮削 + 入库（同番号合并保留评分/简介/评论/旧封面）+ 封面 + 剧照，一次调用完成
        app.MapPost("/api/scrape/auto", async (ScrapeAutoInput input) =>
        {
            var r = await ScrapeAutoAsync(db, NormCode(input.Code), input.ContentType ?? "");
            return Results.Ok(new { ok = r.Ok, code = r.Code, title = r.Title, message = r.Message, samples = r.Samples, covers = r.Covers, updated = r.Updated });
        });

        app.MapGet("/api/scrape/jobs", () =>
        {
            KickJobsRunner(db);
            using var conn = db.Open();
            return Results.Ok(BuildJobsPayload(conn));
        });

        app.MapPost("/api/scrape/jobs", (ScrapeJobsInput input) =>
        {
            var codes = (input.Codes ?? []).Select(NormCode).Where(c => c.Length >= 2).Distinct().ToList();
            using var conn = db.Open();
            using (var run = conn.CreateCommand())
            {
                run.CommandText = "SELECT code FROM scrape_jobs WHERE status IN('running','queued','hold')";
                using var rr = run.ExecuteReader();
                var pending = new HashSet<string>();
                while (rr.Read()) pending.Add(rr.GetString(0));
                codes = codes.Where(c => !pending.Contains(c)).ToList();
            }
            // 批前在线备份：本批番号数达阈值（默认 20）且开关开启时，先快照 movies.db 再落任务
            var backup = BackupBeforeBatch(db, codes.Count);
            foreach (var c in codes)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO scrape_jobs(code, status, force) VALUES($c,'queued',$f)";
                cmd.Parameters.AddWithValue("$c", c);
                cmd.Parameters.AddWithValue("$f", input.Force ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            KickJobsRunner(db);
            return Results.Ok(new { added = codes.Count, backup });
        });

        app.MapPost("/api/scrape/jobs/{id:int}/retry", (int id) =>
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE scrape_jobs SET status='queued', covers=0, stills=0, message='', finished_at='' WHERE id=$id AND status NOT IN('running','queued')";
            cmd.Parameters.AddWithValue("$id", id);
            var n = cmd.ExecuteNonQuery();
            KickJobsRunner(db);
            return Results.Ok(new { ok = n > 0 });
        });

        app.MapPost("/api/scrape/jobs/retry-all", () =>
        {
            using var conn = db.Open();
            var n = RequeueFailedJobs(conn);
            KickJobsRunner(db);
            return Results.Ok(new { requeued = n });
        });

        app.MapPost("/api/scrape/jobs/pause", () =>
        {
            SetJobsPaused(db, true);
            using var conn = db.Open();
            return Results.Ok(BuildJobsPayload(conn));
        });

        app.MapPost("/api/scrape/jobs/resume", () =>
        {
            SetJobsPaused(db, false);
            KickJobsRunner(db);
            KickActorDrainer(db);
            using var conn = db.Open();
            return Results.Ok(BuildJobsPayload(conn));
        });

        // 排队中的行直接落终态；进行中的行靠令牌中断，写回由 worker 完成
        // 单条暂停：排队 ↔ 暂缓；进行中的行没有可停的中间态，返回 409 让前端提示改用取消
        app.MapPost("/api/scrape/jobs/{id:int}/hold", (int id) =>
        {
            using var conn = db.Open();
            using var chk = conn.CreateCommand();
            chk.CommandText = "SELECT status FROM scrape_jobs WHERE id=$id";
            chk.Parameters.AddWithValue("$id", id);
            var st = chk.ExecuteScalar() as string;
            if (st is null) return Results.NotFound();
            if (st is not "queued" and not "hold")
                return Results.Conflict(new { message = st == "running" ? "进行中无法暂停，可取消" : "该任务已结束" });
            var ok = ToggleJobHold(conn, id);
            if (st == "hold") KickJobsRunner(db);
            return Results.Ok(BuildJobsPayload(conn));
        });

        app.MapPost("/api/scrape/jobs/{id:int}/cancel", (int id) =>
        {
            using var conn = db.Open();
            using var chk = conn.CreateCommand();
            chk.CommandText = "SELECT status FROM scrape_jobs WHERE id=$id";
            chk.Parameters.AddWithValue("$id", id);
            var st = chk.ExecuteScalar() as string;
            if (st is null) return Results.NotFound();
            if ((st is "queued" or "hold" or "running" or "dup") && !CancelRunningJob(id)) MarkJobCancelled(conn, id);
            return Results.Ok(BuildJobsPayload(conn));
        });

        app.MapPost("/api/scrape/jobs/cancel-all", () =>
        {
            using var conn = db.Open();
            var ids = new List<int>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM scrape_jobs WHERE status IN('queued','hold','running','dup')";
                using var r = cmd.ExecuteReader();
                while (r.Read()) ids.Add(r.GetInt32(0));
            }
            foreach (var id in ids)
                if (!CancelRunningJob(id)) MarkJobCancelled(conn, id);
            return Results.Ok(new { cancelled = ids.Count });
        });

        app.MapDelete("/api/scrape/jobs/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using var chk = conn.CreateCommand();
            chk.CommandText = "SELECT status FROM scrape_jobs WHERE id=$id";
            chk.Parameters.AddWithValue("$id", id);
            var st = chk.ExecuteScalar() as string;
            if (st is null) return Results.NotFound();
            if (st is "running" or "queued") return Results.Conflict(new { message = "进行中任务不可删除，请先取消" });
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM scrape_jobs WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/scrape/jobs/clear", (ScrapeJobsClearInput input) =>
        {
            var st = input.Status is "done" or "fail" or "cancelled" ? input.Status : "";
            if (st is null || st.Length == 0) return Results.BadRequest();
            using var conn = db.Open();
            return Results.Ok(new { removed = ClearJobsByStatus(conn, st) });
        });

        app.MapPost("/api/movies/{id:int}/scrape-samples", async (int id, ScrapeSamplesInput input) =>
        {
            using var conn = db.Open();
            if (GetMovie(conn, id) is null) return Results.NotFound();
            var added = await AddSamplesAsync(conn, id, input.Urls ?? [], AmaneBase(db), AmaneToken(db));
            return Results.Ok(new { added });
        });

        // 单片补下缺失剧照：只按 pending_samples 清单补图，不碰元数据
        app.MapPost("/api/movies/{id:int}/samples-retry", async (int id) =>
        {
            using var conn = db.Open();
            if (GetMovie(conn, id) is null) return Results.NotFound();
            if (ReadPendingSamples(conn, id).Length == 0) return Results.Ok(new { added = 0, remaining = 0 });
            var added = await AddSamplesAsync(conn, id, [], AmaneBase(db), AmaneToken(db));
            var remaining = ReadPendingSamples(conn, id).Length;
            return Results.Ok(new { added, remaining });
        });

        // 批量补下缺失剧照：POST 启动后台任务（重复 POST 不叠加第二个），GET 轮询进度
        app.MapPost("/api/scrape/samples-retry", () =>
        {
            var (started, total) = StartSamplesRetry(db);
            return Results.Ok(new { started, total });
        });
        app.MapGet("/api/scrape/samples-retry", () => Results.Ok(SamplesRetryStatus));

        // 对比来源：sidecar 各站并行取原始元数据；附本条上次入库的逐字段来源作对话框基线
        app.MapGet("/api/compare", async (string? code, int? id, CancellationToken tok) =>
        {
            var q = NormCode(code);
            if (q.Length < 2) return Results.BadRequest("请输入番号（至少 2 个字符）");
            if (await EnsureSidecarRunningAsync(db) is { } err) return Results.Ok(new { ok = false, error = err });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(tok);
            cts.CancelAfter(TimeSpan.FromSeconds(150));
            try
            {
                using var resp = await SidecarHttp.GetAsync($"{SidecarBase(db)}/v1/compare?code={Uri.EscapeDataString(q)}", cts.Token);
                if (!resp.IsSuccessStatusCode) return Results.Ok(new { ok = false, error = $"sidecar 返回 {(int)resp.StatusCode}" });
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                var root = doc.RootElement.Clone();
                var fsJson = "{}";
                if (id is > 0)
                {
                    using var conn = db.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT field_sources FROM movies WHERE id=$id";
                    cmd.Parameters.AddWithValue("$id", id.Value);
                    if (cmd.ExecuteScalar() is string s && s.Length > 0) fsJson = s;
                }
                JsonElement? raw = root.TryGetProperty("raw", out var rw) ? rw.Clone() : null;
                JsonElement? perSite = root.TryGetProperty("per_site", out var ps) ? ps.Clone() : null;
                JsonElement? route = root.TryGetProperty("route", out var rt) ? rt.Clone() : null;
                var totalMs = root.TryGetProperty("total_ms", out var tm) && tm.TryGetInt32(out var ms) ? ms : 0;
                var fieldSources = JsonDocument.Parse(fsJson).RootElement.Clone();
                return Results.Ok(new { ok = true, raw, perSite, route, totalMs, fieldSources });
            }
            catch (OperationCanceledException) when (tok.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Results.Ok(new { ok = false, error = "无法连接 sidecar：" + RootMsg(ex) }); }
        });

        // 合并应用的媒体部分：封面按候选链重下替换（横版优先同刮削规则）；剧照可选先清空再走 scrape-samples 补录
        app.MapPost("/api/movies/{id:int}/merge-media", async (int id, MergeMediaInput input, CancellationToken tok) =>
        {
            static string ExtForBytes(byte[] b) =>
                b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 ? ".png"
                : b.Length > 3 && b[0] == 0x47 && b[1] == 0x49 ? ".gif"
                : b.Length > 12 && b[8] == 0x57 && b[9] == 0x45 ? ".webp" : ".jpg";
            using var conn = db.Open();
            var old = GetMovie(conn, id);
            if (old is null) return Results.NotFound();
            var baseU = SidecarBase(db);
            string ToProxy(string u) => $"{baseU}/v1/image?url={Uri.EscapeDataString(u)}";
            var coverChanged = false;
            if (input.CoverUrls is { Length: > 0 })
            {
                if (await EnsureSidecarRunningAsync(db) is { } err) return Results.Ok(new { ok = false, error = err });
                byte[] portrait = [];
                foreach (var u in input.CoverUrls.Take(MaxCoverTries))
                {
                    var bytes = await SidecarGetBytesAsync(ToProxy(u), tok);
                    if (bytes.Length == 0) continue;
                    if (IsFullCover(bytes)) { portrait = bytes; break; }
                    if (portrait.Length == 0) portrait = bytes;
                }
                if (portrait.Length == 0) return Results.Ok(new { ok = false, error = "封面下载失败：该源候选均不可用" });
                var folder = PosterFolderOf(old.Code, id);
                var dir = Path.Combine(postersDir, folder);
                Directory.CreateDirectory(dir);
                var ts = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                var coverName = $"poster_{ts}{ExtForBytes(portrait)}";
                await File.WriteAllBytesAsync(Path.Combine(dir, coverName), portrait, tok);
                string thumbUrl;
                try
                {
                    var thumbName = ThumbNameFor(coverName);
                    var pc = PrefixCropFor(db, old.Code);
                    MakeThumbnail(Path.Combine(dir, coverName), Path.Combine(dir, thumbName), pc?.X, pc?.W);
                    thumbUrl = $"/posters/{folder}/" + thumbName;
                }
                catch { thumbUrl = $"/posters/{folder}/" + coverName; }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE movies SET poster=$poster, thumb=$thumb WHERE id=$id";
                    cmd.Parameters.AddWithValue("$poster", $"/posters/{folder}/" + coverName);
                    cmd.Parameters.AddWithValue("$thumb", thumbUrl);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                DeletePosterFiles(old, postersDir);
                coverChanged = true;
            }
            var stillAdded = 0;
            if (input.StillUrls is { Length: > 0 })
            {
                if (input.ReplaceStills)
                {
                    foreach (var a in ReadAttachments(conn, id))
                    {
                        using var del = conn.CreateCommand();
                        del.CommandText = "DELETE FROM attachments WHERE id=$aid";
                        del.Parameters.AddWithValue("$aid", a.Id);
                        del.ExecuteNonQuery();
                        if (PosterPathFromUrl(a.Path) is { } fp)
                        {
                            try { File.Delete(fp); } catch { }
                        }
                    }
                }
                stillAdded = await AddSamplesAsync(conn, id, [.. input.StillUrls.Select(ToProxy)], AmaneBase(db), AmaneToken(db), tok);
            }
            // P3-1 落选封面存附件：对比里没被选中的其他封面候选存成 kind='backdrop' 附件，source_url 去重
            var extraAdded = 0;
            if (input.ExtraCoverUrls is { Length: > 0 })
            {
                if (await EnsureSidecarRunningAsync(db) is { } err) return Results.Ok(new { ok = false, error = err });
                var exFolder = PosterFolderOf(old.Code, id);
                var exDir = Path.Combine(postersDir, exFolder);
                Directory.CreateDirectory(exDir);
                var atts = ReadAttachments(conn, id);
                var existing = new HashSet<string>(atts.Select(a => a.SourceUrl), StringComparer.Ordinal);
                var maxSort = atts.Select(a => a.Sort).DefaultIfEmpty(0).Max();
                foreach (var u in input.ExtraCoverUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().Take(20))
                {
                    if (existing.Contains(u)) continue;
                    var bytes = await SidecarGetBytesAsync(ToProxy(u), tok);
                    if (bytes.Length == 0) continue;
                    var exName = $"backdrop_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ExtForBytes(bytes)}";
                    await File.WriteAllBytesAsync(Path.Combine(exDir, exName), bytes, tok);
                    using var ins = conn.CreateCommand();
                    ins.CommandText = "INSERT INTO attachments(movie_id,kind,path,note,source_url,sort) VALUES($id,'backdrop',$p,'',$s,$o)";
                    ins.Parameters.AddWithValue("$id", id);
                    ins.Parameters.AddWithValue("$p", $"/posters/{exFolder}/{exName}");
                    ins.Parameters.AddWithValue("$s", u);
                    ins.Parameters.AddWithValue("$o", ++maxSort);
                    ins.ExecuteNonQuery();
                    existing.Add(u);
                    extraAdded++;
                }
            }
            return Results.Ok(new { ok = true, coverChanged, stillAdded, extraAdded });
        });

        // 图片代理：对比对话框预览走 sidecar /v1/image 回环代理，规避外链防盗链
        app.MapGet("/api/imgproxy", async (string? url, CancellationToken tok) =>
        {
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http")) return Results.BadRequest("url 无效");
            if (await EnsureSidecarRunningAsync(db) is not null) return Results.StatusCode(502);
            using var resp = await SidecarHttp.GetAsync($"{SidecarBase(db)}/v1/image?url={Uri.EscapeDataString(url)}", tok);
            if (!resp.IsSuccessStatusCode) return Results.StatusCode(502);
            var bytes = await resp.Content.ReadAsByteArrayAsync(tok);
            return Results.File(bytes, resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
        });

        LoadJobsPaused(db);
        StartAvatarLocalization(db);
        return app;
    }

    private static readonly HashSet<string> ImgExts = new() { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp" };
    private static readonly HashSet<string> CoverNames = new() { "cover", "poster", "封面", "folder" };

    private static List<string> ListImages(string dir) =>
        Directory.EnumerateFiles(dir)
            .Where(f => ImgExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string PickCover(List<string> imgs) =>
        imgs.FirstOrDefault(f => CoverNames.Contains(Path.GetFileNameWithoutExtension(f).ToLowerInvariant())) ?? imgs[0];

    private static readonly System.Text.RegularExpressions.Regex CodeRx =
        new(@"^([A-Za-z]{2,6})-?(\d{2,5})", System.Text.RegularExpressions.RegexOptions.Compiled);

    // FC2 家族的多种写法(FC2PPV1234567 / FC2-1234567 / fc2 ppv 1234567 / FC2_1234567)收敛成同一规范形，
    // 否则同一部片会因 PPV 写法差异绕过查重与 ux_movies_code_active 唯一索引，落成重复条目。
    private static readonly System.Text.RegularExpressions.Regex Fc2Rx =
        new(@"^FC2[-_ ]?(?:PPV[-_ ]?)?(\d{4,})$", System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string ParseCode(string folderName)
    {
        var m = CodeRx.Match(folderName.Trim());
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() + "-" + m.Groups[2].Value : "";
    }

    // 番号统一大写入库：卡片、详情标题等所有展示位自然一致；FC2 家族再归一成 FC2-PPV-<数字>
    internal static string NormCode(string? s)
    {
        var v = (s ?? "").Trim().ToUpperInvariant();
        var m = Fc2Rx.Match(v);
        return m.Success ? "FC2-PPV-" + m.Groups[1].Value : v;
    }

    // 标签统一大写并去首尾空白；所有写入口与比较都走这里，配合 NOCASE 唯一索引防止大小写重复
    internal static string NormTag(string? s) => (s ?? "").Trim().ToUpperInvariant();

    internal sealed record NfoData(
        string? Title, int? Year, string? Director, string? Cast, string? Company,
        string? Series, string? Code, string? ReleaseDate, int? Duration, string? Plot,
        string[] Tags, string? PosterFile, string? OriginalTitle = null, string? Label = null);

    private static readonly string[] SampleDirNames = { "extrafanart", "extrasamples", "samples", "sample", "剧照", "预览" };

    private static List<string> ListSampleImages(string dir)
    {
        var list = new List<string>();
        foreach (var name in SampleDirNames)
        {
            var sub = Path.Combine(dir, name);
            if (!Directory.Exists(sub)) continue;
            list.AddRange(Directory.EnumerateFiles(sub)
                .Where(f => ImgExts.Contains(Path.GetExtension(f).ToLowerInvariant())));
        }
        return list.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? FindNfo(string dir)
    {
        try
        {
            var files = Directory.EnumerateFiles(dir, "*.nfo").ToList();
            if (files.Count == 0) return null;
            return files.FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), "movie", StringComparison.OrdinalIgnoreCase))
                ?? files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First();
        }
        catch { return null; }
    }

    internal static NfoData? TryParseNfo(string dir)
    {
        var path = FindNfo(dir);
        if (path is null) return null;
        try
        {
            var root = XDocument.Load(path).Root;
            if (root is null) return null;
            string? One(string local)
            {
                var v = root.DescendantsAndSelf().FirstOrDefault(e => e.Name.LocalName == local)?.Value?.Trim();
                return string.IsNullOrEmpty(v) ? null : v;
            }
            string[] Many(string local) =>
                root.DescendantsAndSelf().Where(e => e.Name.LocalName == local)
                    .Select(e => e.Value.Trim()).Where(v => v.Length > 0).Distinct().ToArray();
            int? ToInt(string? s) => int.TryParse(s, out var n) && n > 0 ? n : null;
            var actors = root.DescendantsAndSelf().Where(e => e.Name.LocalName == "actor")
                .Select(a => a.Elements().FirstOrDefault(e => e.Name.LocalName == "name")?.Value?.Trim())
                .Where(n => !string.IsNullOrEmpty(n)).Distinct().ToArray();
            var code = One("id") ?? One("uniqueid");
            var poster = One("poster");
            return new NfoData(
                One("title"),
                ToInt(One("year")),
                One("director"),
                actors.Length > 0 ? string.Join(", ", actors) : null,
                One("studio") ?? One("maker") ?? One("label"),
                One("series"),
                code,
                One("premiered") ?? One("releasedate") ?? One("release"),
                ToInt(One("runtime")),
                One("plot") ?? One("outline"),
                Many("genre").Concat(Many("tag")).Distinct().ToArray(),
                string.IsNullOrWhiteSpace(poster) ? null : Path.GetFileName(poster.Trim()),
                One("originaltitle"),
                One("label"));
        }
        catch { return null; }
    }

    private static string PickCoverSmart(string dir, List<string> pool, NfoData? nfo)
    {
        if (nfo?.PosterFile is { Length: > 0 } pf)
        {
            var p = Path.Combine(dir, pf);
            if (File.Exists(p)) return p;
        }
        string? BySuffix(string suffix) =>
            pool.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        return BySuffix("-poster")
            ?? pool.FirstOrDefault(f => CoverNames.Contains(Path.GetFileNameWithoutExtension(f).ToLowerInvariant()))
            ?? BySuffix("-fanart")
            ?? BySuffix("fanart")
            ?? PickCover(pool);
    }

    private record ImportScanInput(string? Root);
    private record ImportRunInput(string? Root, string[]? Folders);

}
