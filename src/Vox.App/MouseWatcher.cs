using System.Runtime.InteropServices;
using Vox.Core;

namespace Vox.App;

/// <summary>
/// Watches the physical mouse while Vox works on the screen and reports a clear movement of the user (to interrupt Vox),
/// and a click or scroll of the user in another program while Vox then asks whether it must stop.
/// A low-level mouse hook on its own thread, so a busy UI thread never makes the mouse stutter; while Vox is not
/// working the hook returns at once. Input that Vox (or other software) injects is not the user's.
/// </summary>
internal sealed class MouseWatcher : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207, WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E;
    private const int WM_QUIT = 0x0012;
    private const uint LLMHF_INJECTED = 0x01, LLMHF_LOWER_IL_INJECTED = 0x02;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int X, Y;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int ptX, ptY;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    private readonly Func<bool> _armed;
    private readonly Action _takeover;
    private readonly Func<bool> _asking;
    private readonly Action _acted;
    private readonly HookProc _proc;
    private readonly MouseTakeover _detector;
    private readonly Thread _thread;
    private uint _threadId;
    private IntPtr _hook;
    private bool _wasArmed;

    /// <param name="armed">Whether Vox is working on the screen now (called for every mouse event: keep it cheap).</param>
    /// <param name="takeover">Called on a thread-pool thread when the user clearly moves the mouse while armed.</param>
    /// <param name="asking">Whether the question about interrupting is open.</param>
    /// <param name="acted">Called on a thread-pool thread when the user clicks or scrolls outside Vox meanwhile.</param>
    public MouseWatcher(Func<bool> armed, Action takeover, Func<bool> asking, Action acted)
    {
        _asking = asking;
        _acted = acted;
        _armed = armed;
        _takeover = takeover;
        _proc = Proc; // keep the delegate alive
        _detector = new MouseTakeover(GetDpiForSystem() / 96.0);
        using var started = new ManualResetEventSlim();
        _thread = new Thread(() => Run(started)) { IsBackground = true, Name = "Vox mouse watcher" };
        _thread.Start();
        started.Wait(2000);
    }

    private void Run(ManualResetEventSlim started)
    {
        _threadId = GetCurrentThreadId();
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) VoxLog.Write("Muisbewaking kon niet starten (fout " + Marshal.GetLastWin32Error() + ")");
        started.Set();
        if (_hook == IntPtr.Zero) return;
        while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr Proc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam.ToInt32() == WM_MOUSEMOVE)
        {
            try
            {
                bool armed = _armed();
                if (armed != _wasArmed) { _wasArmed = armed; _detector.Reset(); }
                var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                bool physical = (m.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0;
                // The position is followed always (also Vox's own moves), so the next physical step is measured from the right place.
                if (_detector.Feed(m.X, m.Y, Environment.TickCount64, physical && armed))
                    ThreadPool.QueueUserWorkItem(_ => _takeover());
            }
            catch (Exception ex) { VoxLog.Write("Muisbewaking: " + ex.Message); }
        }
        else if (nCode >= 0 && wParam.ToInt32() is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_MOUSEWHEEL or WM_MOUSEHWHEEL && _asking())
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((m.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) == 0)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (!Vox.Automation.WindowManager.IsOwnWindow(Vox.Automation.WindowManager.WindowAt(new System.Drawing.Point(m.X, m.Y)))) _acted();
                });
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
}
