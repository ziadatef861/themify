namespace Themify.App.Services;

public sealed record StatusLine(string Label, string Status, string? Detail = null);

public static class Format
{
    public static string When(DateTimeOffset utc)
    {
        var d = DateTimeOffset.UtcNow - utc;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        return utc.ToLocalTime().ToString("d MMM yyyy, HH:mm");
    }

    public static Microsoft.UI.Xaml.Media.ImageSource? Image(string? path) =>
        path is null ? null : new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path)) { DecodePixelWidth = 500 };

    public static string When(DateTimeOffset? utc) => utc is { } u ? When(u) : "never";
}
