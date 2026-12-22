using Themify.Core.Engine;
using Themify.Core.Model;

namespace Themify.Core.Services;

/// <summary>
/// Preview state machine (docs/ARCHITECTURE.md "Preview states"). Engine keys go through an engine session; runtime keys are
/// written to desktop.json by this service and restored by it on revert or timeout. <see cref="StateChanged"/> is raised on
/// a thread-pool thread; UI code must marshal to its dispatcher.
/// Every operation ends in a settled state: failures become <see cref="PreviewState.Failed"/> with <see cref="LastError"/> set
/// (they are not thrown); cancellation rolls back what was applied and rethrows <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class PreviewService : IPreviewService, IDisposable
{
    readonly IEngineClient _engine;
    readonly IThemeComposer _composer;
    readonly ISettingsStore<DesktopRuntimeSettings> _runtime;
    readonly ISettingsStore<AppSettings> _app;
    readonly SemaphoreSlim _gate = new(1, 1);
    CancellationTokenSource? _countdown;
    string? _sessionId;
    DesktopRuntimeSettings? _runtimeBefore;

    public PreviewService(IEngineClient engine, IThemeComposer composer, ISettingsStore<DesktopRuntimeSettings> runtime, ISettingsStore<AppSettings> app)
    {
        _engine = engine;
        _composer = composer;
        _runtime = runtime;
        _app = app;
    }

    public PreviewState State { get; private set; } = PreviewState.Ready;
    public int SecondsRemaining { get; private set; }
    public string? LastError { get; private set; }
    public event EventHandler? StateChanged;

    public async Task TryOnDesktopAsync(ThemeDocument theme, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == PreviewState.PreviewActive) await RevertCoreAsync(null).ConfigureAwait(false);
            Set(PreviewState.Applying, null);
            try
            {
                await BeginPreviewAsync(theme, ct).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                await AbortPreviewAsync(e).ConfigureAwait(false);
                if (e is OperationCanceledException) throw;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Caller holds the gate and has set Applying; any exception is handled by <see cref="AbortPreviewAsync"/>.</summary>
    async Task BeginPreviewAsync(ThemeDocument theme, CancellationToken ct)
    {
        var timeout = Math.Clamp(_app.Current.PreviewTimeoutSeconds, 1, 300);
        var (changes, runtime) = _composer.Plan(theme, _runtime.Current);
        string? partial = null;
        if (changes.Count > 0)
        {
            SessionResult result;
            try
            {
                result = await _engine.BeginSessionAsync(changes, preview: true, timeout, ct).ConfigureAwait(false);
            }
            catch (EngineException e) when (e.Code == EngineClient.Unavailable)
            {
                Set(PreviewState.Simulated, "The Themify engine is not running, so this preview is shown in the app only; " +
                    "nothing on the desktop was changed. " + e.Message);
                return;
            }
            catch (EngineException e)
            {
                Set(PreviewState.Failed, $"Preview failed ({e.Code}): {e.Message}");
                return;
            }
            if (result.State is not (PreviewState.PreviewActive or PreviewState.AwaitingConfirmation))
            {
                Set(PreviewState.Failed, $"Engine did not start a preview (state {result.State}). {Describe(result.Failed)}".Trim());
                return;
            }
            _sessionId = result.SessionId;
            if (result.Applied.Count == 0 && result.Failed.Count > 0)
            {
                await RevertEngineAsync().ConfigureAwait(false);
                Set(PreviewState.Failed, "Nothing could be applied. " + Describe(result.Failed));
                return;
            }
            if (result.Failed.Count > 0) partial = "Some settings could not be applied. " + Describe(result.Failed);
        }
        _runtimeBefore = CoreJson.Clone(_runtime.Current);
        _runtime.Save(runtime);
        SecondsRemaining = timeout;
        Set(PreviewState.PreviewActive, partial);
        StartCountdown();
    }

    /// <summary>Rolls back a preview that failed or was cancelled part-way. Caller holds the gate.</summary>
    async Task AbortPreviewAsync(Exception e)
    {
        StopCountdown();
        var applied = _sessionId is not null || _runtimeBefore is not null;
        await RevertEngineAsync().ConfigureAwait(false);
        var runtimeError = RestoreRuntime();
        SecondsRemaining = 0;
        if (e is OperationCanceledException && runtimeError is null)
            Set(applied ? PreviewState.Reverted : PreviewState.Ready, applied ? "The preview was cancelled and reverted." : null);
        else
            Set(PreviewState.Failed, (e is OperationCanceledException ? "The preview was cancelled." : "Preview failed: " + e.Message)
                + (runtimeError is null ? "" : " " + runtimeError));
    }

    public async Task KeepAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != PreviewState.PreviewActive) return;
            StopCountdown();
            if (_sessionId is { } id)
            {
                try
                {
                    var state = await _engine.KeepAsync(id, ct).ConfigureAwait(false);
                    if (state != PreviewState.Kept) throw new EngineException("bad_response", $"Engine answered {state} to keep.");
                }
                catch (OperationCanceledException)
                {
                    StartCountdown(); // still awaiting confirmation; the deadline keeps running
                    throw;
                }
                catch (Exception e)
                {
                    // Without a confirmed keep the engine reverts at the deadline, so the runtime part goes back too.
                    var runtimeError = RestoreRuntime();
                    _sessionId = null;
                    SecondsRemaining = 0;
                    Set(PreviewState.Failed, $"Could not keep the preview: {e.Message}. The changes will be reverted."
                        + (runtimeError is null ? "" : " " + runtimeError));
                    return;
                }
            }
            _sessionId = null;
            _runtimeBefore = null;
            SecondsRemaining = 0;
            Set(PreviewState.Kept, LastError);
        }
        finally { _gate.Release(); }
    }

    public async Task RevertAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == PreviewState.Simulated) { Set(PreviewState.Ready, null); return; }
            if (State != PreviewState.PreviewActive) return;
            await RevertCoreAsync(null).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task ApplyAsync(ThemeDocument theme, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == PreviewState.PreviewActive) await RevertCoreAsync(null).ConfigureAwait(false);
            Set(PreviewState.Applying, null);
            try
            {
                await PersistAsync(theme, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Set(PreviewState.Ready, "Apply was cancelled before the engine confirmed it.");
                throw;
            }
            catch (Exception e)
            {
                Set(PreviewState.Failed, "Apply failed: " + e.Message);
            }
        }
        finally { _gate.Release(); }
    }

    async Task PersistAsync(ThemeDocument theme, CancellationToken ct)
    {
        var (changes, runtime) = _composer.Plan(theme, _runtime.Current);
        string? partial = null;
        if (changes.Count > 0)
        {
            SessionResult result;
            try
            {
                result = await _engine.BeginSessionAsync(changes, preview: false, _app.Current.PreviewTimeoutSeconds, ct).ConfigureAwait(false);
            }
            catch (EngineException e)
            {
                Set(PreviewState.Failed, e.Code == EngineClient.Unavailable
                    ? "The Themify engine is not running, so the theme could not be applied. " + e.Message
                    : $"Apply failed ({e.Code}): {e.Message}");
                return;
            }
            if (result.Applied.Count == 0 && result.Failed.Count > 0)
            {
                Set(PreviewState.Failed, "Nothing could be applied. " + Describe(result.Failed));
                return;
            }
            if (result.Failed.Count > 0) partial = "Some settings could not be applied. " + Describe(result.Failed);
        }
        try { _runtime.Save(runtime); }
        catch (Exception e)
        {
            Set(PreviewState.Failed, (changes.Count > 0 ? "Windows settings were applied, but the " : "The ")
                + "desktop runtime settings could not be written: " + e.Message);
            return;
        }
        SecondsRemaining = 0;
        Set(PreviewState.Kept, partial);
    }

    void StartCountdown()
    {
        var cts = new CancellationTokenSource();
        _countdown = cts;
        _ = Task.Run(() => CountdownAsync(cts.Token));
    }

    void StopCountdown()
    {
        _countdown?.Cancel();
        _countdown = null;
    }

    async Task CountdownAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                SessionStatus? status = null;
                if (_sessionId is { } id)
                {
                    try { status = await _engine.GetSessionStatusAsync(id, ct).ConfigureAwait(false); }
                    catch (EngineException) { /* keep the local countdown; the engine and Recovery revert on their own */ }
                }
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested || State != PreviewState.PreviewActive) return;
                    if (status is { State: PreviewState.Reverted or PreviewState.Failed })
                    {
                        // The engine already reverted at its deadline; only the runtime part is left to undo.
                        _sessionId = null;
                        _countdown = null;
                        var runtimeError = RestoreRuntime();
                        SecondsRemaining = 0;
                        Set(runtimeError is null ? PreviewState.Reverted : PreviewState.Failed,
                            "The preview timed out and was reverted." + (runtimeError is null ? "" : " " + runtimeError));
                        return;
                    }
                    SecondsRemaining = status is { State: PreviewState.PreviewActive or PreviewState.AwaitingConfirmation }
                        ? status.SecondsRemaining
                        : Math.Max(0, SecondsRemaining - 1);
                    if (SecondsRemaining <= 0)
                    {
                        _countdown = null;
                        await RevertCoreAsync("The preview timed out and was reverted.").ConfigureAwait(false);
                        return;
                    }
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Reverts the active preview. Not cancellable once started, so it never stops half-way. Caller holds the gate.</summary>
    async Task RevertCoreAsync(string? reason)
    {
        StopCountdown();
        var errors = new List<string>();
        if (RestoreRuntime() is { } runtimeError) errors.Add(runtimeError);
        SecondsRemaining = 0;
        if (_sessionId is { } id)
        {
            _sessionId = null;
            try
            {
                var r = await _engine.RevertAsync(id, CancellationToken.None).ConfigureAwait(false);
                if (r.Failed.Count > 0) reason = "Some settings could not be restored. " + Describe(r.Failed);
            }
            catch (Exception e)
            {
                errors.Add($"Revert failed: {e.Message}. ThemifyRecovery restores the previous values from the journal.");
            }
        }
        if (errors.Count > 0) Set(PreviewState.Failed, string.Join(" ", errors));
        else Set(PreviewState.Reverted, reason);
    }

    /// <summary>Best-effort revert of a started engine session; the engine's own deadline is the fallback.</summary>
    async Task RevertEngineAsync()
    {
        if (_sessionId is not { } id) return;
        _sessionId = null;
        try { await _engine.RevertAsync(id, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { /* engine deadline and ThemifyRecovery revert it */ }
    }

    /// <summary>Restores desktop.json from before the preview. Returns an error message instead of throwing.</summary>
    string? RestoreRuntime()
    {
        if (_runtimeBefore is not { } before) return null;
        _runtimeBefore = null;
        try
        {
            _runtime.Save(before);
            return null;
        }
        catch (Exception e) // any ISettingsStore implementation; failure is reported through LastError
        {
            return "Desktop runtime settings could not be restored: " + e.Message;
        }
    }

    void Set(PreviewState state, string? error)
    {
        State = state;
        LastError = error;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    static string Describe(IReadOnlyList<KeyFailure> failed) =>
        string.Join("; ", failed.Take(5).Select(f => $"{f.Key}: {f.Message} ({f.Code})")) + (failed.Count > 5 ? $" and {failed.Count - 5} more" : "");

    public void Dispose()
    {
        StopCountdown();
        _gate.Dispose();
    }
}
