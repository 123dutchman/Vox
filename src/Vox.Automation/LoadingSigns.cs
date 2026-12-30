using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace Vox.Automation;

/// <summary>
/// Signs that a window is still loading although nothing moves on the screen: the busy pointer, a program that does
/// not respond, and in Edge and Chrome the reload button, which is a stop button until the page is there. Only a hint:
/// some pages keep loading for ever, so callers always have a maximum.
/// </summary>
public static class LoadingSigns
{
    public static bool Busy(IntPtr hwnd) => IsHungAppWindow(hwnd) || BusyPointer() || PageLoading(hwnd);

    private static bool BusyPointer()
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        return GetCursorInfo(ref info) && info.hCursor != IntPtr.Zero && (info.hCursor == Wait || info.hCursor == AppStarting);
    }

    private static readonly IntPtr Wait = LoadCursor(IntPtr.Zero, 32514), AppStarting = LoadCursor(IntPtr.Zero, 32650);

    // ------------------------------------------------------------------ Edge, Chrome and other Chromium browsers

    private const int FullDescription = 30159, MaxDepth = 14;
    private static readonly TimeSpan SearchAgain = TimeSpan.FromSeconds(20);

    private static readonly object Sync = new();
    private static CUIAutomation8? _uia;
    private static IntPtr _window;
    private static IUIAutomationElement? _button;
    private static DateTime _searched;
    private static bool _searching;

    /// <summary>False as well when unknown. Never slow: the button is looked up in the background, once per window.</summary>
    private static bool PageLoading(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        hwnd = WindowManager.Root(hwnd);
        IUIAutomationElement? button;
        lock (Sync)
        {
            if (hwnd != _window) (_window, _button, _searched) = (hwnd, null, default);
            button = _button;
            if (button is null)
            {
                if (_searching || DateTime.UtcNow - _searched < SearchAgain) return false;
                (_searching, _searched) = (true, DateTime.UtcNow);
                _ = Task.Run(() => Search(hwnd));
                return false;
            }
        }
        try { return IsStop(button.GetCurrentPropertyValue(FullDescription) as string); }
        catch
        {
            lock (Sync) if (_button == button) (_button, _searched) = (null, default); // the toolbar was rebuilt or the window is gone
            return false;
        }
    }

    /// <summary>"Stop (Esc)", "Stop loading this page", "Laden van deze pagina stoppen"; otherwise it says reload.</summary>
    internal static bool IsStop(string? description) => description?.Contains("stop", StringComparison.OrdinalIgnoreCase) == true;

    private static void Search(IntPtr hwnd)
    {
        IUIAutomationElement? found = null;
        try
        {
            if (WindowManager.Describe(hwnd) is { } w && Browsers.FromProcess(w.ProcessName) is not null)
            {
                if (_uia is null) { var uia = new CUIAutomation8(); uia.ConnectionTimeout = 1000; uia.TransactionTimeout = 1000; _uia = uia; }
                found = Find(_uia.ElementFromHandle(hwnd), _uia.CreateTrueCondition(), 0);
            }
        }
        catch { /* window closed or not readable: no hint */ }
        lock (Sync)
        {
            _searching = false;
            if (_window == hwnd) _button = found;
        }
    }

    /// <summary>Walks the browser's own bars and skips the page, which can hold thousands of elements.</summary>
    private static IUIAutomationElement? Find(IUIAutomationElement parent, IUIAutomationCondition any, int depth)
    {
        if (depth > MaxDepth) return null;
        var children = parent.FindAll(TreeScope.TreeScope_Children, any);
        for (int i = 0; i < children.Length; i++)
        {
            var child = children.GetElement(i);
            int type = child.CurrentControlType;
            if (type == UiAutomation.Document) continue;
            if (type == UiAutomation.Button && child.CurrentClassName == "ReloadButton") return child;
            if (Find(child, any, depth + 1) is { } deeper) return deeper;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public int x, y; }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr instance, int name);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
}
