using System.Text.Json.Nodes;
using Themify.Core.Services;
using Themify.Desktop.Runtime;
using Themify.Desktop.Widgets;

namespace Themify.Desktop.Tests;

[Collection("env")]
public class StateTests
{
    static string StatePath => DesktopState.PathFor(ThemifyPaths.Root);

    [Fact]
    public void App_saving_desktop_json_does_not_lose_widget_or_pin_state_and_Desktop_never_writes_it()
    {
        using var dir = new TempDataDir();
        using var app = new JsonSettingsStore<DesktopRuntimeSettings>(ThemifyPaths.DesktopSettings);
        app.Save(new DesktopRuntimeSettings { Utilities = { ["widgets"] = new UtilitySettings { Enabled = true } } });
        var appBytes = File.ReadAllBytes(ThemifyPaths.DesktopSettings);

        using (var state = DesktopState.Open(StatePath, ThemifyPaths.DesktopSettings))
        {
            DesktopServices.StateStore = state;
            try
            {
                var w = new WidgetInstance { Id = "w1", Type = "clock", Placement = new Placement { Monitor = @"\.\DISPLAY1", X = 40, Y = 60 } };
                DesktopServices.SaveState("widgets", c => c["instances"] = WidgetLayout.Write([w]));
                DesktopServices.SaveState("launcher", c => c["pinned"] = new JsonArray("C:\app.lnk"));
            }
            finally { DesktopServices.StateStore = null; }
        }
        Assert.Equal(appBytes, File.ReadAllBytes(ThemifyPaths.DesktopSettings));   // Desktop wrote nothing to desktop.json

        // App saves its (stale) in-memory copy with a new flag
        var s = app.Current;
        s.Utilities["launcher"] = new UtilitySettings { Enabled = true, Config = { ["hotkey"] = "Ctrl+Space" } };
        app.Save(s);

        using var reopened = DesktopState.Open(StatePath, ThemifyPaths.DesktopSettings);
        var inst = Assert.Single(WidgetLayout.Read(reopened.Current.Utilities["widgets"]));
        Assert.Equal((@"\.\DISPLAY1", 40, 60), (inst.Placement.Monitor, inst.Placement.X, inst.Placement.Y));
        Assert.Equal("C:\app.lnk", (string?)((JsonArray)reopened.Current.Utilities["launcher"]["pinned"]!)[0]);
        Assert.DoesNotContain("instances", File.ReadAllText(ThemifyPaths.DesktopSettings));
    }

    [Fact]
    public void First_run_migrates_desktop_owned_fields_once_and_leaves_desktop_json_untouched()
    {
        using var dir = new TempDataDir();
        File.WriteAllText(ThemifyPaths.DesktopSettings, """
            {"schemaVersion":1,"utilities":{
              "widgets":{"enabled":true,"config":{"instances":[{"id":"a","type":"notes","config":{"text":"hi"}}]}},
              "launcher":{"enabled":true,"config":{"hotkey":"Alt+Space","pinned":["x.lnk"],"usage":{"x.lnk":3},"layout":"grid"}},
              "media":{"enabled":true,"config":{"expanded":true,"placement":{"x":5,"y":6}}}}}
            """);
        var before = File.ReadAllBytes(ThemifyPaths.DesktopSettings);

        using (var state = DesktopState.Open(StatePath, ThemifyPaths.DesktopSettings))
        {
            var u = state.Current.Utilities;
            Assert.Equal("hi", (string?)WidgetLayout.Read(u["widgets"])[0].Config["text"]);
            Assert.Equal(3, (int?)u["launcher"]["usage"]!["x.lnk"]);
            Assert.Equal("grid", (string?)u["launcher"]["layout"]);
            Assert.False(u["launcher"].ContainsKey("hotkey"));               // App-owned settings are not copied
            Assert.True((bool?)u["media"]["expanded"]);
            Assert.Equal(5, (int?)u["media"]["placement"]!["x"]);
        }
        Assert.Equal(before, File.ReadAllBytes(ThemifyPaths.DesktopSettings));
        Assert.True(File.Exists(StatePath));

        // later edits to desktop.json do not re-migrate over existing state
        File.WriteAllText(ThemifyPaths.DesktopSettings, """{"utilities":{"launcher":{"config":{"pinned":["other.lnk"]}}}}""");
        using var again = DesktopState.Open(StatePath, ThemifyPaths.DesktopSettings);
        Assert.Equal("x.lnk", (string?)again.Current.Utilities["launcher"]["pinned"]![0]);
    }

    [Fact]
    public void Corrupt_desktop_json_migrates_to_empty_state_without_touching_it()
    {
        using var dir = new TempDataDir();
        File.WriteAllText(ThemifyPaths.DesktopSettings, "{not json");
        using var state = DesktopState.Open(StatePath, ThemifyPaths.DesktopSettings);
        Assert.Empty(state.Current.Utilities);
        Assert.Equal("{not json", File.ReadAllText(ThemifyPaths.DesktopSettings));
    }
}
