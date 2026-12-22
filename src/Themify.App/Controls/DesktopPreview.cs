using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Themify.App.Services;
using Themify.Core.Model;
using Windows.UI;
using Colors = Microsoft.UI.Colors;

namespace Themify.App.Controls;

/// <summary>
/// XAML-rendered desktop for a ThemeDocument. Surfaces are styled from the theme's component configs
/// (colors, transparency, corner radius and preset names). Not a screenshot: it is an interpretation of the theme.
/// </summary>
public sealed class DesktopPreview : UserControl
{
    const double W = 960, H = 540;
    static readonly Dictionary<(string, int), BitmapImage> ImageCache = new();

    readonly Canvas _canvas = new() { Width = W, Height = H };
    readonly Viewbox _box = new() { Stretch = Stretch.Uniform };
    ThemeDocument? _theme;
    string? _selected;

    public bool Interactive { get; set; }
    public bool Thumbnail { get; set; }
    /// <summary>Dims the desktop so the selected component stands out (preset thumbnails).</summary>
    public bool Focus { get; set; }
    /// <summary>Monitor-scoped override to render instead of base components (device name), if any.</summary>
    public string? MonitorDeviceId { get; set; }
    public event EventHandler<string>? ComponentClicked;

    public DesktopPreview()
    {
        _box.Child = new Border { CornerRadius = new CornerRadius(12), Child = _canvas, Width = W, Height = H };
        Content = _box;
        IsTabStop = false;
        AutomationProperties.SetName(this, "Desktop preview");
        Loaded += (_, _) => { if (_canvas.Children.Count == 0) Render(); };
    }

    public static readonly DependencyProperty ThemeProperty = DependencyProperty.Register(nameof(Theme), typeof(ThemeDocument),
        typeof(DesktopPreview), new PropertyMetadata(null, (d, e) => { var p = (DesktopPreview)d; p._theme = e.NewValue as ThemeDocument; p.Render(); }));
    public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(nameof(Selected), typeof(string),
        typeof(DesktopPreview), new PropertyMetadata(null, (d, e) => { var p = (DesktopPreview)d; p._selected = e.NewValue as string; p.Render(); }));

    public ThemeDocument? Theme { get => (ThemeDocument?)GetValue(ThemeProperty); set => SetValue(ThemeProperty, value); }
    public string? Selected { get => (string?)GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    /// <summary>Re-render after the theme object was mutated in place.</summary>
    public void Refresh() => Render();

    ComponentConfig? Cfg(string id)
    {
        if (_theme is null) return null;
        ComponentConfig? baseCfg = _theme.Components.TryGetValue(id, out var c) ? c : null;
        var ov = MonitorDeviceId is null ? null : _theme.MonitorOverrides.FirstOrDefault(m => m.MonitorDeviceId == MonitorDeviceId);
        if (ov is not null && ov.Components.TryGetValue(id, out var oc))
        {
            var merged = new ComponentConfig { PresetId = oc.PresetId ?? baseCfg?.PresetId };
            foreach (var kv in baseCfg?.Properties ?? new()) merged.Properties[kv.Key] = kv.Value;
            foreach (var kv in oc.Properties) merged.Properties[kv.Key] = kv.Value;
            return merged;
        }
        return baseCfg;
    }

    bool Has(string id) => Cfg(id) is not null;

    sealed record Look(Color Bg, Color Fg, double Opacity, double Radius, bool Floating);

    Look Style(string id, Color defaultBg)
    {
        var cfg = Cfg(id);
        var bg = defaultBg;
        double opacity = 0.92, radius = id is ComponentIds.Taskbar ? 0 : 10;
        bool floating = false;
        if (cfg is not null)
        {
            var words = new List<string>();
            if (cfg.PresetId is { } pid) words.Add((AppServices.Presets?.Find(pid)?.DisplayName ?? pid).ToLowerInvariant());
            foreach (var (k, v) in cfg.Properties)
            {
                var key = k.ToLowerInvariant();
                Scan(v, key, words, ref bg, ref opacity, ref radius, ref floating);
            }
            var all = string.Join(' ', words);
            if (all.Contains("light") || all.Contains("white")) bg = Color.FromArgb(255, 0xF3, 0xF3, 0xF5);
            if (all.Contains("black") || all.Contains("dark") || all.Contains("oled")) bg = Color.FromArgb(255, 0x0B, 0x0B, 0x0D);
            if (all.Contains("transparent") || all.Contains("glass") || all.Contains("translucent") || all.Contains("acrylic")
                || all.Contains("mica") || all.Contains("blur") || all.Contains("frost")) opacity = Math.Min(opacity, 0.55);
            if (all.Contains("dock") || all.Contains("float") || all.Contains("island") || all.Contains("capsule") || all.Contains("pill"))
                floating = true;
            if (all.Contains("round")) radius = Math.Max(radius, 14);
            if (all.Contains("square") || all.Contains("sharp")) radius = 0;
        }
        var lum = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        var fg = lum > 150 ? Color.FromArgb(255, 0x18, 0x18, 0x1C) : Color.FromArgb(255, 0xF4, 0xF4, 0xF6);
        return new Look(bg, fg, opacity, radius, floating);
    }

    static void Scan(JsonNode? v, string key, List<string> words, ref Color bg, ref double opacity, ref double radius, ref bool floating)
    {
        switch (v)
        {
            case JsonValue jv when jv.TryGetValue<string>(out var s):
                if (Accent.Parse(s) is { } col && s.TrimStart().StartsWith('#')) { if (key.Contains("color") || key.Contains("background") || key.Contains("tint") || bg.A == 255) bg = Color.FromArgb(255, col.R, col.G, col.B); }
                else words.Add(s.ToLowerInvariant());
                words.Add(key);
                foreach (var m in System.Text.RegularExpressions.Regex.Matches(s, @"#[0-9A-Fa-f]{6}\b").Take(1))
                    if (Accent.Parse(m.Value) is { } c2 && (key.Contains("style") || key.Contains("background"))) bg = c2;
                break;
            case JsonValue jv when jv.TryGetValue<double>(out var d):
                if (key.Contains("radius") || key.Contains("corner")) radius = Math.Clamp(d, 0, 24);
                else if (key.Contains("opacity") || key.Contains("transparen") || key.Contains("alpha"))
                    opacity = Math.Clamp(d > 1 ? (d > 100 ? d / 255 : d / 100) : d, 0.25, 1);
                break;
            case JsonValue jv when jv.TryGetValue<bool>(out var b):
                if (b && (key.Contains("transparen") || key.Contains("blur") || key.Contains("acrylic") || key.Contains("translucen"))) opacity = Math.Min(opacity, 0.55);
                if (b && (key.Contains("dock") || key.Contains("float") || key.Contains("center"))) floating = true;
                break;
            case JsonArray arr:
                foreach (var item in arr.Take(12)) Scan(item, key, words, ref bg, ref opacity, ref radius, ref floating);
                break;
            case JsonObject obj:
                foreach (var (k, inner) in obj) Scan(inner, key + "." + k.ToLowerInvariant(), words, ref bg, ref opacity, ref radius, ref floating);
                break;
        }
    }

    void Render()
    {
        _canvas.Children.Clear();
        var accent = ((SolidColorBrush)Application.Current.Resources["TfAccentBrush"]).Color;
        if (Cfg(ComponentIds.Colors) is { } colors)
            foreach (var v in colors.Properties.Values)
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.StartsWith('#') && Accent.Parse(s) is { } ac) { accent = ac; break; }
        bool light = Cfg(ComponentIds.Colors)?.Properties.Any(kv => kv.Key.Contains("UsesLightTheme", StringComparison.OrdinalIgnoreCase)
            && kv.Value is JsonValue v && v.TryGetValue<bool>(out var b) && b) == true;
        var surface = light ? Color.FromArgb(255, 0xF2, 0xF2, 0xF5) : Color.FromArgb(255, 0x1C, 0x1C, 0x21);

        // Wallpaper
        var wp = WallpaperPath();
        UIElement wall = wp is not null
            ? new Image { Source = Load(wp, Thumbnail ? 480 : 1280), Stretch = Stretch.UniformToFill, Width = W, Height = H }
            : new Border
            {
                Width = W, Height = H,
                Background = new LinearGradientBrush
                {
                    StartPoint = new(0, 0), EndPoint = new(1, 1),
                    GradientStops = { new GradientStop { Color = Color.FromArgb(255, 0x14, 0x12, 0x22), Offset = 0 },
                                      new GradientStop { Color = Color.FromArgb(255, (byte)(accent.R / 3), (byte)(accent.G / 3), (byte)(accent.B / 3)), Offset = 1 } },
                },
            };
        Add(Surface(ComponentIds.Wallpaper, wall, 0, 0, W, H, outline: false));
        if (Focus && _selected is not null)
        {
            var dim = new Border { Width = W, Height = H, Background = new SolidColorBrush(Color.FromArgb(0x99, 0x08, 0x08, 0x0B)), IsHitTestVisible = false };
            _canvas.Children.Add(dim);
        }
        if (_selected == ComponentIds.Colors || (Focus && Has(ComponentIds.Colors)))
        {
            var mode = Cfg(ComponentIds.Colors)?.Properties.Keys.Any(k => k.Contains("UsesLightTheme", StringComparison.OrdinalIgnoreCase)) == true ? (light ? "Light mode" : "Dark mode") : Accent.ToHex(accent);
            var swatch = new StackPanel
            {
                Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Border { Width = 120, Height = 120, CornerRadius = new CornerRadius(60), HorizontalAlignment = HorizontalAlignment.Center,
                        Background = new SolidColorBrush(mode.EndsWith("mode") ? surface : accent),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, 255, 255, 255)), BorderThickness = new Thickness(3) },
                    new TextBlock { Text = mode, FontSize = 28, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center },
                },
            };
            var host = new Grid { Width = W, Height = H - 60, Children = { swatch } };
            Add(Surface(ComponentIds.Colors, host, 0, 0, W, H - 60, outline: false));
        }

        // Desktop icons
        if (Has(ComponentIds.DesktopIcons) || _selected is ComponentIds.DesktopIcons or ComponentIds.Desktop)
        {
            var deskIcons = new StackPanel { Spacing = 14 };
            foreach (var g in new[] { "", "", "" })
                deskIcons.Children.Add(new Border
                {
                    Width = 44, Height = 44, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)),
                    Child = new FontIcon { Glyph = g, FontSize = 20, Foreground = new SolidColorBrush(Colors.White) },
                });
            Add(Surface(ComponentIds.DesktopIcons, deskIcons, 18, 18, 44, 160));
        }

        // Widgets
        if (Has(ComponentIds.Widgets) || _selected == ComponentIds.Widgets)
        {
            var l = Style(ComponentIds.Widgets, surface);
            Add(Surface(ComponentIds.Widgets, Panel(l, new StackPanel
            {
                Padding = new Thickness(16), Spacing = 2,
                Children =
                {
                    Text(DateTime.Now.ToString("HH:mm"), 44, l.Fg, FontWeights.SemiBold),
                    Text(DateTime.Now.ToString("dddd, d MMMM"), 13, Dim(l.Fg)),
                },
            }), 80, 30, 230, 120));
        }

        // Window (windows = frame/title bar, explorer = body)
        bool showWindow = Has(ComponentIds.Windows) || Has(ComponentIds.Explorer) || _selected is ComponentIds.Windows or ComponentIds.Explorer || !Thumbnail;
        if (showWindow)
        {
            var frame = Style(ComponentIds.Windows, Color.FromArgb(255, 0x20, 0x20, 0x26));
            var body = Style(ComponentIds.Explorer, Color.FromArgb(255, 0x19, 0x19, 0x1E));
            var title = new Grid { Height = 34 };
            title.Children.Add(Text("  File Explorer", 12, frame.Fg));
            var caps = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 18, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
            foreach (var g in new[] { "", "", "" }) caps.Children.Add(new FontIcon { Glyph = g, FontSize = 10, Foreground = new SolidColorBrush(frame.Fg) });
            title.Children.Add(caps);
            Add(Surface(ComponentIds.Windows, Panel(frame, title, radiusOverride: new CornerRadius(frame.Radius, frame.Radius, 0, 0)), 330, 70, 430, 34));
            var bodyGrid = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(110) }, new ColumnDefinition() } };
            var nav = new StackPanel { Padding = new Thickness(10), Spacing = 8 };
            foreach (var s in new[] { "Home", "Gallery", "Desktop", "Documents", "Pictures" }) nav.Children.Add(Text(s, 11, Dim(body.Fg)));
            bodyGrid.Children.Add(nav);
            var files = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 70, ItemHeight = 64, Margin = new Thickness(8) };
            for (int i = 0; i < 8; i++)
                files.Children.Add(new FontIcon { Glyph = "", FontSize = 26, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0xB9, 0x4A)) });
            Grid.SetColumn(files, 1);
            bodyGrid.Children.Add(files);
            Add(Surface(ComponentIds.Explorer, Panel(body, bodyGrid, radiusOverride: new CornerRadius(0, 0, frame.Radius, frame.Radius)), 330, 104, 430, 220));
        }

        // Context menu
        if (Has(ComponentIds.ContextMenu) || _selected == ComponentIds.ContextMenu)
        {
            var l = Style(ComponentIds.ContextMenu, Color.FromArgb(255, 0x24, 0x24, 0x2B));
            var items = new StackPanel { Padding = new Thickness(6), Spacing = 2 };
            foreach (var s in new[] { "View", "Sort by", "Refresh", "New", "Personalize" })
                items.Children.Add(new Border { Padding = new Thickness(10, 5, 10, 5), CornerRadius = new CornerRadius(4), Child = Text(s, 12, l.Fg) });
            Add(Surface(ComponentIds.ContextMenu, Panel(l, items), 600, 230, 150, 150));
        }

        // Start menu
        if (Has(ComponentIds.StartMenu) || _selected == ComponentIds.StartMenu)
        {
            var l = Style(ComponentIds.StartMenu, surface);
            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 56, ItemHeight = 56, Margin = new Thickness(16, 52, 16, 16) };
            for (int i = 0; i < 12; i++)
                grid.Children.Add(new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromArgb(0xC0, accent.R, accent.G, accent.B)) });
            var g = new Grid();
            g.Children.Add(new Border
            {
                Margin = new Thickness(16), Height = 28, VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Color.FromArgb(0x30, l.Fg.R, l.Fg.G, l.Fg.B)), Child = Text("   Search", 11, Dim(l.Fg)),
            });
            g.Children.Add(grid);
            Add(Surface(ComponentIds.StartMenu, Panel(l, g), 330, 150, 340, 330));
        }

        // Notification center + quick settings
        if (Has(ComponentIds.NotificationCenter) || Has(ComponentIds.Notifications) || _selected is ComponentIds.NotificationCenter or ComponentIds.Notifications)
        {
            var id = Has(ComponentIds.Notifications) && !Has(ComponentIds.NotificationCenter) ? ComponentIds.Notifications : ComponentIds.NotificationCenter;
            var l = Style(id, surface);
            var st = new StackPanel { Padding = new Thickness(14), Spacing = 10, Children = { Text("Notifications", 13, l.Fg, FontWeights.SemiBold) } };
            foreach (var (t, m) in new[] { ("Themify", "Theme ready to preview"), ("Calendar", "Design review · 14:00") })
                st.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(Math.Max(4, l.Radius - 4)), Padding = new Thickness(10),
                    Background = new SolidColorBrush(Color.FromArgb(0x22, l.Fg.R, l.Fg.G, l.Fg.B)),
                    Child = new StackPanel { Children = { Text(t, 11, l.Fg, FontWeights.SemiBold), Text(m, 10, Dim(l.Fg)) } },
                });
            Add(Surface(id, Panel(l, st), 770, 40, 175, 250));
        }
        if (Has(ComponentIds.QuickSettings) || _selected == ComponentIds.QuickSettings)
        {
            var l = Style(ComponentIds.QuickSettings, surface);
            var tiles = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 50, ItemHeight = 40, Margin = new Thickness(12) };
            foreach (var g in new[] { "", "", "", "", "", "" })
                tiles.Children.Add(new Border
                {
                    Width = 42, Height = 32, CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(0x30, l.Fg.R, l.Fg.G, l.Fg.B)),
                    Child = new FontIcon { Glyph = g, FontSize = 13, Foreground = new SolidColorBrush(l.Fg) },
                });
            Add(Surface(ComponentIds.QuickSettings, Panel(l, tiles), 770, 300, 175, 130));
        }

        // Runtime utilities (other than island/dock/widgets/notifications) as floating chips
        double chipY = 300;
        foreach (var u in new[] { ComponentIds.Launcher, ComponentIds.Clipboard, ComponentIds.Shelf, ComponentIds.Overlay, ComponentIds.Media, ComponentIds.Productivity })
        {
            if (!Has(u) && _selected != u) continue;
            var l = Style(u, surface);
            var meta = Components.Get(u);
            Add(Surface(u, Panel(l, new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                Children = { new FontIcon { Glyph = meta.Glyph, FontSize = 13, Foreground = new SolidColorBrush(l.Fg) }, Text(meta.Name, 11, l.Fg) },
            }), 18, chipY, 140, 32));
            chipY += 40;
        }

        // Taskbar (or floating dock)
        var tb = Style(ComponentIds.Taskbar, Color.FromArgb(255, 0x16, 0x16, 0x1A));
        bool dock = Has(ComponentIds.Dock) || _selected == ComponentIds.Dock;
        var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        icons.Children.Add(new FontIcon { Glyph = "", FontSize = 18, Foreground = new SolidColorBrush(accent) });
        foreach (var g in new[] { "", "", "", "", "" })
            icons.Children.Add(new FontIcon { Glyph = g, FontSize = 16, Foreground = new SolidColorBrush(tb.Fg) });
        if (tb.Floating && !dock)
            Add(Surface(ComponentIds.Taskbar, Panel(tb, icons, radiusOverride: new CornerRadius(Math.Max(tb.Radius, 12))), 300, H - 54, 360, 44));
        else
            Add(Surface(ComponentIds.Taskbar, Panel(tb, new Grid
            {
                Children =
                {
                    icons,
                    new TextBlock { Text = DateTime.Now.ToString("HH:mm"), FontSize = 11, Foreground = new SolidColorBrush(tb.Fg), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) },
                },
            }, radiusOverride: new CornerRadius(0)), 0, H - 42, W, 42));
        if (dock)
        {
            var l = Style(ComponentIds.Dock, Color.FromArgb(255, 0x22, 0x22, 0x28));
            var d = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            foreach (var (i, s) in new[] { 30, 34, 40, 34, 30 }.Select((s, i) => (i, s)))
                d.Children.Add(new Border { Width = s, Height = s, CornerRadius = new CornerRadius(s / 4), VerticalAlignment = VerticalAlignment.Bottom, Background = new SolidColorBrush(i == 2 ? accent : Color.FromArgb(0xB0, l.Fg.R, l.Fg.G, l.Fg.B)) });
            Add(Surface(ComponentIds.Dock, Panel(l, d, radiusOverride: new CornerRadius(18)), 340, H - 112, 280, 60));
        }

        // Island
        if (Has(ComponentIds.Island) || _selected == ComponentIds.Island)
        {
            var l = Style(ComponentIds.Island, Color.FromArgb(255, 0, 0, 0));
            var g = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Padding = new Thickness(16, 0, 16, 0) };
            g.Children.Add(Text("Now playing", 12, l.Fg, FontWeights.SemiBold));
            var eq = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            foreach (var h in new[] { 8, 14, 10, 16, 6 }) eq.Children.Add(new Border { Width = 3, Height = h, CornerRadius = new CornerRadius(1.5), Background = new SolidColorBrush(accent) });
            Grid.SetColumn(eq, 1);
            g.Children.Add(eq);
            Add(Surface(ComponentIds.Island, Panel(l, g, radiusOverride: new CornerRadius(18), opacityOverride: 1), 390, 12, 180, 36));
        }

        // Cursor
        if (Has(ComponentIds.Cursors) || _selected == ComponentIds.Cursors)
            Add(Surface(ComponentIds.Cursors, new FontIcon { Glyph = "", FontSize = 22, Foreground = new SolidColorBrush(Colors.White) }, 700, 160, 28, 28));

        // Lock screen covers everything when selected
        if (_selected == ComponentIds.LockScreen)
        {
            var lockGrid = new Grid { Width = W, Height = H, Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)) };
            lockGrid.Children.Add(new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children = { Text(DateTime.Now.ToString("HH:mm"), 96, Colors.White, FontWeights.SemiBold), Text(DateTime.Now.ToString("dddd, d MMMM"), 18, Colors.White) },
            });
            Add(Surface(ComponentIds.LockScreen, lockGrid, 0, 0, W, H));
        }

        // Components without an on-screen surface get an honest label when selected
        if (_selected is ComponentIds.Sounds or ComponentIds.Animations or ComponentIds.Desktop && !Thumbnail)
        {
            var b = new Border
            {
                Padding = new Thickness(12, 6, 12, 6), CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0E, 0x0E, 0x11)),
                Child = Text($"{Components.Name(_selected!)} has no single on-screen surface — it affects the whole desktop.", 12, Colors.White),
            };
            Canvas.SetLeft(b, 18); Canvas.SetTop(b, H - 92);
            _canvas.Children.Add(b);
        }
    }

    string? WallpaperPath()
    {
        foreach (var id in new[] { ComponentIds.Wallpaper, ComponentIds.Desktop })
            if (Cfg(id) is { } c)
                foreach (var v in c.Properties.Values)
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > 3 && Path.IsPathRooted(s) && File.Exists(s))
                        return s;
        return CachedWallpaper ??= Win32.CurrentWallpaper();
    }

    static string? CachedWallpaper;
    static ControlTemplate? BareTemplate;

    static BitmapImage Load(string path, int decode)
    {
        if (!ImageCache.TryGetValue((path, decode), out var img))
            ImageCache[(path, decode)] = img = new BitmapImage(new Uri(path)) { DecodePixelWidth = decode };
        return img;
    }

    static Color Dim(Color c) => Color.FromArgb(0xB8, c.R, c.G, c.B);

    static TextBlock Text(string s, double size, Color fg, Windows.UI.Text.FontWeight? w = null) => new()
    {
        Text = s, FontSize = size, Foreground = new SolidColorBrush(fg), FontWeight = w ?? FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    static Border Panel(Look l, UIElement child, CornerRadius? radiusOverride = null, double? opacityOverride = null) => new()
    {
        Background = new SolidColorBrush(Color.FromArgb((byte)(255 * (opacityOverride ?? l.Opacity)), l.Bg.R, l.Bg.G, l.Bg.B)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255)), BorderThickness = new Thickness(1),
        CornerRadius = radiusOverride ?? new CornerRadius(l.Radius), Child = child,
    };

    UIElement Surface(string id, UIElement content, double x, double y, double w, double h, bool outline = true)
    {
        var selected = _selected == id && outline;
        var frame = new Border
        {
            Width = w, Height = h, Child = content,
            BorderThickness = new Thickness(selected ? 2.5 : 0), Margin = new Thickness(selected ? -2.5 : 0),
            BorderBrush = (Brush)Application.Current.Resources["TfAccentBrush"], CornerRadius = new CornerRadius(12),
        };
        UIElement el = frame;
        if (Interactive)
        {
            var b = new Button
            {
                Content = frame, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = null,
                Template = BareTemplate ??= (ControlTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'><ContentPresenter/></ControlTemplate>"),
                UseSystemFocusVisuals = true,
            };
            AutomationProperties.SetName(b, $"Select {Components.Name(id)}");
            ToolTipService.SetToolTip(b, Components.Name(id));
            b.Click += (_, _) => ComponentClicked?.Invoke(this, id);
            el = b;
        }
        Canvas.SetLeft(el, x);
        Canvas.SetTop(el, y);
        return el;
    }

    void Add(UIElement e) => _canvas.Children.Add(e);
}
