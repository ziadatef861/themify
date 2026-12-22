namespace Themify.Desktop.Productivity;

/// <summary>
/// Fires alarms, reminders, timers and pomodoro transitions; detects what was missed while not running.
/// UI-free (clock, time zone and notifier injected) so scheduling is unit-testable. Process() returns the next due instant.
/// </summary>
public sealed class ProductivityEngine
{
    private const string PomoKey = "pomodoro", WatchKey = "stopwatch";
    private readonly Func<DateTime> _now;
    private readonly TimeZoneInfo _tz;
    private readonly Action<string, string> _notify;

    public ProductivityStore Store { get; }
    public Pomodoro Pomo { get; private set; } = new();
    public LapStopwatch Watch { get; private set; } = new();
    public event Action? Changed;

    public ProductivityEngine(ProductivityStore store, Action<string, string> notify, Func<DateTime>? utcNow = null, TimeZoneInfo? tz = null)
    {
        Store = store;
        _notify = notify;
        _now = utcNow ?? (() => DateTime.UtcNow);
        _tz = tz ?? TimeZoneInfo.Local;
    }

    public DateTime Now => _now();

    /// <summary>On start: anything that came due while we weren't running is recorded as missed (not fired late).</summary>
    public void Startup()
    {
        var now = _now();
        foreach (var a in Store.Alarms().Where(a => a.Enabled))
        {
            if (a.NextFireUtc is { } due && due <= now) { Store.AddMissed(a.Kind, a.Title, due); Advance(a, now, fired: true); }
            else if (a.NextFireUtc is null) Advance(a, now, fired: false);
        }
        foreach (var t in Store.Timers().Where(t => t.EndsUtc is { } e && e <= now))
        {
            Store.AddMissed("timer", t.Name, t.EndsUtc!.Value);
            t.Reset();
            Store.SaveTimer(t);
        }
        Pomo = Pomodoro.FromJson(Store.GetState(PomoKey));
        if (Pomo.Phase != PomoPhase.Idle && !Pomo.Paused && Pomo.PhaseEndsUtc is { } end && end <= now)
        {
            if (Pomo.Phase == PomoPhase.Work) { Store.AddFocus(Pomo.BreaksEnabled ? "pomodoro" : "focus", Pomo.PhaseStartedUtc ?? end, Pomo.WorkMinutes, true); Store.AddMissed("focus", "Focus session ended", end); }
            Pomo.Stop();
            SavePomo();
        }
        Watch = LapStopwatch.FromJson(Store.GetState(WatchKey));
    }

    /// <summary>Fires everything due now. Returns the next due UTC instant, or null when nothing is scheduled.</summary>
    public DateTime? Process()
    {
        var now = _now();
        foreach (var a in Store.Alarms().Where(a => a.Enabled && a.NextFireUtc is { } d && d <= now))
        {
            _notify(a.Title.Length > 0 ? a.Title : (a.Kind == "reminder" ? "Reminder" : "Alarm"),
                $"{(a.Kind == "reminder" ? "Reminder" : "Alarm")} · {new TimeOnly(a.Hour, a.Minute):t}");
            Advance(a, now, fired: true);
        }
        foreach (var t in Store.Timers().Where(t => t.EndsUtc is { } e && e <= now))
        {
            _notify("Timer done", t.Name);
            t.Reset();
            Store.SaveTimer(t);
        }
        if (Pomo.Tick(now) is { } tr)
        {
            if (tr.From == PomoPhase.Work && tr.CompletedWorkMinutes > 0) Store.AddFocus(Pomo.BreaksEnabled ? "pomodoro" : "focus", now.AddMinutes(-tr.CompletedWorkMinutes), tr.CompletedWorkMinutes, true);
            _notify(tr.To switch { PomoPhase.Work => "Back to focus", PomoPhase.ShortBreak => "Short break", PomoPhase.LongBreak => "Long break", _ => "Focus complete" },
                tr.To == PomoPhase.Idle ? $"{Pomo.CompletedInSet} session(s) done" : $"{(int)Pomo.Remaining(now).TotalMinutes} min");
            SavePomo();
        }
        Changed?.Invoke();
        return NextDue();
    }

    public DateTime? NextDue()
    {
        var candidates = Store.Alarms().Where(a => a.Enabled).Select(a => a.NextFireUtc)
            .Concat(Store.Timers().Select(t => t.EndsUtc))
            .Append(Pomo.Phase != PomoPhase.Idle && !Pomo.Paused ? Pomo.PhaseEndsUtc : null)
            .Where(d => d is not null).Select(d => d!.Value).ToList();
        return candidates.Count == 0 ? null : candidates.Min();
    }

    /// <summary>Create or update an alarm/reminder and compute its next fire time.</summary>
    public void SaveAlarm(Alarm a)
    {
        a.NextFireUtc = a.Enabled ? AlarmSchedule.NextUtc(a.Hour, a.Minute, a.Days, a.OnceDate, _now(), _tz) : null;
        if (a.Enabled && a.NextFireUtc is null) a.Enabled = false; // reminder in the past
        Store.SaveAlarm(a);
    }

    private void Advance(Alarm a, DateTime now, bool fired)
    {
        if (fired && a.Days == RepeatDays.None) { a.Enabled = false; a.NextFireUtc = null; }
        else a.NextFireUtc = AlarmSchedule.NextUtc(a.Hour, a.Minute, a.Days, a.OnceDate, now, _tz);
        if (a.NextFireUtc is null) a.Enabled = false;
        Store.SaveAlarm(a);
    }

    public void SavePomo() => Store.SetState(PomoKey, Pomo.ToJson());
    public void SaveWatch() => Store.SetState(WatchKey, Watch.ToJson());
}
