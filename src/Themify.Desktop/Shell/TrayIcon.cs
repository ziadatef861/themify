using System.Runtime.InteropServices;
using static Themify.Desktop.Shell.Native;

namespace Themify.Desktop.Shell;

/// <summary>
/// Shell_NotifyIcon tray icon on a hidden top-level window (message-only windows do not get the TaskbarCreated broadcast,
/// which we need to re-add the icon after Explorer restarts). The same window receives WM_HOTKEY for global hotkeys.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    const uint CallbackMsg = WM_APP + 1, NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_SHOWTIP = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA d);
    [DllImport("wtsapi32")] static extern bool WTSRegisterSessionNotification(IntPtr h, uint flags);
    [DllImport("user32")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, uint flags);
    static Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    public sealed record MenuItem(string Text, Action? OnClick, bool Checked = false, bool Enabled = true);

    readonly WndProc _proc;          // kept alive: the native side holds a pointer to it
    readonly uint _taskbarCreated;
    readonly IntPtr _icon;
    public IntPtr Hwnd { get; }
    public Func<IReadOnlyList<MenuItem?>> BuildMenu { get; set; } = () => [];
    public event Action? LeftClick;
    public event Action<int>? Hotkey;

    public TrayIcon(string tooltip)
    {
        _proc = Proc;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), lpszClassName = "Themify.Desktop.Tray" };
        RegisterClassEx(ref wc);
        Hwnd = CreateWindowEx(0, wc.lpszClassName, "Themify Desktop", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "Themify.ico");
        _icon = File.Exists(ico) ? LoadImage(IntPtr.Zero, ico, 1, 0, 0, 0x10 /*LR_LOADFROMFILE*/ | 0x40 /*LR_DEFAULTSIZE*/) : IntPtr.Zero;
        if (_icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, 32512 /*IDI_APPLICATION*/);
        _tip = tooltip;
        Add();
        WTSRegisterSessionNotification(Hwnd, 0);
        RegisterPowerSettingNotification(Hwnd, ref ConsoleDisplayState, 0);
    }

    readonly string _tip;
    /// <summary>(locked, displayOff) changes; null = unchanged.</summary>
    public event Action<bool?, bool?>? SessionState;
    NOTIFYICONDATA Data() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = Hwnd, uID = 1, uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
        uCallbackMessage = CallbackMsg, hIcon = _icon, szTip = _tip, szInfo = "", szInfoTitle = "", uVersion = 4,
    };

    void Add()
    {
        var d = Data();
        Shell_NotifyIcon(NIM_ADD, ref d);
        Shell_NotifyIcon(NIM_SETVERSION, ref d);
    }

    IntPtr Proc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        if (msg == _taskbarCreated) { Add(); return 0; }   // Explorer restarted
        if (msg == WM_HOTKEY) { Hotkey?.Invoke((int)w); return 0; }
        if (msg == 0x02B1 /*WM_WTSSESSION_CHANGE*/)
        {
            if ((int)w == 7) SessionState?.Invoke(true, null);       // WTS_SESSION_LOCK
            else if ((int)w == 8) SessionState?.Invoke(false, null); // WTS_SESSION_UNLOCK
        }
        if (msg == 0x0218 /*WM_POWERBROADCAST*/ && (int)w == 0x8013 /*PBT_POWERSETTINGCHANGE*/)
        {
            var g = Marshal.PtrToStructure<Guid>(l);
            if (g == ConsoleDisplayState) SessionState?.Invoke(null, Marshal.ReadInt32(l, 20) == 0); // 0 = off, 1 = on, 2 = dimmed
            return 1;
        }
        if (msg == CallbackMsg)
        {
            switch ((uint)(l.ToInt64() & 0xFFFF))  // NOTIFYICON_VERSION_4: LOWORD(lParam) = event
            {
                case WM_LBUTTONUP: LeftClick?.Invoke(); break;
                case WM_CONTEXTMENU: case WM_RBUTTONUP: ShowMenu(); break;
            }
            return 0;
        }
        return DefWindowProc(h, msg, w, l);
    }

    void ShowMenu()
    {
        var items = BuildMenu();
        var menu = CreatePopupMenu();
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it is null) { AppendMenu(menu, 0x800 /*MF_SEPARATOR*/, 0, null); continue; }
            AppendMenu(menu, (it.Checked ? 8u : 0u) | (it.Enabled ? 0u : 1u /*MF_GRAYED*/), (UIntPtr)(i + 1), it.Text);
        }
        GetCursorPos(out var p);
        SetForegroundWindow(Hwnd);  // required so the menu closes when clicking elsewhere
        var cmd = TrackPopupMenuEx(menu, 0x0100 /*TPM_RETURNCMD*/ | 0x0002 /*TPM_RIGHTBUTTON*/, p.X, p.Y, Hwnd, IntPtr.Zero);
        DestroyMenu(menu);
        PostMessage(Hwnd, 0, 0, 0);
        if (cmd > 0) items[cmd - 1]?.OnClick?.Invoke();
    }

    public void Dispose()
    {
        var d = Data();
        Shell_NotifyIcon(NIM_DELETE, ref d);
        DestroyWindow(Hwnd);
    }
}
