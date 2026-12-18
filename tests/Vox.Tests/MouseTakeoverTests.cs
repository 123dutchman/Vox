using Vox.Core;

namespace Vox.Tests;

public class MouseTakeoverTests
{
    /// <summary>Moves in steps of (dx,dy) every 8 ms (a 125 Hz mouse); true when a step triggers.</summary>
    private static bool Move(MouseTakeover m, ref (int X, int Y) at, ref long t, int steps, int dx, int dy, bool physical = true)
    {
        bool hit = false;
        for (int i = 0; i < steps; i++)
        {
            at = (at.X + dx, at.Y + dy);
            t += 8;
            hit |= m.Feed(at.X, at.Y, t, physical);
        }
        return hit;
    }

    [Fact]
    public void A_small_bump_does_not_stop()
    {
        var m = new MouseTakeover();
        var at = (500, 500); long t = 0;
        m.Feed(at.Item1, at.Item2, t, true);
        Assert.False(Move(m, ref at, ref t, 3, 6, 2));      // a tap: ~20 px
        Assert.False(Move(m, ref at, ref t, 8, 4, 0));      // a small slide: ~32 px
    }

    [Fact]
    public void A_clear_movement_stops()
    {
        var m = new MouseTakeover();
        var at = (500, 500); long t = 0;
        m.Feed(at.Item1, at.Item2, t, true);
        Assert.True(Move(m, ref at, ref t, 20, 12, 4));     // ~250 px in 160 ms
    }

    [Fact]
    public void Shaking_the_mouse_also_counts()
    {
        var m = new MouseTakeover();
        var at = (500, 500); long t = 0;
        m.Feed(at.Item1, at.Item2, t, true);
        bool hit = false;
        for (int i = 0; i < 4 && !hit; i++) hit = Move(m, ref at, ref t, 5, i % 2 == 0 ? 12 : -12, 0);
        Assert.True(hit);
    }

    [Fact]
    public void Vox_own_moves_and_its_jumps_do_not_count()
    {
        var m = new MouseTakeover();
        var at = (100, 100); long t = 0;
        Assert.False(Move(m, ref at, ref t, 60, 15, 10, physical: false)); // Vox drags across the screen
        at = (1800, 900);
        Assert.False(m.Feed(at.Item1, at.Item2, t += 8, false));          // Vox clicks far away
        Assert.False(m.Feed(at.Item1 + 3, at.Item2 + 1, t += 8, true));   // the user bumps the mouse there: measured from Vox's spot
        Assert.False(Move(m, ref at, ref t, 2, 3, 0));
    }

    [Fact]
    public void Slow_drift_spread_over_seconds_does_not_stop()
    {
        var m = new MouseTakeover();
        var at = (500, 500); long t = 0;
        m.Feed(at.Item1, at.Item2, t, true);
        bool hit = false;
        for (int i = 0; i < 40; i++) { hit |= Move(m, ref at, ref t, 2, 3, 0); t += 400; } // 240 px over 16 s
        Assert.False(hit);
    }

    [Fact]
    public void The_distance_grows_with_display_scaling()
    {
        var m = new MouseTakeover(scale: 2);
        var at = (500, 500); long t = 0;
        m.Feed(at.Item1, at.Item2, t, true);
        Assert.False(Move(m, ref at, ref t, 18, 10, 0)); // 180 px: clear at 100%, small at 200%
    }
}
