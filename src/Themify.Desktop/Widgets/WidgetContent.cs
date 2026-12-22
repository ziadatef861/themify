using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Line = Microsoft.UI.Xaml.Shapes.Line;
using Windows.UI.Text;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop.Widgets;

/// <summary>Colours for the three style presets (Glass = acrylic, Solid = near-black, Bold = flat colour block).</summary>
public sealed record WidgetTheme(Brush Background, Brush Foreground, Brush Muted, Brush Accent, Brush Surface, bool Acrylic)
{
    public static readonly string[] BoldPalette = ["#FF9F0A", "#5AC8FA", "#FFD60A", "#FF453A", "#30D158", "#BF5AF2", "#E5E5EA"];

    public static string DefaultBold(string type) => type switch
    {
        "weather" => "#5AC8FA", "calendar" => "#FF453A", "system" or "network" => "#FFD60A", "battery" or "todo" => "#30D158",
        "notes" or "reminders" => "#FFD60A", "media" or "photos" => "#BF5AF2", _ => "#FF9F0A",
    };

    public static WidgetTheme For(WidgetInstance w) => w.Style switch
    {
        "solid" => new(B("#F2101012"), B("#FFFFFF"), B("#99FFFFFF"), B(w.Color ?? "#FF9F0A"), B("#FF1F1F22"), false),
        "bold" => new(B(w.Color ?? DefaultBold(w.Type)), B("#0A0A0A"), B("#99000000"), B("#0A0A0A"), B("#22000000"), false),
        _ => new(B("#00000000"), B("#FFFFFF"), B("#B3FFFFFF"), B(w.Color ?? "#A78BFA"), B("#1FFFFFFF"), true),
    };

    static SolidColorBrush B(string hex) => UtilityWindow.Brush(hex);
}

/// <summary>Body of one widget. Built on the UI thread; Tick is called once a second by the widgets utility.</summary>
public abstract class WidgetContent
{
    public WidgetInstance I { get; private set; } = null!;
    public WidgetTheme Th { get; private set; } = null!;
    public Action Save { get; private set; } = null!;
    public Action Rebuild { get; private set; } = null!;
    public IntPtr OwnerHwnd { get; private set; }
    public virtual bool Padded => true;

    public abstract FrameworkElement Build();
    public virtual void Tick(DateTime now) { }
    public virtual IEnumerable<MenuFlyoutItemBase> Menu() => [];
    public virtual void Dispose() { }

    /// <summary>Every widget type: id, display name, icon, factory. Each widget shows its own empty/unavailable state.</summary>
    static readonly (string Type, string Name, string Glyph, Func<WidgetContent> New)[] Registry =
    [
        ("clock", "Clock & date", "", () => new ClockWidget()), ("worldclock", "World clock", "", () => new WorldClockWidget()),
        ("calendar", "Calendar", "", () => new CalendarWidget()), ("agenda", "Upcoming agenda", "", () => new AgendaWidget()),
        ("countdown", "Countdown", "", () => new CountdownWidget()), ("weather", "Weather", "", () => new WeatherWidget()),
        ("sun", "Sunrise & sunset", "", () => new SunWidget()), ("system", "CPU / GPU / RAM", "", () => new SystemWidget()),
        ("temperature", "Temperatures", "", () => new TemperatureWidget()), ("disk", "Disk usage", "", () => new DiskWidget()),
        ("network", "Network", "", () => new NetworkWidget()), ("battery", "Battery", "", () => new BatteryWidget()),
        ("btbattery", "Bluetooth battery", "", () => new BluetoothBatteryWidget()), ("uptime", "Uptime", "", () => new UptimeWidget()),
        ("sysinfo", "System info", "", () => new SystemInfoWidget()), ("media", "Media player", "", () => new MediaWidget()),
        ("nowplaying", "Now playing (mini)", "", () => new MediaWidget { Compact = true }), ("photos", "Photos", "", () => new PhotosWidget()),
        ("notes", "Notes", "", () => new NotesWidget()), ("todo", "To-do list", "", () => new TodoWidget()),
        ("reminders", "Reminders", "", () => new RemindersWidget()), ("focus", "Focus / pomodoro", "", () => new FocusWidget()),
        ("clipboard", "Clipboard recent", "", () => new ClipboardWidget()), ("quicklaunch", "Quick launch", "", () => new QuickLaunchWidget()),
        ("custom", "Custom", "", () => new CustomWidget()),
    ];

    public static IEnumerable<(string Type, string Name, string Glyph)> Types => Registry.Select(r => (r.Type, r.Name, r.Glyph));

    public static WidgetContent Create(string type, WidgetInstance i, WidgetTheme th, Action save, Action rebuild, IntPtr hwnd)
    {
        var c = (Registry.FirstOrDefault(r => r.Type == type).New ?? (() => new CustomWidget()))();
        c.I = i; c.Th = th; c.Save = save; c.Rebuild = rebuild; c.OwnerHwnd = hwnd;
        return c;
    }

    // ---- helpers ----
    protected TextBlock T(string text, double size = 14, bool muted = false, FontWeight? weight = null) => new()
    {
        Text = text, FontSize = size, Foreground = muted ? Th.Muted : Th.Foreground, FontWeight = weight ?? FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
    };
    protected FontIcon Glyph(string g, double size = 16, Brush? b = null) => new() { Glyph = g, FontSize = size, Foreground = b ?? Th.Foreground };
    protected Button IconButton(string glyph, string tip, Action click, double size = 14)
    {
        var b = new Button { Content = Glyph(glyph, size), Padding = new Thickness(8), Background = Th.Surface, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(10) };
        ToolTipService.SetToolTip(b, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => click();
        return b;
    }
    protected TextBox PlainTextBox(string text, string placeholder, bool multiline)
    {
        var tb = new TextBox
        {
            Text = text, PlaceholderText = placeholder, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Background = Th.Surface, Foreground = Th.Foreground, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8),
        };
        foreach (var k in new[] { "TextControlBackgroundFocused", "TextControlBackgroundPointerOver" }) tb.Resources[k] = Th.Surface;
        foreach (var k in new[] { "TextControlForegroundFocused", "TextControlForegroundPointerOver" }) tb.Resources[k] = Th.Foreground;
        tb.Resources["TextControlPlaceholderForeground"] = Th.Muted;
        tb.Resources["TextControlPlaceholderForegroundFocused"] = Th.Muted;
        tb.Resources["TextControlBorderBrushFocused"] = Th.Accent;
        return tb;
    }
    protected string S(string key, string def = "") => (string?)I.Config[key] ?? def;
    protected bool Bo(string key, bool def = false) => I.Config[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;
    protected double D(string key, double def) => I.Config[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : def;
    protected MenuFlyoutItem Item(string text, Action a) { var m = new MenuFlyoutItem { Text = text }; m.Click += (_, _) => a(); return m; }
    protected ToggleMenuFlyoutItem Toggle(string text, string key, bool def)
    {
        var m = new ToggleMenuFlyoutItem { Text = text, IsChecked = Bo(key, def) };
        m.Click += (_, _) => { I.Config[key] = m.IsChecked; Save(); Rebuild(); };
        return m;
    }
    protected static StackPanel Col(double spacing, params UIElement[] c) { var p = new StackPanel { Spacing = spacing }; foreach (var x in c) p.Children.Add(x); return p; }
    protected static StackPanel Row(double spacing, params UIElement[] c) { var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing }; foreach (var x in c) p.Children.Add(x); return p; }
    protected static Grid Fill(UIElement left, UIElement right)
    {
        var g = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        g.Children.Add(left);
        Grid.SetColumn((FrameworkElement)right, 1);
        g.Children.Add(right);
        return g;
    }
    protected void Header(StackPanel p, string glyph, string title, UIElement? right = null) =>
        p.Children.Add(right is null ? Row(8, Glyph(glyph, 14, Th.Muted), T(title, 13, true)) : Fill(Row(8, Glyph(glyph, 14, Th.Muted), T(title, 13, true)), right));
}

// ---------------- Clock ----------------
internal sealed class ClockWidget : WidgetContent
{
    TextBlock? _time, _date;
    readonly Line[] _hands = new Line[3];
    bool H24 => Bo("h24", CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('H'));

    public override FrameworkElement Build()
    {
        if (Bo("analog"))
        {
            var c = new Canvas { Width = 120, Height = 120, HorizontalAlignment = HorizontalAlignment.Center };
            c.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 120, Height = 120, Fill = Th.Surface });
            for (var i = 0; i < 12; i++)
            {
                var a = i * Math.PI / 6;
                c.Children.Add(new Line { X1 = 60 + 50 * Math.Sin(a), Y1 = 60 - 50 * Math.Cos(a), X2 = 60 + 56 * Math.Sin(a), Y2 = 60 - 56 * Math.Cos(a), Stroke = Th.Muted, StrokeThickness = i % 3 == 0 ? 3 : 1.5 });
            }
            double[] len = [30, 44, 50]; double[] w = [4, 3, 1.5];
            for (var i = 0; i < 3; i++)
            {
                _hands[i] = new Line { X1 = 60, Y1 = 60, X2 = 60, Y2 = 60 - len[i], StrokeThickness = w[i], Stroke = i == 2 ? Th.Accent : Th.Foreground, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                _hands[i].RenderTransform = new RotateTransform { CenterX = 60, CenterY = 60 };
                c.Children.Add(_hands[i]);
            }
            _date = T("", 13, true);
            _date.HorizontalAlignment = HorizontalAlignment.Center;
            Tick(DateTime.Now);
            return Col(6, c, _date);
        }
        _time = T("", 52, weight: FontWeights.SemiBold);
        _date = T("", 15, true);
        Tick(DateTime.Now);
        return new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _time, _date } };
    }

    public override void Tick(DateTime now)
    {
        if (_time is not null) _time.Text = now.ToString(H24 ? "HH:mm" : "h:mm", CultureInfo.CurrentCulture);
        if (_date is not null) _date.Text = now.ToString(_time is null ? "ddd d" : "dddd, d MMMM", CultureInfo.CurrentCulture);
        if (_hands[0] is null) return;
        ((RotateTransform)_hands[0].RenderTransform).Angle = (now.Hour % 12 + now.Minute / 60.0) * 30;
        ((RotateTransform)_hands[1].RenderTransform).Angle = (now.Minute + now.Second / 60.0) * 6;
        ((RotateTransform)_hands[2].RenderTransform).Angle = now.Second * 6;
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu() => [Toggle("24-hour", "h24", H24), Toggle("Analog", "analog", false)];
}

// ---------------- Calendar ----------------
internal sealed class CalendarWidget : WidgetContent
{
    DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    readonly StackPanel _root = new() { Spacing = 8 };
    DateTime _today = DateTime.Today;

    public override FrameworkElement Build() { Render(); return _root; }

    public override void Tick(DateTime now) { if (now.Date != _today) { _today = now.Date; Render(); } }

    void Render()
    {
        _root.Children.Clear();
        var nav = Row(4, IconButton("", "Previous month", () => { _month = _month.AddMonths(-1); Render(); }, 10),
                         IconButton("", "Next month", () => { _month = _month.AddMonths(1); Render(); }, 10));
        _root.Children.Add(Fill(T(_month.ToString("MMMM yyyy", CultureInfo.CurrentCulture), 16, weight: FontWeights.SemiBold), nav));
        var g = new Grid { RowSpacing = 2, ColumnSpacing = 2 };
        for (var i = 0; i < 7; i++) g.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 7; i++) g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var first = (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var names = CultureInfo.CurrentCulture.DateTimeFormat.ShortestDayNames;
        for (var c = 0; c < 7; c++) Add(g, T(names[(first + c) % 7], 11, true), 0, c);
        var start = _month.AddDays(-(((int)_month.DayOfWeek - first + 7) % 7));
        for (var d = 0; d < 42; d++)
        {
            var day = start.AddDays(d);
            var tb = T(day.Day.ToString(CultureInfo.CurrentCulture), 12, day.Month != _month.Month);
            var cell = new Border { Child = tb, Height = 26, CornerRadius = new CornerRadius(13) };
            tb.HorizontalAlignment = HorizontalAlignment.Center; tb.VerticalAlignment = VerticalAlignment.Center;
            if (day == _today) { cell.Background = Th.Foreground; tb.Foreground = Th.Acrylic ? UtilityWindow.Brush("#000000") : Th.Background; tb.FontWeight = FontWeights.Bold; }
            Add(g, cell, d / 7 + 1, d % 7);
        }
        _root.Children.Add(g);
    }

    static void Add(Grid g, FrameworkElement e, int r, int c)
    {
        e.HorizontalAlignment = e is TextBlock ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        Grid.SetRow(e, r); Grid.SetColumn(e, c); g.Children.Add(e);
    }
}


// ---------------- Weather ----------------
internal sealed class WeatherWidget : WidgetContent
{
    readonly StackPanel _root = new() { Spacing = 4 };
    CancellationTokenSource? _cts;
    DateTime _lastTry;

    bool HasLocation => I.Config["lat"] is not null && I.Config["lon"] is not null;
    bool Fahrenheit => Bo("fahrenheit");

    public override FrameworkElement Build()
    {
        if (!HasLocation) BuildSearch(); else { RenderCached(); _ = RefreshAsync(false); }
        return _root;
    }

    void BuildSearch()
    {
        _root.Children.Clear();
        Header(_root, "", "Weather");
        _root.Children.Add(T("Off until you choose a location.", 12, true));
        var box = PlainTextBox("", "Search city…", false);
        var results = new StackPanel { Spacing = 2 };
        _root.Children.Add(box);
        _root.Children.Add(results);
        box.KeyDown += async (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter || box.Text.Trim().Length < 2) return;
            results.Children.Clear();
            results.Children.Add(T("Searching…", 12, true));
            try
            {
                var places = await Weather.SearchAsync(box.Text.Trim(), CancellationToken.None);
                results.Children.Clear();
                if (places.Count == 0) results.Children.Add(T("No matches.", 12, true));
                foreach (var p in places.Take(4))
                {
                    var b = new HyperlinkButton { Content = T(p.Label, 12), Padding = new Thickness(4, 2, 4, 2) };
                    b.Click += (_, _) =>
                    {
                        I.Config["lat"] = p.Lat; I.Config["lon"] = p.Lon; I.Config["place"] = p.Name;
                        I.Config.Remove("cache"); I.Config.Remove("cacheUtc");
                        Save(); Rebuild();
                    };
                    results.Children.Add(b);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                results.Children.Clear();
                results.Children.Add(T("Search failed: " + ex.Message, 12, true));
            }
        };
    }

    void RenderCached(string? note = null)
    {
        _root.Children.Clear();
        var cache = S("cache");
        if (cache.Length == 0) { _root.Children.Add(T(S("place"), 14)); _root.Children.Add(T(note ?? "Loading…", 12, true)); return; }
        var w = Weather.Parse(cache);
        var (text, glyph) = Weather.Describe(w.Code);
        _root.Children.Add(Row(8, Glyph(glyph, 16), T(text, 13)));
        _root.Children.Add(T($"{Math.Round(w.Temp)}°", 54, weight: FontWeights.SemiBold));
        _root.Children.Add(T(S("place"), 15));
        var hl = w.Hi is { } hi && w.Lo is { } lo ? $"H {Math.Round(hi)}°  L {Math.Round(lo)}°  ·  " : "";
        _root.Children.Add(T(hl + $"{Math.Round(w.Wind)} km/h", 12, true));
        if (note is not null) _root.Children.Add(T(note, 11, true));
    }

    async Task RefreshAsync(bool force)
    {
        var age = DateTime.UtcNow - (DateTime.TryParse(S("cacheUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : DateTime.MinValue);
        if (!HasLocation || (!force && age < TimeSpan.FromMinutes(30)) || DateTime.UtcNow - _lastTry < TimeSpan.FromMinutes(2)) return;
        _lastTry = DateTime.UtcNow;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        try
        {
            var json = await Weather.ForecastJsonAsync((double)I.Config["lat"]!, (double)I.Config["lon"]!, Fahrenheit, _cts.Token);
            Weather.Parse(json); // validate before caching
            I.Config["cache"] = json;
            I.Config["cacheUtc"] = DateTime.UtcNow.ToString("O");
            Save();
            RenderCached();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NullReferenceException)
        {
            RenderCached(S("cache").Length > 0 ? "Offline — showing last update" : "Could not load weather: " + e.Message);
        }
    }

    public override void Tick(DateTime now) { if (now.Second == 0) _ = RefreshAsync(false); }
    public override void Dispose() => _cts?.Cancel();

    public override IEnumerable<MenuFlyoutItemBase> Menu() => HasLocation
        ? [Item("Refresh weather", () => { _lastTry = default; _ = RefreshAsync(true); }),
           new ToggleMenuFlyoutItem { Text = "Fahrenheit", IsChecked = Fahrenheit }.With(m => m.Click += (_, _) => { I.Config["fahrenheit"] = m.IsChecked; I.Config.Remove("cacheUtc"); Save(); Rebuild(); }),
           Item("Change location…", () => { foreach (var k in new[] { "lat", "lon", "place", "cache", "cacheUtc" }) I.Config.Remove(k); Save(); Rebuild(); })]
        : [];
}


// ---------------- CPU / GPU / RAM ----------------
internal sealed class SystemWidget : WidgetContent
{
    PdhSampler? _pdh;
    (ProgressBar Bar, TextBlock Val)[] _rows = [];

    public override FrameworkElement Build()
    {
        _pdh = PdhSampler.Acquire();
        var p = new StackPanel { Spacing = 10 };
        _rows = new[] { "CPU", "GPU", "RAM" }.Select(n =>
        {
            var val = T("–", 13, weight: FontWeights.SemiBold);
            var bar = new ProgressBar { Maximum = 100, Foreground = Th.Accent, Background = Th.Surface, MinHeight = 6, CornerRadius = new CornerRadius(3) };
            p.Children.Add(Col(4, Fill(T(n, 13, true), val), bar));
            return (bar, val);
        }).ToArray();
        Tick(DateTime.Now);
        return p;
    }

    public override void Tick(DateTime now)
    {
        if (_pdh is null) return;
        _pdh.Sample();
        Set(0, _pdh.Cpu, $"{_pdh.Cpu:0}%");
        if (_pdh.Gpu is { } g) Set(1, g, $"{g:0}%"); else { _rows[1].Val.Text = "Unavailable"; ToolTipService.SetToolTip(_rows[1].Val, _pdh.GpuError); }
        var (used, total, load) = Sensors.Memory();
        Set(2, load, $"{used:0.0} / {total:0} GB");
    }

    void Set(int i, double v, string text) { _rows[i].Bar.Value = v; _rows[i].Val.Text = text; }
    public override void Dispose() { if (_pdh is not null) PdhSampler.Release(); _pdh = null; }
}

// ---------------- Temperatures ----------------
internal sealed class TemperatureWidget : WidgetContent
{
    readonly StackPanel _root = new() { Spacing = 6 };
    string? _unavailable;
    bool _busy;

    public override FrameworkElement Build() { Header(_root, "", "Temperatures"); _ = Refresh(); return _root; }

    async Task Refresh()
    {
        if (_busy || _unavailable is not null) return;
        _busy = true;
        try
        {
            var zones = await Task.Run(Sensors.ThermalZones);
            while (_root.Children.Count > 1) _root.Children.RemoveAt(1);
            foreach (var (zone, c) in zones.Take(4))
                _root.Children.Add(Fill(T(zone.Split('\\').Last().Replace("_0", ""), 12, true), T($"{c:0.0} °C", 16, weight: FontWeights.SemiBold)));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or NotSupportedException or System.Management.ManagementException or System.Runtime.InteropServices.COMException)
        {
            _unavailable = e.Message;
            while (_root.Children.Count > 1) _root.Children.RemoveAt(1);
            _root.Children.Add(T("Unavailable", 18, weight: FontWeights.SemiBold));
            var r = T(e.Message, 12, true); r.TextWrapping = TextWrapping.Wrap;
            _root.Children.Add(r);
        }
        finally { _busy = false; }
    }

    public override void Tick(DateTime now) { if (now.Second % 5 == 0) _ = Refresh(); }
}

// ---------------- Battery ----------------
internal sealed class BatteryWidget : WidgetContent
{
    TextBlock? _pct, _state;
    ProgressBar? _bar;

    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 6 };
        Header(p, "", "Battery");
        if (Sensors.Battery() is null)
        {
            p.Children.Add(T("Unavailable", 18, weight: FontWeights.SemiBold));
            var r = T("No system battery detected (GetSystemPowerStatus reports no battery).", 12, true); r.TextWrapping = TextWrapping.Wrap;
            p.Children.Add(r);
            return p;
        }
        _pct = T("", 44, weight: FontWeights.SemiBold);
        _bar = new ProgressBar { Maximum = 100, Foreground = Th.Accent, Background = Th.Surface, MinHeight = 6 };
        _state = T("", 12, true);
        p.Children.Add(_pct); p.Children.Add(_bar); p.Children.Add(_state);
        Tick(DateTime.Now);
        return p;
    }

    public override void Tick(DateTime now)
    {
        if (_pct is null || Sensors.Battery() is not { } b) return;
        _pct.Text = $"{b.Percent}%";
        _bar!.Value = b.Percent;
        _state!.Text = b.Charging ? "Charging" : b.OnAc ? "Plugged in" : b.Remaining is { } r ? $"{(int)r.TotalHours}h {r.Minutes}m left" : "On battery";
    }
}

// ---------------- Network ----------------
internal sealed class NetworkWidget : WidgetContent
{
    TextBlock? _down, _up;
    (long Rx, long Tx) _prev;
    DateTime _prevAt;

    public override FrameworkElement Build()
    {
        var p = new StackPanel { Spacing = 8 };
        Header(p, "", "Network");
        _down = T("–", 24, weight: FontWeights.SemiBold);
        _up = T("–", 24, weight: FontWeights.SemiBold);
        p.Children.Add(Row(8, Glyph("", 16, Th.Accent), _down));
        p.Children.Add(Row(8, Glyph("", 16, Th.Accent), _up));
        _prev = Sensors.NetworkBytes(); _prevAt = DateTime.UtcNow;
        return p;
    }

    public override void Tick(DateTime now)
    {
        var cur = Sensors.NetworkBytes();
        var dt = (DateTime.UtcNow - _prevAt).TotalSeconds;
        if (dt <= 0) return;
        _down!.Text = Rate((cur.Rx - _prev.Rx) / dt);
        _up!.Text = Rate((cur.Tx - _prev.Tx) / dt);
        _prev = cur; _prevAt = DateTime.UtcNow;
    }

    internal static string Rate(double bytesPerSec)
    {
        var bits = Math.Max(0, bytesPerSec) * 8;
        return bits >= 1e9 ? $"{bits / 1e9:0.0} Gb/s" : bits >= 1e6 ? $"{bits / 1e6:0.0} Mb/s" : bits >= 1e3 ? $"{bits / 1e3:0} Kb/s" : $"{bits:0} b/s";
    }
}

// ---------------- Media ----------------
internal sealed class MediaWidget : WidgetContent
{
    public bool Compact { get; init; }
    Media.MediaSessions? _m;
    Border? _art;
    TextBlock? _title, _artist;
    ProgressBar? _progress;
    FontIcon? _playGlyph;

    public override FrameworkElement Build()
    {
        _m = Media.MediaSessions.Acquire();
        _m.Changed += Update;
        _art = new Border { Width = 92, Height = 92, CornerRadius = new CornerRadius(14), Background = Th.Surface, Child = Glyph("", 28, Th.Muted) };
        _title = T("Nothing playing", 15, weight: FontWeights.SemiBold);
        _artist = T("", 12, true);
        _progress = new ProgressBar { Maximum = 1, Foreground = Th.Foreground, Background = Th.Surface, MinHeight = 4 };
        _playGlyph = Glyph("", 16);
        var play = new Button { Content = _playGlyph, Padding = new Thickness(10), Background = Th.Surface, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(18) };
        play.Click += async (_, _) => await _m.PlayPauseAsync();
        var controls = Row(6, IconButton("", "Previous", () => _ = _m.PreviousAsync()), play, IconButton("", "Next", () => _ = _m.NextAsync()));
        if (Compact)
        {
            controls.Children.Remove(play);
            _art.Width = _art.Height = 44; _art.CornerRadius = new CornerRadius(10);
            var mini = Fill(Col(0, _title, _artist), play);
            mini.ColumnSpacing = 10;
            var row = new Grid { ColumnSpacing = 10, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) } } };
            row.Children.Add(_art); Grid.SetColumn(mini, 1); row.Children.Add(mini);
            mini.VerticalAlignment = VerticalAlignment.Center;
            Update();
            return row;
        }
        var right = Col(4, _title, _artist, _progress, controls);
        right.VerticalAlignment = VerticalAlignment.Center;
        var g = Fill(right, _art);
        ((FrameworkElement)g.Children[0]).Margin = new Thickness(0, 0, 12, 0);
        Update();
        return g;
    }

    void Update()
    {
        var n = _m?.Current;
        if (_title is null) return;
        _title.Text = n is null ? (_m?.Error ?? "Nothing playing") : n.Title;
        _artist!.Text = n?.Artist ?? "";
        _playGlyph!.Glyph = n?.Playing == true ? "" : "";
        _art!.Background = n?.Artwork is { } a ? new ImageBrush { ImageSource = a, Stretch = Stretch.UniformToFill } : Th.Surface;
        _art.Child = n?.Artwork is null ? Glyph("", 28, Th.Muted) : null;
        Tick(DateTime.Now);
    }

    public override void Tick(DateTime now)
    {
        if (_progress is null) return;
        if (_m?.Current is { } n && n.Duration > TimeSpan.Zero) _progress.Value = n.LivePosition / n.Duration;
        else if (_progress is not null) _progress.Value = 0;
    }

    public override void Dispose() { if (_m is not null) { _m.Changed -= Update; Media.MediaSessions.Release(); _m = null; } }
}

// ---------------- Photos ----------------
internal sealed class PhotosWidget : WidgetContent
{
    static readonly string[] Ext = [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp"];
    Border? _frame;
    string[] _files = [];
    int _index;
    DateTime _next;

    public override bool Padded => false;

    public override FrameworkElement Build()
    {
        var folder = S("folder");
        _frame = new Border { Background = Th.Surface };
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            var b = new Button { Content = folder.Length == 0 ? "Choose photo folder…" : "Folder not found — choose again…", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            b.Click += async (_, _) => await PickAsync();
            _frame.Child = b;
            return _frame;
        }
        _files = Directory.EnumerateFiles(folder).Where(f => Ext.Contains(Path.GetExtension(f).ToLowerInvariant())).Order().ToArray();
        if (_files.Length == 0) { _frame.Child = new TextBlock { Text = "No images in " + folder, Foreground = Th.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16) }; return _frame; }
        Show();
        return _frame;
    }

    void Show()
    {
        if (_frame is null || _files.Length == 0) return;
        _index %= _files.Length;
        var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 640, UriSource = new Uri(_files[_index]) };
        _frame.Background = new ImageBrush { ImageSource = bmp, Stretch = Stretch.UniformToFill };
        _next = DateTime.Now.AddSeconds(Math.Max(3, D("interval", 15)));
    }

    public override void Tick(DateTime now) { if (_files.Length > 1 && now >= _next) { _index++; Show(); } }

    async Task PickAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
        picker.FileTypeFilter.Add("*");
        if (await picker.PickSingleFolderAsync() is { } f) { I.Config["folder"] = f.Path; Save(); Rebuild(); }
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu()
    {
        var interval = new MenuFlyoutSubItem { Text = "Change every" };
        foreach (var s in new[] { 5, 15, 60, 300 })
            interval.Items.Add(new RadioMenuFlyoutItem { Text = s < 60 ? $"{s} s" : $"{s / 60} min", IsChecked = (int)D("interval", 15) == s }
                .With(m => m.Click += (_, _) => { I.Config["interval"] = s; Save(); _next = DateTime.Now.AddSeconds(s); }));
        return [Item("Choose folder…", () => _ = PickAsync()), Item("Next photo", () => { _index++; Show(); }), interval];
    }
}

// ---------------- Notes ----------------
internal sealed class NotesWidget : WidgetContent
{
    TextBox? _box;
    DateTime? _dirtySince;

    public override FrameworkElement Build()
    {
        var p = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) } }, RowSpacing = 8 };
        p.Children.Add(Row(8, Glyph("", 14, Th.Muted), T("Notes", 13, true)));
        _box = PlainTextBox(S("text"), "Write something…", true);
        _box.TextChanged += (_, _) => _dirtySince ??= DateTime.Now;
        _box.LostFocus += (_, _) => Flush();
        Grid.SetRow(_box, 1);
        p.Children.Add(_box);
        return p;
    }

    void Flush() { if (_dirtySince is null || _box is null) return; _dirtySince = null; I.Config["text"] = _box.Text; Save(); }
    public override void Tick(DateTime now) { if (_dirtySince is { } d && now - d > TimeSpan.FromSeconds(2)) Flush(); }
    public override void Dispose() => Flush();
}

// ---------------- To-do ----------------
internal sealed class TodoWidget : WidgetContent
{
    readonly StackPanel _list = new() { Spacing = 2 };
    TextBlock? _count;
    JsonArray Items => I.Config["items"] as JsonArray ?? (JsonArray)(I.Config["items"] = new JsonArray());

    public override FrameworkElement Build()
    {
        var root = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) }, new() { Height = GridLength.Auto } }, RowSpacing = 8 };
        _count = T("", 12, true);
        root.Children.Add(Fill(Row(8, Glyph("", 14, Th.Muted), T("To-do", 13, true)), _count));
        var sv = new ScrollViewer { Content = _list };
        Grid.SetRow(sv, 1); root.Children.Add(sv);
        var add = PlainTextBox("", "Add a task and press Enter", false);
        add.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter || add.Text.Trim().Length == 0) return;
            Items.Add(new JsonObject { ["text"] = add.Text.Trim(), ["done"] = false });
            add.Text = "";
            Save(); Render();
        };
        Grid.SetRow(add, 2); root.Children.Add(add);
        Render();
        return root;
    }

    void Render()
    {
        _list.Children.Clear();
        var items = Items;
        foreach (var n in items.ToList())
        {
            if (n is not JsonObject o) continue;
            var done = (bool?)o["done"] ?? false;
            var text = T((string?)o["text"] ?? "", 13, done);
            if (done) text.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
            var cb = new CheckBox { IsChecked = done, Content = text, MinWidth = 0 };
            cb.Click += (_, _) => { o["done"] = cb.IsChecked == true; Save(); Render(); };
            var del = IconButton("", "Delete task", () => { items.Remove(o); Save(); Render(); }, 10);
            del.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            _list.Children.Add(Fill(cb, del));
        }
        _count!.Text = $"{items.Count(n => (bool?)n?["done"] != true)} left";
    }
}

// ---------------- Reminders ----------------
internal sealed class RemindersWidget : WidgetContent
{
    readonly StackPanel _list = new() { Spacing = 4 };
    TextBlock? _error;
    JsonArray Items => I.Config["items"] as JsonArray ?? (JsonArray)(I.Config["items"] = new JsonArray());

    public override FrameworkElement Build()
    {
        var root = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } }, RowSpacing = 6 };
        root.Children.Add(Row(8, Glyph("", 14, Th.Muted), T("Reminders", 13, true)));
        var sv = new ScrollViewer { Content = _list };
        Grid.SetRow(sv, 1); root.Children.Add(sv);
        var text = PlainTextBox("", "Remind me to…", false);
        var when = PlainTextBox("", "15m · 2h · 18:30", false);
        when.Width = 110;
        void Add()
        {
            var due = ReminderTime.Parse(when.Text, DateTime.Now);
            if (text.Text.Trim().Length == 0 || due is null) { _error!.Text = due is null ? "Time: 15m, 1h30m or HH:mm" : "Enter what to remind"; return; }
            Items.Add(new JsonObject { ["text"] = text.Text.Trim(), ["due"] = due.Value.ToString("O"), ["fired"] = false });
            text.Text = when.Text = _error!.Text = "";
            Save(); Render();
        }
        text.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Add(); };
        when.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Add(); };
        var input = Fill(text, when);
        ((FrameworkElement)input.Children[0]).Margin = new Thickness(0, 0, 6, 0);
        Grid.SetRow(input, 2); root.Children.Add(input);
        _error = T("", 11, true);
        Grid.SetRow(_error, 3); root.Children.Add(_error);
        Render();
        return root;
    }

    static DateTime Due(JsonNode? n) => DateTime.TryParse((string?)n?["due"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MaxValue;

    void Render()
    {
        _list.Children.Clear();
        var items = Items;
        foreach (var n in items.OrderBy(Due).ToList())
        {
            if (n is not JsonObject o) continue;
            var fired = (bool?)o["fired"] ?? false;
            var d = Due(o);
            var when = d.Date == DateTime.Today ? d.ToString("t", CultureInfo.CurrentCulture) : d.ToString("ddd t", CultureInfo.CurrentCulture);
            var del = IconButton("", "Delete reminder", () => { items.Remove(o); Save(); Render(); }, 10);
            del.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var label = Col(0, T((string?)o["text"] ?? "", 13, fired), T(fired ? "Done · " + when : when, 11, true));
            _list.Children.Add(Fill(label, del));
        }
    }

    public override void Tick(DateTime now)
    {
        var changed = false;
        foreach (var n in Items)
        {
            if (n is not JsonObject o || (bool?)o["fired"] == true || Due(o) > now) continue;
            o["fired"] = true;
            changed = true;
            if (!Toasts.Show("Reminder", (string?)o["text"] ?? "")) _error!.Text = Toasts.Error ?? "";
        }
        if (changed) { Save(); Render(); }
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu() =>
        [Item("Clear finished", () => { foreach (var n in Items.Where(n => (bool?)n?["fired"] == true).ToList()) Items.Remove(n); Save(); Render(); })];
}

// ---------------- Custom ----------------
internal sealed class CustomWidget : WidgetContent
{
    readonly StackPanel _root = new() { Spacing = 4 };
    DateTime _nextRead;
    string? _fileText, _fileError;
    bool _editing;

    public override FrameworkElement Build() { ReadFile(); Render(); return new ScrollViewer { Content = _root }; }

    void ReadFile()
    {
        var path = S("file");
        _nextRead = DateTime.Now.AddSeconds(Math.Max(5, D("refresh", 60)));
        if (path.Length == 0) { _fileText = _fileError = null; return; }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new char[64 * 1024];
            using var r = new StreamReader(fs);
            _fileText = new string(buf, 0, r.ReadBlock(buf, 0, buf.Length));
            _fileError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _fileError = e.Message; }
    }

    void Render()
    {
        _root.Children.Clear();
        if (_editing)
        {
            var box = PlainTextBox(S("text"), "# Title\n- item\n**bold** text", true);
            box.MinHeight = 140;
            box.LostFocus += (_, _) => { I.Config["text"] = box.Text; _editing = false; Save(); Render(); };
            _root.Children.Add(box);
            box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
            return;
        }
        var text = _fileText ?? S("text");
        if (_fileError is not null) _root.Children.Add(T("File: " + _fileError, 11, true));
        if (text.Trim().Length == 0) { _root.Children.Add(T("Right-click → Edit text, or choose a file.", 12, true)); return; }
        foreach (var line in MarkdownLite.Parse(text))
        {
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Th.Foreground,
                FontSize = line.Kind switch { MarkdownLite.Kind.H1 => 24, MarkdownLite.Kind.H2 => 17, _ => 13 },
                FontWeight = line.Kind is MarkdownLite.Kind.H1 or MarkdownLite.Kind.H2 ? FontWeights.SemiBold : FontWeights.Normal };
            if (line.Kind == MarkdownLite.Kind.Bullet) tb.Inlines.Add(new Run { Text = "•  ", Foreground = Th.Accent });
            foreach (var (s, bold) in line.Spans) tb.Inlines.Add(new Run { Text = s, FontWeight = bold ? FontWeights.Bold : tb.FontWeight });
            _root.Children.Add(tb);
        }
    }

    public override void Tick(DateTime now) { if (S("file").Length > 0 && now >= _nextRead) { var old = _fileText; ReadFile(); if (old != _fileText) Render(); } }

    async Task PickAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
        foreach (var e in new[] { ".txt", ".md", ".log", ".csv" }) picker.FileTypeFilter.Add(e);
        if (await picker.PickSingleFileAsync() is { } f) { I.Config["file"] = f.Path; Save(); ReadFile(); Render(); }
    }

    public override IEnumerable<MenuFlyoutItemBase> Menu() =>
    [
        Item("Edit text", () => { _editing = true; Render(); }),
        Item("Show a local file…", () => _ = PickAsync()),
        .. S("file").Length > 0 ? new MenuFlyoutItemBase[] { Item("Stop reading file", () => { I.Config.Remove("file"); Save(); ReadFile(); Render(); }) } : [],
    ];
}
