using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Themify.App.Controls;

/// <summary>Pill badge for support status, preview state and runtime status. Status text drives color.</summary>
public sealed class StatusBadge : UserControl
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status), typeof(string),
        typeof(StatusBadge), new PropertyMetadata(null, (d, _) => ((StatusBadge)d).Render()));

    public string? Status { get => (string?)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }

    readonly Border _border = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 8, 2) };
    readonly TextBlock _text = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };

    public StatusBadge()
    {
        _border.Child = _text;
        Content = _border;
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
    }

    public StatusBadge(string status) : this() => Status = status;

    void Render()
    {
        var s = Status ?? "";
        var (key, label) = s switch
        {
            "Supported" or "Running" or "Kept" or "Enabled" or "Connected" or "Ok" or "Saved" => ("TfSupportedBrush", Label(s)),
            "VersionGated" or "AwaitingConfirmation" or "PreviewActive" or "Applying" or "Pending" or "Unsaved" => ("TfVersionGatedBrush", Label(s)),
            "Experimental" or "Simulated" or "Ready" => ("TfExperimentalBrush", Label(s)),
            "Failed" or "Error" => ("TfFailedBrush", Label(s)),
            _ => ("TfUnavailableBrush", Label(s)),
        };
        var c = ((SolidColorBrush)Application.Current.Resources[key]).Color;
        _text.Text = label;
        _text.Foreground = new SolidColorBrush(c);
        _border.Background = new SolidColorBrush(Color.FromArgb(0x24, c.R, c.G, c.B));
        _border.BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, c.R, c.G, c.B));
        _border.BorderThickness = new Thickness(1);
        AutomationProperties.SetName(this, "Status: " + label);
    }

    static string Label(string s) => s switch
    {
        "VersionGated" => "Version-gated",
        "NotBuilt" => "Not built",
        "PreviewActive" => "Preview active",
        "AwaitingConfirmation" => "Awaiting confirmation",
        _ => s,
    };
}
