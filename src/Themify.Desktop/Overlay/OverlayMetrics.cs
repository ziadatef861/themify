using System.Globalization;

namespace Themify.Desktop.Overlay;

public sealed record GpuSample(string Name, double? Utilization, double? VramUsedBytes, double? VramTotalBytes, double? TempC);

public sealed class MetricSnapshot
{
    public double? CpuPercent { get; init; }
    public double? CpuTempC { get; init; }
    public double RamUsedBytes { get; init; }
    public double RamTotalBytes { get; init; }
    public IReadOnlyList<GpuSample> Gpus { get; init; } = Array.Empty<GpuSample>();
    public double? NetDownBps { get; init; }
    public double? NetUpBps { get; init; }
    public double? PingMs { get; init; }
    public bool PingEnabled { get; init; }
    public double? Fps { get; init; }
    /// <summary>Metric name → why it is unavailable on this machine.</summary>
    public IReadOnlyDictionary<string, string> Unavailable { get; init; } = new Dictionary<string, string>();
}

public static class MetricFormat
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;
    public const string None = "—";

    public static string Percent(double? v) => v is { } x ? Math.Round(Math.Clamp(x, 0, 100)).ToString(C) + "%" : None;
    public static string Temp(double? c) => c is { } x ? Math.Round(x).ToString(C) + "°C" : None;
    public static string Ms(double? ms) => ms is { } x ? Math.Round(x).ToString(C) + " ms" : None;

    /// <summary>Binary units: 1 KB = 1024 B. One decimal from GB up (and below 10 for MB/KB).</summary>
    public static string Bytes(double? bytes)
    {
        if (bytes is not { } b || b < 0) return None;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int u = 0;
        while (b >= 1024 && u < units.Length - 1) { b /= 1024; u++; }
        var fmt = u == 0 || (u < 3 && b >= 10) ? "0" : "0.0";
        return b.ToString(fmt, C) + " " + units[u];
    }

    public static string Rate(double? bps) => bps is { } x ? Bytes(x) + "/s" : None;

    public static string UsedOfTotal(double? used, double? total) =>
        used is null ? None : total is > 0 ? $"{Bytes(used).Split(' ')[0]}/{Bytes(total)}" : Bytes(used);
}

/// <summary>CPU busy % from successive GetSystemTimes values (kernel time includes idle).</summary>
public sealed class CpuUsage
{
    private ulong _idle, _total;
    private bool _primed;

    public double? Next(ulong idle, ulong kernel, ulong user)
    {
        ulong total = kernel + user;
        double? result = null;
        if (_primed && total > _total)
        {
            var dTotal = total - _total;
            var dIdle = idle - _idle;
            result = Math.Clamp(100.0 * (dTotal - Math.Min(dIdle, dTotal)) / dTotal, 0, 100);
        }
        (_idle, _total, _primed) = (idle, total, true);
        return result;
    }
}

public static class GpuAggregator
{
    /// <summary>
    /// "\GPU Engine(*)\Utilization Percentage" instances look like pid_1234_luid_0x00000000_0x0000D1A6_phys_0_eng_3_engtype_Copy.
    /// Like Task Manager: sum each engine over processes, adapter utilization = busiest engine. Key = "0xHIGH_0xLOW" (upper-case).
    /// </summary>
    public static Dictionary<string, double> EngineUtilization(IEnumerable<(string Instance, double Value)> samples)
    {
        var perEngine = new Dictionary<(string luid, string eng), double>();
        foreach (var (inst, v) in samples)
        {
            var luid = Luid(inst);
            int e = inst.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase), t = inst.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (luid is null || e < 0 || t < e) continue;
            var key = (luid, inst[e..t]);
            perEngine[key] = perEngine.GetValueOrDefault(key) + v;
        }
        return perEngine.GroupBy(kv => kv.Key.luid).ToDictionary(g => g.Key, g => Math.Clamp(g.Max(kv => kv.Value), 0, 100));
    }

    /// <summary>"\GPU Adapter Memory(*)\Dedicated Usage" instances: luid_0x..._0x..._phys_N → summed bytes per adapter.</summary>
    public static Dictionary<string, double> SumByAdapter(IEnumerable<(string Instance, double Value)> samples)
    {
        var d = new Dictionary<string, double>();
        foreach (var (inst, v) in samples)
            if (Luid(inst) is { } l) d[l] = d.GetValueOrDefault(l) + v;
        return d;
    }

    public static string? Luid(string instance)
    {
        int i = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (i < 0 || instance.Length < i + 5 + 21) return null;
        return instance.Substring(i + 5, 21).ToUpperInvariant().Replace("0X", "0x");
    }

    public static string LuidKey(uint low, int high) => $"0x{(uint)high:X8}_0x{low:X8}";
}
