using System.Runtime.InteropServices;

namespace Vox.Automation;

/// <summary>A parsed key combination: modifier virtual-keys plus one main key.</summary>
public sealed record KeyCombo(IReadOnlyList<int> Modifiers, int Key, bool KeyNeedsShift = false);

/// <summary>Parses key names as the model writes them ("ctrl+shift+t", "enter", "volume_up").</summary>
public static class KeyParser
{
    public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RETURN = 0x0D, VK_TAB = 0x09, VK_DELETE = 0x2E, VK_ESCAPE = 0x1B;

    private static readonly Dictionary<string, int> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = VK_CONTROL, ["control"] = VK_CONTROL, ["ctl"] = VK_CONTROL,
        ["alt"] = VK_MENU, ["option"] = VK_MENU,
        ["shift"] = VK_SHIFT,
        ["win"] = VK_LWIN, ["windows"] = VK_LWIN, ["meta"] = VK_LWIN, ["super"] = VK_LWIN, ["cmd"] = VK_LWIN,
    };

    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["escape"] = 0x1B, ["esc"] = 0x1B,
        ["space"] = 0x20, ["spacebar"] = 0x20, ["spatie"] = 0x20,
        ["backspace"] = 0x08, ["back"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["page_up"] = 0x21, ["pgup"] = 0x21,
        ["pagedown"] = 0x22, ["page_down"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["arrowup"] = 0x26, ["arrowdown"] = 0x28, ["arrowleft"] = 0x25, ["arrowright"] = 0x27,
        ["capslock"] = 0x14, ["numlock"] = 0x90, ["scrolllock"] = 0x91,
        ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["print_screen"] = 0x2C,
        ["pause"] = 0x13,
        ["menu"] = 0x5D, ["apps"] = 0x5D, ["contextmenu"] = 0x5D,
        ["volume_up"] = 0xAF, ["volumeup"] = 0xAF,
        ["volume_down"] = 0xAE, ["volumedown"] = 0xAE,
        ["volume_mute"] = 0xAD, ["volumemute"] = 0xAD, ["mute"] = 0xAD,
        ["media_play_pause"] = 0xB3, ["play_pause"] = 0xB3, ["playpause"] = 0xB3,
        ["media_next"] = 0xB0, ["next_track"] = 0xB0,
        ["media_previous"] = 0xB1, ["media_prev"] = 0xB1, ["previous_track"] = 0xB1,
        ["media_stop"] = 0xB2,
        ["browser_back"] = 0xA6, ["browser_forward"] = 0xA7, ["browser_refresh"] = 0xA8,
        ["plus"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE, ["dot"] = 0xBE,
    };

    /// <summary>Keys that need KEYEVENTF_EXTENDEDKEY.</summary>
    public static bool IsExtended(int vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
        or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x2C or 0x6F or 0x90
        or (>= 0xA6 and <= 0xB7);

    public static bool TryParseKey(string name, out int vk, out bool needsShift)
    {
        needsShift = false;
        vk = 0;
        name = name.Trim();
        if (name.Length == 0) return false;
        if (Named.TryGetValue(name, out vk)) return true;
        if (Modifiers.TryGetValue(name, out vk)) return true;
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name[1..], out int f) && f is >= 1 and <= 24)
        {
            vk = 0x70 + f - 1;
            return true;
        }
        if (name.Length == 1)
        {
            char c = name[0];
            if (char.IsAsciiLetter(c)) { vk = char.ToUpperInvariant(c); return true; }
            if (char.IsAsciiDigit(c)) { vk = c; return true; }
            // Punctuation: look up in the current keyboard layout.
            short scan = Win32.VkKeyScan(c);
            if (scan != -1)
            {
                vk = scan & 0xFF;
                needsShift = (scan & 0x100) != 0;
                return true;
            }
        }
        return false;
    }

    /// <summary>Parses "ctrl+shift+t". Returns null with an error message when invalid.</summary>
    public static KeyCombo? ParseCombo(string text, out string? error)
    {
        error = null;
        var parts = text.Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (text.EndsWith("++", StringComparison.Ordinal)) parts = [.. parts, "plus"]; // "ctrl++"
        if (parts.Length == 0) { error = "Geen toetsen opgegeven."; return null; }

        var mods = new List<int>();
        int? key = null;
        bool needsShift = false;
        foreach (var p in parts)
        {
            if (Modifiers.TryGetValue(p, out int m))
            {
                if (!mods.Contains(m)) mods.Add(m);
                continue;
            }
            if (key is not null) { error = $"Meer dan één gewone toets in '{text}'."; return null; }
            if (!TryParseKey(p, out int vk, out needsShift)) { error = $"Onbekende toets '{p}'."; return null; }
            key = vk;
        }
        if (key is null)
        {
            // Only modifiers, e.g. "win": press the last one as the key.
            key = mods[^1];
            mods.RemoveAt(mods.Count - 1);
        }
        return new KeyCombo(mods, key.Value, needsShift);
    }
}

/// <summary>Synthesises keyboard input with SendInput.</summary>
public static class KeyboardInput
{
    private static readonly int InputSize = Marshal.SizeOf<Win32.INPUT>();

    private static Win32.INPUT Key(int vk, bool up)
    {
        uint flags = up ? Win32.KEYEVENTF_KEYUP : 0;
        if (KeyParser.IsExtended(vk)) flags |= Win32.KEYEVENTF_EXTENDEDKEY;
        return new Win32.INPUT
        {
            type = Win32.INPUT_KEYBOARD,
            U = new Win32.InputUnion
            {
                ki = new Win32.KEYBDINPUT
                {
                    wVk = (ushort)vk,
                    wScan = (ushort)Win32.MapVirtualKey((uint)vk, Win32.MAPVK_VK_TO_VSC),
                    dwFlags = flags,
                    dwExtraInfo = Win32.VoxInputTag,
                },
            },
        };
    }

    private static Win32.INPUT Unicode(char c, bool up) => new()
    {
        type = Win32.INPUT_KEYBOARD,
        U = new Win32.InputUnion
        {
            ki = new Win32.KEYBDINPUT
            {
                wVk = 0,
                wScan = c,
                dwFlags = Win32.KEYEVENTF_UNICODE | (up ? Win32.KEYEVENTF_KEYUP : 0),
                dwExtraInfo = Win32.VoxInputTag,
            },
        },
    };

    private static void Send(List<Win32.INPUT> inputs)
    {
        if (inputs.Count > 0) InputPause.Run(() => SendNow(inputs));
    }

    private static void SendNow(List<Win32.INPUT> inputs)
    {
        uint sent = Win32.SendInput((uint)inputs.Count, inputs.ToArray(), InputSize);
        if (sent != inputs.Count) throw InputRefused(Marshal.GetLastWin32Error());
    }

    /// <summary>Explains why Windows refused SendInput (locked screen, UAC prompt, elevated window).</summary>
    internal static InvalidOperationException InputRefused(int error)
    {
        if (WindowManager.IsInputBlockedByLockScreen())
            return new InvalidOperationException("Het scherm is vergrendeld; Windows accepteert dan geen toetsenbord- of muisinvoer.");
        return new InvalidOperationException(
            "Windows weigerde de invoer (fout " + error + "). Mogelijk is het actieve venster een programma dat als administrator draait, of staat er een UAC-melding open.");
    }

    /// <summary>Waits (up to the timeout) until the user has released Ctrl/Alt/Shift/Win, so they don't mix with our input.</summary>
    public static async Task WaitForModifiersReleasedAsync(TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            bool any = IsDown(KeyParser.VK_CONTROL) || IsDown(KeyParser.VK_MENU) || IsDown(KeyParser.VK_SHIFT)
                       || IsDown(KeyParser.VK_LWIN) || IsDown(0x5C);
            if (!any) return;
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    private static bool IsDown(int vk) => (Win32.GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>Presses a combination (modifiers down, key down/up, modifiers up in reverse order).</summary>
    public static void PressCombo(KeyCombo combo)
    {
        var mods = combo.Modifiers.ToList();
        if (combo.KeyNeedsShift && !mods.Contains(KeyParser.VK_SHIFT)) mods.Add(KeyParser.VK_SHIFT);
        var inputs = new List<Win32.INPUT>();
        foreach (var m in mods) inputs.Add(Key(m, false));
        inputs.Add(Key(combo.Key, false));
        inputs.Add(Key(combo.Key, true));
        for (int i = mods.Count - 1; i >= 0; i--) inputs.Add(Key(mods[i], true));
        Send(inputs);
    }

    /// <summary>Holds a key down (release it with <see cref="KeyUp"/>).</summary>
    public static void KeyDown(int vk)
    {
        Send([Key(vk, up: false)]);
        lock (Held) Held.Add(vk);
    }

    /// <summary>Letting go never waits for the user's answer (<see cref="InputPause"/>).</summary>
    public static void KeyUp(int vk)
    {
        lock (Held) Held.Remove(vk);
        SendNow([Key(vk, up: true)]);
    }

    private static readonly HashSet<int> Held = [];

    /// <summary>Lets go of the keys that <see cref="KeyDown"/> held down. True when there were any.</summary>
    internal static bool ReleaseHeld()
    {
        int[] held;
        lock (Held) held = [.. Held];
        foreach (var vk in held)
            try { KeyUp(vk); } catch (InvalidOperationException) { }
        return held.Length > 0;
    }

    public static void PressKey(int vk, int times = 1)
    {
        var inputs = new List<Win32.INPUT>();
        for (int i = 0; i < times; i++)
        {
            inputs.Add(Key(vk, false));
            inputs.Add(Key(vk, true));
        }
        Send(inputs);
    }

    /// <summary>Types text into the focused control, independent of the keyboard layout.</summary>
    public static async Task TypeTextAsync(string text, CancellationToken ct)
    {
        const int batch = 40;
        var inputs = new List<Win32.INPUT>(batch * 2);
        int count = 0;
        foreach (char c in text)
        {
            ct.ThrowIfCancellationRequested();
            switch (c)
            {
                case '\r':
                    continue;
                case '\n':
                    inputs.Add(Key(KeyParser.VK_RETURN, false));
                    inputs.Add(Key(KeyParser.VK_RETURN, true));
                    break;
                case '\t':
                    inputs.Add(Key(KeyParser.VK_TAB, false));
                    inputs.Add(Key(KeyParser.VK_TAB, true));
                    break;
                default:
                    inputs.Add(Unicode(c, false));
                    inputs.Add(Unicode(c, true));
                    break;
            }
            if (++count % batch == 0)
            {
                Send(inputs);
                inputs.Clear();
                await Task.Delay(8, ct).ConfigureAwait(false); // let the target app keep up
            }
        }
        Send(inputs);
    }
}
