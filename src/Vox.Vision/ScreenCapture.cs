using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Vox.Vision;

/// <summary>A monitor in physical pixels.</summary>
public sealed record MonitorInfo(IntPtr Handle, Rectangle Bounds, bool IsPrimary, string DeviceName);

/// <summary>One encoded screen frame and how it maps back to the screen (for clicking later).</summary>
/// <param name="Region">The captured screen area in physical pixels: the whole monitor, or only the active window.</param>
/// <param name="Window">The top-level window that was in front when the frame was taken (zero when unknown): coordinates on the
/// frame only fit while that window is still in front.</param>
public sealed record ScreenFrame(byte[] Jpeg, int Width, int Height, MonitorInfo Monitor, Rectangle Region, DateTime CapturedUtc, double CaptureMs, double EncodeMs)
{
    public IntPtr Window { get; init; }

    /// <summary>Screen pixel → frame pixel scale factor (frame is never larger than the screen).</summary>
    public double Scale => (double)Width / Region.Width;
    /// <summary>True when the frame shows only the active window instead of the whole monitor.</summary>
    public bool IsWindow => Region != Monitor.Bounds;
}

/// <summary>Which part of the screen to show: the active window (sharper, and coordinates relative to it) or the monitor.</summary>
public static class CaptureArea
{
    private static readonly HashSet<string> DesktopClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];
    public const int MinWidth = 480, MinHeight = 360;

    /// <summary>The visible bounds of the window's top-level window together with its owner (a dialog with its main window), or null.</summary>
    public static Rectangle? WindowBounds(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        var root = NativeVision.GetAncestor(hwnd, NativeVision.GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        var cls = new System.Text.StringBuilder(64);
        NativeVision.GetClassName(root, cls, 64);
        if (DesktopClasses.Contains(cls.ToString()) || NativeVision.IsIconic(root)) return null;
        var r = Visible(root);
        if (r is null) return null;
        var owner = NativeVision.GetAncestor(root, NativeVision.GA_ROOTOWNER);
        if (owner != IntPtr.Zero && owner != root && NativeVision.IsWindowVisible(owner) && !NativeVision.IsIconic(owner) && Visible(owner) is { } o)
            r = Rectangle.Union(r.Value, o);
        return r;
    }

    private static Rectangle? Visible(IntPtr h)
    {
        if (NativeVision.DwmGetWindowAttribute(h, NativeVision.DWMWA_EXTENDED_FRAME_BOUNDS, out var rc, System.Runtime.InteropServices.Marshal.SizeOf<NativeVision.RECT>()) != 0) return null;
        var r = Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
        return r.Width > 0 && r.Height > 0 ? r : null;
    }

    /// <summary>
    /// The area to capture: the window clipped to its monitor, or the whole monitor when the window (nearly) fills it,
    /// is too small to be useful on its own, or is the desktop/taskbar.
    /// </summary>
    public static Rectangle Choose(Rectangle monitor, Rectangle? window)
    {
        if (window is not { } w) return monitor;
        var clip = Rectangle.Intersect(w, monitor);
        if (clip.Width < MinWidth || clip.Height < MinHeight) return monitor;
        if ((double)clip.Width * clip.Height >= 0.9 * monitor.Width * monitor.Height) return monitor;
        return clip;
    }
}

public static class Monitors
{
    public static IReadOnlyList<MonitorInfo> All()
    {
        var list = new List<MonitorInfo>();
        NativeVision.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            if (Describe(h) is { } m) list.Add(m);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static MonitorInfo FromWindow(IntPtr hwnd) =>
        Describe(NativeVision.MonitorFromWindow(hwnd, NativeVision.MONITOR_DEFAULTTONEAREST)) ?? Primary();

    public static MonitorInfo Primary() =>
        Describe(NativeVision.MonitorFromPoint(default, NativeVision.MONITOR_DEFAULTTOPRIMARY))!;

    private static MonitorInfo? Describe(IntPtr h)
    {
        var mi = new NativeVision.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeVision.MONITORINFOEX>() };
        if (h == IntPtr.Zero || !NativeVision.GetMonitorInfo(h, ref mi)) return null;
        var r = mi.rcMonitor;
        return new MonitorInfo(h, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), (mi.dwFlags & 1) != 0, mi.szDevice);
    }
}

/// <summary>
/// Captures a monitor and scales it down in one GDI StretchBlt (HALFTONE) into a reusable DIB,
/// then encodes JPEG. Windows marked WDA_EXCLUDEFROMCAPTURE (the Vox overlay) are left out by Windows,
/// those of <see cref="CaptureShield"/> (the project chat) only while Vox captures.
/// Not thread-safe: use from one thread at a time.
/// </summary>
public sealed unsafe class ScreenCapturer : IDisposable
{
    private IntPtr _memDc, _dib, _oldBitmap;
    private byte* _bits;
    private int _w, _h;
    private readonly ImageCodecInfo _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>Last captured pixels (BGRX, top-down), valid until the next capture.</summary>
    public ReadOnlySpan<byte> Pixels => new(_bits, _w * _h * 4);
    public int Width => _w;
    public int Height => _h;

    public static Size TargetSize(Size screen, int maxLongSide)
    {
        int longSide = Math.Max(screen.Width, screen.Height);
        if (longSide <= maxLongSide) return screen;
        double f = (double)maxLongSide / longSide;
        return new Size(Math.Max(1, (int)Math.Round(screen.Width * f)), Math.Max(1, (int)Math.Round(screen.Height * f)));
    }

    /// <summary>Grabs <paramref name="area"/> (physical pixels) scaled to fit <paramref name="maxLongSide"/>.</summary>
    public void Capture(Rectangle area, int maxLongSide)
    {
        var size = TargetSize(area.Size, maxLongSide);
        EnsureBuffer(size.Width, size.Height);
        var oldCtx = NativeVision.SetThreadDpiAwarenessContext(NativeVision.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        CaptureShield.Begin(area);
        IntPtr screenDc = NativeVision.GetDC(IntPtr.Zero);
        try
        {
            bool ok;
            if (size == area.Size)
                ok = NativeVision.BitBlt(_memDc, 0, 0, size.Width, size.Height, screenDc, area.X, area.Y, NativeVision.SRCCOPY | NativeVision.CAPTUREBLT);
            else
            {
                NativeVision.SetStretchBltMode(_memDc, NativeVision.HALFTONE);
                NativeVision.SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
                ok = NativeVision.StretchBlt(_memDc, 0, 0, size.Width, size.Height, screenDc, area.X, area.Y, area.Width, area.Height, NativeVision.SRCCOPY | NativeVision.CAPTUREBLT);
            }
            if (!ok) throw new InvalidOperationException("Schermopname mislukt (BitBlt).");
            NativeVision.GdiFlush();
        }
        finally
        {
            NativeVision.ReleaseDC(IntPtr.Zero, screenDc);
            CaptureShield.End();
            if (oldCtx != IntPtr.Zero) NativeVision.SetThreadDpiAwarenessContext(oldCtx);
        }
    }

    /// <summary>
    /// Draws Set-of-Marks labels on the last capture: a numbered tag and outline per element, so the model can
    /// match what it sees to element ids. <paramref name="area"/> is the captured screen area (physical pixels).
    /// </summary>
    public void DrawMarks(Rectangle area, IEnumerable<(int Id, Rectangle Bounds)> marks)
    {
        using var bmp = new Bitmap(_w, _h, _w * 4, PixelFormat.Format32bppRgb, (IntPtr)_bits);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        double s = (double)_w / area.Width;
        using var font = new Font("Segoe UI", 10f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var outline = new Pen(Color.FromArgb(230, 255, 0, 200), 1.5f);
        using var tagBrush = new SolidBrush(Color.FromArgb(235, 214, 0, 170));
        foreach (var (id, b) in marks)
        {
            if (!b.IntersectsWith(area)) continue;
            var r = new RectangleF((float)((b.X - area.X) * s), (float)((b.Y - area.Y) * s), (float)(b.Width * s), (float)(b.Height * s));
            g.DrawRectangle(outline, r.X, r.Y, Math.Max(2, r.Width), Math.Max(2, r.Height));
            var text = id.ToString();
            var size = g.MeasureString(text, font);
            var tag = new RectangleF(r.X, Math.Max(0, r.Y - size.Height + 2), size.Width + 1, size.Height - 2);
            g.FillRectangle(tagBrush, tag);
            g.DrawString(text, font, Brushes.White, tag.X, tag.Y - 1);
        }
    }

    public byte[] EncodeJpeg(int quality)
    {
        using var bmp = new Bitmap(_w, _h, _w * 4, PixelFormat.Format32bppRgb, (IntPtr)_bits);
        using var ms = new MemoryStream(64 * 1024);
        using var ps = new EncoderParameters(1);
        ps.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 20, 95));
        bmp.Save(ms, _jpegCodec, ps);
        return ms.ToArray();
    }

    /// <summary>Lossless PNG (the Computer Use model only accepts PNG screenshots in function responses).</summary>
    public byte[] EncodePng()
    {
        using var bmp = new Bitmap(_w, _h, _w * 4, PixelFormat.Format32bppRgb, (IntPtr)_bits);
        using var ms = new MemoryStream(512 * 1024);
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private void EnsureBuffer(int w, int h)
    {
        if (w == _w && h == _h && _dib != IntPtr.Zero) return;
        FreeBuffer();
        _memDc = NativeVision.CreateCompatibleDC(IntPtr.Zero);
        var bmi = new NativeVision.BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(NativeVision.BITMAPINFOHEADER),
            biWidth = w,
            biHeight = -h, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        _dib = NativeVision.CreateDIBSection(_memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero) throw new InvalidOperationException("CreateDIBSection mislukt.");
        _bits = (byte*)bits;
        _oldBitmap = NativeVision.SelectObject(_memDc, _dib);
        _w = w; _h = h;
    }

    private void FreeBuffer()
    {
        if (_memDc != IntPtr.Zero)
        {
            NativeVision.SelectObject(_memDc, _oldBitmap);
            NativeVision.DeleteDC(_memDc);
        }
        if (_dib != IntPtr.Zero) NativeVision.DeleteObject(_dib);
        _memDc = _dib = _oldBitmap = IntPtr.Zero;
        _bits = null; _w = _h = 0;
    }

    public void Dispose() => FreeBuffer();
}

/// <summary>
/// Cheap change detection: luminance averaged over a coarse grid. A blinking caret or a moving
/// mouse pointer stays under the threshold; a new window, page or dialog does not.
/// </summary>
public sealed class FrameFingerprint
{
    public const int Columns = 48;
    private readonly byte[] _cells;
    public int Rows { get; }

    private FrameFingerprint(byte[] cells, int rows) { _cells = cells; Rows = rows; }

    public static FrameFingerprint From(ReadOnlySpan<byte> bgrx, int width, int height)
    {
        int rows = Math.Max(1, (int)Math.Round(Columns * (double)height / width));
        var sums = new long[Columns * rows];
        var counts = new int[Columns * rows];
        // Sample every 2nd pixel in both directions: plenty for a 48-column grid.
        for (int y = 0; y < height; y += 2)
        {
            int row = Math.Min(rows - 1, y * rows / height);
            int baseIdx = y * width * 4;
            for (int x = 0; x < width; x += 2)
            {
                int i = baseIdx + x * 4;
                int lum = (bgrx[i] * 29 + bgrx[i + 1] * 150 + bgrx[i + 2] * 77) >> 8;
                int cell = row * Columns + Math.Min(Columns - 1, x * Columns / width);
                sums[cell] += lum;
                counts[cell]++;
            }
        }
        var cells = new byte[sums.Length];
        for (int c = 0; c < cells.Length; c++) cells[c] = (byte)(counts[c] == 0 ? 0 : sums[c] / counts[c]);
        return new FrameFingerprint(cells, rows);
    }

    /// <summary>Largest per-cell luminance difference (0–255).</summary>
    public int MaxDifference(FrameFingerprint other)
    {
        if (other.Rows != Rows) return 255;
        int max = 0;
        for (int i = 0; i < _cells.Length; i++) max = Math.Max(max, Math.Abs(_cells[i] - other._cells[i]));
        return max;
    }

    /// <summary>Number of grid cells whose luminance differs by more than <paramref name="threshold"/>.</summary>
    public int ChangedCells(FrameFingerprint other, int threshold = 6)
    {
        if (other.Rows != Rows) return _cells.Length;
        int n = 0;
        for (int i = 0; i < _cells.Length; i++) if (Math.Abs(_cells[i] - other._cells[i]) > threshold) n++;
        return n;
    }

    public int CellCount => _cells.Length;

    /// <summary>True when the screens differ visibly (default threshold ignores caret blink and the pointer).</summary>
    public bool DiffersFrom(FrameFingerprint? other, int threshold = 6) => other is null || MaxDifference(other) > threshold;
}
