using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Themify.App.Services;

/// <summary>Live accent: mutates the shared accent brushes so every bound element updates without reload.</summary>
public static class Accent
{
    public static readonly string Default = "#8B5CF6";

    public static void Apply(string? hex)
    {
        var c = Parse(hex) ?? Parse(Default)!.Value;
        var res = Application.Current.Resources;
        Set(res, "TfAccentBrush", c);
        Set(res, "TfAccentFillBrush", Shade(c, White, 4.5, darken: true));
        Set(res, "TfAccentTextBrush", Shade(c, Color.FromArgb(255, 0x16, 0x16, 0x1A), 4.5, darken: false));
        Set(res, "TfAccentSoftBrush", Color.FromArgb(0x26, c.R, c.G, c.B));
        // WinUI control accents (toggle switches, checkboxes, selection indicator, progress)
        foreach (var name in new[] { "AccentFillColorDefaultBrush", "NavigationViewSelectionIndicatorForeground",
                     "ToggleSwitchFillOn", "ToggleSwitchFillOnPointerOver", "CheckBoxCheckBackgroundFillChecked",
                     "CheckBoxCheckBackgroundFillCheckedPointerOver", "RadioButtonOuterEllipseCheckedFill",
                     "ProgressRingForegroundThemeBrush", "ProgressBarForeground", "SliderTrackValueFill",
                     "SliderThumbBackground", "AccentFillColorSecondaryBrush", "TextControlBorderBrushFocused" })
        {
            var fill = name.StartsWith("AccentFill") || name.StartsWith("ToggleSwitch") || name.StartsWith("CheckBox")
                ? Shade(c, White, 4.5, darken: true) : c;
            foreach (var key in new[] { "Dark", "Light", "Default" })
                if (res.ThemeDictionaries.TryGetValue(key, out var d) && d is ResourceDictionary td)
                    td[name] = new SolidColorBrush(fill);
            res[name] = new SolidColorBrush(fill);
        }
    }

    static readonly Color White = Color.FromArgb(255, 255, 255, 255);

    static void Set(ResourceDictionary res, string key, Color c)
    {
        if (res.TryGetValue(key, out var b) && b is SolidColorBrush brush) brush.Color = c;
        else res[key] = new SolidColorBrush(c);
    }

    public static Color? Parse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var h = hex.Trim().TrimStart('#');
        if (h.Length == 6) h = "FF" + h;
        if (h.Length != 8 || !uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var v)) return null;
        return Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    /// <summary>Darkens/lightens until contrast against <paramref name="against"/> reaches the target ratio.</summary>
    public static Color Shade(Color c, Color against, double ratio, bool darken)
    {
        for (int i = 0; i < 40 && Contrast(c, against) < ratio; i++)
            c = darken
                ? Color.FromArgb(255, (byte)(c.R * 0.94), (byte)(c.G * 0.94), (byte)(c.B * 0.94))
                : Color.FromArgb(255, (byte)(c.R + (255 - c.R) * 0.08), (byte)(c.G + (255 - c.G) * 0.08), (byte)(c.B + (255 - c.B) * 0.08));
        return c;
    }

    public static double Contrast(Color a, Color b)
    {
        double la = Lum(a), lb = Lum(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    static double Lum(Color c)
    {
        static double ch(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * ch(c.R) + 0.7152 * ch(c.G) + 0.0722 * ch(c.B);
    }
}
