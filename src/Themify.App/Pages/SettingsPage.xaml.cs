using System.Diagnostics;
using System.Reflection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Win32;
using Themify.App.Services;
using Themify.Core.Services;

namespace Themify.App.Pages;

/// <summary>All settings write through ISettingsStore immediately; accent and app theme update live.</summary>
public sealed partial class SettingsPage : Page
{
    static readonly string[] Swatches = { "#8B5CF6", "#6366F1", "#0EA5E9", "#14B8A6", "#22C55E", "#F59E0B", "#F43F5E", "#EC4899" };
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly Dictionary<string, FrameworkElement> _sections = new();

    public SettingsPage() => InitializeComponent();

    static Style S(string k) => (Style)Application.Current.Resources[k];
    static AppSettings Cur => AppServices.Settings.Current;

    static void Update(Action<AppSettings> change)
    {
        var s = Cur;
        change(s);
        AppServices.Settings.Save(s);
    }

    static void UpdatePrefs(Action<UiPrefs> change)
    {
        var p = AppServices.Prefs.Current;
        change(p);
        AppServices.Prefs.Save(p);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        await AppServices.Ready;
        Build();
        if (e.Parameter is string section && _sections.TryGetValue(section, out var el))
        {
            el.UpdateLayout();
            el.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = !Ui.ReduceMotion });
        }
    }

    StackPanel Section(string id, string title, string glyph)
    {
        var body = new StackPanel { Spacing = 4 };
        var card = new Border { Style = S("TfCard"), Child = body };
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 8),
            Children = { new FontIcon { Glyph = glyph, FontSize = 16 }, new TextBlock { Text = title, Style = S("TfSubtitleText") } },
        });
        _sections[id] = card;
        Root.Children.Add(card);
        return body;
    }

    static Grid Row(string title, string? caption, FrameworkElement control)
    {
        var g = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 6, 0, 6), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        t.Children.Add(new TextBlock { Text = title, Style = S("TfBodyText") });
        if (caption is not null) t.Children.Add(new TextBlock { Text = caption, Style = S("TfCaptionText") });
        g.Children.Add(t);
        control.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, title);
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    static ToggleSwitch Toggle(bool value, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = value, OnContent = "On", OffContent = "Off", MinWidth = 0 };
        t.Toggled += (_, _) => set(t.IsOn);
        return t;
    }

    static TextBlock Para(string text) => new() { Text = text, Style = S("TfSecondaryText"), Margin = new Thickness(0, 2, 0, 6) };

    void Build()
    {
        Root.Children.Clear();
        _sections.Clear();
        Root.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children = { new TextBlock { Text = "Settings", Style = S("TfDisplayText") }, new TextBlock { Text = "Changes save immediately.", Style = S("TfSecondaryText") } },
        });

        // Appearance
        var a = Section("appearance", "Appearance", "");
        var themeSeg = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var mode in new[] { "Dark", "Light", "System" })
        {
            var rb = new RadioButton { Content = mode, GroupName = "apptheme", Style = S("TfSegment"), IsChecked = Cur.AppTheme == mode };
            rb.Checked += (_, _) => Update(s => s.AppTheme = mode);
            themeSeg.Children.Add(rb);
        }
        a.Children.Add(Row("App theme", "Themify is designed dark-first.", new Border { Style = S("TfSegmentHost"), Child = themeSeg }));
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var hex in Swatches)
        {
            var c = Accent.Parse(hex)!.Value;
            var b = new Button
            {
                Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(c), BorderThickness = new Thickness(Cur.AccentColor.Equals(hex, StringComparison.OrdinalIgnoreCase) ? 3 : 0),
                BorderBrush = (Brush)Application.Current.Resources["TfTextPrimaryBrush"],
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, "Accent " + hex);
            ToolTipService.SetToolTip(b, hex);
            b.Click += (_, _) => { Update(s => s.AccentColor = hex); Build(); };
            swatches.Children.Add(b);
        }
        var picker = new ColorPicker { Color = Accent.Parse(Cur.AccentColor) ?? Accent.Parse(Accent.Default)!.Value, IsAlphaEnabled = false, IsMoreButtonVisible = false };
        var use = new Button { Content = "Use this color", Style = S("TfAccentButton"), HorizontalAlignment = HorizontalAlignment.Right };
        var flyout = new Flyout { Content = new StackPanel { Spacing = 8, Children = { picker, use } } };
        use.Click += (_, _) => { flyout.Hide(); Update(s => s.AccentColor = Accent.ToHex(picker.Color)); Build(); };
        var custom = new Button { Content = "Custom…", Style = S("TfButton"), Flyout = flyout };
        swatches.Children.Add(custom);
        a.Children.Add(Row("Accent color", $"Current {Cur.AccentColor}. Text and fills are adjusted to keep 4.5:1 contrast.", swatches));
        a.Children.Add(Row("Reduce motion", "Turns off page and panel transitions. Windows' own animation setting is respected too.", Toggle(Cur.ReduceMotion, v => Update(s => s.ReduceMotion = v))));

        // General
        var g = Section("general", "General", "");
        var timeout = new NumberBox { Value = Cur.PreviewTimeoutSeconds, Minimum = 5, Maximum = 120, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, MinWidth = 120 };
        timeout.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) Update(s => s.PreviewTimeoutSeconds = (int)e.NewValue); };
        g.Children.Add(Row("Preview countdown (seconds)", "How long Try on Desktop waits for Keep before reverting.", timeout));
        g.Children.Add(Row("Open the editor in Advanced mode", "Shows raw keys, ownership and style arrays by default.", Toggle(Cur.AdvancedEditorByDefault, v => Update(s => s.AdvancedEditorByDefault = v))));

        // Startup
        var st = Section("startup", "Startup & tray", "");
        st.Children.Add(Row("Launch Themify when I sign in", "Adds Themify to your user startup entries (HKCU Run).", Toggle(Cur.LaunchAtStartup, v =>
        {
            Update(s => s.LaunchAtStartup = v);
            SetRunEntry();
        })));
        st.Children.Add(Row("Start minimized", "When launched at sign-in, start minimized.", Toggle(Cur.StartMinimizedToTray, v =>
        {
            Update(s => s.StartMinimizedToTray = v);
            SetRunEntry();
        })));
        st.Children.Add(Para("The tray icon belongs to the desktop runtime (Themify.Desktop), which keeps running when this window closes."));

        // Performance
        var pf = Section("performance", "Performance", "");
        pf.Children.Add(Row("Run desktop utilities", "Starts Themify.Desktop with Themify. Turn off to use themes only.", Toggle(Cur.RunDesktopRuntime, v => Update(s => s.RunDesktopRuntime = v))));
        var proc = Process.GetCurrentProcess();
        pf.Children.Add(Para($"Themify is using {proc.WorkingSet64 / (1024 * 1024)} MB of memory. Startup time is written to the local log."));

        // Storage
        var sg = Section("storage", "Theme storage", "");
        var path = new TextBox { Text = Cur.ThemeStoragePath, PlaceholderText = ThemifyPaths.Root + " (default)", MinWidth = 360, IsReadOnly = true };
        var browse = new Button { Content = "Change…", Style = S("TfButton") };
        browse.Click += async (_, _) =>
        {
            if (await Ui.PickFolderAsync() is { } f) { Update(s => s.ThemeStoragePath = f); path.Text = f; }
        };
        var reset = new Button { Content = "Use default", Style = S("TfButton") };
        reset.Click += (_, _) => { Update(s => s.ThemeStoragePath = ""); path.Text = ""; };
        sg.Children.Add(Row("Library folder", "Where themes and their index are stored. Takes effect next time Themify starts.",
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { path, browse, reset } }));

        // Updates
        var up = Section("updates", "Updates", "");
        up.Children.Add(Para($"Manual updates only. Themify {Version} never checks for updates or contacts a server on its own; install new versions yourself."));

        // Privacy
        var pr = Section("privacy", "Privacy", "");
        pr.Children.Add(Para("Themify has no telemetry. Logs and history stay on this PC. The only network access is optional preset screenshots below."));
        pr.Children.Add(Row("Download preset screenshots", "Fetches preview images from the mods' public style guides on GitHub and caches them locally.",
            Toggle(AppServices.Prefs.Current.AllowOnlinePreviews, v => UpdatePrefs(p => p.AllowOnlinePreviews = v))));
        var cacheText = new TextBlock { Style = S("TfCaptionText") };
        void ShowCache() => cacheText.Text = $"Cache: {PreviewImages.CacheBytes() / 1024} KB";
        ShowCache();
        var clear = new Button { Content = "Clear caches", Style = S("TfButton") };
        clear.Click += async (_, _) => { await Ui.RunAsync("Clear caches", () => Task.Run(PreviewImages.ClearCache)); ShowCache(); };
        pr.Children.Add(Row("Cached previews", null, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { cacheText, clear } }));

        // Diagnostics
        var dg = Section("diagnostics", "Diagnostics", "");
        dg.Children.Add(Row("Keep diagnostic logs", "Errors are always logged locally.", Toggle(Cur.KeepDiagnosticLogs, v => Update(s => s.KeepDiagnosticLogs = v))));
        var level = new ComboBox { MinWidth = 160, Items = { "Info", "Error" }, SelectedItem = AppServices.Prefs.Current.LogLevel };
        level.SelectionChanged += (_, _) => { if (level.SelectedItem is string l) UpdatePrefs(p => p.LogLevel = l); };
        dg.Children.Add(Row("Log level", null, level));
        var retention = new NumberBox { Value = Cur.LogRetentionDays, Minimum = 1, Maximum = 365, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, MinWidth = 120 };
        retention.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) Update(s => s.LogRetentionDays = (int)e.NewValue); };
        dg.Children.Add(Row("Delete logs older than (days)", null, retention));
        var openLogs = new Button { Content = "Open logs folder", Style = S("TfButton") };
        openLogs.Click += (_, _) => Win32.OpenFolder(ThemifyPaths.Logs);
        dg.Children.Add(Row("Log files", ThemifyPaths.Logs, openLogs));

        // Advanced
        var ad = Section("advanced", "Advanced", "");
        var openData = new Button { Content = "Open data folder", Style = S("TfButton") };
        openData.Click += (_, _) => Win32.OpenFolder(ThemifyPaths.Root);
        ad.Children.Add(Row("Data folder", ThemifyPaths.Root, openData));
        var resetApp = new Button { Content = "Reset settings", Style = S("TfButton") };
        resetApp.Click += async (_, _) =>
        {
            if (!await Ui.ConfirmAsync("Reset Themify settings?", "All settings on this page go back to their defaults. Themes, history, backups and desktop utilities are kept.", "Reset", destructive: true)) return;
            AppServices.Settings.Save(new AppSettings { ActiveThemeId = Cur.ActiveThemeId });
            AppServices.Prefs.Save(new UiPrefs());
            SetRunEntry();
            Build();
        };
        ad.Children.Add(Row("Reset app", "Restores default settings.", resetApp));

        // About
        var ab = Section("about", "About", "");
        ab.Children.Add(new TextBlock { Text = $"Themify {Version}", Style = S("TfTitleText") });
        ab.Children.Add(Para("Your Windows. Your Experience."));
        ab.Children.Add(new TextBlock { Text = "Hosted mod credits", Style = S("TfSectionLabel") });
        foreach (var m in AppServices.Mods.Mods)
            ab.Children.Add(new TextBlock { Text = $"{m.Name} {m.Version} — {m.Author} ({(m.License.Length > 0 ? m.License : "license not stated")})", Style = S("TfBodyText"), FontSize = 13 });
        var notices = new Expander { Header = "Third-party notices and licenses", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
        var file = Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY.md");
        notices.Content = new TextBlock
        {
            Text = File.Exists(file) ? File.ReadAllText(file) : "THIRD_PARTY.md is missing from this installation.",
            FontFamily = new FontFamily("Cascadia Mono,Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
        };
        ab.Children.Add(notices);
    }

    static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    static void SetRunEntry()
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (Cur.LaunchAtStartup)
            run.SetValue("Themify", $"\"{Environment.ProcessPath}\"{(Cur.StartMinimizedToTray ? " --minimized" : "")}");
        else
            run.DeleteValue("Themify", throwOnMissingValue: false);
    }
}
