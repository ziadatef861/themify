using Themify.Desktop.Productivity;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.Tests.Productivity;

public class AlarmScheduleTests
{
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
    private static DateTime Utc(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void Daily_NextIsLaterToday_OrTomorrow()
    {
        var tz = TimeZoneInfo.Utc;
        Assert.Equal(Utc(2026, 6, 1, 9, 0), AlarmSchedule.NextUtc(9, 0, RepeatDays.All, null, Utc(2026, 6, 1, 8, 0), tz));
        Assert.Equal(Utc(2026, 6, 2, 9, 0), AlarmSchedule.NextUtc(9, 0, RepeatDays.All, null, Utc(2026, 6, 1, 9, 0), tz));
    }

    [Fact]
    public void Weekdays_SkipWeekend()
    {
        // Fri 2026-06-05 10:00 → Mon 2026-06-08 07:00
        Assert.Equal(Utc(2026, 6, 8, 7, 0), AlarmSchedule.NextUtc(7, 0, RepeatDays.Weekdays, null, Utc(2026, 6, 5, 10, 0), TimeZoneInfo.Utc));
    }

    [Fact]
    public void SpringForwardGap_FiresAfterGap()
    {
        // US DST starts Sun 2026-03-08 02:00 PST → 03:00 PDT. 02:30 doesn't exist → 03:30 PDT = 10:30 UTC.
        var next = AlarmSchedule.NextUtc(2, 30, RepeatDays.All, null, Utc(2026, 3, 8, 8, 0), Pacific);
        Assert.Equal(Utc(2026, 3, 8, 10, 30), next);
    }

    [Fact]
    public void FallBackAmbiguousHour_FiresOnce_AtFirstOccurrence()
    {
        // US DST ends Sun 2026-11-01 02:00 PDT → 01:00 PST. 01:30 happens twice: first is 01:30 PDT = 08:30 UTC.
        var first = AlarmSchedule.NextUtc(1, 30, RepeatDays.All, null, Utc(2026, 11, 1, 7, 0), Pacific);
        Assert.Equal(Utc(2026, 11, 1, 8, 30), first);
        // after it fires, the next one is the following day, not the second 01:30 PST
        Assert.Equal(Utc(2026, 11, 2, 9, 30), AlarmSchedule.NextUtc(1, 30, RepeatDays.All, null, first!.Value, Pacific));
    }

    [Fact]
    public void LocalTimeHeldAcrossDst()
    {
        // 07:00 daily stays 07:00 local: 15:00 UTC in PST, 14:00 UTC in PDT
        Assert.Equal(Utc(2026, 3, 7, 15, 0), AlarmSchedule.NextUtc(7, 0, RepeatDays.All, null, Utc(2026, 3, 7, 12, 0), Pacific));
        Assert.Equal(Utc(2026, 3, 9, 14, 0), AlarmSchedule.NextUtc(7, 0, RepeatDays.All, null, Utc(2026, 3, 8, 15, 0), Pacific));
    }

    [Fact]
    public void Reminder_OnceDate_PastReturnsNull()
    {
        var d = new DateOnly(2026, 5, 1);
        Assert.Equal(Utc(2026, 5, 1, 12, 0), AlarmSchedule.NextUtc(12, 0, RepeatDays.None, d, Utc(2026, 4, 30, 0, 0), TimeZoneInfo.Utc));
        Assert.Null(AlarmSchedule.NextUtc(12, 0, RepeatDays.None, d, Utc(2026, 5, 1, 12, 0), TimeZoneInfo.Utc));
    }
}

public class ProductivityEngineTests
{
    private sealed class Clock { public DateTime Now = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc); }

    private static (ProductivityEngine e, Clock c, List<string> notes) Make(ProductivityStore s)
    {
        var c = new Clock();
        var notes = new List<string>();
        return (new ProductivityEngine(s, (t, b) => notes.Add(t), () => c.Now, TimeZoneInfo.Utc), c, notes);
    }

    [Fact]
    public void AlarmDueWhileRunning_FiresAndReschedules()
    {
        using var d = new TempDir();
        using var s = new ProductivityStore(d.Db);
        var (e, c, notes) = Make(s);
        e.Startup();
        e.SaveAlarm(new Alarm { Title = "Wake", Hour = 9, Minute = 0, Days = RepeatDays.All });
        Assert.Equal(c.Now.AddHours(1), e.NextDue());
        c.Now = c.Now.AddHours(1);
        e.Process();
        Assert.Equal(new[] { "Wake" }, notes);
        Assert.Equal(c.Now.AddDays(1), s.Alarms()[0].NextFireUtc);
    }

    [Fact]
    public void AlarmsAndTimersDueWhileStopped_AreMissed_NotFiredLate()
    {
        using var d = new TempDir();
        DateTime due;
        using (var s = new ProductivityStore(d.Db))
        {
            var (e, c, _) = Make(s);
            e.Startup();
            e.SaveAlarm(new Alarm { Title = "Daily", Hour = 9, Minute = 0, Days = RepeatDays.All });
            e.SaveAlarm(new Alarm { Title = "Once", Hour = 9, Minute = 30 });
            var t = s.AddTimer("Tea", TimeSpan.FromMinutes(3));
            t.Start(c.Now);
            s.SaveTimer(t);
            due = s.Alarms()[0].NextFireUtc!.Value;
        }
        // app was closed; restart a day later
        using var s2 = new ProductivityStore(d.Db);
        var (e2, c2, notes) = Make(s2);
        c2.Now = c2.Now.AddDays(1).AddHours(-0.5); // 07:30 next day
        e2.Startup();
        var missed = s2.UnseenMissed();
        Assert.Equal(new[] { "Tea", "Daily", "Once" }, missed.Select(m => m.Title));
        Assert.Equal(due, missed.Single(m => m.Title == "Daily").DueUtc);
        Assert.Empty(notes);
        var alarms = s2.Alarms();
        Assert.Equal(c2.Now.Date.AddHours(9), alarms.Single(a => a.Title == "Daily").NextFireUtc); // rescheduled, still enabled
        Assert.False(alarms.Single(a => a.Title == "Once").Enabled);                                 // one-shot consumed
        Assert.False(s2.Timers()[0].Running);
        s2.MarkMissedSeen();
        Assert.Empty(s2.UnseenMissed());
    }

    [Fact]
    public void TimerFires_AndNothingScheduledMeansNoWakeups()
    {
        using var d = new TempDir();
        using var s = new ProductivityStore(d.Db);
        var (e, c, notes) = Make(s);
        e.Startup();
        Assert.Null(e.NextDue());
        var t = s.AddTimer("Eggs", TimeSpan.FromMinutes(5));
        t.Start(c.Now); s.SaveTimer(t);
        c.Now = c.Now.AddMinutes(2);
        t.Pause(c.Now); s.SaveTimer(t);
        Assert.Equal(TimeSpan.FromMinutes(3), s.Timers()[0].Remaining(c.Now));
        Assert.Null(e.NextDue());
        t.Start(c.Now); s.SaveTimer(t);
        c.Now = c.Now.AddMinutes(3);
        e.Process();
        Assert.Equal(new[] { "Timer done" }, notes);
        Assert.Equal(5 * 60000, s.Timers()[0].RemainingMs);
        Assert.Null(e.NextDue());
    }

    [Fact]
    public void Pomodoro_StatePersists_AndCompletedWorkCounts()
    {
        using var d = new TempDir();
        using var s = new ProductivityStore(d.Db);
        var (e, c, _) = Make(s);
        e.Startup();
        e.Pomo.WorkMinutes = 25;
        e.Pomo.Start(c.Now);
        e.SavePomo();
        c.Now = c.Now.AddMinutes(25);
        e.Process();
        Assert.Equal(PomoPhase.ShortBreak, e.Pomo.Phase);
        var stats = s.Stats(c.Now.ToLocalTime());
        Assert.Equal(25, stats.WeekMinutes);

        var (e2, _, _) = Make(s);
        e2.Startup();
        Assert.Equal(PomoPhase.ShortBreak, e2.Pomo.Phase);
    }
}

public class PomodoroTests
{
    private static readonly DateTime T = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FullSet_WorkShortBreak_ThenLongBreak_ThenIdle()
    {
        var p = new Pomodoro { WorkMinutes = 25, ShortBreakMinutes = 5, LongBreakMinutes = 15, CyclesBeforeLong = 2 };
        var now = T;
        p.Start(now);
        var phases = new List<PomoPhase> { p.Phase };
        double worked = 0;
        while (p.Phase != PomoPhase.Idle)
        {
            now = p.PhaseEndsUtc!.Value;
            var tr = p.Tick(now)!;
            worked += tr.CompletedWorkMinutes;
            phases.Add(p.Phase);
        }
        Assert.Equal(new[] { PomoPhase.Work, PomoPhase.ShortBreak, PomoPhase.Work, PomoPhase.LongBreak, PomoPhase.Idle }, phases);
        Assert.Equal(50, worked);
        Assert.Equal(2, p.CompletedInSet);
    }

    [Fact]
    public void Tick_BeforeEnd_DoesNothing() { var p = new Pomodoro(); p.Start(T); Assert.Null(p.Tick(T.AddMinutes(24))); Assert.Equal(PomoPhase.Work, p.Phase); }

    [Fact]
    public void PauseResume_PreservesRemaining_AndPausedNeverAdvances()
    {
        var p = new Pomodoro { WorkMinutes = 25 };
        p.Start(T);
        p.Pause(T.AddMinutes(10));
        Assert.Null(p.Tick(T.AddHours(5)));
        Assert.Equal(TimeSpan.FromMinutes(15), p.Remaining(T.AddHours(5)));
        p.Resume(T.AddHours(5));
        Assert.Equal(T.AddHours(5).AddMinutes(15), p.PhaseEndsUtc);
    }

    [Fact]
    public void Skip_DoesNotCountWork()
    {
        var p = new Pomodoro();
        p.Start(T);
        var tr = p.Skip(T.AddMinutes(3))!;
        Assert.Equal(0, tr.CompletedWorkMinutes);
        Assert.Equal(PomoPhase.ShortBreak, p.Phase);
        Assert.Equal(0, p.CompletedInSet);
    }

    [Fact]
    public void FocusMode_SingleSession_ThenIdle()
    {
        var p = new Pomodoro { BreaksEnabled = false, WorkMinutes = 50 };
        p.Start(T);
        var tr = p.Tick(T.AddMinutes(50))!;
        Assert.Equal((PomoPhase.Work, PomoPhase.Idle, 50d), (tr.From, tr.To, tr.CompletedWorkMinutes));
    }

    [Fact]
    public void Json_RoundTrips() { var p = new Pomodoro { WorkMinutes = 30 }; p.Start(T); var q = Pomodoro.FromJson(p.ToJson()); Assert.Equal((PomoPhase.Work, 30, p.PhaseEndsUtc), (q.Phase, q.WorkMinutes, q.PhaseEndsUtc)); }
}

public class StopwatchAndTimerTests
{
    private static readonly DateTime T = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Stopwatch_AccumulatesAcrossStops_AndLaps_SurviveJson()
    {
        var w = new LapStopwatch();
        w.Start(T);
        w.Lap(T.AddSeconds(10));
        w.Stop(T.AddSeconds(15));
        w.Start(T.AddSeconds(100));
        var restored = LapStopwatch.FromJson(w.ToJson());
        Assert.Equal(TimeSpan.FromSeconds(20), restored.Elapsed(T.AddSeconds(105)));
        Assert.Equal(new long[] { 10000 }, restored.LapsMs);
    }

    [Fact]
    public void Countdown_RemainingNeverNegative() { var t = new CountdownTimer { DurationMs = 1000, RemainingMs = 1000 }; t.Start(T); Assert.Equal(TimeSpan.Zero, t.Remaining(T.AddSeconds(5))); }
}

public class ProductivityPersistenceTests
{
    [Fact]
    public void TodosAndNotes_SurviveReopen()
    {
        using var d = new TempDir();
        long listId;
        using (var s = new ProductivityStore(d.Db))
        {
            listId = s.AddList("Groceries");
            s.SaveTodo(new TodoItem { ListId = listId, Title = "Milk", Due = new DateOnly(2026, 6, 2) });
            var done = new TodoItem { ListId = listId, Title = "Bread" };
            s.SaveTodo(done);
            done.Done = true;
            s.SaveTodo(done);
            s.SaveNote(new Note { Text = "call mom", Color = "pink", X = 100, Y = 200, W = 300, H = 280 });
            s.SaveEvent(new CalEvent { Title = "Dentist", Start = new DateTime(2026, 6, 3, 9, 0, 0), End = new DateTime(2026, 6, 3, 10, 0, 0) });
        }
        using var s2 = new ProductivityStore(d.Db);
        Assert.Equal("Groceries", Assert.Single(s2.Lists()).Name);
        var todos = s2.Todos(listId);
        Assert.Equal(new[] { "Milk", "Bread" }, todos.Select(t => t.Title)); // open first
        Assert.Equal(new DateOnly(2026, 6, 2), todos[0].Due);
        Assert.True(todos[1].Done);
        var n = Assert.Single(s2.Notes());
        Assert.Equal(("call mom", "pink", 100, 200, 300, 280), (n.Text, n.Color, n.X!.Value, n.Y!.Value, n.W, n.H));
        Assert.Single(s2.Events(new DateTime(2026, 6, 3), new DateTime(2026, 6, 4)));
        Assert.Empty(s2.Events(new DateTime(2026, 6, 4), new DateTime(2026, 6, 5)));
        s2.DeleteList(listId);
        Assert.Empty(s2.Todos(listId)); // cascade
    }
}

public class HotkeySpecTests
{
    [Theory]
    [InlineData("Ctrl+Shift+V", HotkeySpec.Ctrl | HotkeySpec.Shift, 0x56u)]
    [InlineData("alt + f10", HotkeySpec.Alt, 0x79u)]
    [InlineData("Win+Space", HotkeySpec.Win, 0x20u)]
    public void Parses(string text, uint mods, uint vk)
    {
        var h = HotkeySpec.Parse(text)!.Value;
        Assert.Equal((mods, vk), (h.Modifiers, h.VirtualKey));
    }

    [Theory]
    [InlineData("V")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Ctrl+V+B")]
    [InlineData("Ctrl+F25")]
    [InlineData("")]
    public void RejectsInvalid(string text) => Assert.Null(HotkeySpec.Parse(text));
}
