using Microsoft.Data.Sqlite;

namespace MovieLibrary.Tests;

// 临时库辅助：真实 SQLite 文件（Db 构造函数会跑全部建表与迁移），Dispose 清理
internal sealed class TempDb : IDisposable
{
    public Db Db { get; }
    public string Path { get; }

    public TempDb()
        : this(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mltest_" + Guid.NewGuid().ToString("N") + ".db"))
    {
    }

    // 复用同一路径再次构造可重跑一次启动迁移
    public TempDb(string path)
    {
        Path = path;
        Db = new Db(path);
    }

    public SqliteConnection Open() => Db.Open();

    public void Exec(string sql)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public object? Scalar(string sql)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    public List<string> Column(string sql)
    {
        var list = new List<string>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.IsDBNull(0) ? "" : r.GetValue(0)?.ToString() ?? "");
        return list;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var ext in new[] { "", "-wal", "-shm" })
            try { File.Delete(Path + ext); } catch { }
    }
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mltest_" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string Write(string name, string content)
    {
        var p = System.IO.Path.Combine(Path, name);
        File.WriteAllText(p, content);
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { }
    }
}
