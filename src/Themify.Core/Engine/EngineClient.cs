using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Themify.Core.Model;

namespace Themify.Core.Engine;

/// <summary>
/// Named-pipe client for ThemifyEngine.exe. Frame: 4-byte little-endian length + UTF-8 JSON; one request in flight at a time.
/// Connection failures throw <see cref="EngineException"/> with code <see cref="Unavailable"/>; the next call reconnects.
/// </summary>
public sealed class EngineClient : IEngineClient, IDisposable
{
    public const string Unavailable = "unavailable";
    const int ConnectTimeoutMs = 1500;
    const int MaxFrameBytes = 16 * 1024 * 1024;

    readonly string _pipeName;
    readonly SemaphoreSlim _lock = new(1, 1);
    NamedPipeClientStream? _pipe;
    long _nextId;

    public EngineClient(string pipeName = "Themify.Engine.v1") => _pipeName = pipeName;

    public bool IsConnected => _pipe?.IsConnected == true;

    /// <summary>Starts the engine if it is not already running. Returns false if the exe is missing or cannot start.</summary>
    public static bool TryStartEngine(string exePath)
    {
        try
        {
            if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)).Length > 0) return true;
            if (!File.Exists(exePath)) return false;
            using var p = Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exePath)! });
            return p is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    public async Task<EngineInfo> PingAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("engine.ping", null, ct).ConfigureAwait(false);
        return new EngineInfo((string?)r["version"] ?? "", (bool?)r["elevated"] ?? false, (int?)r["osBuild"] ?? 0);
    }

    public async Task<IReadOnlyList<ComponentCapability>> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("engine.capabilities", null, ct).ConfigureAwait(false);
        return Arr(r["components"]).Select(c => new ComponentCapability(
            (string?)c!["id"] ?? "",
            Arr(c["properties"]).Select(p => new PropertyCapability(
                (string?)p!["key"] ?? "", (string?)p["type"] ?? "",
                Enum.TryParse<SupportStatus>((string?)p["support"], true, out var s) ? s : SupportStatus.Unavailable,
                (string?)p["reason"], (bool?)p["requiresElevation"] ?? false, (bool?)p["requiresRestart"] ?? false)).ToList()))
            .ToList();
    }

    public async Task<IReadOnlyDictionary<string, JsonNode?>> ReadComponentAsync(string component, CancellationToken ct = default)
    {
        var r = await CallAsync("component.read", new JsonObject { ["component"] = component }, ct).ConfigureAwait(false);
        return (r["properties"] as JsonObject ?? []).ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone());
    }

    public async Task<SessionResult> BeginSessionAsync(IReadOnlyList<ComponentChange> changes, bool preview, int timeoutSeconds = 15, CancellationToken ct = default)
    {
        var arr = new JsonArray();
        foreach (var c in changes)
        {
            var props = new JsonObject();
            foreach (var (k, v) in c.Properties) props[k] = v?.DeepClone();
            arr.Add(new JsonObject { ["component"] = c.Component, ["properties"] = props });
        }
        var r = await CallAsync("session.begin", new JsonObject
        {
            ["changes"] = arr, ["mode"] = preview ? "preview" : "persist", ["timeoutSeconds"] = timeoutSeconds,
        }, ct).ConfigureAwait(false);
        return new SessionResult((string?)r["sessionId"] ?? "", State(r),
            Arr(r["applied"]).Select(a => (string?)a ?? "").ToList(), Failures(r));
    }

    public async Task<SessionStatus> GetSessionStatusAsync(string sessionId, CancellationToken ct = default)
    {
        var r = await CallAsync("session.status", new JsonObject { ["sessionId"] = sessionId }, ct).ConfigureAwait(false);
        return new SessionStatus(State(r), (int?)r["secondsRemaining"] ?? 0);
    }

    public async Task<PreviewState> KeepAsync(string sessionId, CancellationToken ct = default) =>
        State(await CallAsync("session.keep", new JsonObject { ["sessionId"] = sessionId }, ct).ConfigureAwait(false));

    public async Task<RestoreResult> RevertAsync(string sessionId, CancellationToken ct = default)
    {
        var r = await CallAsync("session.revert", new JsonObject { ["sessionId"] = sessionId }, ct).ConfigureAwait(false);
        if (State(r) != PreviewState.Reverted) throw new EngineException("bad_response", $"session.revert returned state {(string?)r["state"]}");
        return new RestoreResult([], Failures(r));
    }

    public async Task<string> CreateBaselineAsync(string? label = null, CancellationToken ct = default)
    {
        var p = new JsonObject();
        if (label is not null) p["label"] = label;
        var r = await CallAsync("backup.createBaseline", p, ct).ConfigureAwait(false);
        return (string?)r["snapshotId"] ?? throw new EngineException("bad_response", "backup.createBaseline returned no snapshotId");
    }

    public async Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("backup.list", null, ct).ConfigureAwait(false);
        return Arr(r["snapshots"]).Select(s => new SnapshotInfo((string?)s!["id"] ?? "", (string?)s["label"] ?? "",
            DateTimeOffset.TryParse((string?)s["createdUtc"], out var d) ? d : default,
            Arr(s["components"]).Select(c => (string?)c ?? "").ToList())).ToList();
    }

    public async Task<RestoreResult> RestoreAsync(string snapshotId, IReadOnlyList<string>? components = null, CancellationToken ct = default)
    {
        var p = new JsonObject { ["snapshotId"] = snapshotId };
        if (components is not null) p["components"] = new JsonArray(components.Select(c => (JsonNode?)c).ToArray());
        var r = await CallAsync("backup.restore", p, ct).ConfigureAwait(false);
        return new RestoreResult(Arr(r["restored"]).Select(a => (string?)a ?? "").ToList(), Failures(r));
    }

    async Task<JsonObject> CallAsync(string method, JsonObject? @params, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pipe = await EnsureConnectedAsync(ct).ConfigureAwait(false);
            var id = Interlocked.Increment(ref _nextId);
            var request = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = @params ?? new JsonObject() };
            JsonObject response;
            try
            {
                await WriteFrameAsync(pipe, Encoding.UTF8.GetBytes(request.ToJsonString()), ct).ConfigureAwait(false);
                response = await ReadFrameAsync(pipe, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or EndOfStreamException)
            {
                DropConnection();
                throw new EngineException(Unavailable, "Lost connection to ThemifyEngine: " + e.Message);
            }
            catch (OperationCanceledException)
            {
                DropConnection(); // the stream position is unknown now
                throw;
            }

            if ((long?)response["id"] != id) throw new EngineException("bad_response", $"Response id {response["id"]} does not match request {id}");
            if ((bool?)response["ok"] != true)
            {
                var err = response["error"];
                throw new EngineException((string?)err?["code"] ?? "internal", (string?)err?["message"] ?? "Engine reported an error.");
            }
            return response["result"] as JsonObject ?? new JsonObject();
        }
        finally { _lock.Release(); }
    }

    async Task<NamedPipeClientStream> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_pipe is { IsConnected: true }) return _pipe;
        DropConnection();
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(ConnectTimeoutMs, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new EngineException(Unavailable, "ThemifyEngine is not running or not reachable (" + e.Message + ")");
        }
        return _pipe = pipe;
    }

    void DropConnection()
    {
        _pipe?.Dispose();
        _pipe = null;
    }

    internal static async Task WriteFrameAsync(Stream s, byte[] payload, CancellationToken ct)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await s.WriteAsync(header, ct).ConfigureAwait(false);
        await s.WriteAsync(payload, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<JsonObject> ReadFrameAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[4];
        await s.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len <= 0 || len > MaxFrameBytes) throw new IOException($"Invalid frame length {len}");
        var body = new byte[len];
        await s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw new IOException("Frame is not a JSON object");
        }
        catch (JsonException e) { throw new IOException("Malformed JSON frame: " + e.Message, e); }
    }

    static IEnumerable<JsonNode?> Arr(JsonNode? n) => n as JsonArray ?? [];

    static IReadOnlyList<KeyFailure> Failures(JsonObject r) => Arr(r["failed"])
        .Select(f => new KeyFailure((string?)f!["key"] ?? "", (string?)f["code"] ?? "", (string?)f["message"] ?? "")).ToList();

    static PreviewState State(JsonObject r) =>
        Enum.TryParse<PreviewState>((string?)r["state"], true, out var s)
            ? s
            : throw new EngineException("bad_response", $"Unknown session state '{(string?)r["state"]}'");

    public void Dispose()
    {
        DropConnection();
        _lock.Dispose();
    }
}
