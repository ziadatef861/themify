namespace Themify.Desktop.Overlay;

public interface IMetricSource : IDisposable
{
    MetricSnapshot Sample();
}

/// <summary>
/// Owns the metric source only while the overlay is visible: hiding disposes the timer and the source
/// (PDH queries closed), so a hidden overlay does no sampling work at all.
/// </summary>
public sealed class OverlaySampler : IDisposable
{
    private readonly Func<IMetricSource> _factory;
    private readonly TimeSpan _interval;
    private readonly Func<Action, TimeSpan, IDisposable> _timerFactory;
    private readonly object _gate = new();
    private IMetricSource? _source;
    private IDisposable? _timer;
    private int _busy;

    public event Action<MetricSnapshot>? Sampled;
    public bool IsRunning => _timer is not null;
    public int SampleCount { get; private set; }

    public OverlaySampler(Func<IMetricSource> factory, TimeSpan interval, Func<Action, TimeSpan, IDisposable>? timerFactory = null)
    {
        _factory = factory;
        _interval = interval < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : interval; // spec: ≤ 1 Hz
        _timerFactory = timerFactory ?? ((a, i) => new Timer(_ => a(), null, TimeSpan.Zero, i));
    }

    public TimeSpan Interval => _interval;

    public void SetVisible(bool visible)
    {
        lock (_gate)
        {
            if (visible && _timer is null)
            {
                _source = _factory();
                _timer = _timerFactory(Tick, _interval);
            }
            else if (!visible && _timer is not null)
            {
                _timer.Dispose();
                _timer = null;
                _source?.Dispose();
                _source = null;
            }
        }
    }

    public void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return; // previous sample still running (e.g. slow ping)
        try
        {
            MetricSnapshot snap;
            lock (_gate)
            {
                if (_source is null) return;
                snap = _source.Sample();
                SampleCount++;
            }
            Sampled?.Invoke(snap);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    public void Dispose() => SetVisible(false);
}
