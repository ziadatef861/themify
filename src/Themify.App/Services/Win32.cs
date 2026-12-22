using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Themify.App.Services;

public sealed record MonitorInfo(string DeviceName, int Width, int Height, int Dpi, bool IsPrimary)
{
    public int ScalePercent => Dpi * 100 / 96;
    public string Label => $"{DeviceName.Replace(@"\\.\", "")}  {Width}×{Height} · {ScalePercent}%{(IsPrimary ? " · primary" : "")}";
}

public static partial class Win32
{
    public static IReadOnlyList<MonitorInfo> Monitors()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi))
            {
                uint dpi = 96;
                if (GetDpiForMonitor(h, 0, out var dx, out _) == 0) dpi = dx;
                list.Add(new MonitorInfo(mi.szDevice, mi.rcMonitor.Right - mi.rcMonitor.Left,
                    mi.rcMonitor.Bottom - mi.rcMonitor.Top, (int)dpi, (mi.dwFlags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string? CurrentWallpaper()
    {
        var sb = new StringBuilder(520);
        return SystemParametersInfo(0x0073 /*SPI_GETDESKWALLPAPER*/, (uint)sb.Capacity, sb, 0) && sb.Length > 0 && File.Exists(sb.ToString())
            ? sb.ToString() : null;
    }

    public static string WindowsBuild()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var build = k?.GetValue("CurrentBuildNumber") as string ?? Environment.OSVersion.Version.Build.ToString();
        var ubr = k?.GetValue("UBR") is int u ? $".{u}" : "";
        var name = k?.GetValue("DisplayVersion") as string ?? "";
        return $"{build}{ubr}{(name.Length > 0 ? $" ({name})" : "")}";
    }

    public static int BuildNumber => Environment.OSVersion.Version.Build;

    /// <summary>Starts an executable shipped next to Themify.exe. Returns an error string or null.</summary>
    public static string? LaunchSibling(string exe, string? args = null, bool wait = false)
    {
        var path = Path.Combine(AppContext.BaseDirectory, exe);
        if (!File.Exists(path)) return $"{exe} was not found next to Themify ({AppContext.BaseDirectory}).";
        try
        {
            var p = Process.Start(new ProcessStartInfo(path, args ?? "") { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
            if (wait && p is not null && !p.WaitForExit(15000)) return $"{exe} did not finish in time.";
            if (wait && p is { ExitCode: not 0 }) return $"{exe} exited with code {p.ExitCode}.";
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    public static bool SiblingExists(string exe) => File.Exists(Path.Combine(AppContext.BaseDirectory, exe));
    public static bool IsRunning(string processName) => Process.GetProcessesByName(processName).Length > 0;

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr lprc, IntPtr data);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX mi);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr h, int type, out uint x, out uint y);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(uint action, uint param, StringBuilder buf, uint winIni);
}
