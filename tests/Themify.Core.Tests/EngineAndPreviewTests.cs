using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Themify.Core.Engine;
using Themify.Core.Model;
using Themify.Core.Services;

namespace Themify.Core.Tests;

public class EngineClientTests
{
    /// <summary>One-connection fake engine: answers each request with <paramref name="reply"/>(request).</summary>
    static Task Serve(string pipe, Func<JsonObject, JsonObject?> reply, int connections = 1) => Task.Run(async () =>
    {
        for (var c = 0; c < connections; c++)
        {
            await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync();
            while (true)
            {
                JsonObject req;
                try { req = await EngineClient.ReadFrameAsync(server, CancellationToken.None); }
                catch (EndOfStreamException) { break; }
                var res = reply(req);
                if (res is null) break; // simulate the engine dropping the connection
                res["id"] = req["id"]!.GetValue<long>();
                await EngineClient.WriteFrameAsync(server, Encoding.UTF8.GetBytes(res.ToJsonString()), CancellationToken.None);
            }
        }
    });

    static string PipeName() => "Themify.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task FramesRequestsAndParsesResults()
    {
        var name = PipeName();
        var seen = new List<JsonObject>();
        var server = Serve(name, req =>
        {
            seen.Add(req);
            return (string?)req["method"] switch
            {
                "engine.ping" => new JsonObject { ["ok"] = true, ["result"] = new JsonObject { ["version"] = "1.0", ["elevated"] = false, ["osBuild"] = 26100 } },
                "session.begin" => new JsonObject { ["ok"] = true, ["result"] = new JsonObject
                {
                    ["sessionId"] = "s1", ["state"] = "PreviewActive", ["applied"] = new JsonArray("native.a"),
                    ["failed"] = new JsonArray(new JsonObject { ["key"] = "native.b", ["code"] = "unsupported", ["message"] = "no" }),
                } },
                _ => new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "no_session", ["message"] = "gone" } },
            };
        });

        using var client = new EngineClient(name);
        var info = await client.PingAsync();
        Assert.Equal(("1.0", 26100), (info.Version, info.OsBuild));

        var r = await client.BeginSessionAsync([new ComponentChange("colors", new Dictionary<string, JsonNode?> { ["native.a"] = true })], preview: true, 15);
        Assert.Equal(("s1", PreviewState.PreviewActive), (r.SessionId, r.State));
        Assert.Equal(["native.a"], r.Applied);
        Assert.Equal("unsupported", r.Failed.Single().Code);

        var ex = await Assert.ThrowsAsync<EngineException>(() => client.KeepAsync("s1"));
        Assert.Equal("no_session", ex.Code);

        Assert.Equal("preview", (string?)seen[1]["params"]!["mode"]);
        Assert.True((bool)seen[1]["params"]!["changes"]![0]!["properties"]!["native.a"]!);
        Assert.True(seen[1]["id"]!.GetValue<long>() > seen[0]["id"]!.GetValue<long>());
        client.Dispose();
        await server;
    }

    [Fact]
    public async Task AbsentEngineIsUnavailableWithinTimeout()
    {
        using var client = new EngineClient(PipeName());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<EngineException>(() => client.PingAsync());
        Assert.Equal(EngineClient.Unavailable, ex.Code);
        Assert.InRange(sw.ElapsedMilliseconds, 0, 4000);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ReconnectsAfterConnectionDrop()
    {
        var name = PipeName();
        var calls = 0;
        var pong = new JsonObject { ["ok"] = true, ["result"] = new JsonObject { ["version"] = "2" } };
        var server = Serve(name, _ => ++calls == 2 ? null : (JsonObject)pong.DeepClone(), connections: 2);
        using var client = new EngineClient(name);
        await client.PingAsync();
        var ex = await Assert.ThrowsAsync<EngineException>(() => client.PingAsync()); // server hangs up mid-call
        Assert.Equal(EngineClient.Unavailable, ex.Code);
        Assert.Equal("2", (await client.PingAsync()).Version); // next call reconnects
        client.Dispose();
        await server;
    }
}

public class PreviewServiceTests
{
    static readonly ThemeComposer Composer = new();

    static ThemeDocument Theme()
    {
        var t = Composer.ApplyPreset(new ThemeDocument(), PresetCatalog.LoadEmbedded().Find("native:dark-mode")!).Theme;
        return Composer.SetUserProperty(t, "island", "runtime.enabled", JsonValue.Create(true));
    }

    static (PreviewService Svc, FakeEngine Engine, MemoryStore<DesktopRuntimeSettings> Runtime) Make(int timeout = 15)
    {
        var engine = new FakeEngine { Begin = () => new SessionResult("s1", PreviewState.PreviewActive, ["native.appsUseLightTheme"], []) };
        var runtime = new MemoryStore<DesktopRuntimeSettings>();
        var app = new MemoryStore<AppSettings>();
        app.Save(new AppSettings { PreviewTimeoutSeconds = timeout });
        return (new PreviewService(engine, Composer, runtime, app), engine, runtime);
    }

    static bool IslandOn(MemoryStore<DesktopRuntimeSettings> r) => r.Current.Utilities.TryGetValue("island", out var u) && u.Enabled;

    [Fact]
    public async Task KeepConfirmedByEngine()
    {
        var (svc, engine, runtime) = Make();
        var states = new List<PreviewState>();
        svc.StateChanged += (_, _) => states.Add(svc.State);
        await svc.TryOnDesktopAsync(Theme());
        Assert.Equal(PreviewState.PreviewActive, svc.State);
        Assert.True(IslandOn(runtime));
        Assert.Equal("colors", engine.Began.Single().Single().Component);

        await svc.KeepAsync();
        Assert.Equal(PreviewState.Kept, svc.State);
        Assert.Contains("keep", engine.Calls);
        Assert.True(IslandOn(runtime));
        Assert.Equal([PreviewState.Applying, PreviewState.PreviewActive], states.Take(2));
        svc.Dispose();
    }

    [Fact]
    public async Task KeepNotConfirmedFails()
    {
        var (svc, engine, runtime) = Make();
        engine.Keep = () => throw new EngineException("no_session", "expired");
        await svc.TryOnDesktopAsync(Theme());
        await svc.KeepAsync();
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.False(IslandOn(runtime));
        svc.Dispose();
    }

    [Fact]
    public async Task ExplicitRevertRestoresRuntimeAndEngine()
    {
        var (svc, engine, runtime) = Make();
        await svc.TryOnDesktopAsync(Theme());
        await svc.RevertAsync();
        Assert.Equal(PreviewState.Reverted, svc.State);
        Assert.Contains("revert", engine.Calls);
        Assert.False(IslandOn(runtime));
        svc.Dispose();
    }

    [Fact]
    public async Task TimeoutRevertsWhenEngineReportsReverted()
    {
        var (svc, engine, runtime) = Make(timeout: 2);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        engine.Status = () => DateTime.UtcNow < deadline
            ? new SessionStatus(PreviewState.PreviewActive, (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds))
            : new SessionStatus(PreviewState.Reverted, 0);
        await svc.TryOnDesktopAsync(Theme());
        Assert.True(IslandOn(runtime));
        await Wait.Until(() => svc.State != PreviewState.PreviewActive, 8000);
        Assert.Equal(PreviewState.Reverted, svc.State);
        Assert.False(IslandOn(runtime));
        Assert.Contains("status", engine.Calls);
        svc.Dispose();
    }

    [Fact]
    public async Task LocalTimerRevertsWhenEngineStopsAnswering()
    {
        var (svc, engine, runtime) = Make(timeout: 2);
        engine.Status = () => throw new EngineException(EngineClient.Unavailable, "gone");
        await svc.TryOnDesktopAsync(Theme());
        await Wait.Until(() => svc.State != PreviewState.PreviewActive, 8000);
        Assert.Equal(PreviewState.Reverted, svc.State);
        Assert.False(IslandOn(runtime));
        svc.Dispose();
    }

    [Fact]
    public async Task EngineFailureIsFailed()
    {
        var (svc, engine, runtime) = Make();
        engine.Begin = () => throw new EngineException("apply_failed", "boom");
        await svc.TryOnDesktopAsync(Theme());
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.Contains("boom", svc.LastError);
        Assert.Equal(0, runtime.Saves); // no runtime write after failure

        engine.Begin = () => new SessionResult("s2", PreviewState.PreviewActive, [], [new KeyFailure("native.appsUseLightTheme", "unsupported", "nope")]);
        await svc.TryOnDesktopAsync(Theme());
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.Contains("revert", engine.Calls);
        svc.Dispose();
    }

    [Fact]
    public async Task AbsentEngineIsSimulated()
    {
        var (svc, engine, runtime) = Make();
        engine.Begin = () => throw new EngineException(EngineClient.Unavailable, "pipe not found");
        await svc.TryOnDesktopAsync(Theme());
        Assert.Equal(PreviewState.Simulated, svc.State);
        Assert.Contains("not running", svc.LastError);
        Assert.False(IslandOn(runtime));
        await svc.RevertAsync();
        Assert.Equal(PreviewState.Ready, svc.State);
        svc.Dispose();
    }

    [Fact]
    public async Task RuntimeWriteFailureFailsAndRevertsEngineSession()
    {
        var (svc, engine, runtime) = Make();
        runtime.FailSave = new IOException("disk full");
        await svc.TryOnDesktopAsync(Theme());
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.Contains("disk full", svc.LastError);
        Assert.Contains("revert", engine.Calls);

        await svc.ApplyAsync(Theme());
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.Contains("disk full", svc.LastError);
        svc.Dispose();
    }

    [Fact]
    public async Task RuntimeRestoreFailureOnRevertIsFailedNotActive()
    {
        var (svc, engine, runtime) = Make();
        await svc.TryOnDesktopAsync(Theme());
        runtime.FailSave = new UnauthorizedAccessException("locked");
        await svc.RevertAsync();
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.Contains("locked", svc.LastError);
        Assert.Contains("revert", engine.Calls); // engine part still reverted
        svc.Dispose();
    }

    [Fact]
    public async Task CancellationDuringBeginIsNotStuckApplying()
    {
        var (svc, engine, runtime) = Make();
        var cts = new CancellationTokenSource();
        // The engine call is in flight when the caller cancels.
        engine.BeginAsync = async ct => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.TryOnDesktopAsync(Theme(), cts.Token));
        Assert.Equal(PreviewState.Ready, svc.State);
        Assert.Equal(0, runtime.Saves);

        cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.ApplyAsync(Theme(), cts.Token));
        Assert.Equal(PreviewState.Ready, svc.State);
        svc.Dispose();
    }

    [Fact]
    public async Task ComposerFailureIsFailed()
    {
        var engine = new FakeEngine();
        var runtime = new MemoryStore<DesktopRuntimeSettings>();
        using var svc = new PreviewService(engine, new ThrowingComposer(), runtime, new MemoryStore<AppSettings>());
        await svc.TryOnDesktopAsync(Theme());
        Assert.Equal(PreviewState.Failed, svc.State);
        Assert.Contains("plan broke", svc.LastError);
    }

    sealed class ThrowingComposer : IThemeComposer
    {
        public CompositionResult ApplyPreset(ThemeDocument theme, ComponentPreset preset, ConflictPolicy policy = ConflictPolicy.KeepUser) => throw new NotSupportedException();
        public ThemeDocument SetUserProperty(ThemeDocument theme, string componentId, string key, JsonNode? value) => throw new NotSupportedException();
        public ThemeDocument ResetComponent(ThemeDocument theme, string componentId) => throw new NotSupportedException();
        public IReadOnlyList<PropertyConflict> Validate(ThemeDocument theme) => [];
        public (IReadOnlyList<ComponentChange> EngineChanges, DesktopRuntimeSettings Runtime) Plan(ThemeDocument theme, DesktopRuntimeSettings current) =>
            throw new InvalidOperationException("plan broke");
    }

    [Fact]
    public async Task ApplyPersistsThroughEngine()
    {
        var (svc, engine, runtime) = Make();
        engine.Begin = () => new SessionResult("p1", PreviewState.Kept, ["native.appsUseLightTheme"], []);
        await svc.ApplyAsync(Theme());
        Assert.Equal(PreviewState.Kept, svc.State);
        Assert.Equal("begin:persist", engine.Calls.Single());
        Assert.True(IslandOn(runtime));
        svc.Dispose();
    }
}
