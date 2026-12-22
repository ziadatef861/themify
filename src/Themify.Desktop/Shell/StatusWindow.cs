using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Shell;

/// <summary>"show" target: every discovered utility with its live status, reason, enable toggle and Open.</summary>
internal sealed class StatusWindow : Window
{
    readonly UtilityHost _host;
    readonly Action<string, bool> _setEnabled;
    readonly Action<string> _open;
    readonly StackPanel _list = new() { Spacing = 8 };

    public StatusWindow(UtilityHost host, Action<string, bool> setEnabled, Action<string> open)
    {
        _host = host; _setEnabled = setEnabled; _open = open;
        Title = "Themify Desktop";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(560 * Scale()), (int)(640 * Scale())));
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Padding = new Thickness(24), Spacing = 16,
                Children = { new TextBlock { Text = "Desktop utilities", FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, _list },
            },
        };
        Render();
        host.StatusChanged += OnStatus;
        Closed += (_, _) => host.StatusChanged -= OnStatus;
    }

    double Scale() => Native.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
    void OnStatus(object? s, EventArgs e) => DesktopServices.Post(Render);

    void Render()
    {
        _list.Children.Clear();
        foreach (var u in _host.Utilities.OrderBy(u => u.DisplayName))
        {
            var (st, reason) = _host.StatusOf(u);
            var running = st == UtilityStatus.Running;
            var enabled = DesktopServices.Store?.Current.Utilities.GetValueOrDefault(u.Id)?.Enabled == true;
            var toggle = new ToggleSwitch { IsOn = enabled, OnContent = "", OffContent = "", MinWidth = 0 };
            toggle.Toggled += (_, _) => _setEnabled(u.Id, toggle.IsOn);
            var open = new Button { Content = "Open", IsEnabled = running, Margin = new Thickness(8, 0, 0, 0) };
            open.Click += (_, _) => _open(u.Id);
            var text = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = u.DisplayName, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    new TextBlock { Text = st + (reason is null ? "" : " — " + reason), TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12 },
                },
            };
            var row = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } } };
            row.Children.Add(text);
            Grid.SetColumn(toggle, 1); row.Children.Add(toggle);
            Grid.SetColumn(open, 2); row.Children.Add(open);
            _list.Children.Add(new Border
            {
                Child = row, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(8),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            });
        }
    }
}
