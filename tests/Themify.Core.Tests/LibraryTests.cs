using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Core.Tests;

public sealed class LibraryTests : IDisposable
{
    readonly TempData _data = new();
    readonly ThemeLibrary _lib;

    public LibraryTests() => _lib = new ThemeLibrary(_data.Root, PresetCatalog.LoadEmbedded());

    public void Dispose() => _data.Dispose();

    static ThemeDocument NewTheme(string name = "Mine") => new()
    {
        Name = name, Author = "Tester", Category = "Custom", Tags = ["blue"],
        Components = { ["taskbar"] = new ComponentConfig
        {
            Properties = { ["mod.windows-11-taskbar-styler.theme"] = JsonValue.Create("Matter") },
            Ownership = { ["mod.windows-11-taskbar-styler.theme"] = Owners.User },
        } },
    };

    [Fact]
    public async Task BuiltInsAreSeededAndProtected()
    {
        var all = await _lib.ListAsync(new ThemeQuery());
        var builtIns = all.Where(t => t.IsBuiltIn).ToList();
        Assert.InRange(builtIns.Count, 6, 8);
        var violet = builtIns.Single(t => t.Name == "Violet Glass");
        Assert.Equal(["colors", "notificationCenter", "startMenu", "taskbar"], violet.ComponentIds);
        var doc = (await _lib.GetAsync(violet.Id))!;
        Assert.Equal("#8B5CF6", (string?)doc.Components["colors"].Properties["native.accentColor"]);
        Assert.Equal("WindowGlass", (string?)doc.Components["taskbar"].Properties["mod.windows-11-taskbar-styler.theme"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _lib.DeleteAsync(violet.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _lib.SaveAsync(doc));

        // Re-opening the library does not duplicate or rewrite built-ins.
        var again = new ThemeLibrary(_data.Root, PresetCatalog.LoadEmbedded());
        Assert.Equal(builtIns.Count, (await again.ListAsync(new ThemeQuery())).Count(t => t.IsBuiltIn));
    }

    [Fact]
    public async Task CrudDuplicateFavoriteRecentHistory()
    {
        var t = NewTheme();
        await _lib.SaveAsync(t);
        Assert.Equal("Matter", (string?)(await _lib.GetAsync(t.Id))!.Components["taskbar"].Properties["mod.windows-11-taskbar-styler.theme"]);

        t.Name = "Mine v2";
        await _lib.SaveAsync(t);
        var history = await _lib.HistoryAsync(t.Id);
        Assert.Equal(2, history.Count);
        Assert.Equal("Mine", (await _lib.GetHistoryVersionAsync(t.Id, history[1].HistoryId))!.Name);

        var copy = await _lib.DuplicateAsync(t.Id, "Copy");
        Assert.NotEqual(t.Id, copy.Id);
        Assert.Equal("Copy", (await _lib.GetAsync(copy.Id))!.Name);

        await _lib.SetFavoriteAsync(copy.Id, true);
        Assert.Equal([copy.Id], (await _lib.ListAsync(new ThemeQuery(FavoritesOnly: true))).Select(s => s.Id));
        await _lib.SetFavoriteAsync(copy.Id, false);
        Assert.Empty(await _lib.ListAsync(new ThemeQuery(FavoritesOnly: true)));

        await _lib.MarkUsedAsync(t.Id);
        await Task.Delay(20);
        await _lib.MarkUsedAsync(copy.Id);
        Assert.Equal([copy.Id, t.Id], (await _lib.ListAsync(new ThemeQuery(RecentOnly: true))).Select(s => s.Id));

        Assert.Equal([t.Id], (await _lib.ListAsync(new ThemeQuery(Search: "mine"))).Select(s => s.Id));
        Assert.Equal(2, (await _lib.ListAsync(new ThemeQuery(Search: "blue", Category: "custom"))).Count); // tag match
        Assert.Contains("Custom", await _lib.CategoriesAsync());

        await _lib.DeleteAsync(t.Id);
        Assert.Null(await _lib.GetAsync(t.Id));
        Assert.Empty(await _lib.HistoryAsync(t.Id));
        Assert.DoesNotContain(await _lib.ListAsync(new ThemeQuery()), s => s.Id == t.Id);
    }

    [Fact]
    public async Task ExportImportRoundTripKeepsAssets()
    {
        var t = NewTheme("Exported");
        await _lib.SaveAsync(t);
        var exported = _data.Path("out.themify");
        await _lib.ExportAsync(t.Id, exported);

        // Add a preview and an asset to the exported package to prove they survive import.
        using (var zip = ZipFile.Open(exported, ZipArchiveMode.Update))
        {
            using (var w = zip.CreateEntry("preview.png").Open()) w.Write([0x89, 0x50, 0x4E, 0x47]);
            using (var w = zip.CreateEntry("assets/wall.jpg").Open()) w.Write([1, 2, 3]);
        }

        var imported = await _lib.ImportAsync(exported);
        Assert.NotEqual(t.Id, imported.Id); // id already in the library → new id
        Assert.Equal("Exported", imported.Name);
        var summary = (await _lib.ListAsync(new ThemeQuery())).Single(s => s.Id == imported.Id);
        Assert.True(File.Exists(summary.PreviewImagePath));

        var reExport = _data.Path("again.themify");
        await _lib.ExportAsync(imported.Id, reExport);
        using var z = ZipFile.OpenRead(reExport);
        Assert.NotNull(z.GetEntry("assets/wall.jpg"));
        Assert.Equal(imported.Id, (string?)JsonNode.Parse(new StreamReader(z.GetEntry("theme.json")!.Open()).ReadToEnd())!["id"]);
    }

    string MakeZip(params (string Name, string Content)[] entries)
    {
        var path = _data.Path(Guid.NewGuid().ToString("N") + ".themify");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
            using (var s = zip.CreateEntry(name).Open()) s.Write(Encoding.UTF8.GetBytes(content));
        return path;
    }

    static string ValidJson => System.Text.Json.JsonSerializer.Serialize(NewTheme(), CoreJson.Options);

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("assets/../../evil.txt")]
    [InlineData("/abs.txt")]
    [InlineData("C:/x.txt")]
    [InlineData("assets\\..\\evil.txt")]
    [InlineData("script.ps1")]
    public async Task MaliciousEntriesAreRejected(string entry)
    {
        var zip = MakeZip(("theme.json", ValidJson), (entry, "x"));
        await Assert.ThrowsAsync<InvalidDataException>(() => _lib.ImportAsync(zip));
        Assert.False(File.Exists(Path.Combine(_data.Root, "evil.txt")));
    }

    [Fact]
    public async Task TooManyEntriesAndBombsAreRejected()
    {
        var many = MakeZip([("theme.json", ValidJson), .. Enumerable.Range(0, 501).Select(i => ($"assets/{i}.txt", "x"))]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _lib.ImportAsync(many));

        var bomb = _data.Path("bomb.themify");
        using (var zip = ZipFile.Open(bomb, ZipArchiveMode.Create))
        {
            using (var s = zip.CreateEntry("theme.json").Open()) s.Write(Encoding.UTF8.GetBytes(ValidJson));
            using var big = zip.CreateEntry("assets/big.bin", CompressionLevel.Optimal).Open();
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 51; i++) big.Write(chunk);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => _lib.ImportAsync(bomb));

        File.WriteAllText(_data.Path("notzip.themify"), "hello");
        await Assert.ThrowsAsync<InvalidDataException>(() => _lib.ImportAsync(_data.Path("notzip.themify")));
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"id":"x1","name":"A","components":{"taskbar":{"properties":{"badkey":1}}}}""")]
    [InlineData("""{"schemaVersion":2,"id":"x1","name":"A","components":{}}""")]
    [InlineData("""{"schemaVersion":1,"id":"../x","name":"A","components":{}}""")]
    [InlineData("""{"schemaVersion":1,"id":"x1","name":"A","components":{},"extra":true}""")]
    [InlineData("""{"schemaVersion":1,"id":"x1","name":"A","components":{"taskbar":{"ownership":{"native.a":"someone"}}}}""")]
    [InlineData("not json")]
    public async Task SchemaViolationsAreRejected(string themeJson)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => _lib.ImportAsync(MakeZip(("theme.json", themeJson))));
    }

    [Fact]
    public async Task SaveRejectsInvalidTheme()
    {
        var t = NewTheme();
        t.Components["taskbar"].Properties["nobackend"] = JsonValue.Create(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => _lib.SaveAsync(t));
    }

    [Fact]
    public void ActivityLogKeepsNewestFirst()
    {
        var log = new ActivityLog(_data.Path("library.db"));
        log.Add("apply", "one");
        log.Add("apply", "two");
        Assert.Equal(["two", "one"], log.Recent(5).Select(e => e.Message));
        Assert.Single(log.Recent(1));
    }
}
