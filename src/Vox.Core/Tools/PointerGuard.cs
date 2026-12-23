using System.Drawing;
using Vox.Automation;
using Vox.Vision;

namespace Vox.Core.Tools;

/// <summary>
/// Keeps mouse actions inside the window the user is working in: a misjudged coordinate must never click or draw in
/// another app. Vox's own overlay is made click-through for the action, so a spot under it still reaches the app.
/// </summary>
internal static class PointerGuard
{
    private const int MaxChecked = 64;

    /// <summary>
    /// Runs <paramref name="action"/> when every point lies on the active app (or <paramref name="allowOtherWindows"/>);
    /// otherwise does nothing and returns why. Null means the action ran.
    /// </summary>
    public static async Task<ToolResult?> RunAsync(IReadOnlyList<IReadOnlyList<Point>> strokes, ScreenFrame frame, bool allowOtherWindows,
        string what, Func<Task> action)
    {
        var all = strokes.SelectMany(s => s).ToList();
        bool overOwn = all.Any(p => WindowManager.IsOwnWindow(WindowManager.WindowAt(p)));
        if (overOwn)
        {
            WindowManager.OwnWindowsClickThrough?.Invoke(true);
            await Task.Delay(40).ConfigureAwait(false);
        }
        try
        {
            if (!allowOtherWindows && Outside(strokes, frame) is { } fail) return fail;
            // Projectmodus with "alleen eigen testvensters": every point must land on the tested program, other_window or not.
            if (ProjectWindowGuard.Active && Sample(strokes).Select(ProjectWindowGuard.PointProblem).FirstOrDefault(m => m is not null) is { } notOwn)
                return ToolResult.Fail(notOwn);
            await action().ConfigureAwait(false);
            return null;
        }
        finally
        {
            if (overOwn)
            {
                await Task.Delay(60).ConfigureAwait(false);
                WindowManager.OwnWindowsClickThrough?.Invoke(false);
            }
        }

        ToolResult? Outside(IReadOnlyList<IReadOnlyList<Point>> list, ScreenFrame f)
        {
            var fg = WindowManager.Foreground();
            if (fg is null || WindowManager.IsOwnWindow(fg.Handle)) return null;
            foreach (var p in Sample(list))
            {
                var at = WindowManager.WindowAt(p);
                if (at == IntPtr.Zero || UiAutomation.SameApp(at, fg.Handle)) continue;
                var other = WindowManager.Describe(at);
                var (x, y) = ToFrame(p, f.Region);
                var area = CaptureArea.WindowBounds(fg.Handle) is { } wb && Rectangle.Intersect(wb, f.Region) is { Width: > 0 } vis
                    ? $" Het actieve venster beslaat op het schermbeeld x {ToFrame(vis.Location, f.Region).X}–{ToFrame(new Point(vis.Right, vis.Bottom), f.Region).X}, y {ToFrame(vis.Location, f.Region).Y}–{ToFrame(new Point(vis.Right, vis.Bottom), f.Region).Y}."
                    : "";
                var name = string.IsNullOrEmpty(fg.Title) ? fg.ProcessName : fg.Title;
                return ToolResult.Fail($"Niets {what}: punt {x},{y} valt buiten het actieve venster '{name}' (daar ligt {(other is null ? "een ander venster" : $"'{other.Title}' van {other.ProcessName}")}).{area} Kies punten binnen dat venster" +
                    (what == "geklikt" ? ", of zet other_window=true als je bewust op een ander venster of de taakbalk wilt klikken." : "; bekijk zo nodig eerst het schermbeeld opnieuw (look_at_screen)."));
            }
            return null;
        }
    }

    /// <summary>
    /// Coordinates on a frame only fit the window that was in front when it was taken. When another window (a dialog,
    /// a popup, another program) has come to the front since, the action is refused so the model looks first.
    /// </summary>
    public static ToolResult? StaleFrame(ScreenFrame frame)
    {
        if (frame.Window == IntPtr.Zero) return null;
        var fg = WindowManager.Foreground();
        if (fg is null || WindowManager.IsOwnWindow(fg.Handle)) return null;
        var now = WindowManager.Root(fg.Handle);
        if (now == frame.Window) return null;
        var title = string.IsNullOrEmpty(fg.Title) ? fg.ProcessName : fg.Title;
        return ToolResult.Fail($"Niets gedaan: sinds het laatste schermbeeld staat er een ander venster vooraan ('{title}'{(WindowManager.IsDialog(now) ? ", een dialoogvenster" : "")}). De coördinaten van het oude beeld kloppen niet meer. Bekijk het nieuwe schermbeeld en handel eerst dat venster af (bijv. sluiten met escape of een knop) voordat je verder gaat.");
    }

    /// <summary>All points of short strokes, evenly spread ones (with the ends) of long ones.</summary>
    internal static IEnumerable<Point> Sample(IReadOnlyList<IReadOnlyList<Point>> strokes)
    {
        int total = strokes.Sum(s => s.Count);
        int step = Math.Max(1, (int)Math.Ceiling(total / (double)MaxChecked));
        foreach (var s in strokes)
            for (int i = 0; i < s.Count; i++)
                if (i % step == 0 || i == s.Count - 1) yield return s[i];
    }

    /// <summary>Screen pixel → 0–1000 on the frame.</summary>
    internal static (int X, int Y) ToFrame(Point p, Rectangle region) =>
        ((int)Math.Round((p.X - region.X) * 1000.0 / region.Width), (int)Math.Round((p.Y - region.Y) * 1000.0 / region.Height));
}
