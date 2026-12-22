using System.Text.Json;
using Themify.Core.Model;

namespace Themify.Core.Services;

/// <summary>Editor session: snapshot undo/redo (200 steps) and a draft autosaved to drafts/&lt;id&gt;.json 2 s after the last edit.</summary>
public sealed class ThemeEditSession : IThemeEditSession, IDisposable
{
    const int MaxUndo = 200;
    static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(2);

    readonly IThemeLibrary _library;
    readonly LinkedList<ThemeDocument> _undo = new();
    readonly Stack<ThemeDocument> _redo = new();
    readonly object _gate = new();
    CancellationTokenSource? _pendingAutosave;
    ThemeDocument _current;

    public ThemeEditSession(ThemeDocument theme, IThemeLibrary library)
    {
        _current = CoreJson.Clone(theme);
        _library = library;
    }

    public ThemeDocument Current { get { lock (_gate) return _current; } }
    public bool CanUndo { get { lock (_gate) return _undo.Count > 0; } }
    public bool CanRedo { get { lock (_gate) return _redo.Count > 0; } }
    public bool IsDirty { get; private set; }
    public event EventHandler? Changed;

    public void Apply(Func<ThemeDocument, ThemeDocument> edit, string description)
    {
        lock (_gate)
        {
            var next = edit(CoreJson.Clone(_current));
            _undo.AddLast(_current);
            if (_undo.Count > MaxUndo) _undo.RemoveFirst();
            _redo.Clear();
            _current = next;
        }
        OnEdited();
    }

    public void Undo()
    {
        lock (_gate)
        {
            if (_undo.Count == 0) return;
            _redo.Push(_current);
            _current = _undo.Last!.Value;
            _undo.RemoveLast();
        }
        OnEdited();
    }

    public void Redo()
    {
        lock (_gate)
        {
            if (_redo.Count == 0) return;
            _undo.AddLast(_current);
            _current = _redo.Pop();
        }
        OnEdited();
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        var snapshot = Current;
        CancelPendingAutosave();
        await _library.SaveAsync(snapshot, ct).ConfigureAwait(false);
        lock (_gate) if (ReferenceEquals(_current, snapshot)) IsDirty = false;
        try { File.Delete(DraftPath(ThemifyPaths.Root, snapshot.Id)); }
        catch (IOException) { /* a stale draft is harmless; it is overwritten on the next edit */ }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task AutosaveDraftAsync(CancellationToken ct = default)
    {
        var doc = Current;
        return Task.Run(() => CoreJson.WriteAtomic(DraftPath(ThemifyPaths.Root, doc.Id), JsonSerializer.Serialize(doc, CoreJson.Options)), ct);
    }

    /// <summary>Returns the autosaved draft for a theme, or null if there is none or it is unreadable.</summary>
    public static ThemeDocument? LoadDraft(string dataRoot, string id)
    {
        try
        {
            var path = DraftPath(dataRoot, id);
            return File.Exists(path) ? JsonSerializer.Deserialize<ThemeDocument>(File.ReadAllText(path), CoreJson.Options) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static string DraftPath(string dataRoot, string id)
    {
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..")) throw new ArgumentException($"Invalid theme id '{id}'.");
        return Path.Combine(dataRoot, "drafts", id + ".json");
    }

    void OnEdited()
    {
        IsDirty = true;
        ScheduleAutosave();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    void ScheduleAutosave()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _pendingAutosave, cts)?.Cancel();
        _ = Task.Delay(AutosaveDelay, cts.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            try { await AutosaveDraftAsync(cts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { /* next edit retries */ }
        }, TaskScheduler.Default);
    }

    void CancelPendingAutosave() => Interlocked.Exchange(ref _pendingAutosave, null)?.Cancel();

    public void Dispose() => CancelPendingAutosave();
}
