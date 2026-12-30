using System.Drawing;
using System.Runtime.InteropServices;

namespace Vox.Automation;

public enum MouseButton { Left, Right, Middle }

/// <summary>Mouse input via SendInput, in physical screen pixels (the app is per-monitor DPI aware).</summary>
public static class MouseInput
{
    private const uint INPUT_MOUSE = 0;
    private const uint MOVE = 0x0001, LEFTDOWN = 0x0002, LEFTUP = 0x0004, RIGHTDOWN = 0x0008, RIGHTUP = 0x0010,
        MIDDLEDOWN = 0x0020, MIDDLEUP = 0x0040, WHEEL = 0x0800, HWHEEL = 0x1000, VIRTUALDESK = 0x4000, ABSOLUTE = 0x8000;
    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    public static Point Position => GetCursorPos(out var p) ? new Point(p.X, p.Y) : Point.Empty;

    public static Rectangle VirtualScreen => new(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));

    public static void MoveTo(Point p) => Send(Move(p));

    /// <summary>
    /// An empty mouse input (no movement, no button). Windows only lets the process that received the last input bring a
    /// window to the front; this makes that Vox, without any effect on the screen.
    /// </summary>
    public static void Nudge()
    {
        var input = new Win32.INPUT { type = INPUT_MOUSE };
        input.U.mi = new Win32.MOUSEINPUT { dwFlags = 0, dwExtraInfo = Win32.VoxInputTag };
        try { SendNow(input); } catch { }
    }

    /// <summary>
    /// The pointer glides visibly to where Vox clicks, so the user sees where that is (a jump is too fast to follow).
    /// Off: the pointer jumps, as before.
    /// </summary>
    public static bool ShowMovement { get; set; } = true;

    /// <summary>
    /// Moves the pointer to <paramref name="to"/> in a short, smooth glide: 120–300 ms depending on the distance, slowing
    /// down at the end. Without <see cref="ShowMovement"/> (or over a few pixels) it does nothing; the caller moves on.
    /// </summary>
    public static async Task GlideAsync(Point to, CancellationToken ct = default)
    {
        if (!ShowMovement) return;
        var from = Position;
        double dx = to.X - from.X, dy = to.Y - from.Y, distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance < 12) return;
        var (ms, steps) = GlidePlan(distance);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = (double)i / steps, eased = 1 - Math.Pow(1 - t, 3); // ease-out
            Send(Move(new Point((int)Math.Round(from.X + dx * eased), (int)Math.Round(from.Y + dy * eased))));
            var wait = ms * t - sw.Elapsed.TotalMilliseconds;
            if (wait > 1) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Duration and number of moves of a glide over this distance (pixels).</summary>
    internal static (int Ms, int Steps) GlidePlan(double distance)
    {
        int ms = (int)Math.Clamp(110 + distance * 0.12, 120, 300);
        return (ms, Math.Max(6, ms / 15));
    }

    public static async Task ClickAsync(Point p, MouseButton button = MouseButton.Left, int clicks = 1, CancellationToken ct = default)
    {
        await GlideAsync(p, ct).ConfigureAwait(false);
        Send(Move(p));
        await Task.Delay(30, ct).ConfigureAwait(false); // let hover state settle (menus, web pages)
        var (down, up) = button switch
        {
            MouseButton.Right => (RIGHTDOWN, RIGHTUP),
            MouseButton.Middle => (MIDDLEDOWN, MIDDLEUP),
            _ => (LEFTDOWN, LEFTUP),
        };
        for (int i = 0; i < clicks; i++)
        {
            // With the place again: the user's hand may have moved the pointer since (see InputPause).
            Send(Move(p), Button(down), Button(up));
            if (i < clicks - 1) await Task.Delay(Math.Min(60, (int)GetDoubleClickTime() / 4), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Presses the button at the first point, moves through the path and releases at the last one (drawing, drag-and-drop,
    /// selecting). Moves are interpolated every few pixels and paced, because Windows coalesces mouse moves that arrive
    /// faster than the app reads them and the app would then draw straight lines between the few positions it saw.
    /// The button is always released, also on cancellation.
    /// </summary>
    public static Task DragAsync(IReadOnlyList<Point> path, MouseButton button = MouseButton.Left, CancellationToken ct = default,
        int holdMs = 80, DrawPace? pace = null) => Task.Run(() =>
    {
        if (path.Count == 0) return;
        var (down, up) = button switch
        {
            MouseButton.Right => (RIGHTDOWN, RIGHTUP),
            MouseButton.Middle => (MIDDLEDOWN, MIDDLEUP),
            _ => (LEFTDOWN, LEFTUP),
        };
        var steps = Interpolate(path, StepPx, out var vertexAt);
        double perMove = pace is { } p ? StepPx / p.PxPerMs : steps.Count > MaxMoves ? 0.4 : MovePaceMs; // keep long drags under ~1.5 s
        if (pace is { } q && steps.Count * perMove > q.MaxMs) perMove = q.MaxMs / (double)steps.Count;
        var corners = pace is { CornerDwellMs: > 0 } ? Corners(path, vertexAt, CornerAngle) : [];
        try { GlideAsync(path[0], ct).GetAwaiter().GetResult(); } catch (OperationCanceledException) { return; }
        Send(Move(path[0]));
        Thread.Sleep(40);
        bool broken = false;
        Send(Move(path[0]), Button(down));
        try
        {
            Thread.Sleep(holdMs); // drag-and-drop needs a short hold before moving
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double due = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (InputPause.Active) { broken = true; break; }
                Send(Move(steps[i]));
                due += perMove;
                // Stand still on a corner: drawing apps that smooth the stroke (Photoshop) would otherwise round it off.
                if (corners.Contains(i)) due += pace!.Value.CornerDwellMs;
                while (sw.Elapsed.TotalMilliseconds < due) Thread.SpinWait(200);
            }
            if (!broken) Thread.Sleep(pace?.EndHoldMs ?? 30); // let smoothing catch up with the last point before releasing
        }
        finally { SendNow(Button(up)); }
        if (broken) throw InputPause.BrokenDrag();
    }, CancellationToken.None);

    /// <summary>How fast a drawing stroke moves: slow enough for apps that smooth strokes, with a pause on each corner.</summary>
    public readonly record struct DrawPace(double PxPerMs, int CornerDwellMs, int EndHoldMs, int MaxMs)
    {
        /// <summary>For drawing: ~1000 px/s, 70 ms on every corner, at most 6 s per stroke.</summary>
        public static readonly DrawPace Drawing = new(1.0, 70, 120, 6000);
    }

    /// <summary>A direction change of more than this many degrees counts as a corner.</summary>
    internal const double CornerAngle = 25;

    /// <summary>Indices in the interpolated steps where the path turns sharply (incl. the turn back at a closed shape's start).</summary>
    internal static HashSet<int> Corners(IReadOnlyList<Point> path, IReadOnlyList<int> vertexAt, double minDegrees)
    {
        var result = new HashSet<int>();
        for (int v = 1; v < path.Count - 1; v++)
        {
            var (a, b, c) = (path[v - 1], path[v], path[v + 1]);
            double a1 = Math.Atan2(b.Y - a.Y, b.X - a.X), a2 = Math.Atan2(c.Y - b.Y, c.X - b.X);
            double turn = Math.Abs(Math.IEEERemainder(a2 - a1, 2 * Math.PI)) * 180 / Math.PI;
            if (turn > minDegrees && (b != a) && (c != b)) result.Add(vertexAt[v]);
        }
        return result;
    }

    internal const int StepPx = 4, MaxMoves = 1500;
    internal const double MovePaceMs = 1.5;

    /// <summary>The path with extra points so that no two consecutive points are more than <paramref name="stepPx"/> apart.</summary>
    internal static List<Point> Interpolate(IReadOnlyList<Point> path, int stepPx) => Interpolate(path, stepPx, out _);

    /// <param name="vertexAt">For each point of <paramref name="path"/>, the index of the step that lands on it (-1 for the first).</param>
    internal static List<Point> Interpolate(IReadOnlyList<Point> path, int stepPx, out List<int> vertexAt)
    {
        var result = new List<Point>();
        vertexAt = [-1];
        for (int i = 1; i < path.Count; i++)
        {
            var (a, b) = (path[i - 1], path[i]);
            double dist = Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
            int n = Math.Max(1, (int)Math.Ceiling(dist / stepPx));
            for (int k = 1; k <= n; k++)
                result.Add(new Point((int)Math.Round(a.X + (b.X - a.X) * (double)k / n), (int)Math.Round(a.Y + (b.Y - a.Y) * (double)k / n)));
            vertexAt.Add(result.Count - 1);
        }
        return result;
    }

    /// <summary>Presses or releases a button where the cursor is (for agents that drag step by step).</summary>
    public static void Press(MouseButton button, bool down)
    {
        uint flag = (button, down) switch
        {
            (MouseButton.Right, true) => RIGHTDOWN, (MouseButton.Right, false) => RIGHTUP,
            (MouseButton.Middle, true) => MIDDLEDOWN, (MouseButton.Middle, false) => MIDDLEUP,
            (_, true) => LEFTDOWN, _ => LEFTUP,
        };
        lock (Held) if (down) Held.Add(button); else Held.Remove(button);
        if (down) Send(Button(flag)); else SendNow(Button(flag)); // letting go never waits
    }

    private static readonly HashSet<MouseButton> Held = [];

    /// <summary>Lets go of a button that <see cref="Press"/> held down. True when there was one.</summary>
    internal static bool ReleaseHeld()
    {
        MouseButton[] held;
        lock (Held) held = [.. Held];
        foreach (var button in held)
            try { Press(button, down: false); } catch (InvalidOperationException) { }
        return held.Length > 0;
    }

    /// <summary>Scrolls at <paramref name="p"/>; positive notches = up / right.</summary>
    public static void Scroll(Point p, int notches, bool horizontal = false)
    {
        var input = new Win32.INPUT { type = INPUT_MOUSE };
        input.U.mi = new Win32.MOUSEINPUT
        {
            mouseData = unchecked((uint)(notches * 120)),
            dwFlags = horizontal ? HWHEEL : WHEEL,
            dwExtraInfo = Win32.VoxInputTag,
        };
        Send(Move(p), input);
    }

    private static Win32.INPUT Move(Point p)
    {
        var vs = VirtualScreen;
        var input = new Win32.INPUT { type = INPUT_MOUSE };
        input.U.mi = new Win32.MOUSEINPUT
        {
            dx = (int)Math.Round((p.X - vs.X) * 65535.0 / Math.Max(1, vs.Width - 1)),
            dy = (int)Math.Round((p.Y - vs.Y) * 65535.0 / Math.Max(1, vs.Height - 1)),
            dwFlags = MOVE | ABSOLUTE | VIRTUALDESK,
            dwExtraInfo = Win32.VoxInputTag,
        };
        return input;
    }

    private static Win32.INPUT Button(uint flag)
    {
        var input = new Win32.INPUT { type = INPUT_MOUSE };
        input.U.mi = new Win32.MOUSEINPUT { dwFlags = flag, dwExtraInfo = Win32.VoxInputTag };
        return input;
    }

    private static void Send(params Win32.INPUT[] inputs) => InputPause.Run(() => SendNow(inputs));

    private static void SendNow(params Win32.INPUT[] inputs)
    {
        uint sent = Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32.INPUT>());
        if (sent != inputs.Length) throw KeyboardInput.InputRefused(Marshal.GetLastWin32Error());
    }
}
