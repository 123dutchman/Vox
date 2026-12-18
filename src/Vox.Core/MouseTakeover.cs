namespace Vox.Core;

/// <summary>
/// Decides whether the user takes the mouse back while Vox is working: a clear movement (a stretch of path in a short
/// time) stops Vox, a small bump of the mouse does not. Only physical movement counts; Vox's own mouse input is
/// injected and is used only to follow where the cursor is.
/// </summary>
public sealed class MouseTakeover
{
    /// <summary>Path length (at 100% scaling) that counts as a deliberate movement.</summary>
    public const double DefaultDistance = 160;
    public const int DefaultWindowMs = 600;
    /// <summary>A bump of the mouse gives one or two events; a real movement many.</summary>
    public const int MinEvents = 4;
    /// <summary>A jump this big between two events is not a movement (a cursor warp, remote desktop).</summary>
    private const double MaxStep = 600;

    private readonly Queue<(long Time, double Distance)> _steps = new();
    private double _sum;
    private (int X, int Y)? _last;

    public double Distance { get; }
    public int WindowMs { get; }

    /// <param name="scale">Display scaling (1.5 at 150%): the distance is in physical pixels.</param>
    public MouseTakeover(double scale = 1, double distance = DefaultDistance, int windowMs = DefaultWindowMs)
    {
        Distance = distance * Math.Max(1, scale);
        WindowMs = windowMs;
    }

    /// <summary>One mouse-move event. True once the physical movement within the time window is a clear one.</summary>
    public bool Feed(int x, int y, long timeMs, bool physical)
    {
        var last = _last;
        _last = (x, y);
        if (!physical || last is not { } p) return false;
        double d = Math.Sqrt((double)(x - p.X) * (x - p.X) + (double)(y - p.Y) * (y - p.Y));
        if (d == 0 || d > MaxStep) return false;

        _steps.Enqueue((timeMs, d));
        _sum += d;
        while (_steps.Count > 0 && timeMs - _steps.Peek().Time > WindowMs) _sum -= _steps.Dequeue().Distance;
        if (_sum < Distance || _steps.Count < MinEvents) return false;
        Reset();
        return true;
    }

    /// <summary>Forgets the movement so far (Vox started or stopped working).</summary>
    public void Reset()
    {
        _steps.Clear();
        _sum = 0;
    }
}
