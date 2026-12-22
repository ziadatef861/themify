using System.Text.Json;
using System.Text.Json.Nodes;
using Themify.Core.Services;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Widgets;

/// <summary>One widget on the desktop. Stored in desktop-state.json → utilities.widgets.instances[].</summary>
public sealed class WidgetInstance
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Type { get; set; } = "clock";
    public Placement Placement { get; set; } = new();
    public string Style { get; set; } = "glass";        // glass | solid | bold
    public string? Color { get; set; }                  // bold preset fill, #RRGGBB
    public double Opacity { get; set; } = 1;
    public bool ClickThrough { get; set; }
    public JsonObject Config { get; set; } = new();
}

public static class WidgetLayout
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] Styles = ["glass", "solid", "bold"];

    /// <summary>Default size (DIPs) per widget type.</summary>
    public static (double W, double H) DefaultSize(string type) => type switch
    {
        "calendar" => (300, 280),
        "media" => (340, 150),
        "notes" or "todo" or "reminders" or "custom" => (280, 260),
        "photos" => (320, 220),
        "system" => (260, 170),
        "nowplaying" => (300, 84),
        "sysinfo" => (300, 270),
        "worldclock" or "agenda" or "clipboard" or "btbattery" or "disk" => (280, 220),
        "quicklaunch" => (260, 160),
        _ => (200, 170),
    };

    /// <summary>Reads instances; unknown fields are ignored, broken entries are dropped, values are clamped.</summary>
    public static List<WidgetInstance> Read(IReadOnlyDictionary<string, JsonNode?> state)
    {
        var list = new List<WidgetInstance>();
        if (state.GetValueOrDefault("instances") is not JsonArray arr) return list;
        foreach (var n in arr)
        {
            WidgetInstance? w;
            try { w = n?.Deserialize<WidgetInstance>(Json); }
            catch (JsonException) { continue; }
            if (w is null || string.IsNullOrWhiteSpace(w.Id) || list.Any(x => x.Id == w.Id)) continue;
            w.Opacity = Math.Clamp(double.IsFinite(w.Opacity) ? w.Opacity : 1, 0.2, 1);
            if (!Styles.Contains(w.Style)) w.Style = "glass";
            w.Placement ??= new Placement();
            w.Placement.Width = Math.Clamp(w.Placement.Width, 120, 1200);
            w.Placement.Height = Math.Clamp(w.Placement.Height, 80, 1200);
            w.Config ??= new JsonObject();
            list.Add(w);
        }
        return list;
    }

    public static JsonArray Write(IEnumerable<WidgetInstance> instances) =>
        new(instances.Select(i => JsonSerializer.SerializeToNode(i, Json)).ToArray());

    public static string Key(WidgetInstance w) => JsonSerializer.Serialize(w, Json);
}
