using Microsoft.UI.Xaml.Media.Imaging;
using Themify.Desktop.Runtime;
using Windows.Media.Control;

namespace Themify.Desktop.Media;

public sealed record NowPlaying(string Title, string Artist, string Album, string AppId, bool Playing,
    TimeSpan Position, TimeSpan Duration, DateTimeOffset PositionUpdated, BitmapImage? Artwork)
{
    /// <summary>Position extrapolated from the last timeline update while playing.</summary>
    public TimeSpan LivePosition => Playing ? Min(Position + (DateTimeOffset.Now - PositionUpdated), Duration) : Position;
    static TimeSpan Min(TimeSpan a, TimeSpan b) => b > TimeSpan.Zero && a > b ? b : a;
}

/// <summary>
/// Shared wrapper over GlobalSystemMediaTransportControlsSessionManager (current session only).
/// Events are marshalled to the UI thread. Ref-counted so nothing listens when no window needs it.
/// </summary>
public sealed class MediaSessions
{
    static MediaSessions? _instance;
    static int _refs;
    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    GlobalSystemMediaTransportControlsSession? _session;
    public NowPlaying? Current { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;
    /// <summary>User's pick when several apps publish sessions; null = follow Windows' current session.</summary>
    public string? Pinned { get; private set; }
    public IReadOnlyList<string> SessionIds { get; private set; } = [];

    public static string FriendlyName(string appId)
    {
        var s = appId.Split('!')[0];
        s = s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
        var us = s.IndexOf('_');            // packaged family name: Publisher.App_hash
        if (us > 0) s = s[..us];
        var dot = s.LastIndexOf('.');
        return dot >= 0 && dot < s.Length - 1 ? s[(dot + 1)..] : s;
    }

    public void Pin(string? appId) { Pinned = appId; Pick(); }

    void Pick()
    {
        if (_mgr is null) return;
        var all = _mgr.GetSessions();
        SessionIds = all.Select(x => x.SourceAppUserModelId).Distinct().ToList();
        var s = (Pinned is null ? null : all.FirstOrDefault(x => x.SourceAppUserModelId == Pinned)) ?? _mgr.GetCurrentSession();
        if (s?.SourceAppUserModelId != _session?.SourceAppUserModelId || s is null || _session is null) Attach(s);
        else DesktopServices.Post(() => Changed?.Invoke());
    }

    public static MediaSessions Acquire()
    {
        _refs++;
        if (_instance is null) { _instance = new MediaSessions(); _ = _instance.InitAsync(); }
        return _instance;
    }

    public static void Release()
    {
        if (--_refs > 0 || _instance is null) return;
        _instance.Detach();
        if (_instance._mgr is not null) { _instance._mgr.CurrentSessionChanged -= _instance.OnSessionChanged; _instance._mgr.SessionsChanged -= _instance.OnSessions; }
        _instance = null;
    }

    async Task InitAsync()
    {
        try
        {
            _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _mgr.CurrentSessionChanged += OnSessionChanged;
            _mgr.SessionsChanged += OnSessions;
            Pick();
        }
        catch (Exception e)
        {
            Error = "Media session API unavailable: " + e.Message;
            DesktopServices.Post(() => Changed?.Invoke());
        }
    }

    void OnSessionChanged(GlobalSystemMediaTransportControlsSessionManager m, CurrentSessionChangedEventArgs _) => Pick();
    void OnSessions(GlobalSystemMediaTransportControlsSessionManager m, SessionsChangedEventArgs _) => Pick();

    void Attach(GlobalSystemMediaTransportControlsSession? s)
    {
        Detach();
        _session = s;
        if (s is not null)
        {
            s.MediaPropertiesChanged += OnProps;
            s.PlaybackInfoChanged += OnPlayback;
            s.TimelinePropertiesChanged += OnTimeline;
        }
        _ = RefreshAsync(true);
    }

    void Detach()
    {
        if (_session is null) return;
        _session.MediaPropertiesChanged -= OnProps;
        _session.PlaybackInfoChanged -= OnPlayback;
        _session.TimelinePropertiesChanged -= OnTimeline;
        _session = null;
    }

    void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => _ = RefreshAsync(true);
    void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => _ = RefreshAsync(false);
    void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e) => _ = RefreshAsync(false);

    async Task RefreshAsync(bool props)
    {
        var s = _session;
        if (s is null) { DesktopServices.Post(() => { Current = null; Changed?.Invoke(); }); return; }
        try
        {
            var p = props || Current is null ? await s.TryGetMediaPropertiesAsync() : null;
            var pb = s.GetPlaybackInfo();
            var tl = s.GetTimelineProperties();
            var stream = p?.Thumbnail is { } t ? await t.OpenReadAsync() : null;
            DesktopServices.Post(async () =>
            {
                var art = Current?.Artwork;
                if (p is not null)
                {
                    art = null;
                    if (stream is not null)
                    {
                        art = new BitmapImage { DecodePixelWidth = 256 };
                        try { await art.SetSourceAsync(stream); } catch (Exception) { art = null; }
                    }
                }
                Current = new NowPlaying(p?.Title ?? Current?.Title ?? "", p?.Artist ?? Current?.Artist ?? "", p?.AlbumTitle ?? Current?.Album ?? "",
                    s.SourceAppUserModelId, pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    tl.Position, tl.EndTime - tl.StartTime, tl.LastUpdatedTime, art);
                Changed?.Invoke();
            });
        }
        catch (Exception e) { Log.Error("media refresh", e); }
    }

    public async Task PlayPauseAsync() { if (_session is { } s) await s.TryTogglePlayPauseAsync(); }
    public async Task NextAsync() { if (_session is { } s) await s.TrySkipNextAsync(); }
    public async Task PreviousAsync() { if (_session is { } s) await s.TrySkipPreviousAsync(); }
    public async Task SeekAsync(TimeSpan pos) { if (_session is { } s) await s.TryChangePlaybackPositionAsync(pos.Ticks); }
    public bool CanSeek => _session?.GetPlaybackInfo().Controls.IsPlaybackPositionEnabled == true;
}
