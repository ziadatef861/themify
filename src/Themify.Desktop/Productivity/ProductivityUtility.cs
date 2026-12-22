using Microsoft.UI.Dispatching;
using Themify.Core.Services;
using Themify.Desktop.Productivity.Common;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Productivity;

/// <summary>
/// Productivity Center. Alarms/timers fire from the tray host whether or not the window is open. The scheduler is a
/// one-shot timer aimed at the next due item (re-checked at least every 60 s for clock changes); with nothing scheduled it stops.
/// </summary>
public sealed class ProductivityUtility : IDesktopUtility
{
    public string Id => "productivity";
    public string DisplayName => "Productivity Center";
    public UtilityStatus Status { get; private set; } = UtilityStatus.Stopped;
    public string? StatusReason { get; private set; }

    internal ProductivityEngine? Engine { get; private set; }
    internal Palette Palette { get; private set; } = Palette.For(null, null);
    internal string? NotifyError => Notifier.Error;

    private ProductivityStore? _store;
    private ProductivityWindow? _window;
    private DispatcherQueueTimer? _scheduler;
    private readonly Dictionary<long, StickyNoteWindow> _notes = new();

    public void Start(UtilitySettings settings)
    {
        try
        {
            _store = new ProductivityStore();
            Engine = new ProductivityEngine(_store, (t, b) => Notifier.Show(t, b, alarm: true));
            Engine.Startup();
            Notifier.EnsureRegistered();
            _scheduler = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _scheduler.IsRepeating = false;
            _scheduler.Tick += (_, _) => Reschedule();
            Status = UtilityStatus.Running;
            Apply(settings);
            foreach (var n in _store.Notes().Where(n => n.Open)) OpenNote(n);
            Reschedule();
            if (_store.UnseenMissed().Count > 0 && Cfg.Get(settings, "showMissedOnStart", true)) Activate();
        }
        catch (Exception ex)
        {
            Stop();
            Status = UtilityStatus.Failed;
            StatusReason = "Productivity Center could not start: " + ex.Message;
        }
    }

    public void Apply(UtilitySettings s)
    {
        if (Status != UtilityStatus.Running) return;
        Palette = Palette.For(s.Preset, Cfg.Get<string?>(s, "accent", null));
        StatusReason = Notifier.Error is { } e ? e + " Alarms and timers will not show notifications." : null;
        if (_window is not null) { var shown = _window.IsShown; _window.CloseForGood(); _window = null; if (shown) Activate(); }
    }

    public void Stop()
    {
        _scheduler?.Stop(); _scheduler = null;
        foreach (var w in _notes.Values) { w.Persist(); w.CloseForGood(); }
        _notes.Clear();
        _window?.CloseForGood(); _window = null;
        Engine = null;
        _store?.Dispose(); _store = null;
        Status = UtilityStatus.Stopped;
        StatusReason = null;
    }

    public void Activate()
    {
        if (Engine is null) return;
        _window ??= new ProductivityWindow(this);
        _window.Open();
    }

    /// <summary>Fires anything due and aims the one-shot timer at the next due instant.</summary>
    internal void Reschedule()
    {
        if (Engine is null || _scheduler is null) return;
        _scheduler.Stop();
        var next = Engine.Process();
        if (next is null) return;
        var wait = next.Value - DateTime.UtcNow;
        _scheduler.Interval = wait < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait;
        _scheduler.Start();
    }

    internal void OpenNote(Note n)
    {
        if (_store is null) return;
        if (n.Id == 0) _store.SaveNote(n);
        n.Open = true;
        _store.SaveNote(n);
        if (!_notes.TryGetValue(n.Id, out var w)) _notes[n.Id] = w = new StickyNoteWindow(n, _store, Palette, DeleteNote);
        w.ShowAt();
    }

    internal void DeleteNote(long id)
    {
        if (_notes.Remove(id, out var w)) w.CloseForGood();
        _store?.DeleteNote(id);
    }
}
