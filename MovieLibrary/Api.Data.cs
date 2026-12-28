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
    private static void BindInput(SqliteConnection conn, SqliteCommand cmd, MovieInput input)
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
        cmd.Parameters.AddWithValue("$series", MapSeries(conn, input.Series));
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
        BindInput(conn, cmd, input);
        if (id.HasValue)
        {
            cmd.Parameters.AddWithValue("$id", id.Value);
            cmd.ExecuteNonQuery();
            ReplaceTags(conn, id.Value, input.Tags);
            ReplaceActors(conn, id.Value, input.Cast);
            return id.Value;
        }
        var newId = Convert.ToInt64(cmd.ExecuteScalar());
        ReplaceTags(conn, (int)newId, input.Tags);
        ReplaceActors(conn, (int)newId, input.Cast);
        return newId;
    }

    // ── 演员关联表 ────────────────────────────────────────────────────────────
    // movies.cast 保留为显示用的冗余字符串（顺序即署名顺序），检索与聚合一律走 movie_actors。
    // 分隔符与旧的 C# split 聚合保持同一套，回填后 facet 计数不会跳变。
    private static readonly char[] CastSeparators = ['/', '、', ',', '，', ' '];

    internal static string[] SplitCastNames(string? cast) =>
        (cast ?? "").Split(CastSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(n => n.Trim()).Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // 字段锁存储与 actor_info.locked_fields 同构：JSON 数组字符串，容忍空串与损坏值
    internal static string[] ParseLocks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json)?.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct().ToArray() ?? []; }
        catch { return []; }
    }

    // 可锁字段名单：键名与前端表单字段一致。rating/review/comment 不在其中——
    // 刮削写回本来就保留这三个值，锁了是空操作，列出来只会让用户误以为它们有被覆盖的风险。
    internal static readonly HashSet<string> MovieLockableFields = new(StringComparer.Ordinal)
    {
        "title", "year", "director", "cast", "company", "series",
        "originalTitle", "label", "source", "code", "releaseDate", "duration", "tags"
    };

    // 演员别名表（P2-1）：alias → canonical。合并演员时写入，之后所有关联表写入都在这里归一，
    // 站点再刮回旧艺名也会收敛到规范名。链式别名在写入侧已被压平（合并时重链），读取侧仍限深防御脏数据。
    internal static Dictionary<string, string> LoadAliasMap(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT alias, canonical FROM actor_aliases";
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetString(1);
        return map;
    }

    internal static string ResolveAlias(Dictionary<string, string> map, string name)
    {
        var cur = name;
        for (var i = 0; i < 5 && map.TryGetValue(cur, out var next) && !string.Equals(next, cur, StringComparison.OrdinalIgnoreCase); i++)
            cur = next;
        return cur;
    }

    internal static void ReplaceActors(SqliteConnection conn, int movieId, string? cast)
    {
        using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM movie_actors WHERE movie_id=$id";
        del.Parameters.AddWithValue("$id", movieId);
        del.ExecuteNonQuery();
        var names = SplitCastNames(cast);
        if (names.Length == 0) return;
        var aliases = LoadAliasMap(conn);
        if (aliases.Count > 0)
            names = names.Select(n => ResolveAlias(aliases, n))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        using var ins = conn.CreateCommand();
        ins.CommandText = "INSERT OR IGNORE INTO movie_actors(movie_id,name,sort) VALUES($id,$n,$s)";
        ins.Parameters.AddWithValue("$id", movieId);
        var pName = ins.Parameters.Add("$n", SqliteType.Text);
        var pSort = ins.Parameters.Add("$s", SqliteType.Integer);
        for (var i = 0; i < names.Length; i++)
        {
            pName.Value = names[i];
            pSort.Value = i;
            ins.ExecuteNonQuery();
        }
    }

    // 一次性回填：SQLite 没有 split 函数，只能在 C# 侧拆；settings 标记避免每次启动重扫万级库。
    // 不包事务：逐条自动提交虽然慢些，但这是一次性迁移，而回填失败绝不能把整个应用挡在启动之外
    // （万级库下包一个大事务还会让首启卡住数秒且失败即全丢）。
    internal static void BackfillMovieActors(Db db)
    {
        try
        {
            if (db.GetSetting(MovieActorsBackfillKey, "") == "1") return;
            var pairs = new List<(int Id, string Cast)>();
            using (var conn = db.Open())
            using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT id, cast FROM movies WHERE deleted_at IS NULL AND cast <> ''";
                using var r = c.ExecuteReader();
                while (r.Read()) pairs.Add((r.GetInt32(0), r.GetString(1)));
            }
            if (pairs.Count == 0) { db.SetSetting(MovieActorsBackfillKey, "1"); return; }
            using (var conn = db.Open())
                foreach (var (id, cast) in pairs) ReplaceActors(conn, id, cast);
            db.SetSetting(MovieActorsBackfillKey, "1");
            Log.Info($"演员关联表回填完成：{pairs.Count} 部影片");
        }
        catch (Exception ex)
        {
            // 标记不写，下次启动重试；演员检索会暂时空掉，但主程序必须能起来
            Log.Error("演员关联表回填失败，将在下次启动重试", ex);
        }
    }

    private const string MovieActorsBackfillKey = "movie_actors_backfilled";

    internal static void ReplaceTags(SqliteConnection conn, int movieId, string[]? tags)
    {
        using var del = conn.CreateCommand();
        // 隐藏标签不出现在前端提交里，删旧行时必须跳过，否则保存影片会连带抹掉隐藏关联
        del.CommandText = """
            DELETE FROM movie_tags WHERE movie_id=$id
              AND NOT EXISTS(SELECT 1 FROM tag_hidden h WHERE h.name = movie_tags.tag)
            """;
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

    // 区间参数全空时返回 null，让 BuildMovieFilter 不必为「没配任何区间」的常见请求多走一层判断
    internal static MovieRanges? RangesOf(double? maxRate, int? yearFrom, int? yearTo, int? minDur, int? maxDur, bool? noPoster, bool? noMeta)
    {
        var r = new MovieRanges(maxRate, yearFrom, yearTo, minDur, maxDur, noPoster ?? false, noMeta ?? false);
        return r is { MaxRate: null, YearFrom: null, YearTo: null, MinDur: null, MaxDur: null, NoPoster: false, NoMeta: false } ? null : r;
    }

    private static (string WhereSql, List<SqliteParameter> Pars) BuildMovieFilter(SqliteConnection conn, string? q, string?[] tag, string? series, string? cast, string? label, double? minRate, string? company = null, MovieRanges? ranges = null)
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
        // 演员筛选走关联表精确匹配，与 /api/meta 的 facet 计数同口径；
        // 旧的 m.cast LIKE '%name%' 会子串误命中（短名被长名包含）且走不了索引
        if (!string.IsNullOrWhiteSpace(cast))
            Add("EXISTS(SELECT 1 FROM movie_actors a WHERE a.movie_id=m.id AND a.name=$cast)", "$cast", cast.Trim());
        if (!string.IsNullOrWhiteSpace(label))
            Add("m.label = $label", "$label", label);
        if (!string.IsNullOrWhiteSpace(company))
            Add("m.company = $company", "$company", company);
        if (minRate is > 0)
            Add("m.rating >= $minRate", "$minRate", minRate.Value);
        if (ranges is { } rg)
        {
            if (rg.MaxRate is > 0)
                Add("m.rating <= $maxRate", "$maxRate", rg.MaxRate.Value);
            // 年份/时长都是区间：万级库下「全部年份」的单值下拉要滚几千项，区间才用得动
            if (rg.YearFrom is > 0)
                Add("m.year >= $yearFrom", "$yearFrom", rg.YearFrom.Value);
            if (rg.YearTo is > 0)
                Add("m.year <= $yearTo", "$yearTo", rg.YearTo.Value);
            if (rg.MinDur is > 0)
                Add("m.duration >= $minDur", "$minDur", rg.MinDur.Value);
            if (rg.MaxDur is > 0)
                Add("m.duration <= $maxDur", "$maxDur", rg.MaxDur.Value);
            // 维护型筛选：日常扩库最需要的是「哪些还没刮全」，找出来才能批量补刮
            if (rg.NoPoster)
                where.Add("m.poster = ''");
            if (rg.NoMeta)
                where.Add("(m.duration = 0 OR m.release_date = '')");
        }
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

    // 系列改名规则：与标签规则同构，但系列名保留原始大小写，仅按大小写不敏感匹配
    internal static Dictionary<string, string> LoadSeriesRules(SqliteConnection conn)
    {
        var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source, target FROM series_rules";
        using var r = cmd.ExecuteReader();
        while (r.Read()) rules[r.GetString(0).Trim()] = r.GetString(1).Trim();
        return rules;
    }

    internal static string MapSeries(SqliteConnection conn, string? name, Dictionary<string, string>? rules = null)
    {
        var s = name?.Trim() ?? "";
        if (s.Length == 0) return "";
        rules ??= LoadSeriesRules(conn);
        return rules.TryGetValue(s, out var t) ? t : s;
    }

    internal static int ApplySeriesRules(SqliteConnection conn, string source, string target)
    {
        var s = source.Trim();
        var t = target.Trim();
        if (s.Length == 0 || s == t) return 0;
        // 存量改名保持原来的大小写敏感匹配，只有今后导入的映射按大小写不敏感走规则表
        using var mv = conn.CreateCommand();
        mv.CommandText = "UPDATE movies SET series=$t WHERE series=$s";
        mv.Parameters.AddWithValue("$t", t);
        mv.Parameters.AddWithValue("$s", s);
        var n = mv.ExecuteNonQuery();
        using var rule = conn.CreateCommand();
        rule.CommandText = "INSERT OR REPLACE INTO series_rules(source,target) VALUES($s,$t)";
        rule.Parameters.AddWithValue("$t", t);
        rule.Parameters.AddWithValue("$s", s);
        rule.ExecuteNonQuery();
        // 原先指向旧名的规则重链到新名，避免规则链断裂
        using var rechain = conn.CreateCommand();
        rechain.CommandText = "UPDATE series_rules SET target=$t WHERE target=$s AND source<>$s";
        rechain.Parameters.AddWithValue("$t", t);
        rechain.Parameters.AddWithValue("$s", s);
        rechain.ExecuteNonQuery();
        return n;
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
                r.IsDBNull(r.GetOrdinal("crop_w")) ? null : r.GetDouble(r.GetOrdinal("crop_w")),
                r.IsDBNull(r.GetOrdinal("crop_rot")) ? null : r.GetInt32(r.GetOrdinal("crop_rot")),
                ParseLocks(r.GetString(r.GetOrdinal("locked_fields"))),
                ParsePendingList(r.GetString(r.GetOrdinal("pending_samples"))).Length));
        }
        r.Close();
        if (list.Count == 0) return list;
        var names = new string[list.Count];
        for (var i = 0; i < list.Count; i++) names[i] = "$id" + i;
        var inSql = string.Join(",", names);
        var tagsByMovie = new Dictionary<int, List<string>>();
        using (var tagCmd = conn.CreateCommand())
        {
            tagCmd.CommandText = $"""
                SELECT movie_id, tag FROM movie_tags
                WHERE movie_id IN ({inSql})
                  AND NOT EXISTS(SELECT 1 FROM tag_hidden h WHERE h.name = movie_tags.tag)
                ORDER BY tag
                """;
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

    // 解码像素上限：ImageSharp 2.x 无内建限制，超大图（解压炸弹）在分配像素缓冲前先按头部尺寸拒绝，避免内存膨胀
    private const long MaxDecodePixels = 40_000_000; // 40MP

    // 缩略图恒为 JPEG 编码，文件名统一用 .jpg 扩展名，避免沿用源图扩展名（如 .webp）造成扩展名与实际编码不符
    internal static string ThumbNameFor(string posterFileName) =>
        "thumb_" + Path.ChangeExtension(posterFileName, ".jpg");

    // 图片带一年强缓存，裁切重生成必须落在浏览器从未见过的文件名上：
    // 标准名只用一次，之后 _rN 单调递增，不复用可能已被缓存的旧名。
    // ===== 全局重生成小 cover：后台任务 + 进度上报 =====
    // 万级库下要串行重算约 14000 张缩略图，同步做会让 POST /api/cover-crop/regen 阻塞数分钟
    // （前端把超时放到 600s 也只是把阻塞转嫁给用户）。改为后台任务：POST 立即返回 total，
    // 进度由 GET /api/cover-crop/regen/status 轮询；重复 POST 不会叠加第二个任务。
    private static int _regenRunning, _regenTotal, _regenDone, _regenFailed, _regenLastCount;
    private static string _regenStartedAt = "", _regenFinishedAt = "";

    internal static object RegenStatus => new
    {
        running = System.Threading.Volatile.Read(ref _regenRunning) == 1,
        total = _regenTotal,
        done = _regenDone,
        failed = _regenFailed,
        lastCount = _regenLastCount,
        startedAt = _regenStartedAt,
        finishedAt = _regenFinishedAt,
    };

    internal static (bool started, int total) StartRegenThumbs(Db db)
    {
        var rows = new List<(int id, string code, string poster, string thumb, double? cx, double? cw, int? cr)>();
        using (var conn = db.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id,code,poster,thumb,crop_x,crop_w,crop_rot FROM movies WHERE deleted_at IS NULL AND poster<>'' AND thumb<>''";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetDouble(4), r.IsDBNull(5) ? null : r.GetDouble(5),
                r.IsDBNull(6) ? null : r.GetInt32(6)));
        }
        if (System.Threading.Interlocked.CompareExchange(ref _regenRunning, 1, 0) != 0)
            return (false, System.Threading.Volatile.Read(ref _regenTotal));
        _regenTotal = rows.Count;
        _regenDone = 0;
        _regenFailed = 0;
        _regenStartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        _regenFinishedAt = "";
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var count = 0;
            try
            {
                // 自带连接：请求作用域的那个在 POST 返回后就没了
                using var conn = db.Open();
                foreach (var (id, code, poster, thumb, cx, cw, cr) in rows)
                {
                    System.Threading.Interlocked.Increment(ref _regenDone);
                    var src = PosterPathFromUrl(poster);
                    var old = PosterPathFromUrl(thumb);
                    if (src is null || old is null || !File.Exists(src)) continue;
                    if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(old), StringComparison.OrdinalIgnoreCase)) continue;
                    var dir = Path.GetDirectoryName(old);
                    if (dir is null) continue;
                    var ec = EffectiveCrop(cx, cw, cr, db, code);
                    // 与单片裁切同一套机制：/posters 带 immutable 长缓存，原地覆盖同名 thumb
                    // 浏览器永远不会刷新（全局重生成等于白做），并发读还会拿到半截 JPEG。
                    // 一律换新文件名、回写 movies.thumb、再删旧 thumb。
                    var newName = ReserveThumbName(dir, Path.GetFileName(old));
                    try
                    {
                        MakeThumbnail(src, Path.Combine(dir, newName), ec.X, ec.W, ec.Rot);
                        using (var upd = conn.CreateCommand())
                        {
                            // 新 thumb 落在旧 thumb 同一目录（URL 前缀原样保留），与目录命名规则解耦
                            var urlDir = thumb.StartsWith("/posters/") ? thumb[..(thumb.LastIndexOf('/') + 1)] : $"/posters/{id}/";
                            upd.CommandText = "UPDATE movies SET thumb=$t WHERE id=$id";
                            upd.Parameters.AddWithValue("$t", urlDir + newName);
                            upd.Parameters.AddWithValue("$id", id);
                            upd.ExecuteNonQuery();
                        }
                        var oldName = Path.GetFileName(old);
                        if (!oldName.Equals(newName, StringComparison.OrdinalIgnoreCase)
                            && oldName.StartsWith("thumb_", StringComparison.OrdinalIgnoreCase))
                        { try { File.Delete(old); } catch { } }
                        count++;
                    }
                    catch { System.Threading.Interlocked.Increment(ref _regenFailed); }
                    // 每 32 张让出一次：后台任务不该把磁盘与 CPU 占满，前端还要正常刷页面
                    if ((_regenDone & 31) == 0) System.Threading.Thread.Sleep(1);
                }
            }
            catch (Exception ex) { Log.Error("全局重生成缩略图失败", ex); }
            finally
            {
                _regenLastCount = count;
                _regenFinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                System.Threading.Interlocked.Exchange(ref _regenRunning, 0);
                Log.Info($"全局重生成小 cover 完成：{count} 张（失败 {_regenFailed}，共 {_regenTotal}）");
            }
        });
        return (true, rows.Count);
    }

    internal static string ReserveThumbName(string dir, string currentThumbFileName)
    {
        var stem = Path.GetFileNameWithoutExtension(currentThumbFileName);
        var tail = stem.Length;
        var head = tail;
        while (head > 0 && char.IsDigit(stem[head - 1])) head--;
        var rev = 1;
        if (head < tail && head >= 2 && stem[head - 1] == 'r' && stem[head - 2] == '_'
            && int.TryParse(stem.AsSpan(head, tail - head), out var parsed)) { rev = parsed; head -= 2; }
        else head = tail;
        var baseStem = stem[..head];
        for (var n = rev + 1; n <= rev + 100; n++)
        {
            var cand = baseStem + "_r" + n + ".jpg";
            if (!File.Exists(Path.Combine(dir, cand))) return cand;
        }
        return currentThumbFileName;
    }

    // 封面归一基准（ABP-340 实测）：横向钉宽 800、竖向钉高 539，ABP-340 自身在两条规则下都是不动点
    internal const int CoverBaseW = 800;
    internal const int CoverBaseH = 539;

    // 返回封面源图的 64 位 dHash（旋转后、裁切前的完整画面）：调用侧存进 movies.phash 供查重。
    // 裁切窗口变化不影响 phash——比对的是封面内容本身，不是缩略图取景。
    internal static ulong MakeThumbnail(string source, string dest, double? cropX = null, double? cropW = null, int rot = 0)
    {
        // 先只读头部拿尺寸做上限校验，再解码像素（ImageSharp 支持 webp，GDI+ 不支持）
        var info = SixLabors.ImageSharp.Image.Identify(source);
        if (info is null || (long)info.Width * info.Height > MaxDecodePixels)
            throw new InvalidOperationException($"图片像素超过解码上限 {MaxDecodePixels}");
        using var img = SixLabors.ImageSharp.Image.Load<Rgba32>(source);
        // 旋转先于裁切：裁切窗口坐标相对旋转后的画面（前端预览同序）
        switch (NormRot(rot))
        {
            case 90: img.Mutate(ctx => ctx.Rotate(RotateMode.Rotate90)); break;
            case 180: img.Mutate(ctx => ctx.Rotate(RotateMode.Rotate180)); break;
            case 270: img.Mutate(ctx => ctx.Rotate(RotateMode.Rotate270)); break;
        }
        var phash = DHashFrom(img);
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
        // 小 cover 归一：裁切窗口横向（宽>高）按宽 800、否则按高 539，只缩放、不裁切、不补白；
        // 正方形窗口走高基准，小源图放大倍率更低
        int outW, outH;
        if (fw > img.Height)
        {
            outW = CoverBaseW;
            outH = (int)Math.Round(img.Height * (double)CoverBaseW / fw);
        }
        else
        {
            outH = CoverBaseH;
            outW = (int)Math.Round(fw * (double)CoverBaseH / img.Height);
        }
        img.Mutate(ctx =>
        {
            if (fw < img.Width) ctx.Crop(new Rectangle(left, 0, fw, img.Height));
            ctx.Resize(outW, outH, KnownResamplers.Bicubic);
        });
        img.SaveAsJpeg(dest, new JpegEncoder { Quality = 82 });
        return phash;
    }

    // 读取前缀裁切规则（settings cover_crop）：兼容旧数字格式（视为右对齐）与 {w,x,rot} 对象格式
    internal static Dictionary<string, (double X, double W, int Rot)> LoadCropRules(Db db)
    {
        var result = new Dictionary<string, (double, double, int)>();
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
                    if (v > 0 && v <= 1) result[p] = (1 - v, v, 0);
                }
                else if (el.ValueKind == JsonValueKind.Object)
                {
                    var w = el.TryGetProperty("w", out var wEl) ? wEl.GetDouble() : 0;
                    if (w <= 0 || w > 1) continue;
                    var x = el.TryGetProperty("x", out var xEl) && xEl.ValueKind == JsonValueKind.Number ? xEl.GetDouble() : 1 - w;
                    x = Math.Clamp(x, 0, 1 - w);
                    var rot = el.TryGetProperty("rot", out var rEl) && rEl.ValueKind == JsonValueKind.Number ? NormRot(rEl.GetInt32()) : 0;
                    result[p] = (x, w, rot);
                }
            }
            catch { }
        }
        return result;
    }

    // 番号前缀规则：最长前缀优先，大小写不敏感；无匹配返回 null（走默认启发式）
    internal static (double X, double W, int Rot)? PrefixCropFor(Db db, string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        if (c.Length == 0) return null;
        (double X, double W, int Rot)? best = null;
        var bestLen = 0;
        foreach (var (prefix, crop) in LoadCropRules(db))
        {
            if (prefix.Length <= bestLen || !c.StartsWith(prefix, StringComparison.Ordinal)) continue;
            best = crop;
            bestLen = prefix.Length;
        }
        return best;
    }

    internal static int NormRot(int? rot) => ((rot ?? 0) % 360 + 360) % 360;

    // 裁切解析：单片 > 前缀规则 > 默认启发式（启发式在 MakeThumbnail 内，此处 X/W 返回 null）。
    // 旋转同序：单片未设（null）回落规则 rot，显式 0 视为重置覆盖规则
    internal static (double? X, double? W, int Rot) EffectiveCrop(double? movieX, double? movieW, int? movieRot, Db db, string? code)
    {
        var rule = PrefixCropFor(db, code);
        var rot = movieRot is not null ? NormRot(movieRot) : rule?.Rot ?? 0;
        if (movieW is > 0 and <= 1)
            return (Math.Clamp(movieX ?? 1 - movieW.Value, 0, 1 - movieW.Value), movieW.Value, rot);
        if (rule is not null) return (rule.Value.X, rule.Value.W, rot);
        return (null, null, rot);
    }

    private static string? PosterPathFromUrl(string url)
    {
        if (!url.StartsWith("/posters/")) return null;
        return Path.Combine(PostersDirStatic, url["/posters/".Length..].Replace('/', Path.DirectorySeparatorChar));
    }

    // 头像 URL → 磁盘路径：新命名空间 /actors/ 为主，兼容迁移前的旧 /posters/actors/（含用户手动改库等场景）
    internal static string? AvatarPathFromUrl(string url)
    {
        if (url.StartsWith("/actors/"))
            return Path.Combine(ActorsDirStatic, url["/actors/".Length..].Replace('/', Path.DirectorySeparatorChar));
        return PosterPathFromUrl(url);
    }

    // 仅当本地头像文件确实存在时才返回其 URL，否则返回空（避免渲染破图）
    private static string LocalAvatarOrEmpty(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var p = AvatarPathFromUrl(url);
        return p is not null && File.Exists(p) ? url : "";
    }
}
