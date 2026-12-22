using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.Pages;

public sealed partial class UtilitiesPage : Page
{
    static readonly Dictionary<string, string> HostedMod = new()
    {
        [ComponentIds.Island] = "dynamic-island-for-windows",
        [ComponentIds.Dock] = "taskbar-dock-animation",
    };

    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly Dictionary<string, StatusBadge> _badges = new();
    readonly Dictionary<string, TextBlock> _reasons = new();

    static string StatusPath => Path.Combine(ThemifyPaths.Root, "desktop-status.json");

    public UtilitiesPage()
    {
        InitializeComponent();
        _poll.Tick += (_, _) => UpdateStatus();
        Unloaded += (_, _) => _poll.Stop();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        State.Set(ViewState.Loading);
        try
        {
            await AppServices.Ready;
            Build();
            UpdateStatus();
            _poll.Start();
            State.Set(ViewState.Hidden);
        }
        catch (Exception ex)
        {
            Log.Error("Utilities load failed", ex);
            State.Set(ViewState.Error, "Couldn't load utilities", ex.Message);
        }
    }

    static Style S(string k) => (Style)Application.Current.Resources[k];

    static UtilitySettings Get(DesktopRuntimeSettings s, string id)
    {
        if (!s.Utilities.TryGetValue(id, out var u)) s.Utilities[id] = u = new UtilitySettings();
        return u;
    }

    static void Mutate(string id, Action<UtilitySettings> change)
    {
        var s = AppServices.Desktop.Current;
        change(Get(s, id));
        AppServices.Desktop.Save(s);
    }

    void Build()
    {
        List.Children.Clear();
        var settings = AppServices.Desktop.Current;
        foreach (var id in ComponentIds.RuntimeUtilities)
        {
            var meta = Components.Get(id);
            var u = settings.Utilities.GetValueOrDefault(id) ?? new UtilitySettings();
            var body = new StackPanel { Spacing = 10 };

            var head = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            head.Children.Add(new FontIcon { Glyph = meta.Glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
            var title = new StackPanel { Spacing = 2 };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(new TextBlock { Text = HostedMod.ContainsKey(id) ? $"Themify {meta.Name}" : meta.Name, Style = S("TfSubtitleText"), FontSize = 17 });
            var badge = new StatusBadge("Unknown");
            _badges[id] = badge;
            line.Children.Add(badge);
            title.Children.Add(line);
            var reason = new TextBlock { Style = S("TfCaptionText") };
            _reasons[id] = reason;
            title.Children.Add(reason);
            Grid.SetColumn(title, 1);
            head.Children.Add(title);
            var toggle = new ToggleSwitch { IsOn = u.Enabled, OnContent = "On", OffContent = "Off", MinWidth = 0 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, $"Enable {meta.Name}");
            toggle.Toggled += async (_, _) =>
            {
                var on = toggle.IsOn;
                await Ui.RunAsync($"{(on ? "Enable" : "Disable")} {meta.Name}", async () =>
                {
                    Mutate(id, x => x.Enabled = on);
                    if (HostedMod.TryGetValue(id, out var mod)) await AppServices.Mods.SetEnabledAsync(mod, on);
                    AppServices.Activity.Add("utility", $"{meta.Name} {(on ? "enabled" : "disabled")}");
                });
            };
            Grid.SetColumn(toggle, 2);
            head.Children.Add(toggle);
            body.Children.Add(head);

            // Preset
            var presets = AppServices.Presets.ForComponent(id);
            var presetBox = new ComboBox { Header = "Preset", MinWidth = 240 };
            presetBox.Items.Add(new ComboBoxItem { Content = "Default", Tag = "default" });
            foreach (var p in presets) presetBox.Items.Add(new ComboBoxItem { Content = p.DisplayName, Tag = p.Id });
            presetBox.SelectedItem = presetBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == u.Preset) ?? presetBox.Items[0];
            presetBox.SelectionChanged += (_, _) => { if (presetBox.SelectedItem is ComboBoxItem { Tag: string t }) Mutate(id, x => x.Preset = t); };
            body.Children.Add(presetBox);

            // Config
            var settingsExpander = new Expander { Header = "Settings", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            settingsExpander.Expanding += (_, _) =>
            {
                if (settingsExpander.Content is not null) return; // built lazily: the island mod has ~100 fields
                var cfg = new StackPanel { Spacing = 2 };
                if (HostedMod.TryGetValue(id, out var modId) && AppServices.Mods.Mods.FirstOrDefault(m => m.Id == modId) is { } mod)
                {
                    var status = AppServices.Mods.GetStatus(modId);
                    cfg.Children.Add(new TextBlock { Text = $"Runs the hosted “{mod.Name}” mod v{mod.Version} by {mod.Author} ({mod.License}).", Style = S("TfSecondaryText") });
                    cfg.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "Mod host status", Style = S("TfCaptionText"), VerticalAlignment = VerticalAlignment.Center }, new StatusBadge(status.ToString()) } });
                    if (AppServices.Mods.GetError(modId) is { } err) cfg.Children.Add(new TextBlock { Text = err, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TfFailedBrush"], TextWrapping = TextWrapping.Wrap });
                    cfg.Children.Add(ModSettings.Form(mod));
                }
                else
                    cfg.Children.Add(ConfigEditor(id));
                settingsExpander.Content = cfg;
            };
            body.Children.Add(settingsExpander);

            List.Children.Add(new Border { Style = S("TfCard"), Child = body });
        }
    }

    // Runtime utilities publish no setting schema yet, so the config is edited as typed key/value pairs.
    UIElement ConfigEditor(string id)
    {
        var panel = new StackPanel { Spacing = 2 };
        void Render()
        {
            panel.Children.Clear();
            var config = AppServices.Desktop.Current.Utilities.GetValueOrDefault(id)?.Config ?? new();
            if (config.Count == 0)
                panel.Children.Add(new TextBlock { Text = "Using the utility's built-in defaults. Add a setting to override one.", Style = S("TfSecondaryText") });
            foreach (var (k, v) in config.OrderBy(kv => kv.Key))
            {
                var key = k;
                var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
                row.Children.Add(FormBuilder.Typed(key, key, FormBuilder.Kind(v), v?.DeepClone(), nv => Mutate(id, x => x.Config[key] = nv)));
                var remove = new Button { Style = S("TfIconButton"), Content = new FontIcon { Glyph = "", FontSize = 13 } };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, $"Remove {key}");
                remove.Click += (_, _) => { Mutate(id, x => x.Config.Remove(key)); Render(); };
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                panel.Children.Add(row);
            }
            var add = new Button { Content = "Add setting…", Style = S("TfButton"), Margin = new Thickness(0, 6, 0, 0) };
            add.Click += async (_, _) =>
            {
                var key = await Ui.PromptAsync("Add setting", "Setting name");
                if (key is null) return;
                var raw = await Ui.PromptAsync("Add setting", $"Value for {key} (true, 12, \"text\" or JSON)", "");
                if (raw is null) return;
                JsonNode? value;
                try { value = JsonNode.Parse(raw); } catch (JsonException) { value = JsonValue.Create(raw); }
                Mutate(id, x => x.Config[key] = value);
                Render();
            };
            panel.Children.Add(add);
        }
        Render();
        return panel;
    }

    void UpdateStatus()
    {
        bool running = Win32.IsRunning("Themify.Desktop");
        RuntimeBadge.Status = running ? "Running" : "Unavailable";
        RuntimeText.Text = running ? "Themify.Desktop is running and watching desktop.json."
            : Win32.SiblingExists("Themify.Desktop.exe") ? "Desktop runtime not running. Utilities stay off until it starts."
            : "Desktop runtime not running, and Themify.Desktop.exe was not found next to Themify.";
        StartRuntime.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StartRuntime.IsEnabled = Win32.SiblingExists("Themify.Desktop.exe");

        JsonObject? status = null;
        try { if (File.Exists(StatusPath)) status = JsonNode.Parse(File.ReadAllText(StatusPath)) as JsonObject; }
        catch (Exception ex) when (ex is IOException or JsonException) { /* the runtime rewrites the file; try again next tick */ }
        foreach (var (id, badge) in _badges)
        {
            var s = status?[id] as JsonObject;
            var st = (string?)s?["status"];
            badge.Status = !running ? "Stopped" : st ?? "Unknown";
            _reasons[id].Text = !running ? "Desktop runtime not running" : (string?)s?["reason"] ?? (st is null ? "No status reported yet" : "");
        }
    }

    async void OnStartRuntime(object sender, RoutedEventArgs e)
    {
        if (Win32.LaunchSibling("Themify.Desktop.exe") is { } err) { await Ui.ShowAsync("Can't start the desktop runtime", err); return; }
        AppServices.Activity.Add("runtime", "Started Themify.Desktop");
        await Task.Delay(1000);
        UpdateStatus();
    }
}
