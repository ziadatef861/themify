using System.Security.Cryptography;
using System.Text;
using Themify.Core.Services;

namespace Themify.App.Services;

/// <summary>Downloads preset screenshots (only when the user allows online previews) into cache/previews.</summary>
public static class PreviewImages
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    public static string CacheDir => Path.Combine(ThemifyPaths.Root, "cache", "previews");

    public static async Task<string?> GetAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !AppServices.Prefs.Current.AllowOnlinePreviews) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var ext = Path.GetExtension(uri.AbsolutePath) is { Length: > 1 and <= 5 } e ? e : ".png";
        var file = Path.Combine(CacheDir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..20] + ext);
        if (File.Exists(file)) return file;
        try
        {
            Directory.CreateDirectory(CacheDir);
            var bytes = await Http.GetByteArrayAsync(uri, ct);
            if (bytes.Length > 8 * 1024 * 1024) return null;
            await File.WriteAllBytesAsync(file + ".tmp", bytes, ct);
            File.Move(file + ".tmp", file, overwrite: true);
            return file;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            Log.Error($"Preview download failed: {url}", ex);
            return null;
        }
    }

    public static long CacheBytes() =>
        Directory.Exists(Path.Combine(ThemifyPaths.Root, "cache"))
            ? new DirectoryInfo(Path.Combine(ThemifyPaths.Root, "cache")).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;

    public static void ClearCache()
    {
        var dir = Path.Combine(ThemifyPaths.Root, "cache");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }
}
