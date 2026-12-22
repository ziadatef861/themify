using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Themify.Desktop.Shell;

namespace Themify.Desktop.Widgets;

/// <summary>CPU and GPU utilisation from PDH. One query, opened by the first user and closed by the last.</summary>
internal sealed class PdhSampler : IDisposable
{
    [StructLayout(LayoutKind.Explicit)] struct FmtValue { [FieldOffset(0)] public uint Status; [FieldOffset(8)] public double Value; }
    [StructLayout(LayoutKind.Sequential)] struct FmtItem { public IntPtr Name; public FmtValue Value; }
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhOpenQuery(string? src, IntPtr user, out IntPtr q);
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounter(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh")] static extern uint PdhCollectQueryData(IntPtr q);
    [DllImport("pdh")] static extern uint PdhGetFormattedCounterValue(IntPtr c, uint fmt, IntPtr type, out FmtValue v);
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr buf);
    [DllImport("pdh")] static extern uint PdhCloseQuery(IntPtr q);
    const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000, PDH_MORE_DATA = 0x800007D2;

    static PdhSampler? _shared;
    static int _refs;
    readonly IntPtr _q, _cpu, _gpu;
    public string? GpuError { get; }
    public double Cpu { get; private set; }
    public double? Gpu { get; private set; }
    DateTime _last;

    public static PdhSampler Acquire() { _refs++; return _shared ??= new PdhSampler(); }
    public static void Release() { if (--_refs == 0) { _shared?.Dispose(); _shared = null; } }

    PdhSampler()
    {
        PdhOpenQuery(null, 0, out _q);
        if (PdhAddEnglishCounter(_q, @"\Processor Information(_Total)\% Processor Utility", 0, out _cpu) != 0)
            PdhAddEnglishCounter(_q, @"\Processor(_Total)\% Processor Time", 0, out _cpu);
        var r = PdhAddEnglishCounter(_q, @"\GPU Engine(*)\Utilization Percentage", 0, out _gpu);
        if (r != 0) GpuError = $"GPU Engine counters not available (PDH 0x{r:X8})";
        PdhCollectQueryData(_q);
    }

    /// <summary>Samples at most once per second whatever the number of widgets.</summary>
    public void Sample()
    {
        if ((DateTime.UtcNow - _last).TotalMilliseconds < 900) return;
        _last = DateTime.UtcNow;
        if (PdhCollectQueryData(_q) != 0) return;
        if (PdhGetFormattedCounterValue(_cpu, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, 0, out var v) == 0) Cpu = Math.Clamp(v.Value, 0, 100);
        if (GpuError is null) Gpu = GpuTotal();
    }

    /// <summary>Task-Manager style: sum each engine type over all processes, report the busiest engine type.</summary>
    double? GpuTotal()
    {
        uint size = 0;
        if (PdhGetFormattedCounterArray(_gpu, PDH_FMT_DOUBLE, ref size, out _, 0) != PDH_MORE_DATA) return 0;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(_gpu, PDH_FMT_DOUBLE, ref size, out var count, buf) != 0) return null;
            var byType = new Dictionary<string, double>();
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<FmtItem>(buf + i * Marshal.SizeOf<FmtItem>());
                if (item.Value.Status != 0) continue;
                var name = Marshal.PtrToStringUni(item.Name) ?? "";
                var t = name.LastIndexOf("engtype_", StringComparison.Ordinal);
                var key = t >= 0 ? name[t..] : name;
                byType[key] = byType.GetValueOrDefault(key) + item.Value.Value;
            }
            return byType.Count == 0 ? 0 : Math.Clamp(byType.Values.Max(), 0, 100);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Dispose() => PdhCloseQuery(_q);
}

internal static class Sensors
{
    public static (double UsedGb, double TotalGb, uint Load) Memory()
    {
        var m = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref m);
        const double gb = 1024.0 * 1024 * 1024;
        return ((m.ullTotalPhys - m.ullAvailPhys) / gb, m.ullTotalPhys / gb, m.dwMemoryLoad);
    }

    /// <summary>null = no system battery (desktop PC).</summary>
    public static (int Percent, bool Charging, bool OnAc, TimeSpan? Remaining)? Battery()
    {
        if (!Native.GetSystemPowerStatus(out var s) || (s.BatteryFlag & 128) != 0 || s.BatteryFlag == 255) return null;
        return (s.BatteryLifePercent > 100 ? 0 : s.BatteryLifePercent, (s.BatteryFlag & 8) != 0, s.ACLineStatus == 1,
            s.BatteryLifeTime >= 0 ? TimeSpan.FromSeconds(s.BatteryLifeTime) : null);
    }

    /// <summary>Total bytes received/sent over operational non-loopback, non-tunnel interfaces (IP Helper GetIfEntry2 via .NET).</summary>
    public static (long Rx, long Tx) NetworkBytes()
    {
        long rx = 0, tx = 0;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try { var s = n.GetIPStatistics(); rx += s.BytesReceived; tx += s.BytesSent; }
            catch (NetworkInformationException) { }
        }
        return (rx, tx);
    }

    /// <summary>ACPI thermal zones in °C. Throws <see cref="UnauthorizedAccessException"/>/<see cref="NotSupportedException"/> with the reason.</summary>
    public static List<(string Zone, double Celsius)> ThermalZones()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            var list = new List<(string, double)>();
            foreach (ManagementObject o in s.Get())
                using (o) list.Add(((string)o["InstanceName"], Convert.ToDouble(o["CurrentTemperature"]) / 10.0 - 273.15));
            if (list.Count == 0) throw new NotSupportedException("No ACPI thermal zones are exposed by this machine's firmware (MSAcpi_ThermalZoneTemperature is empty).");
            return list;
        }
        catch (ManagementException e) when (e.ErrorCode == ManagementStatus.AccessDenied)
        {
            throw new UnauthorizedAccessException("WMI MSAcpi_ThermalZoneTemperature requires administrator rights (access denied).");
        }
        catch (ManagementException e) when (e.ErrorCode is ManagementStatus.NotSupported or ManagementStatus.InvalidClass or ManagementStatus.NotFound)
        {
            throw new NotSupportedException($"WMI MSAcpi_ThermalZoneTemperature is not supported here ({e.ErrorCode}).");
        }
    }
}
