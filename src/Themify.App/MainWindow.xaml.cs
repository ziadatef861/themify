using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Input;
using Themify.App.Controls;
using Themify.App.Pages;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App;

public sealed record SearchResult(string Title, string Kind, string Glyph, string Target, object? Param)
{
    public override string ToString() => Title;
}

public sealed partial class MainWindow : Window
{
    static readonly Dictionary<string, Type> Pages = new()
    {
        ["dashboard"] = typeof(DashboardPage), ["library"] = typeof(LibraryPage), ["editor"] = typeof(EditorPage),
        ["components"] = typeof(ComponentsPage), ["utilities"] = typeof(UtilitiesPage), ["automation"] = typeof(AutomationPage),
        ["modules"] = typeof(ModulesPage), ["backup"] = typeof(BackupPage), ["settings"] = typeof(SettingsPage),
    };

    static readonly (string Title, string Target, object? Param, string Keywords)[] StaticEntries =
    {
        ("Dashboard", "dashboard", null, "home status engine overview"),
        ("Theme Library", "library", null, "themes browse import export"),
        ("Component presets", "library", "presets", "preset browser styler"),
        ("Theme Editor", "editor", null, "edit customize compare history"),
        ("Components", "components", null, "capabilities windows taskbar start"),
        ("Desktop Utilities", "utilities", null, "island dock widgets launcher clipboard shelf overlay media productivity"),
        ("Automation", "automation", null, "rules triggers schedule"),
        ("Modules", "modules", null, "mods hosted capability"),
        ("Backup & Restore", "backup", null, "snapshot baseline recovery restore"),
        ("Settings · Appearance", "settings", "appearance", "accent color theme dark light motion"),
        ("Settings · General", "settings", "general", "preview timeout editor"),
        ("Settings · Startup & tray", "settings", "startup", "launch login tray minimized"),
        ("Settings · Performance", "settings", "performance", "runtime memory"),
        ("Settings · Theme storage", "settings", "storage", "path folder"),
        ("Settings · Updates", "settings", "updates", "version update"),
        ("Settings · Privacy", "settings", "privacy", "telemetry cache online previews"),
        ("Settings · Diagnostics", "settings", "diagnostics", "logs"),
        ("Settings · Advanced", "settings", "advanced", "reset data folder"),
        ("Settings · About", "settings", "about", "licenses credits version third party"),
    };

    bool _dismissed;
    PreviewState? _lastState;
    CancellationTokenSource? _searchCts;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        // Size in effective pixels (scaled by the monitor DPI) and keep it inside the work area
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        int w = (int)Math.Min(1480 * scale, area.Width * 0.94), h = (int)Math.Min(940 * scale, area.Height * 0.94);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        AppWindow.Title = "Themify";
        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        tb.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 0xD0, 0xD0, 0xD6);
        tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x30, 255, 255, 255);

        ApplyTheme();
        AppServices.Settings.Changed += (_, _) => Ui.OnUi(() => { ApplyTheme(); Accent.Apply(AppServices.Settings.Current.AccentColor); });

        Root.Loaded += (_, _) =>
        {
            // Cold start metric: process start → first rendered frame
            void OnFrame(object? s, object e)
            {
                CompositionTarget.Rendering -= OnFrame;
                var ms = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                Log.Metric($"Startup: first frame after {ms:F0} ms");
            }
            CompositionTarget.Rendering += OnFrame;
        };

        Navigate("dashboard");
        _ = HookPreviewAsync();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    void ApplyTheme() => Root.RequestedTheme = AppServices.Settings.Current.AppTheme switch
    {
        "Light" => ElementTheme.Light,
        "System" => ElementTheme.Default,
        _ => ElementTheme.Dark,
    };

    public void Navigate(string tag, object? param = null)
    {
        if (!Pages.TryGetValue(tag, out var type)) return;
        NavigationTransitionInfo t = Ui.ReduceMotion ? new SuppressNavigationTransitionInfo() : new EntranceNavigationTransitionInfo();
        ContentFrame.Navigate(type, param, t);
        var item = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item)) { _syncing = true; Nav.SelectedItem = item; _syncing = false; }
    }

    bool _syncing;

    void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncing || args.SelectedItem is not NavigationViewItem { Tag: string tag }) return;
        Navigate(tag);
    }

    // ---------------- Search (Ctrl+K) ----------------

    void OnSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Search.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    async void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        KeyChip.Visibility = sender.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var q = sender.Text.Trim();
        if (q.Length == 0) { sender.ItemsSource = null; return; }
        var results = new List<SearchResult>();
        foreach (var e in StaticEntries)
            if (e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                results.Add(new(e.Title, "Page", "", e.Target, e.Param));
        try
        {
            await AppServices.Ready;
            var themes = await AppServices.Library.ListAsync(new ThemeQuery(Search: q), cts.Token);
            results.AddRange(themes.Take(6).Select(t => new SearchResult(t.Name, $"Theme · {t.Category}", "", "library", "theme:" + t.Id)));
            results.AddRange(AppServices.Presets.All.Where(p => p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(8)
                .Select(p => new SearchResult(p.DisplayName, $"Preset · {Components.Name(p.ComponentId)}", "", "library", "preset:" + p.Id)));
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log.Error("Search failed", ex); }
        if (cts.IsCancellationRequested) return;
        sender.ItemsSource = results.Count > 0 ? results : new List<SearchResult> { new("No matches", "Try a theme, preset or setting name", "", "", null) };
    }

    void OnSearchChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args) => Go(args.SelectedItem as SearchResult);

    void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        Go(args.ChosenSuggestion as SearchResult ?? (sender.ItemsSource as List<SearchResult>)?.FirstOrDefault());

    void Go(SearchResult? r)
    {
        if (r is null || r.Target.Length == 0) return;
        Search.Text = "";
        Navigate(r.Target, r.Param);
    }

    // ---------------- Preview bar ----------------

    async Task HookPreviewAsync()
    {
        try { await AppServices.Ready; }
        catch (Exception ex)
        {
            Log.Error("Startup failed", ex);
            await Ui.ShowAsync("Themify could not start its services", ex.Message);
            return;
        }
        AppServices.Preview.StateChanged += (_, _) => Ui.OnUi(UpdatePreviewBar);
        UpdatePreviewBar();
    }

    void UpdatePreviewBar()
    {
        var p = AppServices.Preview;
        var state = p.State;
        if (state != _lastState) { _dismissed = false; _lastState = state; }
        bool active = state is PreviewState.Applying or PreviewState.PreviewActive or PreviewState.AwaitingConfirmation;
        bool countdown = state is PreviewState.PreviewActive or PreviewState.AwaitingConfirmation || (state == PreviewState.Simulated && p.SecondsRemaining > 0);
        bool show = !_dismissed && state != PreviewState.Ready && (active || state is PreviewState.Kept or PreviewState.Reverted or PreviewState.Failed or PreviewState.Simulated);
        PreviewBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        var total = Math.Max(AppServices.Settings.Current.PreviewTimeoutSeconds, p.SecondsRemaining);
        CountdownRing.Maximum = Math.Max(1, total);
        CountdownRing.Value = p.SecondsRemaining;
        CountdownRing.IsIndeterminate = state == PreviewState.Applying;
        CountdownRing.Visibility = active || countdown ? Visibility.Visible : Visibility.Collapsed;
        CountdownText.Text = countdown ? p.SecondsRemaining.ToString() : "";
        ResultIcon.Visibility = active || countdown ? Visibility.Collapsed : Visibility.Visible;
        KeepButton.Visibility = RevertButton.Visibility = countdown ? Visibility.Visible : Visibility.Collapsed;
        DismissButton.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        PreviewBadgeHost.Content = new StatusBadge(state.ToString());

        (PreviewTitle.Text, PreviewMessage.Text, ResultIcon.Glyph) = state switch
        {
            PreviewState.Applying => ("Applying theme…", "Waiting for the engine to confirm.", ""),
            PreviewState.PreviewActive or PreviewState.AwaitingConfirmation =>
                ("Previewing on your desktop", $"Keep the changes or they revert automatically in {p.SecondsRemaining} s.", ""),
            PreviewState.Simulated => ("Simulated preview",
                "The engine isn't running, so nothing on your desktop changed. Start ThemifyEngine to try themes for real." +
                (p.SecondsRemaining > 0 ? $" Simulated countdown: {p.SecondsRemaining} s." : ""), ""),
            PreviewState.Kept => ("Changes kept", "The engine confirmed the new appearance.", ""),
            PreviewState.Reverted => ("Previous appearance restored", "The engine reverted every key the preview touched.", ""),
            PreviewState.Failed => ("Preview failed", p.LastError ?? "The engine reported a failure.", ""),
            _ => ("", "", ""),
        };
        ResultIcon.Foreground = (Brush)Application.Current.Resources[state switch
        {
            PreviewState.Kept => "TfSupportedBrush",
            PreviewState.Failed => "TfFailedBrush",
            PreviewState.Simulated => "TfExperimentalBrush",
            _ => "TfTextSecondaryBrush",
        }];
    }

    async void OnKeep(object sender, RoutedEventArgs e) => await Ui.RunAsync("Keep changes", () => AppServices.Preview.KeepAsync());
    async void OnRevert(object sender, RoutedEventArgs e) => await Ui.RunAsync("Revert", () => AppServices.Preview.RevertAsync());
    void OnDismiss(object sender, RoutedEventArgs e) { _dismissed = true; PreviewBar.Visibility = Visibility.Collapsed; }
}
