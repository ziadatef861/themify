using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Themify.Core.Services;

namespace Themify.Desktop.Runtime;

/// <summary>
/// Owns every discovered utility: starts/applies/stops them from <see cref="DesktopRuntimeSettings"/>,
/// isolates failures (one utility throwing only marks that utility Failed) and writes desktop-status.json.
/// No UI types: unit-tested directly.
/// </summary>
public sealed class UtilityHost
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly List<IDesktopUtility> _utilities;
    readonly Dictionary<string, string> _applied = new();   // id -> settings JSON last handed to the utility
    readonly Dictionary<string, string> _failed = new();    // id -> exception message
    readonly string _statusPath;

    public UtilityHost(IEnumerable<IDesktopUtility> utilities, string statusPath)
    {
        _utilities = utilities.ToList();
        _statusPath = statusPath;
    }

    public IReadOnlyList<IDesktopUtility> Utilities => _utilities;
    public event EventHandler? StatusChanged;

    /// <summary>Public non-abstract IDesktopUtility types with a parameterless ctor. A throwing ctor yields a Failed stand-in.</summary>
    public static List<IDesktopUtility> Discover(params Assembly[] assemblies)
    {
        var list = new List<IDesktopUtility>();
        foreach (var t in assemblies.SelectMany(SafeTypes))
        {
            if (!t.IsPublic || t.IsAbstract || !typeof(IDesktopUtility).IsAssignableFrom(t) || t.GetConstructor(Type.EmptyTypes) is null) continue;
            try { list.Add((IDesktopUtility)Activator.CreateInstance(t)!); }
            catch (Exception e) { list.Add(new BrokenUtility(t.Name, e.InnerException?.Message ?? e.Message)); }
        }
        return list;
    }

    static IEnumerable<Type> SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t is not null)!; }
    }

    public (UtilityStatus Status, string? Reason) StatusOf(IDesktopUtility u) =>
        _failed.TryGetValue(u.Id, out var r) ? (UtilityStatus.Failed, r) : (u.Status, u.StatusReason);

    /// <summary>Diffs against what each utility last received and calls only Start/Apply/Stop where something changed.</summary>
    public void ApplySettings(DesktopRuntimeSettings settings)
    {
        foreach (var u in _utilities)
        {
            var s = settings.Utilities.GetValueOrDefault(u.Id) ?? new UtilitySettings();
            var key = JsonSerializer.Serialize(s, Json);
            var running = _applied.ContainsKey(u.Id);
            if (s.Enabled && !running) Guard(u, () => u.Start(s), key);
            else if (s.Enabled && _applied[u.Id] != key) Guard(u, () => u.Apply(s), key);
            else if (!s.Enabled && running) { Guard(u, u.Stop, null); _applied.Remove(u.Id); _failed.Remove(u.Id); }
        }
        WriteStatus();
    }

    public void Activate(string id)
    {
        var u = _utilities.FirstOrDefault(x => x.Id == id);
        if (u is null || !_applied.ContainsKey(id)) return;
        Guard(u, u.Activate, _applied[id]);
        WriteStatus();
    }

    public void StopAll()
    {
        foreach (var u in _utilities.Where(u => _applied.ContainsKey(u.Id))) Guard(u, u.Stop, null);
        _applied.Clear();
        WriteStatus();
    }

    void Guard(IDesktopUtility u, Action a, string? appliedKey)
    {
        try
        {
            a();
            _failed.Remove(u.Id);
            if (appliedKey is not null) _applied[u.Id] = appliedKey;
        }
        catch (Exception e)
        {
            _failed[u.Id] = e.Message;
            // keep it "applied" so the next real settings change retries Apply/Start instead of looping on every reload
            if (appliedKey is not null) _applied[u.Id] = appliedKey;
            Log.Error($"utility {u.Id}", e);
        }
    }

    public void WriteStatus()
    {
        var o = new JsonObject();
        foreach (var u in _utilities)
        {
            var (st, reason) = StatusOf(u);
            o[u.Id] = new JsonObject { ["status"] = st.ToString(), ["reason"] = reason };
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statusPath)!);
            var tmp = _statusPath + ".tmp";
            File.WriteAllText(tmp, o.ToJsonString(Json));
            File.Move(tmp, _statusPath, overwrite: true);   // MoveFileEx(REPLACE_EXISTING): readers never see a partial file
        }
        catch (IOException e) { Log.Error("status write", e); }
        catch (UnauthorizedAccessException e) { Log.Error("status write", e); }
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Stand-in for a utility whose constructor threw, so it still shows up as Failed.</summary>
    sealed class BrokenUtility(string typeName, string error) : IDesktopUtility
    {
        public string Id { get; } = char.ToLowerInvariant(typeName[0]) + typeName[1..].Replace("Utility", "");
        public string DisplayName => typeName;
        public UtilityStatus Status => UtilityStatus.Failed;
        public string? StatusReason => "constructor failed: " + error;
        public void Start(UtilitySettings settings) { }
        public void Apply(UtilitySettings settings) { }
        public void Stop() { }
        public void Activate() { }
    }
}

/// <summary>Local log file under %LOCALAPPDATA%\Themify\logs (no telemetry).</summary>
public static class Log
{
    static readonly object Gate = new();
    public static void Info(string msg) => Write("INFO", msg);
    public static void Error(string where, Exception e) => Write("ERROR", $"{where}: {e.GetType().Name}: {e.Message}");
    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(ThemifyPaths.Logs);
                File.AppendAllText(Path.Combine(ThemifyPaths.Logs, "desktop.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
