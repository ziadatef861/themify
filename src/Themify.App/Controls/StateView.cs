using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Themify.App.Controls;

public enum ViewState { Hidden, Loading, Empty, Error }

/// <summary>Shared empty / loading / error state with an optional action.</summary>
public sealed class StateView : UserControl
{
    readonly ProgressRing _ring = new() { Width = 28, Height = 28, IsActive = false };
    readonly FontIcon _icon = new() { FontSize = 28 };
    readonly TextBlock _title = new() { FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _message = new() { FontSize = 13, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
    readonly Button _action = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };

    public event EventHandler? ActionClicked;

    public StateView()
    {
        _message.Foreground = (Brush)Application.Current.Resources["TfTextSecondaryBrush"];
        _icon.Foreground = (Brush)Application.Current.Resources["TfTextTertiaryBrush"];
        _action.Style = (Style)Application.Current.Resources["TfButton"];
        _action.Click += (_, _) => ActionClicked?.Invoke(this, EventArgs.Empty);
        Content = new StackPanel
        {
            Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(24), Children = { _ring, _icon, _title, _message, _action },
        };
        Set(ViewState.Hidden);
    }

    public void Set(ViewState state, string title = "", string message = "", string? action = null)
    {
        Visibility = state == ViewState.Hidden ? Visibility.Collapsed : Visibility.Visible;
        _ring.IsActive = state == ViewState.Loading;
        _ring.Visibility = state == ViewState.Loading ? Visibility.Visible : Visibility.Collapsed;
        _icon.Visibility = state == ViewState.Loading ? Visibility.Collapsed : Visibility.Visible;
        _icon.Glyph = state == ViewState.Error ? "" : "";
        _title.Text = state == ViewState.Loading && title.Length == 0 ? "Loading…" : title;
        _message.Text = message;
        _message.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _action.Content = action;
        _action.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
