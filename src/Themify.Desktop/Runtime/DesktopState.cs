using System.Text.Json;
using System.Text.Json.Nodes;
using Themify.Core.Services;

namespace Themify.Desktop.Runtime;

/// <summary>
/// Desktop-owned runtime state in %LOCALAPPDATA%\Themify\desktop-state.json (widget instances and placement,
/// launcher pins/groups/usage/recents, media placement and view). Desktop never writes desktop.json (App-owned).
/// </summary>
public sealed class DesktopState
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, Dictionary<string, JsonNode?>> Utilities { get; set; } = new();

    public static string PathFor(string root) => Path.Combine(root, "desktop-state.json");

    /// <summary>Fields that earlier builds kept in desktop.json → utilities.&lt;id&gt;.config.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> MigratedKeys = new Dictionary<string, string[]>
    {
        ["widgets"] = ["instances"],
        ["launcher"] = ["pinned", "groups", "usage", "lastUsed", "layout"],
        ["media"] = ["placement", "expanded", "open", "lyrics"],
    };

    public static DesktopState Migrate(DesktopRuntimeSettings? settings)
    {
        var s = new DesktopState();
        if (settings is null) return s;
        foreach (var (id, keys) in MigratedKeys)
        {
            if (!settings.Utilities.TryGetValue(id, out var u)) continue;
            foreach (var k in keys)
                if (u.Config.TryGetValue(k, out var v) && v is not null)
                {
                    if (!s.Utilities.TryGetValue(id, out var d)) s.Utilities[id] = d = new();
                    d[k] = v.DeepClone();
                }
        }
        return s;
    }

    /// <summary>Opens desktop-state.json; on first run seeds it from desktop.json (read-only, never rewritten).</summary>
    public static JsonSettingsStore<DesktopState> Open(string statePath, string settingsPath)
    {
        if (!File.Exists(statePath) && File.Exists(settingsPath))
        {
            DesktopRuntimeSettings? old = null;
            try { old = JsonSerializer.Deserialize<DesktopRuntimeSettings>(File.ReadAllText(settingsPath), new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Log.Error("desktop-state migration", e); }
            var migrated = Migrate(old);
            var store = new JsonSettingsStore<DesktopState>(statePath);
            store.Save(migrated);
            return store;
        }
        return new JsonSettingsStore<DesktopState>(statePath);
    }
}
