using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Vox.Vision;

/// <summary>
/// A picture of one window, drawn by the window itself: it may be behind others and does not come to the front, so the
/// user can go on working. (<see cref="ScreenCapturer"/> photographs the screen.)
/// </summary>
public static class WindowPicture
{
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeVision.RECT rect);
    private const uint PW_RENDERFULLCONTENT = 2; // also what the graphics card draws (WPF, browsers, WinUI)

    /// <summary>The window as it looks now, without the invisible border around it; null when it cannot be drawn.</summary>
    public static Bitmap? Take(IntPtr hwnd)
    {
        var old = NativeVision.SetThreadDpiAwarenessContext(NativeVision.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            if (NativeVision.IsIconic(hwnd) || !GetWindowRect(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) return null;
            using var whole = new Bitmap(r.Right - r.Left, r.Bottom - r.Top, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(whole))
            {
                var dc = g.GetHdc();
                try { if (!PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT)) return null; }
                finally { g.ReleaseHdc(dc); }
            }
            var visible = new Rectangle(0, 0, whole.Width, whole.Height);
            if (NativeVision.DwmGetWindowAttribute(hwnd, NativeVision.DWMWA_EXTENDED_FRAME_BOUNDS, out var f, Marshal.SizeOf<NativeVision.RECT>()) == 0)
            {
                var frame = Rectangle.Intersect(visible, Rectangle.FromLTRB(f.Left - r.Left, f.Top - r.Top, f.Right - r.Left, f.Bottom - r.Top));
                if (frame.Width > 0 && frame.Height > 0) visible = frame;
            }
            return whole.Clone(visible, PixelFormat.Format24bppRgb);
        }
        finally { if (old != IntPtr.Zero) NativeVision.SetThreadDpiAwarenessContext(old); }
    }

    /// <summary>Everything has one colour below the title bar: the window has not drawn anything (yet), or refuses to be captured.</summary>
    public static bool IsBlank(Bitmap picture)
    {
        int first = 0;
        bool any = false;
        for (int y = Math.Min(picture.Height / 3, 60); y < picture.Height - 4; y += Math.Max(1, picture.Height / 120))
            for (int x = 4; x < picture.Width - 4; x += Math.Max(1, picture.Width / 160))
            {
                int c = picture.GetPixel(x, y).ToArgb();
                if (!any) (first, any) = (c, true);
                else if (c != first) return false;
            }
        return true;
    }

    public static byte[] Png(Bitmap picture)
    {
        using var ms = new MemoryStream();
        picture.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>For the model: JPEG, no bigger than it looks at.</summary>
    public static byte[] Jpeg(Bitmap picture, int maxLongSide = 1568, int quality = 80)
    {
        var size = ScreenCapturer.TargetSize(picture.Size, maxLongSide);
        using var small = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(picture, new Rectangle(Point.Empty, size));
        }
        using var ms = new MemoryStream();
        using var ps = new EncoderParameters(1);
        ps.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        small.Save(ms, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), ps);
        return ms.ToArray();
    }
}
