using System.Text.Json.Nodes;
using Microsoft.Win32;
using Themify.Core.Services;

namespace Themify.Core.Tests;

public sealed class ModManagerTests : IDisposable
{
    const string Taskbar = "windows-11-taskbar-styler";
    readonly TempData _data = new();
    readonly string _root = @"Software\ThemifyTest\" + Guid.NewGuid().ToString("N");
    readonly ModManager _mm;

    public ModManagerTests()
    {
        Directory.CreateDirectory(_data.Path("bin"));
        _mm = new ModManager(ModCatalog.LoadEmbedded(), _root) { ModBinaryDir = _data.Path("bin"), StatusPath = _data.Path("status.json") };
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);
        using (var parent = Registry.CurrentUser.OpenSubKey(@"Software\ThemifyTest", writable: true))
            if (parent is { SubKeyCount: 0, ValueCount: 0 }) Registry.CurrentUser.DeleteSubKey(@"Software\ThemifyTest", false);
        _data.Dispose();
    }

    [Fact]
    public async Task ProcessOverridesRoundTripAsPipeSeparatedValues()
    {
        Assert.Empty(_mm.GetProcessOverrides(Taskbar).Include);
        await _mm.SetProcessOverridesAsync(Taskbar, new(["explorer.exe", " ", @"%ProgramFiles%\App\*.exe "], ["notepad.exe"]));
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{Taskbar}")!)
        {
            Assert.Equal(@"explorer.exe|%ProgramFiles%\App\*.exe", key.GetValue("Include"));
            Assert.Equal("notepad.exe", key.GetValue("Exclude"));
        }
        var o = _mm.GetProcessOverrides(Taskbar);
        Assert.Equal(["explorer.exe", @"%ProgramFiles%\App\*.exe"], o.Include);
        Assert.Equal(["notepad.exe"], o.Exclude);

        await _mm.SetProcessOverridesAsync(Taskbar, new([], []));
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{Taskbar}")!)
            Assert.Null(key.GetValue("Include") ?? key.GetValue("Exclude"));
        await Assert.ThrowsAsync<ArgumentException>(() => _mm.SetProcessOverridesAsync(Taskbar, new(["a|b"], [])));
        Assert.Throws<ArgumentException>(() => _mm.GetProcessOverrides("no-such-mod"));
    }

    [Fact]
    public async Task WritesWindhawkStyleValues()
    {
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\Themify.Mod.{Taskbar}.SettingsChanged");
        await _mm.WriteSettingsAsync(Taskbar, new Dictionary<string, JsonNode?>
        {
            ["theme"] = "WindowGlass",
            ["clickThroughTaskbar"] = true,
            ["controlStyles"] = new JsonArray(new JsonObject { ["target"] = "Taskbar.TaskbarFrame", ["styles"] = new JsonArray("Height=60", "Opacity=0.5") }),
        });
        Assert.True(signal.WaitOne(0));

        using (var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{Taskbar}\Settings")!)
        {
            Assert.Equal("WindowGlass", key.GetValue("theme"));
            Assert.Equal(RegistryValueKind.DWord, key.GetValueKind("clickThroughTaskbar"));
            Assert.Equal(1, key.GetValue("clickThroughTaskbar"));
            Assert.Equal("Taskbar.TaskbarFrame", key.GetValue("controlStyles[0].target"));
            Assert.Equal("Opacity=0.5", key.GetValue("controlStyles[0].styles[1]"));
        }

        var read = _mm.ReadSettings(Taskbar);
        Assert.Equal("WindowGlass", (string?)read["theme"]);
        Assert.True((bool)read["clickThroughTaskbar"]!);
        Assert.Equal("alert", (string?)read["xamlDiagnosticsHandling"]); // default from YAML

        var dock = "taskbar-dock-animation";
        await _mm.WriteSettingsAsync(dock, new Dictionary<string, JsonNode?> { ["MaxScale"] = 150 });
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{dock}\Settings")!)
            Assert.Equal(RegistryValueKind.DWord, key.GetValueKind("MaxScale"));
        Assert.Equal(150, (int)_mm.ReadSettings(dock)["MaxScale"]!);

        await _mm.WriteSettingsAsync(Taskbar, new Dictionary<string, JsonNode?> { ["theme"] = null });
        Assert.Equal("", (string?)_mm.ReadSettings(Taskbar)["theme"]);

        await _mm.ResetSettingsAsync(Taskbar);
        Assert.Null(Registry.CurrentUser.OpenSubKey($@"{_root}\{Taskbar}\Settings"));
        Assert.False((bool)_mm.ReadSettings(Taskbar)["clickThroughTaskbar"]!);
    }

    [Fact]
    public async Task StatusFollowsBinaryEnabledFlagAndHostReport()
    {
        Assert.Equal(ModRuntimeStatus.NotBuilt, _mm.GetStatus(Taskbar));
        File.WriteAllBytes(_data.Path("bin", Taskbar + ".dll"), [0]);
        Assert.Equal(ModRuntimeStatus.Disabled, _mm.GetStatus(Taskbar));

        await _mm.SetEnabledAsync(Taskbar, true);
        using (var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{Taskbar}")!)
            Assert.Equal(1, key.GetValue("Enabled"));
        Assert.Equal(ModRuntimeStatus.Enabled, _mm.GetStatus(Taskbar));

        File.WriteAllText(_data.Path("status.json"), $$$"""{"{{{Taskbar}}}":{"status":"running","error":null,"processes":[123]}}""");
        Assert.Equal(ModRuntimeStatus.Running, _mm.GetStatus(Taskbar));
        Assert.Null(_mm.GetError(Taskbar));

        File.WriteAllText(_data.Path("status.json"), $$$"""{"{{{Taskbar}}}":{"status":"failed","error":"symbol not found","processes":[]}}""");
        Assert.Equal(ModRuntimeStatus.Failed, _mm.GetStatus(Taskbar));
        Assert.Equal("symbol not found", _mm.GetError(Taskbar));

        File.WriteAllText(_data.Path("status.json"), "{torn");
        Assert.Equal(ModRuntimeStatus.Enabled, _mm.GetStatus(Taskbar));

        await _mm.SetEnabledAsync(Taskbar, false);
        Assert.Equal(ModRuntimeStatus.Disabled, _mm.GetStatus(Taskbar));
        Assert.Throws<ArgumentException>(() => _mm.GetStatus("not-a-mod"));
    }
}

public sealed class AutomationTests : IDisposable
{
    readonly TempData _data = new();
    public void Dispose() => _data.Dispose();

    static SystemState S(bool light = false, bool ac = true, int battery = 80, int displays = 1, int quns = 5, params string[] procs) =>
        new(light, ac, battery, procs.Select(AutomationEngine.ProcessKey).ToHashSet(), displays, quns);

    static AutomationRule Rule(string trigger, params (string, string)[] args) =>
        new() { Trigger = trigger, TriggerArgs = args.ToDictionary(a => a.Item1, a => a.Item2) };

    static readonly DateTime Mon0659 = new(2026, 11, 30, 6, 59, 0); // a Monday

    [Fact]
    public void TimeTriggerFiresOnceWhenCrossingOnMatchingDays()
    {
        var r = Rule("time", ("at", "07:00"), ("days", "Mon,Wed"));
        Assert.True(AutomationEngine.Fires(r, S(), S(), Mon0659, Mon0659.AddMinutes(2)));
        Assert.False(AutomationEngine.Fires(r, S(), S(), Mon0659.AddMinutes(2), Mon0659.AddMinutes(4)));
        Assert.False(AutomationEngine.Fires(r, S(), S(), Mon0659.AddDays(1), Mon0659.AddDays(1).AddMinutes(2))); // Tuesday
        Assert.True(AutomationEngine.Fires(Rule("time", ("at", "00:00")), S(), S(), new DateTime(2026, 12, 1, 23, 59, 59), new DateTime(2026, 12, 2, 0, 0, 1)));
        Assert.False(AutomationEngine.Fires(Rule("time", ("at", "7am")), S(), S(), Mon0659, Mon0659.AddMinutes(2)));
    }

    [Fact]
    public void StateTriggersAreEdgeTriggered()
    {
        Assert.True(AutomationEngine.Fires(Rule("colorMode", ("mode", "light")), S(light: false), S(light: true), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(Rule("colorMode", ("mode", "light")), S(light: true), S(light: true), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(Rule("colorMode", ("mode", "dark")), S(light: false), S(light: true), Mon0659, Mon0659));

        Assert.True(AutomationEngine.Fires(Rule("power", ("source", "battery")), S(ac: true), S(ac: false), Mon0659, Mon0659));
        Assert.True(AutomationEngine.Fires(Rule("power", ("source", "ac")), S(ac: false), S(ac: true), Mon0659, Mon0659));
        Assert.True(AutomationEngine.Fires(Rule("power", ("batteryBelow", "20")), S(ac: false, battery: 20), S(ac: false, battery: 19), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(Rule("power", ("batteryBelow", "20")), S(ac: false, battery: 19), S(ac: false, battery: 18), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(Rule("power", ("batteryBelow", "20")), S(ac: true, battery: 30), S(ac: true, battery: 10), Mon0659, Mon0659));

        var launch = Rule("appLaunch", ("process", "Steam.exe"));
        Assert.True(AutomationEngine.Fires(launch, S(), S(procs: "steam"), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(launch, S(procs: "steam"), S(procs: "steam"), Mon0659, Mon0659));
        Assert.True(AutomationEngine.Fires(Rule("appClose", ("process", "steam")), S(procs: "steam.exe"), S(), Mon0659, Mon0659));

        Assert.True(AutomationEngine.Fires(Rule("monitor", ("event", "connect")), S(displays: 1), S(displays: 2), Mon0659, Mon0659));
        Assert.True(AutomationEngine.Fires(Rule("monitor", ("event", "disconnect")), S(displays: 2), S(displays: 1), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(Rule("monitor", ("event", "connect")), S(displays: 2), S(displays: 1), Mon0659, Mon0659));

        Assert.True(AutomationEngine.Fires(Rule("fullscreen"), S(quns: 5), S(quns: 2), Mon0659, Mon0659));       // busy
        Assert.True(AutomationEngine.Fires(Rule("fullscreen"), S(quns: 5), S(quns: 4), Mon0659, Mon0659));       // presentation
        Assert.False(AutomationEngine.Fires(Rule("gaming"), S(quns: 5), S(quns: 2), Mon0659, Mon0659));
        Assert.True(AutomationEngine.Fires(Rule("gaming"), S(quns: 5), S(quns: 3), Mon0659, Mon0659));            // D3D full screen
        Assert.True(AutomationEngine.Fires(Rule("gaming", ("state", "exit")), S(quns: 3), S(quns: 5), Mon0659, Mon0659));
        Assert.False(AutomationEngine.Fires(Rule("manual"), S(), S(light: true), Mon0659, Mon0659));
    }

    [Fact]
    public async Task TickRunsActionsAndHonorsOverride()
    {
        var now = Mon0659;
        var state = S();
        var applied = new List<string>();
        var dark = new List<bool>();
        var toggled = new List<(string, bool)>();
        var app = new MemoryStore<AppSettings>();
        using var engine = new AutomationEngine(app, id => { applied.Add(id); return Task.CompletedTask; },
            (u, on) => { toggled.Add((u, on)); return Task.CompletedTask; }, d => { dark.Add(d); return Task.CompletedTask; },
            () => now, _ => state, _data.Path("automation.json"));
        var fired = new List<string>();
        engine.RuleFired += (_, id) => fired.Add(id);

        var morning = new AutomationRule { Name = "Morning", Trigger = "time", TriggerArgs = { ["at"] = "07:00" }, ActionArgs = { ["themeId"] = "builtin.mica-layers" } };
        var game = new AutomationRule { Name = "Game", Trigger = "gaming", Action = "toggleUtility", ActionArgs = { ["utility"] = "island", ["enabled"] = "false" } };
        var lightFollow = new AutomationRule { Name = "Follow", Trigger = "colorMode", TriggerArgs = { ["mode"] = "light" }, Action = "setColorMode", ActionArgs = { ["mode"] = "light" } };
        engine.Save([morning, game, lightFollow]);

        await engine.TickAsync(); // baseline
        now = now.AddMinutes(2);
        state = S(quns: 3, light: true);
        await engine.TickAsync();

        Assert.Equal(["builtin.mica-layers"], applied);
        Assert.Equal([("island", false)], toggled);
        Assert.Equal([false], dark);
        Assert.Equal([morning.Id, game.Id, lightFollow.Id], fired);

        engine.ManualOverride = true;
        state = S();
        await engine.TickAsync();
        state = S(quns: 3);
        await engine.TickAsync();
        Assert.Single(toggled);

        // Rules and override persist in automation.json.
        using var reloaded = new AutomationEngine(app, _ => Task.CompletedTask, (_, _) => Task.CompletedTask, _ => Task.CompletedTask,
            () => now, _ => state, _data.Path("automation.json"));
        Assert.Equal(3, reloaded.Rules.Count);
        Assert.True(reloaded.ManualOverride);
    }

    [Fact]
    public async Task ActiveThemeIsNotReappliedAndFailuresAreRecorded()
    {
        var app = new MemoryStore<AppSettings>();
        app.Save(new AppSettings { ActiveThemeId = "t1" });
        var applied = 0;
        using var engine = new AutomationEngine(app, _ => { applied++; return Task.CompletedTask; }, (_, _) => throw new InvalidOperationException("desktop not running"),
            _ => Task.CompletedTask, () => Mon0659, _ => S(), _data.Path("automation.json"));
        engine.Save([
            new AutomationRule { Id = "a", Trigger = "manual", ActionArgs = { ["themeId"] = "t1" } },
            new AutomationRule { Id = "b", Name = "Broken", Trigger = "manual", Action = "toggleUtility", ActionArgs = { ["utility"] = "dock" } },
        ]);
        await engine.RunRuleAsync("a");
        Assert.Equal(0, applied);
        await engine.RunRuleAsync("b");
        Assert.Contains("desktop not running", engine.LastError);
    }
}
