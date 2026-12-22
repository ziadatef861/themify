namespace Themify.Desktop.Widgets;

/// <summary>Markdown-lite for the custom widget: "# ", "## " headings, "- " bullets, **bold** spans, plain paragraphs.</summary>
public static class MarkdownLite
{
    public enum Kind { H1, H2, Bullet, Text }
    public sealed record Line(Kind Kind, IReadOnlyList<(string Text, bool Bold)> Spans);

    public static List<Line> Parse(string text) => text.Replace("\r", "").Split('\n').Select(raw =>
    {
        var (kind, body) = raw.StartsWith("## ") ? (Kind.H2, raw[3..]) : raw.StartsWith("# ") ? (Kind.H1, raw[2..])
            : raw.StartsWith("- ") || raw.StartsWith("* ") ? (Kind.Bullet, raw[2..]) : (Kind.Text, raw);
        var parts = body.Split("**");
        // an unmatched trailing ** keeps its text plain
        var spans = parts.Select((p, i) => (p, i % 2 == 1 && (parts.Length % 2 == 1 || i < parts.Length - 1))).Where(s => s.p.Length > 0).ToList();
        return new Line(kind, spans);
    }).ToList();
}
