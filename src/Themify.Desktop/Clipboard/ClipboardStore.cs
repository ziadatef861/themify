using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.ClipboardHistory; // not ".Clipboard": would shadow the WinRT Clipboard type in Themify.Desktop.*

public enum ClipKind { Text, Link, Image, Files }

public sealed class ClipItem
{
    public long Id { get; set; }
    public ClipKind Kind { get; set; }
    public string? Text { get; set; }        // text/link content, or newline-separated paths for Files
    public string? FilePath { get; set; }    // PNG path for images
    public string Hash { get; set; } = "";
    public string? SourceApp { get; set; }
    public string? Category { get; set; }
    public bool Pinned { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime LastUsedUtc { get; set; }

    public IReadOnlyList<string> Paths => Kind == ClipKind.Files ? (Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
}

public static class ClipClassifier
{
    /// <summary>A single absolute http(s)/ftp/mailto URI with no whitespace is a link; anything else is text.</summary>
    public static ClipKind Classify(string text)
    {
        var t = text.Trim();
        if (t.Length is 0 or > 2048 || t.Any(char.IsWhiteSpace)) return ClipKind.Text;
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "mailto" ? ClipKind.Link : ClipKind.Text;
    }

    public static string Hash(ClipKind kind, string? text, byte[]? bytes = null)
    {
        using var sha = SHA256.Create();
        var head = Encoding.UTF8.GetBytes((kind == ClipKind.Link ? ClipKind.Text : kind) + "\0" + (text ?? ""));
        sha.TransformBlock(head, 0, head.Length, null, 0);
        sha.TransformFinalBlock(bytes ?? Array.Empty<byte>(), 0, bytes?.Length ?? 0);
        return Convert.ToHexString(sha.Hash!);
    }
}

/// <summary>History persistence: dedupe by content hash (re-copy bumps to top), expiry and cap skip pinned items.</summary>
public sealed class ClipboardStore : IDisposable
{
    private readonly SqliteConnection _db;
    public ClipboardStore(string? dbPath = null) => _db = ProdDb.Open(dbPath);
    public void Dispose() => _db.Dispose();

    /// <summary>Adds or bumps. Returns the item and whether it was new. Image files of duplicates are the caller's to delete.</summary>
    public (ClipItem item, bool added) Add(ClipItem item, DateTime nowUtc)
    {
        var existing = Get(item.Hash);
        if (existing is not null)
        {
            _db.Exec("UPDATE clip_items SET last_used_utc=$t, source_app=COALESCE($s, source_app) WHERE id=$id",
                ("$t", nowUtc.ToUnixMs()), ("$s", item.SourceApp), ("$id", existing.Id));
            existing.LastUsedUtc = nowUtc;
            return (existing, false);
        }
        item.CreatedUtc = item.LastUsedUtc = nowUtc;
        item.Id = _db.Insert("INSERT INTO clip_items(kind,text,file_path,hash,source_app,category,pinned,created_utc,last_used_utc) VALUES($k,$x,$f,$h,$s,$c,$p,$t,$t)",
            ("$k", item.Kind.ToString()), ("$x", item.Text), ("$f", item.FilePath), ("$h", item.Hash), ("$s", item.SourceApp),
            ("$c", item.Category), ("$p", item.Pinned ? 1 : 0), ("$t", nowUtc.ToUnixMs()));
        return (item, true);
    }

    public ClipItem? Get(string hash) => _db.Query(Select + " WHERE hash=$h", Map, ("$h", hash)).FirstOrDefault();
    public ClipItem? Get(long id) => _db.Query(Select + " WHERE id=$id", Map, ("$id", id)).FirstOrDefault();

    /// <summary>Search text, source app and category (case-insensitive). Filter: "all", "pinned", a ClipKind name, or "cat:&lt;name&gt;".</summary>
    public List<ClipItem> Search(string? query, string filter = "all", int limit = 500)
    {
        var where = new List<string>();
        var args = new List<(string, object?)>();
        if (!string.IsNullOrWhiteSpace(query))
        {
            where.Add("(text LIKE $q ESCAPE '\\' OR source_app LIKE $q ESCAPE '\\' OR category LIKE $q ESCAPE '\\')");
            args.Add(("$q", "%" + query.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"));
        }
        if (filter == "pinned") where.Add("pinned=1");
        else if (filter.StartsWith("cat:")) { where.Add("category=$c"); args.Add(("$c", filter[4..])); }
        else if (Enum.TryParse<ClipKind>(filter, true, out var k)) { where.Add("kind=$k"); args.Add(("$k", k.ToString())); }
        args.Add(("$n", limit));
        var sql = Select + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY pinned DESC, last_used_utc DESC LIMIT $n";
        return _db.Query(sql, Map, args.ToArray());
    }

    public List<string> Categories() => _db.Query("SELECT DISTINCT category FROM clip_items WHERE category IS NOT NULL AND category<>'' ORDER BY category", r => r.GetString(0));

    public void SetPinned(long id, bool pinned) => _db.Exec("UPDATE clip_items SET pinned=$p WHERE id=$id", ("$p", pinned ? 1 : 0), ("$id", id));
    public void SetCategory(long id, string? cat) => _db.Exec("UPDATE clip_items SET category=$c WHERE id=$id", ("$c", string.IsNullOrWhiteSpace(cat) ? null : cat.Trim()), ("$id", id));
    public void Touch(long id, DateTime nowUtc) => _db.Exec("UPDATE clip_items SET last_used_utc=$t WHERE id=$id", ("$t", nowUtc.ToUnixMs()), ("$id", id));

    public void Delete(long id)
    {
        var item = Get(id);
        _db.Exec("DELETE FROM clip_items WHERE id=$id", ("$id", id));
        DeleteFile(item);
    }

    /// <summary>Removes unpinned items older than expiry (by last use) and beyond maxItems. Returns removed count.</summary>
    public int Prune(DateTime nowUtc, TimeSpan expiry, int maxItems)
    {
        var victims = _db.Query(Select + " WHERE pinned=0 AND last_used_utc < $cut", Map, ("$cut", (nowUtc - expiry).ToUnixMs()));
        victims.AddRange(_db.Query(Select + " WHERE pinned=0 ORDER BY last_used_utc DESC LIMIT -1 OFFSET $n", Map, ("$n", Math.Max(0, maxItems))));
        foreach (var v in victims.DistinctBy(v => v.Id)) Delete(v.Id);
        return victims.DistinctBy(v => v.Id).Count();
    }

    public int ClearAll(bool includePinned)
    {
        var victims = _db.Query(Select + (includePinned ? "" : " WHERE pinned=0"), Map);
        foreach (var v in victims) Delete(v.Id);
        return victims.Count;
    }

    private static void DeleteFile(ClipItem? item)
    {
        if (item?.FilePath is { } f) try { File.Delete(f); } catch { /* in use: harmless leftover */ }
    }

    private const string Select = "SELECT id,kind,text,file_path,hash,source_app,category,pinned,created_utc,last_used_utc FROM clip_items";

    private static ClipItem Map(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Kind = Enum.Parse<ClipKind>(r.GetString(1)), Text = r.Str(2), FilePath = r.Str(3), Hash = r.GetString(4),
        SourceApp = r.Str(5), Category = r.Str(6), Pinned = r.GetInt64(7) != 0,
        CreatedUtc = ProdDb.FromUnixMs(r.GetInt64(8)), LastUsedUtc = ProdDb.FromUnixMs(r.GetInt64(9)),
    };
}
