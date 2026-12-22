using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Win32;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.Core.Engine;
using Themify.Core.Services;

namespace Themify.App.Pages;

public sealed partial class BackupPage : Page
{
    bool _loadingToggle;

    public BackupPage() => InitializeComponent();

    static Style S(string k) => (Style)Application.Current.Resources[k];

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        try
        {
            await AppServices.Ready;
            RenderRecovery();
            RenderHistory();
            await LoadSnapshotsAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Backup load failed", ex);
            SnapState.Set(ViewState.Error, "Couldn't load backups", ex.Message);
        }
    }

    async Task LoadSnapshotsAsync()
    {
        Snapshots.Children.Clear();
        SnapState.Set(ViewState.Loading);
        if (await AppServices.EngineStatus.PingAsync() is null)
        {
            BaselineButton.IsEnabled = false;
            bool canStart = Win32.SiblingExists("ThemifyEngine.exe");
            SnapState.Set(ViewState.Error, "Engine not running", "Snapshots are created and restored by ThemifyEngine." +
                (canStart ? "" : " ThemifyEngine.exe was not found next to Themify."), canStart ? "Start engine" : null);
            SnapState.ActionClicked -= OnStartEngine;
            SnapState.ActionClicked += OnStartEngine;
            return;
        }
        BaselineButton.IsEnabled = true;
        IReadOnlyList<SnapshotInfo> snaps;
        try { snaps = await AppServices.Engine.ListSnapshotsAsync(); }
        catch (EngineException ex) { SnapState.Set(ViewState.Error, "Couldn't list snapshots", ex.Message); return; }
        if (snaps.Count == 0) { SnapState.Set(ViewState.Empty, "No snapshots yet", "Create a baseline before applying your first theme so you can always go back."); return; }
        SnapState.Set(ViewState.Hidden);
        foreach (var s in snaps.OrderByDescending(s => s.CreatedUtc)) Snapshots.Children.Add(Row(s));
    }

    async void OnStartEngine(object? sender, EventArgs e)
    {
        if (Win32.LaunchSibling("ThemifyEngine.exe") is { } err) { await Ui.ShowAsync("Can't start the engine", err); return; }
        await Task.Delay(1200);
        await LoadSnapshotsAsync();
    }

    UIElement Row(SnapshotInfo s)
    {
        var g = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } } };
        g.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = s.Label.Length > 0 ? s.Label : s.Id, Style = S("TfBodyText") },
                new TextBlock { Text = $"{Format.When(s.CreatedUtc)} · {s.Components.Count} components: {string.Join(", ", s.Components.Select(Components.Name))}", Style = S("TfCaptionText"), MaxLines = 2 },
            },
        });
        var all = new Button { Content = "Restore all", Style = S("TfButton") };
        var some = new Button { Content = "Restore selected…", Style = S("TfButton") };
        all.Click += async (_, _) =>
        {
            if (await Ui.ConfirmAsync("Full restore?", $"Every component in “{s.Label}” goes back to how it was on {s.CreatedUtc.ToLocalTime():g}.", "Restore")) await RestoreAsync(s, null);
        };
        some.Click += async (_, _) => await RestoreSelectedAsync(s);
        Grid.SetColumn(all, 1); Grid.SetColumn(some, 2);
        g.Children.Add(all);
        g.Children.Add(some);
        return new Border { Style = S("TfInsetCard"), Child = g };
    }

    async Task RestoreSelectedAsync(SnapshotInfo s)
    {
        var boxes = s.Components.Select(c => new CheckBox { Content = Components.Name(c), Tag = c }).ToList();
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = "Only the checked components are restored; everything else stays as it is.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var b in boxes) panel.Children.Add(b);
        var dlg = new ContentDialog { XamlRoot = XamlRoot, Title = $"Restore from “{s.Label}”", Content = new ScrollViewer { Content = panel, MaxHeight = 400 }, PrimaryButtonText = "Restore", CloseButtonText = "Cancel", RequestedTheme = ActualTheme };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var picked = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
        if (picked.Count == 0) return;
        await RestoreAsync(s, picked);
    }

    async Task RestoreAsync(SnapshotInfo s, IReadOnlyList<string>? components)
    {
        await Ui.RunAsync("Restore", async () =>
        {
            var r = await AppServices.Engine.RestoreAsync(s.Id, components);
            AppServices.Activity.Add("restore", $"Restored {(components is null ? "all of" : string.Join(", ", components) + " from")} {s.Label}: {r.Restored.Count} ok, {r.Failed.Count} failed");
            await Ui.ShowAsync(r.Failed.Count == 0 ? "Restored" : "Restored with errors",
                $"{r.Restored.Count} settings restored." + (r.Failed.Count > 0 ? "\n\nFailed:\n" + string.Join("\n", r.Failed.Select(f => $"{f.Key}: {f.Message}")) : ""));
            RenderHistory();
        });
    }

    async void OnBaseline(object sender, RoutedEventArgs e)
    {
        var label = await Ui.PromptAsync("Create baseline", "Label", $"Baseline {DateTime.Now:d MMM yyyy}");
        if (label is null) return;
        await Ui.RunAsync("Create baseline", async () =>
        {
            var id = await AppServices.Engine.CreateBaselineAsync(label);
            AppServices.Activity.Add("backup", $"Created baseline {label} ({id})");
            await LoadSnapshotsAsync();
            RenderHistory();
        });
    }

    void RenderRecovery()
    {
        bool running = Win32.IsRunning("ThemifyRecovery");
        bool exists = Win32.SiblingExists("ThemifyRecovery.exe");
        RecoveryBadge.Status = running ? "Running" : "Unavailable";
        var journal = File.Exists(Path.Combine(ThemifyPaths.Recovery, "journal.json"));
        RecoveryText.Text = (running ? "ThemifyRecovery is running." : exists ? "ThemifyRecovery is not running right now." : "ThemifyRecovery.exe was not found next to Themify.")
            + (journal ? " A preview journal is pending: Recovery will finish it." : " No preview is pending.");
        _loadingToggle = true;
        RegisterToggle.IsOn = IsRegistered();
        RegisterToggle.IsEnabled = exists;
        _loadingToggle = false;
        RegisterNote.Text = exists ? "Runs ThemifyRecovery.exe --register / --unregister. State is read from your sign-in startup entries." : "Install ThemifyRecovery next to Themify to enable this.";
    }

    static bool IsRegistered()
    {
        using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        return run?.GetValueNames().Any(n => (run.GetValue(n) as string)?.Contains("ThemifyRecovery", StringComparison.OrdinalIgnoreCase) == true) == true;
    }

    async void OnRegisterToggled(object sender, RoutedEventArgs e)
    {
        if (_loadingToggle) return;
        var on = RegisterToggle.IsOn;
        var err = await Task.Run(() => Win32.LaunchSibling("ThemifyRecovery.exe", on ? "--register" : "--unregister", wait: true));
        if (err is not null) await Ui.ShowAsync("Recovery registration failed", err);
        else AppServices.Activity.Add("recovery", on ? "Registered recovery at startup" : "Unregistered recovery at startup");
        RenderRecovery();
        RenderHistory();
    }

    void RenderHistory()
    {
        History.Children.Clear();
        var items = AppServices.Activity.Recent(40);
        if (items.Count == 0) History.Children.Add(new TextBlock { Text = "No changes recorded yet.", Style = S("TfSecondaryText") });
        foreach (var a in items)
        {
            var g = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(150) }, new ColumnDefinition { Width = new GridLength(100) }, new ColumnDefinition() } };
            g.Children.Add(new TextBlock { Text = a.Utc.ToLocalTime().ToString("d MMM yyyy HH:mm"), Style = S("TfCaptionText") });
            var kind = new TextBlock { Text = a.Kind, Style = S("TfCaptionText") };
            Grid.SetColumn(kind, 1);
            g.Children.Add(kind);
            var msg = new TextBlock { Text = a.Message, Style = S("TfBodyText"), FontSize = 13 };
            Grid.SetColumn(msg, 2);
            g.Children.Add(msg);
            History.Children.Add(g);
        }
    }
}
