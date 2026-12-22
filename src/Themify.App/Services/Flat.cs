using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Themify.App.Services;

/// <summary>Converts between Windhawk-style flat setting names (<c>a.b</c>, <c>list[0].x</c>) and nested JSON.</summary>
public static partial class Flat
{
    public static void Flatten(string name, JsonNode? node, Dictionary<string, JsonNode?> into)
    {
        switch (node)
        {
            case JsonObject o: foreach (var (k, v) in o) Flatten($"{name}.{k}", v, into); break;
            case JsonArray a: for (var i = 0; i < a.Count; i++) Flatten($"{name}[{i}]", a[i], into); break;
            default: into[name] = node?.DeepClone(); break;
        }
    }

    /// <summary>Rebuilds the nested value of one top-level setting from flat names.</summary>
    public static JsonNode? Unflatten(string top, IReadOnlyDictionary<string, JsonNode?> flat)
    {
        if (flat.TryGetValue(top, out var direct)) return direct?.DeepClone();
        JsonNode? root = null;
        foreach (var (name, value) in flat.Where(kv => kv.Key.StartsWith(top + ".") || kv.Key.StartsWith(top + "[")).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var parts = Parts().Matches(name[top.Length..]).Select(m => m.Groups[1].Success ? (object)int.Parse(m.Groups[1].Value) : m.Groups[2].Value).ToList();
            root ??= parts[0] is int ? new JsonArray() : new JsonObject();
            JsonNode cur = root;
            for (int i = 0; i < parts.Count; i++)
            {
                bool last = i == parts.Count - 1;
                JsonNode? next = last ? value?.DeepClone() : parts[i + 1] is int ? new JsonArray() : new JsonObject();
                if (parts[i] is int idx && cur is JsonArray arr)
                {
                    while (arr.Count <= idx) arr.Add(null);
                    if (last) arr[idx] = next; else cur = arr[idx] ??= next!;
                }
                else if (parts[i] is string key && cur is JsonObject obj)
                {
                    if (last) obj[key] = next; else cur = obj[key] ??= next!;
                }
            }
        }
        return root;
    }

    [GeneratedRegex(@"\[(\d+)\]|\.([^.\[]+)")]
    private static partial Regex Parts();
}
