using Themify.Desktop.Overlay;

namespace Themify.Desktop.Tests.Overlay;

public class MetricFormatTests
{
    [Theory]
    [InlineData(0d, "0 B")]
    [InlineData(1023d, "1023 B")]
    [InlineData(1536d, "1.5 KB")]
    [InlineData(20480d, "20 KB")]
    [InlineData(5.5 * 1024 * 1024, "5.5 MB")]
    [InlineData(8.0 * 1024 * 1024 * 1024, "8.0 GB")]
    public void Bytes(double v, string expected) => Assert.Equal(expected, MetricFormat.Bytes(v));

    [Fact] public void Percent_RoundsAndClamps() { Assert.Equal("43%", MetricFormat.Percent(42.6)); Assert.Equal("100%", MetricFormat.Percent(130)); Assert.Equal("—", MetricFormat.Percent(null)); }
    [Fact] public void Rate() => Assert.Equal("1.2 MB/s", MetricFormat.Rate(1.2 * 1024 * 1024));
    [Fact] public void UsedOfTotal() => Assert.Equal("7.9/16.0 GB", MetricFormat.UsedOfTotal(7.9 * (1L << 30), 16.0 * (1L << 30)));
    [Fact] public void TempAndMs() { Assert.Equal("55°C", MetricFormat.Temp(54.6)); Assert.Equal("23 ms", MetricFormat.Ms(23.2)); }
}

public class CpuUsageTests
{
    [Fact]
    public void FirstSampleIsNull_ThenBusyShare()
    {
        var c = new CpuUsage();
        Assert.Null(c.Next(idle: 100, kernel: 150, user: 50));
        // +100 total (kernel incl. idle +60, user +40), idle +25 → 75% busy
        Assert.Equal(75, c.Next(idle: 125, kernel: 210, user: 90)!.Value, 3);
    }
}

public class GpuAggregatorTests
{
    [Fact]
    public void SumsProcessesPerEngine_TakesBusiestEnginePerAdapter()
    {
        var samples = new[]
        {
            ("pid_1_luid_0x00000000_0x0000D1A6_phys_0_eng_0_engtype_3D", 30.0),
            ("pid_2_luid_0x00000000_0x0000D1A6_phys_0_eng_0_engtype_3D", 25.0),
            ("pid_2_luid_0x00000000_0x0000D1A6_phys_0_eng_3_engtype_Copy", 70.0),
            ("pid_3_luid_0x00000000_0x0000AAAA_phys_0_eng_0_engtype_3D", 80.0),
            ("pid_3_luid_0x00000000_0x0000AAAA_phys_0_eng_0_engtype_3D", 40.0),
            ("garbage", 99.0),
        };
        var r = GpuAggregator.EngineUtilization(samples);
        Assert.Equal(70, r["0x00000000_0x0000D1A6"]);
        Assert.Equal(100, r["0x00000000_0x0000AAAA"]); // clamped
        Assert.Equal(2, r.Count);
    }

    [Fact]
    public void LuidKey_MatchesCounterInstanceFormat()
    {
        Assert.Equal("0x00000000_0x0000D1A6", GpuAggregator.LuidKey(0xD1A6, 0));
        Assert.Equal("0x00000000_0x0000D1A6", GpuAggregator.Luid("luid_0x00000000_0x0000d1a6_phys_0"));
        Assert.Equal(3.0, GpuAggregator.SumByAdapter(new[] { ("luid_0x00000000_0x0000D1A6_phys_0", 1.0), ("luid_0x00000000_0x0000D1A6_phys_1", 2.0) })["0x00000000_0x0000D1A6"]);
    }
}

public class OverlayLayoutTests
{
    [Theory]
    [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, true)] [InlineData(5, false)] [InlineData(1, false)]
    public void FullscreenStates(int quns, bool expected) => Assert.Equal(expected, OverlayLayout.IsFullscreenState(quns));

    [Fact]
    public void Decide()
    {
        Assert.Equal((true, "compact"), OverlayLayout.Decide(true, false, false, "compact", false, true));
        Assert.Equal((true, "strip"), OverlayLayout.Decide(true, false, true, "compact", false, true));    // game strip
        Assert.Equal((false, "expanded"), OverlayLayout.Decide(true, false, false, "expanded", true, false)); // only fullscreen
        Assert.Equal((true, "expanded"), OverlayLayout.Decide(true, false, true, "expanded", true, false));
        Assert.False(OverlayLayout.Decide(true, true, true, "compact", false, true).Show);                    // locked
        Assert.False(OverlayLayout.Decide(false, false, true, "compact", false, true).Show);                   // toggled off
    }

    [Fact]
    public void StripLines_ShowCpuGpuRamVramFps_AndNeedsAdmin()
    {
        var s = new MetricSnapshot
        {
            CpuPercent = 12, RamUsedBytes = 8.0 * (1L << 30), RamTotalBytes = 16.0 * (1L << 30),
            Gpus = new[] { new GpuSample("NVIDIA GeForce RTX 4070", 55, 2.0 * (1L << 30), 12.0 * (1L << 30), null) },
            Unavailable = new Dictionary<string, string> { ["FPS"] = SystemMetricSource.FpsNeedsAdmin },
        };
        var l = OverlayLayout.Lines(s, OverlayLayout.Strip, showFps: true).ToDictionary(x => x.Label, x => x.Value);
        Assert.Equal("12%", l["CPU"]);
        Assert.Equal("55%", l["GPU"]);
        Assert.Equal("2.0/12.0 GB", l["VRAM"]);
        Assert.Equal("8.0/16.0 GB", l["RAM"]);
        Assert.Equal("needs admin", l["FPS"]);
        Assert.False(l.ContainsKey("↓"));
        var withFps = new MetricSnapshot { Fps = 143.6, Gpus = s.Gpus };
        Assert.Equal("144", OverlayLayout.Lines(withFps, OverlayLayout.Strip, true).Single(x => x.Label == "FPS").Value);
    }
}

public class OverlaySamplerTests
{
    private sealed class FakeSource : IMetricSource
    {
        public static int Created, Disposed, Samples;
        public FakeSource() => Created++;
        public MetricSnapshot Sample() { Samples++; return new MetricSnapshot(); }
        public void Dispose() => Disposed++;
    }

    private sealed class FakeTimer : IDisposable
    {
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void NoSourceAndNoTimerWhileHidden_DisposedOnHide()
    {
        FakeSource.Created = FakeSource.Disposed = FakeSource.Samples = 0;
        var timers = new List<(Action Tick, TimeSpan Interval, FakeTimer T)>();
        using var sampler = new OverlaySampler(() => new FakeSource(), TimeSpan.FromMilliseconds(100),
            (a, i) => { var t = new FakeTimer(); timers.Add((a, i, t)); return t; });

        sampler.Tick();                              // hidden: nothing to sample
        Assert.Equal(0, FakeSource.Created);
        Assert.Empty(timers);
        Assert.False(sampler.IsRunning);

        sampler.SetVisible(true);
        Assert.Single(timers);
        Assert.Equal(TimeSpan.FromSeconds(1), timers[0].Interval); // clamped to ≤ 1 Hz
        int got = 0;
        sampler.Sampled += _ => got++;
        timers[0].Tick(); timers[0].Tick();
        Assert.Equal(2, got);

        sampler.SetVisible(false);
        Assert.True(timers[0].T.Disposed);
        Assert.Equal(1, FakeSource.Disposed);
        timers[0].Tick();                            // a late timer callback after hide does nothing
        Assert.Equal(2, FakeSource.Samples);

        sampler.SetVisible(true);
        sampler.SetVisible(true);                    // idempotent
        Assert.Equal(2, timers.Count);
        Assert.Equal(2, FakeSource.Created);
    }
}
