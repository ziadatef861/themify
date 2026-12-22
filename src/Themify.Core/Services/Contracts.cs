using System.Text.Json.Nodes;
using Themify.Core.Engine;
using Themify.Core.Model;

namespace Themify.Core.Services;

// Service contracts the App and Desktop code against. Implementations live in Themify.Core (owned by the core workstream).

public sealed record ThemeSummary(string Id, string Name, string Author, string Category, IReadOnlyList<string> Tags,
    bool IsFavorite, bool IsBuiltIn, DateTimeOffset ModifiedUtc, DateTimeOffset? LastUsedUtc, string? PreviewImagePath,
    IReadOnlyList<string> ComponentIds);

public sealed record ThemeQuery(string? Search = null, string? Category = null, bool FavoritesOnly = false,
    bool RecentOnly = false, ThemeSort Sort = ThemeSort.Name);

public enum ThemeSort { Name, Modified, LastUsed, Author }

public interface IThemeLibrary
{
    Task<IReadOnlyList<ThemeSummary>> ListAsync(ThemeQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<string>> CategoriesAsync(CancellationToken ct = default);
    Task<ThemeDocument?> GetAsync(string id, CancellationToken ct = default);
    Task SaveAsync(ThemeDocument theme, CancellationToken ct = default);   // validates; bumps ModifiedUtc; writes history entry
    Task DeleteAsync(string id, CancellationToken ct = default);           // built-ins cannot be deleted
    Task<ThemeDocument> DuplicateAsync(string id, string newName, CancellationToken ct = default);
    Task<ThemeDocument> ImportAsync(string themifyPath, CancellationToken ct = default); // validates schema + zip safety
    Task ExportAsync(string id, string themifyPath, CancellationToken ct = default);
    Task SetFavoriteAsync(string id, bool favorite, CancellationToken ct = default);
    Task MarkUsedAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<ThemeHistoryEntry>> HistoryAsync(string id, CancellationToken ct = default);
    Task<ThemeDocument?> GetHistoryVersionAsync(string id, long historyId, CancellationToken ct = default);
}

public sealed record ThemeHistoryEntry(long HistoryId, DateTimeOffset SavedUtc, string Summary);

public interface IPresetCatalog
{
    /// <summary>Real presets only: Windhawk mod theme options parsed from mods/*.wh.cpp + Themify native presets.</summary>
    IReadOnlyList<ComponentPreset> All { get; }
    IReadOnlyList<ComponentPreset> ForComponent(string componentId);
    ComponentPreset? Find(string presetId);
}

public sealed record PropertyConflict(string ComponentId, string Key, string CurrentOwner, string IncomingOwner,
    JsonNode? CurrentValue, JsonNode? IncomingValue);

public sealed record CompositionResult(ThemeDocument Theme, IReadOnlyList<PropertyConflict> Conflicts);

public enum ConflictPolicy { KeepUser, TakeIncoming }

public interface IThemeComposer
{
    /// <summary>Applies a preset to its own component only. User-owned keys are kept and reported unless policy says otherwise.</summary>
    CompositionResult ApplyPreset(ThemeDocument theme, ComponentPreset preset, ConflictPolicy policy = ConflictPolicy.KeepUser);
    ThemeDocument SetUserProperty(ThemeDocument theme, string componentId, string key, JsonNode? value);
    ThemeDocument ResetComponent(ThemeDocument theme, string componentId);
    /// <summary>Cross-component conflicts: two components writing the same backend key.</summary>
    IReadOnlyList<PropertyConflict> Validate(ThemeDocument theme);
    /// <summary>Converts a theme into engine changes (native/windhawk keys) and runtime settings (runtime keys).</summary>
    (IReadOnlyList<ComponentChange> EngineChanges, DesktopRuntimeSettings Runtime) Plan(ThemeDocument theme, DesktopRuntimeSettings current);
}

/// <summary>Undo/redo + autosave for one theme in the editor. Snapshot-based (themes are small).</summary>
public interface IThemeEditSession
{
    ThemeDocument Current { get; }
    bool CanUndo { get; }
    bool CanRedo { get; }
    bool IsDirty { get; }
    event EventHandler? Changed;
    void Apply(Func<ThemeDocument, ThemeDocument> edit, string description);
    void Undo();
    void Redo();
    Task SaveAsync(CancellationToken ct = default);          // to library
    Task AutosaveDraftAsync(CancellationToken ct = default); // to drafts/<id>.json
}

public interface IPreviewService
{
    PreviewState State { get; }
    int SecondsRemaining { get; }
    string? LastError { get; }
    event EventHandler? StateChanged;
    /// <summary>Simulated preview when the engine is not reachable.</summary>
    Task TryOnDesktopAsync(ThemeDocument theme, CancellationToken ct = default);
    Task KeepAsync(CancellationToken ct = default);
    Task RevertAsync(CancellationToken ct = default);
    Task ApplyAsync(ThemeDocument theme, CancellationToken ct = default); // persist mode, still journaled
}

public interface ISettingsStore<T> where T : class, new()
{
    T Current { get; }
    event EventHandler? Changed;
    T Load();
    void Save(T value);   // atomic write (temp + replace)
}

public sealed record ActivityEntry(DateTimeOffset Utc, string Kind, string Message);

public interface IActivityLog
{
    void Add(string kind, string message);
    IReadOnlyList<ActivityEntry> Recent(int count = 20);
}

// ---- Mods (Themify-hosted Windhawk-compatible mods, see docs/ARCHITECTURE.md "Mod host") ----

public sealed record ModSettingDescriptor(string Key, string Title, string? Description, string Type,
    JsonNode? Default, IReadOnlyList<(string Value, string Label)> Options, IReadOnlyList<ModSettingDescriptor> Children);

public sealed record ModInfo(string Id, string Name, string Description, string Version, string Author, string License,
    IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, IReadOnlyList<ModSettingDescriptor> Settings)
{
    public IReadOnlyList<string> Architecture { get; init; } = [];
    public string CompilerOptions { get; init; } = "";
}

public enum ModRuntimeStatus { NotBuilt, Disabled, Enabled, Running, Failed }

public interface IModManager
{
    IReadOnlyList<ModInfo> Mods { get; }
    ModRuntimeStatus GetStatus(string modId);
    string? GetError(string modId);
    Task SetEnabledAsync(string modId, bool enabled, CancellationToken ct = default);
    IReadOnlyDictionary<string, JsonNode?> ReadSettings(string modId);
    Task WriteSettingsAsync(string modId, IReadOnlyDictionary<string, JsonNode?> settings, CancellationToken ct = default);
    Task ResetSettingsAsync(string modId, CancellationToken ct = default);
    /// <summary>User process overrides: a non-empty Include replaces the mod's @include; Exclude adds to its @exclude.</summary>
    ModProcessOverrides GetProcessOverrides(string modId);
    Task SetProcessOverridesAsync(string modId, ModProcessOverrides overrides, CancellationToken ct = default);
}

/// <summary>Process patterns as Windhawk matches them: case-insensitive, env vars expanded, '*' / '?' wildcards;
/// a pattern with a backslash matches the full image path, otherwise the file name.</summary>
public sealed record ModProcessOverrides(IReadOnlyList<string> Include, IReadOnlyList<string> Exclude);

// ---- Automation ----

public sealed class AutomationRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Trigger { get; set; } = "time";   // time | colorMode | power | appLaunch | appClose | monitor | fullscreen | gaming | manual
    public Dictionary<string, string> TriggerArgs { get; set; } = new();
    public string Action { get; set; } = "applyTheme"; // applyTheme | toggleUtility | setColorMode
    public Dictionary<string, string> ActionArgs { get; set; } = new();
}

public interface IAutomationEngine
{
    IReadOnlyList<AutomationRule> Rules { get; }
    void Save(IReadOnlyList<AutomationRule> rules);
    bool ManualOverride { get; set; }          // pauses all rules
    event EventHandler<string>? RuleFired;     // rule id
    void Start();
    void Stop();
}
