using System.Text.Json.Nodes;
using Themify.Core.Services;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop.Launcher;

public sealed class LauncherUtility : IDesktopUtility
{
    public string Id => "launcher";
    public string DisplayName => "Launcher";
    public UtilityStatus Status { get; private set; }
    public string? StatusReason { get; private set; }

    internal UtilitySettings Settings { get; private set; } = new();
    LauncherWindow? _window;
    int _hotkey;
    string? _hotkeySpec;
    internal string? HotkeyUsed { get; private set; }

    public void Start(UtilitySettings settings) { Apply(settings); Status = UtilityStatus.Running; }

    public void Apply(UtilitySettings settings)
    {
        Settings = settings;
        var spec = (string?)settings.Config.GetValueOrDefault("hotkey");
        if (spec != _hotkeySpec || _hotkey == 0)
        {
            Hotkeys.Unregister(_hotkey);
            _hotkeySpec = spec;
            var (id, used, err) = Hotkeys.Register(string.IsNullOrWhiteSpace(spec) ? ["Alt+Space", "Ctrl+Space"] : [spec], Activate);
            _hotkey = id; HotkeyUsed = used;
            StatusReason = id == 0 ? "No hotkey: " + err + ". Open from the tray." : err is null ? $"Hotkey {used}" : $"Hotkey {used} ({err})";
        }
        _window?.ApplySettings();
    }

    public void Stop()
    {
        Hotkeys.Unregister(_hotkey);
        _hotkey = 0; _hotkeySpec = null;
        _window?.Close();
        _window = null;
        Status = UtilityStatus.Stopped;
    }

    public void Activate()
    {
        if (_window is null)
        {
            _window = new LauncherWindow(this);
            _window.Closed += (_, _) => _window = null;
        }
        _window.Toggle();
    }

    // ---- state helpers (persisted in desktop-state.json → utilities.launcher) ----
    internal List<string> List(string key) => (DesktopServices.State(Id).GetValueOrDefault(key) as JsonArray)?.Select(n => (string?)n).OfType<string>().ToList() ?? [];
    internal int Usage(string id) => (int?)(DesktopServices.State(Id).GetValueOrDefault("usage") as JsonObject)?[id] ?? 0;
    internal Dictionary<string, List<string>> Groups() =>
        (DesktopServices.State(Id).GetValueOrDefault("groups") as JsonObject)?.ToDictionary(kv => kv.Key, kv => (kv.Value as JsonArray)?.Select(n => (string?)n).OfType<string>().ToList() ?? []) ?? new();
    internal IEnumerable<string> Recent(int n) =>
        ((DesktopServices.State(Id).GetValueOrDefault("lastUsed") as JsonObject) ?? new JsonObject()).OrderByDescending(kv => (string?)kv.Value).Take(n).Select(kv => kv.Key);

    internal void RecordLaunch(string id) => DesktopServices.SaveState(Id, c =>
    {
        var usage = c.GetValueOrDefault("usage") as JsonObject ?? new JsonObject();
        usage[id] = ((int?)usage[id] ?? 0) + 1;
        c["usage"] = usage;
        var last = c.GetValueOrDefault("lastUsed") as JsonObject ?? new JsonObject();
        last[id] = DateTime.UtcNow.ToString("O");
        // keep the recent map bounded
        foreach (var old in last.OrderByDescending(kv => (string?)kv.Value).Skip(50).Select(kv => kv.Key).ToList()) last.Remove(old);
        c["lastUsed"] = last;
    });

    internal void TogglePin(string id) => DesktopServices.SaveState(Id, c =>
    {
        var pins = List("pinned");
        if (!pins.Remove(id)) pins.Add(id);
        c["pinned"] = new JsonArray(pins.Select(p => (JsonNode)p).ToArray());
    });

    internal void AddToGroup(string group, string id) => DesktopServices.SaveState(Id, c =>
    {
        var g = c.GetValueOrDefault("groups") as JsonObject ?? new JsonObject();
        var arr = g[group] as JsonArray ?? new JsonArray();
        if (arr.All(n => (string?)n != id)) arr.Add(id);
        g[group] = arr;
        c["groups"] = g;
    });

    internal void RemoveFromGroup(string group, string id) => DesktopServices.SaveState(Id, c =>
    {
        if (c.GetValueOrDefault("groups") is not JsonObject g || g[group] is not JsonArray arr) return;
        foreach (var n in arr.Where(n => (string?)n == id).ToList()) arr.Remove(n);
        if (arr.Count == 0) g.Remove(group);
    });
}
