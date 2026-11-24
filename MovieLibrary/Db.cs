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
                rating REAL NOT NULL DEFAULT 0,
                review TEXT NOT NULL DEFAULT '',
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
                sort INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_movies_year ON movies(year);
            CREATE INDEX IF NOT EXISTS idx_movies_rating ON movies(rating);
            CREATE INDEX IF NOT EXISTS idx_movie_tags_tag ON movie_tags(tag);
            """;
        cmd.ExecuteNonQuery();
        using var info = conn.CreateCommand();
        info.CommandText = "PRAGMA table_info(movies)";
        var cols = new HashSet<string>();
        using (var r = info.ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(1));
        foreach (var name in new[] { "cast", "company", "series" })
            if (!cols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE movies ADD COLUMN {name} TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
            }
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connString);
        conn.Open();
        return conn;
    }
}

public record MovieInput(string Title, int? Year, string? Director, string? Cast, string? Company, string? Series, double Rating, string? Review, string[]? Tags, string? Poster);

public record AttachmentDto(int Id, int MovieId, string Kind, string Path, int Sort);

public record MovieDto(int Id, string Title, int? Year, string Director, string Cast, string Company, string Series, double Rating, string Review, string Poster, string Thumb, string[] Tags, string CreatedAt, AttachmentDto[] Attachments);