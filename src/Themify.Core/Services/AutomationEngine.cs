using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Themify.Core.Services;

/// <summary>Persisted form of automation.json.</summary>
public sealed class AutomationConfig
{
    public List<AutomationRule> Rules { get; set; } = new();
    public bool ManualOverride { get; set; }
}

/// <summary>One sample of the signals automation rules react to.</summary>
internal sealed record SystemState(bool LightMode, bool OnAc, int BatteryPercent, IReadOnlySet<string> Processes, int DisplayCount, int NotificationState);

/// <summary>
/// Evaluates automation rules every 2 s by sampling system state and firing on transitions (edge-triggered).
/// Trigger args: time {at:"HH:mm", days:"Mon,Tue"}; colorMode {mode:light|dark}; power {source:ac|battery} or {batteryBelow:N};
/// appLaunch/appClose {process:"name.exe"}; monitor {event:connect|disconnect}; fullscreen/gaming {state:enter|exit}; manual (run via RunRuleAsync).
/// Action args: applyTheme {themeId}; toggleUtility {utility, enabled:true|false}; setColorMode {mode:dark|light}.
/// </summary>
public sealed class AutomationEngine : IAutomationEngine, IDisposable
{
    // SHQueryUserNotificationState values
    const int QunsBusy = 2, QunsRunningD3DFullScreen = 3, QunsPresentationMode = 4;

    readonly ISettingsStore<AppSettings> _app;
    readonly Func<string, Task> _applyTheme;
    readonly Func<string, bool, Task> _toggleUtility;
    readonly Func<bool, Task> _setDarkMode;
    readonly Func<DateTime> _clock;
    readonly Func<bool, SystemState> _probe;
    readonly JsonSettingsStore<AutomationConfig> _store;
    Timer? _timer;
    int _ticking;
    SystemState? _prev;
    DateTime _prevTime;

    public AutomationEngine(ISettingsStore<AppSettings> app, Func<string, Task> applyThemeById, Func<string, bool, Task> toggleUtility, Func<bool, Task> setDarkMode)
        : this(app, applyThemeById, toggleUtility, setDarkMode, () => DateTime.Now, SystemProbe.Sample, Path.Combine(ThemifyPaths.Root, "automation.json")) { }

    internal AutomationEngine(ISettingsStore<AppSettings> app, Func<string, Task> applyThemeById, Func<string, bool, Task> toggleUtility,
        Func<bool, Task> setDarkMode, Func<DateTime> clock, Func<bool, SystemState> probe, string configPath)
    {
        _app = app;
        _applyTheme = applyThemeById;
        _toggleUtility = toggleUtility;
        _setDarkMode = setDarkMode;
        _clock = clock;
        _probe = probe;
        _store = new JsonSettingsStore<AutomationConfig>(configPath);
    }

    public IReadOnlyList<AutomationRule> Rules => _store.Current.Rules;

    /// <summary>Last action failure, for display; actions run unattended so failures cannot be thrown to a caller.</summary>
    public string? LastError { get; private set; }

    public bool ManualOverride
    {
        get => _store.Current.ManualOverride;
        set => _store.Save(new AutomationConfig { Rules = _store.Current.Rules, ManualOverride = value });
    }

    public event EventHandler<string>? RuleFired;

    public void Save(IReadOnlyList<AutomationRule> rules) =>
        _store.Save(new AutomationConfig { Rules = rules.ToList(), ManualOverride = _store.Current.ManualOverride });

    public void Start() => _timer ??= new Timer(_ => _ = TickAsync(), null, TimeSpan.Zero, TimeSpan.FromSeconds(2));

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _prev = null;
    }

    /// <summary>Runs a rule's action now (used for manual rules).</summary>
    public Task RunRuleAsync(string ruleId) =>
        Rules.FirstOrDefault(r => r.Id == ruleId) is { } rule ? ExecuteAsync(rule) : Task.CompletedTask;

    internal async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var rules = Rules.Where(r => r.Enabled).ToList();
            var now = _clock();
            var state = _probe(rules.Any(r => r.Trigger is "appLaunch" or "appClose"));
            var (prev, prevTime) = (_prev, _prevTime);
            (_prev, _prevTime) = (state, now);
            if (prev is null || ManualOverride) return; // first sample is the baseline
            foreach (var rule in rules.Where(r => Fires(r, prev, state, prevTime, now)))
                await ExecuteAsync(rule).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    async Task ExecuteAsync(AutomationRule rule)
    {
        var a = rule.ActionArgs;
        try
        {
            switch (rule.Action)
            {
                case "applyTheme" when a.TryGetValue("themeId", out var id) && id.Length > 0:
                    if (_app.Current.ActiveThemeId == id) return; // already active, nothing to do
                    await _applyTheme(id).ConfigureAwait(false);
                    break;
                case "toggleUtility" when a.TryGetValue("utility", out var u):
                    await _toggleUtility(u, !a.TryGetValue("enabled", out var e) || bool.Parse(e)).ConfigureAwait(false);
                    break;
                case "setColorMode" when a.TryGetValue("mode", out var m):
                    await _setDarkMode(string.Equals(m, "dark", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                    break;
                default:
                    LastError = $"Rule \"{rule.Name}\" has an incomplete action ({rule.Action}).";
                    return;
            }
            RuleFired?.Invoke(this, rule.Id);
        }
        catch (Exception ex)
        {
            LastError = $"Rule \"{rule.Name}\" failed: {ex.Message}";
        }
    }

    /// <summary>True when the rule's trigger condition became true between the two samples.</summary>
    internal static bool Fires(AutomationRule rule, SystemState prev, SystemState now, DateTime prevTime, DateTime nowTime)
    {
        var t = rule.TriggerArgs;
        string Arg(string k, string d = "") => t.TryGetValue(k, out var v) ? v.Trim() : d;
        switch (rule.Trigger)
        {
            case "time":
                if (!TimeSpan.TryParseExact(Arg("at"), @"hh\:mm", CultureInfo.InvariantCulture, out var at)) return false;
                var candidate = nowTime.Date + at;
                if (candidate > nowTime) candidate = candidate.AddDays(-1);
                var days = Arg("days");
                return candidate > prevTime && (days.Length == 0 || days.Split(',').Any(d =>
                    d.Trim().Length >= 3 && candidate.DayOfWeek.ToString().StartsWith(d.Trim()[..3], StringComparison.OrdinalIgnoreCase)));
            case "colorMode":
                return prev.LightMode != now.LightMode && now.LightMode == Arg("mode").Equals("light", StringComparison.OrdinalIgnoreCase);
            case "power":
                if (int.TryParse(Arg("batteryBelow"), out var below))
                    return !now.OnAc && now.BatteryPercent >= 0 && now.BatteryPercent < below && (prev.BatteryPercent >= below || prev.OnAc);
                return prev.OnAc != now.OnAc && now.OnAc == Arg("source", "ac").Equals("ac", StringComparison.OrdinalIgnoreCase);
            case "appLaunch":
            case "appClose":
                var name = ProcessKey(Arg("process"));
                if (name.Length == 0) return false;
                var (was, isNow) = (prev.Processes.Contains(name), now.Processes.Contains(name));
                return rule.Trigger == "appLaunch" ? !was && isNow : was && !isNow;
            case "monitor":
                return Arg("event", "connect").Equals("disconnect", StringComparison.OrdinalIgnoreCase)
                    ? now.DisplayCount < prev.DisplayCount
                    : now.DisplayCount > prev.DisplayCount;
            case "fullscreen":
            case "gaming":
                Func<int, bool> active = rule.Trigger == "gaming"
                    ? s => s == QunsRunningD3DFullScreen
                    : s => s is QunsBusy or QunsRunningD3DFullScreen or QunsPresentationMode;
                var enter = !Arg("state", "enter").Equals("exit", StringComparison.OrdinalIgnoreCase);
                return active(prev.NotificationState) != active(now.NotificationState) && active(now.NotificationState) == enter;
            default:
                return false; // manual rules only run through RunRuleAsync
        }
    }

    internal static string ProcessKey(string name)
    {
        name = Path.GetFileName(name.Trim()).ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    public void Dispose()
    {
        Stop();
        _store.Dispose();
    }

    static class SystemProbe
    {
        public static SystemState Sample(bool includeProcesses)
        {
            // shortcut: AppsUseLightTheme is read on each 2 s poll instead of RegNotifyChangeKeyValue; switch if polling ever shows up in profiles.
            var light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int v && v != 0;
            var onAc = true;
            var battery = -1;
            if (GetSystemPowerStatus(out var ps))
            {
                onAc = ps.ACLineStatus != 0; // 255 = unknown, treated as AC
                battery = ps.BatteryLifePercent == 255 ? -1 : ps.BatteryLifePercent;
            }
            var quns = SHQueryUserNotificationState(out var n) == 0 ? n : 0;
            IReadOnlySet<string> processes = new HashSet<string>();
            if (includeProcesses)
            {
                var all = Process.GetProcesses();
                processes = all.Select(p => { try { return p.ProcessName.ToLowerInvariant(); } catch (InvalidOperationException) { return ""; } }).ToHashSet();
                foreach (var p in all) p.Dispose();
            }
            return new SystemState(light, onAc, battery, processes, GetSystemMetrics(80 /* SM_CMONITORS */), quns);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SystemPowerStatus
        {
            public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
            public int BatteryLifeTime, BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    }
}
