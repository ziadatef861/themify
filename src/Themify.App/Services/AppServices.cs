using Microsoft.Win32;
using Themify.Core.Engine;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.Services;

/// <summary>The single composition root of the app. Pages await <see cref="Ready"/> before touching services.</summary>
public static class AppServices
{
    public static ISettingsStore<AppSettings> Settings { get; private set; } = null!;
    public static ISettingsStore<DesktopRuntimeSettings> Desktop { get; private set; } = null!;
    public static IPresetCatalog Presets { get; private set; } = null!;
    public static IThemeLibrary Library { get; private set; } = null!;
    public static IThemeComposer Composer { get; private set; } = null!;
    public static IEngineClient Engine { get; private set; } = null!;
    public static IPreviewService Preview { get; private set; } = null!;
    public static IActivityLog Activity { get; private set; } = null!;
    public static IModManager Mods { get; private set; } = null!;
    public static IAutomationEngine Automation { get; private set; } = null!;
    public static EngineStatus EngineStatus { get; private set; } = null!;
    public static ISettingsStore<UiPrefs> Prefs { get; private set; } = null!;

    public static Task Ready { get; private set; } = Task.CompletedTask;
    /// <summary>Last time each automation rule fired during this app session (rule id → local time).</summary>
    public static readonly Dictionary<string, DateTimeOffset> RuleLastFired = new();

    public static IThemeEditSession NewEditSession(ThemeDocument theme) => new ThemeEditSession(theme, Library);

    public static void Start()
    {
        Directory.CreateDirectory(ThemifyPaths.Root);
        var settings = new JsonSettingsStore<AppSettings>(ThemifyPaths.Settings);
        settings.Load();
        Settings = settings;
        var prefs = new JsonSettingsStore<UiPrefs>(Path.Combine(ThemifyPaths.Root, "ui-prefs.json"));
        prefs.Load();
        Prefs = prefs;
        Ready = Task.Run(Init);
    }

    static void Init()
    {
        try
        {
            var desktop = new JsonSettingsStore<DesktopRuntimeSettings>(ThemifyPaths.DesktopSettings);
            desktop.Load();
            Desktop = desktop;

            var catalog = PresetCatalog.LoadEmbedded();
            Presets = catalog;
            var storage = Settings.Current.ThemeStoragePath;
            Library = new ThemeLibrary(string.IsNullOrWhiteSpace(storage) ? ThemifyPaths.Root : storage, catalog);
            Composer = new ThemeComposer();
            Engine = new EngineClient();
            EngineStatus = new EngineStatus(Engine);
            Preview = new PreviewService(Engine, Composer, Desktop, Settings);
            Activity = new ActivityLog(ThemifyPaths.LibraryDb);
            Mods = new ModManager(ModCatalog.LoadEmbedded());
            Automation = new AutomationEngine(Settings, ApplyThemeByIdAsync, ToggleUtilityAsync, SetDarkModeAsync);
            Automation.RuleFired += (_, id) =>
            {
                lock (RuleLastFired) RuleLastFired[id] = DateTimeOffset.Now;
                Activity.Add("automation", $"Rule fired: {Automation.Rules.FirstOrDefault(r => r.Id == id)?.Name ?? id}");
            };
            Automation.Start();
            Log.Info("Services ready");
            Log.Prune(Settings.Current.LogRetentionDays);
            if (Settings.Current.RunDesktopRuntime && !Win32.IsRunning("Themify.Desktop") && Win32.SiblingExists("Themify.Desktop.exe"))
                Win32.LaunchSibling("Themify.Desktop.exe");
        }
        catch (Exception ex)
        {
            Log.Error("Service initialization failed", ex);
            throw;
        }
    }

    static async Task ApplyThemeByIdAsync(string id)
    {
        var theme = await Library.GetAsync(id) ?? throw new InvalidOperationException($"Theme '{id}' not found");
        await Preview.ApplyAsync(theme);
        await Library.MarkUsedAsync(id);
        Activity.Add("automation", $"Applied theme {theme.Name}");
    }

    public static Task ToggleUtilityAsync(string utilityId, bool enabled)
    {
        var s = Desktop.Current;
        if (!s.Utilities.TryGetValue(utilityId, out var u)) s.Utilities[utilityId] = u = new UtilitySettings();
        u.Enabled = enabled;
        Desktop.Save(s);
        return Task.CompletedTask;
    }

    // Windows app/system color mode lives in HKCU Personalize; this is the documented per-user switch.
    static Task SetDarkModeAsync(bool dark)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        key.SetValue("AppsUseLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
        key.SetValue("SystemUsesLightTheme", dark ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }
}

/// <summary>Short-timeout wrappers around the engine so pages never hang when ThemifyEngine.exe is absent.</summary>
public sealed class EngineStatus(IEngineClient engine)
{
    IReadOnlyList<ComponentCapability>? _caps;
    DateTime _capsAt;

    public EngineInfo? Info { get; private set; }
    public string? Error { get; private set; }
    public bool IsRunning => Info is not null;

    public async Task<EngineInfo?> PingAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Info = await engine.PingAsync(cts.Token);
            Error = null;
        }
        catch (Exception ex)
        {
            Info = null;
            Error = ex is OperationCanceledException or TimeoutException ? "Engine not running" : ex.Message;
        }
        return Info;
    }

    public async Task<IReadOnlyList<ComponentCapability>?> CapabilitiesAsync(bool refresh = false)
    {
        if (!refresh && _caps is not null && DateTime.UtcNow - _capsAt < TimeSpan.FromSeconds(30)) return _caps;
        if (await PingAsync() is null) return _caps = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _caps = await engine.GetCapabilitiesAsync(cts.Token);
            _capsAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            _caps = null;
        }
        return _caps;
    }

    public PropertyCapability? Find(string componentId, string key) =>
        _caps?.FirstOrDefault(c => c.Id == componentId)?.Properties.FirstOrDefault(p => p.Key == key);
}
