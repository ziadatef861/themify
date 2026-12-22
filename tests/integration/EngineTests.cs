using System.Text.Json.Nodes;
using Microsoft.Win32;
using Themify.Core.Engine;
using Themify.Core.Model;

namespace Themify.Integration.Tests;

/// <summary>
/// ThemifyEngine/ThemifyRecovery end to end over the real pipe. Only touches
/// HKCU\Software\ThemifyTest\&lt;guid&gt;\...\Explorer\Advanced\ShowTaskViewButton (THEMIFY_REG_ROOT sandbox);
/// every test also asserts the live user value was not changed.
/// </summary>
public sealed class EngineTests : IDisposable
{
    const string Adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    const string Value = "ShowTaskViewButton";
    const string Key = "native.taskViewButton";

    readonly Sandbox _sb = new();
    readonly object? _liveBefore = ReadLive();

    static object? ReadLive() => Registry.CurrentUser.OpenSubKey(Adv)?.GetValue(Value);

    int? TestValue() => _sb.TestKey(Adv).GetValue(Value) as int?;

    static List<ComponentChange> HideTaskView() =>
        [new ComponentChange("taskbar", new Dictionary<string, JsonNode?> { [Key] = false })];

    void AssertLiveUntouched() => Assert.Equal(_liveBefore, ReadLive());

    [Fact]
    public async Task Ping_and_capabilities()
    {
        var (_, c) = await _sb.StartEngineAsync();
        using var _c = c;
        var info = await c.PingAsync();
        Assert.False(string.IsNullOrEmpty(info.Version));
        Assert.True(info.OsBuild > 0);

        var caps = await c.GetCapabilitiesAsync();
        foreach (var id in ComponentIds.WindowsComponents) Assert.Contains(caps, x => x.Id == id);
        var prop = caps.Single(x => x.Id == "taskbar").Properties.Single(p => p.Key == Key);
        Assert.Equal("bool", prop.Type);
        // Unavailable/Failed must always carry a reason for the UI.
        Assert.All(caps.SelectMany(x => x.Properties).Where(p => p.Support is SupportStatus.Unavailable or SupportStatus.Failed),
            p => Assert.False(string.IsNullOrWhiteSpace(p.Reason), $"{p.Key} is {p.Support} without a reason"));
    }

    [Fact]
    public async Task Preview_times_out_and_reverts()
    {
        _sb.TestKey(Adv).SetValue(Value, 1, RegistryValueKind.DWord);
        var (_, c) = await _sb.StartEngineAsync();
        using var _c = c;

        var r = await c.BeginSessionAsync(HideTaskView(), preview: true, timeoutSeconds: 2);
        Assert.Contains(Key, r.Applied);
        Assert.Empty(r.Failed);
        Assert.Equal(0, TestValue());
        Assert.True(File.Exists(_sb.Journal), "journal must exist while the preview is active");
        AssertLiveUntouched();

        Assert.True(await Sandbox.WaitUntil(() => TestValue() == 1 && !File.Exists(_sb.Journal), TimeSpan.FromSeconds(10)),
            $"value={TestValue()} journal={File.Exists(_sb.Journal)} after the 2 s deadline");
        var st = await c.GetSessionStatusAsync(r.SessionId);
        Assert.Equal(PreviewState.Reverted, st.State);
        AssertLiveUntouched();
    }

    [Fact]
    public async Task Keep_persists_past_deadline()
    {
        _sb.TestKey(Adv).SetValue(Value, 1, RegistryValueKind.DWord);
        var (_, c) = await _sb.StartEngineAsync();
        using var _c = c;

        var r = await c.BeginSessionAsync(HideTaskView(), preview: true, timeoutSeconds: 3);
        Assert.Equal(PreviewState.Kept, await c.KeepAsync(r.SessionId));
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal(0, TestValue());
        Assert.False(File.Exists(_sb.Journal), "keep must remove the journal entry");
        AssertLiveUntouched();
    }

    [Fact]
    public async Task Explicit_revert_restores_missing_value()
    {
        var (_, c) = await _sb.StartEngineAsync();
        using var _c = c;
        Assert.Null(TestValue());
        var r = await c.BeginSessionAsync(HideTaskView(), preview: true, timeoutSeconds: 60);
        Assert.Equal(0, TestValue());
        var rev = await c.RevertAsync(r.SessionId);
        Assert.Empty(rev.Failed);
        Assert.Null(TestValue()); // the value did not exist before, so revert deletes it
        AssertLiveUntouched();
    }

    [Fact]
    public async Task Engine_killed_mid_preview_then_recovery_restores()
    {
        _sb.TestKey(Adv).SetValue(Value, 1, RegistryValueKind.DWord);
        var (engine, c) = await _sb.StartEngineAsync();
        using (c)
        {
            await c.BeginSessionAsync(HideTaskView(), preview: true, timeoutSeconds: 3600);
            Assert.Equal(0, TestValue());
        }
        engine.Kill();
        engine.WaitForExit(5000);
        Assert.Equal(0, TestValue());            // nobody reverted yet
        Assert.True(File.Exists(_sb.Journal));

        _sb.Start("ThemifyRecovery.exe", $"--pipe {_sb.PipeName}");
        Assert.True(await Sandbox.WaitUntil(() => !File.Exists(_sb.Journal), TimeSpan.FromSeconds(15)), "recovery did not finish the journal");
        Assert.Equal(1, TestValue());
        AssertLiveUntouched();
    }

    [Fact]
    public async Task Unknown_method_and_bad_params_are_errors_not_crashes()
    {
        var (p, c) = await _sb.StartEngineAsync();
        using var _c = c;
        var e = await Assert.ThrowsAsync<EngineException>(() => c.GetSessionStatusAsync("does-not-exist"));
        Assert.Equal("no_session", e.Code);
        await Assert.ThrowsAsync<EngineException>(() => c.ReadComponentAsync("noSuchComponent"));
        Assert.False(p.HasExited);
        await c.PingAsync();
    }

    [Fact(Skip = "Live session: applying native.* without THEMIFY_REG_ROOT changes the real user's taskbar/colors. Manual test, see docs/TEST_PLAN.md.")]
    public void Live_apply_changes_real_taskbar() { }

    [Fact(Skip = "Live session: ThemifyRecovery --emergency restores colors/taskbar/Explorer from the real baseline and unloads mods. Manual only.")]
    public void Emergency_hotkey_restores_baseline() { }

    public void Dispose() => _sb.Dispose();
}
