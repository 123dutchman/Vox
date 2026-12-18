using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Vox.Automation;

public sealed record WindowInfo(IntPtr Handle, string Title, string ProcessName, int ProcessId, bool IsMinimized)
{
    public override string ToString() => $"{Title} ({ProcessName})";
}

/// <summary>Top-level window enumeration and focusing.</summary>
public static class WindowManager
{
    private static readonly int OwnProcessId = Environment.ProcessId;

    /// <summary>Visible, user-facing top-level windows in Z-order (most recently active first).</summary>
    public static List<WindowInfo> ListWindows(bool includeOwn = false)
    {
        var result = new List<WindowInfo>();
        Win32.EnumWindows((h, _) =>
        {
            if (IsUserWindow(h))
            {
                var info = Describe(h);
                if (info is not null && (includeOwn || info.ProcessId != OwnProcessId)) result.Add(info);
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public static HashSet<IntPtr> SnapshotHandles()
    {
        var set = new HashSet<IntPtr>();
        Win32.EnumWindows((h, _) => { if (IsUserWindow(h)) set.Add(h); return true; }, IntPtr.Zero);
        return set;
    }

    private static bool IsUserWindow(IntPtr h)
    {
        if (!Win32.IsWindowVisible(h)) return false;
        if (Win32.GetWindow(h, Win32.GW_OWNER) != IntPtr.Zero) return false;
        if (Win32.GetWindowTextLength(h) == 0) return false;
        long ex = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE).ToInt64();
        if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return false;
        if (Win32.DwmGetWindowAttribute(h, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var cls = ClassName(h);
        return cls is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    public static WindowInfo? Describe(IntPtr h)
    {
        if (h == IntPtr.Zero || !Win32.IsWindow(h)) return null;
        int len = Win32.GetWindowTextLength(h);
        var sb = new StringBuilder(len + 1);
        Win32.GetWindowText(h, sb, sb.Capacity);
        Win32.GetWindowThreadProcessId(h, out uint pid);
        string proc = "";
        try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { /* exited or protected */ }
        return new WindowInfo(h, sb.ToString(), proc, (int)pid, Win32.IsIconic(h));
    }

    private static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(256);
        Win32.GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static WindowInfo? Foreground() => Describe(Win32.GetForegroundWindow());

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    private struct RECT { public int Left, Top, Right, Bottom; }

    public static System.Drawing.Rectangle Bounds(IntPtr hwnd) =>
        GetWindowRect(hwnd, out var r) ? System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : System.Drawing.Rectangle.Empty;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetAncestor")]
    private static extern IntPtr GetAncestorRoot(IntPtr hwnd, uint flags);
    private struct POINT { public int X, Y; }

    /// <summary>The top-level window under a screen point.</summary>
    /// <summary>The top-level window a window belongs to.</summary>
    public static IntPtr Root(IntPtr h) => h == IntPtr.Zero ? h : GetAncestorRoot(h, 2 /* GA_ROOT */);

    /// <summary>The Start menu / Windows search: its text (what was typed, search results) is not a program that has opened.</summary>
    public static bool IsShellSearch(WindowInfo? w) =>
        w is not null && w.ProcessName is "SearchHost" or "StartMenuExperienceHost" or "SearchApp" or "ShellExperienceHost";

    /// <summary>The taskbar or desktop.</summary>
    public static bool IsShell(IntPtr h)
    {
        var cls = new StringBuilder(32);
        Win32.GetClassName(GetAncestorRoot(h, 2), cls, cls.Capacity);
        return cls.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW";
    }

    /// <summary>A start-up (splash) screen: no title bar and not resizable, like Photoshop or Word while loading.</summary>
    public static bool IsSplash(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        long style = Win32.GetWindowLongPtr(h, Win32.GWL_STYLE).ToInt64();
        const long WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000, WS_MAXIMIZE = 0x01000000;
        return (style & WS_CAPTION) != WS_CAPTION && (style & WS_THICKFRAME) == 0 && (style & WS_MAXIMIZE) == 0;
    }

    /// <summary>A dialog or popup window that belongs to another window (Save as, Fill, a message box).</summary>
    public static bool IsDialog(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        if (Win32.GetWindow(h, Win32.GW_OWNER) != IntPtr.Zero) return true;
        var cls = new StringBuilder(32);
        Win32.GetClassName(h, cls, cls.Capacity);
        return cls.ToString() == "#32770";
    }

    public static IntPtr WindowAt(System.Drawing.Point p)
    {
        var h = WindowFromPoint(new POINT { X = p.X, Y = p.Y });
        return h == IntPtr.Zero ? h : GetAncestorRoot(h, 2 /* GA_ROOT */);
    }

    /// <summary>Set by the app: makes Vox's own windows transparent for mouse clicks (true) or normal again (false).</summary>
    public static Action<bool>? OwnWindowsClickThrough { get; set; }

    /// <summary>True while the lock screen (or another secure surface) has the foreground.</summary>
    public static bool IsInputBlockedByLockScreen()
    {
        var fg = Describe(Win32.GetForegroundWindow());
        return fg?.ProcessName is "LockApp" or "LogonUI" or "consent";
    }

    public static bool IsOwnWindow(IntPtr h)
    {
        Win32.GetWindowThreadProcessId(h, out uint pid);
        return pid == OwnProcessId;
    }

    /// <summary>Restores (if minimised) and activates a window, working around the foreground lock.</summary>
    public static bool Activate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd)) return false;
        if (Win32.IsIconic(hwnd)) Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
        if (TryForeground(hwnd)) return true;

        // Windows' foreground lock: only the process that received the last input may change the foreground window.
        // An empty mouse input makes that Vox (measured: without it, an open Edge window stayed behind the others).
        MouseInput.Nudge();
        if (TryForeground(hwnd)) return true;

        var fg = Win32.GetForegroundWindow();
        uint fgThread = Win32.GetWindowThreadProcessId(fg, out _);
        uint me = Win32.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && Win32.AttachThreadInput(me, fgThread, true);
        try
        {
            Win32.BringWindowToTop(hwnd);
            Win32.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) Win32.AttachThreadInput(me, fgThread, false);
        }
        if (IsFront(hwnd)) return true;

        // At least on top of the other windows, then activate it the way the taskbar does: minimise and restore.
        const uint flags = Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_SHOWWINDOW;
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, flags);
        Win32.SetWindowPos(hwnd, Win32.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        if (TryForeground(hwnd)) return true;
        Win32.ShowWindow(hwnd, Win32.SW_MINIMIZE);
        Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
        return TryForeground(hwnd);
    }

    /// <summary>The window (or a dialog of it) is the foreground window.</summary>
    private static bool IsFront(IntPtr hwnd)
    {
        var fg = Win32.GetForegroundWindow();
        return fg == hwnd || (fg != IntPtr.Zero && Root(fg) == Root(hwnd));
    }

    private static bool TryForeground(IntPtr hwnd)
    {
        Win32.SetForegroundWindow(hwnd);
        for (int i = 0; i < 4; i++)
        {
            if (IsFront(hwnd)) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    /// <summary>Finds the best window for a query (title or process name, case/accent-insensitive).</summary>
    public static WindowInfo? Find(string query)
    {
        var q = Normalize(query);
        if (q.Length == 0) return null;
        WindowInfo? best = null;
        int bestScore = 0;
        foreach (var w in ListWindows())
        {
            int score = Score(q, Normalize(w.Title), Normalize(w.ProcessName));
            if (score > bestScore) { best = w; bestScore = score; } // Z-order breaks ties: earlier = more recent
        }
        return best;
    }

    /// <summary>An open window that clearly is the program or document with this name (process name, or a title that starts with it or ends in " - name"), or null.</summary>
    public static WindowInfo? FindOpen(string query)
    {
        var q = Normalize(query);
        if (q.Length < 3) return null;
        return ListWindows().FirstOrDefault(w => IsProgram(q, Normalize(w.Title), Normalize(w.ProcessName)) && !IsShellSearch(w) && !IsShell(w.Handle));
    }

    /// <summary>
    /// Whether a window is the program with this name: its process, or the program name at the end of the title
    /// ("… - Word", "… - Microsoft Edge"). Not a title that merely starts with it: "Photoshop tips - Google Chrome" is Chrome.
    /// </summary>
    internal static bool IsProgram(string q, string title, string process) =>
        process == q || process.StartsWith(q, StringComparison.Ordinal) || title == q
        || (title.Contains(" - ", StringComparison.Ordinal) && title.EndsWith(" " + q, StringComparison.Ordinal));

    internal static int Score(string q, string title, string process)
    {
        if (process == q) return 100;
        if (title == q) return 95;
        if (title.StartsWith(q, StringComparison.Ordinal) || title.EndsWith(" - " + q, StringComparison.Ordinal)) return 85;
        // "… - Microsoft Edge" for "Edge", "… - Visual Studio Code" for "Code": the program name at the end of the title.
        if (title.EndsWith(" " + q, StringComparison.Ordinal) && title.Contains(" - ", StringComparison.Ordinal)) return 82;
        if (process.StartsWith(q, StringComparison.Ordinal)) return 80;
        if (title.Contains(q, StringComparison.Ordinal)) return 70;
        if (process.Contains(q, StringComparison.Ordinal)) return 60;
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words.All(wd => title.Contains(wd, StringComparison.Ordinal))) return 50;
        return 0;
    }

    public static string Normalize(string s)
    {
        var d = s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) && c is not ('\'' or '’' or '‘'))
                sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>True when the focused control of the foreground window is a classic password box.</summary>
    public static bool FocusIsPasswordField()
    {
        var fg = Win32.GetForegroundWindow();
        uint thread = Win32.GetWindowThreadProcessId(fg, out _);
        var gti = new Win32.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.GUITHREADINFO>() };
        if (!Win32.GetGUIThreadInfo(thread, ref gti) || gti.hwndFocus == IntPtr.Zero) return false;
        if (!ClassName(gti.hwndFocus).Contains("Edit", StringComparison.OrdinalIgnoreCase)) return false;
        long style = Win32.GetWindowLongPtr(gti.hwndFocus, Win32.GWL_STYLE).ToInt64();
        return (style & Win32.ES_PASSWORD) != 0;
    }
}
