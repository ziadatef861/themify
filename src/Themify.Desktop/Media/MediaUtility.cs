using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Themify.Core.Services;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop.Media;

public sealed class MediaUtility : IDesktopUtility
{
    public string Id => "media";
    public string DisplayName => "Media Center";
    public UtilityStatus Status { get; private set; }
    public string? StatusReason { get; private set; }
    internal UtilitySettings Settings { get; private set; } = new();
    MediaWindow? _window;

    public void Start(UtilitySettings settings)
    {
        Settings = settings;
        Status = UtilityStatus.Running;
        StatusReason = LyricsOn ? "Lyrics from LRCLIB enabled (network)" : null;
        if (DesktopServices.Get(Id, settings, "open") is JsonValue v && v.TryGetValue<bool>(out var o) && o) Activate();
    }

    internal bool LyricsOn => DesktopServices.Get(Id, Settings, "lyrics") is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public void Apply(UtilitySettings settings)
    {
        Settings = settings;
        StatusReason = LyricsOn ? "Lyrics from LRCLIB enabled (network)" : null;
        _window?.ApplySettings();
    }

    public void Stop() { _window?.Close(); _window = null; Status = UtilityStatus.Stopped; }

    public void Activate()
    {
        if (_window is null)
        {
            _window = new MediaWindow(this);
            _window.Closed += (_, _) => _window = null;
        }
        _window.ShowNoActivate();
        _window.Activate();
        DesktopServices.SaveState(Id, c => c["open"] = true);
    }

    internal void Closing() => DesktopServices.SaveState(Id, c => c["open"] = false);
}

/// <summary>Compact / expanded player: artwork, controls, seek, volume, session picker, synced lyrics.</summary>
internal sealed class MediaWindow : UtilityWindow
{
    readonly MediaUtility _u;
    readonly MediaSessions _m;
    readonly DispatcherQueueTimer _timer;
    readonly Border _art = new() { CornerRadius = new CornerRadius(12) };
    readonly TextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _artist = new() { FontSize = 13, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _pos = new() { FontSize = 11, Opacity = 0.6 }, _dur = new() { FontSize = 11, Opacity = 0.6 };
    readonly Slider _seek = new() { Minimum = 0, Maximum = 1, StepFrequency = 0.001, IsThumbToolTipEnabled = false };
    readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Width = 110, IsThumbToolTipEnabled = false };
    readonly FontIcon _playGlyph = new() { Glyph = "", FontSize = 18 };
    readonly ComboBox _sessions = new() { MinWidth = 140, FontSize = 12 };
    readonly StackPanel _lyrics = new() { Spacing = 6 };
    readonly ScrollViewer _lyricsView;
    readonly Grid _root;
    bool _seeking, _syncingSessions;
    List<(TimeSpan At, string Text)> _lines = [];
    string? _plain, _lyricsFor, _lyricsError;
    int _activeLine = -2;
    CancellationTokenSource? _lyricsCts;

    bool Expanded => (bool?)DesktopServices.Get(_u.Id, _u.Settings, "expanded") ?? false;

    public MediaWindow(MediaUtility u) : base("Themify Media", WindowLayer.Normal)
    {
        _u = u;
        Acrylic = true;
        _m = MediaSessions.Acquire();
        _m.Changed += Update;
        _timer = DesktopServices.Dispatcher!.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) => Tick();
        DesktopServices.ActiveChanged += Gate;
        Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated) RefreshVolume(); };

        _seek.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => _seeking = true), true);
        _seek.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(async (_, _) =>
        {
            _seeking = false;
            if (_m.Current is { } n && n.Duration > TimeSpan.Zero) await _m.SeekAsync(n.Duration * _seek.Value);
        }), true);
        _volume.ValueChanged += (_, e) =>
        {
            if (_syncingSessions) return;
            try { if (CoreAudio.Instance.DefaultRender() is { } ep) ep.Volume = (float)(e.NewValue / 100); }
            catch (Exception ex) { Log.Error("volume", ex); }
        };
        _sessions.SelectionChanged += (_, _) =>
        {
            if (_syncingSessions || _sessions.SelectedItem is not ComboBoxItem it) return;
            _m.Pin(it.Tag as string);
        };

        var play = new Button { Content = _playGlyph, Width = 48, Height = 48, CornerRadius = new CornerRadius(24) };
        play.Click += async (_, _) => await _m.PlayPauseAsync();
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { Btn("", "Previous", () => _ = _m.PreviousAsync()), play, Btn("", "Next", () => _ = _m.NextAsync()) },
        };
        var expand = Btn(Expanded ? "" : "", "Expand or compact", () => DesktopServices.SaveState(_u.Id, c => c["expanded"] = !Expanded));
        var close = Btn("", "Close", () => { _u.Closing(); Close(); });
        var lyricsToggle = new ToggleButton { Content = new FontIcon { Glyph = "", FontSize = 14 }, IsChecked = _u.LyricsOn, Padding = new Thickness(8) };
        ToolTipService.SetToolTip(lyricsToggle, "Synced lyrics from LRCLIB (uses the network)");
        lyricsToggle.Click += (_, _) => DesktopServices.SaveState(_u.Id, c => c["lyrics"] = lyricsToggle.IsChecked == true);

        var times = new Grid { ColumnDefinitions = { new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        times.Children.Add(_pos); Grid.SetColumn(_dur, 1); times.Children.Add(_dur);
        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _title, _artist } };
        var top = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        top.Children.Add(_art); Grid.SetColumn(info, 1); top.Children.Add(info);
        var winButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Children = { expand, close } };
        Grid.SetColumn(winButtons, 2); top.Children.Add(winButtons);
        var bottom = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new GridLength(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } } };
        bottom.Children.Add(_sessions);
        var vol = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { lyricsToggle, new FontIcon { Glyph = "", FontSize = 14, Opacity = 0.7 }, _volume } };
        Grid.SetColumn(vol, 2); bottom.Children.Add(vol);
        _lyricsView = new ScrollViewer { Content = _lyrics, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };

        _root = new Grid
        {
            Padding = new Thickness(16), RowSpacing = 6, RequestedTheme = ElementTheme.Dark,
            RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) } },
        };
        _root.Children.Add(top);
        Grid.SetRow(_seek, 1); _root.Children.Add(_seek);
        Grid.SetRow(times, 2); _root.Children.Add(times);
        Grid.SetRow(controls, 3); _root.Children.Add(controls);
        Grid.SetRow(bottom, 4); _root.Children.Add(bottom);
        Grid.SetRow(_lyricsView, 5); _root.Children.Add(_lyricsView);
        Content = _root;
        EnableDrag(top, 8, SavePlacement);
        Closed += (_, _) =>
        {
            _timer.Stop();
            _lyricsCts?.Cancel();
            DesktopServices.ActiveChanged -= Gate;
            _m.Changed -= Update;
            MediaSessions.Release();
        };
        ApplySettings();
        RefreshVolume();
        Update();
    }

    Button Btn(string glyph, string tip, Action a)
    {
        var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Padding = new Thickness(8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(b, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => a();
        return b;
    }

    public void ApplySettings()
    {
        var expanded = Expanded;
        var p = DesktopServices.State(_u.Id).GetValueOrDefault("placement") is JsonNode n ? n.Deserialize<Placement>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new Placement() : new Placement { X = 64, Y = 64 };
        p.Width = expanded ? 420 : 380;
        p.Height = expanded ? 560 : 230;
        Place(p);
        var art = expanded ? 120 : 64;
        _art.Width = _art.Height = art;
        _lyricsView.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _lyricsFor = null;
        Update();
    }

    void SavePlacement()
    {
        var pl = CapturePlacement(Expanded ? 420 : 380, Expanded ? 560 : 230);
        DesktopServices.SaveState(_u.Id, c => c["placement"] = JsonSerializer.SerializeToNode(pl, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    void RefreshVolume()
    {
        try
        {
            if (CoreAudio.Instance.DefaultRender() is { } ep) { _syncingSessions = true; _volume.Value = Math.Round(ep.Volume * 100); _volume.IsEnabled = true; }
            else _volume.IsEnabled = false;
        }
        catch (Exception e) { _volume.IsEnabled = false; ToolTipService.SetToolTip(_volume, "Volume unavailable: " + e.Message); }
        finally { _syncingSessions = false; }
    }

    // hidden = idle: the 250 ms progress/lyrics timer runs only while visible, unlocked and playing
    void Gate()
    {
        var run = AppWindow.IsVisible && DesktopServices.IsActive && _m.Current?.Playing == true;
        if (run) _timer.Start(); else _timer.Stop();
    }

    void Update()
    {
        var n = _m.Current;
        _title.Text = n?.Title is { Length: > 0 } t ? t : _m.Error ?? "Nothing playing";
        _artist.Text = n is null ? "Start playback in any app that shows Windows media controls" : n.Artist;
        _playGlyph.Glyph = n?.Playing == true ? "" : "";
        _art.Background = n?.Artwork is { } a ? new ImageBrush { ImageSource = a, Stretch = Stretch.UniformToFill } : (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        _art.Child = n?.Artwork is null ? new FontIcon { Glyph = "", FontSize = 24, Opacity = 0.6 } : null;
        _seek.IsEnabled = n is not null && _m.CanSeek && n.Duration > TimeSpan.Zero;

        _syncingSessions = true;
        _sessions.Items.Clear();
        _sessions.Items.Add(new ComboBoxItem { Content = "Automatic", Tag = null });
        foreach (var id in _m.SessionIds) _sessions.Items.Add(new ComboBoxItem { Content = MediaSessions.FriendlyName(id), Tag = id });
        _sessions.SelectedIndex = _m.Pinned is null ? 0 : Math.Max(0, _m.SessionIds.ToList().IndexOf(_m.Pinned) + 1);
        _sessions.Visibility = _m.SessionIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _syncingSessions = false;

        _ = LoadLyrics();
        Tick();
        Gate();
    }

    void Tick()
    {
        var n = _m.Current;
        if (n is null || n.Duration <= TimeSpan.Zero) { _pos.Text = _dur.Text = ""; if (!_seeking) _seek.Value = 0; return; }
        var p = n.LivePosition;
        if (!_seeking) _seek.Value = p / n.Duration;
        _pos.Text = Fmt(p); _dur.Text = Fmt(n.Duration);
        if (_lines.Count > 0) HighlightLyric(Lrc.IndexAt(_lines, p));
    }

    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    async Task LoadLyrics()
    {
        if (!Expanded) return;
        var n = _m.Current;
        var key = n is null ? null : $"{n.Artist}\u0001{n.Title}";
        if (key == _lyricsFor) return;
        _lyricsFor = key;
        _lines = []; _plain = null; _lyricsError = null; _activeLine = -2;
        _lyricsCts?.Cancel();
        if (!_u.LyricsOn) { RenderLyrics("Lyrics are off. Turn on the lyrics button to fetch synced lyrics from LRCLIB."); return; }
        if (n is null || n.Title.Length == 0) { RenderLyrics(""); return; }
        RenderLyrics("Looking up lyrics…");
        var cts = _lyricsCts = new CancellationTokenSource();
        try
        {
            var (synced, plain) = await LrcLib.GetAsync(n.Artist, n.Title, n.Album, n.Duration, cts.Token);
            if (cts.IsCancellationRequested) return;
            _lines = synced is null ? [] : Lrc.Parse(synced);
            _plain = plain;
            RenderLyrics(synced is null && plain is null ? "No lyrics found on LRCLIB for this track." : null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (!cts.IsCancellationRequested) RenderLyrics("Lyrics unavailable: " + e.Message);
        }
    }

    void RenderLyrics(string? message)
    {
        _lyrics.Children.Clear();
        if (message is not null) { _lyrics.Children.Add(new TextBlock { Text = message, Opacity = 0.6, TextWrapping = TextWrapping.Wrap }); return; }
        if (_lines.Count > 0)
            foreach (var (_, text) in _lines) _lyrics.Children.Add(new TextBlock { Text = text.Length == 0 ? "♪" : text, FontSize = 17, Opacity = 0.45, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.DetectFromContent });
        else _lyrics.Children.Add(new TextBlock { Text = _plain ?? "", Opacity = 0.8, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.DetectFromContent });
        _activeLine = -2;
        Tick();
    }

    void HighlightLyric(int i)
    {
        if (i == _activeLine || _lyrics.Children.Count != _lines.Count) return;
        if (_activeLine >= 0) ((TextBlock)_lyrics.Children[_activeLine]).Opacity = 0.45;
        _activeLine = i;
        if (i < 0) return;
        var tb = (TextBlock)_lyrics.Children[i];
        tb.Opacity = 1;
        var y = tb.TransformToVisual(_lyrics).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        _lyricsView.ChangeView(null, Math.Max(0, y - _lyricsView.ViewportHeight / 3), null, false);
    }
}
