namespace Themify.Desktop.Overlay;

/// <summary>Pure visibility/layout decisions and the label/value lines each layout shows.</summary>
public static class OverlayLayout
{
    public const string Compact = "compact", Expanded = "expanded", Strip = "strip";

    /// <summary>SHQueryUserNotificationState: QUNS_BUSY (fullscreen app), QUNS_RUNNING_D3D_FULL_SCREEN, QUNS_PRESENTATION_MODE.</summary>
    public static bool IsFullscreenState(int quns) => quns is 2 or 3 or 4;

    public static (bool Show, string Layout) Decide(bool userVisible, bool locked, bool fullscreen, string layout, bool onlyFullscreen, bool gameStrip)
    {
        if (!userVisible || locked) return (false, layout);
        if (fullscreen && gameStrip) return (true, Strip);
        if (onlyFullscreen && !fullscreen) return (false, layout);
        return (true, layout);
    }

    public static List<(string Label, string Value)> Lines(MetricSnapshot s, string layout, bool showFps)
    {
        var l = new List<(string, string)> { ("CPU", MetricFormat.Percent(s.CpuPercent)) };
        if (layout == Expanded) l.Add(("CPU temp", s.Unavailable.ContainsKey("CPU temp") ? "n/a" : MetricFormat.Temp(s.CpuTempC)));
        foreach (var (g, i) in s.Gpus.Select((g, i) => (g, i)))
        {
            var name = s.Gpus.Count > 1 ? $"GPU{i}" : "GPU";
            if (layout == Expanded) l.Add((name, Short(g.Name)));
            l.Add((layout == Expanded ? "  usage" : name, MetricFormat.Percent(g.Utilization)));
            if (layout != Compact) l.Add((layout == Expanded ? "  VRAM" : "VRAM", MetricFormat.UsedOfTotal(g.VramUsedBytes, g.VramTotalBytes)));
            if (layout == Expanded) l.Add(("  temp", g.TempC is null ? "n/a" : MetricFormat.Temp(g.TempC)));
        }
        l.Add(("RAM", MetricFormat.UsedOfTotal(s.RamUsedBytes, s.RamTotalBytes)));
        if (layout != Strip)
        {
            l.Add(("↓", MetricFormat.Rate(s.NetDownBps)));
            l.Add(("↑", MetricFormat.Rate(s.NetUpBps)));
        }
        if (s.PingEnabled) l.Add(("Ping", s.Unavailable.TryGetValue("Ping", out var p) ? p : MetricFormat.Ms(s.PingMs)));
        if (showFps)
            l.Add(("FPS", s.Fps is { } f ? Math.Round(f).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : s.Unavailable.TryGetValue("FPS", out var why) ? (why == SystemMetricSource.FpsNeedsAdmin ? why : "n/a") : MetricFormat.None));
        return l;
    }

    private static string Short(string gpuName) =>
        gpuName.Replace("NVIDIA ", "").Replace("GeForce ", "").Replace("AMD ", "").Replace("Radeon(TM) ", "Radeon ").Replace("(R)", "").Trim();
}
