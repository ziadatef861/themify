namespace Themify.Desktop.Productivity.Common;

public readonly record struct HotkeySpec(uint Modifiers, uint VirtualKey, string Text)
{
    public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8, NoRepeat = 0x4000;

    /// <summary>Parses "Ctrl+Shift+V", "Alt+F10", "Win+Space". Requires at least one modifier and one key.</summary>
    public static HotkeySpec? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        uint mods = 0, vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var t = raw.ToUpperInvariant();
            switch (t)
            {
                case "CTRL" or "CONTROL": mods |= Ctrl; continue;
                case "ALT": mods |= Alt; continue;
                case "SHIFT": mods |= Shift; continue;
                case "WIN" or "WINDOWS": mods |= Win; continue;
            }
            if (vk != 0) return null;
            vk = KeyCode(t);
            if (vk == 0) return null;
        }
        return mods == 0 || vk == 0 ? null : new HotkeySpec(mods, vk, text.Trim());
    }

    private static uint KeyCode(string t)
    {
        if (t.Length == 1 && (char.IsAsciiLetterUpper(t[0]) || char.IsAsciiDigit(t[0]))) return t[0];
        if (t.Length >= 2 && t[0] == 'F' && int.TryParse(t[1..], out var f) && f is >= 1 and <= 24) return (uint)(0x70 + f - 1);
        return t switch
        {
            "SPACE" => 0x20, "ENTER" => 0x0D, "TAB" => 0x09, "INSERT" => 0x2D, "HOME" => 0x24, "END" => 0x23,
            "PAGEUP" => 0x21, "PAGEDOWN" => 0x22, "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
            "`" or "OEM3" => 0xC0, "." => 0xBE, "," => 0xBC, ";" => 0xBA, "/" => 0xBF,
            _ => 0,
        };
    }
}

/// <summary>Global hotkeys on a message-only window. Register returns a user-facing error (conflict) or null.</summary>
public sealed class HotkeyHost : IDisposable
{
    private readonly MessageWindow _win = new("Hotkeys");
    private readonly Dictionary<int, Action> _actions = new();
    private int _next = 1;

    public HotkeyHost() => _win.Message += (m, w, _) => { if (m == Native.WM_HOTKEY && _actions.TryGetValue((int)w, out var a)) a(); };

    public string? Register(string? text, Action action, out int id)
    {
        id = 0;
        var spec = HotkeySpec.Parse(text);
        if (spec is null) return $"Hotkey \"{text}\" is not valid (use e.g. Ctrl+Shift+V).";
        id = _next++;
        if (!Native.RegisterHotKey(_win.Handle, id, spec.Value.Modifiers | HotkeySpec.NoRepeat, spec.Value.VirtualKey))
        {
            id = 0;
            return $"Hotkey {spec.Value.Text} is already in use by another application.";
        }
        _actions[id] = action;
        return null;
    }

    public void Unregister(int id)
    {
        if (id != 0 && _actions.Remove(id)) Native.UnregisterHotKey(_win.Handle, id);
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys.ToList()) Unregister(id);
        _win.Dispose();
    }
}
