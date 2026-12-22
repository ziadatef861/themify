using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Themify.Core.Services;

/// <summary>
/// Enables and configures Themify-hosted mods. Settings live in HKCU\Software\Themify\Mods\&lt;id&gt;\Settings with Windhawk
/// value naming (<c>theme</c>, <c>controlStyles[0].target</c>); after a write the mod is signalled through
/// <c>Local\Themify.Mod.&lt;id&gt;.SettingsChanged</c>. Status comes from the mod host's status.json.
/// </summary>
public sealed class ModManager : IModManager
{
    readonly ModCatalog _catalog;
    readonly string _root;

    public ModManager(ModCatalog catalog) : this(catalog, @"Software\Themify\Mods") { }

    /// <param name="registryRoot">HKCU-relative key that holds one subkey per mod (tests use Software\ThemifyTest\&lt;guid&gt;).</param>
    public ModManager(ModCatalog catalog, string registryRoot)
    {
        _catalog = catalog;
        _root = registryRoot.TrimEnd('\\');
    }

    internal string ModBinaryDir { get; init; } = Path.Combine(AppContext.BaseDirectory, "mods");
    internal string StatusPath { get; init; } = Path.Combine(ThemifyPaths.Root, "mods", "status.json");

    public IReadOnlyList<ModInfo> Mods => _catalog.Mods;

    public ModRuntimeStatus GetStatus(string modId)
    {
        Require(modId);
        if (!File.Exists(Path.Combine(ModBinaryDir, modId + ".dll"))) return ModRuntimeStatus.NotBuilt;
        if (!IsEnabled(modId)) return ModRuntimeStatus.Disabled;
        return ((string?)ReadHostStatus(modId)?["status"])?.ToLowerInvariant() switch
        {
            "running" => ModRuntimeStatus.Running,
            "failed" or "error" => ModRuntimeStatus.Failed,
            _ => ModRuntimeStatus.Enabled,
        };
    }

    public string? GetError(string modId)
    {
        Require(modId);
        return (string?)ReadHostStatus(modId)?["error"] is { Length: > 0 } e ? e : null;
    }

    public Task SetEnabledAsync(string modId, bool enabled, CancellationToken ct = default)
    {
        Require(modId);
        return Task.Run(() =>
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"{_root}\{modId}");
            key.SetValue("Enabled", enabled ? 1 : 0, RegistryValueKind.DWord);
        }, ct);
    }

    public IReadOnlyDictionary<string, JsonNode?> ReadSettings(string modId)
    {
        var defaults = Defaults(Require(modId));
        var result = new Dictionary<string, JsonNode?>(defaults);
        using var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{modId}\Settings");
        if (key is null) return result;
        foreach (var name in key.GetValueNames())
        {
            switch (key.GetValue(name))
            {
                case int i:
                    result[name] = defaults.GetValueOrDefault(name) is JsonValue d && d.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                        ? JsonValue.Create(i != 0) : JsonValue.Create(i);
                    break;
                case string s: result[name] = JsonValue.Create(s); break;
            }
        }
        return result;
    }

    /// <summary>Merges values into the mod's settings; a null value deletes that setting (back to its default).</summary>
    public Task WriteSettingsAsync(string modId, IReadOnlyDictionary<string, JsonNode?> settings, CancellationToken ct = default)
    {
        Require(modId);
        var flat = new Dictionary<string, JsonNode?>();
        foreach (var (name, value) in settings)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("Setting names cannot be empty.");
            if (value is JsonObject or JsonArray) Flatten(name, value, flat);
            else flat[name] = value;
        }
        return Task.Run(() =>
        {
            using (var key = Registry.CurrentUser.CreateSubKey($@"{_root}\{modId}\Settings"))
            {
                foreach (var (name, value) in flat)
                {
                    if (value is null) { key.DeleteValue(name, throwOnMissingValue: false); continue; }
                    switch (value.GetValueKind())
                    {
                        case JsonValueKind.True: key.SetValue(name, 1, RegistryValueKind.DWord); break;
                        case JsonValueKind.False: key.SetValue(name, 0, RegistryValueKind.DWord); break;
                        case JsonValueKind.Number:
                            // Windhawk int settings are 32-bit; anything else is stored as text.
                            if (value.AsValue().TryGetValue<int>(out var i)) key.SetValue(name, i, RegistryValueKind.DWord);
                            else key.SetValue(name, value.ToJsonString(), RegistryValueKind.String);
                            break;
                        default: key.SetValue(name, (string?)value ?? "", RegistryValueKind.String); break;
                    }
                }
            }
            Signal(modId);
        }, ct);
    }

    public Task ResetSettingsAsync(string modId, CancellationToken ct = default)
    {
        Require(modId);
        return Task.Run(() =>
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{_root}\{modId}\Settings", throwOnMissingSubKey: false);
            Signal(modId);
        }, ct);
    }

    /// <summary>Reads HKCU\...\Mods\&lt;id&gt;\Include and \Exclude (REG_SZ, pipe-separated).</summary>
    public ModProcessOverrides GetProcessOverrides(string modId)
    {
        Require(modId);
        using var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{modId}");
        return new(Split(key?.GetValue("Include") as string), Split(key?.GetValue("Exclude") as string));
    }

    /// <summary>Writes the overrides; an empty list deletes the value. The host and runtimes pick it up via registry notification.</summary>
    public Task SetProcessOverridesAsync(string modId, ModProcessOverrides overrides, CancellationToken ct = default)
    {
        Require(modId);
        var include = Clean(overrides.Include);
        var exclude = Clean(overrides.Exclude);
        return Task.Run(() =>
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"{_root}\{modId}");
            foreach (var (name, list) in new[] { ("Include", include), ("Exclude", exclude) })
            {
                if (list.Count == 0) key.DeleteValue(name, throwOnMissingValue: false);
                else key.SetValue(name, string.Join("|", list), RegistryValueKind.String);
            }
        }, ct);
    }

    static string[] Split(string? value) =>
        (value ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static List<string> Clean(IReadOnlyList<string> patterns)
    {
        var list = new List<string>();
        foreach (var p in patterns)
        {
            if (p.Contains('|')) throw new ArgumentException($"Process pattern '{p}' cannot contain '|'.");
            if (p.Trim() is { Length: > 0 } t) list.Add(t);
        }
        return list;
    }

    /// <summary>Flattened Windhawk-style defaults (e.g. <c>controlStyles[0].styles[0]</c>) from the mod's settings YAML.</summary>
    internal static Dictionary<string, JsonNode?> Defaults(ModInfo mod)
    {
        var flat = new Dictionary<string, JsonNode?>();
        foreach (var s in mod.Settings) Flatten(s.Key, s.Default, flat);
        return flat;
    }

    static void Flatten(string name, JsonNode? node, Dictionary<string, JsonNode?> into)
    {
        switch (node)
        {
            case JsonObject o: foreach (var (k, v) in o) Flatten($"{name}.{k}", v, into); break;
            case JsonArray a: for (var i = 0; i < a.Count; i++) Flatten($"{name}[{i}]", a[i], into); break;
            default: into[name] = node?.DeepClone(); break;
        }
    }

    static void Signal(string modId)
    {
        if (EventWaitHandle.TryOpenExisting($@"Local\Themify.Mod.{modId}.SettingsChanged", out var ev))
            using (ev) ev.Set();
    }

    bool IsEnabled(string modId)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{_root}\{modId}");
        return key?.GetValue("Enabled") is int v && v != 0;
    }

    JsonObject? ReadHostStatus(string modId)
    {
        try
        {
            return File.Exists(StatusPath) ? JsonNode.Parse(File.ReadAllText(StatusPath))?[modId] as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null; // the host rewrites the file; a torn or missing read just means "no status yet"
        }
    }

    ModInfo Require(string modId) => _catalog.Find(modId) ?? throw new ArgumentException($"Unknown mod '{modId}'.", nameof(modId));
}
