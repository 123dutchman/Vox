using System.Drawing;
using System.Diagnostics;

namespace Vox.Vision;

/// <summary>
/// Takes screen frames on demand for the AI: the monitor that holds the active window,
/// scaled down, JPEG-encoded, and only when the screen visibly changed since the last frame
/// that was handed out (unless forced). Thread-safe; captures are serialised.
/// </summary>
public sealed class ScreenWatcher : IDisposable
{
    private readonly ScreenCapturer _capturer = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<IntPtr, bool> _isOwnWindow;
    private FrameFingerprint? _lastSent;
    private IntPtr _lastMonitor;
    private MonitorInfo? _monitor;
    private long _lastSentTicks;
    private bool _disposed;

    /// <param name="isOwnWindow">True for Vox's own windows: they never decide which monitor is shown.</param>
    public ScreenWatcher(Func<IntPtr, bool> isOwnWindow) => _isOwnWindow = isOwnWindow;

    public int MaxLongSide { get; set; } = 1920;
    public int JpegQuality { get; set; } = 70;
    /// <summary>Always show the primary monitor instead of the one with the active window.</summary>
    public bool UsePrimaryMonitor { get; set; }
    /// <summary>Show only the active window (sharper, and click coordinates relative to it) instead of its whole monitor.</summary>
    public bool CropToWindow { get; set; } = true;
    private Rectangle _lastRegion;

    public DateTime LastSentUtc => new(Interlocked.Read(ref _lastSentTicks), DateTimeKind.Utc);
    public TimeSpan SinceLastSent => DateTime.UtcNow - LastSentUtc;
    public ScreenFrame? LastFrame { get; private set; }
    /// <summary>When the screen was last captured for the model (sent, or found unchanged since the last frame it got).</summary>
    public DateTime LastLookUtc { get; private set; }
    /// <summary>The top-level window that was in front at that moment.</summary>
    public IntPtr LastLookWindow { get; private set; }
    public int FramesSent { get; private set; }

    /// <summary>Forget what the model has seen (new session): the next capture is always returned.</summary>
    public void Reset()
    {
        _lastSent = null;
        Interlocked.Exchange(ref _lastSentTicks, 0);
    }

    /// <summary>
    /// Captures the screen. Returns null when <paramref name="onlyIfChanged"/> is set and the screen
    /// looks the same as in the last returned frame. A returned frame counts as sent.
    /// </summary>
    public async Task<ScreenFrame?> CaptureAsync(bool onlyIfChanged, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            // GDI capture is synchronous; keep it off the caller's thread (UI / websocket loop).
            return await Task.Run(() => CaptureCore(onlyIfChanged), ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private ScreenFrame? CaptureCore(bool onlyIfChanged)
    {
        var lookedAt = DateTime.UtcNow;
        var monitor = PickMonitor();
        var user = UserWindow();
        var region = RegionFor(monitor, user);
        var sw = Stopwatch.StartNew();
        _capturer.Capture(region, MaxLongSide);
        var fp = FrameFingerprint.From(_capturer.Pixels, _capturer.Width, _capturer.Height);
        double captureMs = sw.Elapsed.TotalMilliseconds;

        bool sameArea = monitor.Handle == _lastMonitor && region == _lastRegion;
        if (onlyIfChanged && sameArea && !fp.DiffersFrom(_lastSent)) { LastLookUtc = lookedAt; LastLookWindow = Root(user); return null; }
        LastLookUtc = lookedAt;
        LastLookWindow = Root(user);

        sw.Restart();
        var jpeg = _capturer.EncodeJpeg(JpegQuality);
        var frame = new ScreenFrame(jpeg, _capturer.Width, _capturer.Height, monitor, region, DateTime.UtcNow, captureMs, sw.Elapsed.TotalMilliseconds) { Window = Root(user) };
        _lastSent = fp;
        _lastMonitor = monitor.Handle;
        _lastRegion = region;
        LastFrame = frame;
        FramesSent++;
        Interlocked.Exchange(ref _lastSentTicks, frame.CapturedUtc.Ticks);
        return frame;
    }

    /// <summary>
    /// A fresh frame of the monitor that holds <paramref name="window"/>, with Set-of-Marks labels drawn on it.
    /// Always returned (it shows ids the model is about to use) and counts as sent.
    /// </summary>
    public async Task<ScreenFrame?> CaptureMarkedAsync(IntPtr window, IReadOnlyList<(int Id, Rectangle Bounds)> marks, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            return await Task.Run(() =>
            {
                LastLookUtc = DateTime.UtcNow;
                LastLookWindow = Root(NativeVision.GetForegroundWindow());
                var monitor = UsePrimaryMonitor ? Monitors.Primary() : Monitors.FromWindow(window);
                var region = RegionFor(monitor, window);
                var sw = Stopwatch.StartNew();
                _capturer.Capture(region, MaxLongSide);
                var fp = FrameFingerprint.From(_capturer.Pixels, _capturer.Width, _capturer.Height);
                double captureMs = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                _capturer.DrawMarks(region, marks);
                var frame = new ScreenFrame(_capturer.EncodeJpeg(JpegQuality), _capturer.Width, _capturer.Height, monitor, region, DateTime.UtcNow, captureMs, sw.Elapsed.TotalMilliseconds) { Window = Root(NativeVision.GetForegroundWindow()) };
                _lastSent = fp; // the unmarked fingerprint: marks are not a screen change
                _lastMonitor = monitor.Handle;
                _lastRegion = region;
                _monitor = monitor;
                LastFrame = frame;
                FramesSent++;
                Interlocked.Exchange(ref _lastSentTicks, frame.CapturedUtc.Ticks);
                return frame;
            }, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private IntPtr _lastUserWindow;

    /// <summary>The window the user works in: the foreground one, or (while Vox's own bar has focus) the last one before it.</summary>
    private IntPtr UserWindow()
    {
        var fg = NativeVision.GetForegroundWindow();
        if (fg != IntPtr.Zero && !_isOwnWindow(fg)) return _lastUserWindow = fg;
        return _lastUserWindow != IntPtr.Zero && NativeVision.IsWindowVisible(_lastUserWindow) ? _lastUserWindow : IntPtr.Zero;
    }

    private IntPtr Root(IntPtr h)
    {
        if (h == IntPtr.Zero || _isOwnWindow(h)) return IntPtr.Zero;
        var r = NativeVision.GetAncestor(h, NativeVision.GA_ROOT);
        return r == IntPtr.Zero ? h : r;
    }

    /// <summary>The active window's part of the monitor (or the whole monitor); Vox's own windows never decide it.</summary>
    private Rectangle RegionFor(MonitorInfo monitor, IntPtr window)
    {
        if (!CropToWindow || UsePrimaryMonitor || window == IntPtr.Zero || _isOwnWindow(window)) return monitor.Bounds;
        var oldCtx = NativeVision.SetThreadDpiAwarenessContext(NativeVision.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try { return CaptureArea.Choose(monitor.Bounds, CaptureArea.WindowBounds(window)); }
        finally { if (oldCtx != IntPtr.Zero) NativeVision.SetThreadDpiAwarenessContext(oldCtx); }
    }

    private MonitorInfo PickMonitor()
    {
        if (UsePrimaryMonitor) return _monitor = Monitors.Primary();
        var fg = NativeVision.GetForegroundWindow();
        if (fg != IntPtr.Zero && !_isOwnWindow(fg)) return _monitor = Monitors.FromWindow(fg);
        return _monitor ??= Monitors.Primary();
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            _disposed = true;
            _capturer.Dispose();
        }
        finally { _gate.Release(); }
    }
}
