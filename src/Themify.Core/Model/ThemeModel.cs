using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Themify.Core.Model;

/// <summary>theme.json inside a .themify package. See docs/ARCHITECTURE.md.</summary>
public sealed class ThemeDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Untitled theme";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "Custom";
    public List<string> Tags { get; set; } = new();
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ModifiedUtc { get; set; } = DateTimeOffset.UtcNow;
    public Dictionary<string, ComponentConfig> Components { get; set; } = new();
    public List<MonitorOverride> MonitorOverrides { get; set; } = new();
    public List<AppRule> AppRules { get; set; } = new();
}

public sealed class ComponentConfig
{
    public string? PresetId { get; set; }
    public Dictionary<string, JsonNode?> Properties { get; set; } = new();
    /// <summary>key → "preset:&lt;id&gt;" or "user".</summary>
    public Dictionary<string, string> Ownership { get; set; } = new();
}

public sealed class MonitorOverride
{
    public string MonitorDeviceId { get; set; } = "";
    public Dictionary<string, ComponentConfig> Components { get; set; } = new();
}

public sealed class AppRule
{
    public string ProcessName { get; set; } = "";
    public Dictionary<string, ComponentConfig> Components { get; set; } = new();
}

/// <summary>A reusable preset for one component (e.g. a Windhawk Taskbar Styler theme).</summary>
public sealed class ComponentPreset
{
    public string Id { get; set; } = "";
    public string ComponentId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Source { get; set; } = "";           // e.g. "mod:windows-11-taskbar-styler" or "native"
    public string? Description { get; set; }
    /// <summary>Screenshot URL linked from the mod README for this theme, if any.</summary>
    public string? PreviewUrl { get; set; }
    public Dictionary<string, JsonNode?> Properties { get; set; } = new();
}

public static class Owners
{
    public const string User = "user";
    public static string Preset(string presetId) => "preset:" + presetId;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SupportStatus { Supported, VersionGated, Experimental, Unavailable, Failed }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PreviewState { Simulated, Ready, Applying, PreviewActive, AwaitingConfirmation, Kept, Reverted, Failed }

public sealed record PropertyCapability(
    string Key, string Type, SupportStatus Support, string? Reason,
    bool RequiresElevation, bool RequiresRestart);

public sealed record ComponentCapability(string Id, IReadOnlyList<PropertyCapability> Properties)
{
    /// <summary>Best status any property reaches; Unavailable if there are none.</summary>
    public SupportStatus DerivedStatus => Properties.Count == 0
        ? SupportStatus.Unavailable
        : Properties.Min(p => p.Support);
}

public static class ComponentIds
{
    public const string Taskbar = "taskbar", StartMenu = "startMenu", Explorer = "explorer", Windows = "windows",
        NotificationCenter = "notificationCenter", QuickSettings = "quickSettings", ContextMenu = "contextMenu",
        Desktop = "desktop", Wallpaper = "wallpaper", DesktopIcons = "desktopIcons", Cursors = "cursors",
        Sounds = "sounds", LockScreen = "lockScreen", Animations = "animations", Colors = "colors";

    public const string Island = "island", Dock = "dock", Launcher = "launcher", Widgets = "widgets",
        Notifications = "notifications", Clipboard = "clipboard", Shelf = "shelf", Overlay = "overlay",
        Media = "media", Productivity = "productivity";

    public static readonly string[] WindowsComponents =
        { Taskbar, StartMenu, Explorer, Windows, NotificationCenter, QuickSettings, ContextMenu, Desktop,
          Wallpaper, DesktopIcons, Cursors, Sounds, LockScreen, Animations, Colors };

    public static readonly string[] RuntimeUtilities =
        { Island, Dock, Launcher, Widgets, Notifications, Clipboard, Shelf, Overlay, Media, Productivity };
}
