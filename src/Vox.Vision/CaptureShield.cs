using System.Drawing;
using System.Runtime.InteropServices;

namespace Vox.Vision;

/// <summary>
/// Windows of Vox the user can put on a screenshot, but that Vox's own captures leave out: they are hidden from
/// capture only while Vox looks. (A window that must never be on a screenshot sets WDA_EXCLUDEFROMCAPTURE itself.)
/// The window stays on the screen all the time; only captures miss it.
/// </summary>
public static class CaptureShield
{
    /// <summary>Hidden this long after a capture: Vox often looks a few times in a row, and every switch costs a frame.</summary>
    internal static readonly TimeSpan Keep = TimeSpan.FromMilliseconds(300);

    private static readonly object Sync = new();
    private static readonly HashSet<IntPtr> Windows = [];
    private static readonly Timer Later = new(_ => Release());
    private static int _captures;
    private static bool _hidden;

    /// <summary>Leaves this top-level window of Vox out of Vox's captures from now on.</summary>
    public static void Add(IntPtr hwnd)
    {
        lock (Sync)
        {
            Windows.Add(hwnd);
            if (_hidden) NativeVision.SetWindowDisplayAffinity(hwnd, NativeVision.WDA_EXCLUDEFROMCAPTURE);
        }
    }

    public static void Remove(IntPtr hwnd) { lock (Sync) Windows.Remove(hwnd); }

    /// <summary>Call before a capture of <paramref name="area"/> (physical pixels), and <see cref="End"/> after it.</summary>
    internal static void Begin(Rectangle area)
    {
        lock (Sync)
        {
            _captures++;
            if (_hidden || !Windows.Any(h => InView(h, area))) return;
            foreach (var h in Windows) NativeVision.SetWindowDisplayAffinity(h, NativeVision.WDA_EXCLUDEFROMCAPTURE);
            _hidden = true;
            NativeVision.DwmFlush(); // the next frame is without them
        }
    }

    internal static void End()
    {
        lock (Sync)
            if (--_captures == 0 && _hidden) Later.Change(Keep, Timeout.InfiniteTimeSpan);
    }

    private static void Release()
    {
        lock (Sync)
        {
            if (_captures > 0 || !_hidden) return; // the capture going on now ends with its own timer
            foreach (var h in Windows) NativeVision.SetWindowDisplayAffinity(h, NativeVision.WDA_NONE);
            _hidden = false;
        }
    }

    private static bool InView(IntPtr h, Rectangle area) =>
        NativeVision.IsWindowVisible(h) && !NativeVision.IsIconic(h)
        && (NativeVision.DwmGetWindowAttribute(h, NativeVision.DWMWA_EXTENDED_FRAME_BOUNDS, out var r, Marshal.SizeOf<NativeVision.RECT>()) != 0
            || Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).IntersectsWith(area));
}
