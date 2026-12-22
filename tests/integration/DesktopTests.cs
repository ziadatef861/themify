using System.Text.Json.Nodes;

namespace Themify.Integration.Tests;

/// <summary>Themify.Desktop picks up desktop.json edits without a restart and reports them in desktop-status.json.</summary>
public sealed class DesktopTests : IDisposable
{
    readonly Sandbox _sb = new();
    string ConfigPath => Path.Combine(_sb.DataDir, "desktop.json");
    string StatusPath => Path.Combine(_sb.DataDir, "desktop-status.json");

    // The launcher only shows a window on its hotkey, so enabling it draws nothing on the user's desktop.
    const string Utility = "launcher";

    void WriteConfig(bool enabled)
    {
        var json = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["utilities"] = new JsonObject { [Utility] = new JsonObject { ["enabled"] = enabled, ["preset"] = "default", ["config"] = new JsonObject() } },
        };
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, json.ToJsonString());
        File.Move(tmp, ConfigPath, overwrite: true); // same atomic replace the App uses
    }

    JsonNode? ReadStatus()
    {
        try { return File.Exists(StatusPath) ? JsonNode.Parse(File.ReadAllText(StatusPath)) : null; }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { return null; } // mid-rewrite
    }

    // desktop-status.json: { "<utilityId>": { "status": "Stopped|Running|Unavailable|Failed", "reason": ... } }
    string? UtilityState() => (string?)ReadStatus()?[Utility]?["status"];

    [Fact]
    public async Task Desktop_json_change_is_hot_reloaded()
    {
        WriteConfig(enabled: false);
        var p = _sb.Start("Themify.Desktop.exe");
        Assert.True(await Sandbox.WaitUntil(() => UtilityState() is not null, TimeSpan.FromSeconds(20)),
            $"desktop-status.json with a '{Utility}' entry did not appear. Status: {ReadStatus()?.ToJsonString() ?? "(missing)"}");
        Assert.Equal("Stopped", UtilityState());

        WriteConfig(enabled: true);
        Assert.True(await Sandbox.WaitUntil(() => UtilityState() == "Running", TimeSpan.FromSeconds(10)),
            $"desktop.json edit was not picked up. Status: {ReadStatus()?.ToJsonString()}");
        Assert.False(p.HasExited, "Themify.Desktop must hot-apply, not restart");

        WriteConfig(enabled: false);
        Assert.True(await Sandbox.WaitUntil(() => UtilityState() == "Stopped", TimeSpan.FromSeconds(10)), $"disable not applied: {ReadStatus()?.ToJsonString()}");
    }

    [Fact]
    public async Task Malformed_desktop_json_does_not_crash()
    {
        WriteConfig(enabled: false);
        var p = _sb.Start("Themify.Desktop.exe");
        Assert.True(await Sandbox.WaitUntil(() => ReadStatus() is not null, TimeSpan.FromSeconds(20)), "desktop-status.json did not appear");
        File.WriteAllText(ConfigPath, "{ not json");
        await Task.Delay(3000);
        Assert.False(p.HasExited, "a malformed desktop.json must be reported, not crash the tray host");
    }

    [Fact(Skip = "Live session: Island/Dock run Themify-hosted mods that patch explorer.exe and draw over the real taskbar. Manual only.")]
    public void Island_and_dock_render_over_taskbar() { }

    public void Dispose() => _sb.Dispose();
}
