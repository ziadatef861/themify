using System.Text.Json.Nodes;

namespace Themify.Core.Services;

public static class ThemifyPaths
{
    /// <summary>Overridable for tests via THEMIFY_DATA_DIR.</summary>
    public static string Root =>
        Environment.GetEnvironmentVariable("THEMIFY_DATA_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Themify");

    public static string Settings => Path.Combine(Root, "settings.json");
    public static string DesktopSettings => Path.Combine(Root, "desktop.json");
    public static string LibraryDb => Path.Combine(Root, "library.db");
    public static string ProductivityDb => Path.Combine(Root, "productivity.db");
    public static string Themes => Path.Combine(Root, "themes");
    public static string Drafts => Path.Combine(Root, "drafts");
    public static string Logs => Path.Combine(Root, "logs");
    public static string Recovery => Path.Combine(Root, "recovery");
    public static string Backups => Path.Combine(Root, "backups");
}

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public string AccentColor { get; set; } = "#8B5CF6";
    public string AppTheme { get; set; } = "Dark";          // Dark | Light | System
    public bool ReduceMotion { get; set; }
    public bool LaunchAtStartup { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool RunDesktopRuntime { get; set; } = true;
    public int PreviewTimeoutSeconds { get; set; } = 15;
    public string ThemeStoragePath { get; set; } = "";       // empty = ThemifyPaths.Themes
    public bool CheckForUpdates { get; set; }                // no network unless enabled
    public bool KeepDiagnosticLogs { get; set; } = true;
    public int LogRetentionDays { get; set; } = 14;
    public bool AdvancedEditorByDefault { get; set; }
    public string? ActiveThemeId { get; set; }
}

public sealed class DesktopRuntimeSettings
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, UtilitySettings> Utilities { get; set; } = new();
}

public sealed class UtilitySettings
{
    public bool Enabled { get; set; }
    public string Preset { get; set; } = "default";
    public Dictionary<string, JsonNode?> Config { get; set; } = new();
}
