using System.Text.Json.Nodes;
using Themify.Core.Services;

namespace Themify.Desktop.Productivity.Common;

/// <summary>Typed reads from UtilitySettings.Config with defaults; bad values fall back to the default.</summary>
public static class Cfg
{
    public static T Get<T>(UtilitySettings? s, string key, T fallback)
    {
        if (s?.Config is null || !s.Config.TryGetValue(key, out var n) || n is not JsonValue v) return fallback;
        try { return v.GetValue<T>(); }
        catch
        {
            // JSON numbers arrive as double/long; accept "1.0" for int and ints for double.
            try { return (T)Convert.ChangeType(v.ToString(), typeof(T), System.Globalization.CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }
    }

    public static int Int(UtilitySettings? s, string key, int fallback, int min, int max) => Math.Clamp(Get(s, key, fallback), min, max);

    public static double Dbl(UtilitySettings? s, string key, double fallback, double min, double max) => Math.Clamp(Get(s, key, fallback), min, max);

    public static List<string> List(UtilitySettings? s, string key)
    {
        if (s?.Config is null || !s.Config.TryGetValue(key, out var n) || n is not JsonArray a) return new();
        return a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var str) ? str.Trim() : null)
                .Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
    }
}
