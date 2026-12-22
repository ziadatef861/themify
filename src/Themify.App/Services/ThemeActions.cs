using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.App.Services;

/// <summary>Apply / try-on flows shared by Dashboard, Library and Editor. Marks the theme active once the engine confirms.</summary>
public static class ThemeActions
{
    static string? _pendingId;
    static bool _hooked;

    static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        AppServices.Preview.StateChanged += (_, _) =>
        {
            if (AppServices.Preview.State == PreviewState.Kept && _pendingId is { } id)
            {
                _pendingId = null;
                _ = MarkActiveAsync(id);
            }
            else if (AppServices.Preview.State is PreviewState.Reverted or PreviewState.Failed or PreviewState.Simulated)
                _pendingId = null;
        };
    }

    static async Task MarkActiveAsync(string id)
    {
        var s = AppServices.Settings.Current;
        s.ActiveThemeId = id;
        AppServices.Settings.Save(s);
        try { await AppServices.Library.MarkUsedAsync(id); } catch (Exception ex) { Log.Error("MarkUsed failed", ex); }
        AppServices.Activity.Add("theme", $"Active theme set to {id}");
    }

    public static Task TryOnDesktopAsync(ThemeDocument theme) => Ui.RunAsync("Try on desktop", async () =>
    {
        Hook();
        _pendingId = theme.Id;
        AppServices.Activity.Add("preview", $"Preview started: {theme.Name}");
        await AppServices.Preview.TryOnDesktopAsync(theme);
    });

    public static async Task ApplyAsync(ThemeDocument theme)
    {
        if (!await Ui.ConfirmAsync($"Apply “{theme.Name}”?",
                "This changes your desktop now without the 15-second safety countdown. Every change is journaled and can be restored from Backup & Restore.",
                "Apply")) return;
        await Ui.RunAsync("Apply theme", async () =>
        {
            Hook();
            _pendingId = theme.Id;
            AppServices.Activity.Add("apply", $"Apply requested: {theme.Name}");
            await AppServices.Preview.ApplyAsync(theme);
        });
    }

    public static bool PreviewActive => AppServices.Preview.State is PreviewState.PreviewActive or PreviewState.AwaitingConfirmation;
}
