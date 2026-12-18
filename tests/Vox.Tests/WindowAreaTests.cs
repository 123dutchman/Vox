using System.Drawing;
using Vox.Core.Tools;
using Vox.Vision;

namespace Vox.Tests;

public class WindowAreaTests
{
    private static readonly Rectangle Monitor = new(0, 0, 3440, 1440);

    [Fact]
    public void A_normal_window_is_captured_on_its_own()
    {
        var w = new Rectangle(500, 200, 1600, 1000);
        Assert.Equal(w, CaptureArea.Choose(Monitor, w));
    }

    [Fact]
    public void A_window_partly_off_screen_is_clipped_to_the_monitor()
    {
        Assert.Equal(Rectangle.FromLTRB(2800, 100, 3440, 900), CaptureArea.Choose(Monitor, Rectangle.FromLTRB(2800, 100, 4000, 900)));
    }

    [Theory]
    [InlineData(-8, -8, 3456, 1408)] // maximised: nearly the whole monitor
    [InlineData(100, 100, 300, 200)]  // too small to be useful alone
    public void Otherwise_the_whole_monitor(int x, int y, int w, int h) =>
        Assert.Equal(Monitor, CaptureArea.Choose(Monitor, new Rectangle(x, y, w, h)));

    [Fact]
    public void No_window_means_the_whole_monitor() => Assert.Equal(Monitor, CaptureArea.Choose(Monitor, null));

    [Fact]
    public void Coordinates_map_onto_the_captured_window()
    {
        var region = new Rectangle(500, 200, 1600, 1000);
        Assert.Equal(new Point(500, 200), UiTools.MapPoint(region, 0, 0));
        Assert.Equal(new Point(1300, 700), UiTools.MapPoint(region, 500, 500));
        Assert.Equal((500, 500), PointerGuard.ToFrame(new Point(1300, 700), region));
    }

    [Fact]
    public void Long_strokes_are_sampled_with_their_ends()
    {
        var stroke = Enumerable.Range(0, 1000).Select(i => new Point(i, i)).ToList();
        var sample = PointerGuard.Sample([stroke]).ToList();
        Assert.InRange(sample.Count, 50, 70);
        Assert.Equal(new Point(0, 0), sample[0]);
        Assert.Equal(new Point(999, 999), sample[^1]);
        Assert.Equal(3, PointerGuard.Sample([[new Point(1, 1), new Point(2, 2), new Point(3, 3)]]).Count());
    }
}

public class LaunchTests
{
    [Theory]
    [InlineData("SearchHost", true)]
    [InlineData("StartMenuExperienceHost", true)]
    [InlineData("Photoshop", false)]
    [InlineData("chrome", false)]
    public void The_start_menu_is_not_a_started_program(string process, bool expected) =>
        Assert.Equal(expected, Vox.Automation.WindowManager.IsShellSearch(new Vox.Automation.WindowInfo((IntPtr)1, "Photoshop", process, 1, false)));

    [Fact]
    public void Enter_in_windows_search_waits_for_the_results() =>
        Assert.InRange(Vox.Core.Tools.ComputerTools.SearchSettleMs, 500, 1500);
}
