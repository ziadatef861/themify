using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Themify.Desktop.Productivity.Common;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using DragEventArgs = Microsoft.UI.Xaml.DragEventArgs;

namespace Themify.Desktop.Shelf;

/// <summary>Edge-docked shelf: a thin strip that expands on hover or when something is dragged over it.</summary>
internal sealed class ShelfWindow : ThemedWindow
{
    private const double StripDip = 10, WidthDip = 340, HeightDip = 520;
    private readonly ShelfStore _store;
    private readonly Func<bool> _copyIntoStorage;
    private readonly bool _leftEdge;
    private readonly Grid _root, _panel;
    private readonly Border _strip;
    private readonly ComboBox _collections;
    private readonly ListView _list;
    private readonly TextBlock _empty, _status;
    private readonly ToggleButton _pin;
    private readonly DispatcherQueueTimer _collapseTimer;
    private readonly Dictionary<long, IStorageItem> _storageCache = new();
    private readonly Border _sharePanel;
    private LanShare? _share;
    private DispatcherQueueTimer? _shareTick;
    private bool _expanded, _busy;
    private long _cid;

    public ShelfWindow(ShelfStore store, Palette p, bool leftEdge, Func<bool> copyIntoStorage) : base("Themify Shelf", p, StripDip, HeightDip, topmost: true)
    {
        _store = store;
        _leftEdge = leftEdge;
        _copyIntoStorage = copyIntoStorage;
        _cid = store.EnsureDefault().Id;

        _root = MakeRoot();
        _root.AllowDrop = true;
        _root.DragEnter += (_, _) => Expand();
        _root.DragOver += (_, e) => { e.AcceptedOperation = DataPackageOperation.Copy; e.DragUIOverride.Caption = "Add to shelf"; };
        _root.Drop += OnDrop;
        _root.PointerEntered += (_, _) => { _collapseTimer!.Stop(); Expand(); };
        _root.PointerExited += (_, _) => _collapseTimer!.Start();

        _strip = new Border { Background = Ui.B(P.Accent), Width = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 24, 0, 24), HorizontalAlignment = HorizontalAlignment.Center };
        _root.Children.Add(_strip);

        _panel = new Grid { Padding = new Thickness(14), RowSpacing = 10, Visibility = Visibility.Collapsed };
        _panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(_panel);

        _pin = new ToggleButton { Content = Ui.Icon("", 13, P.Text), Padding = new Thickness(8), CornerRadius = new CornerRadius(8) };
        _pin.Named("Keep shelf open");
        ToolTipService.SetToolTip(_pin, "Keep shelf open");
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(Ui.Row(8, Ui.Icon("", 16, P.Accent), Ui.Txt("Shelf", 16, P.Text, bold: true)));
        var tools = Ui.Row(0,
            Ui.IconButton("", "New collection", P, NewCollection, 13),
            Ui.IconButton("", "Rename collection", P, RenameCollection, 13),
            Ui.IconButton("", "Clear collection", P, ClearCollection, 13),
            _pin,
            Ui.IconButton("", "Collapse shelf", P, () => { _pin.IsChecked = false; Collapse(); }, 13));
        Grid.SetColumn(tools, 1);
        header.Children.Add(tools);
        _panel.Children.Add(header);

        _collections = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(10) };
        _collections.Named("Collection");
        _collections.SelectionChanged += (_, _) => { if (_collections.SelectedItem is ComboBoxItem { Tag: long id } && id != _cid) { _cid = id; LoadItems(); } };
        Grid.SetRow(_collections, 1);
        _panel.Children.Add(_collections);

        _list = new ListView { SelectionMode = ListViewSelectionMode.Extended, CanDragItems = true, AllowDrop = false };
        _list.Named("Shelf items");
        _list.DragItemsStarting += OnDragOut;
        _list.DoubleTapped += (_, _) => Open();
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) Open();
            else if (e.Key == Windows.System.VirtualKey.Delete) RemoveSelected();
            else return;
            e.Handled = true;
        };
        _empty = Ui.Txt("Drop files, folders, text or images here.\nDrag them out to any app.", 13, P.Sub, wrap: true);
        _empty.TextAlignment = TextAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center;
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        var listHost = new Grid();
        listHost.Children.Add(Ui.Card(_empty, P, 24));
        listHost.Children.Add(_list);
        _sharePanel = new Border { Background = Ui.B(P.Bg), Visibility = Visibility.Collapsed };
        listHost.Children.Add(_sharePanel);
        Grid.SetRow(listHost, 2);
        _panel.Children.Add(listHost);

        var actions = Ui.Row(0,
            Ui.IconButton("", "Open", P, Open),
            Ui.IconButton("", "Show in Explorer", P, Reveal),
            Ui.IconButton("", "Copy to folder", P, () => _ = ExportAsync(false)),
            Ui.IconButton("", "Move to folder", P, () => _ = ExportAsync(true)),
            Ui.IconButton("", "Remove from shelf", P, RemoveSelected));
        Grid.SetRow(actions, 3);
        _panel.Children.Add(actions);
        _status = Ui.Txt("", 11, P.Sub, wrap: true);
        Grid.SetRow(_status, 4);
        _panel.Children.Add(_status);

        Content = _root;
        _collapseTimer = DispatcherQueue.CreateTimer();
        _collapseTimer.Interval = TimeSpan.FromMilliseconds(700);
        _collapseTimer.IsRepeating = false;
        _collapseTimer.Tick += (_, _) => { if (_pin.IsChecked != true && !_busy) Collapse(); };
        Presenter.PreferredMinimumWidth = 1;
        LoadCollections();
        Place(StripDip);
        ShowAt(activate: false);
    }

    private void Place(double widthDip)
    {
        var mi = Native.MonitorAt(new Native.POINT());
        var wa = mi.rcWork;
        int w = (int)(widthDip * Scale), h = (int)(HeightDip * Scale);
        int x = _leftEdge ? wa.Left : wa.Right - w, y = wa.Top + (wa.Bottom - wa.Top - h) / 2;
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }

    public void Expand()
    {
        if (_expanded) return;
        _expanded = true;
        _strip.Visibility = Visibility.Collapsed;
        _panel.Visibility = Visibility.Visible;
        Place(WidthDip);
    }

    public void Collapse()
    {
        if (!_expanded) return;
        _expanded = false;
        _panel.Visibility = Visibility.Collapsed;
        _strip.Visibility = Visibility.Visible;
        Place(StripDip);
    }

    protected override void OnEscape() { _pin.IsChecked = false; Collapse(); }

    public void ExpandPinned() { _pin.IsChecked = true; Expand(); Activate(); _list.Focus(FocusState.Programmatic); }

    private void LoadCollections()
    {
        _collections.Items.Clear();
        foreach (var c in _store.Collections()) _collections.Items.Add(new ComboBoxItem { Content = c.Name, Tag = c.Id });
        _collections.SelectedItem = _collections.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (long)i.Tag == _cid) ?? _collections.Items.FirstOrDefault();
        LoadItems();
    }

    private void LoadItems()
    {
        _list.Items.Clear();
        foreach (var item in _store.Items(_cid)) _list.Items.Add(Row(item));
        _empty.Visibility = _list.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement Row(ShelfItem item)
    {
        var g = new Grid { ColumnSpacing = 10, Padding = new Thickness(2, 6, 2, 6), Tag = item };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        UIElement thumb = item.Kind != ShelfKind.Text && item.Exists && ShellThumbnails.Get(item.Path!, (int)(64 * Scale)) is { } bmp
            ? new Image { Source = bmp, Width = 40, Height = 40, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform }
            : Ui.Icon(item.Kind == ShelfKind.Text ? "" : "", 18, item.Exists ? P.Accent : P.Sub);
        g.Children.Add(new Border { Child = thumb, Width = 40, Height = 40, CornerRadius = new CornerRadius(8), Background = Ui.B(P.CardAlt) });
        var sub = item.Kind == ShelfKind.Text ? "Text" : !item.Exists ? "Missing: " + item.Path : (item.Stored ? "In shelf storage" : Path.GetDirectoryName(item.Path) ?? "");
        var body = Ui.Col(2, Ui.Txt(item.DisplayName, 13, P.Text), Ui.Txt(sub, 11, P.Sub));
        Grid.SetColumn(body, 1);
        g.Children.Add(body);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(g, $"{item.Kind}: {item.DisplayName}");
        if (item.Kind != ShelfKind.Text && item.Exists && !_storageCache.ContainsKey(item.Id)) _ = CacheStorageItemAsync(item);
        return g;
    }

    // Drag-out is synchronous, so StorageItems are resolved ahead of time.
    private async Task CacheStorageItemAsync(ShelfItem item)
    {
        try
        {
            _storageCache[item.Id] = Directory.Exists(item.Path)
                ? await StorageFolder.GetFolderFromPathAsync(item.Path)
                : await StorageFile.GetFileFromPathAsync(item.Path);
        }
        catch { /* access denied: item can still be opened/revealed */ }
    }

    private IEnumerable<ShelfItem> Selected() => _list.SelectedItems.Cast<FrameworkElement>().Select(f => (ShelfItem)f.Tag);

    private void OnDragOut(object sender, DragItemsStartingEventArgs e)
    {
        var items = e.Items.Cast<FrameworkElement>().Select(f => (ShelfItem)f.Tag).ToList();
        var storage = items.Select(i => _storageCache.GetValueOrDefault(i.Id)).Where(s => s is not null).ToList();
        if (storage.Count > 0) e.Data.SetStorageItems(storage!);
        var text = string.Join(Environment.NewLine, items.Where(i => i.Kind == ShelfKind.Text).Select(i => i.Text));
        if (text.Length > 0) e.Data.SetText(text);
        if (storage.Count == 0 && text.Length == 0) e.Cancel = true;
        e.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var def = e.GetDeferral();
        _busy = true;
        var errors = new List<string>();
        try
        {
            var v = e.DataView;
            if (v.Contains(StandardDataFormats.StorageItems))
            {
                foreach (var s in await v.GetStorageItemsAsync())
                {
                    if (string.IsNullOrEmpty(s.Path)) { errors.Add($"{s.Name}: virtual items can't be shelved"); continue; }
                    try { _store.AddPath(_cid, s.Path, _copyIntoStorage()); } catch (Exception ex) { errors.Add($"{s.Name}: {ex.Message}"); }
                }
            }
            else if (v.Contains(StandardDataFormats.Bitmap))
            {
                var r = await v.GetBitmapAsync();
                using var src = await r.OpenReadAsync();
                _store.AddImage(_cid, await ToPngAsync(src));
            }
            else if (v.Contains(StandardDataFormats.Text)) _store.AddText(_cid, await v.GetTextAsync());
            else if (v.Contains(StandardDataFormats.WebLink)) _store.AddText(_cid, (await v.GetWebLinkAsync()).ToString());
        }
        catch (Exception ex) { errors.Add(ex.Message); }
        finally { def.Complete(); _busy = false; }
        _status.Text = errors.Count > 0 ? string.Join("\n", errors.Take(3)) : "";
        LoadItems();
    }

    private static async Task<byte[]> ToPngAsync(IRandomAccessStream src)
    {
        var dec = await BitmapDecoder.CreateAsync(src);
        using var sb = await dec.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        using var ms = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
        enc.SetSoftwareBitmap(sb);
        await enc.FlushAsync();
        var bytes = new byte[ms.Size];
        using var reader = new DataReader(ms.GetInputStreamAt(0));
        await reader.LoadAsync((uint)ms.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private void Open()
    {
        foreach (var i in Selected())
        {
            if (i.Kind == ShelfKind.Text) { var dp = new DataPackage(); dp.SetText(i.Text ?? ""); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp); _status.Text = "Text copied to clipboard."; }
            else if (i.Exists) Process.Start(new ProcessStartInfo(i.Path!) { UseShellExecute = true });
            else _status.Text = $"{i.DisplayName} no longer exists.";
        }
    }

    private void Reveal()
    {
        foreach (var i in Selected().Where(i => i.Exists && i.Path is not null).Take(5))
            Process.Start("explorer.exe", $"/select,\"{i.Path}\"");
    }

    private async Task ExportAsync(bool move)
    {
        var items = Selected().Where(i => i.Kind != ShelfKind.Text && i.Exists).ToList();
        if (items.Count == 0) { _status.Text = "Select files or folders first."; return; }
        _busy = true;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            var errors = _store.Export(items, folder.Path, move);
            _status.Text = errors.Count == 0 ? $"{(move ? "Moved" : "Copied")} {items.Count} item(s) to {folder.Name}." : string.Join("\n", errors.Take(3));
            LoadItems();
        }
        finally { _busy = false; }
    }

    // ---- LAN share (opt-in per share, off until the user presses Start) ----
    private void ShowSharePanel()
    {
        if (_share is not null) { _sharePanel.Visibility = Visibility.Visible; return; }
        var receive = new CheckBox { Content = "Also receive files from the phone (into a new collection)", Foreground = Ui.B(P.Text) };
        var start = Ui.Action("Start sharing", P, () => StartShare(receive.IsChecked == true), primary: true);
        var cancel = Ui.Action("Cancel", P, () => _sharePanel.Visibility = Visibility.Collapsed);
        _sharePanel.Child = Ui.Card(Ui.Col(12,
            Ui.Txt("Send to phone", 15, P.Text, bold: true),
            Ui.Txt("Shares this collection read-only on your private Wi-Fi/Ethernet network for 10 minutes. Anyone on the same network with the link can download. Windows may ask to allow network access.", 12, P.Sub, wrap: true),
            receive, Ui.Row(8, start, cancel)), P, 16);
        _sharePanel.Visibility = Visibility.Visible;
        _busy = true;
    }

    private void StartShare(bool receive)
    {
        var files = _store.Items(_cid).Where(i => i.Kind != ShelfKind.Text && i.Exists)
            .Select(i => new SharedFile(i.DisplayName, i.Path!, i.Kind == ShelfKind.Folder)).ToList();
        long? inbox = null;
        try
        {
            string? dir = null;
            if (receive)
            {
                inbox = _store.CreateCollection($"From phone {DateTime.Now:MMM d HH:mm}");
                dir = _store.CollectionFolder(inbox.Value);
            }
            var dq = DispatcherQueue;
            _share = new LanShare(files, dir, p => dq.TryEnqueue(() => { _store.AddStoredFile(inbox!.Value, p); if (_cid == inbox) LoadItems(); _status.Text = "Received " + Path.GetFileName(p); }));
            _share.Stopped += () => dq.TryEnqueue(EndShare);
        }
        catch (Exception ex)
        {
            if (inbox is { } id && _store.Items(id).Count == 0) _store.DeleteCollection(id);
            _status.Text = "Sharing failed: " + ex.Message;
            _sharePanel.Visibility = Visibility.Collapsed;
            _busy = false;
            return;
        }
        var countdown = Ui.Txt("", 12, P.Sub);
        var url = new TextBox { Text = _share.Url, IsReadOnly = true, FontSize = 12 };
        url.Named("Share link");
        var stop = Ui.Action("Stop sharing", P, () => _share?.Stop(), primary: true);
        stop.HorizontalAlignment = HorizontalAlignment.Stretch;
        stop.Padding = new Thickness(14, 12, 14, 12);
        var qr = new Image { Source = QrBitmap(QrCode.Encode(_share.Url)), Width = 200, Height = 200, HorizontalAlignment = HorizontalAlignment.Center };
        qr.Named("QR code for the share link");
        _sharePanel.Child = Ui.Card(Ui.Col(10,
            Ui.Txt($"Sharing {files.Count} item(s)" + (receive ? " · receiving" : ""), 14, P.Text, bold: true),
            qr, url, countdown, stop), P, 14);
        _shareTick = DispatcherQueue.CreateTimer();
        _shareTick.Interval = TimeSpan.FromSeconds(1);
        void Tick() { var left = _share!.ExpiresUtc - DateTime.UtcNow; countdown.Text = $"Stops automatically in {Math.Max(0, (int)left.TotalMinutes)}:{Math.Max(0, left.Seconds):00}"; }
        _shareTick.Tick += (_, _) => { if (_share is not null) Tick(); };
        Tick();
        _shareTick.Start();
        _pin.IsChecked = true;
    }

    private void EndShare()
    {
        _shareTick?.Stop(); _shareTick = null;
        _share = null;
        _sharePanel.Visibility = Visibility.Collapsed;
        _busy = false;
        _status.Text = "Sharing stopped.";
        LoadCollections();
    }

    public void StopShare() => _share?.Stop();

    private static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap QrBitmap(bool[,] m)
    {
        int n = m.GetLength(0), quiet = 4, scale = 6, size = (n + quiet * 2) * scale;
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int mx = x / scale - quiet, my = y / scale - quiet;
                byte v = mx >= 0 && my >= 0 && mx < n && my < n && m[my, mx] ? (byte)0 : (byte)255;
                int i = (y * size + x) * 4;
                px[i] = px[i + 1] = px[i + 2] = v; px[i + 3] = 255;
            }
        var wb = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(size, size);
        using (var st = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(wb.PixelBuffer)) st.Write(px, 0, px.Length);
        wb.Invalidate();
        return wb;
    }

    private void RemoveSelected()
    {
        foreach (var i in Selected().ToList()) _store.Remove(i);
        LoadItems();
    }

    private void NewCollection()
    {
        _cid = _store.CreateCollection($"Collection {_store.Collections().Count + 1}");
        LoadCollections();
        RenameCollection();
    }

    private void RenameCollection()
    {
        var box = new TextBox { Text = _store.Get(_cid).Name, Width = 220 };
        box.Named("Collection name");
        var fly = new Flyout { Content = box };
        _busy = true;
        fly.Closed += (_, _) => _busy = false;
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { _store.Rename(_cid, box.Text); fly.Hide(); LoadCollections(); } };
        fly.ShowAt(_collections);
        box.SelectAll();
        box.Focus(FocusState.Programmatic);
    }

    private void ClearCollection()
    {
        var yes = new Button { Content = "Clear" };
        var del = new Button { Content = "Delete collection", IsEnabled = _store.Collections().Count > 1 };
        var fly = new Flyout { Content = Ui.Col(8, Ui.Txt("Remove all items? Copies in shelf storage are deleted; originals are kept.", 12, P.Text, wrap: true), Ui.Row(8, yes, del)) };
        _busy = true;
        fly.Closed += (_, _) => _busy = false;
        yes.Click += (_, _) => { _store.Clear(_cid); fly.Hide(); LoadItems(); };
        del.Click += (_, _) => { _store.DeleteCollection(_cid); _cid = _store.EnsureDefault().Id; fly.Hide(); LoadCollections(); };
        fly.ShowAt(_list);
    }
}
