using Microsoft.Data.Sqlite;
using Themify.Core.Services;

namespace Themify.Desktop.Productivity.Common;

/// <summary>productivity.db access shared by clipboard, shelf and productivity center. One connection per store, UI thread only.</summary>
public static class ProdDb
{
    private const string Schema = """
        PRAGMA journal_mode=WAL;
        PRAGMA foreign_keys=ON;
        CREATE TABLE IF NOT EXISTS clip_items(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, text TEXT, file_path TEXT,
            hash TEXT NOT NULL UNIQUE, source_app TEXT, category TEXT, pinned INTEGER NOT NULL DEFAULT 0,
            created_utc INTEGER NOT NULL, last_used_utc INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS shelf_collections(id INTEGER PRIMARY KEY, name TEXT NOT NULL, created_utc INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS shelf_items(id INTEGER PRIMARY KEY,
            collection_id INTEGER NOT NULL REFERENCES shelf_collections(id) ON DELETE CASCADE,
            kind TEXT NOT NULL, path TEXT, text TEXT, stored INTEGER NOT NULL DEFAULT 0, added_utc INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS prod_timers(id INTEGER PRIMARY KEY, name TEXT NOT NULL, duration_ms INTEGER NOT NULL,
            remaining_ms INTEGER NOT NULL, ends_utc INTEGER);
        CREATE TABLE IF NOT EXISTS prod_alarms(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, title TEXT NOT NULL,
            hour INTEGER NOT NULL, minute INTEGER NOT NULL, days INTEGER NOT NULL, once_date TEXT,
            enabled INTEGER NOT NULL, next_fire_utc INTEGER);
        CREATE TABLE IF NOT EXISTS prod_missed(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, title TEXT NOT NULL,
            due_utc INTEGER NOT NULL, seen INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS prod_notes(id INTEGER PRIMARY KEY, text TEXT NOT NULL, color TEXT NOT NULL,
            x INTEGER, y INTEGER, w INTEGER NOT NULL, h INTEGER NOT NULL, open INTEGER NOT NULL, updated_utc INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS prod_lists(id INTEGER PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS prod_todos(id INTEGER PRIMARY KEY, list_id INTEGER NOT NULL REFERENCES prod_lists(id) ON DELETE CASCADE,
            title TEXT NOT NULL, due_date TEXT, done INTEGER NOT NULL DEFAULT 0, created_utc INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS prod_events(id INTEGER PRIMARY KEY, title TEXT NOT NULL, start_local TEXT NOT NULL,
            end_local TEXT NOT NULL, notes TEXT);
        CREATE TABLE IF NOT EXISTS prod_focus(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, started_utc INTEGER NOT NULL,
            minutes REAL NOT NULL, completed INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS prod_kv(key TEXT PRIMARY KEY, value TEXT);
        """;

    public static SqliteConnection Open(string? path = null)
    {
        path ??= ThemifyPaths.ProductivityDb;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        c.Exec(Schema);
        return c;
    }

    public static int Exec(this SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public static long Insert(this SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, sql + "; SELECT last_insert_rowid();", args);
        return (long)cmd.ExecuteScalar()!;
    }

    public static object? Scalar(this SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static List<T> Query<T>(this SqliteConnection c, string sql, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public static string? Str(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static long? Long(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    public static string? GetKv(this SqliteConnection c, string key) => c.Scalar("SELECT value FROM prod_kv WHERE key=$k", ("$k", key)) as string;
    public static void SetKv(this SqliteConnection c, string key, string? value) =>
        c.Exec("INSERT INTO prod_kv(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value));

    public static long ToUnixMs(this DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
    public static DateTime FromUnixMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private static SqliteCommand Cmd(SqliteConnection c, string sql, (string, object?)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }
}
