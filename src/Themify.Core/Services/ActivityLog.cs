using Microsoft.Data.Sqlite;

namespace Themify.Core.Services;

/// <summary>Local activity history (table <c>activity</c>, normally in library.db). Keeps the newest 1000 entries.</summary>
public sealed class ActivityLog : IActivityLog
{
    const int MaxEntries = 1000;
    readonly string _cs;

    public ActivityLog(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _cs = Db.ConnectionString(dbPath);
        using var c = Db.Open(_cs);
        Db.Exec(c, "CREATE TABLE IF NOT EXISTS activity(id INTEGER PRIMARY KEY AUTOINCREMENT, utc TEXT NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL)");
    }

    public void Add(string kind, string message)
    {
        using var c = Db.Open(_cs);
        Db.Exec(c, "INSERT INTO activity(utc, kind, message) VALUES($u, $k, $m)",
            ("$u", DateTimeOffset.UtcNow.ToString("O")), ("$k", kind), ("$m", message));
        Db.Exec(c, $"DELETE FROM activity WHERE id <= (SELECT MAX(id) FROM activity) - {MaxEntries}");
    }

    public IReadOnlyList<ActivityEntry> Recent(int count = 20)
    {
        using var c = Db.Open(_cs);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT utc, kind, message FROM activity ORDER BY id DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$n", Math.Max(0, count));
        using var r = cmd.ExecuteReader();
        var list = new List<ActivityEntry>();
        while (r.Read()) list.Add(new ActivityEntry(DateTimeOffset.Parse(r.GetString(0)), r.GetString(1), r.GetString(2)));
        return list;
    }
}

internal static class Db
{
    // No pooling: connections close the file handle immediately, so data folders can be moved or deleted.
    public static string ConnectionString(string path) =>
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();

    public static SqliteConnection Open(string cs)
    {
        var c = new SqliteConnection(cs);
        c.Open();
        Exec(c, "PRAGMA busy_timeout=3000");
        return c;
    }

    public static int Exec(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }
}
