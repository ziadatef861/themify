using Microsoft.Data.Sqlite;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.Productivity;

public sealed class Alarm
{
    public long Id { get; set; }
    public string Kind { get; set; } = "alarm";   // alarm | reminder
    public string Title { get; set; } = "";
    public int Hour { get; set; }
    public int Minute { get; set; }
    public RepeatDays Days { get; set; }
    public DateOnly? OnceDate { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime? NextFireUtc { get; set; }
}

public sealed record Missed(long Id, string Kind, string Title, DateTime DueUtc);
public sealed class Note { public long Id; public string Text = ""; public string Color = "yellow"; public int? X, Y; public int W = 260, H = 260; public bool Open = true; }
public sealed record TodoList(long Id, string Name);
public sealed class TodoItem { public long Id; public long ListId; public string Title = ""; public DateOnly? Due; public bool Done; }
public sealed class CalEvent { public long Id; public string Title = ""; public DateTime Start; public DateTime End; public string? Notes; }
public sealed record FocusStats(int TodaySessions, double TodayMinutes, int WeekSessions, double WeekMinutes);

/// <summary>All Productivity Center persistence (productivity.db). Local times are stored as ISO strings, instants as UTC ms.</summary>
public sealed class ProductivityStore : IDisposable
{
    private readonly SqliteConnection _db;
    public ProductivityStore(string? dbPath = null) => _db = ProdDb.Open(dbPath);
    public void Dispose() => _db.Dispose();

    // ---- timers ----
    public List<CountdownTimer> Timers() => _db.Query("SELECT id,name,duration_ms,remaining_ms,ends_utc FROM prod_timers ORDER BY id",
        r => new CountdownTimer { Id = r.GetInt64(0), Name = r.GetString(1), DurationMs = r.GetInt64(2), RemainingMs = r.GetInt64(3), EndsUtc = r.Long(4) is { } e ? ProdDb.FromUnixMs(e) : null });
    public CountdownTimer AddTimer(string name, TimeSpan duration)
    {
        var t = new CountdownTimer { Name = string.IsNullOrWhiteSpace(name) ? "Timer" : name.Trim(), DurationMs = (long)duration.TotalMilliseconds, RemainingMs = (long)duration.TotalMilliseconds };
        t.Id = _db.Insert("INSERT INTO prod_timers(name,duration_ms,remaining_ms,ends_utc) VALUES($n,$d,$r,NULL)", ("$n", t.Name), ("$d", t.DurationMs), ("$r", t.RemainingMs));
        return t;
    }
    public void SaveTimer(CountdownTimer t) => _db.Exec("UPDATE prod_timers SET name=$n,remaining_ms=$r,ends_utc=$e WHERE id=$id",
        ("$n", t.Name), ("$r", t.RemainingMs), ("$e", t.EndsUtc?.ToUnixMs()), ("$id", t.Id));
    public void DeleteTimer(long id) => _db.Exec("DELETE FROM prod_timers WHERE id=$id", ("$id", id));

    // ---- alarms & reminders ----
    public List<Alarm> Alarms(string? kind = null) => _db.Query(
        "SELECT id,kind,title,hour,minute,days,once_date,enabled,next_fire_utc FROM prod_alarms" + (kind is null ? "" : " WHERE kind=$k") + " ORDER BY hour,minute,id",
        r => new Alarm
        {
            Id = r.GetInt64(0), Kind = r.GetString(1), Title = r.GetString(2), Hour = r.GetInt32(3), Minute = r.GetInt32(4), Days = (RepeatDays)r.GetInt32(5),
            OnceDate = r.Str(6) is { } d ? DateOnly.Parse(d, System.Globalization.CultureInfo.InvariantCulture) : null,
            Enabled = r.GetInt64(7) != 0, NextFireUtc = r.Long(8) is { } n ? ProdDb.FromUnixMs(n) : null,
        }, ("$k", kind));
    public void SaveAlarm(Alarm a)
    {
        var args = new (string, object?)[] { ("$k", a.Kind), ("$t", a.Title), ("$h", a.Hour), ("$m", a.Minute), ("$d", (int)a.Days),
            ("$o", a.OnceDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("$e", a.Enabled ? 1 : 0), ("$n", a.NextFireUtc?.ToUnixMs()), ("$id", a.Id) };
        if (a.Id == 0) a.Id = _db.Insert("INSERT INTO prod_alarms(kind,title,hour,minute,days,once_date,enabled,next_fire_utc) VALUES($k,$t,$h,$m,$d,$o,$e,$n)", args);
        else _db.Exec("UPDATE prod_alarms SET kind=$k,title=$t,hour=$h,minute=$m,days=$d,once_date=$o,enabled=$e,next_fire_utc=$n WHERE id=$id", args);
    }
    public void DeleteAlarm(long id) => _db.Exec("DELETE FROM prod_alarms WHERE id=$id", ("$id", id));

    // ---- missed ----
    public void AddMissed(string kind, string title, DateTime dueUtc) =>
        _db.Exec("INSERT INTO prod_missed(kind,title,due_utc) VALUES($k,$t,$d)", ("$k", kind), ("$t", title), ("$d", dueUtc.ToUnixMs()));
    public List<Missed> UnseenMissed() => _db.Query("SELECT id,kind,title,due_utc FROM prod_missed WHERE seen=0 ORDER BY due_utc",
        r => new Missed(r.GetInt64(0), r.GetString(1), r.GetString(2), ProdDb.FromUnixMs(r.GetInt64(3))));
    public void MarkMissedSeen() => _db.Exec("UPDATE prod_missed SET seen=1");

    // ---- notes ----
    public List<Note> Notes() => _db.Query("SELECT id,text,color,x,y,w,h,open FROM prod_notes ORDER BY id", r => new Note
    { Id = r.GetInt64(0), Text = r.GetString(1), Color = r.GetString(2), X = (int?)r.Long(3), Y = (int?)r.Long(4), W = r.GetInt32(5), H = r.GetInt32(6), Open = r.GetInt64(7) != 0 });
    public void SaveNote(Note n)
    {
        var args = new (string, object?)[] { ("$t", n.Text), ("$c", n.Color), ("$x", n.X), ("$y", n.Y), ("$w", n.W), ("$h", n.H), ("$o", n.Open ? 1 : 0), ("$u", DateTime.UtcNow.ToUnixMs()), ("$id", n.Id) };
        if (n.Id == 0) n.Id = _db.Insert("INSERT INTO prod_notes(text,color,x,y,w,h,open,updated_utc) VALUES($t,$c,$x,$y,$w,$h,$o,$u)", args);
        else _db.Exec("UPDATE prod_notes SET text=$t,color=$c,x=$x,y=$y,w=$w,h=$h,open=$o,updated_utc=$u WHERE id=$id", args);
    }
    public void DeleteNote(long id) => _db.Exec("DELETE FROM prod_notes WHERE id=$id", ("$id", id));

    // ---- to-do ----
    public List<TodoList> Lists() => _db.Query("SELECT id,name FROM prod_lists ORDER BY id", r => new TodoList(r.GetInt64(0), r.GetString(1)));
    public long AddList(string name) => _db.Insert("INSERT INTO prod_lists(name) VALUES($n)", ("$n", string.IsNullOrWhiteSpace(name) ? "List" : name.Trim()));
    public void RenameList(long id, string name) => _db.Exec("UPDATE prod_lists SET name=$n WHERE id=$id", ("$n", name.Trim()), ("$id", id));
    public void DeleteList(long id) => _db.Exec("DELETE FROM prod_lists WHERE id=$id", ("$id", id));
    public List<TodoItem> Todos(long listId) => _db.Query("SELECT id,list_id,title,due_date,done FROM prod_todos WHERE list_id=$l ORDER BY done, due_date IS NULL, due_date, id",
        r => new TodoItem { Id = r.GetInt64(0), ListId = r.GetInt64(1), Title = r.GetString(2), Due = r.Str(3) is { } d ? DateOnly.Parse(d, System.Globalization.CultureInfo.InvariantCulture) : null, Done = r.GetInt64(4) != 0 },
        ("$l", listId));
    public void SaveTodo(TodoItem t)
    {
        var args = new (string, object?)[] { ("$l", t.ListId), ("$t", t.Title.Trim()), ("$d", t.Due?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("$x", t.Done ? 1 : 0), ("$c", DateTime.UtcNow.ToUnixMs()), ("$id", t.Id) };
        if (t.Id == 0) t.Id = _db.Insert("INSERT INTO prod_todos(list_id,title,due_date,done,created_utc) VALUES($l,$t,$d,$x,$c)", args);
        else _db.Exec("UPDATE prod_todos SET title=$t,due_date=$d,done=$x WHERE id=$id", args);
    }
    public void DeleteTodo(long id) => _db.Exec("DELETE FROM prod_todos WHERE id=$id", ("$id", id));

    // ---- calendar ----
    private const string Iso = "yyyy-MM-ddTHH:mm";
    public List<CalEvent> Events(DateTime fromLocal, DateTime toLocal) => _db.Query(
        "SELECT id,title,start_local,end_local,notes FROM prod_events WHERE start_local < $to AND end_local >= $from ORDER BY start_local",
        r => new CalEvent { Id = r.GetInt64(0), Title = r.GetString(1), Start = DateTime.Parse(r.GetString(2), System.Globalization.CultureInfo.InvariantCulture), End = DateTime.Parse(r.GetString(3), System.Globalization.CultureInfo.InvariantCulture), Notes = r.Str(4) },
        ("$from", fromLocal.ToString(Iso)), ("$to", toLocal.ToString(Iso)));
    public void SaveEvent(CalEvent e)
    {
        if (e.End < e.Start) e.End = e.Start;
        var args = new (string, object?)[] { ("$t", e.Title.Trim()), ("$s", e.Start.ToString(Iso)), ("$e", e.End.ToString(Iso)), ("$n", e.Notes), ("$id", e.Id) };
        if (e.Id == 0) e.Id = _db.Insert("INSERT INTO prod_events(title,start_local,end_local,notes) VALUES($t,$s,$e,$n)", args);
        else _db.Exec("UPDATE prod_events SET title=$t,start_local=$s,end_local=$e,notes=$n WHERE id=$id", args);
    }
    public void DeleteEvent(long id) => _db.Exec("DELETE FROM prod_events WHERE id=$id", ("$id", id));

    // ---- focus ----
    public void AddFocus(string kind, DateTime startedUtc, double minutes, bool completed) =>
        _db.Exec("INSERT INTO prod_focus(kind,started_utc,minutes,completed) VALUES($k,$s,$m,$c)", ("$k", kind), ("$s", startedUtc.ToUnixMs()), ("$m", minutes), ("$c", completed ? 1 : 0));
    public FocusStats Stats(DateTime nowLocal)
    {
        var today = DateTime.SpecifyKind(nowLocal.Date, DateTimeKind.Local).ToUniversalTime().ToUnixMs();
        var week = DateTime.SpecifyKind(nowLocal.Date.AddDays(-6), DateTimeKind.Local).ToUniversalTime().ToUnixMs();
        (int, double) Q(long from) => _db.Query("SELECT COUNT(*), COALESCE(SUM(minutes),0) FROM prod_focus WHERE completed=1 AND started_utc >= $f",
            r => (r.GetInt32(0), r.GetDouble(1)), ("$f", from))[0];
        var (tc, tm) = Q(today); var (wc, wm) = Q(week);
        return new FocusStats(tc, tm, wc, wm);
    }

    // ---- key/value state (stopwatch, pomodoro) ----
    public string? GetState(string key) => _db.GetKv(key);
    public void SetState(string key, string? value) => _db.SetKv(key, value);
}
