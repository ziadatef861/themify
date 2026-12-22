using System.Text.Json.Nodes;
using Themify.CatalogGen;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Core.Tests;

public class CatalogTests
{
    static string Normalize(string s) => s.ReplaceLineEndings("\n");

    [Fact]
    public void CommittedCatalogMatchesFreshGeneration()
    {
        var (mods, presets) = CatalogGenerator.Generate(Path.Combine(Repo.Root, "mods"));
        Assert.Equal(Normalize(mods), Normalize(File.ReadAllText(Path.Combine(Repo.Root, "catalog", "mods.json"))));
        Assert.Equal(Normalize(presets), Normalize(File.ReadAllText(Path.Combine(Repo.Root, "catalog", "presets.json"))));
    }

    [Fact]
    public void EveryModParsesWithNonEmptySettings()
    {
        var files = Directory.GetFiles(Path.Combine(Repo.Root, "mods"), "*.wh.cpp");
        Assert.Equal(8, files.Length);
        foreach (var f in files)
        {
            var mod = CatalogGenerator.ParseMod(File.ReadAllText(f), Path.GetFileName(f));
            Assert.Equal(Path.GetFileName(f), mod.Id + ".wh.cpp");
            Assert.False(string.IsNullOrEmpty(mod.Name));
            Assert.False(string.IsNullOrEmpty(mod.Version));
            Assert.NotEmpty(mod.Include);
            Assert.NotEmpty(mod.Settings);
            Assert.All(mod.Settings, s => Assert.Contains(s.Type, new[] { "string", "int", "bool", "object", "array" }));
        }
    }

    [Fact]
    public void SettingsTreesKeepWindhawkShapes()
    {
        var mods = ModCatalog.LoadEmbedded();
        Assert.Equal(8, mods.Mods.Count);
        var taskbar = mods.Find("windows-11-taskbar-styler")!;
        Assert.Equal(["explorer.exe"], taskbar.Include);
        Assert.Equal(["x86-64"], taskbar.Architecture);

        var controlStyles = taskbar.Settings.Single(s => s.Key == "controlStyles");
        Assert.Equal("array", controlStyles.Type);
        Assert.Equal("object", controlStyles.Children.Single().Type);
        Assert.Equal(["target", "styles"], controlStyles.Children.Single().Children.Select(c => c.Key));

        var defaults = ModManager.Defaults(taskbar);
        Assert.Equal("", (string?)defaults["controlStyles[0].target"]);
        Assert.Equal("", (string?)defaults["controlStyles[0].styles[0]"]);
        Assert.False((bool)defaults["clickThroughTaskbar"]!);

        var island = mods.Find("dynamic-island-for-windows")!;
        var appearance = island.Settings.Single(s => s.Key == "Appearance");
        Assert.Equal("object", appearance.Type);
        Assert.Contains(appearance.Children, c => c.Key == "Position" && c.Options.Any(o => o.Value == "top-center"));
        Assert.Equal("1.0", (string?)ModManager.Defaults(island)["Appearance.SizeScale"]); // quoted YAML scalar stays a string

        var dock = mods.Find("taskbar-dock-animation")!;
        Assert.Equal(130, (int)dock.Settings.Single(s => s.Key == "MaxScale").Default!);
        Assert.Equal("Maximum scale (%)", dock.Settings.Single(s => s.Key == "MaxScale").Title); // localized $name:xx ignored
    }

    [Fact]
    public void StylerPresetsMatchParsedThemeOptions()
    {
        var catalog = PresetCatalog.LoadEmbedded();
        var mods = ModCatalog.LoadEmbedded();
        foreach (var (modId, component) in new[] { ("windows-11-taskbar-styler", ComponentIds.Taskbar),
                     ("windows-11-start-menu-styler", ComponentIds.StartMenu), ("windows-11-notification-center-styler", ComponentIds.NotificationCenter) })
        {
            var options = mods.Find(modId)!.Settings.Single(s => s.Key == "theme").Options;
            var presets = catalog.ForComponent(component);
            Assert.Equal(options.Count, presets.Count);
            Assert.All(presets, p => Assert.Equal("mod:" + modId, p.Source));
            Assert.All(presets, p => Assert.Equal(options[presets.ToList().IndexOf(p)].Value, (string?)p.Properties[$"mod.{modId}.theme"]));
        }
        // Real counts from the current mod sources (option "" = no theme is included).
        Assert.Equal(55, catalog.ForComponent(ComponentIds.Taskbar).Count);
        Assert.Equal(38, catalog.ForComponent(ComponentIds.StartMenu).Count);
        Assert.Equal(18, catalog.ForComponent(ComponentIds.NotificationCenter).Count);
        Assert.Equal(9, catalog.ForComponent(ComponentIds.Colors).Count);

        var glass = catalog.Find("windows-11-taskbar-styler:WindowGlass")!;
        Assert.Equal("https://raw.githubusercontent.com/ramensoftware/windows-11-taskbar-styling-guide/main/Themes/WindowGlass/screenshot.png", glass.PreviewUrl);
        Assert.Null(catalog.Find("windows-11-taskbar-styler:(none)")!.PreviewUrl);
        Assert.All(catalog.All.Where(p => p.PreviewUrl is not null), p => Assert.StartsWith("https://", p.PreviewUrl));
    }

    [Fact]
    public void BuiltInThemesOnlyUseRealPresets()
    {
        var catalog = PresetCatalog.LoadEmbedded();
        var defs = JsonNode.Parse(File.ReadAllText(Path.Combine(Repo.Root, "catalog", "builtin-themes.json")))!.AsArray();
        Assert.InRange(defs.Count, 6, 8);
        foreach (var d in defs)
            foreach (var p in d!["presets"]!.AsArray())
                Assert.NotNull(catalog.Find((string)p!));
    }

    [Fact]
    public void ParseSettingsRejectsNonListRoot()
    {
        Assert.Throws<InvalidDataException>(() => CatalogGenerator.ParseSettings("key: value"));
        var s = CatalogGenerator.ParseSettings("- flag: TRUE\n  $name: Flag\n- n: -5\n- q: '7'\n");
        Assert.Equal(["bool", "int", "string"], s.Select(x => x.Type));
        Assert.Equal(-5, (int)s[1].Default!);
    }
}
