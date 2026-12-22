using Themify.Core.Services;

namespace Themify.App.Services;

/// <summary>Local log file only (logs/app.log). No telemetry.</summary>
public static class Log
{
    static readonly object Gate = new();
    public static string FilePath => Path.Combine(ThemifyPaths.Logs, "app.log");

    public static void Info(string message)
    {
        if (AppServices.Prefs?.Current.LogLevel == "Error" || AppServices.Settings?.Current.KeepDiagnosticLogs == false) return;
        Write("INFO", message);
    }

    /// <summary>Always written: startup timing is needed to verify the startup budget.</summary>
    public static void Metric(string message) => Write("METRIC", message);

    public static void Prune(int days)
    {
        try
        {
            if (!Directory.Exists(ThemifyPaths.Logs)) return;
            foreach (var f in new DirectoryInfo(ThemifyPaths.Logs).EnumerateFiles("*.log"))
                if (f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-Math.Max(1, days))) f.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(ThemifyPaths.Logs);
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:O} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { } // logging must never take the app down
        catch (UnauthorizedAccessException) { }
    }
}
