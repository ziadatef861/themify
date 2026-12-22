using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Themify.App.Services;

/// <summary>Dialog, picker and dispatcher helpers bound to the main window.</summary>
public static class Ui
{
    static XamlRoot Root => App.Window.Content.XamlRoot;
    static IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(App.Window);

    public static void OnUi(Action a)
    {
        var q = App.Window.DispatcherQueue;
        if (q.HasThreadAccess) a(); else q.TryEnqueue(() => a());
    }

    public static async Task<bool> ConfirmAsync(string title, string message, string primary, bool destructive = false)
    {
        var d = new ContentDialog
        {
            XamlRoot = Root, Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary, CloseButtonText = "Cancel", DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
            RequestedTheme = ((FrameworkElement)App.Window.Content).ActualTheme,
        };
        return await d.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<string?> PromptAsync(string title, string label, string initial = "")
    {
        var box = new TextBox { Header = label, Text = initial, MinWidth = 320 };
        var d = new ContentDialog
        {
            XamlRoot = Root, Title = title, Content = box, PrimaryButtonText = "OK", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, RequestedTheme = ((FrameworkElement)App.Window.Content).ActualTheme,
        };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        return await d.ShowAsync() == ContentDialogResult.Primary && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    public static async Task ShowAsync(string title, object content, string close = "Close")
    {
        var d = new ContentDialog
        {
            XamlRoot = Root, Title = title, CloseButtonText = close,
            Content = content as UIElement ?? new TextBlock { Text = content?.ToString(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            RequestedTheme = ((FrameworkElement)App.Window.Content).ActualTheme,
        };
        await d.ShowAsync();
    }

    /// <summary>Runs an action; failures are logged and shown, never swallowed.</summary>
    public static async Task<bool> RunAsync(string what, Func<Task> action)
    {
        try { await action(); return true; }
        catch (Exception ex)
        {
            Log.Error(what, ex);
            await ShowAsync($"{what} failed", ex.Message);
            return false;
        }
    }

    public static async Task<string?> PickSaveAsync(string suggestedName, string typeLabel, string ext)
    {
        var p = new FileSavePicker { SuggestedFileName = suggestedName, SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        p.FileTypeChoices.Add(typeLabel, new List<string> { ext });
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        return (await p.PickSaveFileAsync())?.Path;
    }

    public static async Task<string?> PickOpenAsync(params string[] exts)
    {
        var p = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        foreach (var e in exts) p.FileTypeFilter.Add(e);
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        return (await p.PickSingleFileAsync())?.Path;
    }

    public static async Task<string?> PickFolderAsync()
    {
        var p = new FolderPicker();
        p.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        return (await p.PickSingleFolderAsync())?.Path;
    }

    /// <summary>True when transitions should be skipped (app setting or Windows "Animation effects" off).</summary>
    public static bool ReduceMotion =>
        AppServices.Settings.Current.ReduceMotion || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
}
