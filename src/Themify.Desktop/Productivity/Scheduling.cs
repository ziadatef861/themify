using System.Text.Json;

namespace Themify.Desktop.Productivity;

[Flags]
public enum RepeatDays { None = 0, Sun = 1, Mon = 2, Tue = 4, Wed = 8, Thu = 16, Fri = 32, Sat = 64, Weekdays = Mon | Tue | Wed | Thu | Fri, All = 127 }

public static class AlarmSchedule
{
    public static RepeatDays Flag(DayOfWeek d) => (RepeatDays)(1 << (int)d);

    /// <summary>
    /// Next fire time strictly after afterUtc. onceDate set → that local date only (reminders). days None and no date →
    /// next occurrence of the time (one-shot alarm). Local times in a DST gap move forward by the gap (02:30 → 03:30);
    /// ambiguous times (fall back) fire at the first occurrence.
    /// </summary>
    public static DateTime? NextUtc(int hour, int minute, RepeatDays days, DateOnly? onceDate, DateTime afterUtc, TimeZoneInfo tz)
    {
        var time = new TimeOnly(hour, minute);
        if (onceDate is { } d)
        {
            var u = ToUtc(d.ToDateTime(time), tz);
            return u > afterUtc ? u : null;
        }
        var startDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(afterUtc, tz)).AddDays(-1);
        for (int i = 0; i <= 9; i++)
        {
            var date = startDate.AddDays(i);
            if (days != RepeatDays.None && (days & Flag(date.DayOfWeek)) == 0) continue;
            var u = ToUtc(date.ToDateTime(time), tz);
            if (u > afterUtc) return u;
        }
        return null;
    }

    public static DateTime ToUtc(DateTime local, TimeZoneInfo tz)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(local))
            local += tz.GetUtcOffset(local.AddHours(3)) - tz.GetUtcOffset(local.AddHours(-3)); // skip the gap
        if (tz.IsAmbiguousTime(local))
            return DateTime.SpecifyKind(local - tz.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(local, tz);
    }

    public static string DaysText(RepeatDays d) => d switch
    {
        RepeatDays.None => "Once",
        RepeatDays.All => "Every day",
        RepeatDays.Weekdays => "Weekdays",
        RepeatDays.Sat | RepeatDays.Sun => "Weekends",
        _ => string.Join(" ", Enum.GetValues<DayOfWeek>().Where(x => (d & Flag(x)) != 0).Select(x => x.ToString()[..3])),
    };
}

/// <summary>Countdown timer state. Running = EndsUtc set; paused/idle = RemainingMs.</summary>
public sealed class CountdownTimer
{
    public long Id { get; set; }
    public string Name { get; set; } = "Timer";
    public long DurationMs { get; set; }
    public long RemainingMs { get; set; }
    public DateTime? EndsUtc { get; set; }

    public bool Running => EndsUtc is not null;
    public TimeSpan Remaining(DateTime nowUtc) => EndsUtc is { } e ? (e > nowUtc ? e - nowUtc : TimeSpan.Zero) : TimeSpan.FromMilliseconds(RemainingMs);
    public void Start(DateTime nowUtc) { if (!Running && RemainingMs > 0) EndsUtc = nowUtc.AddMilliseconds(RemainingMs); }
    public void Pause(DateTime nowUtc) { if (Running) { RemainingMs = (long)Remaining(nowUtc).TotalMilliseconds; EndsUtc = null; } }
    public void Reset() { EndsUtc = null; RemainingMs = DurationMs; }
}

/// <summary>Stopwatch with laps; serialisable so it survives restarts (keeps running across them).</summary>
public sealed class LapStopwatch
{
    public DateTime? StartedUtc { get; set; }
    public long AccumulatedMs { get; set; }
    public List<long> LapsMs { get; set; } = new();

    public bool Running => StartedUtc is not null;
    public TimeSpan Elapsed(DateTime nowUtc) => TimeSpan.FromMilliseconds(AccumulatedMs) + (StartedUtc is { } s ? nowUtc - s : TimeSpan.Zero);
    public void Start(DateTime nowUtc) => StartedUtc ??= nowUtc;
    public void Stop(DateTime nowUtc) { if (StartedUtc is null) return; AccumulatedMs = (long)Elapsed(nowUtc).TotalMilliseconds; StartedUtc = null; }
    public void Lap(DateTime nowUtc) { if (Running) LapsMs.Add((long)Elapsed(nowUtc).TotalMilliseconds); }
    public void Reset() { StartedUtc = null; AccumulatedMs = 0; LapsMs.Clear(); }
    public string ToJson() => JsonSerializer.Serialize(this);
    public static LapStopwatch FromJson(string? json) { try { return json is null ? new() : JsonSerializer.Deserialize<LapStopwatch>(json) ?? new(); } catch { return new(); } }
}

public enum PomoPhase { Idle, Work, ShortBreak, LongBreak }

/// <summary>
/// Pomodoro / focus state machine. Work → short break → … → after N work sessions a long break → Idle.
/// Focus mode (BreaksEnabled = false) is a single work session → Idle. Timestamps make it restart-safe.
/// </summary>
public sealed class Pomodoro
{
    public int WorkMinutes { get; set; } = 25;
    public int ShortBreakMinutes { get; set; } = 5;
    public int LongBreakMinutes { get; set; } = 15;
    public int CyclesBeforeLong { get; set; } = 4;
    public bool BreaksEnabled { get; set; } = true;

    public PomoPhase Phase { get; set; }
    public int CompletedInSet { get; set; }
    public DateTime? PhaseEndsUtc { get; set; }
    public long? PausedRemainingMs { get; set; }
    public DateTime? PhaseStartedUtc { get; set; }

    public bool Paused => PausedRemainingMs is not null;

    public sealed record Transition(PomoPhase From, PomoPhase To, double CompletedWorkMinutes);

    public TimeSpan Remaining(DateTime nowUtc) =>
        PausedRemainingMs is { } p ? TimeSpan.FromMilliseconds(p) : PhaseEndsUtc is { } e && e > nowUtc ? e - nowUtc : TimeSpan.Zero;

    public void Start(DateTime nowUtc)
    {
        CompletedInSet = 0;
        Enter(PomoPhase.Work, nowUtc);
    }

    public void Pause(DateTime nowUtc)
    {
        if (Phase == PomoPhase.Idle || Paused) return;
        PausedRemainingMs = (long)Remaining(nowUtc).TotalMilliseconds;
        PhaseEndsUtc = null;
    }

    public void Resume(DateTime nowUtc)
    {
        if (PausedRemainingMs is not { } p) return;
        PhaseEndsUtc = nowUtc.AddMilliseconds(p);
        PausedRemainingMs = null;
    }

    public void Stop() { Phase = PomoPhase.Idle; PhaseEndsUtc = null; PausedRemainingMs = null; CompletedInSet = 0; }

    /// <summary>Ends the current phase now (skip). Skipped work does not count as completed.</summary>
    public Transition? Skip(DateTime nowUtc) => Phase == PomoPhase.Idle ? null : Advance(nowUtc, completed: false);

    /// <summary>Advances if the running phase has ended.</summary>
    public Transition? Tick(DateTime nowUtc) =>
        Phase != PomoPhase.Idle && !Paused && PhaseEndsUtc is { } e && e <= nowUtc ? Advance(nowUtc, completed: true) : null;

    private Transition Advance(DateTime nowUtc, bool completed)
    {
        var from = Phase;
        double minutes = 0;
        PomoPhase next;
        if (from == PomoPhase.Work)
        {
            if (completed) { CompletedInSet++; minutes = WorkMinutes; }
            next = !BreaksEnabled ? PomoPhase.Idle
                : CompletedInSet > 0 && CompletedInSet % Math.Max(1, CyclesBeforeLong) == 0 ? PomoPhase.LongBreak : PomoPhase.ShortBreak;
        }
        else next = from == PomoPhase.LongBreak ? PomoPhase.Idle : PomoPhase.Work;
        if (next == PomoPhase.Idle) { var c = CompletedInSet; Stop(); CompletedInSet = c; Phase = PomoPhase.Idle; }
        else Enter(next, nowUtc);
        return new Transition(from, next, minutes);
    }

    private void Enter(PomoPhase p, DateTime nowUtc)
    {
        Phase = p;
        PausedRemainingMs = null;
        PhaseStartedUtc = nowUtc;
        PhaseEndsUtc = nowUtc.AddMinutes(p switch { PomoPhase.Work => WorkMinutes, PomoPhase.ShortBreak => ShortBreakMinutes, _ => LongBreakMinutes });
    }

    public string ToJson() => JsonSerializer.Serialize(this);
    public static Pomodoro FromJson(string? json) { try { return json is null ? new() : JsonSerializer.Deserialize<Pomodoro>(json) ?? new(); } catch { return new(); } }
}
