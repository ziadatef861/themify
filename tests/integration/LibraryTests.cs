using System.Text.Json;
using System.Text.Json.Nodes;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Integration.Tests;

/// <summary>ThemeLibrary + ThemeComposer against a real data dir on disk (no mocks).</summary>
public sealed class LibraryTests : IDisposable
{
    readonly Sandbox _sb = new();
    readonly PresetCatalog _catalog = PresetCatalog.LoadEmbedded();

    // library.db uses Pooling=false, so a new instance sees only what reached disk: same as a process restart.
    ThemeLibrary NewLibrary() => new(_sb.DataDir, _catalog);

    static string Json(ThemeDocument d) => JsonSerializer.Serialize(new { d.Name, d.Author, d.Description, d.Category, d.Tags, d.Components, d.MonitorOverrides, d.AppRules });

    [Fact]
    public async Task Import_export_round_trip()
    {
        var lib = NewLibrary();
        var builtIn = (await lib.ListAsync(new ThemeQuery())).First(t => t.IsBuiltIn);
        var copy = await lib.DuplicateAsync(builtIn.Id, "QA round trip");
        var original = (await lib.GetAsync(copy.Id))!;

        var file = Path.Combine(_sb.DataDir, "export.themify");
        await lib.ExportAsync(copy.Id, file);
        Assert.True(new FileInfo(file).Length > 0);
        await lib.DeleteAsync(copy.Id);
        Assert.Null(await lib.GetAsync(copy.Id));

        var imported = await NewLibrary().ImportAsync(file);
        var reread = (await NewLibrary().GetAsync(imported.Id))!;
        Assert.Equal(Json(original), Json(reread));
        Assert.Contains(await NewLibrary().ListAsync(new ThemeQuery(Search: "QA round trip")), s => s.Id == imported.Id);
    }

    [Fact]
    public async Task Import_rejects_non_zip_and_path_traversal()
    {
        var lib = NewLibrary();
        var junk = Path.Combine(_sb.DataDir, "junk.themify");
        await File.WriteAllTextAsync(junk, "not a zip");
        await Assert.ThrowsAnyAsync<Exception>(() => lib.ImportAsync(junk));

        var evil = Path.Combine(_sb.DataDir, "evil.themify");
        using (var z = System.IO.Compression.ZipFile.Open(evil, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("theme.json").Open()))
                w.Write(JsonSerializer.Serialize(new ThemeDocument { Name = "Evil" }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            using (var w = new StreamWriter(z.CreateEntry("../../escape.txt").Open())) w.Write("x");
        }
        await Assert.ThrowsAnyAsync<Exception>(() => lib.ImportAsync(evil));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_sb.DataDir)!, "escape.txt")));
    }

    [Fact]
    public async Task Composition_persists_across_restarts()
    {
        var composer = new ThemeComposer();
        var preset = _catalog.All.First(p => p.Properties.Count > 0);
        var key = preset.Properties.Keys.First();

        var doc = new ThemeDocument { Name = "QA composition" };
        doc = composer.ApplyPreset(doc, preset).Theme;
        doc = composer.SetUserProperty(doc, preset.ComponentId, key, JsonValue.Create("qa-user-value"));
        await NewLibrary().SaveAsync(doc);

        var loaded = (await NewLibrary().GetAsync(doc.Id))!;
        var comp = loaded.Components[preset.ComponentId];
        Assert.Equal(preset.Id, comp.PresetId);
        Assert.Equal(Owners.User, comp.Ownership[key]);
        Assert.Equal("qa-user-value", (string?)comp.Properties[key]);
        foreach (var k in preset.Properties.Keys.Skip(1)) Assert.Equal(Owners.Preset(preset.Id), comp.Ownership[k]);

        // Re-applying the preset after the restart keeps the user's value and reports the conflict.
        var again = composer.ApplyPreset(loaded, preset);
        Assert.Contains(again.Conflicts, c => c.Key == key && c.CurrentOwner == Owners.User);
        Assert.Equal("qa-user-value", (string?)again.Theme.Components[preset.ComponentId].Properties[key]);
        Assert.NotEmpty(await NewLibrary().HistoryAsync(doc.Id));
    }

    public void Dispose() => _sb.Dispose();
}
