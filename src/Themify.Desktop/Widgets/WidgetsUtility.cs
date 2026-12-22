using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Themify.Core.Services;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop.Widgets;

public sealed class WidgetsUtility : IDesktopUtility
{
    public string Id => "widgets";
    public string DisplayName => "Widgets";
    public UtilityStatus Status { get; private set; }
    public string? StatusReason { get; private set; }

    readonly Dictionary<string, WidgetWindow> _windows = new();
    readonly Dictionary<string, string> _keys = new();
    List<WidgetInstance> _instances = new();
    DispatcherQueueTimer? _timer;
    WidgetGallery? _gallery;

    public void Start(UtilitySettings settings)
    {
        _timer = DesktopServices.Dispatcher!.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => { var now = DateTime.Now; foreach (var w in _windows.Values) w.Tick(now); };
        DesktopServices.ActiveChanged += OnActive;
        OnActive();
        Apply(settings);
        Status = UtilityStatus.Running;
    }

    // hidden = idle: no ticking while the session is locked or the display is off
    void OnActive() { if (DesktopServices.IsActive) _timer?.Start(); else _timer?.Stop(); }

    public void Apply(UtilitySettings settings)
    {
        _instances = WidgetLayout.Read(DesktopServices.State(Id));
        foreach (var id in _windows.Keys.Except(_instances.Select(i => i.Id)).ToList()) Close(id);
        foreach (var i in _instances)
        {
            var key = WidgetLayout.Key(i);
            if (_keys.GetValueOrDefault(i.Id) == key) continue;
            _keys[i.Id] = key;
            if (_windows.TryGetValue(i.Id, out var w)) w.Reload(i);
            else Open(i);
        }
        _gallery?.Render();
    }

    void Open(WidgetInstance i)
    {
        var w = new WidgetWindow(i, SaveAll, Remove);
        _windows[i.Id] = w;
        w.Closed += (_, _) => _windows.Remove(i.Id);
    }

    void Close(string id)
    {
        if (_windows.Remove(id, out var w)) w.CloseWidget();
        _keys.Remove(id);
    }

    internal void Add(string type)
    {
        var (wd, ht) = WidgetLayout.DefaultSize(type);
        var n = _instances.Count;
        var i = new WidgetInstance { Type = type, Placement = new Placement { X = 32 + n % 5 * 40, Y = 32 + n % 5 * 40, Width = wd, Height = ht } };
        _instances.Add(i);
        _keys[i.Id] = WidgetLayout.Key(i);
        Open(i);
        SaveAll();
    }

    internal void Remove(string id)
    {
        _instances.RemoveAll(i => i.Id == id);
        Close(id);
        SaveAll();
    }

    internal IReadOnlyList<WidgetInstance> Instances => _instances;

    internal void SaveAll()
    {
        foreach (var i in _instances) _keys[i.Id] = WidgetLayout.Key(i);
        DesktopServices.SaveState(Id, c => c["instances"] = WidgetLayout.Write(_instances));
        _gallery?.Render();
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
        DesktopServices.ActiveChanged -= OnActive;
        foreach (var id in _windows.Keys.ToList()) Close(id);
        _gallery?.Close();
        Status = UtilityStatus.Stopped;
    }

    public void Activate()
    {
        if (_gallery is null)
        {
            _gallery = new WidgetGallery(this);
            _gallery.Closed += (_, _) => _gallery = null;
        }
        _gallery.Activate();
    }

    internal void Refresh(string id) { if (_windows.TryGetValue(id, out var w)) w.Reload(_instances.First(i => i.Id == id)); }
}

/// <summary>Widget manager: add any widget type, list instances with click-through toggle and remove.</summary>
internal sealed class WidgetGallery : Window
{
    readonly WidgetsUtility _u;
    readonly StackPanel _instances = new() { Spacing = 6 };

    public WidgetGallery(WidgetsUtility u)
    {
        _u = u;
        Title = "Themify widgets";
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        var scale = Native.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(520 * scale), (int)(680 * scale)));
        var add = new GridView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
        foreach (var (type, name, glyph) in WidgetContent.Types)
            add.Items.Add(new StackPanel
            {
                Width = 140, Height = 76, Spacing = 6, Padding = new Thickness(12), Tag = type,
                Children = { new FontIcon { Glyph = glyph, FontSize = 20, HorizontalAlignment = HorizontalAlignment.Left }, new TextBlock { Text = name } },
            });
        add.ItemClick += (_, e) => _u.Add((string)((FrameworkElement)e.ClickedItem).Tag);
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Padding = new Thickness(24), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Add a widget", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, add,
                    new TextBlock { Text = "On your desktop", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    new TextBlock { Text = "Drag a widget to move it. Right-click it for style, size, opacity and options.", Opacity = 0.7, TextWrapping = TextWrapping.Wrap },
                    _instances,
                },
            },
        };
        Render();
    }

    public void Render()
    {
        _instances.Children.Clear();
        foreach (var i in _u.Instances)
        {
            var name = WidgetContent.Types.FirstOrDefault(t => t.Type == i.Type).Name ?? i.Type;
            var ct = new CheckBox { Content = "Click-through", IsChecked = i.ClickThrough, MinWidth = 0 };
            ct.Click += (_, _) => { i.ClickThrough = ct.IsChecked == true; _u.SaveAll(); _u.Refresh(i.Id); };
            var rm = new Button { Content = "Remove" };
            rm.Click += (_, _) => _u.Remove(i.Id);
            var row = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } }, ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = $"{name} · {i.Style}", VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(ct, 1); row.Children.Add(ct);
            Grid.SetColumn(rm, 2); row.Children.Add(rm);
            _instances.Children.Add(row);
        }
        if (_u.Instances.Count == 0) _instances.Children.Add(new TextBlock { Text = "No widgets yet.", Opacity = 0.7 });
    }
}
