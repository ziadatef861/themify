using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.Pages;

public sealed partial class ModulesPage : Page
{
    public ModulesPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e) => await RenderAsync();

    async void OnTab(object sender, RoutedEventArgs e) { if (List is not null) await RenderAsync(); }

    static Style S(string k) => (Style)Application.Current.Resources[k];

    async Task RenderAsync()
    {
        State.Set(ViewState.Loading);
        List.Children.Clear();
        try
        {
            await AppServices.Ready;
            if (EngineTab.IsChecked == true) await RenderEngineAsync();
            else RenderMods();
            State.Set(ViewState.Hidden);
        }
        catch (Exception ex)
        {
            Log.Error("Modules load failed", ex);
            State.Set(ViewState.Error, "Couldn't load modules", ex.Message);
        }
    }

    void RenderMods()
    {
        var mods = AppServices.Mods.Mods;
        if (mods.Count == 0) { State.Set(ViewState.Empty, "No hosted mods", "The mod catalog is empty."); return; }
        if (!Win32.IsRunning("ThemifyModHost"))
            List.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational, Title = "Mod host not running",
                Message = "Enabled mods start when ThemifyModHost runs. Settings are saved now and picked up then." });
        foreach (var mod in mods) List.Children.Add(ModCard(mod));
    }

    UIElement ModCard(ModInfo mod)
    {
        var status = AppServices.Mods.GetStatus(mod.Id);
        var body = new StackPanel { Spacing = 8 };
        var head = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        var title = new StackPanel { Spacing = 2 };
        title.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = mod.Name, Style = S("TfSubtitleText"), FontSize = 17 }, new StatusBadge(status.ToString()) } });
        title.Children.Add(new TextBlock { Text = $"v{mod.Version} · by {mod.Author} · license {(mod.License.Length > 0 ? mod.License : "not stated")}", Style = S("TfSecondaryText") });
        title.Children.Add(new TextBlock { Text = "Targets: " + string.Join(", ", mod.Include) + (mod.Exclude.Count > 0 ? " · excludes " + string.Join(", ", mod.Exclude) : ""), Style = S("TfCaptionText") });
        head.Children.Add(title);
        var toggle = new ToggleSwitch { IsOn = status is ModRuntimeStatus.Enabled or ModRuntimeStatus.Running or ModRuntimeStatus.Failed, OnContent = "Enabled", OffContent = "Disabled", MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, $"Enable {mod.Name}");
        toggle.Toggled += async (_, _) =>
        {
            var on = toggle.IsOn;
            await Ui.RunAsync(on ? "Enable mod" : "Disable mod", () => AppServices.Mods.SetEnabledAsync(mod.Id, on));
            AppServices.Activity.Add("mod", $"{mod.Name} {(on ? "enabled" : "disabled")}");
        };
        Grid.SetColumn(toggle, 1);
        head.Children.Add(toggle);
        body.Children.Add(head);
        if (mod.Description.Length > 0) body.Children.Add(new TextBlock { Text = mod.Description, Style = S("TfBodyText"), MaxLines = 3 });
        if (status == ModRuntimeStatus.NotBuilt)
            body.Children.Add(new TextBlock { Text = "Not built yet: the mod host compiles it with its own toolchain (native/modhost/build.ps1).", Style = S("TfCaptionText") });
        if (AppServices.Mods.GetError(mod.Id) is { } err)
            body.Children.Add(new TextBlock { Text = err, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TfFailedBrush"], TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });

        var expander = new Expander { Header = $"Settings ({mod.Settings.Count})", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var host = new StackPanel { Spacing = 8 };
        var advanced = new CheckBox { Content = "Show raw setting names" };
        var reset = new Button { Content = "Reset to defaults", Style = S("TfButton") };
        var formHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void Build() => formHost.Content = ModSettings.Form(mod, advanced.IsChecked == true);
        advanced.Click += (_, _) => Build();
        reset.Click += async (_, _) =>
        {
            if (!await Ui.ConfirmAsync($"Reset {mod.Name}?", "All of this mod's settings go back to the defaults from its header.", "Reset", destructive: true)) return;
            if (await Ui.RunAsync("Reset settings", () => AppServices.Mods.ResetSettingsAsync(mod.Id))) Build();
        };
        host.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { reset, advanced } });
        host.Children.Add(formHost);
        expander.Content = host;
        expander.Expanding += (_, _) => { if (formHost.Content is null) Build(); }; // build lazily: some mods have hundreds of fields
        body.Children.Add(expander);
        return new Border { Style = S("TfCard"), Child = body };
    }

    async Task RenderEngineAsync()
    {
        var caps = await AppServices.EngineStatus.CapabilitiesAsync(refresh: true);
        if (caps is null)
        {
            State.Set(ViewState.Error, "Engine not running", AppServices.EngineStatus.Error ?? "Start ThemifyEngine to list its component modules.");
            return;
        }
        foreach (var c in caps)
        {
            var exp = new Expander
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new TextBlock { Text = Components.Name(c.Id), Style = S("TfSubtitleText") }, new StatusBadge(c.DerivedStatus.ToString()), new TextBlock { Text = $"{c.Properties.Count} properties", Style = S("TfCaptionText"), VerticalAlignment = VerticalAlignment.Center } } },
            };
            var rows = new StackPanel { Spacing = 6 };
            foreach (var p in c.Properties)
            {
                var row = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(120) }, new ColumnDefinition() } };
                row.Children.Add(new StatusBadge(p.Support.ToString()));
                var t = new StackPanel { Children = { new TextBlock { Text = $"{p.Key}  ({p.Type})", FontFamily = new("Cascadia Mono,Consolas"), FontSize = 12, IsTextSelectionEnabled = true } } };
                if (p.Reason is { } r) t.Children.Add(new TextBlock { Text = r, Style = S("TfCaptionText") });
                Grid.SetColumn(t, 1);
                row.Children.Add(t);
                rows.Children.Add(row);
            }
            if (c.Properties.Count == 0) rows.Children.Add(new TextBlock { Text = "No properties on this build.", Style = S("TfSecondaryText") });
            exp.Content = rows;
            List.Children.Add(exp);
        }
    }
}
