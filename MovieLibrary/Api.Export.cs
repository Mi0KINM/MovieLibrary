using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

// 导出层：内部存储保持现状（时间戳文件名是 immutable 缓存设计的一部分），
// 规范化靠导出落地——影片包对齐文件夹导入格式（nfo + poster/thumb/still-NN），
// 整库数据包给迁移/备份/表格分析（library.json + library.csv + actors）。
// 两个核心 RunMovieExport / RunDataExport 是同步纯函数（Db 进、报告出），单测直调；
// StartExport 是后台任务壳（万级库复制几十万文件要数分钟，POST 不能同步等）。
public static partial class Api
{
    internal const int ExportSchemaVersion = 1;

    internal sealed class ExportReport
    {
        public int Exported, SkippedNoCode, NoPoster, NoMeta, Stills, Failed;
        public int Actors, Avatars, AvatarMissing;
        public List<string> SkippedSample { get; } = [];
        public List<string> FailedSample { get; } = [];
        public string Dir = "", Kind = "";
    }

    private static int _exportRunning, _exportTotal, _exportDone;
    private static string _exportKind = "", _exportDir = "", _exportStartedAt = "", _exportFinishedAt = "", _exportErr = "";
    private static ExportReport? _exportReport;

    internal static object ExportStatus => new
    {
        running = Volatile.Read(ref _exportRunning) == 1,
        kind = _exportKind,
        dir = _exportDir,
        total = _exportTotal,
        done = _exportDone,
        err = _exportErr,
        startedAt = _exportStartedAt,
        finishedAt = _exportFinishedAt,
        report = _exportReport is { } r ? new
        {
            exported = r.Exported,
            skippedNoCode = r.SkippedNoCode,
            skippedSample = r.SkippedSample,
            noPoster = r.NoPoster,
            noMeta = r.NoMeta,
            stills = r.Stills,
            failed = r.Failed,
            failedSample = r.FailedSample,
            actors = r.Actors,
            avatars = r.Avatars,
            avatarMissing = r.AvatarMissing,
        } : null,
    };

    internal static (bool started, int total, string dir, string? err) StartExport(Db db, string postersDir, string? dir, string kind)
    {
        var root = string.IsNullOrWhiteSpace(dir)
            ? Path.Combine(Directory.GetParent(postersDir.TrimEnd(Path.DirectorySeparatorChar))?.FullName ?? postersDir, "export")
            : dir.Trim();
        try { Directory.CreateDirectory(root); }
        catch (Exception ex) { return (false, 0, root, "无法创建导出目录：" + RootMsg(ex)); }
        root = Path.GetFullPath(root);
        if (Interlocked.CompareExchange(ref _exportRunning, 1, 0) != 0)
            return (false, Volatile.Read(ref _exportTotal), _exportDir, "已有导出任务在运行");

        var wantMovies = kind is "movies" or "all";
        var wantData = kind is "data" or "all";
        int total;
        try
        {
            using var conn = db.Open();
            total = CountActiveMovies(conn);
            if (wantData) total += CountActors(conn);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _exportRunning, 0);
            return (false, 0, root, "读取库失败：" + RootMsg(ex));
        }

        _exportKind = kind;
        _exportDir = root;
        _exportTotal = total;
        _exportDone = 0;
        _exportErr = "";
        _exportReport = null;
        _exportStartedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        _exportFinishedAt = "";
        _ = Task.Run(() =>
        {
            var report = new ExportReport { Dir = root, Kind = kind };
            void Tick() => Interlocked.Increment(ref _exportDone);
            try
            {
                if (wantMovies) RunMovieExport(db, postersDir, root, report, Tick);
                if (wantData) RunDataExport(db, postersDir, ActorsDirOf(postersDir), root, report, Tick);
                _exportFinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                Log.Info($"导出完成（{kind} → {root}）：影片 {report.Exported} 部、剧照 {report.Stills} 张、演员 {report.Actors} 人（头像 {report.Avatars}），" +
                    $"跳过无番号 {report.SkippedNoCode}，无封面 {report.NoPoster}，缺元数据 {report.NoMeta}，失败 {report.Failed}");
            }
            catch (Exception ex)
            {
                _exportErr = RootMsg(ex);
                _exportFinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                Log.Error("导出失败", ex);
            }
            finally
            {
                _exportReport = report;
                Interlocked.Exchange(ref _exportRunning, 0);
            }
        });
        return (true, total, root, null);
    }

    private static int CountActiveMovies(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE deleted_at IS NULL";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static int CountActors(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM actor_info";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // URL → 磁盘路径（不用 PosterPathFromUrl：它绑 PostersDirStatic，单测里没跑 Build）。
    // actorsDir 传入时额外识别头像新命名空间 /actors/（旧 /posters/actors/ 走 postersDir 分支天然兼容）
    private static string? FileFromUrl(string postersDir, string url, string? actorsDir = null)
    {
        if (actorsDir is not null && url.StartsWith("/actors/"))
            return Path.Combine(actorsDir, url["/actors/".Length..].Replace('/', Path.DirectorySeparatorChar));
        return url.StartsWith("/posters/")
            ? Path.Combine(postersDir, url["/posters/".Length..].Replace('/', Path.DirectorySeparatorChar))
            : null;
    }

    // ===== 建议一：影片导出 = nfo + 约定俗成文件名 =====
    // {番号}/movie.nfo + poster.jpg + thumb.jpg + still-NN.jpg + sources.json
    // nfo 与 TryParseNfo 完全对称（plot=review、genre=tags、studio=company、label、id=code、poster=封面文件名），
    // 导出的目录能被文件夹导入原样吃回去，也能被 Jellyfin/Emby/tMM 识别。
    internal static void RunMovieExport(Db db, string postersDir, string root, ExportReport report, Action tick)
    {
        using var conn = db.Open();
        var movies = new List<(int id, string title, string origTitle, int? year, string director, string company,
            string label, string series, string code, string releaseDate, int duration, double rating,
            string review, string poster, string thumb, string fieldSources)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id,title,original_title,year,director,company,label,series,code,release_date,duration,rating,review,poster,thumb,field_sources
                FROM movies WHERE deleted_at IS NULL ORDER BY code COLLATE NOCASE, id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                movies.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt32(3),
                    r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9),
                    r.GetInt32(10), r.GetDouble(11), r.GetString(12), r.GetString(13), r.GetString(14), r.GetString(15)));
        }
        var tagMap = GroupStrings(conn, "SELECT movie_id, tag FROM movie_tags ORDER BY tag");
        var actorMap = GroupStrings(conn, "SELECT movie_id, name FROM movie_actors ORDER BY sort, name");
        var attMap = new Dictionary<int, List<(string kind, string path, string note, string sourceUrl, int sort)>>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT movie_id, kind, path, note, source_url, sort FROM attachments ORDER BY sort, id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!attMap.TryGetValue(r.GetInt32(0), out var list)) attMap[r.GetInt32(0)] = list = [];
                list.Add((r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5)));
            }
        }

        foreach (var m in movies)
        {
            tick();
            try
            {
                if (m.code.Trim().Length == 0)
                {
                    // 建议三：无番号条目不导出（一堆 id 目录没意义），报告里单列提示先补刮
                    report.SkippedNoCode++;
                    if (report.SkippedSample.Count < 50) report.SkippedSample.Add($"#{m.id}《{m.title}》");
                    continue;
                }
                if (m.poster.Length == 0) report.NoPoster++;
                if (m.duration == 0 || m.releaseDate.Length == 0) report.NoMeta++;

                var dir = Path.Combine(root, PosterFolderOf(m.code, m.id));
                Directory.CreateDirectory(dir);
                ClearPreviousExport(dir);

                var posterSrc = FileFromUrl(postersDir, m.poster);
                string posterName = "";
                if (posterSrc is not null && File.Exists(posterSrc))
                {
                    posterName = "poster" + Path.GetExtension(posterSrc).ToLowerInvariant();
                    File.Copy(posterSrc, Path.Combine(dir, posterName), true);
                }
                else if (m.poster.Length > 0)
                {
                    report.NoPoster++;
                }

                var thumbSrc = FileFromUrl(postersDir, m.thumb);
                if (thumbSrc is not null && File.Exists(thumbSrc)
                    && (posterSrc is null || !string.Equals(Path.GetFullPath(thumbSrc), Path.GetFullPath(posterSrc), StringComparison.OrdinalIgnoreCase)))
                    File.Copy(thumbSrc, Path.Combine(dir, "thumb" + Path.GetExtension(thumbSrc).ToLowerInvariant()), true);

                var atts = attMap.GetValueOrDefault(m.id) ?? [];
                var stillEntries = new List<object>();
                var n = 0;
                foreach (var a in atts)
                {
                    var src = FileFromUrl(postersDir, a.path);
                    if (src is null || !File.Exists(src)) continue;
                    n++;
                    var name = $"still-{n:00}" + Path.GetExtension(src).ToLowerInvariant();
                    File.Copy(src, Path.Combine(dir, name), true);
                    report.Stills++;
                    stillEntries.Add(new { file = name, sort = a.sort, sourceUrl = a.sourceUrl, note = a.note, internalPath = a.path });
                }

                var tags = tagMap.GetValueOrDefault(m.id) ?? [];
                var actors = actorMap.GetValueOrDefault(m.id) ?? [];
                File.WriteAllText(Path.Combine(dir, "movie.nfo"), BuildNfo(m, tags, actors, posterName), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(dir, "sources.json"), JsonSerializer.Serialize(new
                {
                    code = m.code,
                    exportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    poster = new { file = posterName, internalPath = m.poster },
                    fieldSources = LenientJson(m.fieldSources),
                    stills = stillEntries,
                }, ExportJsonOpts), new UTF8Encoding(false));
                report.Exported++;
            }
            catch (Exception ex)
            {
                report.Failed++;
                if (report.FailedSample.Count < 20) report.FailedSample.Add($"{m.code}(#{m.id}): {RootMsg(ex)}");
                Log.Error($"导出影片 #{m.id} {m.code} 失败", ex);
            }
        }
    }

    // 人类可读导出：中文直出而不是 \uXXXX 转义（写本地文件，不是嵌 HTML，无需保守转义）
    private static readonly JsonSerializerOptions ExportJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // 只清上一轮导出的自有命名模式，不动用户目录里的其它文件（导出目录可能指向既有资料夹）
    private static void ClearPreviousExport(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileName(f).ToLowerInvariant();
            if (name is "movie.nfo" or "sources.json" || name.StartsWith("poster.") || name.StartsWith("thumb.")
                || (name.StartsWith("still-") && name.Contains('.')))
                try { File.Delete(f); } catch { }
        }
    }

    private static string BuildNfo(
        (int id, string title, string origTitle, int? year, string director, string company, string label,
            string series, string code, string releaseDate, int duration, double rating, string review,
            string poster, string thumb, string fieldSources) m,
        List<string> tags, List<string> actors, string posterName)
    {
        var root = new XElement("movie");
        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) root.Add(new XElement(name, value));
        }
        Add("title", m.title);
        Add("originaltitle", m.origTitle);
        int? year = null;
        if (m.year is > 0) year = m.year;
        else if (m.releaseDate.Length >= 4 && int.TryParse(m.releaseDate[..4], out var ry) && ry > 0) year = ry;
        if (year is > 0) root.Add(new XElement("year", year.Value.ToString(CultureInfo.InvariantCulture)));
        Add("director", m.director);
        Add("id", m.code);
        Add("premiered", m.releaseDate);
        if (m.duration > 0) root.Add(new XElement("runtime", m.duration.ToString(CultureInfo.InvariantCulture)));
        if (m.rating > 0) root.Add(new XElement("rating", m.rating.ToString("0.0", CultureInfo.InvariantCulture)));
        Add("studio", m.company);
        Add("label", m.label);
        Add("series", m.series);
        Add("plot", m.review);
        foreach (var t in tags) root.Add(new XElement("genre", t));
        foreach (var a in actors) root.Add(new XElement("actor", new XElement("name", a)));
        if (posterName.Length > 0) root.Add(new XElement("poster", posterName));
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root).Declaration + Environment.NewLine + root;
    }

    // ===== 建议二：整库数据包（library.json + library.csv + actors.json + actors/{演员名}.jpg） =====
    internal static void RunDataExport(Db db, string postersDir, string actorsDir, string root, ExportReport report, Action tick)
    {
        using var conn = db.Open();
        var movieJson = new List<object>();
        var csv = new StringBuilder();
        csv.AppendLine("番号,标题,原始标题,演员,标签,系列,制作商,发行商,评分,时长(分),发行日,剧照数,添加时间");

        var tagMap = GroupStrings(conn, "SELECT movie_id, tag FROM movie_tags ORDER BY tag");
        var actorMap = GroupStrings(conn, "SELECT movie_id, name FROM movie_actors ORDER BY sort, name");
        var attMap = new Dictionary<int, List<object>>();
        var attCount = new Dictionary<int, int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT movie_id, kind, path, note, source_url, sort FROM attachments ORDER BY sort, id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var mid = r.GetInt32(0);
                if (!attMap.TryGetValue(mid, out var list)) attMap[mid] = list = [];
                list.Add(new { kind = r.GetString(1), path = r.GetString(2), note = r.GetString(3), sourceUrl = r.GetString(4), sort = r.GetInt32(5) });
                attCount[mid] = attCount.GetValueOrDefault(mid) + 1;
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id,title,original_title,year,director,"cast",company,label,series,source,code,release_date,duration,
                       rating,review,comment,poster,thumb,locked_fields,created_at
                FROM movies WHERE deleted_at IS NULL ORDER BY code COLLATE NOCASE, id
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                tick();
                var id = r.GetInt32(0);
                var tags = tagMap.GetValueOrDefault(id) ?? [];
                var actors = actorMap.GetValueOrDefault(id) ?? [];
                var atts = attMap.GetValueOrDefault(id) ?? [];
                movieJson.Add(new
                {
                    id,
                    title = r.GetString(1),
                    originalTitle = r.GetString(2),
                    year = r.IsDBNull(3) ? (int?)null : r.GetInt32(3),
                    director = r.GetString(4),
                    cast = r.GetString(5),
                    company = r.GetString(6),
                    label = r.GetString(7),
                    series = r.GetString(8),
                    source = r.GetString(9),
                    code = r.GetString(10),
                    releaseDate = r.GetString(11),
                    duration = r.GetInt32(12),
                    rating = r.GetDouble(13),
                    review = r.GetString(14),
                    comment = r.GetString(15),
                    poster = r.GetString(16),
                    thumb = r.GetString(17),
                    lockedFields = LenientJson(r.GetString(18)),
                    createdAt = r.GetString(19),
                    tags,
                    actors,
                    attachments = atts,
                });
                csv.Append(CsvCell(r.GetString(10))).Append(',')
                   .Append(CsvCell(r.GetString(1))).Append(',')
                   .Append(CsvCell(r.GetString(2))).Append(',')
                   .Append(CsvCell(string.Join(", ", actors))).Append(',')
                   .Append(CsvCell(string.Join(", ", tags))).Append(',')
                   .Append(CsvCell(r.GetString(8))).Append(',')
                   .Append(CsvCell(r.GetString(6))).Append(',')
                   .Append(CsvCell(r.GetString(7))).Append(',')
                   .Append(r.GetDouble(13).ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
                   .Append(r.GetInt32(12).ToString(CultureInfo.InvariantCulture)).Append(',')
                   .Append(CsvCell(r.GetString(11))).Append(',')
                   .Append(attCount.GetValueOrDefault(id).ToString(CultureInfo.InvariantCulture)).Append(',')
                   .Append(CsvCell(r.GetString(19))).AppendLine();
            }
        }

        // 演员：actor_info 全量 + 头像按可读名复制（内部是哈希式目录，导出时按 name 归一）
        var actorDir = Path.Combine(root, "actors");
        Directory.CreateDirectory(actorDir);
        var actorsJson = new List<object>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT a.name, a.amane_id, a.aliases, a.birthday, a.height, a.bust, a.waist, a.hip, a.cup,
                       a.gender, a.birthplace, a.overview, a.review, a.avatar, a.locked_fields,
                       IFNULL(c.cat, '')
                FROM actor_info a LEFT JOIN actor_category c ON c.name = a.name
                ORDER BY a.name COLLATE NOCASE
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                tick();
                var name = r.GetString(0);
                report.Actors++;
                string avatarFile = "";
                var avatarUrl = r.GetString(13);
                if (avatarUrl.Length > 0)
                {
                    var src = FileFromUrl(postersDir, avatarUrl, actorsDir);
                    if (src is not null && File.Exists(src))
                    {
                        var baseName = PosterFolderOf(name, 0);
                        var fileBase = baseName;
                        var dedupe = 2;
                        while (!usedNames.Add(fileBase)) fileBase = baseName + "_" + dedupe++;
                        avatarFile = fileBase + Path.GetExtension(src).ToLowerInvariant();
                        try
                        {
                            File.Copy(src, Path.Combine(actorDir, avatarFile), true);
                            report.Avatars++;
                        }
                        catch (Exception ex)
                        {
                            avatarFile = "";
                            Log.Error($"导出演员头像 {name} 失败", ex);
                        }
                    }
                    else report.AvatarMissing++;
                }
                actorsJson.Add(new
                {
                    name,
                    amaneId = r.IsDBNull(1) ? (long?)null : r.GetInt64(1),
                    aliases = SplitList(r.GetString(2)),
                    birthday = r.GetString(3),
                    height = r.GetString(4),
                    bust = r.GetString(5),
                    waist = r.GetString(6),
                    hip = r.GetString(7),
                    cup = r.GetString(8),
                    gender = r.GetString(9),
                    birthplace = r.GetString(10),
                    overview = r.GetString(11),
                    review = r.GetString(12),
                    avatar = avatarUrl,
                    avatarFile,
                    lockedFields = LenientJson(r.GetString(14)),
                    category = r.GetString(15),
                });
            }
        }

        var allTags = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM tags ORDER BY name COLLATE NOCASE";
            using var r = cmd.ExecuteReader();
            while (r.Read()) allTags.Add(r.GetString(0));
        }
        var composites = new List<object>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name, members, level FROM tag_composites ORDER BY name COLLATE NOCASE";
            using var r = cmd.ExecuteReader();
            while (r.Read()) composites.Add(new { name = r.GetString(0), members = SplitList(r.GetString(1)), level = r.GetInt32(2) });
        }

        File.WriteAllText(Path.Combine(root, "library.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = ExportSchemaVersion,
            exportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            counts = new { movies = movieJson.Count, actors = actorsJson.Count, tags = allTags.Count },
            movies = movieJson,
            tags = allTags,
            tagRules = ReadStringMap(conn, "SELECT source, target FROM tag_rules"),
            seriesRules = ReadStringMap(conn, "SELECT source, target FROM series_rules"),
            tagComposites = composites,
            actors = actorsJson,
        }, ExportJsonOpts), new UTF8Encoding(false));
        // CSV 带 BOM：Excel 直接双击打开时中文不乱码
        File.WriteAllText(Path.Combine(root, "library.csv"), csv.ToString(), new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(root, "actors.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = ExportSchemaVersion,
            exportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            actors = actorsJson,
        }, ExportJsonOpts), new UTF8Encoding(false));
    }

    private static Dictionary<int, List<string>> GroupStrings(SqliteConnection conn, string sql)
    {
        var map = new Dictionary<int, List<string>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!map.TryGetValue(r.GetInt32(0), out var list)) map[r.GetInt32(0)] = list = [];
            list.Add(r.GetString(1));
        }
        return map;
    }

    private static Dictionary<string, string> ReadStringMap(SqliteConnection conn, string sql)
    {
        var map = new Dictionary<string, string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetString(1);
        return map;
    }

    // JSON 列（locked_fields/field_sources/aliases）原样透传：损坏值降级为字符串而不是让整次导出炸掉
    private static object LenientJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try { return JsonSerializer.Deserialize<JsonElement>(raw); }
        catch { return raw; }
    }

    private static string[] SplitList(string raw)
    {
        var s = LenientJson(raw);
        if (s is JsonElement { ValueKind: JsonValueKind.Array } arr)
            return arr.EnumerateArray().Select(e => e.ToString()).Where(v => v.Length > 0).ToArray();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string CsvCell(string v) =>
        "\"" + v.Replace("\"", "\"\"") + "\"";

    public record ExportInput(string? Dir, string? Kind);
}
