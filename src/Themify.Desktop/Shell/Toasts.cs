using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Shell;

/// <summary>Windows App SDK app notifications for an unpackaged process (registered on first use).</summary>
internal static class Toasts
{
    static bool? _registered;
    public static string? Error { get; private set; }

    public static bool Show(string title, string body)
    {
        if (_registered is null)
        {
            try
            {
                AppNotificationManager.Default.NotificationInvoked += (_, _) => { }; // must be wired before Register
                AppNotificationManager.Default.Register();
                _registered = true;
            }
            catch (Exception e) { _registered = false; Error = "App notifications unavailable: " + e.Message; Log.Error("toast register", e); }
        }
        if (_registered != true) return false;
        try
        {
            AppNotificationManager.Default.Show(new AppNotificationBuilder().AddText(title).AddText(body).BuildNotification());
            return true;
        }
        catch (Exception e) { Error = "Could not show notification: " + e.Message; return false; }
    }

    public static void Unregister()
    {
        if (_registered == true) try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }
}
