using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Themify.Core.Services;
using Themify.Desktop.Runtime;
using Themify.Desktop.Shell;

namespace Themify.Desktop;

public partial class App : Application
{
    Mutex? _mutex;
    TrayIcon? _tray;
    ActivationPipe? _pipe;
    UtilityHost? _host;
    JsonSettingsStore<DesktopRuntimeSettings>? _store;
    JsonSettingsStore<DesktopState>? _state;
    StatusWindow? _status;
    IslandSpace? _island;

    public App()
    {
        InitializeComponent();
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown; // tray host: no window keeps it alive
        UnhandledException += (_, e) => { Log.Error("unhandled", e.Exception); e.Handled = true; };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var cmd = argv.FirstOrDefault()?.TrimStart('-', '/') ?? "show";
        _mutex = new Mutex(true, @"Local\Themify.Desktop.SingleInstance", out var first);
        if (!first)
        {
            ActivationPipe.Send(cmd, argv.ElementAtOrDefault(1));
            Exit();
            return;
        }

        var dq = DispatcherQueue.GetForCurrentThread();
        DesktopServices.Dispatcher = dq;
        _store = new JsonSettingsStore<DesktopRuntimeSettings>(ThemifyPaths.DesktopSettings);
        DesktopServices.Store = _store;
        _state = DesktopState.Open(DesktopState.PathFor(ThemifyPaths.Root), ThemifyPaths.DesktopSettings);
        DesktopServices.StateStore = _state;

        _tray = new TrayIcon("Themify Desktop") { BuildMenu = BuildMenu };
        _tray.LeftClick += ShowStatus;
        _tray.Hotkey += DesktopServices.RaiseHotkey;
        _tray.SessionState += DesktopServices.SetSessionState;
        DesktopServices.MessageWindow = _tray.Hwnd;

        InitSessionState();
        _host = new UtilityHost(UtilityHost.Discover(typeof(App).Assembly), Path.Combine(ThemifyPaths.Root, "desktop-status.json"));
        _host.ApplySettings(_store.Current);
        _island = new IslandSpace();
        DesktopServices.IslandSpace = () => _island.Status;
        _island.Update();
        _store.Changed += (_, _) => dq.TryEnqueue(() => { _host.ApplySettings(_store.Current); _island.Update(); });

        _pipe = new ActivationPipe((c, u) =>
        {
            string? err = null;
            using var done = new ManualResetEventSlim();
            if (!dq.TryEnqueue(() => { try { err = Handle(c, u); } finally { done.Set(); } })) return "shutting down";
            done.Wait(5000);
            return err;
        });
        _pipe.Start();
        Log.Info($"started pid={Environment.ProcessId} utilities={string.Join(",", _host.Utilities.Select(x => x.Id))}");
        if (cmd != "show" && cmd != "background") Handle(cmd, argv.ElementAtOrDefault(1));
    }

    string? Handle(string cmd, string? utility)
    {
        switch (cmd)
        {
            case "show": ShowStatus(); return null;
            case "reload": _host!.ApplySettings(_store!.Load()); return null;
            case "quit": Quit(); return null;
            case "snapshot": _ = UtilityWindow.SnapshotAllAsync(utility ?? Path.Combine(ThemifyPaths.Root, "snapshots")); return null;
            case "openUtility":
                if (_host!.Utilities.All(u => u.Id != utility)) return "unknown utility";
                _host.Activate(utility!);
                return null;
            default: return "unknown cmd";
        }
    }

    IReadOnlyList<TrayIcon.MenuItem?> BuildMenu()
    {
        var items = new List<TrayIcon.MenuItem?>();
        foreach (var u in _host!.Utilities.OrderBy(u => u.DisplayName))
        {
            var enabled = _store!.Current.Utilities.GetValueOrDefault(u.Id)?.Enabled == true;
            var (st, _) = _host.StatusOf(u);
            var suffix = st is UtilityStatus.Unavailable or UtilityStatus.Failed ? $" ({st})" : "";
            items.Add(new(u.DisplayName + suffix, () => SetEnabled(u.Id, !enabled), enabled));
        }
        items.Add(null);
        items.Add(new("Status…", ShowStatus));
        var app = ThemifyAppPath();
        items.Add(new(app is null ? "Open Themify (Themify.exe not found)" : "Open Themify",
            () => Process.Start(new ProcessStartInfo(app!) { UseShellExecute = true }), Enabled: app is not null));
        items.Add(new("Quit Themify Desktop", Quit));
        return items;
    }

    internal void SetEnabled(string id, bool on)
    {
        var s = _store!.Current;
        if (!s.Utilities.TryGetValue(id, out var u)) s.Utilities[id] = u = new UtilitySettings();
        u.Enabled = on;
        // desktop.json is App-owned: the toggle applies to this session; the App persists enable flags.
        _host!.ApplySettings(s);
    }

    void ShowStatus()
    {
        if (_status is null)
        {
            _status = new StatusWindow(_host!, SetEnabled, id => _host!.Activate(id));
            _status.Closed += (_, _) => _status = null;
        }
        _status.Activate();
    }

    static string? ThemifyAppPath() =>
        new[] { Path.Combine(AppContext.BaseDirectory, "Themify.exe"), Path.Combine(AppContext.BaseDirectory, "..", "Themify", "Themify.exe") }
            .FirstOrDefault(File.Exists);

    static void InitSessionState()
    {
        // the input desktop is "Winlogon" (not "Default") while the session is locked
        var h = OpenInputDesktop(0, false, 0x0100 /*DESKTOP_SWITCHDESKTOP*/);
        var name = new char[64];
        var locked = h == IntPtr.Zero || !GetUserObjectInformation(h, 2 /*UOI_NAME*/, name, 128, out _) || new string(name).TrimEnd((char)0) != "Default";
        if (h != IntPtr.Zero) CloseDesktop(h);
        Log.Info($"initial input desktop '{new string(name).TrimEnd((char)0)}' locked={locked}");
        DesktopServices.SetSessionState(locked, null);
    }
    [System.Runtime.InteropServices.DllImport("user32")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int index, char[] info, int len, out int needed);
    [System.Runtime.InteropServices.DllImport("user32")] static extern bool CloseDesktop(IntPtr h);

    void Quit()
    {
        _island?.Dispose();
        _host?.StopAll();
        _pipe?.Dispose();
        _tray?.Dispose();
        _store?.Dispose();
        _state?.Dispose();
        Toasts.Unregister();
        Exit();
    }
}
