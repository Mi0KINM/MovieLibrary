using Microsoft.Data.Sqlite;

namespace MovieLibrary;

public sealed class Db
{
    private readonly string _connString;

    public Db(string path)
    {
        _connString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true
        }.ToString();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS movies(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                year INTEGER,
                director TEXT NOT NULL DEFAULT '',
                cast TEXT NOT NULL DEFAULT '',
                company TEXT NOT NULL DEFAULT '',
                series TEXT NOT NULL DEFAULT '',
                original_title TEXT NOT NULL DEFAULT '',
                label TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL DEFAULT '',
                code TEXT NOT NULL DEFAULT '',
                release_date TEXT NOT NULL DEFAULT '',
                duration INTEGER NOT NULL DEFAULT 0,
                rating REAL NOT NULL DEFAULT 0,
                review TEXT NOT NULL DEFAULT '',
                comment TEXT NOT NULL DEFAULT '',
                poster TEXT NOT NULL DEFAULT '',
                thumb TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE TABLE IF NOT EXISTS movie_tags(
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                tag TEXT NOT NULL,
                PRIMARY KEY(movie_id, tag)
            );
            CREATE TABLE IF NOT EXISTS attachments(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                kind TEXT NOT NULL,
                path TEXT NOT NULL,
                note TEXT NOT NULL DEFAULT '',
                source_url TEXT NOT NULL DEFAULT '',
                sort INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS settings(
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS tag_rules(
                source TEXT PRIMARY KEY,
                target TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tag_group(
                tag TEXT PRIMARY KEY,
                grp TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tags(
                name TEXT PRIMARY KEY
            );
            CREATE TABLE IF NOT EXISTS tag_composites(
                name TEXT PRIMARY KEY,
                members TEXT NOT NULL,
                level INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS actor_category(
                name TEXT PRIMARY KEY COLLATE NOCASE,
                cat TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS actor_info(
                name TEXT PRIMARY KEY COLLATE NOCASE,
                birthday TEXT NOT NULL DEFAULT '',
                height TEXT NOT NULL DEFAULT '',
                bust TEXT NOT NULL DEFAULT '',
                waist TEXT NOT NULL DEFAULT '',
                hip TEXT NOT NULL DEFAULT '',
                cup TEXT NOT NULL DEFAULT '',
                review TEXT NOT NULL DEFAULT '',
                aliases TEXT NOT NULL DEFAULT '',
                avatar TEXT NOT NULL DEFAULT '',
                gender TEXT NOT NULL DEFAULT '',
                birthplace TEXT NOT NULL DEFAULT '',
                overview TEXT NOT NULL DEFAULT '',
                provider_ids TEXT NOT NULL DEFAULT '',
                source_urls TEXT NOT NULL DEFAULT '',
                amane_id INTEGER,
                locked_fields TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS scrape_jobs(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                code TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'running',
                covers INTEGER NOT NULL DEFAULT 0,
                stills INTEGER NOT NULL DEFAULT 0,
                title TEXT NOT NULL DEFAULT '',
                message TEXT NOT NULL DEFAULT '',
                updated INTEGER NOT NULL DEFAULT 0,
                movie_id INTEGER,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime')),
                finished_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS import_jobs(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                root TEXT NOT NULL,
                folders TEXT NOT NULL DEFAULT '[]',
                status TEXT NOT NULL DEFAULT 'running',
                total INTEGER NOT NULL DEFAULT 0,
                done_count INTEGER NOT NULL DEFAULT 0,
                current TEXT NOT NULL DEFAULT '',
                message TEXT NOT NULL DEFAULT '',
                errors TEXT NOT NULL DEFAULT '[]',
                cancel INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime')),
                finished_at TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_movies_year ON movies(year);
            CREATE INDEX IF NOT EXISTS idx_movies_rating ON movies(rating);
            CREATE INDEX IF NOT EXISTS idx_movie_tags_tag ON movie_tags(tag);
            """;
        cmd.ExecuteNonQuery();
        using var jobReset = conn.CreateCommand();
        jobReset.CommandText = "UPDATE scrape_jobs SET status='fail', message='重启中断，可重试' WHERE status='running'";
        jobReset.ExecuteNonQuery();
        using var importReset = conn.CreateCommand();
        importReset.CommandText = "UPDATE import_jobs SET status='fail', message='重启中断，可重试', finished_at=datetime('now','localtime') WHERE status='running'";
        importReset.ExecuteNonQuery();
        using var backfill = conn.CreateCommand();
        backfill.CommandText = "INSERT OR IGNORE INTO tags(name) SELECT DISTINCT tag FROM movie_tags";
        backfill.ExecuteNonQuery();
        using var upperCode = conn.CreateCommand();
        upperCode.CommandText = "UPDATE movies SET code = UPPER(code) WHERE code <> '' AND code <> UPPER(code)";
        upperCode.ExecuteNonQuery();
        using var upperTag = conn.CreateCommand();
        upperTag.CommandText = """
            UPDATE OR IGNORE movie_tags SET tag = UPPER(tag) WHERE tag <> UPPER(tag);
            DELETE FROM movie_tags WHERE tag <> UPPER(tag);
            UPDATE OR IGNORE tags SET name = UPPER(name) WHERE name <> UPPER(name);
            DELETE FROM tags WHERE name <> UPPER(name);
            UPDATE OR IGNORE tag_group SET tag = UPPER(tag) WHERE tag <> UPPER(tag);
            DELETE FROM tag_group WHERE tag <> UPPER(tag);
            UPDATE OR IGNORE tag_rules SET source = UPPER(source) WHERE source <> UPPER(source);
            DELETE FROM tag_rules WHERE source <> UPPER(source);
            UPDATE tag_rules SET target = UPPER(target) WHERE target <> '' AND target <> UPPER(target);
            """;
        upperTag.ExecuteNonQuery();
        using var info = conn.CreateCommand();
        info.CommandText = "PRAGMA table_info(movies)";
        var cols = new HashSet<string>();
        using (var r = info.ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(1));
        foreach (var name in new[] { "cast", "company", "series", "code", "release_date", "original_title", "label", "source", "comment" })
            if (!cols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE movies ADD COLUMN {name} TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
            }
        if (!cols.Contains("duration"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN duration INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        foreach (var name in new[] { "crop_x", "crop_w" })
            if (!cols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE movies ADD COLUMN {name} REAL";
                alter.ExecuteNonQuery();
            }
        using var attInfo = conn.CreateCommand();
        attInfo.CommandText = "PRAGMA table_info(attachments)";
        var attCols = new HashSet<string>();
        using (var r = attInfo.ExecuteReader())
            while (r.Read()) attCols.Add(r.GetString(1));
        if (!attCols.Contains("source_url"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE attachments ADD COLUMN source_url TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        using var aiInfo = conn.CreateCommand();
        aiInfo.CommandText = "PRAGMA table_info(actor_info)";
        var aiCols = new HashSet<string>();
        using (var r = aiInfo.ExecuteReader())
            while (r.Read()) aiCols.Add(r.GetString(1));
        foreach (var name in new[] { "review", "aliases", "avatar", "gender", "birthplace", "overview", "provider_ids", "source_urls", "locked_fields" })
            if (!aiCols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE actor_info ADD COLUMN {name} TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
            }
        if (!aiCols.Contains("amane_id"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE actor_info ADD COLUMN amane_id INTEGER";
            alter.ExecuteNonQuery();
        }
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connString);
        conn.Open();
        return conn;
    }

    public string GetSetting(string key, string def = "")
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        var v = cmd.ExecuteScalar();
        return v is null || v is DBNull ? def : (string)v;
    }

    public void SetSetting(string key, string value)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value ?? "");
        cmd.ExecuteNonQuery();
    }
}

public record MovieInput(string Title, int? Year, string? Director, string? Cast, string? Company, string? Series, string? Code, string? ReleaseDate, int? Duration, double Rating, string? Review, string[]? Tags, string? Poster, string? OriginalTitle = null, string? Label = null, string? Source = null, string? Comment = null);

public record AttachmentDto(int Id, int MovieId, string Kind, string Path, int Sort, string SourceUrl = "");

public record MovieDto(int Id, string Title, int? Year, string Director, string Cast, string Company, string Series, string Code, string ReleaseDate, int Duration, double Rating, string Review, string Poster, string Thumb, string[] Tags, string CreatedAt, AttachmentDto[] Attachments, string OriginalTitle = "", string Label = "", string Source = "", string Comment = "", double? CropX = null, double? CropW = null);

public record TagRenameInput(string Source, string Target);

public record TagMergeInput(string[] Sources, string Target);

public record TagDeleteInput(string[] Tags);

public record CompositeAddInput(string Name, string[] Members);
public record CompositeDeleteInput(string[]? Names);
public record CropSpec(double W, double? X);
public record CoverCropInput(Dictionary<string, CropSpec>? Rules);
public record MovieCropInput(double? X, double? W);

public record TagAddInput(string Tag);

public record ActorCategoryInput(string Name, string Cat);

public record ActorInfoInput(string? Name, string? Birthday, string? Height, string? Bust, string? Waist, string? Hip, string? Cup, string? Review, string?[]? Aliases, string? Gender, string? Birthplace, string? Overview);

public record ActorLocksInput(string?[]? Fields);

public record ActorScrapeInput(int? AmaneId);

public record TagRuleDeleteInput(string? Source);

public record TagGroupInput(string?[] Tags, string? Grp);

public record TagGroupOrderInput(string[] Order);