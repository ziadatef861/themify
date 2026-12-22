namespace Themify.App.Services;

/// <summary>
/// App-owned preferences that AppSettings does not (yet) carry. Stored in ui-prefs.json next to settings.json.
/// shortcut: separate file until AppSettings gains AllowOnlinePreviews/LogLevel (requested as a contract change).
/// </summary>
public sealed class UiPrefs
{
    public bool AllowOnlinePreviews { get; set; }
    public string LogLevel { get; set; } = "Info"; // Info | Error
}
