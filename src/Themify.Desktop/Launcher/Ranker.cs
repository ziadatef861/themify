namespace Themify.Desktop.Launcher;

/// <summary>Launcher match scoring. Higher is better; -1 = no match.</summary>
public static class Ranker
{
    public static int Score(string query, string name, int usage = 0, bool pinned = false)
    {
        var q = query.Trim().ToLowerInvariant();
        var n = name.ToLowerInvariant();
        if (q.Length == 0) return 0;
        int s;
        if (n == q) s = 1000;
        else if (n.StartsWith(q, StringComparison.Ordinal)) s = 800;
        else if (Words(n).Any(w => w.StartsWith(q, StringComparison.Ordinal))) s = 600;
        else if (Initials(n).StartsWith(q, StringComparison.Ordinal) && q.Length >= 2) s = 500;
        else if (n.Contains(q, StringComparison.Ordinal)) s = 400;
        else if (Subsequence(q, n) is var gaps and >= 0) s = Math.Max(100, 300 - gaps * 10);
        else return -1;
        return s + Math.Min(usage, 50) * 4 + (pinned ? 50 : 0) - Math.Min(n.Length, 40) / 4;
    }

    public static IEnumerable<T> Rank<T>(IEnumerable<T> items, string query, Func<T, string> name, Func<T, int> usage, Func<T, bool> pinned) =>
        items.Select(i => (i, s: Score(query, name(i), usage(i), pinned(i)))).Where(x => x.s >= 0)
             .OrderByDescending(x => x.s).ThenBy(x => name(x.i), StringComparer.OrdinalIgnoreCase).Select(x => x.i);

    static IEnumerable<string> Words(string n) => n.Split([' ', '-', '_', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
    static string Initials(string n) => string.Concat(Words(n).Select(w => w[0]));

    /// <summary>Characters of q appear in order in n; returns the number of skipped characters, -1 if not a subsequence.</summary>
    static int Subsequence(string q, string n)
    {
        int j = 0, gaps = 0, start = -1;
        for (var i = 0; i < n.Length && j < q.Length; i++)
        {
            if (n[i] == q[j]) { if (start < 0) start = i; j++; }
            else if (start >= 0) gaps++;
        }
        return j == q.Length ? gaps : -1;
    }
}
