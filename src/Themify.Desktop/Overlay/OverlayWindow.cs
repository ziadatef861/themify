using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Themify.Desktop.Productivity.Common;
using Windows.Foundation;
using Windows.Graphics;

namespace Themify.Desktop.Overlay;

internal sealed class OverlayWindow : ThemedWindow
{
    private readonly Grid _root;
    private readonly StackPanel _panel = new();
    private string _layout = OverlayLayout.Compact, _corner = "topRight";
    private int _offsetX, _offsetY;
    private Size _lastSize;

    public OverlayWindow(Palette p) : base("Themify Performance Overlay", p, 300, 40, topmost: true)
    {
        _root = MakeRoot();
        _root.Background = Ui.B(P.Bg);
        _root.Padding = new Thickness(12, 8, 12, 8);
        _root.Children.Add(_panel);
        Content = _root;
        var ex = (long)Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, (IntPtr)(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
    }

    public void Configure(string corner, int offsetX, int offsetY, double opacity, bool clickThrough, bool topmost)
    {
        (_corner, _offsetX, _offsetY) = (corner, offsetX, offsetY);
        Presenter.IsAlwaysOnTop = topmost;
        var ex = (long)Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_LAYERED;
        ex = clickThrough ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT;
        Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, (IntPtr)ex);
        Native.SetLayeredWindowAttributes(Hwnd, 0, (byte)Math.Round(Math.Clamp(opacity, 0.2, 1) * 255), Native.LWA_ALPHA);
        Place();
    }

    public void Update(MetricSnapshot s, string layout, bool showFps)
    {
        _layout = layout;
        bool horizontal = layout != OverlayLayout.Expanded;
        _panel.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
        _panel.Spacing = horizontal ? 14 : 3;
        _panel.Children.Clear();
        var size = layout == OverlayLayout.Strip ? 12 : 13;
        foreach (var (label, value) in OverlayLayout.Lines(s, layout, showFps))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var l = Ui.Txt(label, size, P.Sub);
            if (!horizontal) l.Width = 70;
            row.Children.Add(l);
            row.Children.Add(Ui.Txt(value, size, label == "FPS" ? P.Accent : P.Text, bold: true));
            _panel.Children.Add(row);
        }
        _root.Padding = layout == OverlayLayout.Strip ? new Thickness(10, 3, 10, 3) : new Thickness(12, 8, 12, 8);
        _root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var d = _root.DesiredSize;
        if (Math.Abs(d.Width - _lastSize.Width) > 2 || Math.Abs(d.Height - _lastSize.Height) > 1)
        {
            _lastSize = d;
            ResizeDip(Math.Ceiling(d.Width) + 2, Math.Ceiling(d.Height) + 2);
            Place();
        }
    }

    private void Place()
    {
        var mon = Native.MonitorAt(new Native.POINT()).rcMonitor; // primary monitor: games run there by default
        var sz = AppWindow.Size;
        int m = (int)(12 * Scale), ox = (int)(_offsetX * Scale), oy = (int)(_offsetY * Scale);
        int x = _corner.EndsWith("Left", StringComparison.OrdinalIgnoreCase) ? mon.Left + m + ox : mon.Right - sz.Width - m - ox;
        int y = _corner.StartsWith("bottom", StringComparison.OrdinalIgnoreCase) ? mon.Bottom - sz.Height - m - oy : mon.Top + m + oy;
        if (_layout == OverlayLayout.Strip && _corner.StartsWith("top")) y = mon.Top + oy; // strip hugs the edge
        AppWindow.Move(new PointInt32(x, y));
    }

    protected override void OnEscape() { }
}
