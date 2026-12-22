using System.Text.Json.Nodes;
using Themify.Core.Engine;
using Themify.Core.Model;

namespace Themify.Core.Services;

/// <summary>Ownership-aware theme composition (docs/ARCHITECTURE.md "Theme model"). Never mutates its inputs.</summary>
public sealed class ThemeComposer : IThemeComposer
{
    public const string NativePrefix = "native.", ModPrefix = "mod.", RuntimePrefix = "runtime.";

    public CompositionResult ApplyPreset(ThemeDocument theme, ComponentPreset preset, ConflictPolicy policy = ConflictPolicy.KeepUser)
    {
        var doc = CoreJson.Clone(theme);
        var comp = GetOrAdd(doc, preset.ComponentId);
        var owner = Owners.Preset(preset.Id);
        var conflicts = new List<PropertyConflict>();

        foreach (var (key, value) in preset.Properties)
        {
            // A key without a recorded owner was set by hand, so it counts as the user's.
            var current = comp.Ownership.GetValueOrDefault(key) ?? (comp.Properties.ContainsKey(key) ? Owners.User : null);
            if (current == Owners.User && !JsonNode.DeepEquals(comp.Properties[key], value))
            {
                conflicts.Add(new PropertyConflict(preset.ComponentId, key, current, owner,
                    comp.Properties[key]?.DeepClone(), value?.DeepClone()));
                if (policy == ConflictPolicy.KeepUser) continue;
            }
            comp.Properties[key] = value?.DeepClone();
            comp.Ownership[key] = owner;
        }
        comp.PresetId = preset.Id;
        return new CompositionResult(doc, conflicts);
    }

    public ThemeDocument SetUserProperty(ThemeDocument theme, string componentId, string key, JsonNode? value)
    {
        if (!IsBackendKey(key)) throw new ArgumentException($"Property key '{key}' must start with native., mod. or runtime.", nameof(key));
        var doc = CoreJson.Clone(theme);
        var comp = GetOrAdd(doc, componentId);
        if (value is null)
        {
            comp.Properties.Remove(key);
            comp.Ownership.Remove(key);
        }
        else
        {
            comp.Properties[key] = value.DeepClone();
            comp.Ownership[key] = Owners.User;
        }
        return doc;
    }

    public ThemeDocument ResetComponent(ThemeDocument theme, string componentId)
    {
        var doc = CoreJson.Clone(theme);
        doc.Components.Remove(componentId);
        return doc;
    }

    public IReadOnlyList<PropertyConflict> Validate(ThemeDocument theme)
    {
        var conflicts = new List<PropertyConflict>();
        var seen = new Dictionary<string, (string Component, string Owner, JsonNode? Value)>();
        foreach (var (componentId, comp) in theme.Components.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            foreach (var (key, value) in comp.Properties)
            {
                if (key.StartsWith(RuntimePrefix, StringComparison.Ordinal)) continue; // runtime keys are scoped to their utility
                var owner = comp.Ownership.GetValueOrDefault(key) ?? Owners.User;
                if (seen.TryGetValue(key, out var first))
                {
                    if (!JsonNode.DeepEquals(first.Value, value))
                        conflicts.Add(new PropertyConflict(componentId, key, $"{first.Component}/{first.Owner}",
                            $"{componentId}/{owner}", first.Value?.DeepClone(), value?.DeepClone()));
                }
                else seen[key] = (componentId, owner, value);
            }
        }
        return conflicts;
    }

    public (IReadOnlyList<ComponentChange> EngineChanges, DesktopRuntimeSettings Runtime) Plan(ThemeDocument theme, DesktopRuntimeSettings current)
    {
        var changes = new List<ComponentChange>();
        var runtime = CoreJson.Clone(current);
        foreach (var (componentId, comp) in theme.Components.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var engineProps = new Dictionary<string, JsonNode?>();
            foreach (var (key, value) in comp.Properties)
            {
                if (key.StartsWith(RuntimePrefix, StringComparison.Ordinal))
                    ApplyRuntime(runtime, componentId, key[RuntimePrefix.Length..], value);
                else if (key.StartsWith(NativePrefix, StringComparison.Ordinal) || key.StartsWith(ModPrefix, StringComparison.Ordinal))
                    engineProps[key] = value?.DeepClone();
            }
            if (engineProps.Count > 0) changes.Add(new ComponentChange(componentId, engineProps));
        }
        return (changes, runtime);
    }

    /// <summary>runtime.enabled / runtime.preset map to the utility's flags; any other runtime.&lt;name&gt; goes into its config.</summary>
    static void ApplyRuntime(DesktopRuntimeSettings runtime, string utilityId, string name, JsonNode? value)
    {
        if (!runtime.Utilities.TryGetValue(utilityId, out var u)) runtime.Utilities[utilityId] = u = new UtilitySettings();
        switch (name)
        {
            case "enabled" when value is JsonValue v && v.TryGetValue<bool>(out var b): u.Enabled = b; break;
            case "preset" when value is JsonValue v && v.TryGetValue<string>(out var s): u.Preset = s; break;
            default: u.Config[name] = value?.DeepClone(); break;
        }
    }

    internal static bool IsBackendKey(string key) =>
        key.StartsWith(NativePrefix, StringComparison.Ordinal) || key.StartsWith(ModPrefix, StringComparison.Ordinal) ||
        key.StartsWith(RuntimePrefix, StringComparison.Ordinal);

    static ComponentConfig GetOrAdd(ThemeDocument doc, string componentId)
    {
        if (!doc.Components.TryGetValue(componentId, out var comp)) doc.Components[componentId] = comp = new ComponentConfig();
        return comp;
    }
}
