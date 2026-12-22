using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;
using Windows.System;

namespace Themify.Desktop.Launcher;

/// <summary>Keyboard-first launcher: type to search apps/files, arrows to move, Enter to open, Ctrl+P pin, Tab list/grid, Esc close.</summary>
internal sealed class LauncherWindow : UtilityWindow
{
    static readonly (string Id, string Name, string Glyph, bool Confirm)[] Power =
    [
        ("power:lock", "Lock", "", false), ("power:sleep", "Sleep", "", false),
        ("power:signout", "Sign out", "", true), ("power:restart", "Restart", "", true), ("power:shutdown", "Shut down", "", true),
    ];

    readonly LauncherUtility _u;
    readonly TextBox _search = new() { PlaceholderText = "Search apps, files and folders", FontSize = 20, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Padding = new Thickness(4, 8, 4, 8) };
    readonly StackPanel _results = new() { Spacing = 2 };
    readonly ScrollViewer _scroll;
    readonly Grid _root;
    readonly TextBlock _hint = new() { FontSize = 12, Opacity = 0.6 };
    List<LaunchEntry> _index = [];
    DateTime _indexedAt;
    readonly List<(LaunchEntry E, Border B)> _flat = [];
    int _sel;
    string? _confirm;
    CancellationTokenSource? _fileCts;
    bool _visible;

    bool Grid => (string?)DesktopServices.Get(_u.Id, _u.Settings, "layout") == "grid";
    bool Animate => _u.Settings.Config.GetValueOrDefault("animations") is not System.Text.Json.Nodes.JsonValue v || !v.TryGetValue<bool>(out var b) || b;

    public LauncherWindow(LauncherUtility u) : base("Themify Launcher", WindowLayer.Topmost)
    {
        _u = u;
        Acrylic = true;
        foreach (var k in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver" }) _search.Resources[k] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _search.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _search.TextChanged += (_, _) => { _confirm = null; Render(); };
        _search.PreviewKeyDown += OnKey;
        _scroll = new ScrollViewer { Content = _results, Padding = new Thickness(0, 0, 8, 0) };
        _root = new Grid
        {
            Padding = new Thickness(16), RowSpacing = 8,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) }, new() { Height = GridLength.Auto } },
            RenderTransform = new TranslateTransform(),
        };
        _root.Children.Add(new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) } }, Children = { new FontIcon { Glyph = "", FontSize = 18, Opacity = 0.7 } } }.With(g => { Microsoft.UI.Xaml.Controls.Grid.SetColumn(_search, 1); g.Children.Add(_search); }));
        var sep = new Border { Height = 1, Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"] };
        Microsoft.UI.Xaml.Controls.Grid.SetRow(sep, 1); _root.Children.Add(sep);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(_scroll, 2); _root.Children.Add(_scroll);
        Microsoft.UI.Xaml.Controls.Grid.SetRow(_hint, 3); _root.Children.Add(_hint);
        Content = _root;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated && _visible) Hide(); };
    }

    public void ApplySettings() { if (_visible) Render(); }

    public void Toggle() { if (_visible) Hide(); else Show(); }

    void Show()
    {
        Native.GetCursorPos(out var c);
        var mon = Native.Monitors().FirstOrDefault(m => m.Bounds.Contains(c.X, c.Y)) ?? Native.Monitors().First();
        int w = PlacementMath.Scale(680, mon.Dpi), h = PlacementMath.Scale(520, mon.Dpi);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(mon.Work.Left + (mon.Work.Width - w) / 2, mon.Work.Top + mon.Work.Height / 5, w, h));
        _visible = true;
        _search.Text = "";
        AppWindow.Show(true);
        Activate();
        Native.SetForegroundWindow(Hwnd);
        _search.Focus(FocusState.Programmatic);
        if (_index.Count == 0 || DateTime.UtcNow - _indexedAt > TimeSpan.FromMinutes(5)) _ = Reindex();
        Render();
        if (Animate) Animate_(0, 1, 14, 0, null);
        else { _root.Opacity = 1; ((TranslateTransform)_root.RenderTransform).Y = 0; }
    }

    void Hide()
    {
        _visible = false;
        _fileCts?.Cancel();
        if (Animate) Animate_(1, 0, 0, 8, () => { if (!_visible) AppWindow.Hide(); });
        else AppWindow.Hide();
    }

    // compositor-driven storyboard: runs at the display's refresh rate and stops when done
    void Animate_(double o0, double o1, double y0, double y1, Action? done)
    {
        var sb = new Storyboard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation { From = o0, To = o1, Duration = TimeSpan.FromMilliseconds(150), EasingFunction = ease };
        Storyboard.SetTarget(fade, _root); Storyboard.SetTargetProperty(fade, "Opacity");
        var slide = new DoubleAnimation { From = y0, To = y1, Duration = TimeSpan.FromMilliseconds(150), EasingFunction = ease };
        Storyboard.SetTarget(slide, _root.RenderTransform); Storyboard.SetTargetProperty(slide, "Y");
        sb.Children.Add(fade); sb.Children.Add(slide);
        if (done is not null) sb.Completed += (_, _) => done();
        sb.Begin();
    }

    async Task Reindex()
    {
        _index = await Task.Run(AppIndex.Build);
        _indexedAt = DateTime.UtcNow;
        if (_visible) Render();
    }

    LaunchEntry? Resolve(string id) =>
        _index.FirstOrDefault(e => e.Id == id)
        ?? (Directory.Exists(id) ? new LaunchEntry(id, Path.GetFileName(id.TrimEnd('\\')) is { Length: > 0 } n ? n : id, EntryKind.Folder, id)
        : File.Exists(id) ? new LaunchEntry(id, Path.GetFileNameWithoutExtension(id), EntryKind.File, Path.GetDirectoryName(id) ?? "") : null);

    IEnumerable<LaunchEntry> Folders()
    {
        var cfg = _u.List("folders");
        IEnumerable<string> paths = cfg.Count > 0 ? cfg : new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        return paths.Where(Directory.Exists).Select(p => new LaunchEntry(p, Path.GetFileName(p.TrimEnd('\\')), EntryKind.Folder, p));
    }

    static IEnumerable<LaunchEntry> PowerEntries() => Power.Select(p => new LaunchEntry(p.Id, p.Name, EntryKind.Power, "Power"));

    void Render()
    {
        _results.Children.Clear();
        _flat.Clear();
        var q = _search.Text.Trim();
        var pins = _u.List("pinned").ToHashSet();
        if (q.Length == 0)
        {
            Section("Pinned", _u.List("pinned").Select(Resolve).OfType<LaunchEntry>());
            Section("Recent", _u.Recent(8).Where(id => !pins.Contains(id)).Select(Resolve).OfType<LaunchEntry>());
            foreach (var (name, ids) in _u.Groups()) Section(name, ids.Select(Resolve).OfType<LaunchEntry>(), name);
            Section("Folders", Folders());
            Section("Power", PowerEntries());
            if (_index.Count == 0) _results.Children.Add(new TextBlock { Text = "Indexing apps…", Opacity = 0.6, Margin = new Thickness(8) });
        }
        else
        {
            var apps = Ranker.Rank(_index.Concat(Folders()).Concat(PowerEntries()), q, e => e.Name, e => _u.Usage(e.Id), e => pins.Contains(e.Id)).Take(12).ToList();
            Section("Best matches", apps);
            if (apps.Count == 0) _results.Children.Add(new TextBlock { Text = "No apps match.", Opacity = 0.6, Margin = new Thickness(8) });
            _ = SearchFiles(q);
        }
        _sel = Math.Clamp(_sel, 0, Math.Max(0, _flat.Count - 1));
        if (q.Length > 0) _sel = 0;
        Highlight();
        _hint.Text = $"Enter open · Ctrl+P pin · Tab {(Grid ? "list" : "grid")} view · Esc close" + (_u.HotkeyUsed is { } h ? $" · {h}" : "");
    }

    async Task SearchFiles(string q)
    {
        _fileCts?.Cancel();
        if (_u.Settings.Config.GetValueOrDefault("fileSearch") is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var on) && !on) return;
        var cts = _fileCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(200, cts.Token);
            var files = await FileSearch.SearchAsync(q, 10, cts.Token);
            if (cts.IsCancellationRequested || _search.Text.Trim() != q) return;
            Section("Files", files);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is System.Data.OleDb.OleDbException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (!cts.IsCancellationRequested) _results.Children.Add(new TextBlock { Text = "File search unavailable: " + e.Message, Opacity = 0.6, Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap });
        }
    }

    void Section(string title, IEnumerable<LaunchEntry> entries, string? group = null)
    {
        var list = entries.DistinctBy(e => e.Id).ToList();
        if (list.Count == 0) return;
        _results.Children.Add(new TextBlock { Text = title, FontSize = 12, Opacity = 0.6, Margin = new Thickness(8, 10, 0, 4) });
        Panel panel = Grid && title != "Power" ? new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 108, ItemHeight = 96 } : new StackPanel { Spacing = 2 };
        foreach (var e in list)
        {
            var b = Tile(e, group);
            _flat.Add((e, b));
            panel.Children.Add(b);
        }
        _results.Children.Add(panel);
    }

    Border Tile(LaunchEntry e, string? group)
    {
        var icon = new Image { Width = 32, Height = 32 };
        UIElement glyph = e.Kind switch
        {
            EntryKind.Power => new FontIcon { Glyph = Power.First(p => p.Id == e.Id).Glyph, FontSize = 22 },
            _ => icon,
        };
        if (e.Kind != EntryKind.Power) _ = LoadIcon(icon, e.Id);
        var name = new TextBlock { Text = e.Id == _confirm ? $"Press Enter again to {e.Name.ToLowerInvariant()}" : e.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14 };
        FrameworkElement body;
        if (Grid && e.Kind != EntryKind.Power)
        {
            name.TextAlignment = TextAlignment.Center; name.FontSize = 12; name.MaxLines = 2; name.TextWrapping = TextWrapping.Wrap;
            body = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Children = { glyph, name } };
            ((FrameworkElement)glyph).HorizontalAlignment = HorizontalAlignment.Center;
        }
        else
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, new TextBlock { Text = e.Subtitle, FontSize = 11, Opacity = 0.55, TextTrimming = TextTrimming.CharacterEllipsis } } };
            body = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { glyph, text } };
        }
        var b = new Border { Child = body, Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), Margin = new Thickness(2) };
        b.Tapped += (_, _) => Launch(e);
        b.PointerEntered += (_, _) => { _sel = _flat.FindIndex(x => x.B == b); Highlight(); };
        b.ContextFlyout = Menu(e, group);
        return b;
    }

    static async Task LoadIcon(Image img, string id) { if (await ShellIcons.GetAsync(id, 32) is { } bmp) img.Source = bmp; }

    MenuFlyout Menu(LaunchEntry e, string? group)
    {
        var m = new MenuFlyout();
        if (e.Kind == EntryKind.Power) return m;
        var pinned = _u.List("pinned").Contains(e.Id);
        m.Items.Add(new MenuFlyoutItem { Text = pinned ? "Unpin" : "Pin", Icon = new FontIcon { Glyph = "" } }.With(x => x.Click += (_, _) => { _u.TogglePin(e.Id); Render(); }));
        var add = new MenuFlyoutSubItem { Text = "Add to group" };
        foreach (var g in _u.Groups().Keys) add.Items.Add(new MenuFlyoutItem { Text = g }.With(x => x.Click += (_, _) => { _u.AddToGroup(g, e.Id); Render(); }));
        add.Items.Add(new MenuFlyoutItem { Text = "New group…" }.With(x => x.Click += (_, _) => NewGroup(e)));
        m.Items.Add(add);
        if (group is not null) m.Items.Add(new MenuFlyoutItem { Text = $"Remove from {group}" }.With(x => x.Click += (_, _) => { _u.RemoveFromGroup(group, e.Id); Render(); }));
        if (File.Exists(e.Id) || Directory.Exists(e.Id)) m.Items.Add(new MenuFlyoutItem { Text = "Open file location" }.With(x => x.Click += (_, _) => { AppIndex.OpenLocation(e); Hide(); }));
        return m;
    }

    void NewGroup(LaunchEntry e)
    {
        var box = new TextBox { PlaceholderText = "Group name, Enter to create", Width = 240 };
        var fly = new Flyout { Content = box };
        box.KeyDown += (_, k) =>
        {
            if (k.Key != VirtualKey.Enter || box.Text.Trim().Length == 0) return;
            _u.AddToGroup(box.Text.Trim(), e.Id);
            fly.Hide();
            Render();
        };
        fly.ShowAt(_search);
    }

    void Highlight()
    {
        var accent = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        for (var i = 0; i < _flat.Count; i++) _flat[i].B.Background = i == _sel ? accent : null;
        if (_sel < _flat.Count) _flat[_sel].B.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        int cols = Grid ? Math.Max(1, (int)((_scroll.ActualWidth - 8) / 108)) : 1;
        switch (e.Key)
        {
            case VirtualKey.Escape: Hide(); break;
            case VirtualKey.Down: Move(cols); break;
            case VirtualKey.Up: Move(-cols); break;
            case VirtualKey.Right when Grid && _search.SelectionStart == _search.Text.Length: Move(1); break;
            case VirtualKey.Left when Grid && _search.SelectionStart == _search.Text.Length && _search.Text.Length == 0: Move(-1); break;
            case VirtualKey.Enter: if (_sel < _flat.Count) Launch(_flat[_sel].E); break;
            case VirtualKey.Tab:
                DesktopServices.SaveState(_u.Id, c => c["layout"] = Grid ? "list" : "grid");
                Render();
                break;
            case VirtualKey.P when ctrl: if (_sel < _flat.Count && _flat[_sel].E.Kind != EntryKind.Power) { _u.TogglePin(_flat[_sel].E.Id); Render(); } break;
            default: return;
        }
        e.Handled = true;
    }

    void Move(int d) { if (_flat.Count == 0) return; _sel = Math.Clamp(_sel + d, 0, _flat.Count - 1); _confirm = null; Highlight(); }

    void Launch(LaunchEntry e)
    {
        try
        {
            if (e.Kind == EntryKind.Power)
            {
                if (Power.First(p => p.Id == e.Id).Confirm && _confirm != e.Id) { _confirm = e.Id; var s = _sel; Render(); _sel = s; Highlight(); return; }
                Hide();
                RunPower(e.Id);
                return;
            }
            AppIndex.Launch(e);
            _u.RecordLaunch(e.Id);
            Hide();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _hint.Text = $"Could not open {e.Name}: {ex.Message}";
        }
    }

    static void RunPower(string id)
    {
        switch (id)
        {
            case "power:lock": Native.LockWorkStation(); break;
            case "power:sleep": Native.SetSuspendState(false, false, false); break;
            case "power:signout": Native.ExitWindowsEx(0 /*EWX_LOGOFF*/, 0); break;
            case "power:restart": Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { CreateNoWindow = true }); break;
            case "power:shutdown": Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true }); break;
        }
    }
}
