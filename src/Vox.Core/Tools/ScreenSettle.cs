using System.Diagnostics;
using Vox.Automation;
using Vox.Vision;

namespace Vox.Core.Tools;

/// <summary>
/// "Wait" that stops as soon as the screen is calm: models tend to ask for fixed pauses (3, 5, 10 s) that are mostly
/// spent looking at a screen that is already done. Compares small captures of the active window several times a
/// second.
/// </summary>
public static class ScreenSettle
{
    /// <summary>Changed, then unchanged this long: done.</summary>
    public const int CalmAfterChangeMs = 700;
    /// <summary>Nothing changed at all for this long: nothing is coming (wait_for is for slow starts).</summary>
    public const int NoChangeMs = 2000;
    private const int PollMs = 200;

    public enum Outcome { Calm, NothingChanged, KeptChanging }

    public sealed record Result(Outcome Outcome, long ElapsedMs);

    /// <summary>Pure decision, for tests: whether to stop waiting now.</summary>
    internal static Outcome? Decide(long elapsedMs, long? lastChangeMs, int maxMs)
    {
        if (lastChangeMs is { } changed && elapsedMs - changed >= CalmAfterChangeMs) return Outcome.Calm;
        if (lastChangeMs is null && elapsedMs >= Math.Min(NoChangeMs, maxMs)) return Outcome.NothingChanged;
        if (elapsedMs >= maxMs) return Outcome.KeptChanging;
        return null;
    }

    /// <summary>
    /// A real change (a page, dialog or menu) rather than an animation, a blinking caret or a spinner: measured on a
    /// normal desktop, animations touch 1-15 of ~3,400 cells, a page or dialog 50 or more.
    /// </summary>
    internal static bool IsRealChange(int changedCells, int cellCount) => changedCells > Math.Max(24, cellCount / 100);

    public static Task<Result> WaitAsync(double maxSeconds, CancellationToken ct) => Task.Run(async () =>
    {
        int maxMs = (int)Math.Clamp(maxSeconds * 1000, 0, 10_000);
        using var watcher = new ChangeWatcher();
        while (true)
        {
            watcher.Poll();
            if (Decide(watcher.ElapsedMs, watcher.LastChangeMs, maxMs) is { } outcome) return new Result(outcome, watcher.ElapsedMs);
            await Task.Delay(PollMs, ct).ConfigureAwait(false);
        }
    }, ct);
}

/// <summary>Watches the active window for real changes (see <see cref="ScreenSettle.IsRealChange"/>); call Poll a few times a second.</summary>
public sealed class ChangeWatcher : IDisposable
{
    private readonly ScreenCapturer _capturer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private FrameFingerprint? _last;

    public long ElapsedMs => _clock.ElapsedMilliseconds;
    /// <summary>When the screen last changed for real, or null if it has not since watching began.</summary>
    public long? LastChangeMs { get; private set; }
    /// <summary>How long the screen has shown nothing new.</summary>
    public long CalmMs => ElapsedMs - (LastChangeMs ?? 0);

    public void Poll()
    {
        try
        {
            var hwnd = WindowManager.Foreground()?.Handle ?? IntPtr.Zero;
            var monitor = hwnd != IntPtr.Zero ? Monitors.FromWindow(hwnd) : Monitors.Primary();
            _capturer.Capture(CaptureArea.Choose(monitor.Bounds, CaptureArea.WindowBounds(hwnd)), 480);
            var print = FrameFingerprint.From(_capturer.Pixels, _capturer.Width, _capturer.Height);
            if (_last is not null && ScreenSettle.IsRealChange(print.ChangedCells(_last), print.CellCount)) LastChangeMs = ElapsedMs;
            _last = print;
        }
        catch (InvalidOperationException) { /* capture failed once (e.g. secure desktop): just keep timing */ }
    }

    public void Dispose() => _capturer.Dispose();
}
