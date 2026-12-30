using System.Diagnostics;
using Vox.Automation;
using Vox.Vision;

namespace Vox.Core.Tools;

/// <summary>
/// When the screen is ready for the next step. Models tend to ask for fixed pauses (3, 5, 10 s) that are mostly spent
/// looking at a screen that is already done, so Vox watches from the moment of the step itself (<see cref="ScreenWatch"/>):
/// what changed before the model asked to wait counts too.
/// </summary>
public static class ScreenSettle
{
    /// <summary>Changed, then unchanged this long: done.</summary>
    public const int CalmAfterChangeMs = 700;
    /// <summary>Nothing changed at all for this long since the step: nothing is coming (wait_for is for slow starts).</summary>
    public const int NoChangeMs = 2000;
    /// <summary>Look at least this long before saying that nothing changed, however long ago the step was.</summary>
    internal const int LookMs = 400;
    /// <summary>A window that says it is loading but shows nothing new for this long: do not wait for it.</summary>
    internal const int LoadingMs = 3000;

    // The picture after a step.
    internal const int StepCalmMs = 200, StepLoadingCalmMs = 700, StepMaxMs = 1500, RestlessMaxMs = 500;
    internal const int PollMs = 75;

    public enum Outcome { Calm, NothingChanged, KeptChanging }

    public sealed record Result(Outcome Outcome, long ElapsedMs, bool Loading = false);

    /// <summary>Pure decision, for tests: whether the wait tool stops now.</summary>
    /// <param name="elapsedMs">Since the wait began.</param>
    /// <param name="sinceStepMs">Since the step before it; not less than <paramref name="elapsedMs"/>.</param>
    /// <param name="calmMs">Since the last real change after that step, or null when nothing changed.</param>
    internal static Outcome? Decide(long elapsedMs, long sinceStepMs, long? calmMs, bool loading, int maxMs)
    {
        bool hold = loading && (calmMs ?? elapsedMs) < LoadingMs;
        if (!hold && calmMs >= CalmAfterChangeMs) return Outcome.Calm;
        if (!hold && calmMs is null && (elapsedMs >= maxMs || (sinceStepMs >= NoChangeMs && elapsedMs >= LookMs))) return Outcome.NothingChanged;
        if (elapsedMs >= maxMs) return calmMs is null ? Outcome.NothingChanged : Outcome.KeptChanging;
        return null;
    }

    /// <summary>Pure decision, for tests: whether to take the picture after a step now.</summary>
    internal static bool StepDone(long elapsedMs, long? calmMs, bool loading, int minMs, int maxMs)
    {
        if (elapsedMs < minMs) return false;
        if (elapsedMs >= Math.Max(minMs, maxMs)) return true;
        return calmMs is { } calm ? calm >= (loading ? StepLoadingCalmMs : StepCalmMs) : !loading;
    }

    /// <summary>
    /// A real change (a page, dialog or menu) rather than an animation, a blinking caret or a spinner: measured on a
    /// normal desktop, animations touch 1-15 of ~3,400 cells, a page or dialog 50 or more.
    /// </summary>
    internal static bool IsRealChange(int changedCells, int cellCount) => changedCells > Math.Max(24, cellCount / 100);
}

/// <summary>
/// Remembers what the active window did since Vox's last step. Everything stays on this computer: small captures are
/// compared and thrown away. One for all of Vox (<see cref="Shared"/>); safe to use from several threads.
/// </summary>
public sealed class ScreenWatch
{
    public static ScreenWatch Shared { get; } = new(CaptureActiveWindow, () => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency,
        () => LoadingSigns.Busy(WindowManager.ForegroundHandle()));

    /// <summary>Compare with a picture at least this old, so a slow fade is a change as well.</summary>
    private const int CompareMs = 200;

    private readonly Func<FrameFingerprint?> _look;
    private readonly Func<long> _now;
    private readonly Func<bool> _loading;
    private readonly object _sync = new();
    private FrameFingerprint? _last;
    private long _lastAt, _step;
    private long? _change;
    private bool _afterStep; // false: a wait came after the step already, or there was none
    private int _restless;   // pictures in a row for which the screen did not come to rest

    internal ScreenWatch(Func<FrameFingerprint?> look, Func<long> nowMs, Func<bool> loading) => (_look, _now, _loading) = (look, nowMs, loading);

    /// <summary>Just before a step that clicks, types or opens something.</summary>
    public void Step()
    {
        var print = Look();
        lock (_sync)
        {
            (_step, _change, _afterStep) = (_now(), null, true);
            if (print is not null) (_last, _lastAt) = (print, _step);
        }
    }

    /// <summary>One look at the screen; call it several times a second while waiting.</summary>
    private void Poll()
    {
        var print = Look();
        if (print is null) return; // could not be captured now (a secure desktop): just keep timing
        lock (_sync)
        {
            long now = _now();
            if (_last is null) (_last, _lastAt) = (print, now);
            else if (ScreenSettle.IsRealChange(print.ChangedCells(_last), print.CellCount)) (_last, _lastAt, _change) = (print, now, now);
            else if (now - _lastAt >= CompareMs) (_last, _lastAt) = (print, now);
        }
    }

    private FrameFingerprint? Look()
    {
        try { return _look(); }
        catch (InvalidOperationException) { return null; }
    }

    private bool Loading()
    {
        try { return _loading(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { return false; }
    }

    /// <summary>After a step: until the screen shows its result, so the model does not get a picture of a half-loaded page.</summary>
    public Task SettleAsync(int minMs, CancellationToken ct) => Task.Run(async () =>
    {
        long start = _now();
        int max;
        lock (_sync) max = _restless >= 2 ? ScreenSettle.RestlessMaxMs : ScreenSettle.StepMaxMs; // a video, or a page that never finishes
        while (true)
        {
            Poll();
            long now = _now();
            long? calm;
            lock (_sync) calm = now - _change;
            if (ScreenSettle.StepDone(now - start, calm, false, minMs, max) && ScreenSettle.StepDone(now - start, calm, Loading(), minMs, max))
            {
                lock (_sync) _restless = now - start >= Math.Max(minMs, max) ? _restless + 1 : 0;
                return;
            }
            await Task.Delay(ScreenSettle.PollMs, ct).ConfigureAwait(false);
        }
    }, ct);

    /// <summary>The wait tool: until the screen is calm, counted from the step before it.</summary>
    public Task<ScreenSettle.Result> WaitAsync(double maxSeconds, CancellationToken ct) => Task.Run(async () =>
    {
        int maxMs = (int)Math.Clamp(maxSeconds * 1000, 0, 10_000);
        long start = _now();
        // Waiting a second time without a step in between is for something slow: then only what happens from now on counts.
        lock (_sync) if (!_afterStep) (_step, _change) = (start, null);
        try
        {
            while (true)
            {
                Poll();
                long now = _now(), step;
                long? calm;
                lock (_sync) (step, calm) = (_step, now - _change);
                bool loading = Loading();
                if (ScreenSettle.Decide(now - start, now - step, calm, loading, maxMs) is { } outcome) return new ScreenSettle.Result(outcome, now - start, loading);
                await Task.Delay(ScreenSettle.PollMs, ct).ConfigureAwait(false);
            }
        }
        finally { lock (_sync) _afterStep = false; }
    }, ct);

    private static readonly ScreenCapturer Capturer = new();

    private static FrameFingerprint? CaptureActiveWindow()
    {
        lock (Capturer)
        {
            ChangeWatcher.Capture(Capturer);
            return FrameFingerprint.From(Capturer.Pixels, Capturer.Width, Capturer.Height);
        }
    }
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
            Capture(_capturer);
            var print = FrameFingerprint.From(_capturer.Pixels, _capturer.Width, _capturer.Height);
            if (_last is not null && ScreenSettle.IsRealChange(print.ChangedCells(_last), print.CellCount)) LastChangeMs = ElapsedMs;
            _last = print;
        }
        catch (InvalidOperationException) { /* capture failed once (e.g. secure desktop): just keep timing */ }
    }

    internal static void Capture(ScreenCapturer capturer)
    {
        var hwnd = WindowManager.ForegroundHandle();
        var monitor = hwnd != IntPtr.Zero ? Monitors.FromWindow(hwnd) : Monitors.Primary();
        capturer.Capture(CaptureArea.Choose(monitor.Bounds, CaptureArea.WindowBounds(hwnd)), 480);
    }

    public void Dispose() => _capturer.Dispose();
}
