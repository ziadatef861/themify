using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Themify.Desktop.Media;

/// <summary>LRC synchronized lyrics: [mm:ss.xx] lines (several stamps per line allowed), [offset:±ms], metadata tags ignored.</summary>
public static partial class Lrc
{
    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]")] private static partial Regex Stamp();
    [GeneratedRegex(@"^\[offset:\s*([+-]?\d+)\]", RegexOptions.IgnoreCase)] private static partial Regex Offset();

    public static List<(TimeSpan At, string Text)> Parse(string lrc)
    {
        var lines = new List<(TimeSpan, string)>();
        var offset = TimeSpan.Zero;
        foreach (var raw in lrc.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (Offset().Match(line) is { Success: true } o) { offset = TimeSpan.FromMilliseconds(int.Parse(o.Groups[1].Value, CultureInfo.InvariantCulture)); continue; }
            var stamps = new List<TimeSpan>();
            var pos = 0;
            Match m;
            while ((m = Stamp().Match(line, pos)).Success && m.Index == pos)
            {
                var frac = m.Groups[3].Value;
                var ms = frac.Length == 0 ? 0 : int.Parse(frac.PadRight(3, '0')[..3], CultureInfo.InvariantCulture);
                stamps.Add(new TimeSpan(0, 0, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), ms));
                pos = m.Index + m.Length;
            }
            var text = line[pos..].Trim();
            foreach (var t in stamps) lines.Add((t, text));
        }
        // positive offset = lyrics shown earlier (LRC convention)
        return lines.Select(l => (l.Item1 - offset < TimeSpan.Zero ? TimeSpan.Zero : l.Item1 - offset, l.Item2)).OrderBy(l => l.Item1).ToList();
    }

    /// <summary>Index of the line active at <paramref name="pos"/>, -1 before the first line.</summary>
    public static int IndexAt(IReadOnlyList<(TimeSpan At, string Text)> lines, TimeSpan pos)
    {
        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (lines[mid].At <= pos) { ans = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return ans;
    }
}

/// <summary>LRCLIB lookup (https://lrclib.net/api/get). Only called when the user has enabled lyrics.</summary>
public static class LrcLib
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10), DefaultRequestHeaders = { { "User-Agent", "Themify-Desktop" } } };

    /// <summary>(synced, plain) lyrics; both null when the track is not found.</summary>
    public static async Task<(string? Synced, string? Plain)> GetAsync(string artist, string title, string album, TimeSpan duration, CancellationToken ct)
    {
        var url = "https://lrclib.net/api/get?artist_name=" + Uri.EscapeDataString(artist) + "&track_name=" + Uri.EscapeDataString(title)
                + (album.Length > 0 ? "&album_name=" + Uri.EscapeDataString(album) : "")
                + (duration > TimeSpan.Zero ? "&duration=" + (int)duration.TotalSeconds : "");
        using var r = await Http.GetAsync(url, ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return (null, null);
        r.EnsureSuccessStatusCode();
        var j = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
        return ((string?)j?["syncedLyrics"], (string?)j?["plainLyrics"]);
    }
}
