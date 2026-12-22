using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Themify.Desktop.Runtime;
using static Themify.Desktop.Shell.Native;

namespace Themify.Desktop.Shell;

public static class IslandSpaceMath
{
    public const double CollapsedHeightDip = 44;   // dynamic-island-for-windows kCollapsedHeight
    public const double MarginDip = 8;

    /// <summary>Reserved strip height in physical px: island pill (scaled) + positive Y offset + margin.</summary>
    public static int Height(double sizeScale, int offsetYpx, uint dpi, bool autoDpi)
    {
        var f = autoDpi ? dpi / 96.0 : 1.0;
        return (int)Math.Ceiling(CollapsedHeightDip * sizeScale * f + Math.Max(0, offsetYpx) + MarginDip * dpi / 96.0);
    }

    /// <summary>Top-edge AppBar rectangle on the monitor. 0 height (fullscreen app running) still keeps the bar registered.</summary>
    public static PxRect Rect(PxRect monitor, int height) => new(monitor.Left, monitor.Top, monitor.Right, monitor.Top + Math.Clamp(height, 0, monitor.Height / 4));

    /// <summary>Mod "TargetMonitor": primary | 1..5 (display order) | follow (→ primary; the strip cannot follow the mouse).</summary>
    public static MonitorInfo Pick(IReadOnlyList<MonitorInfo> monitors, string target) =>
        int.TryParse(target, out var n) && n >= 1 && n <= monitors.Count ? monitors.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ElementAt(n - 1)
            : monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
}

/// <summary>
/// Optional invisible top-edge AppBar so maximized windows start below the hosted Dynamic Island.
/// desktop.json → utilities.island.config.reserveSpace (default: on when the island mod is enabled).
/// Mod settings changes are picked up via RegNotifyChangeKeyValue (no polling).
/// </summary>
internal sealed class IslandSpace : IDisposable
{
    const string ModKey = @"Software\Themify\Mods\dynamic-island-for-windows";
    const uint CallbackMsg = WM_APP + 2, ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABE_TOP = 1, ABN_POSCHANGED = 1, ABN_FULLSCREENAPP = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public IntPtr lParam; }
    [DllImport("shell32")] static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA d);
    [DllImport("advapi32")] static extern int RegNotifyChangeKeyValue(IntPtr key, bool subtree, uint filter, IntPtr ev, bool async);

    readonly WndProc _proc;
    IntPtr _hwnd;
    bool _registered, _fullscreen;
    RegistryKey? _watchKey;
    AutoResetEvent? _regEvent;
    RegisteredWaitHandle? _wait;
    public string Status { get; private set; } = "Off";

    public IslandSpace()
    {
        _proc = Proc;
        var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), lpszClassName = "Themify.Desktop.IslandSpace" };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx((uint)WS_EX_TOOLWINDOW, wc.lpszClassName, "", 0x80000000 /*WS_POPUP*/, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        WatchRegistry();
    }

    static bool ModEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(ModKey);
        return k?.GetValue("Enabled") is int v && v != 0;
    }

    public void Update()
    {
        var cfg = DesktopServices.Store?.Current.Utilities.GetValueOrDefault("island")?.Config;
        var modOn = ModEnabled();
        var want = cfg?.GetValueOrDefault("reserveSpace") is JsonValue v && v.TryGetValue<bool>(out var b) ? b && modOn : modOn;
        using var s = Registry.CurrentUser.OpenSubKey(ModKey + @"\Settings");
        var position = s?.GetValue("Appearance.Position") as string ?? "top-center";
        if (!position.StartsWith("top", StringComparison.Ordinal)) want = false;
        if (!want) { Remove(); Status = modOn ? "Off" : "Off (island mod not enabled)"; return; }

        var monitors = Monitors();
        var mon = IslandSpaceMath.Pick(monitors, s?.GetValue("Appearance.TargetMonitor") as string ?? "primary");
        var scale = double.TryParse(s?.GetValue("Appearance.SizeScale") as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var sc) ? sc : 1.0;
        var offY = s?.GetValue("Appearance.OffsetY") is int oy ? oy : 0;
        var autoDpi = s?.GetValue("Appearance.AutoDpiScale") is not int ad || ad != 0;
        var h = _fullscreen ? 0 : IslandSpaceMath.Height(scale, offY, mon.Dpi, autoDpi);

        var d = Data();
        if (!_registered) { _registered = SHAppBarMessage(ABM_NEW, ref d) != 0; if (!_registered) { Status = "Failed: ABM_NEW refused"; return; } }
        var r = IslandSpaceMath.Rect(mon.Bounds, h);
        d.uEdge = ABE_TOP;
        d.rc = new RECT { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
        SHAppBarMessage(ABM_QUERYPOS, ref d);
        d.rc.Bottom = d.rc.Top + r.Height;   // the shell may move our top below another top bar; keep our height
        SHAppBarMessage(ABM_SETPOS, ref d);
        Status = _fullscreen ? "Paused (fullscreen app)" : $"Reserving {r.Height}px on {mon.Name}";
    }

    APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd, uCallbackMessage = CallbackMsg };

    void Remove()
    {
        if (!_registered) return;
        var d = Data();
        SHAppBarMessage(ABM_REMOVE, ref d);
        _registered = false;
    }

    IntPtr Proc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        if (msg == CallbackMsg)
        {
            if ((uint)w == ABN_FULLSCREENAPP) { _fullscreen = l != 0; Update(); }
            else if ((uint)w == ABN_POSCHANGED) Update();
            return 0;
        }
        if (msg == 0x007E /*WM_DISPLAYCHANGE*/ || msg == 0x02E0 /*WM_DPICHANGED*/) Update();
        return DefWindowProc(h, msg, w, l);
    }

    void WatchRegistry()
    {
        _watchKey = Registry.CurrentUser.CreateSubKey(ModKey);
        _regEvent = new AutoResetEvent(false);
        Arm();
        _wait = ThreadPool.RegisterWaitForSingleObject(_regEvent, (_, _) => { Arm(); DesktopServices.Post(Update); }, null, -1, false);
    }

    void Arm() => RegNotifyChangeKeyValue(_watchKey!.Handle.DangerousGetHandle(), true, 4 /*REG_NOTIFY_CHANGE_LAST_SET*/ | 1, _regEvent!.SafeWaitHandle.DangerousGetHandle(), true);

    public void Dispose()
    {
        Remove();
        _wait?.Unregister(null);
        _watchKey?.Dispose();
        DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
    }
}
