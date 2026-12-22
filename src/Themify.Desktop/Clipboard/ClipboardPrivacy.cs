namespace Themify.Desktop.ClipboardHistory; // not ".Clipboard": would shadow the WinRT Clipboard type in Themify.Desktop.*

/// <summary>
/// Windows clipboard privacy conventions (learn.microsoft.com "Cloud Clipboard and Clipboard History Formats"):
/// ExcludeClipboardContentFromMonitorProcessing present → never read; CanIncludeInClipboardHistory = 0 → not for history;
/// CanUploadToCloudClipboard = 0 → treated as sensitive too. "Clipboard Viewer Ignore" is the older password-manager convention.
/// </summary>
public static class ClipboardPrivacy
{
    public const string ExcludeFormat = "ExcludeClipboardContentFromMonitorProcessing";
    public const string HistoryFormat = "CanIncludeInClipboardHistory";
    public const string CloudFormat = "CanUploadToCloudClipboard";
    public const string ViewerIgnoreFormat = "Clipboard Viewer Ignore";

    /// <param name="formats">Registered format names present on the clipboard, with their DWORD value when it could be read.</param>
    /// <returns>Null when the content may be captured, else the reason it was skipped.</returns>
    public static string? SkipReason(IReadOnlyDictionary<string, uint?> formats, string? sourceProcess, IEnumerable<string> excludedApps, bool paused)
    {
        if (paused) return "paused";
        if (formats.ContainsKey(ExcludeFormat)) return "source excluded content from clipboard monitors";
        if (formats.ContainsKey(ViewerIgnoreFormat)) return "source asked clipboard viewers to ignore content";
        if (formats.TryGetValue(HistoryFormat, out var h) && h == 0) return "source disallowed clipboard history";
        if (formats.TryGetValue(CloudFormat, out var c) && c == 0) return "source disallowed cloud clipboard (sensitive)";
        if (sourceProcess is { Length: > 0 } p && excludedApps.Any(a => Normalize(a) == Normalize(p))) return $"{p} is an excluded app";
        return null;
    }

    private static string Normalize(string app)
    {
        app = Path.GetFileName(app.Trim()).ToLowerInvariant();
        return app.EndsWith(".exe") ? app[..^4] : app;
    }
}
