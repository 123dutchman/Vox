using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Vox.App;

/// <summary>
/// "Klaar": a neon blue line flickers briefly around every screen. The windows let every click through, never take
/// the focus and do not show in Vox's own screenshots.
/// </summary>
internal static class EdgeFlash
{
    private static readonly List<Window> Open = [];

    /// <summary>How long the flash lasts in total.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(1500);

    public static void Show()
    {
        foreach (var w in Open.ToList()) w.Close(); // a new flash replaces one that is still running
        Open.Clear();
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var w = Create(screen.Bounds);
            Open.Add(w);
            w.Closed += (_, _) => Open.Remove(w);
            w.Show();
            Animate(w);
        }
    }

    private static Window Create(System.Drawing.Rectangle bounds)
    {
        var neon = Color.FromRgb(0x2E, 0xC8, 0xFF);
        var line = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xB5, 0xF1, 0xFF)),
            BorderThickness = new Thickness(4),
            Effect = new DropShadowEffect { Color = neon, ShadowDepth = 0, BlurRadius = 30, Opacity = 1 },
        };
        var glow = new Border // a wider, softer band inside the line
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, neon.R, neon.G, neon.B)),
            BorderThickness = new Thickness(16),
            Effect = new BlurEffect { Radius = 28 },
        };
        var root = new Grid { IsHitTestVisible = false };
        root.Children.Add(glow);
        root.Children.Add(line);
        var w = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            Topmost = true,
            IsHitTestVisible = false,
            Opacity = 0,
            Title = "Vox: klaar",
            Content = root,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000, Top = -32000, Width = 10, Height = 10,
        };
        w.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            long ex = Native.GetExStyle(hwnd) | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
            if (Environment.GetEnvironmentVariable("VOX_ALLOW_CAPTURE") != "1")
                Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
            // Physical pixels: WPF then scales the content to the DPI of that screen.
            SetWindowPos(hwnd, HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        };
        return w;
    }

    /// <summary>Two quick flickers, a moment fully lit, then a fade.</summary>
    private static void Animate(Window w)
    {
        var a = new DoubleAnimationUsingKeyFrames { Duration = Duration };
        void At(double ms, double value) => a.KeyFrames.Add(new LinearDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
        At(0, 0);
        At(70, 1);
        At(140, 0.15);
        At(210, 1);
        At(270, 0.3);
        At(340, 1);
        At(850, 1);
        At(1500, 0);
        a.Completed += (_, _) => w.Close();
        w.BeginAnimation(UIElement.OpacityProperty, a);
    }

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
