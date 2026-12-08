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

public static class Api
{
    public static WebApplication Build(Db db, string postersDir, int port = 0)
    {
        PostersDirStatic = postersDir;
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

        app.MapGet("/api/movies", (string? q, string?[] tag, string? series, string? cast, string? label, double? minRate, int? year, string? sort, int page, int pageSize) =>
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);
            using var conn = db.Open();
            var (whereSql, pars) = BuildMovieFilter(conn, q, tag, series, cast, label, minRate, year);
            var order = sort switch
            {
                "rating" => "m.rating DESC, m.id DESC",
                "year" => "m.year DESC, m.id DESC",
                "code" => "length(m.code), m.code COLLATE NOCASE ASC, m.id DESC",
                _ => "m.id DESC"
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
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET deleted_at=datetime('now','localtime') WHERE id=$id AND deleted_at IS NULL";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0) return Results.NotFound();
            var recycle = MoveMovieFolderToRecycle(postersDir, id);
            Log.Info($"已删除影片 #{id}《{movie.Title}》，文件移至回收站 {Path.GetFileName(recycle)}");
            return Results.Ok(movie);
        });

        app.MapPost("/api/movies/{id:int}/restore", (int id) => RestoreMovie(db, postersDir, id, null));

        app.MapPost("/api/movies/restore", (MovieDto movie) => RestoreMovie(db, postersDir, movie.Id, movie));

        app.MapGet("/api/meta", () =>
        {
            KickAvatarBatchDebounced(db); // 打开演员墙/首页时，去抖触发后台头像本地化
            var ver = Interlocked.Read(ref _metaVersion);
            var cached = Volatile.Read(ref _metaCache);
            if (cached is not null && cached.Ver == ver) return Results.Ok(cached.Payload);
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT name, n FROM (
                    SELECT mt.tag AS name, COUNT(*) AS n FROM movie_tags mt
                    JOIN movies m ON m.id = mt.movie_id
                    WHERE m.deleted_at IS NULL GROUP BY mt.tag
                    UNION
                    SELECT name, (SELECT COUNT(*) FROM movie_tags mt JOIN movies m ON m.id = mt.movie_id
                        WHERE mt.tag = tags.name AND m.deleted_at IS NULL) AS n FROM tags
                ) ORDER BY n DESC, name;
                """;
            var tags = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tags.Add(new { name = r.GetString(0), count = r.GetInt32(1) });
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
            cmd.CommandText = "SELECT m.cast FROM movies m WHERE m.deleted_at IS NULL AND m.cast <> ''";
            var actorAgg = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    foreach (var part in r.GetString(0).Split('/', '、', ',', '，', ' '))
                    {
                        var name = part.Trim();
                        if (name.Length == 0) continue;
                        actorAgg[name] = actorAgg.GetValueOrDefault(name) + 1;
                    }
                }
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
            cmd.CommandText = "SELECT COUNT(*), COALESCE(AVG(NULLIF(rating,0)),0) FROM movies WHERE deleted_at IS NULL";
            long total = 0; double avg = 0;
            using (var r = cmd.ExecuteReader())
                if (r.Read()) { total = r.GetInt64(0); avg = r.GetDouble(1); }
            cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL AND created_at LIKE $prefix";
            cmd.Parameters.AddWithValue("$prefix", DateTime.Now.Year + "%");
            var thisYear = Convert.ToInt32(cmd.ExecuteScalar());
            cmd.CommandText = "SELECT source, target FROM tag_rules ORDER BY source";
            var tagRules = new List<object>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) tagRules.Add(new { source = r.GetString(0), target = r.GetString(1) });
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
            var payload = new { tags, years, series, seriesFacets, labelFacets, actors, tagRules, tagGroups, tagGroupOrder, composites, stats = new { total, avg = Math.Round(avg, 2), thisYear } };
            // 用构建前读到的版本号入缓存：构建期间若有写入（版本已前进），下次请求自然失效重建
            Volatile.Write(ref _metaCache, new MetaCache(ver, payload));
            return Results.Ok(payload);
        });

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
            var removed = new List<string>();
            foreach (var raw in input.Tags ?? [])
            {
                var t = NormTag(raw);
                if (t.Length == 0) continue;
                removed.Add(t);
                if (comps.ContainsKey(t)) continue;
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM movie_tags WHERE tag=$t";
                del.Parameters.AddWithValue("$t", t);
                del.ExecuteNonQuery();
                using var delGrp = conn.CreateCommand();
                delGrp.CommandText = "DELETE FROM tag_group WHERE tag=$t";
                delGrp.Parameters.AddWithValue("$t", t);
                delGrp.ExecuteNonQuery();
                using var delReg = conn.CreateCommand();
                delReg.CommandText = "DELETE FROM tags WHERE name=$t";
                delReg.Parameters.AddWithValue("$t", t);
                delReg.ExecuteNonQuery();
                using var rule = conn.CreateCommand();
                rule.CommandText = "INSERT OR REPLACE INTO tag_rules(source,target) VALUES($t,'')";
                rule.Parameters.AddWithValue("$t", t);
                rule.ExecuteNonQuery();
                using var rechain = conn.CreateCommand();
                rechain.CommandText = "UPDATE tag_rules SET target='' WHERE target=$t";
                rechain.Parameters.AddWithValue("$t", t);
                rechain.ExecuteNonQuery();
            }
            if (removed.Count > 0) PruneComposites(conn, removed);
            tx.Commit();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/series/rename", (TagRenameInput input) =>
        {
            var src = input.Source?.Trim() ?? "";
            var target = input.Target?.Trim() ?? "";
            if (src.Length == 0 || target.Length == 0) return Results.BadRequest("系列名不能为空");
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET series=$t WHERE series=$s";
            cmd.Parameters.AddWithValue("$t", target);
            cmd.Parameters.AddWithValue("$s", src);
            var n = cmd.ExecuteNonQuery();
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

        app.MapPost("/api/tags/add", (TagAddInput input) =>
        {
            var tag = NormTag(input.Tag);
            if (tag.Length == 0) return Results.BadRequest("标签名不能为空");
            using var conn = db.Open();
            if (LoadComposites(conn).ContainsKey(tag)) return Results.BadRequest("该名已是复合标签");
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
            cmd.CommandText = "SELECT m.* FROM movies m WHERE m.deleted_at IS NULL AND m.cast LIKE $like ORDER BY m.release_date DESC, m.id DESC";
            cmd.Parameters.AddWithValue("$like", "%" + name + "%");
            var movies = ReadMovies(conn, cmd);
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
            return Results.Ok(new { name, cat, cover, avatar = localAv, gfriends = gf, lockedFields = row.LockedFields, info, movies });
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
            var dir = Path.Combine(postersDir, "actors", dirName);
            Directory.CreateDirectory(dir);
            var fname = $"avatar_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
            await using (var fs = File.Create(Path.Combine(dir, fname)))
                await file.CopyToAsync(fs);
            var url = $"/posters/actors/{dirName}/{fname}";
            using var conn = db.Open();
            var old = ReadActorInfoRow(conn, name);
            if (old.Avatar.StartsWith("/posters/actors/"))
            { var p = PosterPathFromUrl(old.Avatar); if (p is not null) try { File.Delete(p); } catch { } }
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
            var dir = Path.Combine(postersDir, id.ToString());
            Directory.CreateDirectory(dir);
            var fullPath = Path.Combine(dir, name);
            await using (var fs = File.Create(fullPath))
                await file.CopyToAsync(fs);
            string thumbUrl;
            try
            {
                var thumbName = $"thumb_{name}";
                var ec = EffectiveCrop(movie.CropX, movie.CropW, db, movie.Code);
                MakeThumbnail(fullPath, Path.Combine(dir, thumbName), ec?.X, ec?.W);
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
            if (GetMovie(conn, id) is null) return Results.NotFound();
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
                concurrency = JobsConcurrency(db)
            }));

        app.MapPut("/api/scrape/config", async (ScrapeConfigInput input) =>
        {
            if (input.AmaneBaseUrl is not null) db.SetSetting(AmaneBaseKey, NormalizeBase(input.AmaneBaseUrl) is { Length: > 0 } ab ? ab : AmaneDefaultBase);
            var amaneBase = db.GetSetting(AmaneBaseKey, AmaneDefaultBase);
            if (input.AmaneToken is not null) db.SetSetting(AmaneTokenKey, input.AmaneToken.Trim());
            if (input.AmaneExe is not null) db.SetSetting(AmaneExeKey, input.AmaneExe.Trim());
            if (input.Concurrency is int cq) db.SetSetting(JobsConcurrencyKey, Math.Clamp(cq, 1, MaxJobsConcurrency).ToString());
            var concurrency = JobsConcurrency(db);
            _amaneHealthyAt = DateTime.MinValue;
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

        app.MapGet("/api/cover-crop", () =>
        {
            var rules = new Dictionary<string, object>();
            foreach (var (p, (x, w)) in LoadCropRules(db))
                rules[p] = new { w, x };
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
                rules[p] = new CropSpec(spec.W, x);
            }
            db.SetSetting(CoverCropKey, JsonSerializer.Serialize(rules, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return Results.Ok(new { rules });
        });

        app.MapPost("/api/cover-crop/regen", () =>
        {
            var rows = new List<(string code, string poster, string thumb, double? cx, double? cw)>();
            using (var conn = db.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT code,poster,thumb,crop_x,crop_w FROM movies WHERE deleted_at IS NULL AND poster<>'' AND thumb<>''";
                using var r = cmd.ExecuteReader();
                while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetDouble(3), r.IsDBNull(4) ? null : r.GetDouble(4)));
            }
            var count = 0;
            foreach (var (code, poster, thumb, cx, cw) in rows)
            {
                var src = PosterPathFromUrl(poster);
                var dest = PosterPathFromUrl(thumb);
                if (src is null || dest is null || !File.Exists(src)) continue;
                if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) continue;
                var ec = EffectiveCrop(cx, cw, db, code);
                try { MakeThumbnail(src, dest, ec?.X, ec?.W); count++; } catch { }
            }
            return Results.Ok(new { ok = true, count });
        });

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
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE movies SET crop_x=$x, crop_w=$w WHERE id=$id";
                cmd.Parameters.AddWithValue("$x", x is null ? DBNull.Value : x);
                cmd.Parameters.AddWithValue("$w", w is null ? DBNull.Value : w);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            if (movie.Poster.Length > 0 && movie.Thumb.Length > 0)
            {
                var src = PosterPathFromUrl(movie.Poster);
                var dest = PosterPathFromUrl(movie.Thumb);
                if (src is not null && dest is not null && File.Exists(src)
                    && !string.Equals(Path.GetFullPath(src), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                {
                    var ec = EffectiveCrop(x, w, db, movie.Code);
                    try { MakeThumbnail(src, dest, ec?.X, ec?.W); } catch { }
                }
            }
            return Results.Ok(new { ok = true, cropX = x, cropW = w, thumb = movie.Thumb });
        });

        app.MapGet("/api/scrape/lookup", async (string? code) =>
        {
            var q = (code?.Trim() ?? "").ToUpperInvariant();
            if (q.Length < 2) return Results.BadRequest("请输入番号（至少 2 个字符）");
            return Results.Ok(await LookupAsync(db, q));
        });

        // 批量刮削单元：刮削 + 入库（同番号合并保留评分/简介/评论/旧封面）+ 封面 + 剧照，一次调用完成
        app.MapPost("/api/scrape/auto", async (ScrapeAutoInput input) =>
        {
            var r = await ScrapeAutoAsync(db, NormCode(input.Code));
            return Results.Ok(new { ok = r.Ok, code = r.Code, title = r.Title, message = r.Message, samples = r.Samples, covers = r.Covers, updated = r.Updated });
        });

        app.MapGet("/api/scrape/jobs", () =>
        {
            KickJobsRunner(db);
            var list = new List<object>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, code, status, covers, stills, title, message, updated, movie_id, created_at, finished_at FROM scrape_jobs ORDER BY id DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new
                {
                    id = r.GetInt32(0),
                    code = r.GetString(1),
                    status = r.GetString(2),
                    covers = r.GetInt32(3),
                    stills = r.GetInt32(4),
                    title = r.GetString(5),
                    message = r.GetString(6),
                    updated = r.GetInt32(7) == 1,
                    movieId = r.IsDBNull(8) ? (int?)null : r.GetInt32(8),
                    createdAt = r.GetString(9),
                    finishedAt = r.GetString(10)
                });
            return Results.Ok(list);
        });

        app.MapPost("/api/scrape/jobs", (ScrapeJobsInput input) =>
        {
            var codes = (input.Codes ?? []).Select(NormCode).Where(c => c.Length >= 2).Distinct().ToList();
            using var conn = db.Open();
            using (var run = conn.CreateCommand())
            {
                run.CommandText = "SELECT code FROM scrape_jobs WHERE status IN('running','queued')";
                using var rr = run.ExecuteReader();
                var pending = new HashSet<string>();
                while (rr.Read()) pending.Add(rr.GetString(0));
                codes = codes.Where(c => !pending.Contains(c)).ToList();
            }
            foreach (var c in codes)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO scrape_jobs(code, status) VALUES($c,'queued')";
                cmd.Parameters.AddWithValue("$c", c);
                cmd.ExecuteNonQuery();
            }
            KickJobsRunner(db);
            return Results.Ok(new { added = codes.Count });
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

        app.MapDelete("/api/scrape/jobs/{id:int}", (int id) =>
        {
            using var conn = db.Open();
            using var chk = conn.CreateCommand();
            chk.CommandText = "SELECT status FROM scrape_jobs WHERE id=$id";
            chk.Parameters.AddWithValue("$id", id);
            var st = chk.ExecuteScalar() as string;
            if (st is null) return Results.NotFound();
            if (st is "running" or "queued") return Results.Conflict(new { message = "进行中任务不可删除" });
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM scrape_jobs WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/scrape/jobs/clear", (ScrapeJobsClearInput input) =>
        {
            var st = input.Status == "done" ? "done" : input.Status == "fail" ? "fail" : "";
            if (st.Length == 0) return Results.BadRequest();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM scrape_jobs WHERE status=$s";
            cmd.Parameters.AddWithValue("$s", st);
            return Results.Ok(new { removed = cmd.ExecuteNonQuery() });
        });

        app.MapPost("/api/movies/{id:int}/scrape-samples", async (int id, ScrapeSamplesInput input) =>
        {
            using var conn = db.Open();
            if (GetMovie(conn, id) is null) return Results.NotFound();
            var added = await AddSamplesAsync(conn, id, input.Urls ?? [], AmaneBase(db), AmaneToken(db));
            return Results.Ok(new { added });
        });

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

    internal static string ParseCode(string folderName)
    {
        var m = CodeRx.Match(folderName.Trim());
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() + "-" + m.Groups[2].Value : "";
    }

    // 番号统一大写入库：卡片、详情标题等所有展示位自然一致
    internal static string NormCode(string? s) => (s ?? "").Trim().ToUpperInvariant();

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

    // ── 刮削配置 ──────────────────────────────────────────
    private const string AmaneBaseKey = "amane_base";
    private const string AmaneTokenKey = "amane_token";
    private const string AmaneExeKey = "amane_exe";
    private const string CoverCropKey = "cover_crop";
    private const string AmaneDefaultBase = "http://127.0.0.1:18000";
    private record ScrapeConfigInput(string? AmaneBaseUrl, string? AmaneToken, string? AmaneExe, int? Concurrency);
    private record ScrapeSamplesInput(string[]? Urls);

    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    private static string NormalizeBase(string? url)
    {
        var u = (url ?? "").Trim().TrimEnd('/');
        if (u.Length == 0) return "";
        if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            u = "http://" + u;
        return u;
    }

    private static string RootMsg(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex.Message;
    }

    private static bool IsLoopbackHost(string? h) =>
        h is "127.0.0.1" or "localhost" or "[::1]" or "::1";

    // /api/meta 版本化缓存：任何写请求或后台刮削入库 Bump 版本，读命中直接返回
    private static long _metaVersion;
    private sealed record MetaCache(long Ver, object Payload);
    private static MetaCache? _metaCache;
    private static void BumpMeta() => Interlocked.Increment(ref _metaVersion);

    private sealed record ScrapeLookupResult(
        bool Found, string Message = "", string Code = "", string Title = "", int? Year = null,
        string Director = "", string Cast = "", string Company = "", string Series = "",
        string OriginalTitle = "", string Label = "", string Source = "", string ReleaseDate = "",
        int? Duration = null, string Review = "", string[]? Tags = null, string CoverDataUrl = "",
        string[]? SampleUrls = null, string SourceUrl = "");

    private record ScrapeAutoInput(string? Code);

    private record ScrapeJobsInput(string[]? Codes);

    private record ScrapeJobsClearInput(string? Status);

    private sealed record ScrapeAutoResult(bool Ok, string Code, string Title, string Message, int Samples, int Covers, bool Updated, int MovieId);

    private static async Task<ScrapeAutoResult> ScrapeAutoAsync(Db db, string q)
    {
        if (q.Length < 2) return new ScrapeAutoResult(false, q, "", "番号无效", 0, 0, false, -1);
        var lk = await LookupAsync(db, q);
        if (!lk.Found) return new ScrapeAutoResult(false, q, "", lk.Message, 0, 0, false, -1);
        try
        {
            using var conn = db.Open();
            long dupId = -1;
            using (var dup = conn.CreateCommand())
            {
                dup.CommandText = "SELECT id FROM movies WHERE deleted_at IS NULL AND code=$code COLLATE NOCASE LIMIT 1";
                dup.Parameters.AddWithValue("$code", q);
                var v = dup.ExecuteScalar();
                if (v is not null && v is not DBNull) dupId = Convert.ToInt64(v);
            }
            var tags = lk.Tags ?? [];
            var id = -1;
            var updated = false;
            var oldPoster = "";
            if (dupId < 0)
            {
                try
                {
                    using var tx = conn.BeginTransaction();
                    id = (int)InsertMovie(conn, new MovieInput(lk.Title, lk.Year, lk.Director, lk.Cast, lk.Company, lk.Series, lk.Code, lk.ReleaseDate, lk.Duration, 0, lk.Review, tags, "", lk.OriginalTitle, lk.Label, lk.Source, ""), null);
                    tx.Commit();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    // 并发刮削同番号：唯一索引兜底后转为更新已有记录
                    var existing = FindActiveMovieByCode(conn, q);
                    if (existing is null)
                        return new ScrapeAutoResult(false, q, lk.Title, "番号冲突，请重试", 0, 0, false, -1);
                    dupId = existing.Value.Id;
                }
            }
            if (dupId >= 0)
            {
                id = (int)dupId;
                var old = GetMovie(conn, id);
                if (old is null)
                    return new ScrapeAutoResult(false, q, lk.Title, "同番号影片已不存在，请重试", 0, 0, false, -1);
                oldPoster = old.Poster;
                var mergedTags = old.Tags.Concat(tags).Where(t => t.Length > 0).Distinct().ToArray();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE movies SET title=$title, year=$year, director=$director,
                        cast=$cast, company=$company, series=$series,
                        original_title=$original_title, label=$label, source=$source,
                        code=$code, release_date=$release_date, duration=$duration,
                        rating=$rating, review=$review, comment=$comment, poster=$poster, thumb=$thumb WHERE id=$id
                    """;
                BindInput(cmd, new MovieInput(lk.Title, lk.Year, lk.Director, lk.Cast, lk.Company, lk.Series, lk.Code, lk.ReleaseDate, lk.Duration, old.Rating, old.Review, mergedTags, old.Poster, lk.OriginalTitle, lk.Label, lk.Source, old.Comment));
                cmd.Parameters["$thumb"].Value = old.Thumb;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
                ReplaceTags(conn, id, mergedTags);
                tx.Commit();
                updated = true;
            }
            if (id < 0) return new ScrapeAutoResult(false, q, lk.Title, "入库失败", 0, 0, false, -1);
            var covers = 0;
            if (lk.CoverDataUrl.Length > 0 && oldPoster.Length == 0)
            {
                SaveCoverFromDataUrl(db, id, lk.CoverDataUrl);
                covers = 1;
            }
            var samples = await AddSamplesAsync(conn, id, lk.SampleUrls ?? [], AmaneBase(db), AmaneToken(db));
            BumpMeta();
            KickActorAutoScrape(db, lk.Cast);
            return new ScrapeAutoResult(true, q, lk.Title, updated ? "已更新同番号条目" : "已入库", samples, covers, updated, id);
        }
        catch (Exception ex)
        {
            return new ScrapeAutoResult(false, q, "", RootMsg(ex), 0, 0, false, -1);
        }
    }

    private static int _jobsRunner;
    private const string JobsConcurrencyKey = "scrape_concurrency";
    private const int DefaultJobsConcurrency = 4;
    private const int MaxJobsConcurrency = 8;

    private static int JobsConcurrency(Db db) =>
        int.TryParse(db.GetSetting(JobsConcurrencyKey, ""), out var n) && n >= 1
            ? Math.Min(n, MaxJobsConcurrency)
            : DefaultJobsConcurrency;

    // Amane 侧 worker 池默认 10 并发，串行跑队列等于只用一个槽
    private static void KickJobsRunner(Db db)
    {
        if (Interlocked.CompareExchange(ref _jobsRunner, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(Enumerable.Range(0, JobsConcurrency(db)).Select(_ => Task.Run(() => JobWorkerLoopAsync(db))));
            }
            finally
            {
                Interlocked.Exchange(ref _jobsRunner, 0);
            }
            // 标志清零后再查一次：与提交任务的新插入交错时，插入方与本方总有一边能看到待跑行
            using var chk = db.Open();
            using var c2 = chk.CreateCommand();
            c2.CommandText = "SELECT 1 FROM scrape_jobs WHERE status IN('queued','running') LIMIT 1";
            if (c2.ExecuteScalar() is not null) KickJobsRunner(db);
        });
    }

    private static async Task JobWorkerLoopAsync(Db db)
    {
        while (true)
        {
            (int id, string code)? claim;
            try
            {
                claim = await ClaimJobAsync(db);
            }
            catch (Exception ex)
            {
                Log.Info("刮削队列认领失败：" + RootMsg(ex));
                return;
            }
            if (claim is null) return;
            var (id, code) = claim.Value;
            ScrapeAutoResult res;
            try
            {
                res = await ScrapeAutoAsync(db, code);
            }
            catch (Exception ex)
            {
                res = new ScrapeAutoResult(false, code, "", RootMsg(ex), 0, 0, false, -1);
            }
            try
            {
                await FinishJobAsync(db, id, res);
            }
            catch (Exception ex)
            {
                Log.Info($"刮削任务 #{id} 状态写回失败：" + RootMsg(ex));
            }
        }
    }

    // UPDATE...RETURNING 单语句完成出队与置位，并发 worker 不会认领到同一行
    private static async Task<(int id, string code)?> ClaimJobAsync(Db db)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status='running'
            WHERE id = (SELECT id FROM scrape_jobs WHERE status='queued' ORDER BY id LIMIT 1)
            RETURNING id, code
            """;
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return (r.GetInt32(0), r.GetString(1));
    }

    private static async Task FinishJobAsync(Db db, int id, ScrapeAutoResult res)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE scrape_jobs SET status=$s, covers=$c, stills=$st, title=$t, message=$m,
                updated=$u, movie_id=$mid, finished_at=datetime('now','localtime') WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$s", res.Ok ? "done" : "fail");
        cmd.Parameters.AddWithValue("$c", res.Covers);
        cmd.Parameters.AddWithValue("$st", res.Samples);
        cmd.Parameters.AddWithValue("$t", res.Title);
        cmd.Parameters.AddWithValue("$m", res.Message);
        cmd.Parameters.AddWithValue("$u", res.Updated ? 1 : 0);
        cmd.Parameters.AddWithValue("$mid", res.MovieId < 0 ? DBNull.Value : res.MovieId);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string PostersDirStatic = "";

    private static int _importRunner;

    private static void KickImportRunner(Db db, string postersDir)
    {
        if (Interlocked.CompareExchange(ref _importRunner, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    int id; string root, foldersJson;
                    using (var conn = db.Open())
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT id, root, folders FROM import_jobs WHERE status='running' ORDER BY id LIMIT 1";
                        using var r = cmd.ExecuteReader();
                        if (!r.Read()) return;
                        id = r.GetInt32(0);
                        root = r.GetString(1);
                        foldersJson = r.GetString(2);
                    }
                    RunImportJob(db, postersDir, id, root, foldersJson);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    using var conn = db.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "UPDATE import_jobs SET status='fail', message=$m, finished_at=datetime('now','localtime') WHERE status='running'";
                    cmd.Parameters.AddWithValue("$m", RootMsg(ex));
                    cmd.ExecuteNonQuery();
                }
                catch { }
            }
            finally
            {
                Interlocked.Exchange(ref _importRunner, 0);
            }
            try
            {
                using var chk = db.Open();
                using var c2 = chk.CreateCommand();
                c2.CommandText = "SELECT 1 FROM import_jobs WHERE status='running' LIMIT 1";
                if (c2.ExecuteScalar() is not null) KickImportRunner(db, postersDir);
            }
            catch { }
        });
    }

    private static void RunImportJob(Db db, string postersDir, int id, string root, string foldersJson)
    {
        string[] folders;
        try { folders = JsonSerializer.Deserialize<string[]>(foldersJson) ?? []; }
        catch { folders = []; }
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var done = 0;
        var errors = new List<string>();
        var status = "done";
        try
        {
            using var conn = db.Open();
            foreach (var folder in folders)
            {
                using (var c = db.Open())
                using (var chk = c.CreateCommand())
                {
                    chk.CommandText = "SELECT cancel FROM import_jobs WHERE id=$id";
                    chk.Parameters.AddWithValue("$id", id);
                    if (chk.ExecuteScalar() is long l && l == 1) { status = "canceled"; break; }
                }
                using (var c = db.Open())
                using (var up = c.CreateCommand())
                {
                    up.CommandText = "UPDATE import_jobs SET current=$cur, done_count=$d, errors=$e WHERE id=$id";
                    up.Parameters.AddWithValue("$cur", Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
                    up.Parameters.AddWithValue("$d", done);
                    up.Parameters.AddWithValue("$e", JsonSerializer.Serialize(errors));
                    up.Parameters.AddWithValue("$id", id);
                    up.ExecuteNonQuery();
                }
                var err = ImportOneFolder(db, postersDir, conn, rootFull, folder);
                if (err is null) done++;
                else errors.Add(err);
            }
        }
        catch (Exception ex)
        {
            status = "fail";
            errors.Add(RootMsg(ex));
        }
        using (var fin = db.Open())
        using (var cmd = fin.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE import_jobs SET status=$s, done_count=$d, current='', message=$m, errors=$e,
                    finished_at=datetime('now','localtime') WHERE id=$id
            """;
            cmd.Parameters.AddWithValue("$s", status);
            cmd.Parameters.AddWithValue("$d", done);
            cmd.Parameters.AddWithValue("$m", status switch
            {
                "fail" => errors.LastOrDefault() ?? "导入失败",
                "canceled" => "已取消",
                _ => ""
            });
            cmd.Parameters.AddWithValue("$e", JsonSerializer.Serialize(errors));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        BumpMeta();
    }

    private static string? ImportOneFolder(Db db, string postersDir, SqliteConnection conn, string rootFull, string folder)
    {
        var dir = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        if (Path.GetDirectoryName(dir)?.Replace('\\', '/') != rootFull.Replace('\\', '/'))
            return folder + "：不是扫描根目录的直接子文件夹";
        var imgs = ListImages(dir);
        var nfo = TryParseNfo(dir);
        var samples = ListSampleImages(dir);
        var pool = imgs.Count > 0 ? imgs : samples;
        if (pool.Count == 0) return folder + "：没有图片";
        try
        {
            using var tx = conn.BeginTransaction();
            var folderName = Path.GetFileName(dir);
            var cover = PickCoverSmart(dir, pool, nfo);
            var highlights = samples.Count > 0 && imgs.Count > 0
                ? samples
                : pool.Where(f => f != cover).ToList();
            var input2 = new MovieInput(
                nfo?.Title ?? folderName,
                nfo?.Year,
                nfo?.Director,
                nfo?.Cast,
                nfo?.Company,
                nfo?.Series,
                NormCode(nfo?.Code ?? ParseCode(folderName)),
                nfo?.ReleaseDate,
                nfo?.Duration,
                0,
                nfo?.Plot,
                nfo?.Tags,
                "",
                nfo?.OriginalTitle,
                nfo?.Label,
                null);
            var id = -1;
            try { id = (int)InsertMovie(conn, input2, null); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19 && !string.IsNullOrEmpty(input2.Code))
            {
                var dup = FindActiveMovieByCode(conn, input2.Code);
                return folder + "：番号 " + input2.Code + " 已存在"
                    + (dup is null ? "，已跳过" : $"（影片 #{dup.Value.Id}《{dup.Value.Title}》），已跳过");
            }
            var movieDir = Path.Combine(postersDir, id.ToString());
            Directory.CreateDirectory(movieDir);
            var ts = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            var coverExt = Path.GetExtension(cover).ToLowerInvariant();
            var coverName = $"poster_{ts}{coverExt}";
            File.Copy(cover, Path.Combine(movieDir, coverName), true);
            string thumbUrl;
            try
            {
                var thumbName = $"thumb_{coverName}";
                var pc = PrefixCropFor(db, input2.Code);
                MakeThumbnail(Path.Combine(movieDir, coverName), Path.Combine(movieDir, thumbName), pc?.X, pc?.W);
                thumbUrl = $"/posters/{id}/" + thumbName;
            }
            catch
            {
                thumbUrl = $"/posters/{id}/" + coverName;
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE movies SET poster=$poster, thumb=$thumb WHERE id=$id";
                cmd.Parameters.AddWithValue("$poster", $"/posters/{id}/" + coverName);
                cmd.Parameters.AddWithValue("$thumb", thumbUrl);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            var sort = 0;
            foreach (var img in highlights.Where(f => f != cover))
            {
                var ext = Path.GetExtension(img).ToLowerInvariant();
                var name = $"hl_{ts}_{sort}{ext}";
                File.Copy(img, Path.Combine(movieDir, name), true);
                InsertAttachmentRow(conn, new AttachmentDto(0, id, ext == ".gif" ? "gif" : "image", $"/posters/{id}/" + name, sort));
                sort++;
            }
            tx.Commit();
            return null;
        }
        catch (Exception ex)
        {
            return folder + "：" + ex.Message;
        }
    }

    private static object ImportJobDto(int id, SqliteDataReader r) => new
    {
        id,
        root = r.GetString(1),
        status = r.GetString(2),
        total = r.GetInt32(3),
        doneCount = r.GetInt32(4),
        current = r.GetString(5),
        message = r.GetString(6),
        errors = JsonErrors(r.GetString(7)),
        createdAt = r.GetString(8),
        finishedAt = r.GetString(9)
    };

    private static string[] JsonErrors(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }

    private static async Task<ScrapeLookupResult> LookupAsync(Db db, string q)
    {
        return await AmaneLookup(db, q);
    }

    private static async Task<int> AddSamplesAsync(SqliteConnection conn, int id, string[] urls, string amaneBase, string amaneToken)
    {
        var list = urls.Where(u => !string.IsNullOrWhiteSpace(u) && u.StartsWith("http")).ToArray();
        if (list.Length == 0) return 0;
        var existing = ReadAttachments(conn, id);
        var sort = existing.Length;
        var downloaded = new HashSet<string>(existing.Select(a => a.SourceUrl).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
        var dir = Path.Combine(PostersDirStatic, id.ToString());
        Directory.CreateDirectory(dir);
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(dir))
            hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(f))));
        var added = 0;
        var pending = list.Where(u => downloaded.Add(u)).ToArray();
        using var sem = new SemaphoreSlim(6);
        var fetches = pending.Select(async u =>
        {
            await sem.WaitAsync();
            try
            {
                if (u.StartsWith(amaneBase, StringComparison.OrdinalIgnoreCase))
                    return (u, bytes: (byte[]?)await AmaneGetBytesAsync(u, amaneToken));
                return (u, bytes: (byte[]?)[]);
            }
            catch { return (u, bytes: (byte[]?)null); }
            finally { sem.Release(); }
        });
        var fetched = await Task.WhenAll(fetches);
        foreach (var (u, bytes) in fetched)
        {
            if (bytes is null || bytes.Length == 0) continue;
            if (!hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)))) continue;
            var ext = ExtFromBytes(bytes);
            var name = $"hl_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{sort}{ext}";
            await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes);
            InsertAttachmentRow(conn, new AttachmentDto(0, id, ext == ".gif" ? "gif" : "image", $"/posters/{id}/" + name, sort, u));
            sort++;
            added++;
        }
        return added;
    }

    private static void SaveCoverFromDataUrl(Db db, int id, string dataUrl)
    {
        try
        {
            var comma = dataUrl.IndexOf(',');
            if (comma < 0) return;
            var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            if (bytes.Length == 0) return;
            var ext = ExtFromBytes(bytes);
            var dir = Path.Combine(PostersDirStatic, id.ToString());
            Directory.CreateDirectory(dir);
            var name = $"poster_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
            string thumbUrl;
            try
            {
                string? code;
                double? mx = null, mw = null;
                using (var cq = db.Open())
                using (var cmd0 = cq.CreateCommand())
                {
                    cmd0.CommandText = "SELECT code,crop_x,crop_w FROM movies WHERE id=$id";
                    cmd0.Parameters.AddWithValue("$id", id);
                    using var cr = cmd0.ExecuteReader();
                    if (cr.Read())
                    {
                        code = cr.IsDBNull(0) ? null : cr.GetString(0);
                        mx = cr.IsDBNull(1) ? null : cr.GetDouble(1);
                        mw = cr.IsDBNull(2) ? null : cr.GetDouble(2);
                    }
                    else code = null;
                }
                var ec = EffectiveCrop(mx, mw, db, code);
                var thumbName = $"thumb_{name}";
                MakeThumbnail(Path.Combine(dir, name), Path.Combine(dir, thumbName), ec?.X, ec?.W);
                thumbUrl = $"/posters/{id}/" + thumbName;
            }
            catch
            {
                thumbUrl = $"/posters/{id}/" + name;
            }
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE movies SET poster=$p, thumb=$t WHERE id=$id";
            cmd.Parameters.AddWithValue("$p", $"/posters/{id}/" + name);
            cmd.Parameters.AddWithValue("$t", thumbUrl);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    // ── Amane 刮削后端 ────────────────────────────────────
    private static string AmaneBase(Db db) => db.GetSetting(AmaneBaseKey, AmaneDefaultBase);

    // 用户未在设置里覆盖 token 时，自动读 Amane 桌面版数据目录里的 token 文件
    private static string AmaneToken(Db db)
    {
        var t = db.GetSetting(AmaneTokenKey, "").Trim();
        if (t.Length > 0) return t;
        try
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Amane", "token");
            if (File.Exists(p)) return File.ReadAllText(p).Trim();
        }
        catch { }
        return "";
    }

    // 在常见安装位置探测 Amane.exe：Downloads / LocalAppData\Programs / Program Files 下的 Amane* 目录，取最新的一份
    private static string? FindAmaneExe()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        };
        string? best = null;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "Amane*"))
                    foreach (var exe in Directory.EnumerateFiles(dir, "Amane.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }))
                        if (best is null || File.GetLastWriteTimeUtc(exe) > File.GetLastWriteTimeUtc(best)) best = exe;
            }
            catch { }
        }
        return best;
    }

    // Amane 服务状态：并发 worker 与演员补刮都会探测，健康结果短暂缓存；拉起过程串行，避免重复启动进程
    private static DateTime _amaneHealthyAt = DateTime.MinValue;
    private static readonly SemaphoreSlim AmaneGate = new(1, 1);

    // 服务未运行时尝试自动拉起并等待就绪；返回 null 表示可用，否则为错误消息
    private static async Task<string?> EnsureAmaneRunningAsync(Db db)
    {
        if (DateTime.UtcNow - _amaneHealthyAt < TimeSpan.FromSeconds(30)) return null;
        await AmaneGate.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _amaneHealthyAt < TimeSpan.FromSeconds(30)) return null;
            var baseU = AmaneBase(db);
            async Task<bool> Healthy()
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var req = AmaneRequest(HttpMethod.Get, baseU + "/api/health", AmaneToken(db));
                    using var resp = await Http.SendAsync(req, cts.Token);
                    return resp.IsSuccessStatusCode;
                }
                catch { return false; }
            }
            if (await Healthy())
            {
                _amaneHealthyAt = DateTime.UtcNow;
                return null;
            }
            var exe = db.GetSetting(AmaneExeKey, "").Trim();
            if (exe.Length == 0 || !File.Exists(exe)) exe = FindAmaneExe() ?? "";
            if (exe.Length == 0)
                return "无法连接 Amane，且未在本机找到 Amane.exe（可在刮削设置中指定程序路径）";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
                });
            }
            catch (Exception ex)
            {
                return "自动启动 Amane 失败：" + RootMsg(ex);
            }
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(1000);
                if (await Healthy())
                {
                    _amaneHealthyAt = DateTime.UtcNow;
                    return null;
                }
            }
            return "已尝试自动启动 Amane，但服务未在 30 秒内就绪，请稍后重试";
        }
        finally
        {
            AmaneGate.Release();
        }
    }

    private static HttpRequestMessage AmaneRequest(HttpMethod method, string url, string token, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (token.Length > 0) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (jsonBody is not null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return req;
    }

    private static async Task<byte[]> AmaneGetBytesAsync(string url, string token)
    {
        try
        {
            using var req = AmaneRequest(HttpMethod.Get, url, token);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return [];
            return await resp.Content.ReadAsByteArrayAsync();
        }
        catch { return []; }
    }

    private static async Task<ScrapeLookupResult> AmaneLookup(Db db, string q)
    {
        var baseU = AmaneBase(db);
        var token = AmaneToken(db);
        var notReady = await EnsureAmaneRunningAsync(db);
        if (notReady is not null) return new ScrapeLookupResult(false, notReady);
        JsonElement meta;
        try
        {
            using var createReq = AmaneRequest(HttpMethod.Post, baseU + "/api/tasks", token,
                JsonSerializer.Serialize(new { type = "scrape", number = q }));
            using var createResp = await Http.SendAsync(createReq);
            if (createResp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return new ScrapeLookupResult(false, "Amane token 不正确（401/403），请在刮削设置中检查");
            if (!createResp.IsSuccessStatusCode)
                return new ScrapeLookupResult(false, $"Amane 返回 {(int)createResp.StatusCode}");
            using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            var taskId = GetStr(createDoc.RootElement, "id") ?? "";
            if (taskId.Length == 0) return new ScrapeLookupResult(false, "Amane 未返回任务 ID");
            // 首刮约 21s、缓存命中约 2.2s：300ms 起步指数退避到 1.5s，轮询上限 3 分钟
            var deadline = DateTime.UtcNow.AddSeconds(180);
            var step = 300;
            string metaId = "";
            while (true)
            {
                await Task.Delay(step);
                step = Math.Min(step * 2, 1500);
                using var tReq = AmaneRequest(HttpMethod.Get, $"{baseU}/api/tasks/{Uri.EscapeDataString(taskId)}", token);
                using var tResp = await Http.SendAsync(tReq);
                if (!tResp.IsSuccessStatusCode) continue;
                using var tDoc = JsonDocument.Parse(await tResp.Content.ReadAsStringAsync());
                var status = GetStr(tDoc.RootElement, "status") ?? "";
                if (status is "done" or "completed" or "success")
                {
                    metaId = tDoc.RootElement.TryGetProperty("result", out var res) ? GetStr(res, "metadata_id") ?? "" : "";
                    break;
                }
                if (status is "failed" or "error" or "cancelled")
                {
                    var err = GetStr(tDoc.RootElement, "error") ?? GetStr(tDoc.RootElement, "message") ?? "";
                    return new ScrapeLookupResult(false, string.IsNullOrEmpty(err) ? $"Amane 刮削失败（{status}）" : err);
                }
                if (DateTime.UtcNow > deadline) return new ScrapeLookupResult(false, "Amane 刮削超时（3 分钟）");
            }
            if (metaId.Length == 0) return new ScrapeLookupResult(false, "Amane 任务未返回元数据");
            using var mReq = AmaneRequest(HttpMethod.Get, $"{baseU}/api/metadata/{Uri.EscapeDataString(metaId)}", token);
            using var mResp = await Http.SendAsync(mReq);
            if (!mResp.IsSuccessStatusCode) return new ScrapeLookupResult(false, $"读取 Amane 元数据失败（{(int)mResp.StatusCode}）");
            using var mDoc = JsonDocument.Parse(await mResp.Content.ReadAsStringAsync());
            meta = mDoc.RootElement.TryGetProperty("metadata", out var mm) ? mm.Clone() : mDoc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            _amaneHealthyAt = DateTime.MinValue;
            return new ScrapeLookupResult(false, "无法连接 Amane：" + RootMsg(ex));
        }
        return await AmaneMapResult(baseU, token, meta);
    }

    private static async Task<ScrapeLookupResult> AmaneMapResult(string baseU, string token, JsonElement meta)
    {
        var title = GetStr(meta, "title") ?? "";
        var release = GetStr(meta, "release") ?? "";
        int? year = null;
        if (release.Length >= 4 && int.TryParse(release[..4], out var yr) && yr > 0) year = yr;
        int? duration = null;
        if (int.TryParse(ExtractNumber(GetStr(meta, "runtime") ?? ""), out var di) && di > 0) duration = di;
        var originalTitle = title.Any(c => c >= 0x3040 && c <= 0x30FF) ? title : "";
        var source = "";
        if (meta.TryGetProperty("field_sources", out var fs) && fs.ValueKind == JsonValueKind.Object)
            source = GetStr(fs, "title") ?? "";
        if (source.Length == 0) source = "amane";
        var sourceUrl = "";
        if (meta.TryGetProperty("source_urls", out var su))
        {
            if (su.ValueKind == JsonValueKind.Array) sourceUrl = su.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            else if (su.ValueKind == JsonValueKind.Object) sourceUrl = su.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
        }

        // 剧照：优先 Amane 择优的 extrafanart；为空时合并各站点分组
        var samples = AmaneStrings(meta, "extrafanart");
        if (samples.Length == 0 && meta.TryGetProperty("extrafanart_urls", out var ef) && ef.ValueKind == JsonValueKind.Object)
            samples = ef.EnumerateObject().SelectMany(p => AmaneStrings(p.Value)).Where(u => u.StartsWith("http")).Distinct().ToArray();
        // 剧照走 Amane proxy 直接下载：上游缺图时 proxy 返 404，AddSamplesAsync 按空字节跳过，
        // 不再先做一轮探测（同一批 URL 少付一次往返，失败图从两轮变一轮）
        var sampleUrls = samples.Select(u => $"{baseU}/api/resources/proxy?url={Uri.EscapeDataString(u)}").Distinct().ToArray();

        // 封面：物化资源直接本地拉取；外链候选走 Amane proxy 逐个回退
        var coverDataUrl = "";
        var poster = GetStr(meta, "poster_url") ?? "";
        if (poster.StartsWith("/"))
        {
            var bytes = await AmaneGetBytesAsync(baseU + poster, token);
            if (bytes.Length > 0) coverDataUrl = $"data:{GuessMime(bytes)};base64,{Convert.ToBase64String(bytes)}";
        }
        if (coverDataUrl.Length == 0)
        {
            var candidates = new List<string>();
            if (poster.StartsWith("http")) candidates.Add(poster);
            candidates.AddRange(AmaneStrings(meta, "poster_urls"));
            candidates.AddRange(AmaneStrings(meta, "thumb_urls"));
            foreach (var c in candidates.Where(c => c.StartsWith("http")).Distinct())
            {
                var bytes = await AmaneGetBytesAsync($"{baseU}/api/resources/proxy?url={Uri.EscapeDataString(c)}", token);
                if (bytes.Length > 0) { coverDataUrl = $"data:{GuessMime(bytes)};base64,{Convert.ToBase64String(bytes)}"; break; }
            }
        }

        return new ScrapeLookupResult(true, "",
            Code: GetStr(meta, "number") ?? "",
            Title: title,
            Year: year,
            Director: string.Join(", ", AmaneStrings(meta, "directors")),
            Cast: string.Join(", ", AmaneStrings(meta, "actors").SelectMany(SplitActors).Distinct()),
            Company: GetStr(meta, "studio") ?? "",
            Series: AmaneSeriesName(meta),
            OriginalTitle: originalTitle,
            Label: GetStr(meta, "publisher") ?? "",
            Source: source,
            ReleaseDate: release,
            Duration: duration,
            Review: GetStr(meta, "plot") ?? "",
            Tags: AmaneStrings(meta, "tags"),
            CoverDataUrl: coverDataUrl,
            SampleUrls: sampleUrls,
            SourceUrl: sourceUrl);
    }

    private static string[] AmaneStrings(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            string? s = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Object => GetStr(el, "name") ?? GetStr(el, "title"),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
        }
        return list.Distinct().ToArray();
    }

    private static string[] AmaneStrings(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array) return [];
        return arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray();
    }

    private static string AmaneSeriesName(JsonElement meta)
    {
        if (!meta.TryGetProperty("series", out var s)) return "";
        return s.ValueKind switch
        {
            JsonValueKind.String => s.GetString() ?? "",
            JsonValueKind.Object => GetStr(s, "name") ?? GetStr(s, "title") ?? "",
            _ => ""
        };
    }

    private static string? GetStr(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return null;
        var s = p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static string ExtractNumber(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0) break;
        }
        return sb.ToString();
    }

    // 演员名额外按空格/全角逗号拆：刮削源常把多主演塞进一个空格分隔的字符串；演员名均为中日文不含空格，误拆风险低
    private static readonly char[] ActorSep = { ',', '，', '、', '/', ';', '|', ' ' };

    private static string[] SplitActors(string s) =>
        s.Split(ActorSep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static readonly string[] ActorLockableFields =
        { "birthday", "height", "bust", "waist", "hip", "cup", "aliases", "gender", "birthplace", "overview", "avatar" };

    private sealed record ActorInfoRow(
        bool Exists, string Birthday, string Height, string Bust, string Waist, string Hip, string Cup,
        string Review, string[] Aliases, string Avatar, string Gender, string Birthplace, string Overview,
        string ProviderIds, string SourceUrls, int? AmaneId, string[] LockedFields);

    private static ActorInfoRow ReadActorInfoRow(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT birthday,height,bust,waist,hip,cup,review,aliases,avatar,gender,birthplace,overview,provider_ids,source_urls,amane_id,locked_fields FROM actor_info WHERE name=$n";
        cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return new ActorInfoRow(false, "", "", "", "", "", "", "", [], "", "", "", "", "{}", "{}", null, []);
        string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
        var prov = S(12); if (prov.Length == 0) prov = "{}";
        var src = S(13); if (src.Length == 0) src = "{}";
        int? amaneId = r.IsDBNull(14) ? null : (int?)r.GetInt64(14);
        return new ActorInfoRow(true, S(0), S(1), S(2), S(3), S(4), S(5), S(6),
            JsonStrArr(S(7)), S(8), S(9), S(10), S(11), prov, src, amaneId, JsonStrArr(S(15)));
    }

    private static string[] JsonStrArr(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch { return []; }
    }

    private static object JsonObj(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(); }
        catch { return new Dictionary<string, string>(); }
    }

    private static string SafeActorDirName(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name)
            sb.Append(ch == ' ' || Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch);
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "unknown" : s;
    }

    private static async Task<(byte[] bytes, string ext)> DownloadRemoteImage(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return ([], ".jpg");
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            return bytes.Length == 0 ? ([], ".jpg") : (bytes, ExtFromBytes(bytes));
        }
        catch { return ([], ".jpg"); }
    }

    // ===== 演员头像自动本地化：缺失才从 Gfriends 静默下载到本地，失败回退热链，不打扰用户 =====
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _avatarInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static long _lastAvatarBatchTicks;

    // 单个演员：详情页加载时触发，去重后后台下载
    private static void KickAvatarLocalize(Db db, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_avatarInFlight.TryAdd(name, 0)) return; // 已在下载/排队
        _ = Task.Run(async () =>
        {
            try { await LocalizeOneAsync(db, name); }
            catch { }
            finally { _avatarInFlight.TryRemove(name, out _); }
        });
    }

    // 下载并落库；avatar 已有值（含用户上传）时绝不覆盖。成功返回 true 并失效 meta 缓存
    private static async Task<bool> LocalizeOneAsync(Db db, string name)
    {
        var url = GfriendsIndex.Lookup(name);
        if (string.IsNullOrEmpty(url)) return false;
        var (bytes, ext) = await DownloadRemoteImage(url);
        if (bytes.Length == 0) return false;
        var dirName = SafeActorDirName(name);
        var dir = Path.Combine(PostersDirStatic, "actors", dirName);
        Directory.CreateDirectory(dir);
        var fname = $"avatar_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{ext}";
        await File.WriteAllBytesAsync(Path.Combine(dir, fname), bytes);
        var av = $"/posters/actors/{dirName}/{fname}";
        int changed;
        using (var conn = db.Open())
        using (var cmd = conn.CreateCommand())
        {
            // 仅在 avatar 为空时写入，避免竞态覆盖用户上传/已本地化的头像
            cmd.CommandText = """
                INSERT INTO actor_info(name,avatar) VALUES($n,$a)
                ON CONFLICT(name) DO UPDATE SET avatar=CASE WHEN avatar='' THEN $a ELSE avatar END
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$a", av);
            changed = cmd.ExecuteNonQuery();
        }
        if (changed > 0) BumpMeta();
        return true;
    }

    private static List<string> AllActorNames(Db db)
    {
        var names = new List<string>();
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT m.cast FROM movies m WHERE m.deleted_at IS NULL AND m.cast <> ''";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            foreach (var part in r.GetString(0).Split('/', '、', ',', '，', ' '))
            { var n = part.Trim(); if (n.Length > 0 && seen.Add(n)) names.Add(n); }
        return names;
    }

    private static HashSet<string> ActorsWithLocalAvatar(Db db)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM actor_info WHERE avatar <> ''";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    // 分批同步存量/新增：取缺失本地头像且 Gfriends 有图的前 batch 个，低并发+间隔慢慢下
    private static async Task<(int downloaded, int failed)> LocalizeAvatarBatchAsync(Db db, int batch, int concurrency, int delayMs)
    {
        var have = ActorsWithLocalAvatar(db);
        var targets = new List<string>();
        foreach (var n in AllActorNames(db))
        {
            if (targets.Count >= batch) break;
            if (have.Contains(n) || _avatarInFlight.ContainsKey(n)) continue;
            if (!string.IsNullOrEmpty(GfriendsIndex.Lookup(n))) targets.Add(n);
        }
        if (targets.Count == 0) return (0, 0);
        int downloaded = 0, failed = 0;
        using var sem = new SemaphoreSlim(concurrency);
        var tasks = targets.Select(async name =>
        {
            await sem.WaitAsync();
            if (!_avatarInFlight.TryAdd(name, 0)) { sem.Release(); return; }
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                if (await LocalizeOneAsync(db, name)) Interlocked.Increment(ref downloaded);
                else Interlocked.Increment(ref failed);
            }
            catch { Interlocked.Increment(ref failed); }
            finally { _avatarInFlight.TryRemove(name, out _); sem.Release(); }
        });
        await Task.WhenAll(tasks);
        return (downloaded, failed);
    }

    // 打开列表/首页时去抖触发一批（2 分钟最多一次），避免频繁 meta 请求反复扫描
    private static void KickAvatarBatchDebounced(Db db)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastAvatarBatchTicks);
        if (now - last < TimeSpan.TicksPerMinute * 2) return;
        if (Interlocked.CompareExchange(ref _lastAvatarBatchTicks, now, last) != last) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!GfriendsIndex.CacheExists) await GfriendsIndex.RefreshAsync();
                await LocalizeAvatarBatchAsync(db, 30, 4, 150);
            }
            catch { }
        });
    }

    // 常驻后台：启动后延迟首扫，之后每 6 小时慢慢补齐历史存量与新增演员
    internal static void StartAvatarLocalization(Db db)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            while (true)
            {
                try
                {
                    if (!GfriendsIndex.CacheExists) await GfriendsIndex.RefreshAsync();
                    await LocalizeAvatarBatchAsync(db, 60, 4, 200);
                }
                catch { }
                await Task.Delay(TimeSpan.FromHours(6));
            }
        });
    }

    private static async Task<(List<JsonElement> items, string? err)> AmaneActorSearch(string baseU, string token, string name)
    {
        try
        {
            var url = $"{baseU}/api/actors?search={Uri.EscapeDataString(name)}&limit=20";
            using var req = AmaneRequest(HttpMethod.Get, url, token);
            using var resp = await Http.SendAsync(req);
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return ([], "Amane token 不正确（401/403），请在刮削设置中检查");
            if (!resp.IsSuccessStatusCode) return ([], $"Amane 返回 {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var arr = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var it) ? it : root;
            var items = new List<JsonElement>();
            if (arr.ValueKind == JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray()) items.Add(e.Clone());
            // 精确同名优先：只保留 name 完全相等的候选
            var exact = items.Where(e => string.Equals(GetStr(e, "name") ?? "", name, StringComparison.OrdinalIgnoreCase)).ToList();
            return (exact.Count > 0 ? exact : items, null);
        }
        catch (Exception ex) { return ([], "无法连接 Amane：" + RootMsg(ex)); }
    }

    private static async Task<string?> AmaneActorScrapeAndWait(string baseU, string token, int actorId)
    {
        try
        {
            using var createReq = AmaneRequest(HttpMethod.Post, baseU + "/api/tasks/batch/submit", token,
                JsonSerializer.Serialize(new { submissions = new[] { new { type = "actor_scrape", actor_id = actorId } } }));
            using var createResp = await Http.SendAsync(createReq);
            if (!createResp.IsSuccessStatusCode) return $"提交演员刮削任务失败（{(int)createResp.StatusCode}）";
            using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            string taskId = "";
            if (createDoc.RootElement.TryGetProperty("task_ids", out var tids) && tids.ValueKind == JsonValueKind.Array)
            {
                var first = tids.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Number) taskId = first.GetInt32().ToString();
                else if (first.ValueKind == JsonValueKind.String) taskId = first.GetString() ?? "";
            }
            if (taskId.Length == 0) return "Amane 未返回任务 ID";
            var deadline = DateTime.UtcNow.AddSeconds(180);
            var step = 300;
            while (true)
            {
                await Task.Delay(step);
                step = Math.Min(step * 2, 1500);
                using var tReq = AmaneRequest(HttpMethod.Get, $"{baseU}/api/tasks/{Uri.EscapeDataString(taskId)}", token);
                using var tResp = await Http.SendAsync(tReq);
                if (!tResp.IsSuccessStatusCode) continue;
                using var tDoc = JsonDocument.Parse(await tResp.Content.ReadAsStringAsync());
                var status = GetStr(tDoc.RootElement, "status") ?? "";
                if (status is "done" or "completed" or "success") return null;
                if (status is "failed" or "error" or "cancelled")
                {
                    var err = GetStr(tDoc.RootElement, "error") ?? "";
                    return err.Length > 0 ? err : $"Amane 演员刮削失败（{status}）";
                }
                if (DateTime.UtcNow > deadline) return "Amane 演员刮削超时（3 分钟）";
            }
        }
        catch (Exception ex) { return "无法连接 Amane：" + RootMsg(ex); }
    }

    private static async Task<(JsonElement actor, string? err)> AmaneActorDetail(string baseU, string token, int actorId)
    {
        try
        {
            using var req = AmaneRequest(HttpMethod.Get, $"{baseU}/api/actors/{actorId}", token);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return (default, $"读取 Amane 演员详情失败（{(int)resp.StatusCode}）");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return (doc.RootElement.Clone(), null);
        }
        catch (Exception ex) { return (default, "无法连接 Amane：" + RootMsg(ex)); }
    }

    private static async Task<(byte[] bytes, string ext)> AmaneActorAvatarBytes(string baseU, string token, string imageUrl)
    {
        var proxyUrl = $"{baseU}/api/resources/proxy?url={Uri.EscapeDataString(imageUrl)}";
        var bytes = await AmaneGetBytesAsync(proxyUrl, token);
        if (bytes.Length == 0) (bytes, _) = await DownloadRemoteImage(imageUrl);
        return bytes.Length == 0 ? ([], ".jpg") : (bytes, ExtFromBytes(bytes));
    }

    // 冲突策略：仅覆盖未锁字段；amane_id/provider_ids/source_urls 始终更新（不可锁）
    private static (List<string> updated, List<string> lockedSkipped, string avatarUrl) ApplyAmaneActor(
        Db db, string name, JsonElement actor, byte[]? avatarBytes, string avatarExt)
    {
        using var conn = db.Open();
        var old = ReadActorInfoRow(conn, name);
        var locked = new HashSet<string>(old.LockedFields, StringComparer.Ordinal);
        var updated = new List<string>();
        var skipped = new List<string>();

        string Scrape(string field, string? val)
        {
            val = (val ?? "").Trim();
            if (val.Length == 0) return field switch
            {
                "birthday" => old.Birthday, "height" => old.Height, "bust" => old.Bust, "waist" => old.Waist,
                "hip" => old.Hip, "cup" => old.Cup, "gender" => old.Gender, "birthplace" => old.Birthplace,
                "overview" => old.Overview, _ => ""
            };
            if (locked.Contains(field)) { skipped.Add(field); return field switch
            {
                "birthday" => old.Birthday, "height" => old.Height, "bust" => old.Bust, "waist" => old.Waist,
                "hip" => old.Hip, "cup" => old.Cup, "gender" => old.Gender, "birthplace" => old.Birthplace,
                "overview" => old.Overview, _ => ""
            }; }
            updated.Add(field);
            return val;
        }

        var birthday = Scrape("birthday", GetStr(actor, "birthday"));
        var height = Scrape("height", GetStr(actor, "height"));
        var bust = Scrape("bust", GetStr(actor, "bust"));
        var waist = Scrape("waist", GetStr(actor, "waist"));
        var hip = Scrape("hip", GetStr(actor, "hip"));
        var cup = Scrape("cup", GetStr(actor, "cup"));
        var gender = Scrape("gender", GetStr(actor, "gender"));
        var birthplace = Scrape("birthplace", GetStr(actor, "birthplace"));
        var overview = Scrape("overview", GetStr(actor, "overview"));

        var aliasesArr = AmaneStrings(actor, "aliases");
        string aliasesJson;
        if (aliasesArr.Length == 0) aliasesJson = JsonSerializer.Serialize(old.Aliases);
        else if (locked.Contains("aliases")) { skipped.Add("aliases"); aliasesJson = JsonSerializer.Serialize(old.Aliases); }
        else { updated.Add("aliases"); aliasesJson = JsonSerializer.Serialize(aliasesArr); }

        var amaneId = actor.TryGetProperty("id", out var idp) && idp.ValueKind == JsonValueKind.Number ? idp.GetInt32() : (int?)null;
        var providerIds = actor.TryGetProperty("provider_ids", out var pv) && pv.ValueKind == JsonValueKind.Object ? pv.GetRawText() : old.ProviderIds;
        var sourceUrls = actor.TryGetProperty("source_urls", out var su) ? su.GetRawText() : old.SourceUrls;

        // 头像：仅未锁且有字节时落本地
        var avatarUrl = old.Avatar;
        if (avatarBytes is { Length: > 0 } && !locked.Contains("avatar"))
        {
            var dirName = SafeActorDirName(name);
            var dir = Path.Combine(PostersDirStatic, "actors", dirName);
            Directory.CreateDirectory(dir);
            var fname = $"avatar_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}{avatarExt}";
            File.WriteAllBytes(Path.Combine(dir, fname), avatarBytes);
            if (old.Avatar.StartsWith("/posters/actors/"))
            { var p = PosterPathFromUrl(old.Avatar); if (p is not null) try { File.Delete(p); } catch { } }
            avatarUrl = $"/posters/actors/{dirName}/{fname}";
            updated.Add("avatar");
        }
        else if (avatarBytes is { Length: > 0 } && locked.Contains("avatar")) skipped.Add("avatar");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO actor_info(name,birthday,height,bust,waist,hip,cup,review,aliases,avatar,gender,birthplace,overview,provider_ids,source_urls,amane_id)
            VALUES($n,$b,$h,$bu,$w,$hp,$c,$rv,$al,$av,$g,$bp,$ov,$pv,$su,$ai)
            ON CONFLICT(name) DO UPDATE SET birthday=$b,height=$h,bust=$bu,waist=$w,hip=$hp,cup=$c,review=$rv,aliases=$al,avatar=$av,gender=$g,birthplace=$bp,overview=$ov,provider_ids=$pv,source_urls=$su,amane_id=$ai
            """;
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$b", birthday);
        cmd.Parameters.AddWithValue("$h", height);
        cmd.Parameters.AddWithValue("$bu", bust);
        cmd.Parameters.AddWithValue("$w", waist);
        cmd.Parameters.AddWithValue("$hp", hip);
        cmd.Parameters.AddWithValue("$c", cup);
        cmd.Parameters.AddWithValue("$rv", old.Review);
        cmd.Parameters.AddWithValue("$al", aliasesJson);
        cmd.Parameters.AddWithValue("$av", avatarUrl);
        cmd.Parameters.AddWithValue("$g", gender);
        cmd.Parameters.AddWithValue("$bp", birthplace);
        cmd.Parameters.AddWithValue("$ov", overview);
        cmd.Parameters.AddWithValue("$pv", providerIds);
        cmd.Parameters.AddWithValue("$su", sourceUrls);
        cmd.Parameters.AddWithValue("$ai", (object?)amaneId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return (updated, skipped, avatarUrl);
    }

    private sealed record ActorScrapeResult(
        bool Ok, string Message, int? AmaneId, List<string> Updated, List<string> LockedSkipped,
        string Avatar, bool NeedChoice, object? Candidates);

    // 演员刮削共用逻辑：手动端点(autoMode=false)保留多候选时的 needChoice 交互；
    // 后台自动补刮(autoMode=true)遇到搜不到/多候选/失败一律静默跳过，不阻塞不报错。
    private static async Task<ActorScrapeResult> ScrapeActorByNameAsync(Db db, string name, bool autoMode, int? amaneIdHint = null)
    {
        var baseU = AmaneBase(db);
        var token = AmaneToken(db);
        var notReady = await EnsureAmaneRunningAsync(db);
        if (notReady is not null) return new ActorScrapeResult(false, notReady, null, [], [], "", false, null);

        int actorId;
        if (amaneIdHint is > 0)
        {
            actorId = amaneIdHint.Value;
        }
        else
        {
            var (items, err) = await AmaneActorSearch(baseU, token, name);
            if (err is not null) return new ActorScrapeResult(false, autoMode ? "" : err, null, [], [], "", false, null);
            if (items.Count == 0)
            {
                if (autoMode) return new ActorScrapeResult(false, "", null, [], [], "", false, null);
                return new ActorScrapeResult(false, "Amane 未找到该演员。请先用 Amane 刮削其任一影片，使演员进入 Amane 库后再试。", null, [], [], "", false, null);
            }
            if (items.Count > 1)
            {
                if (autoMode) return new ActorScrapeResult(false, "", null, [], [], "", false, null);
                var candidates = items.Select(e => new
                {
                    id = e.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : 0,
                    name = GetStr(e, "name") ?? "",
                    count = e.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                    birthday = GetStr(e, "birthday") ?? "",
                    height = GetStr(e, "height") ?? "",
                    cup = GetStr(e, "cup") ?? "",
                    birthplace = GetStr(e, "birthplace") ?? "",
                    imageUrl = AmaneStrings(e, "image_urls").FirstOrDefault(s => s.Length > 0) ?? ""
                }).Where(c => c.id > 0).ToList();
                return new ActorScrapeResult(false, $"Amane 找到 {candidates.Count} 位同名演员，请选择", null, [], [], "", true, candidates);
            }
            actorId = items[0].TryGetProperty("id", out var id0) && id0.ValueKind == JsonValueKind.Number ? id0.GetInt32() : 0;
            if (actorId == 0) return new ActorScrapeResult(false, autoMode ? "" : "Amane 候选缺少 id", null, [], [], "", false, null);
        }

        var scrapeErr = await AmaneActorScrapeAndWait(baseU, token, actorId);
        if (scrapeErr is not null) return new ActorScrapeResult(false, autoMode ? "" : scrapeErr, null, [], [], "", false, null);
        var (actor, detailErr) = await AmaneActorDetail(baseU, token, actorId);
        if (detailErr is not null) return new ActorScrapeResult(false, autoMode ? "" : detailErr, null, [], [], "", false, null);

        byte[]? avatarBytes = null; var avatarExt = ".jpg";
        var imgUrls = AmaneStrings(actor, "image_urls");
        if (imgUrls.Length > 0) (avatarBytes, avatarExt) = await AmaneActorAvatarBytes(baseU, token, imgUrls[0]);

        var (updated, lockedSkipped, avatarUrl) = ApplyAmaneActor(db, name, actor, avatarBytes, avatarExt);
        var msg = $"已刮削，更新 {updated.Count} 个字段" + (lockedSkipped.Count > 0 ? $"；{lockedSkipped.Count} 个已锁字段保留原值" : "");
        return new ActorScrapeResult(true, msg, actorId, updated, lockedSkipped, avatarUrl, false, null);
    }

    // 判定演员是否"无资料"：无记录，或有记录但从未被 Amane 刮过（amane_id 为空且核心字段全空）
    private static bool ActorNeedsAutoScrape(Db db, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        using var conn = db.Open();
        var row = ReadActorInfoRow(conn, name);
        if (!row.Exists) return true;
        if (row.AmaneId is > 0) return false;
        return row.Birthday.Length == 0 && row.Height.Length == 0 && row.Bust.Length == 0
            && row.Waist.Length == 0 && row.Hip.Length == 0 && row.Cup.Length == 0
            && row.Gender.Length == 0 && row.Birthplace.Length == 0 && row.Overview.Length == 0;
    }

    // 影片刮削完成后自动补刮 cast 里尚无资料的演员：后台执行、去重、失败静默，不阻塞影片刮削响应。
    // 补刮请求先入队，等 scrape_jobs 排空再限流处理——演员任务与影片任务共用 Amane 的 worker 槽，
    // 批量刮削期间并发补刮会把影片任务挤到后面。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _actorAutoScrapeInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _actorAutoScrapeQueue = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _actorAutoScrapePending = new(StringComparer.OrdinalIgnoreCase);
    private static int _actorDrainer;
    private const int ActorAutoScrapeConcurrency = 2;
    private const int ActorAutoScrapeMaxQueueWaitSec = 600;

    private static void KickActorAutoScrape(Db db, string castStr)
    {
        if (string.IsNullOrWhiteSpace(castStr)) return;
        var added = false;
        foreach (var name in SplitActors(castStr))
        {
            if (_actorAutoScrapePending.ContainsKey(name) || _actorAutoScrapeInFlight.ContainsKey(name)) continue;
            if (!ActorNeedsAutoScrape(db, name)) continue;
            if (!_actorAutoScrapePending.TryAdd(name, 0)) continue;
            _actorAutoScrapeQueue.Enqueue(name);
            added = true;
        }
        if (added) KickActorDrainer(db);
    }

    private static void KickActorDrainer(Db db)
    {
        if (Interlocked.CompareExchange(ref _actorDrainer, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await DrainActorAutoScrapeAsync(db);
            }
            catch (Exception ex)
            {
                Log.Info("演员补刮队列失败：" + RootMsg(ex));
            }
            finally
            {
                Interlocked.Exchange(ref _actorDrainer, 0);
            }
            if (!_actorAutoScrapeQueue.IsEmpty) KickActorDrainer(db);
        });
    }

    private static async Task DrainActorAutoScrapeAsync(Db db)
    {
        while (true)
        {
            // 让路给影片队列；长时间排不空（如 Amane 不可用导致任务卡住）时到点照跑，避免演员无限期不补
            var waited = 0;
            while (await JobsPendingAsync(db) && waited < ActorAutoScrapeMaxQueueWaitSec)
            {
                await Task.Delay(2000);
                waited += 2;
            }
            var batch = TakeActorPendingBatch(ActorAutoScrapeConcurrency);
            if (batch.Count == 0) return;
            await Task.WhenAll(batch.Select(async name =>
            {
                if (!_actorAutoScrapeInFlight.TryAdd(name, 0)) return;
                try
                {
                    var r = await ScrapeActorByNameAsync(db, name, autoMode: true);
                    if (r.Ok) BumpMeta();
                }
                catch { }
                finally { _actorAutoScrapeInFlight.TryRemove(name, out _); }
            }));
        }
    }

    private static List<string> TakeActorPendingBatch(int max)
    {
        var list = new List<string>();
        while (list.Count < max && _actorAutoScrapeQueue.TryDequeue(out var name))
        {
            if (!_actorAutoScrapePending.TryRemove(name, out _)) continue;
            if (!_actorAutoScrapeInFlight.ContainsKey(name)) list.Add(name);
        }
        return list;
    }

    private static async Task<bool> JobsPendingAsync(Db db)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM scrape_jobs WHERE status IN('queued','running') LIMIT 1";
        return await cmd.ExecuteScalarAsync() is not null;
    }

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
            cmd.Parameters.AddWithValue("$series", fallback.Series);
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

    private static void BindInput(SqliteCommand cmd, MovieInput input)
    {
        cmd.Parameters.AddWithValue("$title", input.Title.Trim());
        var year = input.Year;
        if (year is null or 0 && input.ReleaseDate is { Length: >= 4 } rd
            && int.TryParse(rd[..4], out var ry) && ry is >= 1888 and <= 2100)
            year = ry;
        cmd.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$director", input.Director?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$cast", input.Cast?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$company", input.Company?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$series", input.Series?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$original_title", input.OriginalTitle?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$label", input.Label?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$source", input.Source?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$code", NormCode(input.Code));
        cmd.Parameters.AddWithValue("$release_date", input.ReleaseDate?.Trim() ?? "");
        cmd.Parameters.AddWithValue("$duration", input.Duration ?? 0);
        cmd.Parameters.AddWithValue("$rating", Math.Clamp(input.Rating, 0, 5));
        cmd.Parameters.AddWithValue("$review", input.Review ?? "");
        cmd.Parameters.AddWithValue("$comment", input.Comment ?? "");
        var poster = input.Poster?.Trim() ?? "";
        cmd.Parameters.AddWithValue("$poster", poster);
        cmd.Parameters.AddWithValue("$thumb", poster.StartsWith("/posters/") ? "" : poster);
    }

    private static long InsertMovie(SqliteConnection conn, MovieInput input, int? id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = id.HasValue
            ? """
              INSERT INTO movies(id,title,year,director,cast,company,series,original_title,label,source,code,release_date,duration,rating,review,comment,poster,thumb)
              VALUES($id,$title,$year,$director,$cast,$company,$series,$original_title,$label,$source,$code,$release_date,$duration,$rating,$review,$comment,$poster,$thumb);
              """
            : """
              INSERT INTO movies(title,year,director,cast,company,series,original_title,label,source,code,release_date,duration,rating,review,comment,poster,thumb)
              VALUES($title,$year,$director,$cast,$company,$series,$original_title,$label,$source,$code,$release_date,$duration,$rating,$review,$comment,$poster,$thumb)
              RETURNING id;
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

    internal static void ReplaceTags(SqliteConnection conn, int movieId, string[]? tags)
    {
        using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM movie_tags WHERE movie_id=$id";
        del.Parameters.AddWithValue("$id", movieId);
        del.ExecuteNonQuery();
        if (tags is null) return;
        foreach (var tag in NormalizeTags(conn, tags))
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT OR IGNORE INTO movie_tags(movie_id,tag) VALUES($id,$tag)";
            ins.Parameters.AddWithValue("$id", movieId);
            ins.Parameters.AddWithValue("$tag", tag);
            ins.ExecuteNonQuery();
            using var reg = conn.CreateCommand();
            reg.CommandText = "INSERT OR IGNORE INTO tags(name) VALUES($tag)";
            reg.Parameters.AddWithValue("$tag", tag);
            reg.ExecuteNonQuery();
        }
    }

    internal static Dictionary<string, (string[] Members, int Level)> LoadComposites(SqliteConnection conn)
    {
        var d = new Dictionary<string, (string[], int)>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, members, level FROM tag_composites ORDER BY name";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var members = (JsonSerializer.Deserialize<string[]>(r.GetString(1)) ?? [])
                .Select(NormTag).Where(m => m.Length > 0).Distinct().ToArray();
            d[NormTag(r.GetString(0))] = (members, r.GetInt32(2));
        }
        return d;
    }

    internal static List<string> ExpandTagNames(SqliteConnection conn, IEnumerable<string?> names)
    {
        var comps = LoadComposites(conn);
        var leaves = new List<string>();
        var seen = new HashSet<string>();
        void Walk(string name, HashSet<string> path)
        {
            name = NormTag(name);
            if (name.Length == 0 || !path.Add(name)) return;
            if (comps.TryGetValue(name, out var c))
                foreach (var m in c.Members) Walk(m, path);
            else if (seen.Add(name)) leaves.Add(name);
            path.Remove(name);
        }
        foreach (var n in names) Walk(n ?? "", new HashSet<string>());
        return leaves;
    }

    internal static bool BaseTagExists(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM tags WHERE name=$n COLLATE NOCASE UNION SELECT 1 FROM movie_tags WHERE tag=$n COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() is not null;
    }

    internal static void RemapCompositeMembers(SqliteConnection conn, Dictionary<string, string> map)
    {
        var comps = LoadComposites(conn);
        var empty = new List<string>();
        foreach (var (name, c) in comps)
        {
            var nm = c.Members.Select(m => map.TryGetValue(m, out var t) ? t : m).Select(NormTag).Distinct().ToArray();
            if (nm.SequenceEqual(c.Members)) continue;
            if (nm.Length == 0) { empty.Add(name); continue; }
            using var up = conn.CreateCommand();
            up.CommandText = "UPDATE tag_composites SET members=$m WHERE name=$n";
            up.Parameters.AddWithValue("$m", JsonSerializer.Serialize(nm));
            up.Parameters.AddWithValue("$n", name);
            up.ExecuteNonQuery();
        }
        if (empty.Count > 0) PruneComposites(conn, empty);
    }

    internal static void PruneComposites(SqliteConnection conn, List<string> removed)
    {
        var gone = new HashSet<string>(removed.Select(NormTag), StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var comps = LoadComposites(conn);
            var newly = new List<string>();
            foreach (var (name, c) in comps)
            {
                if (gone.Contains(name)) continue;
                var nm = c.Members.Where(m => !gone.Contains(m)).ToArray();
                if (nm.Length == c.Members.Length) continue;
                if (nm.Length == 0) { newly.Add(name); continue; }
                using var up = conn.CreateCommand();
                up.CommandText = "UPDATE tag_composites SET members=$m WHERE name=$n";
                up.Parameters.AddWithValue("$m", JsonSerializer.Serialize(nm));
                up.Parameters.AddWithValue("$n", name);
                up.ExecuteNonQuery();
            }
            if (newly.Count == 0) break;
            foreach (var n in newly) gone.Add(n);
        }
        foreach (var n in gone)
        {
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM tag_composites WHERE name=$n";
            del.Parameters.AddWithValue("$n", n);
            del.ExecuteNonQuery();
        }
    }

    private static (string WhereSql, List<SqliteParameter> Pars) BuildMovieFilter(SqliteConnection conn, string? q, string?[] tag, string? series, string? cast, string? label, double? minRate, int? year)
    {
        var where = new List<string> { "m.deleted_at IS NULL" };
        var pars = new List<SqliteParameter>();
        void Add(string cond, string name, object? value)
        {
            where.Add(cond);
            pars.Add(new SqliteParameter(name, value ?? DBNull.Value));
        }
        if (!string.IsNullOrWhiteSpace(q))
            Add("(m.title LIKE $q OR m.director LIKE $q OR m.cast LIKE $q OR m.company LIKE $q OR m.series LIKE $q OR m.review LIKE $q)", "$q", $"%{q.Trim()}%");
        if (tag is not null)
        {
            var ti = 0;
            foreach (var t in ExpandTagNames(conn, tag))
            {
                Add($"EXISTS(SELECT 1 FROM movie_tags t WHERE t.movie_id=m.id AND t.tag=$tg{ti})", $"$tg{ti}", t);
                ti++;
            }
        }
        if (!string.IsNullOrWhiteSpace(series))
            Add("m.series = $series", "$series", series);
        if (!string.IsNullOrWhiteSpace(cast))
            Add("m.cast LIKE $cast", "$cast", $"%{cast.Trim()}%");
        if (!string.IsNullOrWhiteSpace(label))
            Add("m.label = $label", "$label", label);
        if (minRate is > 0)
            Add("m.rating >= $minRate", "$minRate", minRate.Value);
        if (year.HasValue)
            Add("m.year = $year", "$year", year.Value);
        return (where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "", pars);
    }

    internal static IEnumerable<string> NormalizeTags(SqliteConnection conn, string[] tags)
    {
        var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source, target FROM tag_rules";
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rules[NormTag(r.GetString(0))] = NormTag(r.GetString(1));
        return tags.Select(NormTag)
            .Select(t => rules.TryGetValue(t, out var tgt) ? tgt : t)
            .Where(t => t.Length > 0)
            .Distinct();
    }

    internal static int ApplyTagRules(SqliteConnection conn, string[] sources, string target)
    {
        var n = 0;
        var t = NormTag(target);
        foreach (var raw in sources)
        {
            var s = NormTag(raw);
            if (s.Length == 0 || s == t) continue;
            using var mv = conn.CreateCommand();
            mv.CommandText = "UPDATE OR IGNORE movie_tags SET tag=$t WHERE tag=$s COLLATE NOCASE";
            mv.Parameters.AddWithValue("$t", t);
            mv.Parameters.AddWithValue("$s", s);
            n += mv.ExecuteNonQuery();
            using var del = conn.CreateCommand();
            del.CommandText = "DELETE FROM movie_tags WHERE tag=$s COLLATE NOCASE";
            del.Parameters.AddWithValue("$s", s);
            del.ExecuteNonQuery();
            using var mvGrp = conn.CreateCommand();
            mvGrp.CommandText = "INSERT OR IGNORE INTO tag_group(tag,grp) SELECT $t,grp FROM tag_group WHERE tag=$s COLLATE NOCASE; DELETE FROM tag_group WHERE tag=$s COLLATE NOCASE";
            mvGrp.Parameters.AddWithValue("$t", t);
            mvGrp.Parameters.AddWithValue("$s", s);
            mvGrp.ExecuteNonQuery();
            using var mvReg = conn.CreateCommand();
            mvReg.CommandText = "INSERT OR IGNORE INTO tags(name) SELECT $t FROM tags WHERE name=$s COLLATE NOCASE; DELETE FROM tags WHERE name=$s COLLATE NOCASE";
            mvReg.Parameters.AddWithValue("$t", t);
            mvReg.Parameters.AddWithValue("$s", s);
            mvReg.ExecuteNonQuery();
            using var rule = conn.CreateCommand();
            rule.CommandText = "INSERT OR REPLACE INTO tag_rules(source,target) VALUES($s,$t)";
            rule.Parameters.AddWithValue("$t", t);
            rule.Parameters.AddWithValue("$s", s);
            rule.ExecuteNonQuery();
            using var rechain = conn.CreateCommand();
            rechain.CommandText = "UPDATE tag_rules SET target=$t WHERE target=$s COLLATE NOCASE AND source<>$s";
            rechain.Parameters.AddWithValue("$t", t);
            rechain.Parameters.AddWithValue("$s", s);
            rechain.ExecuteNonQuery();
        }
        return n;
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
                r.GetString(r.GetOrdinal("code")),
                r.GetString(r.GetOrdinal("release_date")),
                r.GetInt32(r.GetOrdinal("duration")),
                r.GetDouble(r.GetOrdinal("rating")),
                r.GetString(r.GetOrdinal("review")),
                r.GetString(r.GetOrdinal("poster")),
                r.GetString(r.GetOrdinal("thumb")),
                [],
                r.GetString(r.GetOrdinal("created_at")),
                [],
                r.GetString(r.GetOrdinal("original_title")),
                r.GetString(r.GetOrdinal("label")),
                r.GetString(r.GetOrdinal("source")),
                r.GetString(r.GetOrdinal("comment")),
                r.IsDBNull(r.GetOrdinal("crop_x")) ? null : r.GetDouble(r.GetOrdinal("crop_x")),
                r.IsDBNull(r.GetOrdinal("crop_w")) ? null : r.GetDouble(r.GetOrdinal("crop_w"))));
        }
        r.Close();
        if (list.Count == 0) return list;
        var names = new string[list.Count];
        for (var i = 0; i < list.Count; i++) names[i] = "$id" + i;
        var inSql = string.Join(",", names);
        var tagsByMovie = new Dictionary<int, List<string>>();
        using (var tagCmd = conn.CreateCommand())
        {
            tagCmd.CommandText = $"SELECT movie_id, tag FROM movie_tags WHERE movie_id IN ({inSql}) ORDER BY tag";
            for (var i = 0; i < list.Count; i++) tagCmd.Parameters.AddWithValue(names[i], list[i].Id);
            using var tr = tagCmd.ExecuteReader();
            while (tr.Read())
            {
                var mid = tr.GetInt32(0);
                if (!tagsByMovie.TryGetValue(mid, out var tl)) tagsByMovie[mid] = tl = new List<string>();
                tl.Add(tr.GetString(1));
            }
        }
        var attByMovie = new Dictionary<int, List<AttachmentDto>>();
        using (var attCmd = conn.CreateCommand())
        {
            attCmd.CommandText = $"SELECT id,movie_id,kind,path,sort,source_url FROM attachments WHERE movie_id IN ({inSql}) ORDER BY sort, id";
            for (var i = 0; i < list.Count; i++) attCmd.Parameters.AddWithValue(names[i], list[i].Id);
            using var ar = attCmd.ExecuteReader();
            while (ar.Read())
            {
                var mid = ar.GetInt32(1);
                if (!attByMovie.TryGetValue(mid, out var al)) attByMovie[mid] = al = new List<AttachmentDto>();
                al.Add(new AttachmentDto(ar.GetInt32(0), mid, ar.GetString(2), ar.GetString(3), ar.GetInt32(4), ar.GetString(5)));
            }
        }
        for (var i = 0; i < list.Count; i++)
            list[i] = list[i] with
            {
                Tags = tagsByMovie.TryGetValue(list[i].Id, out var tl) ? tl.ToArray() : [],
                Attachments = attByMovie.TryGetValue(list[i].Id, out var al) ? al.ToArray() : []
            };
        return list;
    }

    private static AttachmentDto[] ReadAttachments(SqliteConnection conn, int movieId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id,movie_id,kind,path,sort,source_url FROM attachments WHERE movie_id=$id ORDER BY sort, id";
        cmd.Parameters.AddWithValue("$id", movieId);
        var list = new List<AttachmentDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new AttachmentDto(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5)));
        return list.ToArray();
    }

    private static MovieDto? GetMovie(SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT m.* FROM movies m WHERE m.id=$id AND m.deleted_at IS NULL";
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

    internal static void MakeThumbnail(string source, string dest, double? cropX = null, double? cropW = null)
    {
        // ImageSharp 解码（支持 webp，GDI+ 不支持）；输出行为与原 GDI+ 版一致
        using var img = SixLabors.ImageSharp.Image.Load<Rgba32>(source);
        // 裁切只做横向：有自定义窗口（单片覆盖或前缀规则）按窗口取；否则完整封面（宽高比≥1.2）默认取右侧 0.46 宽（ABP-340 标准），竖版不裁
        double ratio, xStart;
        if (cropW is > 0 and <= 1)
        {
            ratio = cropW.Value;
            xStart = Math.Clamp(cropX ?? 1 - ratio, 0, 1 - ratio);
        }
        else
        {
            ratio = img.Width * 5 >= img.Height * 6 ? 0.46 : 1.0;
            xStart = 1 - ratio;
        }
        var fw = Math.Clamp((int)Math.Round(img.Width * ratio), 1, img.Width);
        var left = Math.Clamp((int)Math.Round(img.Width * xStart), 0, img.Width - fw);
        // 小 cover 宽度统一为 ABP-340 标准（800×0.46=368），高度按裁切窗口等比；
        // 高度不足 536（卡片标准高）时补白到 368x536、垂直居中，避免前端 cover 放大
        var width = 368;
        var height = (int)Math.Round(img.Height * (double)width / fw);
        var canvasH = Math.Max(height, 536);
        img.Mutate(ctx =>
        {
            if (fw < img.Width) ctx.Crop(new Rectangle(left, 0, fw, img.Height));
            // Pad 模式：等比缩放进 368xcanvasH、不足处白底填充、垂直居中，等价原两段式 DrawImage
            ctx.Resize(new ResizeOptions
            {
                Mode = ResizeMode.Pad,
                Size = new Size(width, canvasH),
                PadColor = Color.White,
                Position = AnchorPositionMode.Center,
                Sampler = KnownResamplers.Bicubic
            });
        });
        img.SaveAsJpeg(dest, new JpegEncoder { Quality = 82 });
    }

    // 读取前缀裁切规则（settings cover_crop）：兼容旧数字格式（视为右对齐）与 {w,x} 对象格式
    internal static Dictionary<string, (double X, double W)> LoadCropRules(Db db)
    {
        var result = new Dictionary<string, (double, double)>();
        Dictionary<string, JsonElement> raw;
        try { raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(db.GetSetting(CoverCropKey, "{}")) ?? []; }
        catch { return result; }
        foreach (var (prefix, el) in raw)
        {
            var p = (prefix ?? "").Trim().ToUpperInvariant();
            if (p.Length == 0) continue;
            try
            {
                if (el.ValueKind == JsonValueKind.Number)
                {
                    var v = el.GetDouble();
                    if (v > 0 && v <= 1) result[p] = (1 - v, v);
                }
                else if (el.ValueKind == JsonValueKind.Object)
                {
                    var w = el.TryGetProperty("w", out var wEl) ? wEl.GetDouble() : 0;
                    if (w <= 0 || w > 1) continue;
                    var x = el.TryGetProperty("x", out var xEl) && xEl.ValueKind == JsonValueKind.Number ? xEl.GetDouble() : 1 - w;
                    x = Math.Clamp(x, 0, 1 - w);
                    result[p] = (x, w);
                }
            }
            catch { }
        }
        return result;
    }

    // 番号前缀规则：最长前缀优先，大小写不敏感；无匹配返回 null（走默认启发式）
    internal static (double X, double W)? PrefixCropFor(Db db, string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        if (c.Length == 0) return null;
        (double X, double W)? best = null;
        var bestLen = 0;
        foreach (var (prefix, crop) in LoadCropRules(db))
        {
            if (prefix.Length <= bestLen || !c.StartsWith(prefix, StringComparison.Ordinal)) continue;
            best = crop;
            bestLen = prefix.Length;
        }
        return best;
    }

    // 生效裁切：单片覆盖 > 前缀规则 > null（默认启发式）
    internal static (double X, double W)? EffectiveCrop(double? movieX, double? movieW, Db db, string? code)
    {
        if (movieW is > 0 and <= 1)
            return (Math.Clamp(movieX ?? 1 - movieW.Value, 0, 1 - movieW.Value), movieW.Value);
        return PrefixCropFor(db, code);
    }

    private static string? PosterPathFromUrl(string url)
    {
        if (!url.StartsWith("/posters/")) return null;
        return Path.Combine(PostersDirStatic, url["/posters/".Length..].Replace('/', Path.DirectorySeparatorChar));
    }

    // 仅当本地头像文件确实存在时才返回其 URL，否则返回空（避免渲染破图）
    private static string LocalAvatarOrEmpty(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var p = PosterPathFromUrl(url);
        return p is not null && File.Exists(p) ? url : "";
    }
}

internal static class GfriendsIndex
{
    private static Dictionary<string, string>? _index;
    private static readonly object _lock = new();
    private const string CdnBase = "https://raw.githubusercontent.com/gfriends/gfriends/master/Content/";
    private const string FiletreeUrl = "https://raw.githubusercontent.com/gfriends/gfriends/master/Filetree.json";

    private static string CachePath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "gfriends-filetree.json");

    public static bool CacheExists => File.Exists(CachePath);

    public static string? Lookup(string actorName)
    {
        var idx = _index;
        if (idx is null)
        {
            lock (_lock)
            {
                _index ??= LoadFromCache();
                idx = _index;
            }
        }
        if (idx is null || idx.Count == 0) return null;
        return idx.TryGetValue(actorName, out var url) ? url : null;
    }

    public static async Task<(int count, string? error)> RefreshAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Add("User-Agent", "MovieLibrary/1.0");
            var json = await http.GetStringAsync(FiletreeUrl);
            await File.WriteAllTextAsync(CachePath, json, Encoding.UTF8);
            var idx = Parse(json);
            lock (_lock) { _index = idx; }
            return (idx.Count, null);
        }
        catch (Exception ex)
        {
            return (0, ex.Message);
        }
    }

    private static Dictionary<string, string>? LoadFromCache()
    {
        if (!File.Exists(CachePath)) return null;
        try
        {
            var json = File.ReadAllText(CachePath, Encoding.UTF8);
            return Parse(json);
        }
        catch { return null; }
    }

    private static Dictionary<string, string> Parse(string json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Content", out var content)) return result;
        foreach (var company in content.EnumerateObject())
        {
            foreach (var file in company.Value.EnumerateObject())
            {
                var key = file.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    ? file.Name[..^4] : file.Name;
                var value = file.Value.GetString() ?? file.Name;
                var qIdx = value.IndexOf('?');
                var path = qIdx >= 0 ? value[..qIdx] : value;
                var query = qIdx >= 0 ? value[qIdx..] : "";
                var url = CdnBase + Uri.EscapeDataString(company.Name) + "/" + Uri.EscapeDataString(path) + query;
                result[key] = url;
            }
        }
        return result;
    }
}