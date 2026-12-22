using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject
{
    [ObservableProperty] ThemeDocument? _theme;
    [ObservableProperty] string _themeName = "No active theme";
    [ObservableProperty] string _themeMeta = "Pick a theme in the library and try it on your desktop.";
    [ObservableProperty] IReadOnlyList<string> _componentChips = [];
    [ObservableProperty] string _utilitiesText = "";
    [ObservableProperty] string _engineBadge = "Pending";
    [ObservableProperty] string _engineText = "Checking…";
    [ObservableProperty] bool _showStartEngine;
    [ObservableProperty] string _modHostText = "";
    [ObservableProperty] IReadOnlyList<StatusLine> _modLines = [];
    [ObservableProperty] string _windowsText = "";
    [ObservableProperty] string _compatText = "";
    [ObservableProperty] string _monitorsTitle = "Monitors";
    [ObservableProperty] IReadOnlyList<MonitorInfo> _monitors = [];
    [ObservableProperty] string _backupText = "";
    [ObservableProperty] string _recoveryText = "";
    [ObservableProperty] IReadOnlyList<ActivityEntry> _activity = [];
    [ObservableProperty] bool _noActivity;

    public async Task LoadAsync()
    {
        await AppServices.Ready;
        WindowsText = $"Windows build {Win32.WindowsBuild()}";
        var mons = await Task.Run(Win32.Monitors);
        Monitors = mons;
        MonitorsTitle = mons.Count == 1 ? "1 monitor" : $"{mons.Count} monitors";
        Activity = AppServices.Activity.Recent(6);
        NoActivity = Activity.Count == 0;

        // Theme
        var id = AppServices.Settings.Current.ActiveThemeId;
        Theme = id is null ? null : await AppServices.Library.GetAsync(id);
        if (Theme is { } t)
        {
            ThemeName = t.Name;
            ThemeMeta = $"{(t.Author.Length > 0 ? "by " + t.Author + " · " : "")}{t.Category} · modified {Format.When(t.ModifiedUtc)}";
            ComponentChips = t.Components.Keys.Where(k => ComponentIds.WindowsComponents.Contains(k)).Select(Components.Name).ToList();
        }
        else
        {
            ThemeName = "No active theme";
            ThemeMeta = "Pick a theme in the library and try it on your desktop.";
            ComponentChips = [];
        }
        var utilities = AppServices.Desktop.Current.Utilities.Where(u => u.Value.Enabled).Select(u => Components.Name(u.Key)).ToList();
        UtilitiesText = utilities.Count == 0 ? "No desktop utilities enabled." : "Utilities: " + string.Join(", ", utilities);

        // Mod host
        var mods = AppServices.Mods.Mods;
        var lines = mods.Select(m => new StatusLine(m.Name, AppServices.Mods.GetStatus(m.Id).ToString())).ToList();
        ModLines = lines;
        var running = lines.Count(l => l.Status == "Running");
        var host = Win32.IsRunning("ThemifyModHost");
        ModHostText = mods.Count == 0 ? "No hosted mods in the catalog."
            : $"{(host ? "ThemifyModHost is running" : "ThemifyModHost is not running")} · {running} of {mods.Count} mods running";

        // Backup / recovery
        RecoveryText = $"Recovery watchdog: {(Win32.IsRunning("ThemifyRecovery") ? "running" : "not running")} · emergency restore Ctrl+Alt+Shift+F12" +
                       (File.Exists(Path.Combine(ThemifyPaths.Recovery, "journal.json")) ? " · a preview journal is pending" : "");

        await RefreshEngineAsync();
    }

    async Task RefreshEngineAsync()
    {
        var info = await AppServices.EngineStatus.PingAsync();
        if (info is null)
        {
            EngineBadge = "Unavailable";
            EngineText = AppServices.EngineStatus.Error ?? "Engine not running";
            ShowStartEngine = Win32.SiblingExists("ThemifyEngine.exe");
            if (!ShowStartEngine) EngineText += " · ThemifyEngine.exe was not found next to Themify.";
            CompatText = "Start the engine to see which customizations this build supports.";
            BackupText = "Snapshots are listed by the engine; it is not running.";
            return;
        }
        EngineBadge = "Running";
        ShowStartEngine = false;
        EngineText = $"Version {info.Version} · {(info.Elevated ? "elevated" : "standard user")} · OS build {info.OsBuild}";
        var caps = await AppServices.EngineStatus.CapabilitiesAsync(refresh: true) ?? [];
        var props = caps.SelectMany(c => c.Properties).ToList();
        CompatText = props.Count == 0 ? "The engine reported no capabilities."
            : string.Join(" · ", Enum.GetValues<SupportStatus>().Select(s => (s, n: props.Count(p => p.Support == s))).Where(x => x.n > 0).Select(x => $"{x.n} {x.s}"))
              + $" across {caps.Count} components";
        try
        {
            var snaps = await AppServices.Engine.ListSnapshotsAsync();
            var latest = snaps.OrderByDescending(s => s.CreatedUtc).FirstOrDefault();
            BackupText = snaps.Count == 0 ? "No snapshots yet. Create a baseline before your first theme."
                : $"{snaps.Count} snapshots · latest “{latest!.Label}” {Format.When(latest.CreatedUtc)}";
        }
        catch (Exception ex) { BackupText = "Could not list snapshots: " + ex.Message; }
    }

    [RelayCommand] async Task Refresh() => await LoadAsync();

    [RelayCommand]
    async Task StartEngine()
    {
        if (Win32.LaunchSibling("ThemifyEngine.exe") is { } err) { await Ui.ShowAsync("Can't start the engine", err); return; }
        await Task.Delay(1200);
        await RefreshEngineAsync();
    }

    [RelayCommand] async Task TryOn() { if (await RequireTheme()) await ThemeActions.TryOnDesktopAsync(Theme!); }
    [RelayCommand] async Task Apply() { if (await RequireTheme()) await ThemeActions.ApplyAsync(Theme!); }
    [RelayCommand] void Edit() => App.Window.Navigate("editor", Theme?.Id);
    [RelayCommand] void OpenLibrary() => App.Window.Navigate("library");
    [RelayCommand] void ManageUtilities() => App.Window.Navigate("utilities");
    [RelayCommand] void OpenBackup() => App.Window.Navigate("backup");

    [RelayCommand]
    async Task Keep()
    {
        if (!ThemeActions.PreviewActive) { await Ui.ShowAsync("Nothing to keep", "There is no preview waiting for confirmation."); return; }
        await Ui.RunAsync("Keep changes", () => AppServices.Preview.KeepAsync());
    }

    [RelayCommand]
    async Task Restore()
    {
        if (ThemeActions.PreviewActive) { await Ui.RunAsync("Revert", () => AppServices.Preview.RevertAsync()); return; }
        if (!AppServices.EngineStatus.IsRunning) { await Ui.ShowAsync("Engine not running", "Restoring needs ThemifyEngine. Start it from the Engine card."); return; }
        var snaps = await AppServices.Engine.ListSnapshotsAsync();
        var latest = snaps.OrderByDescending(s => s.CreatedUtc).FirstOrDefault();
        if (latest is null) { await Ui.ShowAsync("No snapshot", "There is no snapshot to restore yet."); return; }
        if (!await Ui.ConfirmAsync("Restore previous appearance?", $"Restores every component in “{latest.Label}” ({Format.When(latest.CreatedUtc)}).", "Restore")) return;
        await Ui.RunAsync("Restore", async () =>
        {
            var r = await AppServices.Engine.RestoreAsync(latest.Id);
            AppServices.Activity.Add("restore", $"Restored snapshot {latest.Label}: {r.Restored.Count} keys, {r.Failed.Count} failed");
            await Ui.ShowAsync("Restore finished", $"{r.Restored.Count} settings restored, {r.Failed.Count} failed." +
                (r.Failed.Count > 0 ? "\n" + string.Join("\n", r.Failed.Select(f => $"{f.Key}: {f.Message}")) : ""));
        });
    }

    async Task<bool> RequireTheme()
    {
        if (Theme is not null) return true;
        await Ui.ShowAsync("No active theme", "Choose a theme in the Theme Library first.");
        return false;
    }
}
