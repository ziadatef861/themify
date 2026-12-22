using System.Text.Json.Nodes;
using Themify.Core.Services;
using Themify.Desktop.Launcher;
using Themify.Desktop.Media;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;
using Themify.Desktop.Widgets;

namespace Themify.Desktop.Tests;

public class PlacementTests
{
    static readonly MonitorInfo Primary = new(@"\\.\DISPLAY1", new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), 96, true);
    static readonly MonitorInfo Left4k = new(@"\\.\DISPLAY2", new(-3840, 0, 0, 2160), new(-3840, 0, 0, 2160), 192, false);
    static readonly MonitorInfo[] Both = [Primary, Left4k];

    [Fact]
    public void Size_is_DIPs_scaled_by_the_target_monitor_DPI()
    {
        var r = PlacementMath.Resolve(new Placement { Monitor = Left4k.Name, X = 100, Y = 50, Width = 200, Height = 100 }, Both);
        Assert.Equal(new PxRect(-3740, 50, -3340, 250), r);
    }

    [Fact]
    public void Missing_monitor_falls_back_to_primary_and_is_clamped_to_the_work_area()
    {
        var r = PlacementMath.Resolve(new Placement { Monitor = @"\\.\GONE", X = 5000, Y = 5000, Width = 200, Height = 100 }, Both);
        Assert.Equal(new PxRect(1720, 940, 1920, 1040), r);
    }

    [Fact]
    public void Capture_then_resolve_round_trips_on_a_negative_coordinate_monitor()
    {
        var win = new PxRect(-2000, 300, -1600, 500);
        var p = PlacementMath.Capture(win, Both, 200, 100);
        Assert.Equal(Left4k.Name, p.Monitor);
        Assert.Equal((1840, 300), (p.X, p.Y));
        Assert.Equal(win, PlacementMath.Resolve(p, Both));
    }

    [Fact]
    public void Off_screen_window_is_captured_on_the_nearest_monitor()
    {
        var p = PlacementMath.Capture(new PxRect(2500, 100, 2600, 200), Both, 50, 50);
        Assert.Equal(Primary.Name, p.Monitor);
    }

    [Theory]
    [InlineData(37, 0, 16, 32)]
    [InlineData(41, 0, 16, 48)]
    [InlineData(-3830, -3840, 32, -3840)]
    [InlineData(123, 0, 0, 123)]
    public void Snap_to_grid_anchored_at_work_area(int v, int origin, int grid, int expected) =>
        Assert.Equal(expected, PlacementMath.Snap(v, origin, grid));
}

public class RankerTests
{
    [Fact]
    public void Ranking_order_exact_prefix_word_initials_substring_fuzzy()
    {
        var names = new[] { "Visual Studio Code", "Code", "Codex Viewer", "Xcode Helper", "Microsoft Visual C++ Redist", "Calculator" };
        var ranked = Ranker.Rank(names, "code", n => n, _ => 0, _ => false).ToList();
        Assert.Equal(["Code", "Codex Viewer", "Visual Studio Code", "Xcode Helper"], ranked);
        Assert.Equal("Visual Studio Code", Ranker.Rank(names, "vsc", n => n, _ => 0, _ => false).First());
        Assert.Equal(-1, Ranker.Score("zzz", "Calculator"));
    }

    [Fact]
    public void Usage_and_pins_break_ties_but_not_match_quality()
    {
        Assert.True(Ranker.Score("ed", "Edge", usage: 10) > Ranker.Score("ed", "Editor"));
        Assert.True(Ranker.Score("edge", "Edge") > Ranker.Score("edge", "Microsoft Edge", usage: 50, pinned: true) - 300);
        Assert.True(Ranker.Score("cal", "Calculator", pinned: true) > Ranker.Score("cal", "Calendar"));
    }

    [Fact]
    public void Like_literal_escapes_quotes_and_wildcards() =>
        Assert.Equal("it''s [%]50[_]off[[]1]", FileSearch.LikeLiteral("it's %50_off[1]"));
}

public class WidgetLayoutTests
{
    [Fact]
    public void Instances_round_trip_and_bad_entries_are_dropped_or_clamped()
    {
        var a = new WidgetInstance { Id = "a", Type = "clock", Style = "bold", Color = "#FF9F0A", Opacity = 0.7, Placement = new Placement { Monitor = @"\\.\DISPLAY2", X = -10, Y = 20, Width = 240, Height = 180 } };
        a.Config["h24"] = true;
        var s = new UtilitySettings { Config = new() { ["instances"] = WidgetLayout.Write([a]) } };
        ((JsonArray)s.Config["instances"]!).Add(JsonNode.Parse("""{"id":"a","type":"dup"}"""));
        ((JsonArray)s.Config["instances"]!).Add(JsonNode.Parse("""{"id":"b","type":"notes","style":"neon","opacity":9,"placement":{"width":5,"height":99999}}"""));
        ((JsonArray)s.Config["instances"]!).Add(JsonNode.Parse("""{"id":"c","opacity":"not a number"}"""));
        ((JsonArray)s.Config["instances"]!).Add(null);

        var list = WidgetLayout.Read(s.Config);
        Assert.Equal(["a", "b"], list.Select(i => i.Id));
        Assert.Equal(WidgetLayout.Key(a), WidgetLayout.Key(list[0]));
        Assert.Equal(("glass", 1.0, 120.0, 1200.0), (list[1].Style, list[1].Opacity, list[1].Placement.Width, list[1].Placement.Height));
    }

    [Fact]
    public void At_least_twenty_widget_types_with_default_sizes()
    {
        var types = Themify.Desktop.Widgets.WidgetContent.Types.ToList();
        Assert.True(types.Count >= 20, $"{types.Count} types");
        Assert.Equal(types.Count, types.Select(t => t.Type).Distinct().Count());
    }
}

public class LrcTests
{
    const string Song = """
        [ar:Someone]
        [ti:Song]
        [offset:+500]
        [00:01.00]first
        [00:05.50][01:10.250]chorus
        [00:03]second
        not a lyric line
        [00:08.5]
        """;

    [Fact]
    public void Parses_multiple_stamps_offset_and_sorts()
    {
        var l = Lrc.Parse(Song);
        Assert.Equal(["first", "second", "chorus", "", "chorus"], l.Select(x => x.Text));
        Assert.Equal(TimeSpan.FromMilliseconds(500), l[0].At);           // 1.000 - offset 0.5
        Assert.Equal(TimeSpan.FromMilliseconds(5000), l[2].At);
        Assert.Equal(TimeSpan.FromMilliseconds(69750), l[4].At);
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(500, 0)]
    [InlineData(4999, 1)]
    [InlineData(5000, 2)]
    [InlineData(999999, 4)]
    public void IndexAt_finds_active_line(int ms, int expected) =>
        Assert.Equal(expected, Lrc.IndexAt(Lrc.Parse(Song), TimeSpan.FromMilliseconds(ms)));
}

public class AudioTests
{
    sealed class Ep(bool mute) : IAudioEndpoint { public bool Mute { get; set; } = mute; public float Volume { get; set; } }
    sealed class Fake(params Ep[] mics) : IAudioEndpoints
    {
        public IAudioEndpoint? DefaultRender() => null;
        public IReadOnlyList<IAudioEndpoint> ActiveCapture() => mics;
    }

    [Fact]
    public void Any_live_mic_mutes_all_then_toggle_unmutes_all()
    {
        var a = new Ep(true); var b = new Ep(false);
        var audio = new Fake(a, b);
        Assert.False(MicMute.State(audio));
        Assert.True(MicMute.Toggle(audio));
        Assert.True(a.Mute && b.Mute);
        Assert.False(MicMute.Toggle(audio));
        Assert.False(a.Mute || b.Mute);
    }

    [Fact]
    public void No_microphone_reports_null() => Assert.Null(MicMute.Toggle(new Fake()));
}

public class IslandSpaceTests
{
    [Theory]
    [InlineData(1.0, 0, 96u, true, 52)]      // 44 + 8
    [InlineData(1.0, 0, 144u, true, 78)]     // 66 + 12
    [InlineData(1.5, 10, 96u, true, 84)]     // 66 + 10 + 8
    [InlineData(1.0, -20, 192u, false, 60)]  // 44 (no auto DPI) + 0 + 16
    public void Height_scales_with_size_dpi_and_offset(double scale, int offY, uint dpi, bool auto, int expected) =>
        Assert.Equal(expected, IslandSpaceMath.Height(scale, offY, dpi, auto));

    [Fact]
    public void AppBar_rect_spans_monitor_top_and_is_capped()
    {
        var mon = new PxRect(-1920, 0, 0, 1080);
        Assert.Equal(new PxRect(-1920, 0, 0, 52), IslandSpaceMath.Rect(mon, 52));
        Assert.Equal(new PxRect(-1920, 0, 0, 270), IslandSpaceMath.Rect(mon, 5000));
        Assert.Equal(new PxRect(-1920, 0, 0, 0), IslandSpaceMath.Rect(mon, 0));
    }

    [Fact]
    public void Target_monitor_index_and_fallback()
    {
        var a = new MonitorInfo("A", new(0, 0, 100, 100), new(0, 0, 100, 100), 96, true);
        var b = new MonitorInfo("B", new(-100, 0, 0, 100), new(-100, 0, 0, 100), 96, false);
        Assert.Equal("B", IslandSpaceMath.Pick([a, b], "1").Name);
        Assert.Equal("A", IslandSpaceMath.Pick([a, b], "2").Name);
        Assert.Equal("A", IslandSpaceMath.Pick([a, b], "5").Name);
        Assert.Equal("A", IslandSpaceMath.Pick([a, b], "follow").Name);
    }
}

public class SmallParserTests
{
    [Fact]
    public void Reminder_times()
    {
        var now = new DateTime(2026, 12, 4, 10, 0, 0);
        Assert.Equal(now.AddMinutes(15), ReminderTime.Parse("15m", now));
        Assert.Equal(now.AddMinutes(90), ReminderTime.Parse("1h 30m", now));
        Assert.Equal(new DateTime(2026, 12, 4, 18, 30, 0), ReminderTime.Parse("18:30", now));
        Assert.Equal(new DateTime(2026, 12, 5, 9, 0, 0), ReminderTime.Parse("9:00", now));
        Assert.Null(ReminderTime.Parse("soon", now));
        Assert.Null(ReminderTime.Parse("0m", now));
    }

    [Fact]
    public void Markdown_lite()
    {
        var l = MarkdownLite.Parse("# Title\n- **a** b\nplain **open");
        Assert.Equal([MarkdownLite.Kind.H1, MarkdownLite.Kind.Bullet, MarkdownLite.Kind.Text], l.Select(x => x.Kind));
        Assert.Equal([("a", true), (" b", false)], l[1].Spans);
        Assert.Equal([("plain ", false), ("open", false)], l[2].Spans);
    }

    [Fact]
    public void Hotkey_parsing()
    {
        Assert.Equal((Native.MOD_ALT, 0x20u), Hotkeys.Parse("Alt+Space"));
        Assert.Equal((Native.MOD_CONTROL | Native.MOD_SHIFT, (uint)'M'), Hotkeys.Parse("ctrl + shift + m"));
        Assert.Equal((Native.MOD_WIN, 0x71u), Hotkeys.Parse("Win+F2"));
        Assert.Null(Hotkeys.Parse("Space"));
        Assert.Null(Hotkeys.Parse("Ctrl+A+B"));
    }

    [Fact]
    public void Sunrise_sunset_Amsterdam_midsummer_and_polar()
    {
        var (rise, set, _) = SunCalc.Times(new DateOnly(2026, 6, 21), 52.37, 4.89);
        Assert.InRange(rise!.Value, new DateTime(2026, 6, 21, 3, 15, 0), new DateTime(2026, 6, 21, 3, 22, 0));
        Assert.InRange(set!.Value, new DateTime(2026, 6, 21, 20, 3, 0), new DateTime(2026, 6, 21, 20, 10, 0));
        Assert.True(SunCalc.Times(new DateOnly(2026, 6, 21), 78.2, 15.6).AlwaysUp);
        Assert.Null(SunCalc.Times(new DateOnly(2026, 12, 21), 78.2, 15.6).Rise);
        Assert.Equal((52.37, 4.89), SunCalc.ParseLatLon("52.37, 4.89"));
        Assert.Null(SunCalc.ParseLatLon("95, 0"));
    }

    [Fact]
    public void Weather_parse_and_codes()
    {
        var w = Weather.Parse("""{"current":{"temperature_2m":12.3,"weather_code":61,"wind_speed_10m":9},"current_units":{"temperature_2m":"°C"},"daily":{"temperature_2m_max":[14],"temperature_2m_min":[7]}}""");
        Assert.Equal((12.3, 61, 14.0, 7.0), (w.Temp, w.Code, w.Hi, w.Lo));
        Assert.Equal("Rain", Weather.Describe(61).Text);
    }

    [Fact]
    public void Media_friendly_names()
    {
        Assert.Equal("Spotify", MediaSessions.FriendlyName("Spotify.exe"));
        Assert.Equal("ZuneMusic", MediaSessions.FriendlyName("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic"));
        Assert.Equal("chrome", MediaSessions.FriendlyName("chrome"));
    }
}
