using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Themify.Desktop.Productivity.Common;

/// <summary>Toasts via Windows App SDK AppNotifications (unpackaged registration). Register once per process.</summary>
public static class Notifier
{
    private static bool _registered;
    public static string? Error { get; private set; }

    public static bool EnsureRegistered()
    {
        if (_registered) return true;
        try
        {
            if (!AppNotificationManager.IsSupported()) { Error = "Windows App SDK notifications are not supported on this system."; return false; }
            AppNotificationManager.Default.NotificationInvoked += (_, _) => { };
            try { AppNotificationManager.Default.Register(); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x800700B7)) { } // already registered by another utility in this process
            _registered = true;
            Error = null;
        }
        catch (Exception ex) { Error = "Notification registration failed: " + ex.Message; }
        return _registered;
    }

    public static void Show(string title, string body, bool alarm = false)
    {
        if (!EnsureRegistered()) return;
        try
        {
            var b = new AppNotificationBuilder().AddText(title).AddText(body);
            if (alarm) b.SetScenario(AppNotificationScenario.Reminder).AddButton(new AppNotificationButton("Dismiss").AddArgument("action", "dismiss"));
            AppNotificationManager.Default.Show(b.BuildNotification());
        }
        catch (Exception ex) { Error = "Notification failed: " + ex.Message; }
    }
}
