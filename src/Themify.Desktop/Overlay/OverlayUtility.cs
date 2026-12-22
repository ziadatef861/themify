using Microsoft.UI.Dispatching;
using Themify.Core.Services;
using Themify.Desktop.Productivity.Common;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Overlay;

/// <summary>
/// Performance overlay. Sampling (≤ 1 Hz) runs only while the window is shown; the only idle work is a
/// 2 s SHQueryUserNotificationState poll when fullscreen-triggered modes are on, paused while the session is locked or the display is off.
/// </summary>
public sealed class OverlayUtility : IDesktopUtility
{
    public string Id => "overlay";
    public string DisplayName => "Performance Overlay";
    public UtilityStatus Status { get; private set; } = UtilityStatus.Stopped;
    public string? StatusReason { get; private set; }

    private OverlayWindow? _window;
    private OverlaySampler? _sampler;
    private HotkeyHost? _hotkeys;
    private int _hotkeyId;
    private DispatcherQueue? _dq;
    private DispatcherQueueTimer? _fullscreenPoll;
    private bool _userVisible = true, _fullscreen, _onlyFullscreen, _gameStrip, _showFps;
    private string _layout = OverlayLayout.Compact, _activeLayout = OverlayLayout.Compact, _pingHost = "";

    public void Start(UtilitySettings settings)
    {
        try
        {
            _dq = DispatcherQueue.GetForCurrentThread();
            _hotkeys = new HotkeyHost();
            DesktopServices.ActiveChanged += OnSession;
            _fullscreenPoll = _dq.CreateTimer();
            _fullscreenPoll.Interval = TimeSpan.FromSeconds(2);
            _fullscreenPoll.Tick += (_, _) => PollFullscreen();
            Status = UtilityStatus.Running;
            Apply(settings);
        }
        catch (Exception ex)
        {
            Stop();
            Status = UtilityStatus.Failed;
            StatusReason = "Overlay could not start: " + ex.Message;
        }
    }

    public void Apply(UtilitySettings s)
    {
        if (Status != UtilityStatus.Running) return;
        var l = Cfg.Get(s, "layout", OverlayLayout.Compact);
        _layout = l is OverlayLayout.Expanded or OverlayLayout.Strip ? l : OverlayLayout.Compact;
        _onlyFullscreen = Cfg.Get(s, "onlyFullscreen", false);
        _gameStrip = Cfg.Get(s, "gameStrip", true);
        _showFps = Cfg.Get(s, "showFps", true);
        var ping = Cfg.Get(s, "pingHost", "") ?? "";
        var interval = TimeSpan.FromMilliseconds(Cfg.Int(s, "intervalMs", 1000, 1000, 10000));

        _window?.CloseForGood();
        _window = new OverlayWindow(Palette.For(s.Preset, Cfg.Get<string?>(s, "accent", null)));
        _window.Configure(Cfg.Get(s, "corner", "topRight"), Cfg.Int(s, "offsetX", 0, -4000, 4000), Cfg.Int(s, "offsetY", 0, -4000, 4000),
            Cfg.Dbl(s, "opacity", 0.9, 0.2, 1), Cfg.Get(s, "clickThrough", true), Cfg.Get(s, "topmost", true));

        _sampler?.Dispose();
        _pingHost = ping;
        _sampler = new OverlaySampler(() => new SystemMetricSource(_pingHost, _showFps), interval);
        _sampler.Sampled += snap => _dq?.TryEnqueue(() => { if (_window?.IsShown == true) _window.Update(snap, _activeLayout, _showFps); });

        _hotkeys!.Unregister(_hotkeyId);
        StatusReason = _hotkeys.Register(Cfg.Get(s, "hotkey", "Ctrl+Shift+F10"), () => { _userVisible = !_userVisible; Refresh(); }, out _hotkeyId);
        if (_showFps && !Environment.IsPrivilegedProcess)
            StatusReason = ((StatusReason ?? "") + " FPS needs Themify.Desktop to run as administrator (ETW present events).").Trim();
        PollFullscreen();
        Refresh();
    }

    public void Stop()
    {
        DesktopServices.ActiveChanged -= OnSession;
        _fullscreenPoll?.Stop(); _fullscreenPoll = null;
        _sampler?.Dispose(); _sampler = null;
        _hotkeys?.Dispose(); _hotkeys = null; _hotkeyId = 0;
        _window?.CloseForGood(); _window = null;
        Status = UtilityStatus.Stopped;
        StatusReason = null;
    }

    public void Activate() { _userVisible = !_userVisible; Refresh(); }

    private void OnSession() => Refresh();

    private void PollFullscreen()
    {
        if (!DesktopServices.IsActive) return;
        _fullscreen = Native.SHQueryUserNotificationState(out var st) == 0 && OverlayLayout.IsFullscreenState(st);
        Refresh();
    }

    private void Refresh()
    {
        if (_window is null || _sampler is null || _fullscreenPoll is null) return;
        var needsPoll = (_onlyFullscreen || _gameStrip) && _userVisible && DesktopServices.IsActive;
        if (needsPoll && !_fullscreenPoll.IsRunning) _fullscreenPoll.Start();
        else if (!needsPoll && _fullscreenPoll.IsRunning) _fullscreenPoll.Stop();

        var (show, layout) = OverlayLayout.Decide(_userVisible, !DesktopServices.IsActive, _fullscreen, _layout, _onlyFullscreen, _gameStrip);
        _activeLayout = layout;
        if (show && !_window.IsShown) _window.ShowAt(activate: false);
        else if (!show && _window.IsShown) _window.Hide();
        _sampler.SetVisible(show);
    }
}
