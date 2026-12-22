using System.Globalization;

namespace Themify.Desktop.Widgets;

public static class ReminderTime
{
    /// <summary>"15m", "2h", "1h30m" → relative; "HH:mm" → today, or tomorrow if already past. null if unparseable.</summary>
    public static DateTime? Parse(string input, DateTime now)
    {
        var s = input.Trim().ToLowerInvariant().Replace(" ", "");
        if (s.Length == 0) return null;
        if (TimeSpan.TryParseExact(s, [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out var tod) && tod < TimeSpan.FromDays(1))
        {
            var t = now.Date + tod;
            return t <= now ? t.AddDays(1) : t;
        }
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^(?:(\d+)h)?(?:(\d+)m(?:in)?)?$");
        if (!m.Success || (m.Groups[1].Length == 0 && m.Groups[2].Length == 0)) return null;
        var span = TimeSpan.FromHours(m.Groups[1].Length > 0 ? int.Parse(m.Groups[1].Value) : 0)
                 + TimeSpan.FromMinutes(m.Groups[2].Length > 0 ? int.Parse(m.Groups[2].Value) : 0);
        return span > TimeSpan.Zero && span < TimeSpan.FromDays(30) ? now + span : null;
    }
}
