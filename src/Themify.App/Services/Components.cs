using System.Text.Json;
using Themify.Core.Model;

namespace Themify.App.Services;

/// <summary>Display metadata for component ids and helpers over ThemeDocument.</summary>
public static class Components
{
    public sealed record Meta(string Id, string Name, string Glyph, string Group);

    static readonly Dictionary<string, Meta> Map = new Meta[]
    {
        new(ComponentIds.Taskbar, "Taskbar", "", "Windows"),
        new(ComponentIds.StartMenu, "Start menu", "", "Windows"),
        new(ComponentIds.Explorer, "File Explorer", "", "Windows"),
        new(ComponentIds.Windows, "Windows & frames", "", "Windows"),
        new(ComponentIds.NotificationCenter, "Notification center", "", "Windows"),
        new(ComponentIds.QuickSettings, "Quick settings", "", "Windows"),
        new(ComponentIds.ContextMenu, "Context menu", "", "Windows"),
        new(ComponentIds.Desktop, "Desktop", "", "Windows"),
        new(ComponentIds.Wallpaper, "Wallpaper", "", "Windows"),
        new(ComponentIds.DesktopIcons, "Desktop icons", "", "Windows"),
        new(ComponentIds.Cursors, "Cursors", "", "Windows"),
        new(ComponentIds.Sounds, "Sounds", "", "Windows"),
        new(ComponentIds.LockScreen, "Lock screen", "", "Windows"),
        new(ComponentIds.Animations, "Animations", "", "Windows"),
        new(ComponentIds.Colors, "Colors", "", "Windows"),
        new(ComponentIds.Island, "Island", "", "Utilities"),
        new(ComponentIds.Dock, "Dock", "", "Utilities"),
        new(ComponentIds.Launcher, "Launcher", "", "Utilities"),
        new(ComponentIds.Widgets, "Widgets", "", "Utilities"),
        new(ComponentIds.Notifications, "Notifications", "", "Utilities"),
        new(ComponentIds.Clipboard, "Clipboard", "", "Utilities"),
        new(ComponentIds.Shelf, "Shelf", "", "Utilities"),
        new(ComponentIds.Overlay, "Overlay", "", "Utilities"),
        new(ComponentIds.Media, "Media", "", "Utilities"),
        new(ComponentIds.Productivity, "Productivity", "", "Utilities"),
    }.ToDictionary(m => m.Id);

    public static Meta Get(string id) => Map.TryGetValue(id, out var m) ? m : new(id, id, "", "Other");
    public static string Name(string id) => Get(id).Name;

    /// <summary>Hosted mods that drive each component (mod id → component). From the mods' @include targets and purpose.</summary>
    public static readonly Dictionary<string, string[]> ModsByComponent = new()
    {
        [ComponentIds.Taskbar] = ["windows-11-taskbar-styler", "dynamic-taskbar-transparency"],
        [ComponentIds.StartMenu] = ["windows-11-start-menu-styler"],
        [ComponentIds.NotificationCenter] = ["windows-11-notification-center-styler"],
        [ComponentIds.QuickSettings] = ["windows-11-notification-center-styler"],
        [ComponentIds.Windows] = ["translucent-windows"],
        [ComponentIds.Explorer] = ["translucent-windows"],
        [ComponentIds.Animations] = ["windows-animations"],
        [ComponentIds.Island] = ["dynamic-island-for-windows"],
        [ComponentIds.Dock] = ["taskbar-dock-animation"],
    };

    public static string? ComponentForMod(string modId) =>
        ModsByComponent.FirstOrDefault(kv => kv.Value.Contains(modId)).Key;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public static ThemeDocument Clone(ThemeDocument d) =>
        JsonSerializer.Deserialize<ThemeDocument>(JsonSerializer.Serialize(d, Json), Json)!;

    public static ThemeDocument? TryReadJson(string path)
    {
        try { return JsonSerializer.Deserialize<ThemeDocument>(File.ReadAllText(path), Json); }
        catch (Exception ex) when (ex is IOException or JsonException) { Log.Error($"Could not read {path}", ex); return null; }
    }
}
