using Vox.Automation;
using Vox.Core.Tools;
using Vox.Vision;

namespace Vox.Tests;

public class ScreenWatchTests
{
    [Theory]
    // elapsed, since step, calm, loading, max
    [InlineData(500, 500, null, false, 10000, null)]        // nothing changed yet: keep looking
    [InlineData(1800, 2000, null, false, 10000, ScreenSettle.Outcome.NothingChanged)] // 2 s since the click, not since the wait
    [InlineData(100, 9000, null, false, 10000, null)]       // the model thought for a long time: still look for a moment
    [InlineData(1000, 1200, null, false, 1000, ScreenSettle.Outcome.NothingChanged)]  // a short maximum is respected
    [InlineData(0, 900, 800L, false, 10000, ScreenSettle.Outcome.Calm)]     // changed and calm before the wait began
    [InlineData(100, 700, 400L, false, 10000, null)]        // changed 400 ms ago: not calm yet
    [InlineData(10000, 10000, 100L, false, 10000, ScreenSettle.Outcome.KeptChanging)] // still changing at the maximum
    [InlineData(600, 1200, 900L, true, 10000, null)]        // calm, but the page is still loading
    [InlineData(2500, 2800, null, true, 10000, null)]
    [InlineData(3000, 3600, 3100L, true, 10000, ScreenSettle.Outcome.Calm)] // a page that never finishes does not hold Vox
    [InlineData(3000, 3600, null, true, 10000, ScreenSettle.Outcome.NothingChanged)]
    public void Waiting_stops_as_soon_as_the_screen_is_ready(long elapsed, long sinceStep, long? calm, bool loading, int max, ScreenSettle.Outcome? expected) =>
        Assert.Equal(expected, ScreenSettle.Decide(elapsed, sinceStep, calm, loading, max));

    [Theory]
    [InlineData(100, 100L, false, false)]   // the minimum
    [InlineData(250, null, false, true)]    // nothing changed: as fast as before
    [InlineData(250, 100L, false, false)]   // still appearing
    [InlineData(300, 200L, false, true)]
    [InlineData(600, null, true, false)]    // the click started something
    [InlineData(600, 300L, true, false)]
    [InlineData(1500, 0L, true, true)]      // never longer
    public void The_picture_after_a_step_waits_for_a_loading_page(long elapsed, long? calm, bool loading, bool done) =>
        Assert.Equal(done, ScreenSettle.StepDone(elapsed, calm, loading, 250, ScreenSettle.StepMaxMs));

    [Theory]
    [InlineData("Stop (Esc)", true)]
    [InlineData("Stop loading this page", true)]
    [InlineData("Laden van deze pagina stoppen", true)]
    [InlineData("Refresh (Ctrl+R)", false)]
    [InlineData("Deze pagina opnieuw laden", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_reload_button_says_whether_a_page_is_loading(string? text, bool loading) =>
        Assert.Equal(loading, LoadingSigns.IsStop(text));

    /// <summary>A pretended screen: which page it shows and whether it is loading, by the time since the click.</summary>
    private sealed class Screen
    {
        private static readonly FrameFingerprint[] Pages = [.. Enumerable.Range(0, 200).Select(i => Page((byte)(i * 67 % 256)))];
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        public Func<long, int> Shows = _ => 0;
        public Func<long, bool> Loads = _ => false;
        public long Now => _clock.ElapsedMilliseconds;
        public ScreenWatch Watch { get; }
        public Screen() => Watch = new ScreenWatch(() => Pages[Shows(Now)], () => Now, () => Loads(Now));

        private static FrameFingerprint Page(byte light)
        {
            var pixels = new byte[96 * 60 * 4];
            Array.Fill(pixels, light);
            return FrameFingerprint.From(pixels, 96, 60);
        }
    }

    [Fact]
    public async Task A_page_that_was_there_before_the_wait_costs_no_two_seconds()
    {
        var s = new Screen { Shows = t => t < 100 ? 0 : 1 };
        s.Watch.Step();
        await s.Watch.SettleAsync(250, default);
        Assert.InRange(s.Now, 250, 700);
        var r = await s.Watch.WaitAsync(5, default);
        Assert.Equal(ScreenSettle.Outcome.Calm, r.Outcome);
        Assert.InRange(s.Now, 750, 1400); // was: 2 s more after the picture
    }

    [Fact]
    public async Task The_picture_shows_the_new_page_and_not_the_old_one()
    {
        var s = new Screen { Shows = t => t < 900 ? 0 : 1, Loads = t => t < 900 };
        s.Watch.Step();
        await s.Watch.SettleAsync(250, default);
        Assert.InRange(s.Now, 900, 1500);
    }

    [Fact]
    public async Task Waiting_again_watches_anew()
    {
        var s = new Screen { Shows = t => t < 100 ? 0 : 1 };
        s.Watch.Step();
        await s.Watch.WaitAsync(5, default);
        long at = s.Now;
        var r = await s.Watch.WaitAsync(5, default); // the model waits for something slow: no quick answer time after time
        Assert.Equal(ScreenSettle.Outcome.NothingChanged, r.Outcome);
        Assert.InRange(s.Now - at, 1950, 2600);
    }

    [Fact]
    public async Task A_video_does_not_keep_every_step_waiting()
    {
        var s = new Screen { Shows = t => (int)(t / 60 % 200) };
        for (int i = 0; i < 2; i++) { s.Watch.Step(); await s.Watch.SettleAsync(120, default); }
        s.Watch.Step();
        long at = s.Now;
        await s.Watch.SettleAsync(120, default);
        Assert.InRange(s.Now - at, 450, 900);
        Assert.Equal(ScreenSettle.Outcome.KeptChanging, (await s.Watch.WaitAsync(1, default)).Outcome);
    }
}
