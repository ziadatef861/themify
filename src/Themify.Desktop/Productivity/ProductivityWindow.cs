using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Themify.Desktop.Productivity.Common;

namespace Themify.Desktop.Productivity;

internal sealed class ProductivityWindow : ThemedWindow
{
    private static readonly (string Id, string Glyph, string Label)[] Sections =
    {
        ("timers", "", "Timers"), ("alarms", "", "Alarms"), ("stopwatch", "", "Stopwatch"),
        ("reminders", "", "Reminders"), ("notes", "", "Sticky notes"), ("todo", "", "To-do"),
        ("calendar", "", "Calendar"), ("focus", "", "Focus"),
    };

    private readonly ProductivityUtility _owner;
    private ProductivityEngine E => _owner.Engine!;
    private readonly ListView _nav;
    private readonly Border _content = new();
    private readonly StackPanel _banner = new() { Spacing = 6 };
    private readonly DispatcherQueueTimer _tick;
    private readonly List<Action> _live = new();
    private string _section = "timers";
    private long _listId;
    private DateTime _month = DateTime.Today, _day = DateTime.Today;

    public ProductivityWindow(ProductivityUtility owner) : base("Productivity", owner.Palette, 900, 620, topmost: false, showInSwitchers: true)
    {
        _owner = owner;
        var root = MakeRoot();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var side = new Grid { Background = Ui.B(P.Card), Padding = new Thickness(10, 16, 10, 16), RowSpacing = 12 };
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        side.Children.Add(MakeDragHandle(new Border { Background = Ui.B(Microsoft.UI.Colors.Transparent), Padding = new Thickness(8, 0, 0, 0),
            Child = Ui.Row(8, Ui.Icon("", 16, P.Accent), Ui.Txt("Productivity", 16, P.Text, bold: true)) }));
        _nav = new ListView { SelectionMode = ListViewSelectionMode.Single };
        _nav.Named("Sections");
        foreach (var (id, glyph, label) in Sections)
        {
            var item = new ListViewItem { Tag = id, Content = Ui.Row(12, Ui.Icon(glyph, 15, P.Text), Ui.Txt(label, 14, P.Text)), CornerRadius = new CornerRadius(10) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, label);
            _nav.Items.Add(item);
        }
        _nav.SelectionChanged += (_, _) => { if (_nav.SelectedItem is ListViewItem { Tag: string id }) Show(id); };
        Grid.SetRow(_nav, 1);
        side.Children.Add(_nav);
        root.Children.Add(side);

        var main = new Grid { Padding = new Thickness(24, 16, 24, 16), RowSpacing = 12 };
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var top = new Grid();
        top.Children.Add(MakeDragHandle(new Border { Background = Ui.B(Microsoft.UI.Colors.Transparent), Height = 32 }));
        var close = Ui.IconButton("", "Close", P, Hide);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        top.Children.Add(close);
        main.Children.Add(top);
        Grid.SetRow(_banner, 1);
        main.Children.Add(_banner);
        Grid.SetRow(_content, 2);
        main.Children.Add(_content);
        Grid.SetColumn(main, 1);
        root.Children.Add(main);
        Content = root;

        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromSeconds(1);
        _tick.Tick += (_, _) => { foreach (var a in _live.ToList()) a(); };
        E.Changed += OnEngineChanged;
        _nav.SelectedIndex = 0;
    }

    public void Open(string? section = null)
    {
        LoadBanner();
        if (section is not null) _nav.SelectedIndex = Array.FindIndex(Sections, s => s.Id == section);
        else Show(_section);
        var wa = WorkAreaAtCursor();
        ShowAt(new Windows.Graphics.PointInt32(wa.Left + (wa.Right - wa.Left - AppWindow.Size.Width) / 2, wa.Top + (wa.Bottom - wa.Top - AppWindow.Size.Height) / 2));
    }

    protected override void OnShownChanged(bool shown)
    {
        if (shown && _live.Count > 0) _tick.Start(); else _tick.Stop(); // no UI ticking while hidden
    }

    private void OnEngineChanged() { if (IsShown && _section is "timers" or "alarms" or "reminders" or "focus") Show(_section); }

    private void LoadBanner()
    {
        _banner.Children.Clear();
        var missed = E.Store.UnseenMissed();
        if (missed.Count == 0) return;
        var list = string.Join("\n", missed.TakeLast(5).Select(m => $"• {m.Title} ({m.Kind}) — {m.DueUtc.ToLocalTime():g}"));
        var dismiss = Ui.Action("Dismiss", P, () => { E.Store.MarkMissedSeen(); LoadBanner(); });
        _banner.Children.Add(Ui.Card(Ui.Col(6, Ui.Txt($"Missed while Themify wasn't running ({missed.Count})", 14, P.Accent, bold: true),
            Ui.Txt(list, 12, P.Text, wrap: true), dismiss), P, 12, alt: true));
    }

    private void Show(string id)
    {
        _section = id;
        _live.Clear();
        UIElement body = id switch
        {
            "timers" => Timers(), "alarms" => Alarms("alarm"), "reminders" => Alarms("reminder"), "stopwatch" => Stopwatch(),
            "notes" => Notes(), "todo" => Todo(), "calendar" => Calendar(), _ => Focus(),
        };
        _content.Child = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        OnShownChanged(IsShown);
    }

    private StackPanel Page(string title, string subtitle)
    {
        var p = Ui.Col(14, Ui.Col(2, Ui.Txt(title, 24, P.Text, bold: true), Ui.Txt(subtitle, 13, P.Sub)));
        p.Padding = new Thickness(0, 0, 8, 24);
        return p;
    }

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    private TextBox Box(string placeholder, string name, double width = 200) { var b = new TextBox { PlaceholderText = placeholder, Width = width }; b.Named(name); return b; }
    private NumberBox Num(string name, double value, double min, double max) { var n = new NumberBox { Value = value, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Width = 110, Header = name }; n.Named(name); return n; }

    // ---------------- Timers ----------------
    private UIElement Timers()
    {
        var page = Page("Timers", "Multiple named countdowns. They keep running when this window is closed.");
        var name = Box("Name", "Timer name");
        var mins = Num("Minutes", 10, 0, 1440);
        var secs = Num("Seconds", 0, 0, 59);
        page.Children.Add(Ui.Card(Ui.Row(10, name, mins, secs, Ui.Action("Add timer", P, () =>
        {
            var d = TimeSpan.FromMinutes(double.IsNaN(mins.Value) ? 0 : mins.Value) + TimeSpan.FromSeconds(double.IsNaN(secs.Value) ? 0 : secs.Value);
            if (d <= TimeSpan.Zero) return;
            E.Store.AddTimer(name.Text, d);
            Show("timers");
        }, primary: true)), P));
        foreach (var t in E.Store.Timers())
        {
            var big = Ui.Txt(Clock(t.Remaining(E.Now)), 32, P.Text, bold: true);
            _live.Add(() => big.Text = Clock(t.Remaining(E.Now)));
            var toggle = Ui.Action(t.Running ? "Pause" : "Start", P, () =>
            {
                if (t.Running) t.Pause(E.Now); else { if (t.RemainingMs <= 0) t.Reset(); t.Start(E.Now); }
                E.Store.SaveTimer(t); _owner.Reschedule(); Show("timers");
            }, primary: !t.Running);
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Ui.Col(2, Ui.Txt(t.Name, 14, P.Sub), big));
            var actions = Ui.Row(4, toggle,
                Ui.IconButton("", $"Reset {t.Name}", P, () => { t.Reset(); E.Store.SaveTimer(t); _owner.Reschedule(); Show("timers"); }),
                Ui.IconButton("", $"Delete {t.Name}", P, () => { E.Store.DeleteTimer(t.Id); _owner.Reschedule(); Show("timers"); }));
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            page.Children.Add(Ui.Card(row, P, 16));
        }
        return page;
    }

    // ---------------- Alarms & reminders ----------------
    private UIElement Alarms(string kind)
    {
        bool reminder = kind == "reminder";
        var page = Page(reminder ? "Reminders" : "Alarms", reminder ? "One-time reminders on a date." : "Alarms ring via Windows notifications while Themify runs in the tray. Missed ones are listed on next start.");
        var title = Box(reminder ? "Remind me to…" : "Label", "Title", 220);
        var time = new TimePicker { Time = DateTime.Now.AddMinutes(reminder ? 30 : 0).TimeOfDay, ClockIdentifier = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('H') ? "24HourClock" : "12HourClock" };
        time.Named("Time");
        var form = Ui.Row(10, title, time);
        CalendarDatePicker? date = null;
        var dayToggles = new List<(ToggleButton b, DayOfWeek d)>();
        if (reminder)
        {
            date = new CalendarDatePicker { Date = DateTimeOffset.Now.Date, PlaceholderText = "Date" };
            date.Named("Date");
            form.Children.Add(date);
        }
        else
        {
            var days = Ui.Row(2);
            foreach (var d in Enum.GetValues<DayOfWeek>())
            {
                var b = new ToggleButton { Content = d.ToString()[..2], MinWidth = 36, Padding = new Thickness(4) };
                b.Named($"Repeat on {d}");
                days.Children.Add(b);
                dayToggles.Add((b, d));
            }
            form.Children.Add(days);
        }
        form.Children.Add(Ui.Action("Add", P, () =>
        {
            var a = new Alarm { Kind = kind, Title = title.Text.Trim(), Hour = time.Time.Hours, Minute = time.Time.Minutes };
            if (reminder) a.OnceDate = DateOnly.FromDateTime((date!.Date ?? DateTimeOffset.Now).Date);
            foreach (var (b, d) in dayToggles) if (b.IsChecked == true) a.Days |= AlarmSchedule.Flag(d);
            E.SaveAlarm(a);
            _owner.Reschedule();
            Show(kind == "reminder" ? "reminders" : "alarms");
        }, primary: true));
        page.Children.Add(Ui.Card(new ScrollViewer { Content = form, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }, P));

        foreach (var a in E.Store.Alarms(kind))
        {
            var when = reminder ? $"{a.OnceDate:d} {new TimeOnly(a.Hour, a.Minute):t}" : new TimeOnly(a.Hour, a.Minute).ToString("t");
            var sub = (reminder ? "" : AlarmSchedule.DaysText(a.Days) + " · ") + (a.Enabled && a.NextFireUtc is { } n ? $"next {n.ToLocalTime():ddd g}" : "off");
            var sw = new ToggleSwitch { IsOn = a.Enabled, OnContent = "", OffContent = "", MinWidth = 0 };
            sw.Named($"Enable {a.Title} {when}");
            sw.Toggled += (_, _) => { a.Enabled = sw.IsOn; E.SaveAlarm(a); _owner.Reschedule(); };
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Ui.Col(2, Ui.Txt(when, reminder ? 18 : 28, P.Text, bold: true), Ui.Txt((a.Title.Length > 0 ? a.Title + " · " : "") + sub, 12, P.Sub)));
            var actions = Ui.Row(4, sw, Ui.IconButton("", $"Delete {a.Title} {when}", P, () => { E.Store.DeleteAlarm(a.Id); _owner.Reschedule(); Show(reminder ? "reminders" : "alarms"); }));
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            page.Children.Add(Ui.Card(row, P, 16));
        }
        if (_owner.NotifyError is { } err) page.Children.Add(Ui.Txt("Notifications unavailable: " + err, 12, P.Accent, wrap: true));
        return page;
    }

    // ---------------- Stopwatch ----------------
    private UIElement Stopwatch()
    {
        var w = E.Watch;
        var page = Page("Stopwatch", "Keeps counting across restarts.");
        var big = Ui.Txt(Fmt(w.Elapsed(E.Now)), 56, P.Text, bold: true);
        _live.Add(() => big.Text = Fmt(w.Elapsed(E.Now)));
        var laps = Ui.Col(4);
        long prev = 0;
        foreach (var (lap, i) in w.LapsMs.Select((l, i) => (l, i)))
        {
            laps.Children.Add(Ui.Txt($"Lap {i + 1}   {Fmt(TimeSpan.FromMilliseconds(lap - prev))}   total {Fmt(TimeSpan.FromMilliseconds(lap))}", 13, P.Sub));
            prev = lap;
        }
        page.Children.Add(Ui.Card(Ui.Col(16, big, Ui.Row(8,
            Ui.Action(w.Running ? "Stop" : "Start", P, () => { if (w.Running) w.Stop(E.Now); else w.Start(E.Now); E.SaveWatch(); Show("stopwatch"); }, primary: true),
            Ui.Action("Lap", P, () => { w.Lap(E.Now); E.SaveWatch(); Show("stopwatch"); }),
            Ui.Action("Reset", P, () => { w.Reset(); E.SaveWatch(); Show("stopwatch"); })), laps), P, 20));
        return page;
        static string Fmt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    // ---------------- Notes ----------------
    private UIElement Notes()
    {
        var page = Page("Sticky notes", "Each note is its own window on the desktop. Position, size and color are remembered.");
        var add = Ui.Row(8);
        foreach (var c in StickyNoteWindow.Colors.Keys)
        {
            var b = Ui.IconButton("", $"New {c} note", P, () => { _owner.OpenNote(new Note { Color = c }); Show("notes"); });
            b.Background = Ui.B(StickyNoteWindow.Colors[c].Bg);
            ((FontIcon)b.Content).Foreground = Ui.B(StickyNoteWindow.Colors[c].Fg);
            add.Children.Add(b);
        }
        page.Children.Add(Ui.Card(Ui.Row(12, Ui.Txt("New note", 13, P.Text), add), P));
        foreach (var n in E.Store.Notes())
        {
            var preview = n.Text.Trim().Length == 0 ? "(empty)" : n.Text.Trim().Split('\n')[0];
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new Border { Background = Ui.B(StickyNoteWindow.Colors.GetValueOrDefault(n.Color, StickyNoteWindow.Colors["yellow"]).Bg), CornerRadius = new CornerRadius(4) });
            var t = Ui.Txt(preview, 14, P.Text);
            Grid.SetColumn(t, 1);
            row.Children.Add(t);
            var actions = Ui.Row(4,
                Ui.Action(n.Open ? "Show" : "Open", P, () => { _owner.OpenNote(n); Show("notes"); }),
                Ui.IconButton("", "Delete note", P, () => { _owner.DeleteNote(n.Id); Show("notes"); }));
            Grid.SetColumn(actions, 2);
            row.Children.Add(actions);
            page.Children.Add(Ui.Card(row, P));
        }
        return page;
    }

    // ---------------- To-do ----------------
    private UIElement Todo()
    {
        var page = Page("To-do", "Lists with due dates.");
        var lists = E.Store.Lists();
        if (lists.Count == 0) { E.Store.AddList("Tasks"); lists = E.Store.Lists(); }
        if (!lists.Any(l => l.Id == _listId)) _listId = lists[0].Id;
        var combo = new ComboBox { MinWidth = 180 };
        combo.Named("List");
        foreach (var l in lists) combo.Items.Add(new ComboBoxItem { Content = l.Name, Tag = l.Id });
        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().First(i => (long)i.Tag == _listId);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Tag: long id } && id != _listId) { _listId = id; Show("todo"); } };
        var newList = Box("New list", "New list name", 150);
        var rename = Box("Rename", "Rename list", 150);
        page.Children.Add(Ui.Row(8, combo,
            newList, Ui.IconButton("", "Add list", P, () => { if (newList.Text.Trim().Length > 0) { _listId = E.Store.AddList(newList.Text); Show("todo"); } }),
            rename, Ui.IconButton("", "Rename list", P, () => { if (rename.Text.Trim().Length > 0) { E.Store.RenameList(_listId, rename.Text); Show("todo"); } }),
            Ui.IconButton("", "Delete list", P, () => { if (lists.Count > 1) { E.Store.DeleteList(_listId); _listId = 0; Show("todo"); } })));

        var title = Box("Add a task", "New task", 280);
        var due = new CalendarDatePicker { PlaceholderText = "Due date" };
        due.Named("Due date");
        void AddTask()
        {
            if (title.Text.Trim().Length == 0) return;
            E.Store.SaveTodo(new TodoItem { ListId = _listId, Title = title.Text, Due = due.Date is { } d ? DateOnly.FromDateTime(d.Date) : null });
            Show("todo");
        }
        title.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) AddTask(); };
        page.Children.Add(Ui.Card(Ui.Row(10, title, due, Ui.Action("Add", P, AddTask, primary: true)), P));

        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var t in E.Store.Todos(_listId))
        {
            var cb = new CheckBox { IsChecked = t.Done, Content = Ui.Txt(t.Title, 14, t.Done ? P.Sub : P.Text) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cb, t.Title);
            cb.Click += (_, _) => { t.Done = cb.IsChecked == true; E.Store.SaveTodo(t); Show("todo"); };
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(cb);
            var dueText = t.Due is { } dd ? Ui.Txt(dd.ToString("d"), 12, !t.Done && dd < today ? P.Accent : P.Sub) : Ui.Txt("", 12, P.Sub);
            var actions = Ui.Row(8, dueText, Ui.IconButton("", $"Delete {t.Title}", P, () => { E.Store.DeleteTodo(t.Id); Show("todo"); }));
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            page.Children.Add(Ui.Card(row, P, 10));
        }
        return page;
    }

    // ---------------- Calendar ----------------
    private UIElement Calendar()
    {
        var page = Page("Calendar", "Local calendar — nothing is synced to any account.");
        var first = new DateTime(_month.Year, _month.Month, 1);
        var gridStart = first.AddDays(-(((int)first.DayOfWeek - (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek + 7) % 7));
        var monthEvents = E.Store.Events(gridStart, gridStart.AddDays(42));
        var head = Ui.Row(8,
            Ui.IconButton("", "Previous month", P, () => { _month = first.AddMonths(-1); Show("calendar"); }),
            Ui.Txt(first.ToString("MMMM yyyy"), 18, P.Text, bold: true),
            Ui.IconButton("", "Next month", P, () => { _month = first.AddMonths(1); Show("calendar"); }),
            Ui.Action("Today", P, () => { _month = _day = DateTime.Today; Show("calendar"); }));
        var grid = new Grid { RowSpacing = 4, ColumnSpacing = 4 };
        for (int c = 0; c < 7; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 7; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < 7; c++)
        {
            var h = Ui.Txt(CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames[(c + (int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek) % 7], 12, P.Sub);
            h.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(h, c);
            grid.Children.Add(h);
        }
        for (int i = 0; i < 42; i++)
        {
            var d = gridStart.AddDays(i);
            int count = monthEvents.Count(e => e.Start.Date <= d && e.End.Date >= d);
            var cell = new Button
            {
                Content = Ui.Col(2, Ui.Txt(d.Day.ToString(), 13, d.Month == first.Month ? P.Text : P.Sub, bold: d == DateTime.Today),
                    Ui.Txt(count > 0 ? new string('•', Math.Min(count, 4)) : " ", 12, P.Accent)),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Ui.B(d == _day ? P.Accent : P.Card), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 4, 8, 4),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cell, $"{d:D}, {count} events");
            cell.Click += (_, _) => { _day = d; Show("calendar"); };
            Grid.SetRow(cell, i / 7 + 1);
            Grid.SetColumn(cell, i % 7);
            grid.Children.Add(cell);
        }
        page.Children.Add(Ui.Card(Ui.Col(10, head, grid), P));

        var title = Box("Event title", "Event title", 220);
        var start = new TimePicker { Time = new TimeSpan(9, 0, 0) }; start.Named("Start time");
        var end = new TimePicker { Time = new TimeSpan(10, 0, 0) }; end.Named("End time");
        page.Children.Add(Ui.Card(Ui.Col(8, Ui.Txt($"Add to {_day:D}", 13, P.Sub), Ui.Row(10, title, start, end, Ui.Action("Add", P, () =>
        {
            if (title.Text.Trim().Length == 0) return;
            E.Store.SaveEvent(new CalEvent { Title = title.Text, Start = _day.Date + start.Time, End = _day.Date + end.Time });
            Show("calendar");
        }, primary: true))), P));

        page.Children.Add(Ui.Txt("Agenda", 16, P.Text, bold: true));
        var agenda = E.Store.Events(_day.Date, _day.Date.AddDays(14));
        if (agenda.Count == 0) page.Children.Add(Ui.Txt("No events in the next 14 days.", 13, P.Sub));
        foreach (var e in agenda)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Ui.Col(2, Ui.Txt(e.Title, 14, P.Text, bold: true), Ui.Txt($"{e.Start:ddd d MMM, t} – {e.End:t}", 12, P.Sub)));
            var del = Ui.IconButton("", $"Delete {e.Title}", P, () => { E.Store.DeleteEvent(e.Id); Show("calendar"); });
            Grid.SetColumn(del, 1);
            row.Children.Add(del);
            page.Children.Add(Ui.Card(row, P, 10));
        }
        return page;
    }

    // ---------------- Focus / Pomodoro ----------------
    private UIElement Focus()
    {
        var p = E.Pomo;
        var page = Page("Focus", "Pomodoro cycles or a single focus session. Completed sessions count toward your stats.");
        var phase = Ui.Txt(p.Phase switch { PomoPhase.Work => "Focus", PomoPhase.ShortBreak => "Short break", PomoPhase.LongBreak => "Long break", _ => "Ready" } + (p.Paused ? " (paused)" : ""), 14, P.Accent, bold: true);
        var big = Ui.Txt(Clock(p.Phase == PomoPhase.Idle ? TimeSpan.FromMinutes(p.WorkMinutes) : p.Remaining(E.Now)), 56, P.Text, bold: true);
        if (p.Phase != PomoPhase.Idle) _live.Add(() => big.Text = Clock(p.Remaining(E.Now)));
        var cycle = Ui.Txt(p.BreaksEnabled ? $"Session {Math.Min(p.CompletedInSet + (p.Phase == PomoPhase.Work ? 1 : 0), p.CyclesBeforeLong)} of {p.CyclesBeforeLong}" : "Single focus session", 12, P.Sub);
        void Save() { E.SavePomo(); _owner.Reschedule(); Show("focus"); }
        var controls = p.Phase == PomoPhase.Idle
            ? Ui.Row(8, Ui.Action("Start", P, () => { p.Start(E.Now); Save(); }, primary: true))
            : Ui.Row(8,
                Ui.Action(p.Paused ? "Resume" : "Pause", P, () => { if (p.Paused) p.Resume(E.Now); else p.Pause(E.Now); Save(); }, primary: true),
                Ui.Action("Skip", P, () => { p.Skip(E.Now); Save(); }),
                Ui.Action("Stop", P, () => { p.Stop(); Save(); }));
        page.Children.Add(Ui.Card(Ui.Col(10, phase, big, cycle, controls), P, 20));

        var mode = new ToggleSwitch { IsOn = p.BreaksEnabled, Header = "Pomodoro breaks", IsEnabled = p.Phase == PomoPhase.Idle };
        mode.Named("Pomodoro breaks");
        var work = Num("Focus min", p.WorkMinutes, 1, 240);
        var sb = Num("Short break", p.ShortBreakMinutes, 1, 60);
        var lb = Num("Long break", p.LongBreakMinutes, 1, 120);
        var cycles = Num("Cycles", p.CyclesBeforeLong, 1, 12);
        foreach (var n in new[] { work, sb, lb, cycles }) n.IsEnabled = p.Phase == PomoPhase.Idle;
        var apply = Ui.Action("Save settings", P, () =>
        {
            int V(NumberBox b, int fallback) => double.IsNaN(b.Value) ? fallback : (int)b.Value;
            (p.BreaksEnabled, p.WorkMinutes, p.ShortBreakMinutes, p.LongBreakMinutes, p.CyclesBeforeLong) =
                (mode.IsOn, V(work, 25), V(sb, 5), V(lb, 15), V(cycles, 4));
            Save();
        });
        apply.IsEnabled = p.Phase == PomoPhase.Idle;
        page.Children.Add(Ui.Card(Ui.Col(10, Ui.Row(12, mode, work, sb, lb, cycles), apply), P));

        var s = E.Store.Stats(DateTime.Now);
        page.Children.Add(Ui.Row(12,
            Ui.Card(Ui.Col(2, Ui.Txt("Today", 12, P.Sub), Ui.Txt($"{s.TodaySessions} sessions · {s.TodayMinutes:0} min", 16, P.Text, bold: true)), P, 16),
            Ui.Card(Ui.Col(2, Ui.Txt("Last 7 days", 12, P.Sub), Ui.Txt($"{s.WeekSessions} sessions · {s.WeekMinutes:0} min", 16, P.Text, bold: true)), P, 16)));
        return page;
    }
}
