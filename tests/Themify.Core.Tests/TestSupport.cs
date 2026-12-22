using System.Text.Json.Nodes;
using Themify.Core.Engine;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Core.Tests;

/// <summary>Temp data dir exposed through THEMIFY_DATA_DIR; deleted on dispose.</summary>
public sealed class TempData : IDisposable
{
    public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "themify-test-" + Guid.NewGuid().ToString("N"));

    public TempData()
    {
        Directory.CreateDirectory(Root);
        Environment.SetEnvironmentVariable("THEMIFY_DATA_DIR", Root);
    }

    public string Path(params string[] parts) => System.IO.Path.Combine([Root, .. parts]);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("THEMIFY_DATA_DIR", null);
        for (var i = 0; i < 5; i++)
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); return; }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }
}

public static class Repo
{
    public static string Root { get; } = Find();

    static string Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(System.IO.Path.Combine(d.FullName, "Themify.sln"))) return d.FullName;
        throw new InvalidOperationException("Repository root not found");
    }
}

public sealed class MemoryStore<T> : ISettingsStore<T> where T : class, new()
{
    public T Current { get; private set; } = new();
    public int Saves { get; private set; }
    public Exception? FailSave { get; set; }
    public event EventHandler? Changed;
    public T Load() => Current;
    public void Save(T value)
    {
        if (FailSave is { } e) throw e;
        Current = value; Saves++; Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Scriptable engine double for PreviewService tests.</summary>
public sealed class FakeEngine : IEngineClient
{
    public Func<SessionResult>? Begin;
    public Func<CancellationToken, Task<SessionResult>>? BeginAsync;
    public Func<SessionStatus> Status = () => new SessionStatus(PreviewState.PreviewActive, 10);
    public Func<PreviewState> Keep = () => PreviewState.Kept;
    public List<string> Calls { get; } = new();
    public List<IReadOnlyList<ComponentChange>> Began { get; } = new();

    public bool IsConnected => true;

    public Task<SessionResult> BeginSessionAsync(IReadOnlyList<ComponentChange> changes, bool preview, int timeoutSeconds = 15, CancellationToken ct = default)
    {
        Calls.Add(preview ? "begin:preview" : "begin:persist");
        Began.Add(changes);
        return BeginAsync is { } b ? b(ct) : Task.FromResult(Begin!());
    }

    public Task<SessionStatus> GetSessionStatusAsync(string sessionId, CancellationToken ct = default) { Calls.Add("status"); return Task.FromResult(Status()); }
    public Task<PreviewState> KeepAsync(string sessionId, CancellationToken ct = default) { Calls.Add("keep"); return Task.FromResult(Keep()); }
    public Task<RestoreResult> RevertAsync(string sessionId, CancellationToken ct = default) { Calls.Add("revert"); return Task.FromResult(new RestoreResult([], [])); }

    public Task<EngineInfo> PingAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<ComponentCapability>> GetCapabilitiesAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyDictionary<string, JsonNode?>> ReadComponentAsync(string component, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<string> CreateBaselineAsync(string? label = null, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RestoreResult> RestoreAsync(string snapshotId, IReadOnlyList<string>? components = null, CancellationToken ct = default) => throw new NotSupportedException();
}

public static class Wait
{
    public static async Task Until(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not met in time");
            await Task.Delay(50);
        }
    }
}
