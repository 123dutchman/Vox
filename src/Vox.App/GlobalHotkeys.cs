using System.Runtime.InteropServices;
using System.Windows.Threading;
using Vox.Core;

namespace Vox.App;

/// <summary>
/// System-wide hotkeys via a low-level keyboard hook. Unlike RegisterHotKey this also reports
/// key release, which push-to-talk needs. Matched keystrokes are swallowed so they do not reach
/// the foreground app; keystrokes injected by software are ignored.
/// </summary>
internal sealed class GlobalHotkeys : IDisposable
{
    private sealed class Binding(HotkeyChord chord, Action down, Action? up)
    {
        public HotkeyChord Chord { get; } = chord;
        public Action Down { get; } = down;
        public Action? Up { get; } = up;
        public bool IsDown { get; set; }
    }

    private readonly List<Binding> _bindings = [];
    private readonly Dispatcher _dispatcher;
    private readonly Native.LowLevelKeyboardProc _proc;
    private IntPtr _hook;

    public GlobalHotkeys(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _proc = HookProc; // keep the delegate alive
    }

    public void Register(HotkeyChord chord, Action down, Action? up = null) => _bindings.Add(new Binding(chord, down, up));

    public void Clear() => _bindings.Clear();

    public void Install()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            throw new InvalidOperationException("Toetsenbordhook kon niet worden geïnstalleerd (fout " + Marshal.GetLastWin32Error() + ").");
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((k.flags & Native.LLKHF_INJECTED) == 0)
            {
                int msg = wParam.ToInt32();
                bool down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
                bool up = msg is Native.WM_KEYUP or Native.WM_SYSKEYUP;

                foreach (var b in _bindings)
                {
                    if (k.vkCode == b.Chord.Key)
                    {
                        if (down)
                        {
                            if (b.IsDown) return 1; // auto-repeat
                            if (ModifiersMatch(b.Chord.Modifiers))
                            {
                                b.IsDown = true;
                                SuppressMenuActivation(b.Chord.Modifiers);
                                _dispatcher.BeginInvoke(b.Down);
                                return 1;
                            }
                        }
                        else if (up && b.IsDown)
                        {
                            b.IsDown = false;
                            if (b.Up is not null) _dispatcher.BeginInvoke(b.Up);
                            return 1;
                        }
                    }
                    else if (up && b.IsDown && b.Up is not null && IsModifier(k.vkCode))
                    {
                        // A modifier was released while holding the chord (push-to-talk): treat as release.
                        b.IsDown = false;
                        _dispatcher.BeginInvoke(b.Up);
                    }
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static bool ModifiersMatch(KeyModifiers wanted)
    {
        var actual = KeyModifiers.None;
        if (Native.IsDown(Native.VK_CONTROL)) actual |= KeyModifiers.Ctrl;
        if (Native.IsDown(Native.VK_MENU)) actual |= KeyModifiers.Alt;
        if (Native.IsDown(Native.VK_SHIFT)) actual |= KeyModifiers.Shift;
        if (Native.IsDown(Native.VK_LWIN) || Native.IsDown(Native.VK_RWIN)) actual |= KeyModifiers.Win;
        return actual == wanted;
    }

    private static bool IsModifier(int vk) => vk is Native.VK_SHIFT or Native.VK_CONTROL or Native.VK_MENU
        or Native.VK_LWIN or Native.VK_RWIN or Native.VK_LSHIFT or Native.VK_RSHIFT
        or Native.VK_LCONTROL or Native.VK_RCONTROL or Native.VK_LMENU or Native.VK_RMENU;

    /// <summary>
    /// Alt or Win pressed and released without another key opens the menu bar / Start menu.
    /// Because we swallow the chord key, inject a harmless unassigned key to prevent that.
    /// </summary>
    private static void SuppressMenuActivation(KeyModifiers mods)
    {
        if (mods.HasFlag(KeyModifiers.Ctrl)) return;
        if (!mods.HasFlag(KeyModifiers.Alt) && !mods.HasFlag(KeyModifiers.Win)) return;
        const byte VK_UNASSIGNED = 0xE8;
        Native.keybd_event(VK_UNASSIGNED, 0, 0, UIntPtr.Zero);
        Native.keybd_event(VK_UNASSIGNED, 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
