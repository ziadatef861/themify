namespace Themify.Desktop.Runtime;

public readonly record struct PxRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>A monitor in physical pixels. Name is the GDI device name (\\.\DISPLAY1), stable across sessions.</summary>
public sealed record MonitorInfo(string Name, PxRect Bounds, PxRect Work, uint Dpi, bool Primary);

/// <summary>
/// Persisted per-monitor placement. X/Y are physical-pixel offsets from the monitor's work-area origin;
/// Width/Height are DIPs so a widget keeps its visual size when moved to a monitor with another scale.
/// </summary>
public sealed class Placement
{
    public string? Monitor { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; } = 200;
    public double Height { get; set; } = 200;
}

public static class PlacementMath
{
    public static int Scale(double dip, uint dpi) => (int)Math.Round(dip * dpi / 96.0);

    /// <summary>Window rectangle in physical pixels. Missing monitor → primary; the result is clamped inside the work area.</summary>
    public static PxRect Resolve(Placement p, IReadOnlyList<MonitorInfo> monitors)
    {
        var m = monitors.FirstOrDefault(x => x.Name == p.Monitor) ?? monitors.FirstOrDefault(x => x.Primary) ?? monitors[0];
        int w = Math.Min(Scale(p.Width, m.Dpi), m.Work.Width), h = Math.Min(Scale(p.Height, m.Dpi), m.Work.Height);
        int x = Math.Clamp(m.Work.Left + p.X, m.Work.Left, m.Work.Right - w);
        int y = Math.Clamp(m.Work.Top + p.Y, m.Work.Top, m.Work.Bottom - h);
        return new PxRect(x, y, x + w, y + h);
    }

    /// <summary>Monitor containing the window centre (nearest if none) and the offset from its work area.</summary>
    public static Placement Capture(PxRect window, IReadOnlyList<MonitorInfo> monitors, double widthDip, double heightDip)
    {
        int cx = window.Left + window.Width / 2, cy = window.Top + window.Height / 2;
        var m = monitors.FirstOrDefault(x => x.Bounds.Contains(cx, cy))
                ?? monitors.MinBy(x => Dist(x.Bounds, cx, cy))!;
        return new Placement { Monitor = m.Name, X = window.Left - m.Work.Left, Y = window.Top - m.Work.Top, Width = widthDip, Height = heightDip };
    }

    /// <summary>Snaps an absolute coordinate to a grid anchored at the work-area origin. grid is in physical px; ≤1 disables.</summary>
    public static int Snap(int value, int origin, int grid) =>
        grid <= 1 ? value : origin + (int)Math.Round((value - origin) / (double)grid) * grid;

    static long Dist(PxRect r, int x, int y)
    {
        long dx = x < r.Left ? r.Left - x : x >= r.Right ? x - r.Right + 1 : 0;
        long dy = y < r.Top ? r.Top - y : y >= r.Bottom ? y - r.Bottom + 1 : 0;
        return dx * dx + dy * dy;
    }
}
