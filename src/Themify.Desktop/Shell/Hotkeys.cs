using System.Runtime.InteropServices;
using Themify.Desktop.Runtime;

namespace Themify.Desktop.Shell;

/// <summary>Global hotkeys via RegisterHotKey only (no low-level keyboard hooks anywhere in Themify.Desktop).</summary>
public static class Hotkeys
{
    static int _nextId = 0x100;
    static readonly Dictionary<int, Action> Handlers = new();

    static Hotkeys() => DesktopServices.Hotkey += id => { if (Handlers.TryGetValue(id, out var a)) a(); };

    /// <summary>"Ctrl+Shift+M", "Alt+Space", "Win+F2" → (modifiers, virtual key). null if unparseable.</summary>
    public static (uint Mods, uint Vk)? Parse(string text)
    {
        uint mods = 0, vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var p = raw.ToLowerInvariant();
            switch (p)
            {
                case "ctrl" or "control": mods |= Native.MOD_CONTROL; continue;
                case "alt": mods |= Native.MOD_ALT; continue;
                case "shift": mods |= Native.MOD_SHIFT; continue;
                case "win": mods |= Native.MOD_WIN; continue;
            }
            if (vk != 0) return null;
            vk = p switch
            {
                "space" => 0x20, "enter" => 0x0D, "tab" => 0x09, "esc" or "escape" => 0x1B, "`" => 0xC0,
                _ when p.Length == 1 && char.IsAsciiLetterOrDigit(p[0]) => char.ToUpperInvariant(p[0]),
                _ when p.Length is 2 or 3 && p[0] == 'f' && int.TryParse(p[1..], out var f) && f is >= 1 and <= 24 => (uint)(0x6F + f),
                _ => 0,
            };
            if (vk == 0) return null;
        }
        return vk == 0 || mods == 0 ? null : (mods, vk);
    }

    /// <summary>Registers the first combination that is free. Returns (id, combo used, error). id = 0 on failure.</summary>
    public static (int Id, string? Used, string? Error) Register(IEnumerable<string> candidates, Action onPress)
    {
        var errors = new List<string>();
        foreach (var c in candidates)
        {
            if (Parse(c) is not { } k) { errors.Add($"'{c}' is not a valid hotkey"); continue; }
            var id = ++_nextId;
            if (Native.RegisterHotKey(DesktopServices.MessageWindow, id, k.Mods | Native.MOD_NOREPEAT, k.Vk))
            {
                Handlers[id] = onPress;
                return (id, c, errors.Count > 0 ? string.Join("; ", errors) : null);
            }
            var err = Marshal.GetLastWin32Error();
            errors.Add(err == 1409 ? $"{c} is already used by another app" : $"{c}: RegisterHotKey error {err}");
        }
        return (0, null, string.Join("; ", errors));
    }

    public static void Unregister(int id)
    {
        if (id == 0) return;
        Native.UnregisterHotKey(DesktopServices.MessageWindow, id);
        Handlers.Remove(id);
    }
}
