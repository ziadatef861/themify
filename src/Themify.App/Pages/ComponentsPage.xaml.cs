using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.Core.Model;

namespace Themify.App.Pages;

public sealed partial class ComponentsPage : Page
{
    public ComponentsPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e) => await LoadAsync(false);

    async void OnRefresh(object sender, RoutedEventArgs e) => await LoadAsync(true);

    async void OnStartEngine(object sender, RoutedEventArgs e)
    {
        if (Win32.LaunchSibling("ThemifyEngine.exe") is { } err) { await Ui.ShowAsync("Can't start the engine", err); return; }
        await Task.Delay(1200);
        await LoadAsync(true);
    }

    static Style S(string k) => (Style)Application.Current.Resources[k];

    async Task LoadAsync(bool refresh)
    {
        State.Set(ViewState.Loading);
        List.Children.Clear();
        try
        {
            await AppServices.Ready;
            var caps = await AppServices.EngineStatus.CapabilitiesAsync(refresh);
            EngineBar.IsOpen = caps is null;
            EngineBar.ActionButton.Visibility = Win32.SiblingExists("ThemifyEngine.exe") ? Visibility.Visible : Visibility.Collapsed;
            var active = AppServices.Settings.Current.ActiveThemeId is { } id ? await AppServices.Library.GetAsync(id) : null;
            foreach (var cid in ComponentIds.WindowsComponents)
                List.Children.Add(Card(cid, caps?.FirstOrDefault(c => c.Id == cid), caps is not null, active));
            State.Set(ViewState.Hidden);
        }
        catch (Exception ex)
        {
            Log.Error("Components load failed", ex);
            State.Set(ViewState.Error, "Couldn't load components", ex.Message);
        }
    }

    UIElement Card(string id, ComponentCapability? cap, bool engine, ThemeDocument? active)
    {
        var meta = Components.Get(id);
        var presets = AppServices.Presets.ForComponent(id);
        var grid = new Grid { ColumnSpacing = 20, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(220) }, new ColumnDefinition() } };

        var thumb = new Border { CornerRadius = new CornerRadius(10), Height = 124, VerticalAlignment = VerticalAlignment.Top, Child = new DesktopPreview { Theme = active, Selected = id, Thumbnail = true, IsHitTestVisible = false } };
        grid.Children.Add(thumb);

        var body = new StackPanel { Spacing = 8 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        head.Children.Add(new FontIcon { Glyph = meta.Glyph, FontSize = 18 });
        head.Children.Add(new TextBlock { Text = meta.Name, Style = S("TfSubtitleText"), FontSize = 17 });
        head.Children.Add(new StatusBadge(cap?.DerivedStatus.ToString() ?? (engine ? "Unavailable" : "Unknown")));
        body.Children.Add(head);

        if (!engine)
            body.Children.Add(new TextBlock { Text = "Status unknown — the engine is not running.", Style = S("TfSecondaryText") });
        else if (cap is null || cap.Properties.Count == 0)
            body.Children.Add(new TextBlock { Text = "The engine reports no properties for this component on this build.", Style = S("TfSecondaryText") });
        else
        {
            var props = new Expander
            {
                Header = $"{cap.Properties.Count} properties · " + string.Join(", ", cap.Properties.GroupBy(p => p.Support).Select(g => $"{g.Count()} {g.Key}")),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            var rows = new StackPanel { Spacing = 6 };
            foreach (var p in cap.Properties)
            {
                var row = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(120) }, new ColumnDefinition() } };
                row.Children.Add(new StatusBadge(p.Support.ToString()));
                var info = new StackPanel();
                info.Children.Add(new TextBlock { Text = p.Key, FontFamily = new("Cascadia Mono,Consolas"), FontSize = 12, IsTextSelectionEnabled = true });
                var notes = new List<string>();
                if (p.Reason is { } r) notes.Add(r);
                if (p.RequiresElevation) notes.Add("needs administrator");
                if (p.RequiresRestart) notes.Add("needs restart");
                if (notes.Count > 0) info.Children.Add(new TextBlock { Text = string.Join(" · ", notes), Style = S("TfCaptionText") });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);
                rows.Children.Add(row);
            }
            props.Content = rows;
            body.Children.Add(props);
        }

        body.Children.Add(new TextBlock
        {
            Text = presets.Count == 0 ? "No presets." : $"{presets.Count} presets: " + string.Join(", ", presets.Take(6).Select(p => p.DisplayName)) + (presets.Count > 6 ? "…" : ""),
            Style = S("TfSecondaryText"),
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var edit = new Button { Content = "Edit in Theme Editor", Style = S("TfButton") };
        edit.Click += (_, _) => App.Window.Navigate("editor", "component:" + id);
        actions.Children.Add(edit);
        if (presets.Count > 0)
        {
            var browse = new HyperlinkButton { Content = "Browse presets" };
            browse.Click += (_, _) => App.Window.Navigate("library", "presets:" + id);
            actions.Children.Add(browse);
        }
        body.Children.Add(actions);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        return new Border { Style = S("TfCard"), Child = grid };
    }
}
