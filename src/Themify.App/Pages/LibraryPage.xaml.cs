using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.App.ViewModels;
using Themify.Core.Model;

namespace Themify.App.Pages;

public sealed partial class LibraryPage : Page
{
    public LibraryViewModel VM { get; } = new();

    public LibraryPage()
    {
        InitializeComponent();
        VM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(VM.IsEmpty)) UpdateEmpty();
            if (e.PropertyName is nameof(VM.Selected)) UpdateDetails();
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        ThemesState.Set(ViewState.Loading);
        var param = e.Parameter as string;
        try
        {
            await VM.LoadAsync(param?.StartsWith("theme:") == true ? param[6..] : null);
            UpdateEmpty();
            if (param?.StartsWith("presets:") == true)
            {
                PresetsTab.IsChecked = true;
                PresetComponentBox.SelectedItem = Components.Name(param["presets:".Length..]);
            }
            else if (param == "presets" || param?.StartsWith("preset:") == true)
            {
                PresetsTab.IsChecked = true;
                if (param.StartsWith("preset:") && AppServices.Presets.Find(param[7..]) is { } p)
                {
                    VM.PresetSearch = p.DisplayName;
                    PresetComponentBox.SelectedItem = Components.Name(p.ComponentId);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Library load failed", ex);
            ThemesState.Set(ViewState.Error, "Couldn't load the library", ex.Message, "Retry");
        }
    }

    void UpdateEmpty() => ThemesState.Set(VM.IsEmpty ? ViewState.Empty : ViewState.Hidden,
        "No themes match", "Change the search or filters, or import a .themify file.", "Clear filters");

    void UpdateDetails()
    {
        var doc = VM.Selected?.Doc;
        DetailComponents.Text = doc is null ? "" : "Components: " + string.Join(", ", doc.Components.Keys.Select(Components.Name));
    }

    async void OnClearFilters(object? sender, EventArgs e)
    {
        VM.Search = "";
        VM.Category = "All categories";
        try { await VM.LoadAsync(); UpdateEmpty(); }
        catch (Exception ex) { ThemesState.Set(ViewState.Error, "Couldn't load the library", ex.Message, "Retry"); }
    }

    void OnFilter(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag }) VM.Filter = tag;
    }

    void OnTab(object sender, RoutedEventArgs e)
    {
        if (ThemesPane is null) return;
        bool presets = PresetsTab.IsChecked == true;
        ThemesPane.Visibility = presets ? Visibility.Collapsed : Visibility.Visible;
        PresetsPane.Visibility = presets ? Visibility.Visible : Visibility.Collapsed;
        if (presets && AppServices.Ready.IsCompletedSuccessfully)
        {
            VM.InitPresets();
            if (PresetComponentBox.Items.Count == 0)
            {
                foreach (var c in VM.PresetComponents) PresetComponentBox.Items.Add(c);
                PresetComponentBox.SelectedIndex = 0;
            }
            OnlineNote.Text = AppServices.Prefs.Current.AllowOnlinePreviews
                ? "Screenshots are downloaded from the mods' public guides."
                : "Online screenshots are off (Settings › Privacy); showing generated previews.";
        }
    }

    void OnPresetComponent(object sender, SelectionChangedEventArgs e)
    {
        if (PresetComponentBox.SelectedItem is string s) VM.PresetComponent = s;
    }

    async void OnPresetClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not PresetCard card) return;
        var p = card.Preset;
        var body = new StackPanel { Spacing = 8, MinWidth = 420 };
        body.Children.Add(new TextBlock { Text = card.Meta, Style = (Style)Application.Current.Resources["TfSecondaryText"] });
        if (p.Description is { } d) body.Children.Add(new TextBlock { Text = d, TextWrapping = TextWrapping.Wrap });
        foreach (var (k, v) in p.Properties)
            body.Children.Add(new TextBlock { Text = $"{k} = {v?.ToJsonString() ?? "null"}", FontFamily = new("Cascadia Mono,Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = p.DisplayName, Content = body, PrimaryButtonText = "Use in Theme Editor", CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary, RequestedTheme = ActualTheme,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) App.Window.Navigate("editor", "applyPreset:" + p.Id);
    }
}
