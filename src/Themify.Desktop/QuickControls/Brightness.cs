using System.Management;
using System.Runtime.InteropServices;

namespace Themify.Desktop.QuickControls;

/// <summary>
/// Brightness, best effort: WMI WmiMonitorBrightness for internal panels, DDC/CI (dxva2) for external monitors.
/// All calls are slow (DDC ~50 ms/monitor): call from a worker thread.
/// </summary>
internal static class Brightness
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Desc; }
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr r, IntPtr data);
    [DllImport("user32")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("dxva2")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
    [DllImport("dxva2")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2")] static extern bool DestroyPhysicalMonitors(uint n, PHYSICAL_MONITOR[] arr);
    [DllImport("dxva2")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2")] static extern bool SetMonitorBrightness(IntPtr h, uint value);

    /// <summary>(percent or null, human status).</summary>
    public static (int? Percent, string Status) Read()
    {
        var notes = new List<string>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject o in s.Get()) using (o) return (Convert.ToInt32(o["CurrentBrightness"]), "Built-in display (WMI)");
            notes.Add("no built-in panel (WMI)");
        }
        catch (ManagementException e) { notes.Add($"WMI: {e.ErrorCode}"); }
        catch (COMException e) { notes.Add($"WMI: 0x{e.HResult:X8}"); }

        int? ddc = null;
        int count = 0;
        ForEachPhysical(h =>
        {
            count++;
            if (ddc is null && GetMonitorBrightness(h, out var min, out var cur, out var max) && max > min)
                ddc = (int)Math.Round((cur - min) * 100.0 / (max - min));
        });
        if (ddc is { } d) return (d, "External monitor (DDC/CI)");
        notes.Add(count == 0 ? "no physical monitors reported" : "monitor does not answer DDC/CI brightness");
        return (null, "Unavailable: " + string.Join("; ", notes));
    }

    public static string Set(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        var done = new List<string>();
        try
        {
            using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject o in s.Get())
                using (o) { o.InvokeMethod("WmiSetBrightness", [(uint)1, (byte)percent]); done.Add("built-in"); }
        }
        catch (ManagementException) { }
        catch (COMException) { }
        ForEachPhysical(h =>
        {
            if (GetMonitorBrightness(h, out var min, out _, out var max) && max > min && SetMonitorBrightness(h, (uint)(min + (max - min) * percent / 100))) done.Add("DDC/CI");
        });
        return done.Count > 0 ? "Set: " + string.Join(", ", done.Distinct()) : "No monitor accepted the brightness change";
    }

    static void ForEachPhysical(Action<IntPtr> a)
    {
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(h, out var n) || n == 0) return true;
            var arr = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(h, n, arr)) return true;
            try { foreach (var m in arr) a(m.Handle); }
            finally { DestroyPhysicalMonitors(n, arr); }
            return true;
        }, IntPtr.Zero);
    }
}

/// <summary>Windows power mode overlay (Best power efficiency / Balanced / Best performance).</summary>
internal static class PowerMode
{
    public static readonly (Guid Id, string Name)[] Modes =
    [
        (new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), "Best power efficiency"),
        (Guid.Empty, "Balanced"),
        (new Guid("ded574b5-45a0-4f42-8737-46345c09c238"), "Best performance"),
    ];

    public static (int Index, string? Error) Get()
    {
        var r = Shell.Native.PowerGetEffectiveOverlayScheme(out var g);
        if (r != 0) return (-1, $"PowerGetEffectiveOverlayScheme failed (0x{r:X})");
        var i = Array.FindIndex(Modes, m => m.Id == g);
        return (i < 0 ? 1 : i, null);
    }

    public static string? Set(int index)
    {
        var g = Modes[index].Id;
        var r = Shell.Native.PowerSetActiveOverlayScheme(ref g);
        return r == 0 ? null : $"PowerSetActiveOverlayScheme failed (0x{r:X}); power modes need the Balanced plan";
    }
}
