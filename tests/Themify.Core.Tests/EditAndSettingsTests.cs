using System.Text.Json.Nodes;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Core.Tests;

public sealed class EditSessionTests : IDisposable
{
    readonly TempData _data = new();
    public void Dispose() => _data.Dispose();

    static ThemeDocument Rename(ThemeDocument d, string name) { d.Name = name; return d; }

    [Fact]
    public void UndoRedoWalksSnapshots()
    {
        using var s = new ThemeEditSession(new ThemeDocument { Name = "A" }, new ThemeLibrary(_data.Root, PresetCatalog.LoadEmbedded()));
        s.Apply(d => Rename(d, "B"), "rename");
        s.Apply(d => Rename(d, "C"), "rename");
        Assert.True(s.IsDirty);
        s.Undo();
        Assert.Equal("B", s.Current.Name);
        s.Undo();
        Assert.Equal("A", s.Current.Name);
        Assert.False(s.CanUndo);
        s.Redo();
        Assert.Equal("B", s.Current.Name);
        s.Apply(d => Rename(d, "D"), "rename");
        Assert.False(s.CanRedo); // a new edit clears redo
    }

    [Fact]
    public void UndoIsCappedAt200()
    {
        using var s = new ThemeEditSession(new ThemeDocument { Name = "0" }, new ThemeLibrary(_data.Root, PresetCatalog.LoadEmbedded()));
        for (var i = 1; i <= 250; i++) s.Apply(d => Rename(d, i.ToString()), "n");
        var undone = 0;
        while (s.CanUndo) { s.Undo(); undone++; }
        Assert.Equal(200, undone);
        Assert.Equal("50", s.Current.Name);
    }

    [Fact]
    public async Task DraftIsAutosavedAfterDebounceAndClearedOnSave()
    {
        var lib = new ThemeLibrary(_data.Root, PresetCatalog.LoadEmbedded());
        var doc = new ThemeDocument { Name = "Draft" };
        using var s = new ThemeEditSession(doc, lib);
        s.Apply(d => Rename(d, "Edited 1"), "n");
        s.Apply(d => Rename(d, "Edited 2"), "n");
        Assert.Null(ThemeEditSession.LoadDraft(_data.Root, doc.Id)); // debounced, not written yet
        await Wait.Until(() => ThemeEditSession.LoadDraft(_data.Root, doc.Id) is not null, 6000);
        Assert.Equal("Edited 2", ThemeEditSession.LoadDraft(_data.Root, doc.Id)!.Name);

        await s.SaveAsync();
        Assert.False(s.IsDirty);
        Assert.Null(ThemeEditSession.LoadDraft(_data.Root, doc.Id));
        Assert.Equal("Edited 2", (await lib.GetAsync(doc.Id))!.Name);
    }

    [Fact]
    public void CorruptDraftLoadsAsNull()
    {
        Directory.CreateDirectory(_data.Path("drafts"));
        File.WriteAllText(_data.Path("drafts", "x.json"), "{oops");
        Assert.Null(ThemeEditSession.LoadDraft(_data.Root, "x"));
    }
}

public sealed class SettingsStoreTests : IDisposable
{
    readonly TempData _data = new();
    public void Dispose() => _data.Dispose();

    [Fact]
    public void SaveIsAtomicAndRoundTrips()
    {
        var path = _data.Path("settings.json");
        using (var store = new JsonSettingsStore<AppSettings>(path))
        {
            Assert.Equal(15, store.Current.PreviewTimeoutSeconds); // defaults when missing
            store.Save(new AppSettings { AccentColor = "#112233", PreviewTimeoutSeconds = 30 });
        }
        Assert.Empty(Directory.GetFiles(_data.Root, "*.tmp"));
        using var reopened = new JsonSettingsStore<AppSettings>(path);
        Assert.Equal("#112233", reopened.Current.AccentColor);
        Assert.Equal(30, reopened.Current.PreviewTimeoutSeconds);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"previewTimeoutSeconds": "fifteen"}""")]
    [InlineData("""{"appTheme": "Neon"}""")]
    public void CorruptFileIsBackedUpAndDefaultsLoad(string content)
    {
        var path = _data.Path("settings.json");
        File.WriteAllText(path, content);
        using var store = new JsonSettingsStore<AppSettings>(path);
        Assert.Equal("Dark", store.Current.AppTheme);
        Assert.Equal(content, File.ReadAllText(path + ".bad"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task ExternalWriteRaisesChanged()
    {
        var path = _data.Path("desktop.json");
        using var store = new JsonSettingsStore<DesktopRuntimeSettings>(path);
        store.Save(new DesktopRuntimeSettings());
        var changed = 0;
        store.Changed += (_, _) => Interlocked.Increment(ref changed);
        await Task.Delay(400);
        Assert.Equal(0, changed); // our own save is not reported

        using (var other = new JsonSettingsStore<DesktopRuntimeSettings>(path))
            other.Save(new DesktopRuntimeSettings { Utilities = { ["island"] = new UtilitySettings { Enabled = true, Config = { ["x"] = JsonValue.Create(1) } } } });
        await Wait.Until(() => changed > 0, 5000);
        Assert.True(store.Current.Utilities["island"].Enabled);
    }
}
