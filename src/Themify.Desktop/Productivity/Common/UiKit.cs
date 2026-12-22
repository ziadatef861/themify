using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace Themify.Desktop.Productivity.Common;

/// <summary>Visual preset. "default" = charcoal cards, "midnight" = near-black OLED style. Accent defaults to violet.</summary>
public sealed record Palette(Color Bg, Color Card, Color CardAlt, Color Text, Color Sub, Color Accent, Color Border)
{
    public static readonly string[] Presets = { "default", "midnight" };

    public static Palette For(string? preset, string? accentHex)
    {
        var accent = Ui.Hex(accentHex) ?? Ui.Hex("#8B5CF6")!.Value;
        return preset == "midnight"
            ? new(Ui.Hex("#0A0A0B")!.Value, Ui.Hex("#151517")!.Value, Ui.Hex("#1E1E21")!.Value, Colors.White, Ui.Hex("#8A8A93")!.Value, accent, Ui.Hex("#1FFFFFFF")!.Value)
            : new(Ui.Hex("#1C1C1E")!.Value, Ui.Hex("#262629")!.Value, Ui.Hex("#303034")!.Value, Ui.Hex("#F4F4F5")!.Value, Ui.Hex("#A1A1AA")!.Value, accent, Ui.Hex("#2EFFFFFF")!.Value);
    }
}

public static class Ui
{
    public const string IconFont = "Segoe Fluent Icons,Segoe MDL2 Assets";

    public static Color? Hex(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().TrimStart('#');
        if (s.Length == 6) s = "FF" + s;
        return s.Length == 8 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v) : null;
    }

    public static SolidColorBrush B(Color c) => new(c);

    public static TextBlock Txt(string text, double size, Color color, bool bold = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = B(color), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping = wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public static FontIcon Icon(string glyph, double size, Color color) => new() { Glyph = glyph, FontSize = size, FontFamily = new FontFamily(IconFont), Foreground = B(color) };

    /// <summary>Icon-only button; name is announced by screen readers and shown as tooltip.</summary>
    public static Button IconButton(string glyph, string name, Palette p, Action onClick, double size = 14)
    {
        var b = new Button
        {
            Content = Icon(glyph, size, p.Text), Padding = new Thickness(8), MinWidth = 0, MinHeight = 0,
            Background = B(Colors.Transparent), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8),
        };
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, name);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static Button Action(string text, Palette p, Action onClick, bool primary = false)
    {
        var b = new Button
        {
            Content = text, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 6, 14, 6),
            Background = B(primary ? p.Accent : p.CardAlt), Foreground = B(primary ? Colors.White : p.Text), BorderThickness = new Thickness(0),
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    public static Border Card(UIElement child, Palette p, double pad = 12, bool alt = false) => new()
    {
        Child = child, Background = B(alt ? p.CardAlt : p.Card), CornerRadius = new CornerRadius(14), Padding = new Thickness(pad),
        BorderBrush = B(p.Border), BorderThickness = new Thickness(1),
    };

    public static StackPanel Row(double spacing, params UIElement[] children)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static StackPanel Col(double spacing, params UIElement[] children)
    {
        var s = new StackPanel { Spacing = spacing };
        foreach (var c in children) s.Children.Add(c);
        return s;
    }

    public static T Named<T>(this T e, string name) where T : DependencyObject { AutomationProperties.SetName(e, name); return e; }
}

/// <summary>Borderless rounded dark window, hidden from Alt+Tab by default, sized in DIPs.</summary>
public class ThemedWindow : Window
{
    public IntPtr Hwnd { get; }
    public Palette P { get; protected set; }
    protected OverlappedPresenter Presenter { get; }
    public bool IsShown { get; private set; }

    protected ThemedWindow(string title, Palette p, double widthDip, double heightDip, bool topmost, bool showInSwitchers = false)
    {
        P = p;
        Title = title;
        Hwnd = WindowNative.GetWindowHandle(this);
        Presenter = OverlappedPresenter.Create();
        Presenter.SetBorderAndTitleBar(false, false);
        Presenter.IsResizable = false;
        Presenter.IsMaximizable = false;
        Presenter.IsMinimizable = false;
        Presenter.IsAlwaysOnTop = topmost;
        AppWindow.SetPresenter(Presenter);
        AppWindow.IsShownInSwitchers = showInSwitchers;
        AppWindow.Title = title;
        int round = 2; // DWMWCP_ROUND
        Native.DwmSetWindowAttribute(Hwnd, 33, ref round, sizeof(int));
        ResizeDip(widthDip, heightDip);
        AppWindow.Closing += (_, e) => { e.Cancel = !AllowClose; if (e.Cancel) Hide(); };
    }

    /// <summary>When false (default) the close button/Alt+F4 hides instead of destroying, so the utility can reuse the window.</summary>
    public bool AllowClose { get; set; }

    public double Scale => Math.Max(1, Native.GetDpiForWindow(Hwnd)) / 96.0;
    public void ResizeDip(double w, double h) => AppWindow.Resize(new SizeInt32((int)Math.Round(w * Scale), (int)Math.Round(h * Scale)));

    public void ShowAt(PointInt32? physicalPos = null, bool activate = true)
    {
        if (physicalPos is { } pos) AppWindow.Move(pos);
        if (activate) { AppWindow.Show(true); Activate(); }
        else AppWindow.Show(false);
        IsShown = true;
        OnShownChanged(true);
    }

    public void Hide()
    {
        AppWindow.Hide();
        IsShown = false;
        OnShownChanged(false);
    }

    public void CloseForGood() { AllowClose = true; Close(); IsShown = false; }

    protected virtual void OnShownChanged(bool shown) { }
    protected virtual void OnEscape() => Hide();

    /// <summary>Call from PointerPressed on a header to move the borderless window.</summary>
    public void BeginDrag()
    {
        Native.ReleaseCapture();
        Native.SendMessage(Hwnd, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
    }

    public FrameworkElement MakeDragHandle(FrameworkElement e)
    {
        e.PointerPressed += (_, a) => { if (a.GetCurrentPoint(e).Properties.IsLeftButtonPressed) BeginDrag(); };
        return e;
    }

    /// <summary>Root container: themed background, dark controls, Esc hides.</summary>
    protected Grid MakeRoot()
    {
        var g = new Grid { Background = Ui.B(P.Bg), RequestedTheme = ElementTheme.Dark };
        g.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; OnEscape(); } };
        return g;
    }

    /// <summary>Work area (physical px) of the monitor under the cursor.</summary>
    internal static Native.RECT WorkAreaAtCursor()
    {
        Native.GetCursorPos(out var pt);
        return Native.MonitorAt(pt).rcWork;
    }
}
