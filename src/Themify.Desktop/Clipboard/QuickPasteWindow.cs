using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Themify.Desktop.Productivity.Common;
using Windows.Graphics;
using Windows.System;

namespace Themify.Desktop.ClipboardHistory; // not ".Clipboard": would shadow the WinRT Clipboard type in Themify.Desktop.*

internal sealed class QuickPasteWindow : ThemedWindow
{
    private readonly ClipboardUtility _owner;
    private readonly TextBox _search;
    private readonly ComboBox _filter;
    private readonly ListView _list;
    private readonly TextBlock _status;
    private readonly ToggleButton _pause;
    private IntPtr _target;
    private readonly Dictionary<long, List<Windows.Storage.IStorageItem>> _storage = new();

    public QuickPasteWindow(ClipboardUtility owner) : base("Clipboard history", owner.Palette, 440, 560, topmost: true)
    {
        _owner = owner;
        var root = MakeRoot();
        root.Padding = new Thickness(14);
        root.RowSpacing = 10;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = MakeDragHandle(Ui.Row(8, Ui.Icon("", 16, P.Accent), Ui.Txt("Clipboard", 16, P.Text, bold: true)));
        _pause = new ToggleButton { Content = Ui.Icon("", 14, P.Text), Padding = new Thickness(8), IsChecked = owner.Paused, CornerRadius = new CornerRadius(8) };
        _pause.Named("Pause capture");
        ToolTipService.SetToolTip(_pause, "Pause capture");
        _pause.Click += (_, _) => { _owner.Paused = _pause.IsChecked == true; UpdateStatus(); };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(title);
        var tools = Ui.Row(2, _pause,
            Ui.IconButton("", "Clear history (keeps pinned)", P, ConfirmClear),
            Ui.IconButton("", "Close", P, Hide));
        Grid.SetColumn(tools, 1);
        header.Children.Add(tools);
        root.Children.Add(header);

        _search = new TextBox { PlaceholderText = "Search history", CornerRadius = new CornerRadius(10) };
        _search.Named("Search clipboard history");
        _search.TextChanged += (_, _) => Refresh();
        _search.KeyDown += OnSearchKey;
        _filter = new ComboBox { MinWidth = 120, CornerRadius = new CornerRadius(10) };
        _filter.Named("Filter");
        _filter.SelectionChanged += (_, _) => Refresh();
        var bar = new Grid { ColumnSpacing = 8 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(_search);
        Grid.SetColumn(_filter, 1);
        bar.Children.Add(_filter);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        _list = new ListView { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, CanDragItems = true };
        _list.DragItemsStarting += OnDragOut;
        _list.Named("Clipboard items");
        _list.ItemClick += (_, e) => _ = PasteAsync(((FrameworkElement)e.ClickedItem).Tag as ClipItem);
        _list.KeyDown += OnListKey;
        Grid.SetRow(_list, 2);
        root.Children.Add(_list);

        _status = Ui.Txt("", 12, P.Sub);
        Grid.SetRow(_status, 3);
        root.Children.Add(_status);

        Content = root;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated && IsShown) Hide(); };
    }

    public void Open(IntPtr target)
    {
        _target = target;
        var wa = WorkAreaAtCursor();
        Native.GetCursorPos(out var c);
        int w = (int)(440 * Scale), h = (int)(560 * Scale);
        var pos = new PointInt32(Math.Clamp(c.X - w / 2, wa.Left, wa.Right - w), Math.Clamp(c.Y - 40, wa.Top, wa.Bottom - h));
        _search.Text = "";
        LoadFilters();
        Refresh();
        ShowAt(pos);
        _search.Focus(FocusState.Programmatic);
    }

    private void LoadFilters()
    {
        var keep = (_filter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        _filter.Items.Clear();
        void Add(string label, string tag) => _filter.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        Add("All", "all"); Add("Pinned", "pinned"); Add("Text", "Text"); Add("Links", "Link"); Add("Images", "Image"); Add("Files", "Files");
        foreach (var c in _owner.Store?.Categories() ?? new()) Add("# " + c, "cat:" + c);
        _filter.SelectedItem = _filter.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == keep) ?? _filter.Items[0];
    }

    public void Refresh()
    {
        if (_owner.Store is null) return;
        var filter = (_filter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        _list.Items.Clear();
        foreach (var item in _owner.Store.Search(_search.Text, filter)) _list.Items.Add(Row(item));
        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        _status.Text = _owner.Paused ? "Capture paused" :
            _owner.LastSkip is { } s ? "Last copy not saved: " + s :
            $"{_list.Items.Count} items · Enter paste · Del remove · Ctrl+P pin";
    }

    private FrameworkElement Row(ClipItem item)
    {
        var g = new Grid { ColumnSpacing = 10, Padding = new Thickness(4, 6, 4, 6), Tag = item };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        UIElement lead = item.Kind == ClipKind.Image && item.FilePath is { } f && File.Exists(f)
            ? new Image { Source = new BitmapImage(new Uri(f)) { DecodePixelWidth = 80 }, Width = 40, Height = 40, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill }
            : Ui.Icon(item.Kind switch { ClipKind.Link => "", ClipKind.Files => "", ClipKind.Image => "", _ => "" }, 18, P.Accent);
        g.Children.Add(new Border { Child = lead, Width = 40, Height = 40, CornerRadius = new CornerRadius(8), Background = Ui.B(P.CardAlt) });

        var preview = item.Kind switch
        {
            ClipKind.Files => string.Join(", ", item.Paths.Select(Path.GetFileName)),
            ClipKind.Image => "Image",
            _ => (item.Text ?? "").Trim().Replace("\r", "").Replace('\t', ' '),
        };
        if (preview.Length > 300) preview = preview[..300];
        var meta = $"{item.SourceApp ?? "unknown app"} · {Ago(item.LastUsedUtc)}" + (item.Category is { } c ? $" · #{c}" : "");
        var body = Ui.Col(2, new TextBlock { Text = preview, MaxLines = 2, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ui.B(P.Text), FontSize = 13 },
            Ui.Txt(meta, 11, P.Sub));
        Grid.SetColumn(body, 1);
        g.Children.Add(body);

        var actions = Ui.Row(0,
            Ui.IconButton(item.Pinned ? "" : "", item.Pinned ? "Unpin" : "Pin", P, () => { _owner.Store?.SetPinned(item.Id, !item.Pinned); Refresh(); }, 12),
            Ui.IconButton("", "Delete item", P, () => { _owner.Store?.Delete(item.Id); Refresh(); }, 12));
        Grid.SetColumn(actions, 2);
        g.Children.Add(actions);

        var menu = new MenuFlyout();
        void Mi(string text, Action a) { var m = new MenuFlyoutItem { Text = text }; m.Click += (_, _) => a(); menu.Items.Add(m); }
        Mi("Paste", () => _ = PasteAsync(item));
        Mi("Copy without pasting", () => _ = PasteAsync(item, paste: false));
        Mi(item.Pinned ? "Unpin" : "Pin as snippet", () => { _owner.Store?.SetPinned(item.Id, !item.Pinned); Refresh(); });
        Mi("Set category…", () => AskCategory(item, g));
        Mi("Delete", () => { _owner.Store?.Delete(item.Id); Refresh(); });
        g.ContextFlyout = menu;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(g, $"{item.Kind}: {preview}");
        if (item.Kind is ClipKind.Files or ClipKind.Image && !_storage.ContainsKey(item.Id)) _ = CacheStorageAsync(item);
        return g;
    }

    // Drag start is synchronous, so file/image StorageItems are resolved when the row is built.
    private async Task CacheStorageAsync(ClipItem item)
    {
        var list = new List<Windows.Storage.IStorageItem>();
        foreach (var p in item.Kind == ClipKind.Image ? new[] { item.FilePath! } : item.Paths.ToArray())
        {
            try
            {
                if (File.Exists(p)) list.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(p));
                else if (Directory.Exists(p)) list.Add(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(p));
            }
            catch { /* inaccessible: not draggable */ }
        }
        _storage[item.Id] = list;
    }

    private void OnDragOut(object sender, DragItemsStartingEventArgs e)
    {
        if ((e.Items.FirstOrDefault() as FrameworkElement)?.Tag is not ClipItem item) { e.Cancel = true; return; }
        if (item.Kind is ClipKind.Text or ClipKind.Link) e.Data.SetText(item.Text ?? "");
        else if (_storage.TryGetValue(item.Id, out var s) && s.Count > 0)
        {
            e.Data.SetStorageItems(s);
            if (item.Kind == ClipKind.Image && s[0] is Windows.Storage.StorageFile f)
                e.Data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(f));
        }
        else { e.Cancel = true; return; }
        e.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
    }

    private void AskCategory(ClipItem item, FrameworkElement anchor)
    {
        var box = new TextBox { Text = item.Category ?? "", PlaceholderText = "Category (empty to clear)", Width = 220 };
        box.Named("Category name");
        var fly = new Flyout { Content = box };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            _owner.Store?.SetCategory(item.Id, box.Text);
            fly.Hide();
            LoadFilters();
            Refresh();
        };
        fly.ShowAt(anchor);
        box.Focus(FocusState.Programmatic);
    }

    private async Task PasteAsync(ClipItem? item, bool paste = true)
    {
        if (item is null) return;
        var target = paste ? _target : IntPtr.Zero;
        Hide();
        var err = await _owner.PasteAsync(item, target);
        if (err is not null) { ShowAt(); _status.Text = err; }
    }

    private void OnSearchKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down && _list.Items.Count > 0) { _list.Focus(FocusState.Keyboard); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter) { _ = PasteAsync((_list.SelectedItem as FrameworkElement)?.Tag as ClipItem); e.Handled = true; }
    }

    private void OnListKey(object sender, KeyRoutedEventArgs e)
    {
        if ((_list.SelectedItem as FrameworkElement)?.Tag is not ClipItem item) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Enter) _ = PasteAsync(item);
        else if (e.Key == VirtualKey.Delete) { _owner.Store?.Delete(item.Id); Refresh(); }
        else if (ctrl && e.Key == VirtualKey.P) { _owner.Store?.SetPinned(item.Id, !item.Pinned); Refresh(); }
        else return;
        e.Handled = true;
    }

    private void ConfirmClear()
    {
        var yes = new Button { Content = "Clear unpinned items" };
        var fly = new Flyout { Content = Ui.Col(8, Ui.Txt("Remove all unpinned history?", 13, P.Text), yes) };
        yes.Click += (_, _) => { _owner.Store?.ClearAll(includePinned: false); fly.Hide(); Refresh(); };
        fly.ShowAt(_list);
    }

    internal static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        return d.TotalMinutes < 1 ? "just now" : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} min ago" :
            d.TotalDays < 1 ? $"{(int)d.TotalHours} h ago" : utc.ToLocalTime().ToString("MMM d");
    }
}
