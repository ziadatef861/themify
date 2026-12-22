using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Themify.App.Services;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.ViewModels;

public sealed partial class ThemeCard : ObservableObject
{
    public ThemeCard(ThemeSummary s) { Summary = s; _isFavorite = s.IsFavorite; }
    public ThemeSummary Summary { get; }
    public string Name => Summary.Name;
    public string Byline => $"{(Summary.Author.Length > 0 ? Summary.Author : "Unknown author")} · {Summary.Category}";
    [ObservableProperty] ThemeDocument? _doc;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FavoriteGlyph))] bool _isFavorite;
    public string FavoriteGlyph => IsFavorite ? "" : "";
}

public sealed partial class PresetCard : ObservableObject
{
    public PresetCard(ComponentPreset p)
    {
        Preset = p;
        Doc = new ThemeDocument { Name = p.DisplayName, Components = { [p.ComponentId] = new ComponentConfig { PresetId = p.Id, Properties = new(p.Properties) } } };
    }
    public ComponentPreset Preset { get; }
    public ThemeDocument Doc { get; }
    public string Name => Preset.DisplayName;
    public string Meta => $"{Components.Name(Preset.ComponentId)} · {Preset.Source}";
    public string Description => Preset.Description ?? $"{Preset.Properties.Count} properties";
    [ObservableProperty] string? _imagePath;
    public bool HasImage => ImagePath is not null;
    partial void OnImagePathChanged(string? value) => OnPropertyChanged(nameof(HasImage));
}

public sealed partial class LibraryViewModel : ObservableObject
{
    public ObservableCollection<ThemeCard> Themes { get; } = new();
    public ObservableCollection<PresetCard> Presets { get; } = new();
    public ObservableCollection<string> Categories { get; } = new();
    public List<string> PresetComponents { get; } = new();

    [ObservableProperty] string _search = "";
    [ObservableProperty] string _category = "All categories";
    [ObservableProperty] int _sortIndex;
    [ObservableProperty] string _filter = "all"; // all | favorites | recent | installed
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] ThemeCard? _selected;
    [ObservableProperty] bool _isEmpty;
    [ObservableProperty] string _presetComponent = "";
    [ObservableProperty] string _presetSearch = "";
    [ObservableProperty] string _presetSummary = "";

    public bool HasSelection => Selected is not null;
    CancellationTokenSource? _cts;

    partial void OnSearchChanged(string value) => _ = LoadAsync();
    partial void OnCategoryChanged(string value) => _ = LoadAsync();
    partial void OnSortIndexChanged(int value) => _ = LoadAsync();
    partial void OnFilterChanged(string value) => _ = LoadAsync();
    partial void OnPresetComponentChanged(string value) => LoadPresets();
    partial void OnPresetSearchChanged(string value) => LoadPresets();

    public async Task LoadAsync(string? selectId = null)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        await AppServices.Ready;
        var lib = AppServices.Library;
        if (Categories.Count == 0)
        {
            Categories.Add("All categories");
            foreach (var c in await lib.CategoriesAsync()) Categories.Add(c);
        }
        var q = new ThemeQuery(Search.Length > 0 ? Search : null, Category == "All categories" ? null : Category,
            FavoritesOnly: Filter == "favorites", RecentOnly: Filter == "recent", Sort: (ThemeSort)SortIndex);
        var list = await lib.ListAsync(q, cts.Token);
        if (cts.IsCancellationRequested) return;
        if (Filter == "installed") list = list.Where(t => !t.IsBuiltIn).ToList();
        var keep = selectId ?? Selected?.Summary.Id;
        Themes.Clear();
        foreach (var s in list) Themes.Add(new ThemeCard(s));
        IsEmpty = Themes.Count == 0;
        Selected = Themes.FirstOrDefault(t => t.Summary.Id == keep);
        foreach (var card in Themes.ToList())
        {
            if (cts.IsCancellationRequested) return;
            card.Doc = await lib.GetAsync(card.Summary.Id, cts.Token);
        }
    }

    public void InitPresets()
    {
        if (PresetComponents.Count > 0) return;
        PresetComponents.Add("All components");
        PresetComponents.AddRange(AppServices.Presets.All.Select(p => p.ComponentId).Distinct().OrderBy(Components.Name).Select(Components.Name));
        _presetComponent = "All components";
        LoadPresets();
    }

    public void LoadPresets()
    {
        if (AppServices.Presets is null) return;
        IEnumerable<ComponentPreset> all = AppServices.Presets.All;
        if (PresetComponent is { Length: > 0 } c && c != "All components") all = all.Where(p => Components.Name(p.ComponentId) == c);
        if (PresetSearch.Length > 0) all = all.Where(p => p.DisplayName.Contains(PresetSearch, StringComparison.OrdinalIgnoreCase) || p.Source.Contains(PresetSearch, StringComparison.OrdinalIgnoreCase));
        Presets.Clear();
        foreach (var p in all.OrderBy(p => p.ComponentId).ThenBy(p => p.DisplayName)) Presets.Add(new PresetCard(p));
        PresetSummary = $"{Presets.Count} of {AppServices.Presets.All.Count} presets";
        _ = LoadPresetImagesAsync(Presets.ToList());
    }

    static async Task LoadPresetImagesAsync(List<PresetCard> cards)
    {
        if (!AppServices.Prefs.Current.AllowOnlinePreviews) return;
        foreach (var c in cards.Where(c => c.Preset.PreviewUrl is not null))
            c.ImagePath = await PreviewImages.GetAsync(c.Preset.PreviewUrl);
    }

    [RelayCommand] async Task TryOn() { if (await DocAsync() is { } d) await ThemeActions.TryOnDesktopAsync(d); }
    [RelayCommand] async Task Apply() { if (await DocAsync() is { } d) await ThemeActions.ApplyAsync(d); }
    [RelayCommand] void Edit() { if (Selected is { } s) App.Window.Navigate("editor", s.Summary.Id); }

    [RelayCommand]
    async Task ToggleFavorite(ThemeCard? card)
    {
        card ??= Selected;
        if (card is null) return;
        await Ui.RunAsync("Favorite", async () =>
        {
            await AppServices.Library.SetFavoriteAsync(card.Summary.Id, !card.IsFavorite);
            card.IsFavorite = !card.IsFavorite;
        });
    }

    [RelayCommand]
    async Task Duplicate()
    {
        if (Selected is not { } s) return;
        var name = await Ui.PromptAsync("Duplicate theme", "Name", s.Name + " copy");
        if (name is null) return;
        await Ui.RunAsync("Duplicate", async () =>
        {
            var copy = await AppServices.Library.DuplicateAsync(s.Summary.Id, name);
            AppServices.Activity.Add("library", $"Duplicated {s.Name} as {name}");
            await LoadAsync(copy.Id);
        });
    }

    [RelayCommand]
    async Task Export()
    {
        if (Selected is not { } s) return;
        var path = await Ui.PickSaveAsync(s.Name, "Themify theme", ".themify");
        if (path is null) return;
        await Ui.RunAsync("Export", async () =>
        {
            await AppServices.Library.ExportAsync(s.Summary.Id, path);
            AppServices.Activity.Add("library", $"Exported {s.Name}");
        });
    }

    [RelayCommand]
    async Task Import()
    {
        var path = await Ui.PickOpenAsync(".themify");
        if (path is null) return;
        await Ui.RunAsync("Import", async () =>
        {
            var doc = await AppServices.Library.ImportAsync(path);
            AppServices.Activity.Add("library", $"Imported {doc.Name}");
            await LoadAsync(doc.Id);
        });
    }

    [RelayCommand]
    async Task Delete()
    {
        if (Selected is not { } s) return;
        if (s.Summary.IsBuiltIn) { await Ui.ShowAsync("Built-in theme", "Built-in themes can't be deleted. Duplicate it to make your own copy."); return; }
        if (!await Ui.ConfirmAsync($"Delete “{s.Name}”?", "The theme and its history are removed from your library. This can't be undone.", "Delete", destructive: true)) return;
        await Ui.RunAsync("Delete", async () =>
        {
            await AppServices.Library.DeleteAsync(s.Summary.Id);
            AppServices.Activity.Add("library", $"Deleted {s.Name}");
            Selected = null;
            await LoadAsync();
        });
    }

    [RelayCommand]
    async Task NewTheme()
    {
        var name = await Ui.PromptAsync("New theme", "Name", "My theme");
        if (name is null) return;
        await Ui.RunAsync("Create theme", async () =>
        {
            var doc = new ThemeDocument { Name = name, Author = Environment.UserName };
            await AppServices.Library.SaveAsync(doc);
            App.Window.Navigate("editor", doc.Id);
        });
    }

    async Task<ThemeDocument?> DocAsync() => Selected is { } s ? Selected.Doc ?? await AppServices.Library.GetAsync(s.Summary.Id) : null;
}
