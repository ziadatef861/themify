using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop.QuickControls;

/// <summary>Global microphone mute: RegisterHotKey (default Ctrl+Shift+M) toggling every active capture endpoint, with an OSD.</summary>
internal sealed class MicMuteController : IDisposable
{
    int _hotkey;
    string? _spec;
    UtilityWindow? _osd;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? _hide;
    public string? HotkeyUsed { get; private set; }
    public string? HotkeyError { get; private set; }
    public event Action? Changed;

    public void Configure(string? spec)
    {
        if (spec == _spec && _hotkey != 0) return;
        Hotkeys.Unregister(_hotkey);
        _spec = spec;
        (_hotkey, HotkeyUsed, HotkeyError) = Hotkeys.Register([string.IsNullOrWhiteSpace(spec) ? "Ctrl+Shift+M" : spec], () => Toggle());
    }

    public static bool? State()
    {
        try { return MicMute.State(CoreAudio.Instance); }
        catch (Exception e) { Log.Error("mic state", e); return null; }
    }

    public bool? Toggle()
    {
        bool? muted;
        try { muted = MicMute.Toggle(CoreAudio.Instance); }
        catch (Exception e) { Log.Error("mic toggle", e); muted = null; }
        ShowOsd(muted);
        Changed?.Invoke();
        return muted;
    }

    void ShowOsd(bool? muted)
    {
        if (_osd is null)
        {
            _osd = new UtilityWindow("Themify microphone", WindowLayer.Topmost) { Acrylic = true };
            _osd.SetClickThrough(true);
            _hide = DesktopServices.Dispatcher!.CreateTimer();
            _hide.Interval = TimeSpan.FromMilliseconds(1500);
            _hide.IsRepeating = false;
            _hide.Tick += (_, _) => _osd?.AppWindow.Hide();
        }
        _osd.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, Padding = new Thickness(18, 10, 18, 10), RequestedTheme = ElementTheme.Dark,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = muted == false ? "" : "", FontSize = 18 },
                new TextBlock { Text = muted switch { true => "Microphone muted", false => "Microphone on", null => "No microphone found" }, FontSize = 15, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var mon = Native.Monitors().FirstOrDefault(m => m.Primary) ?? Native.Monitors()[0];
        int w = PlacementMath.Scale(230, mon.Dpi), h = PlacementMath.Scale(48, mon.Dpi);
        _osd.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(mon.Work.Left + (mon.Work.Width - w) / 2, mon.Work.Bottom - h - PlacementMath.Scale(80, mon.Dpi), w, h));
        _osd.ShowNoActivate();
        _hide!.Stop(); _hide.Start();
    }

    public void Dispose()
    {
        Hotkeys.Unregister(_hotkey);
        _hotkey = 0;
        _hide?.Stop();
        _osd?.Close();
        _osd = null;
    }
}
