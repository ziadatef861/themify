using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Themify.Core.Services;

namespace Themify.Integration.Tests;

/// <summary>
/// Core ModManager writes a setting → Local\Themify.Mod.&lt;id&gt;.SettingsChanged → the runtime inside the target calls
/// Wh_ModSettingsChanged → status.json. Uses the modhost test build (out\modhost-test, produced by
/// native\modhost\test.ps1): themify-test-mod only matches ThemifyTestTarget.exe, so no real process is injected.
/// </summary>
public sealed class ModTests : IDisposable
{
    const string ModId = "themify-test-mod";
    readonly Sandbox _sb = new();
    readonly List<Process> _procs = new();
    static string TestOut => Path.Combine(Stage.RepoRoot, "out", "modhost-test");
    string ModsRoot => _sb.RegRoot + @"\Mods";

    Process StartRaw(string exe, string args)
    {
        Assert.True(File.Exists(exe), $"{exe} not found. Run native\\modhost\\test.ps1 (scripts\\test-all.ps1 does) first.");
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        psi.Environment["THEMIFY_DATA_DIR"] = _sb.DataDir;
        psi.Environment["THEMIFY_MODS_REGROOT"] = ModsRoot;
        var p = Process.Start(psi)!;
        _procs.Add(p);
        return p;
    }

    JsonNode? ModStatus()
    {
        try { return JsonNode.Parse(File.ReadAllText(Path.Combine(_sb.DataDir, "mods", "status.json")))?[ModId]; }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { return null; }
    }

    object? Storage(string name) => Registry.CurrentUser.OpenSubKey($@"{ModsRoot}\{ModId}\Storage")?.GetValue(name);

    [Fact]
    public async Task Settings_write_signals_running_mod_and_status_reports_it()
    {
        var mods = new ModManager(new ModCatalog([new ModInfo(ModId, "Themify test mod", "", "1.0", "Themify", "", ["ThemifyTestTarget.exe"], [], [])]), ModsRoot);
        await mods.SetEnabledAsync(ModId, true);
        await mods.WriteSettingsAsync(ModId, new Dictionary<string, JsonNode?> { ["intSetting"] = 42 });

        StartRaw(Path.Combine(TestOut, "ThemifyModHost.exe"), "");
        var state = Path.Combine(_sb.DataDir, "target-state.json");
        var target = StartRaw(Path.Combine(TestOut, "target", "ThemifyTestTarget.exe"),
            $"\"{state}\" \"{Path.Combine(TestOut, "target", "v1", "ThemifyTestLib.dll")}\"");

        Assert.True(await Sandbox.WaitUntil(() => (string?)ModStatus()?["status"] == "Running"
                && (ModStatus()?["processes"] as JsonArray)?.Any(p => (int?)p == target.Id) == true, TimeSpan.FromSeconds(30)),
            $"status.json never showed {ModId} Running in pid {target.Id}: {ModStatus()?.ToJsonString() ?? "(missing)"}");
        Assert.True(await Sandbox.WaitUntil(() => Storage("s_int") is 42, TimeSpan.FromSeconds(10)), $"init saw s_int={Storage("s_int")}");

        await mods.WriteSettingsAsync(ModId, new Dictionary<string, JsonNode?> { ["intSetting"] = 77, ["strSetting"] = "from-qa" });
        Assert.True(await Sandbox.WaitUntil(() => Storage("s_int") is 77 && (string?)Storage("s_str") == "from-qa", TimeSpan.FromSeconds(10)),
            $"Wh_ModSettingsChanged did not see the write: s_int={Storage("s_int")} s_str={Storage("s_str")} count={Storage("settingsChangedCount")}");
        Assert.True(Storage("settingsChangedCount") is int n && n >= 1);
        Assert.Equal("Running", (string?)ModStatus()?["status"]);
        Assert.Null(Registry.CurrentUser.OpenSubKey(@"Software\Themify\Mods\" + ModId)); // live root untouched
    }

    [Fact(Skip = "Live session: enabling a real mod (taskbar/start/explorer stylers, Dynamic Island) injects into explorer.exe and other user processes. Manual only.")]
    public void Real_mod_injects_into_explorer() { }

    public void Dispose()
    {
        foreach (var p in _procs)
        {
            try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(5000); } } catch (InvalidOperationException) { }
            p.Dispose();
        }
        _sb.Dispose();
    }
}
