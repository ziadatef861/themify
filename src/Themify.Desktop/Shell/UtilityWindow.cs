using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Themify.Desktop.Runtime;
using System.Runtime.InteropServices.WindowsRuntime;
using static Themify.Desktop.Shell.Native;

namespace Themify.Desktop.Shell;

public enum WindowLayer { Normal, Topmost, Desktop }

/// <summary>
/// Shared window for utilities: borderless, tool window (no taskbar/Alt-Tab), optional topmost or desktop-level
/// (kept bottom-most behind normal windows), click-through, opacity, acrylic backdrop, DWM rounded corners,
/// drag-to-move with grid snap and per-monitor placement in physical pixels.
/// </summary>
public class UtilityWindow : Window
{
    public IntPtr Hwnd { get; }
    WindowLayer _layer;
    readonly SubclassProc _subclass;   // kept alive for the native subclass
    bool _dragging;
    POINT _dragStart;
    RECT _winStart;

    static readonly List<WeakReference<UtilityWindow>> Open = [];

    /// <summary>Diagnostics ("snapshot" pipe command): renders every visible utility window's XAML to PNG, works while the session is locked.</summary>
    public static async Task SnapshotAllAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        var n = 0;
        foreach (var w in Open.Select(r => r.TryGetTarget(out var x) ? x : null).OfType<UtilityWindow>().Where(w => w.AppWindow?.IsVisible == true).ToList())
        {
            try
            {
                if (w.Content is not UIElement root) continue;
                var rtb = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                await rtb.RenderAsync(root);
                var px = (await rtb.GetPixelsAsync()).ToArray();
                using var fs = File.Create(Path.Combine(dir, $"{++n:00}-{w.Title.Replace(' ', '_')}.png"));
                var enc = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, fs.AsRandomAccessStream());
                enc.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96, 96, px);
                await enc.FlushAsync();
            }
            catch (Exception e) { Log.Error("snapshot " + w.Title, e); }
        }
        Log.Info($"snapshot: {n} windows → {dir}");
    }

    public UtilityWindow(string title, WindowLayer layer = WindowLayer.Normal)
    {
        Open.RemoveAll(r => !r.TryGetTarget(out _));
        Open.Add(new WeakReference<UtilityWindow>(this));
        Title = title;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(false, false);
            p.IsResizable = p.IsMaximizable = p.IsMinimizable = false;
        }
        AppWindow.IsShownInSwitchers = false;
        var ex = GetWindowLongPtr(Hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(Hwnd, GWL_EXSTYLE, (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
        var round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(Hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref round, sizeof(int));
        _subclass = SubclassWndProc;
        SetWindowSubclass(Hwnd, _subclass, 1, 0);
        SetLayer(layer);
    }

    public bool Acrylic { set => SystemBackdrop = value ? new DesktopAcrylicBackdrop() : null; }

    public void SetLayer(WindowLayer layer)
    {
        _layer = layer;
        if (AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = layer == WindowLayer.Topmost;
        if (layer == WindowLayer.Desktop) SetWindowPos(Hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetClickThrough(bool on)
    {
        var ex = GetWindowLongPtr(Hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(Hwnd, GWL_EXSTYLE, on ? ex | WS_EX_TRANSPARENT | WS_EX_LAYERED : ex & ~WS_EX_TRANSPARENT);
        if (on) SetLayeredWindowAttributes(Hwnd, 0, _alpha, 2);
    }

    byte _alpha = 255;
    public void SetOpacity(double opacity)
    {
        _alpha = (byte)Math.Clamp(Math.Round(opacity * 255), 25, 255);
        var ex = GetWindowLongPtr(Hwnd, GWL_EXSTYLE);
        if (_alpha < 255 || (ex & WS_EX_TRANSPARENT) != 0)
        {
            SetWindowLongPtr(Hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
            SetLayeredWindowAttributes(Hwnd, 0, _alpha, 2 /*LWA_ALPHA*/);
        }
        else SetWindowLongPtr(Hwnd, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
    }

    public void Place(Placement p)
    {
        var r = PlacementMath.Resolve(p, Monitors());
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(r.Left, r.Top, r.Width, r.Height));
    }

    public Placement CapturePlacement(double widthDip, double heightDip)
    {
        GetWindowRect(Hwnd, out var r);
        return PlacementMath.Capture(ToPx(r), Monitors(), widthDip, heightDip);
    }

    public double Scale => GetDpiForWindow(Hwnd) / 96.0;

    public void ShowNoActivate()
    {
        AppWindow.Show(false);
        if (_layer == WindowLayer.Desktop) SetLayer(WindowLayer.Desktop);
    }

    /// <summary>Drag the window by <paramref name="handle"/>; position snaps to a <paramref name="gridDip"/> grid in the work area.</summary>
    public void EnableDrag(UIElement handle, double gridDip, Action moved)
    {
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            _dragging = handle.CapturePointer(e.Pointer);
            GetCursorPos(out _dragStart);
            GetWindowRect(Hwnd, out _winStart);
        };
        handle.PointerMoved += (_, _) =>
        {
            if (!_dragging) return;
            GetCursorPos(out var c);
            int x = _winStart.Left + c.X - _dragStart.X, y = _winStart.Top + c.Y - _dragStart.Y;
            var mon = Monitors().FirstOrDefault(m => m.Bounds.Contains(c.X, c.Y));
            if (mon is not null)
            {
                var grid = PlacementMath.Scale(gridDip, mon.Dpi);
                x = PlacementMath.Snap(x, mon.Work.Left, grid);
                y = PlacementMath.Snap(y, mon.Work.Top, grid);
            }
            SetWindowPos(Hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        };
        void End(object s, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            handle.ReleasePointerCaptures();
            GetWindowRect(Hwnd, out var r);
            if (r.Left != _winStart.Left || r.Top != _winStart.Top) moved();
        }
        handle.PointerReleased += End;
        handle.PointerCaptureLost += (s, e) => _dragging = false;
    }

    IntPtr SubclassWndProc(IntPtr h, uint msg, IntPtr w, IntPtr l, UIntPtr id, UIntPtr data)
    {
        if (msg == WM_WINDOWPOSCHANGING && _layer == WindowLayer.Desktop)
        {
            // pin desktop-level windows to the bottom of the z-order whatever activates them
            unsafe
            {
                var wp = (WINDOWPOS*)l;
                wp->hwndInsertAfter = HWND_BOTTOM;
                wp->flags &= ~SWP_NOZORDER;
            }
        }
        return DefSubclassProc(h, msg, w, l);
    }

    public static SolidColorBrush Brush(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6) hex = "FF" + hex;
        var v = Convert.ToUInt32(hex, 16);
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v));
    }
}
