using System.Text.Json.Nodes;
using Themify.Core.Model;

namespace Themify.Core.Engine;

public sealed record EngineInfo(string Version, bool Elevated, int OsBuild);
public sealed record ComponentChange(string Component, IReadOnlyDictionary<string, JsonNode?> Properties);
public sealed record KeyFailure(string Key, string Code, string Message);
public sealed record SessionResult(string SessionId, PreviewState State, IReadOnlyList<string> Applied, IReadOnlyList<KeyFailure> Failed);
public sealed record SessionStatus(PreviewState State, int SecondsRemaining);
public sealed record SnapshotInfo(string Id, string Label, DateTimeOffset CreatedUtc, IReadOnlyList<string> Components);
public sealed record RestoreResult(IReadOnlyList<string> Restored, IReadOnlyList<KeyFailure> Failed);

public sealed class EngineException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Client for ThemifyEngine.exe over \\.\pipe\Themify.Engine.v1 (see docs/ARCHITECTURE.md).</summary>
public interface IEngineClient
{
    bool IsConnected { get; }
    Task<EngineInfo> PingAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ComponentCapability>> GetCapabilitiesAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, JsonNode?>> ReadComponentAsync(string component, CancellationToken ct = default);
    Task<SessionResult> BeginSessionAsync(IReadOnlyList<ComponentChange> changes, bool preview, int timeoutSeconds = 15, CancellationToken ct = default);
    Task<SessionStatus> GetSessionStatusAsync(string sessionId, CancellationToken ct = default);
    Task<PreviewState> KeepAsync(string sessionId, CancellationToken ct = default);
    Task<RestoreResult> RevertAsync(string sessionId, CancellationToken ct = default);
    Task<string> CreateBaselineAsync(string? label = null, CancellationToken ct = default);
    Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(CancellationToken ct = default);
    Task<RestoreResult> RestoreAsync(string snapshotId, IReadOnlyList<string>? components = null, CancellationToken ct = default);
}
