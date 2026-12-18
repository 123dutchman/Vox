namespace Vox.Core;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>A key combination such as "Ctrl+Alt+Space", with the key as a Windows virtual-key code.</summary>
public readonly record struct HotkeyChord(KeyModifiers Modifiers, int Key)
{
    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = 0x20, ["Spatie"] = 0x20,
        ["Escape"] = 0x1B, ["Esc"] = 0x1B,
        ["Enter"] = 0x0D, ["Return"] = 0x0D,
        ["Tab"] = 0x09,
        ["Backspace"] = 0x08,
        ["Pause"] = 0x13,
        ["Insert"] = 0x2D, ["Delete"] = 0x2E, ["Del"] = 0x2E,
        ["Home"] = 0x24, ["End"] = 0x23, ["PageUp"] = 0x21, ["PageDown"] = 0x22,
        ["Up"] = 0x26, ["Down"] = 0x28, ["Left"] = 0x25, ["Right"] = 0x27,
        ["Backquote"] = 0xC0, ["`"] = 0xC0,
        ["CapsLock"] = 0x14, ["ScrollLock"] = 0x91,
    };

    public static bool TryParse(string? text, out HotkeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var mods = KeyModifiers.None;
        int key = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= KeyModifiers.Ctrl; continue;
                case "alt": mods |= KeyModifiers.Alt; continue;
                case "shift": mods |= KeyModifiers.Shift; continue;
                case "win" or "windows": mods |= KeyModifiers.Win; continue;
            }
            if (key != 0) return false; // two non-modifier keys
            if (Named.TryGetValue(raw, out var vk)) key = vk;
            else if (raw.Length == 1 && char.IsAsciiLetterOrDigit(raw[0])) key = char.ToUpperInvariant(raw[0]);
            else if (raw.Length is 2 or 3 && (raw[0] is 'F' or 'f') && int.TryParse(raw[1..], out var f) && f is >= 1 and <= 24)
                key = 0x70 + f - 1;
            else return false;
        }
        if (key == 0) return false;
        chord = new HotkeyChord(mods, key);
        return true;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(KeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(KeyModifiers.Win)) parts.Add("Win");
        int key = Key;
        var name = Named.FirstOrDefault(kv => kv.Value == key && kv.Key.Length > 1).Key;
        if (name is null)
        {
            if (Key is >= 0x70 and <= 0x87) name = "F" + (Key - 0x70 + 1);
            else name = ((char)Key).ToString();
        }
        parts.Add(name);
        return string.Join("+", parts);
    }
}
