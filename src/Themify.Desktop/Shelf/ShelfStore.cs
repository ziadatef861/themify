using Microsoft.Data.Sqlite;
using Themify.Core.Services;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.Shelf;

public enum ShelfKind { File, Folder, Text, Image }

public sealed record ShelfCollection(long Id, string Name, DateTime CreatedUtc);

public sealed class ShelfItem
{
    public long Id { get; init; }
    public long CollectionId { get; init; }
    public ShelfKind Kind { get; init; }
    public string? Path { get; set; }
    public string? Text { get; init; }
    public bool Stored { get; init; }     // file lives in shelf storage (copied/created by us) and is deleted with the item
    public DateTime AddedUtc { get; init; }
    public string DisplayName => Kind == ShelfKind.Text ? (Text ?? "").Trim().Split('\n')[0] : System.IO.Path.GetFileName(Path?.TrimEnd('\\')) ?? "";
    public bool Exists => Kind == ShelfKind.Text || (Path is not null && (File.Exists(Path) || Directory.Exists(Path)));
}

/// <summary>Shelf collections. Items are references to the original paths unless copied into shelf storage.</summary>
public sealed class ShelfStore : IDisposable
{
    private readonly SqliteConnection _db;
    public string StorageRoot { get; }

    public ShelfStore(string? dbPath = null, string? storageRoot = null)
    {
        _db = ProdDb.Open(dbPath);
        StorageRoot = storageRoot ?? System.IO.Path.Combine(ThemifyPaths.Root, "shelf");
    }

    public void Dispose() => _db.Dispose();

    public List<ShelfCollection> Collections() =>
        _db.Query("SELECT id,name,created_utc FROM shelf_collections ORDER BY id", r => new ShelfCollection(r.GetInt64(0), r.GetString(1), ProdDb.FromUnixMs(r.GetInt64(2))));

    public ShelfCollection EnsureDefault() => Collections().FirstOrDefault() ?? Get(CreateCollection("Shelf"));

    public ShelfCollection Get(long id) => Collections().First(c => c.Id == id);

    public long CreateCollection(string name) =>
        _db.Insert("INSERT INTO shelf_collections(name,created_utc) VALUES($n,$t)", ("$n", Clean(name)), ("$t", DateTime.UtcNow.ToUnixMs()));

    public void Rename(long id, string name) => _db.Exec("UPDATE shelf_collections SET name=$n WHERE id=$id", ("$n", Clean(name)), ("$id", id));

    public void DeleteCollection(long id)
    {
        Clear(id);
        _db.Exec("DELETE FROM shelf_collections WHERE id=$id", ("$id", id));
    }

    public List<ShelfItem> Items(long collectionId) =>
        _db.Query("SELECT id,collection_id,kind,path,text,stored,added_utc FROM shelf_items WHERE collection_id=$c ORDER BY id", Map, ("$c", collectionId));

    /// <summary>Adds a file/folder reference, or a copy in shelf storage. Same path twice in a collection is a no-op.</summary>
    public ShelfItem AddPath(long collectionId, string path, bool copyIntoStorage)
    {
        path = System.IO.Path.GetFullPath(path);
        bool isDir = Directory.Exists(path);
        if (!isDir && !File.Exists(path)) throw new FileNotFoundException("Dropped item no longer exists.", path);
        if (!copyIntoStorage && Items(collectionId).FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)) is { } dup) return dup;
        var finalPath = path;
        if (copyIntoStorage)
        {
            finalPath = UniquePath(CollectionDir(collectionId), System.IO.Path.GetFileName(path.TrimEnd('\\')));
            if (isDir) CopyDirectory(path, finalPath); else File.Copy(path, finalPath);
        }
        return Insert(collectionId, isDir ? ShelfKind.Folder : ShelfKind.File, finalPath, null, copyIntoStorage);
    }

    public ShelfItem AddText(long collectionId, string text) => Insert(collectionId, ShelfKind.Text, null, text, false);

    public ShelfItem AddImage(long collectionId, byte[] png)
    {
        var path = UniquePath(CollectionDir(collectionId), $"image-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        File.WriteAllBytes(path, png);
        return Insert(collectionId, ShelfKind.Image, path, null, true);
    }

    /// <summary>A file already written into this collection's storage folder (e.g. received over LAN).</summary>
    public ShelfItem AddStoredFile(long collectionId, string path) => Insert(collectionId, ShelfKind.File, path, null, true);

    public string CollectionFolder(long collectionId) => CollectionDir(collectionId);

    public void Remove(ShelfItem item)
    {
        _db.Exec("DELETE FROM shelf_items WHERE id=$id", ("$id", item.Id));
        if (item.Stored && item.Path is { } p) DeleteQuietly(p);
    }

    public void Clear(long collectionId)
    {
        foreach (var i in Items(collectionId)) Remove(i);
        try { if (Directory.Exists(CollectionDir(collectionId, create: false))) Directory.Delete(CollectionDir(collectionId, create: false), true); } catch { }
    }

    /// <summary>Copies or moves items' files into a folder. Moving a reference updates it to the new location. Returns error messages.</summary>
    public List<string> Export(IEnumerable<ShelfItem> items, string destFolder, bool move)
    {
        var errors = new List<string>();
        foreach (var i in items.Where(i => i.Path is not null))
        {
            try
            {
                var dest = UniquePath(destFolder, System.IO.Path.GetFileName(i.Path!.TrimEnd('\\')));
                bool dir = Directory.Exists(i.Path);
                if (move)
                {
                    if (dir) Directory.Move(i.Path, dest); else File.Move(i.Path, dest);
                    // the file now lives outside shelf storage, so it is a plain reference
                    _db.Exec("UPDATE shelf_items SET path=$p, stored=0 WHERE id=$id", ("$p", dest), ("$id", i.Id));
                    i.Path = dest;
                }
                else if (dir) CopyDirectory(i.Path, dest);
                else File.Copy(i.Path, dest);
            }
            catch (Exception ex) { errors.Add($"{i.DisplayName}: {ex.Message}"); }
        }
        return errors;
    }

    private ShelfItem Insert(long cid, ShelfKind kind, string? path, string? text, bool stored)
    {
        var now = DateTime.UtcNow;
        var id = _db.Insert("INSERT INTO shelf_items(collection_id,kind,path,text,stored,added_utc) VALUES($c,$k,$p,$x,$s,$t)",
            ("$c", cid), ("$k", kind.ToString()), ("$p", path), ("$x", text), ("$s", stored ? 1 : 0), ("$t", now.ToUnixMs()));
        return new ShelfItem { Id = id, CollectionId = cid, Kind = kind, Path = path, Text = text, Stored = stored, AddedUtc = now };
    }

    private static ShelfItem Map(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), CollectionId = r.GetInt64(1), Kind = Enum.Parse<ShelfKind>(r.GetString(2)), Path = r.Str(3), Text = r.Str(4),
        Stored = r.GetInt64(5) != 0, AddedUtc = ProdDb.FromUnixMs(r.GetInt64(6)),
    };

    private string CollectionDir(long id, bool create = true)
    {
        var d = System.IO.Path.Combine(StorageRoot, id.ToString());
        if (create) Directory.CreateDirectory(d);
        return d;
    }

    private static string Clean(string name) => string.IsNullOrWhiteSpace(name) ? "Shelf" : name.Trim()[..Math.Min(60, name.Trim().Length)];

    private static string UniquePath(string dir, string name)
    {
        var p = System.IO.Path.Combine(dir, name);
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var ext = System.IO.Path.GetExtension(name);
        for (int n = 2; File.Exists(p) || Directory.Exists(p); n++) p = System.IO.Path.Combine(dir, $"{stem} ({n}){ext}");
        return p;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, System.IO.Path.Combine(dst, System.IO.Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(src)) CopyDirectory(d, System.IO.Path.Combine(dst, System.IO.Path.GetFileName(d)));
    }

    private static void DeleteQuietly(string p)
    {
        try { if (Directory.Exists(p)) Directory.Delete(p, true); else File.Delete(p); } catch { /* locked: left in shelf storage */ }
    }
}
