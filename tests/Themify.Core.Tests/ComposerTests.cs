using System.Text.Json.Nodes;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Core.Tests;

public class ComposerTests
{
    readonly ThemeComposer _c = new();
    static readonly PresetCatalog Catalog = PresetCatalog.LoadEmbedded();
    const string TaskbarKey = "mod.windows-11-taskbar-styler.theme";

    [Fact]
    public void PresetWritesOnlyItsComponentAndSetsOwnership()
    {
        var theme = _c.ApplyPreset(new ThemeDocument(), Catalog.Find("windows-11-start-menu-styler:WindowGlass")!).Theme;
        var before = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(theme.Components["startMenu"]));

        var r = _c.ApplyPreset(theme, Catalog.Find("windows-11-taskbar-styler:WindowGlass")!);

        Assert.Empty(r.Conflicts);
        Assert.Equal("WindowGlass", (string?)r.Theme.Components["taskbar"].Properties[TaskbarKey]);
        Assert.Equal("preset:windows-11-taskbar-styler:WindowGlass", r.Theme.Components["taskbar"].Ownership[TaskbarKey]);
        Assert.True(JsonNode.DeepEquals(before, JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(r.Theme.Components["startMenu"]))));
        Assert.False(theme.Components.ContainsKey("taskbar")); // input untouched
    }

    [Fact]
    public void PresetNeverOverwritesUserKeyUnlessAsked()
    {
        var theme = _c.SetUserProperty(new ThemeDocument(), "taskbar", TaskbarKey, JsonValue.Create("Matter"));
        var preset = Catalog.Find("windows-11-taskbar-styler:DockLike")!;

        var keep = _c.ApplyPreset(theme, preset);
        var conflict = Assert.Single(keep.Conflicts);
        Assert.Equal(("taskbar", TaskbarKey, "user"), (conflict.ComponentId, conflict.Key, conflict.CurrentOwner));
        Assert.Equal("Matter", (string?)keep.Theme.Components["taskbar"].Properties[TaskbarKey]);
        Assert.Equal(Owners.User, keep.Theme.Components["taskbar"].Ownership[TaskbarKey]);

        var take = _c.ApplyPreset(theme, preset, ConflictPolicy.TakeIncoming);
        Assert.Equal("DockLike", (string?)take.Theme.Components["taskbar"].Properties[TaskbarKey]);
        Assert.Equal(Owners.Preset(preset.Id), take.Theme.Components["taskbar"].Ownership[TaskbarKey]);
    }

    [Fact]
    public void SwitchingPresetReplacesPresetOwnedValue()
    {
        var t = _c.ApplyPreset(new ThemeDocument(), Catalog.Find("windows-11-taskbar-styler:Matter")!).Theme;
        var r = _c.ApplyPreset(t, Catalog.Find("windows-11-taskbar-styler:Bubbles")!);
        Assert.Empty(r.Conflicts);
        Assert.Equal("Bubbles", (string?)r.Theme.Components["taskbar"].Properties[TaskbarKey]);
        Assert.Equal("windows-11-taskbar-styler:Bubbles", r.Theme.Components["taskbar"].PresetId);
    }

    [Fact]
    public void ModeAndAccentPresetsCoexistInColors()
    {
        var t = _c.ApplyPreset(new ThemeDocument(), Catalog.Find("native:dark-mode")!).Theme;
        t = _c.ApplyPreset(t, Catalog.Find("native:accent-violet")!).Theme;
        var colors = t.Components["colors"].Properties;
        Assert.False((bool)colors["native.appsUseLightTheme"]!);
        Assert.Equal("#8B5CF6", (string?)colors["native.accentColor"]);
    }

    [Fact]
    public void ResetAndUserPropertyRemoval()
    {
        var t = _c.SetUserProperty(new ThemeDocument(), "island", "runtime.enabled", JsonValue.Create(true));
        t = _c.SetUserProperty(t, "island", "runtime.enabled", null);
        Assert.Empty(t.Components["island"].Properties);
        Assert.False(_c.ResetComponent(t, "island").Components.ContainsKey("island"));
        Assert.Throws<ArgumentException>(() => _c.SetUserProperty(t, "island", "bogus", JsonValue.Create(1)));
    }

    [Fact]
    public void ValidateReportsCrossComponentConflictsOnly()
    {
        var t = _c.ApplyPreset(new ThemeDocument(), Catalog.Find("windows-11-taskbar-styler:DockLike")!).Theme;
        t = _c.SetUserProperty(t, "dock", TaskbarKey, JsonValue.Create("DockLike"));
        Assert.Empty(_c.Validate(t)); // same value: no conflict
        t = _c.SetUserProperty(t, "dock", TaskbarKey, JsonValue.Create("Matter"));
        var c = Assert.Single(_c.Validate(t));
        Assert.Equal(TaskbarKey, c.Key);
    }

    [Fact]
    public void PlanSplitsBackends()
    {
        var t = _c.ApplyPreset(new ThemeDocument(), Catalog.Find("windows-11-taskbar-styler:Matter")!).Theme;
        t = _c.ApplyPreset(t, Catalog.Find("native:dark-mode")!).Theme;
        t = _c.SetUserProperty(t, "island", "runtime.enabled", JsonValue.Create(true));
        t = _c.SetUserProperty(t, "island", "runtime.position", JsonValue.Create("top-center"));
        var current = new DesktopRuntimeSettings { Utilities = { ["dock"] = new UtilitySettings { Enabled = true } } };

        var (changes, runtime) = _c.Plan(t, current);

        Assert.Equal(["colors", "taskbar"], changes.Select(c => c.Component));
        Assert.All(changes.SelectMany(c => c.Properties.Keys), k => Assert.False(k.StartsWith("runtime.")));
        Assert.True(runtime.Utilities["island"].Enabled);
        Assert.Equal("top-center", (string?)runtime.Utilities["island"].Config["position"]);
        Assert.True(runtime.Utilities["dock"].Enabled); // untouched utility kept
        Assert.False(current.Utilities.ContainsKey("island")); // input untouched
    }
}
