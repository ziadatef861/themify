using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.Overlay;

/// <summary>Live metrics. Created when the overlay becomes visible and disposed when hidden.</summary>
public sealed class SystemMetricSource : IMetricSource
{
    public const string FpsNeedsAdmin = "needs admin";
    private readonly CpuUsage _cpu = new();
    private readonly Pdh? _pdh;
    private readonly IntPtr _gpuEngine, _gpuMem, _thermal;
    private readonly List<(string Key, string Name, double Total)> _adapters;
    private readonly string? _pingHost;
    private readonly Ping? _ping;
    private readonly PresentCounter? _fps;
    private readonly Dictionary<string, string> _unavailable = new();
    private long _lastRx, _lastTx;
    private DateTime _lastNet;

    public SystemMetricSource(string? pingHost, bool wantFps)
    {
        _adapters = Dxgi.Adapters();
        try
        {
            _pdh = new Pdh();
            _gpuEngine = _pdh.Add(@"\GPU Engine(*)\Utilization Percentage");
            _gpuMem = _pdh.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
            _thermal = _pdh.Add(@"\Thermal Zone Information(*)\Temperature");
            _pdh.Collect();
        }
        catch (Exception ex) { _unavailable["GPU"] = "Performance counters unavailable: " + ex.Message; }
        if (_gpuEngine == IntPtr.Zero) _unavailable.TryAdd("GPU", "GPU Engine performance counters are not available (WDDM 2.0+ driver required).");
        if (_thermal == IntPtr.Zero) _unavailable["CPU temp"] = "No ACPI thermal zone counters on this system.";
        _pingHost = string.IsNullOrWhiteSpace(pingHost) ? null : pingHost.Trim();
        if (_pingHost is not null) _ping = new Ping();
        if (wantFps)
        {
            if (!Environment.IsPrivilegedProcess) _unavailable["FPS"] = FpsNeedsAdmin;
            else
            {
                try { _fps = new PresentCounter(); }
                catch (Exception ex) { _unavailable["FPS"] = "ETW present trace failed: " + ex.Message; }
            }
        }
    }

    public MetricSnapshot Sample()
    {
        Native2.GetSystemTimes(out var idle, out var kernel, out var user);
        var cpu = _cpu.Next(idle, kernel, user);
        var mem = new Native2.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native2.MEMORYSTATUSEX>() };
        Native2.GlobalMemoryStatusEx(ref mem);

        Dictionary<string, double> util = new(), vram = new();
        double? cpuTemp = null;
        if (_pdh is not null && _pdh.Collect())
        {
            if (_gpuEngine != IntPtr.Zero) util = GpuAggregator.EngineUtilization(_pdh.Read(_gpuEngine));
            if (_gpuMem != IntPtr.Zero) vram = GpuAggregator.SumByAdapter(_pdh.Read(_gpuMem));
            if (_thermal != IntPtr.Zero && _pdh.Read(_thermal) is { Count: > 0 } zones) cpuTemp = zones.Max(z => z.Value) - 273.15; // Kelvin
        }
        var gpus = _adapters.Select(a => new GpuSample(a.Name, util.TryGetValue(a.Key, out var u) ? u : null,
            vram.TryGetValue(a.Key, out var v) ? v : null, a.Total > 0 ? a.Total : null, D3dkmt.TemperatureC(a.Key))).ToList();
        var unavailable = new Dictionary<string, string>(_unavailable);
        if (gpus.Count > 0 && gpus.All(g => g.TempC is null))
            unavailable["GPU temp"] = "The display driver does not report temperature (D3DKMT adapter perf data).";

        // Network: sum of operational, non-loopback/tunnel interfaces.
        long rx = 0, tx = 0;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var s = ni.GetIPStatistics();
            rx += s.BytesReceived; tx += s.BytesSent;
        }
        var now = DateTime.UtcNow;
        double? down = null, up = null;
        if (_lastNet != default)
        {
            var dt = (now - _lastNet).TotalSeconds;
            if (dt > 0) { down = Math.Max(0, (rx - _lastRx) / dt); up = Math.Max(0, (tx - _lastTx) / dt); }
        }
        (_lastRx, _lastTx, _lastNet) = (rx, tx, now);

        double? ping = null;
        if (_ping is not null)
        {
            try { var r = _ping.Send(_pingHost!, 800); if (r.Status == IPStatus.Success) ping = r.RoundtripTime; else unavailable["Ping"] = r.Status.ToString(); }
            catch (Exception ex) { unavailable["Ping"] = ex.InnerException?.Message ?? ex.Message; }
        }

        return new MetricSnapshot
        {
            CpuPercent = cpu, CpuTempC = cpuTemp is > -50 and < 150 ? cpuTemp : null,
            RamTotalBytes = mem.ullTotalPhys, RamUsedBytes = mem.ullTotalPhys - mem.ullAvailPhys,
            Gpus = gpus, NetDownBps = down, NetUpBps = up, PingMs = ping, PingEnabled = _ping is not null,
            Fps = _fps?.SampleForeground(), Unavailable = unavailable,
        };
    }

    public void Dispose()
    {
        _pdh?.Dispose();
        _ping?.Dispose();
        _fps?.Dispose();
    }

    private static class Native2
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX { public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    }
}

/// <summary>Minimal PDH wrapper (English counter paths, wildcard instances).</summary>
internal sealed class Pdh : IDisposable
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQuery(string? src, IntPtr user, out IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounter(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr buf);
    [DllImport("pdh.dll")] private static extern int PdhCloseQuery(IntPtr q);
    private const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000;
    private const int PDH_MORE_DATA = unchecked((int)0x800007D2);
    private IntPtr _q;

    public Pdh() { if (PdhOpenQuery(null, IntPtr.Zero, out _q) != 0) throw new InvalidOperationException("PdhOpenQuery failed"); }
    public IntPtr Add(string path) => PdhAddEnglishCounter(_q, path, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;
    public bool Collect() => PdhCollectQueryData(_q) == 0;

    public List<(string Instance, double Value)> Read(IntPtr counter)
    {
        var list = new List<(string, double)>();
        uint size = 0;
        if (PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out _, IntPtr.Zero) != PDH_MORE_DATA || size == 0) return list;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out var n, buf) != 0) return list;
            for (int i = 0; i < n; i++)
            {
                var item = buf + i * 24; // PDH_FMT_COUNTERVALUE_ITEM_W: name ptr, CStatus, pad, double
                if (Marshal.ReadInt32(item, 8) is not (0 or 1)) continue;
                list.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "", BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16))));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    public void Dispose()
    {
        if (_q != IntPtr.Zero) PdhCloseQuery(_q);
        _q = IntPtr.Zero;
    }
}

internal static class Dxgi
{
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();       // IDXGIObject (unused slots)
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh; public uint Flags;
    }

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object factory);

    /// <summary>Hardware adapters: LUID key, name, dedicated VRAM bytes.</summary>
    public static List<(string Key, string Name, double Total)> Adapters()
    {
        var list = new List<(string, string, double)>();
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var o) != 0) return list;
            var f = (IDXGIFactory1)o;
            for (uint i = 0; f.EnumAdapters1(i, out var a) == 0; i++)
            {
                if (a.GetDesc1(out var d) == 0 && (d.Flags & 2 /*SOFTWARE*/) == 0 && d.VendorId != 0x1414 /*Microsoft Basic Render*/)
                    list.Add((GpuAggregator.LuidKey(d.LuidLow, d.LuidHigh), d.Description, d.DedicatedVideoMemory));
                Marshal.ReleaseComObject(a);
            }
            Marshal.ReleaseComObject(f);
        }
        catch { /* no DXGI: GPU section shows nothing */ }
        return list;
    }
}

/// <summary>GPU temperature from D3DKMT_ADAPTER_PERFDATA (WDK d3dkmthk.h, what Task Manager shows). Null if the driver reports none.</summary>
internal static class D3dkmt
{
    [StructLayout(LayoutKind.Sequential)] private struct OPENFROMLUID { public uint Low; public int High; public uint hAdapter; }
    [StructLayout(LayoutKind.Sequential)] private struct QUERYINFO { public uint hAdapter; public int Type; public IntPtr pData; public uint Size; }
    [StructLayout(LayoutKind.Sequential)] private struct CLOSE { public uint hAdapter; }
    [DllImport("gdi32.dll")] private static extern int D3DKMTOpenAdapterFromLuid(ref OPENFROMLUID a);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QUERYINFO q);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref CLOSE c);
    private const int KMTQAITYPE_ADAPTERPERFDATA = 62, PerfDataSize = 64, TemperatureOffset = 56;

    public static double? TemperatureC(string luidKey)
    {
        var parts = luidKey.Split('_');
        if (parts.Length != 2) return null;
        var open = new OPENFROMLUID { High = (int)Convert.ToUInt32(parts[0], 16), Low = Convert.ToUInt32(parts[1], 16) };
        if (D3DKMTOpenAdapterFromLuid(ref open) != 0) return null;
        var buf = Marshal.AllocHGlobal(PerfDataSize);
        try
        {
            for (int i = 0; i < PerfDataSize; i++) Marshal.WriteByte(buf, i, 0);
            var q = new QUERYINFO { hAdapter = open.hAdapter, Type = KMTQAITYPE_ADAPTERPERFDATA, pData = buf, Size = PerfDataSize };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return null;
            var deci = Marshal.ReadInt32(buf, TemperatureOffset);
            return deci is > 0 and < 1500 ? deci / 10.0 : null; // deci-Celsius
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            var c = new CLOSE { hAdapter = open.hAdapter };
            D3DKMTCloseAdapter(ref c);
        }
    }
}
