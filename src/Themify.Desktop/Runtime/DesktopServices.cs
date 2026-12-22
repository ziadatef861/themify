using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Themify.Core.Services;

namespace Themify.Desktop.Runtime;

/// <summary>Process-wide services for utilities (they are created by reflection with no constructor arguments).</summary>
public static class DesktopServices
{
    public static ISettingsStore<DesktopRuntimeSettings>? Store { get; set; }
    public static DispatcherQueue? Dispatcher { get; set; }
    /// <summary>Hidden tray window: RegisterHotKey target. Zero in tests.</summary>
    public static IntPtr MessageWindow { get; set; }
    public static event Action<int>? Hotkey;
    /// <summary>False while the session is locked or the display is off: utilities stop timers/polling/rendering.</summary>
    public static bool IsActive => !Locked && !DisplayOff;
    public static bool Locked { get; private set; }
    public static bool DisplayOff { get; private set; }
    public static event Action? ActiveChanged;
    /// <summary>Island space reservation status line (shell feature, shown in Status and Quick Controls).</summary>
    public static Func<string> IslandSpace { get; set; } = () => "Off";
    internal static void SetSessionState(bool? locked, bool? displayOff)
    {
        var was = IsActive;
        Locked = locked ?? Locked;
        DisplayOff = displayOff ?? DisplayOff;
        if (was != IsActive) { Log.Info($"session active={IsActive} locked={Locked} displayOff={DisplayOff}"); ActiveChanged?.Invoke(); }
    }
    internal static void RaiseHotkey(int id) => Hotkey?.Invoke(id);

    /// <summary>Desktop-owned state (desktop-state.json). Null in tests that don't set it.</summary>
    public static ISettingsStore<DesktopState>? StateStore { get; set; }
    static readonly Dictionary<string, Dictionary<string, JsonNode?>> Scratch = new();

    /// <summary>Live state dictionary of one utility.</summary>
    public static Dictionary<string, JsonNode?> State(string utilityId)
    {
        var all = StateStore?.Current.Utilities ?? Scratch;
        if (!all.TryGetValue(utilityId, out var d)) all[utilityId] = d = new();
        return d;
    }

    /// <summary>State value if Desktop recorded one, else the App's config value (user default).</summary>
    public static JsonNode? Get(string utilityId, UtilitySettings settings, string key) =>
        State(utilityId).GetValueOrDefault(key) ?? settings.Config.GetValueOrDefault(key);

    /// <summary>Mutates one utility's state and saves desktop-state.json atomically. desktop.json is never written by Desktop.</summary>
    public static void SaveState(string utilityId, Action<Dictionary<string, JsonNode?>> mutate)
    {
        mutate(State(utilityId));
        StateStore?.Save(StateStore.Current);
    }

    public static void Post(Action a)
    {
        if (Dispatcher is null || Dispatcher.HasThreadAccess) a();
        else Dispatcher.TryEnqueue(() => a());
    }
}

internal static class Fluent { public static T With<T>(this T t, Action<T> a) { a(t); return t; } }
