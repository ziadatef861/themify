using System.Text.Json.Nodes;
using Themify.Core.Services;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Tests;

public sealed class TempDataDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "themify-test-" + Guid.NewGuid().ToString("N"));
    readonly string? _old = Environment.GetEnvironmentVariable("THEMIFY_DATA_DIR");
    public TempDataDir() { Directory.CreateDirectory(Path); Environment.SetEnvironmentVariable("THEMIFY_DATA_DIR", Path); }
    public void Dispose() { Environment.SetEnvironmentVariable("THEMIFY_DATA_DIR", _old); try { Directory.Delete(Path, true); } catch (IOException) { } }
}

public class FakeUtility : IDesktopUtility
{
    public virtual string Id => "fake";
    public string DisplayName => Id;
    public UtilityStatus Status { get; set; }
    public string? StatusReason => null;
    public List<string> Calls { get; } = [];
    public virtual void Start(UtilitySettings s) { Calls.Add("start"); Status = UtilityStatus.Running; }
    public virtual void Apply(UtilitySettings s) => Calls.Add("apply:" + s.Config.GetValueOrDefault("v"));
    public void Stop() { Calls.Add("stop"); Status = UtilityStatus.Stopped; }
    public void Activate() => Calls.Add("activate");
}

public class ExplodingUtility : FakeUtility
{
    public override string Id => "boom";
    public override void Start(UtilitySettings s) => throw new InvalidOperationException("kaboom");
}

public class CtorThrowsUtility : FakeUtility
{
    public override string Id => "ctorThrows";
    public CtorThrowsUtility() => throw new InvalidOperationException("bad ctor");
}

[Collection("env")]
public class RuntimeTests
{
    static DesktopRuntimeSettings S(params (string id, bool on, string v)[] u) => new()
    {
        Utilities = u.ToDictionary(x => x.id, x => new UtilitySettings { Enabled = x.on, Config = new() { ["v"] = x.v } }),
    };

    [Fact]
    public void Discovery_finds_public_utilities_and_isolates_throwing_constructors()
    {
        var found = UtilityHost.Discover(typeof(RuntimeTests).Assembly);
        Assert.Contains(found, u => u is ExplodingUtility);
        var broken = Assert.Single(found, u => u.Id == "ctorThrows");
        Assert.Equal(UtilityStatus.Failed, broken.Status);
        Assert.Contains("bad ctor", broken.StatusReason);
    }

    [Fact]
    public void Discovery_finds_every_desktop_utility_with_contract_ids()
    {
        var ids = UtilityHost.Discover(typeof(UtilityHost).Assembly).Select(u => u.Id).ToList();
        foreach (var id in new[] { "widgets", "launcher", "media", "notifications" }) Assert.Contains(id, ids);
        Assert.All(ids, id => Assert.Contains(id, Themify.Core.Model.ComponentIds.RuntimeUtilities));
    }

    [Fact]
    public void Hot_apply_only_calls_what_changed()
    {
        using var dir = new TempDataDir();
        var f = new FakeUtility();
        var host = new UtilityHost([f], Path.Combine(dir.Path, "desktop-status.json"));
        host.ApplySettings(S(("fake", true, "a")));
        host.ApplySettings(S(("fake", true, "a")));   // identical → nothing
        host.ApplySettings(S(("fake", true, "b")));   // changed → Apply
        host.ApplySettings(S(("fake", false, "b")));  // disabled → Stop
        host.ApplySettings(S(("fake", false, "c")));  // disabled, changed → nothing
        Assert.Equal(["start", "apply:b", "stop"], f.Calls);
    }

    [Fact]
    public void A_throwing_utility_is_Failed_and_others_keep_running()
    {
        using var dir = new TempDataDir();
        var ok = new FakeUtility();
        var bad = new ExplodingUtility();
        var status = Path.Combine(dir.Path, "desktop-status.json");
        var host = new UtilityHost([bad, ok], status);
        host.ApplySettings(S(("boom", true, "x"), ("fake", true, "x")));
        Assert.Equal((UtilityStatus.Failed, "kaboom"), host.StatusOf(bad));
        Assert.Equal(UtilityStatus.Running, host.StatusOf(ok).Status);
        var json = JsonNode.Parse(File.ReadAllText(status))!;
        Assert.Equal("Failed", (string?)json["boom"]!["status"]);
        Assert.Equal("kaboom", (string?)json["boom"]!["reason"]);
        Assert.Equal("Running", (string?)json["fake"]!["status"]);
        Assert.False(File.Exists(status + ".tmp"));
    }

    [Fact]
    public void Activate_ignores_stopped_utilities()
    {
        using var dir = new TempDataDir();
        var f = new FakeUtility();
        var host = new UtilityHost([f], Path.Combine(dir.Path, "s.json"));
        host.Activate("fake");
        host.ApplySettings(S(("fake", true, "a")));
        host.Activate("fake");
        Assert.Equal(["start", "activate"], f.Calls);
    }

    [Fact]
    public void Settings_store_round_trips_desktop_json_in_THEMIFY_DATA_DIR()
    {
        using var dir = new TempDataDir();
        Assert.StartsWith(dir.Path, ThemifyPaths.DesktopSettings);
        using (var store = new JsonSettingsStore<DesktopRuntimeSettings>(ThemifyPaths.DesktopSettings))
            store.Save(S(("widgets", true, "1")));
        using var again = new JsonSettingsStore<DesktopRuntimeSettings>(ThemifyPaths.DesktopSettings);
        Assert.True(again.Current.Utilities["widgets"].Enabled);
    }
}

[CollectionDefinition("env", DisableParallelization = true)]
public class EnvCollection { }
