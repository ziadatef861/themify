using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Themify.Core.Model;

namespace Themify.Core.Services;

/// <summary>
/// Theme library: <c>.themify</c> packages in <c>themes/</c> are the source of truth; <c>library.db</c> indexes them and
/// holds favorites, recent use and saved history versions. Built-in themes are seeded from catalog/builtin-themes.json.
/// All work runs on the thread pool.
/// </summary>
public sealed class ThemeLibrary : IThemeLibrary
{
    internal const long MaxPackageBytes = 50L * 1024 * 1024;
    internal const int MaxEntries = 500;
    const int MaxThemeJsonBytes = 2 * 1024 * 1024;
    const int MaxPreviewBytes = 10 * 1024 * 1024;
    const int HistoryPerTheme = 50;
    static readonly DateTimeOffset BuiltInDate = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    readonly string _themesDir;
    readonly string _cs;
    readonly IPresetCatalog _catalog;
    readonly SemaphoreSlim _write = new(1, 1);
    readonly Lazy<Task> _init;

    public ThemeLibrary(string dataRoot, IPresetCatalog catalog)
    {
        _themesDir = Path.Combine(dataRoot, "themes");
        _cs = Db.ConnectionString(Path.Combine(dataRoot, "library.db"));
        _catalog = catalog;
        _init = new Lazy<Task>(() => Task.Run(Initialize));
    }

    // ---- queries ----

    public Task<IReadOnlyList<ThemeSummary>> ListAsync(ThemeQuery query, CancellationToken ct = default) => Run(() =>
    {
        IEnumerable<(ThemeSummary S, string Description)> rows = ReadIndex();
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var q = query.Search.Trim();
            rows = rows.Where(r => Has(r.S.Name, q) || Has(r.S.Author, q) || Has(r.Description, q) || r.S.Tags.Any(t => Has(t, q)));
        }
        if (!string.IsNullOrEmpty(query.Category)) rows = rows.Where(r => string.Equals(r.S.Category, query.Category, StringComparison.OrdinalIgnoreCase));
        if (query.FavoritesOnly) rows = rows.Where(r => r.S.IsFavorite);
        if (query.RecentOnly) rows = rows.Where(r => r.S.LastUsedUtc is not null);
        var list = rows.Select(r => r.S);
        list = query.RecentOnly && query.Sort == ThemeSort.Name ? list.OrderByDescending(s => s.LastUsedUtc) : query.Sort switch
        {
            ThemeSort.Modified => list.OrderByDescending(s => s.ModifiedUtc),
            ThemeSort.LastUsed => list.OrderByDescending(s => s.LastUsedUtc ?? DateTimeOffset.MinValue),
            ThemeSort.Author => list.OrderBy(s => s.Author, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => list.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        return (IReadOnlyList<ThemeSummary>)list.ToList();
    }, ct);

    public Task<IReadOnlyList<string>> CategoriesAsync(CancellationToken ct = default) => Run(() =>
        (IReadOnlyList<string>)ReadIndex().Select(r => r.S.Category).Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList(), ct);

    public Task<ThemeDocument?> GetAsync(string id, CancellationToken ct = default) => Run(() =>
    {
        var path = PackagePath(id);
        return File.Exists(path) ? ReadPackage(path).Doc : null;
    }, ct);

    public Task<IReadOnlyList<ThemeHistoryEntry>> HistoryAsync(string id, CancellationToken ct = default) => Run(() =>
    {
        using var c = Db.Open(_cs);
        using var cmd = Cmd(c, "SELECT history_id, saved_utc, summary FROM history WHERE theme_id=$id ORDER BY history_id DESC", ("$id", id));
        using var r = cmd.ExecuteReader();
        var list = new List<ThemeHistoryEntry>();
        while (r.Read()) list.Add(new ThemeHistoryEntry(r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1)), r.GetString(2)));
        return (IReadOnlyList<ThemeHistoryEntry>)list;
    }, ct);

    public Task<ThemeDocument?> GetHistoryVersionAsync(string id, long historyId, CancellationToken ct = default) => Run(() =>
    {
        using var c = Db.Open(_cs);
        using var cmd = Cmd(c, "SELECT json FROM history WHERE theme_id=$id AND history_id=$h", ("$id", id), ("$h", historyId));
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ThemeDocument>(json, CoreJson.Options) : null;
    }, ct);

    // ---- mutations ----

    public Task SaveAsync(ThemeDocument theme, CancellationToken ct = default) => Write(() =>
    {
        if (IsBuiltIn(theme.Id)) throw new InvalidOperationException("Built-in themes are read-only. Duplicate the theme to edit it.");
        theme.ModifiedUtc = DateTimeOffset.UtcNow;
        var path = PackagePath(theme.Id);
        WritePackage(path, theme, File.Exists(path) ? path : null);
        Index(theme, builtIn: false, ExtractPreview(path, theme.Id));
        AddHistory(theme, $"Saved \"{theme.Name}\"");
    }, ct);

    public Task DeleteAsync(string id, CancellationToken ct = default) => Write(() =>
    {
        if (IsBuiltIn(id)) throw new InvalidOperationException("Built-in themes cannot be deleted.");
        File.Delete(PackagePath(id));
        File.Delete(PreviewPath(id));
        using var c = Db.Open(_cs);
        foreach (var t in new[] { "themes", "favorites", "recent" }) Db.Exec(c, $"DELETE FROM {t} WHERE id=$id", ("$id", id));
        Db.Exec(c, "DELETE FROM history WHERE theme_id=$id", ("$id", id));
    }, ct);

    public Task<ThemeDocument> DuplicateAsync(string id, string newName, CancellationToken ct = default) => Write(() =>
    {
        var source = PackagePath(id);
        if (!File.Exists(source)) throw new FileNotFoundException($"Theme '{id}' does not exist.");
        var doc = ReadPackage(source).Doc;
        doc.Id = NewId();
        doc.Name = string.IsNullOrWhiteSpace(newName) ? doc.Name + " (copy)" : newName.Trim();
        doc.CreatedUtc = doc.ModifiedUtc = DateTimeOffset.UtcNow;
        var path = PackagePath(doc.Id);
        WritePackage(path, doc, source);
        Index(doc, builtIn: false, ExtractPreview(path, doc.Id));
        AddHistory(doc, $"Duplicated from \"{id}\"");
        return doc;
    }, ct);

    public Task<ThemeDocument> ImportAsync(string themifyPath, CancellationToken ct = default) => Write(() =>
    {
        var (doc, _) = ReadPackage(themifyPath); // enforces size, entry and path limits and the schema
        if (File.Exists(PackagePath(doc.Id)) || IsBuiltIn(doc.Id)) doc.Id = NewId();
        doc.ModifiedUtc = DateTimeOffset.UtcNow;
        var path = PackagePath(doc.Id);
        WritePackage(path, doc, themifyPath);
        Index(doc, builtIn: false, ExtractPreview(path, doc.Id));
        AddHistory(doc, $"Imported from {Path.GetFileName(themifyPath)}");
        return doc;
    }, ct);

    public Task ExportAsync(string id, string themifyPath, CancellationToken ct = default) => Run(() =>
    {
        var source = PackagePath(id);
        if (!File.Exists(source)) throw new FileNotFoundException($"Theme '{id}' does not exist.");
        var tmp = themifyPath + ".tmp";
        File.Copy(source, tmp, overwrite: true);
        CoreJson.ReplaceWith(tmp, themifyPath);
        return true;
    }, ct);

    public Task SetFavoriteAsync(string id, bool favorite, CancellationToken ct = default) => Write(() =>
    {
        using var c = Db.Open(_cs);
        Db.Exec(c, favorite ? "INSERT OR IGNORE INTO favorites(id) VALUES($id)" : "DELETE FROM favorites WHERE id=$id", ("$id", id));
    }, ct);

    public Task MarkUsedAsync(string id, CancellationToken ct = default) => Write(() =>
    {
        using var c = Db.Open(_cs);
        Db.Exec(c, "INSERT INTO recent(id, used_utc) VALUES($id, $u) ON CONFLICT(id) DO UPDATE SET used_utc=$u",
            ("$id", id), ("$u", DateTimeOffset.UtcNow.ToString("O")));
    }, ct);

    // ---- packages ----

    /// <summary>Reads and validates a .themify package without extracting it. Throws <see cref="InvalidDataException"/> when unsafe or invalid.</summary>
    internal static (ThemeDocument Doc, bool HasPreview) ReadPackage(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Theme package not found.", path);
        if (info.Length > MaxPackageBytes) throw new InvalidDataException("Theme package is larger than 50 MB.");
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(path); }
        catch (InvalidDataException e) { throw new InvalidDataException("Not a valid .themify (zip) package: " + e.Message, e); }
        using (zip)
        {
            if (zip.Entries.Count > MaxEntries) throw new InvalidDataException($"Theme package has more than {MaxEntries} entries.");
            long total = 0;
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "themify-zip-check")) + Path.DirectorySeparatorChar;
            foreach (var e in zip.Entries)
            {
                total += e.Length;
                if (total > MaxPackageBytes) throw new InvalidDataException("Theme package expands to more than 50 MB.");
                CheckEntryName(e.FullName, root);
            }
            var themeEntry = zip.GetEntry("theme.json") ?? throw new InvalidDataException("Theme package has no theme.json.");
            var text = ReadBounded(themeEntry, MaxThemeJsonBytes);
            JsonNode? node;
            try { node = JsonNode.Parse(text); }
            catch (JsonException e) { throw new InvalidDataException("theme.json is not valid JSON: " + e.Message, e); }
            var errors = CoreJson.ValidateTheme(node);
            if (errors.Count > 0) throw new InvalidDataException("theme.json does not match the theme schema: " + string.Join("; ", errors.Take(5)));
            return (node.Deserialize<ThemeDocument>(CoreJson.Options)!, zip.GetEntry("preview.png") is not null);
        }
    }

    static void CheckEntryName(string name, string root)
    {
        var bad = name.Length == 0 || name.Contains('\\') || name.Contains(':') || name.StartsWith('/')
            || name.Split('/').Any(seg => seg is ".." or ".")
            || !Path.GetFullPath(Path.Combine(root, name)).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        var allowed = name is "theme.json" or "preview.png" || name.StartsWith("assets/", StringComparison.Ordinal);
        if (bad || !allowed) throw new InvalidDataException($"Theme package contains a disallowed entry '{name}'.");
    }

    static string ReadBounded(ZipArchiveEntry entry, int max)
    {
        using var s = entry.Open();
        var buf = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = s.Read(chunk)) > 0)
        {
            if (buf.Length + n > max) throw new InvalidDataException($"{entry.FullName} is too large.");
            buf.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length);
    }

    /// <summary>Writes theme.json into a package, keeping the other entries of <paramref name="source"/> (assets, preview).</summary>
    static void WritePackage(string target, ThemeDocument doc, string? source)
    {
        var json = JsonSerializer.SerializeToNode(doc, CoreJson.Options);
        var errors = CoreJson.ValidateTheme(json);
        if (errors.Count > 0) throw new InvalidDataException("Theme is invalid: " + string.Join("; ", errors.Take(5)));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            if (source is not null) File.Copy(source, tmp);
            using (var zip = ZipFile.Open(tmp, source is null ? ZipArchiveMode.Create : ZipArchiveMode.Update))
            {
                if (source is not null) zip.GetEntry("theme.json")?.Delete();
                using var w = new StreamWriter(zip.CreateEntry("theme.json", CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
                w.Write(json!.ToJsonString(CoreJson.Options));
            }
            CoreJson.ReplaceWith(tmp, target);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    string? ExtractPreview(string package, string id)
    {
        var dest = PreviewPath(id);
        using var zip = ZipFile.OpenRead(package);
        var e = zip.GetEntry("preview.png");
        if (e is null || e.Length > MaxPreviewBytes) { File.Delete(dest); return null; }
        using (var s = e.Open())
        using (var f = File.Create(dest)) s.CopyTo(f);
        return dest;
    }

    // ---- index ----

    void Initialize()
    {
        Directory.CreateDirectory(_themesDir);
        using (var c = Db.Open(_cs))
        {
            Db.Exec(c, """
                CREATE TABLE IF NOT EXISTS themes(id TEXT PRIMARY KEY, name TEXT NOT NULL, author TEXT NOT NULL, category TEXT NOT NULL,
                  description TEXT NOT NULL, tags TEXT NOT NULL, components TEXT NOT NULL, is_builtin INTEGER NOT NULL,
                  modified_utc TEXT NOT NULL, preview_path TEXT);
                CREATE TABLE IF NOT EXISTS favorites(id TEXT PRIMARY KEY);
                CREATE TABLE IF NOT EXISTS recent(id TEXT PRIMARY KEY, used_utc TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS history(history_id INTEGER PRIMARY KEY AUTOINCREMENT, theme_id TEXT NOT NULL,
                  saved_utc TEXT NOT NULL, summary TEXT NOT NULL, json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS history_theme ON history(theme_id);
                CREATE TABLE IF NOT EXISTS activity(id INTEGER PRIMARY KEY AUTOINCREMENT, utc TEXT NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL);
                """);
        }
        SeedBuiltIns();
    }

    void SeedBuiltIns()
    {
        var defs = JsonNode.Parse(CoreJson.ReadResource("catalog/builtin-themes.json"))!.AsArray();
        var composer = new ThemeComposer();
        var ids = new HashSet<string>();
        foreach (var def in defs)
        {
            var doc = new ThemeDocument
            {
                Id = (string)def!["id"]!, Name = (string)def["name"]!, Author = "Themify",
                Description = (string?)def["description"] ?? "", Category = (string?)def["category"] ?? "Built-in",
                Tags = def["tags"]?.AsArray().Select(t => (string)t!).ToList() ?? [],
                CreatedUtc = BuiltInDate, ModifiedUtc = BuiltInDate,
            };
            foreach (var presetId in def["presets"]!.AsArray().Select(p => (string)p!))
            {
                var preset = _catalog.Find(presetId) ?? throw new InvalidDataException($"Built-in theme {doc.Id} uses unknown preset {presetId}.");
                doc = composer.ApplyPreset(doc, preset).Theme;
            }
            ids.Add(doc.Id);
            var path = PackagePath(doc.Id);
            var fresh = JsonSerializer.Serialize(doc, CoreJson.Options);
            if (!File.Exists(path) || JsonSerializer.Serialize(SafeRead(path), CoreJson.Options) != fresh)
                WritePackage(path, doc, null);
            Index(doc, builtIn: true, null);
        }
        using var c = Db.Open(_cs);
        using var cmd = Cmd(c, "SELECT id FROM themes WHERE is_builtin=1");
        var stale = new List<string>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) if (!ids.Contains(r.GetString(0))) stale.Add(r.GetString(0));
        foreach (var id in stale)
        {
            Db.Exec(c, "DELETE FROM themes WHERE id=$id", ("$id", id));
            File.Delete(PackagePath(id));
        }
    }

    static ThemeDocument? SafeRead(string path)
    {
        try { return ReadPackage(path).Doc; }
        catch (InvalidDataException) { return null; }
    }

    void Index(ThemeDocument d, bool builtIn, string? preview)
    {
        using var c = Db.Open(_cs);
        Db.Exec(c, """
            INSERT INTO themes(id, name, author, category, description, tags, components, is_builtin, modified_utc, preview_path)
            VALUES($id, $n, $a, $c, $d, $t, $comp, $b, $m, $p)
            ON CONFLICT(id) DO UPDATE SET name=$n, author=$a, category=$c, description=$d, tags=$t, components=$comp,
              is_builtin=$b, modified_utc=$m, preview_path=$p
            """,
            ("$id", d.Id), ("$n", d.Name), ("$a", d.Author), ("$c", d.Category), ("$d", d.Description),
            ("$t", JsonSerializer.Serialize(d.Tags)), ("$comp", JsonSerializer.Serialize(d.Components.Keys.Order())),
            ("$b", builtIn ? 1 : 0), ("$m", d.ModifiedUtc.ToString("O")), ("$p", preview));
    }

    void AddHistory(ThemeDocument d, string summary)
    {
        using var c = Db.Open(_cs);
        Db.Exec(c, "INSERT INTO history(theme_id, saved_utc, summary, json) VALUES($id, $u, $s, $j)",
            ("$id", d.Id), ("$u", DateTimeOffset.UtcNow.ToString("O")), ("$s", summary), ("$j", JsonSerializer.Serialize(d, CoreJson.Options)));
        Db.Exec(c, $"DELETE FROM history WHERE theme_id=$id AND history_id NOT IN (SELECT history_id FROM history WHERE theme_id=$id ORDER BY history_id DESC LIMIT {HistoryPerTheme})",
            ("$id", d.Id));
    }

    List<(ThemeSummary S, string Description)> ReadIndex()
    {
        using var c = Db.Open(_cs);
        using var cmd = Cmd(c, """
            SELECT t.id, t.name, t.author, t.category, t.tags, f.id IS NOT NULL, t.is_builtin, t.modified_utc, r.used_utc,
                   t.preview_path, t.components, t.description
            FROM themes t LEFT JOIN favorites f ON f.id=t.id LEFT JOIN recent r ON r.id=t.id
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<(ThemeSummary, string)>();
        while (r.Read())
            list.Add((new ThemeSummary(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                JsonSerializer.Deserialize<List<string>>(r.GetString(4))!, r.GetBoolean(5), r.GetBoolean(6),
                DateTimeOffset.Parse(r.GetString(7)), r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8)),
                r.IsDBNull(9) ? null : r.GetString(9), JsonSerializer.Deserialize<List<string>>(r.GetString(10))!), r.GetString(11)));
        return list;
    }

    bool IsBuiltIn(string id)
    {
        using var c = Db.Open(_cs);
        using var cmd = Cmd(c, "SELECT is_builtin FROM themes WHERE id=$id", ("$id", id));
        return cmd.ExecuteScalar() is long b && b == 1;
    }

    // ---- helpers ----

    string PackagePath(string id)
    {
        if (id.Length == 0 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains(".."))
            throw new ArgumentException($"Invalid theme id '{id}'.", nameof(id));
        return Path.Combine(_themesDir, id + ".themify");
    }

    string PreviewPath(string id) => Path.Combine(_themesDir, id + ".png");

    static string NewId() => Guid.NewGuid().ToString("N");

    static bool Has(string s, string q) => s.Contains(q, StringComparison.CurrentCultureIgnoreCase);

    static SqliteCommand Cmd(SqliteConnection c, string sql, params (string, object)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd;
    }

    async Task<T> Run<T>(Func<T> work, CancellationToken ct)
    {
        await _init.Value.ConfigureAwait(false);
        return await Task.Run(work, ct).ConfigureAwait(false);
    }

    async Task<T> Write<T>(Func<T> work, CancellationToken ct)
    {
        await _init.Value.ConfigureAwait(false);
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(work, ct).ConfigureAwait(false); }
        finally { _write.Release(); }
    }

    Task Write(Action work, CancellationToken ct) => Write(() => { work(); return true; }, ct);
}
