using Android.Graphics;
using Vox.Android.Control;

namespace Vox.Android.Session;

/// <summary>
/// Screenshots for the model, and whether the screen changed since the last one it got (so an unchanged screen
/// costs no image tokens). Android allows about three screenshots a second; a refusal for "too soon" is retried once.
/// </summary>
public sealed class PhoneScreen(VoxAccessibilityService service)
{
    /// <summary>Longest side of the image for the model: enough to read a phone screen, small to send.</summary>
    public const int MaxSide = 1280;

    private byte[]? _lastSentPrint;
    private readonly object _sync = new();

    public sealed record Shot(byte[] Jpeg, int W, int H, long Ms, byte[] Print);

    public async Task<Shot> TakeAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        (byte[] Jpeg, int W, int H) r;
        try { r = await service.ScreenshotAsync(MaxSide, 70).ConfigureAwait(false); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("te snel", StringComparison.Ordinal))
        {
            await Task.Delay(350).ConfigureAwait(false);
            r = await service.ScreenshotAsync(MaxSide, 70).ConfigureAwait(false);
        }
        return new Shot(r.Jpeg, r.W, r.H, sw.ElapsedMilliseconds, Fingerprint(r.Jpeg));
    }

    /// <summary>The model got this image.</summary>
    public void MarkSent(Shot s) { lock (_sync) _lastSentPrint = s.Print; }

    /// <summary>Forget what the model saw (new connection).</summary>
    public void Reset() { lock (_sync) _lastSentPrint = null; }

    /// <summary>
    /// Differs from the last image the model got: a few cells changed (a digit in a calculator display is enough),
    /// not counting the top strip with the status bar and the Vox bar, which change by themselves.
    /// </summary>
    public bool ChangedSinceSent(Shot s)
    {
        lock (_sync)
        {
            if (_lastSentPrint is null) return true;
            int changed = 0;
            for (int i = SkipTopRows * GridW; i < s.Print.Length; i++) if (Math.Abs(s.Print[i] - _lastSentPrint[i]) > 12) changed++;
            return changed >= 2;
        }
    }

    // 36 x 78 cells of 30 x 30 px on a 1080 x 2340 screen; the top 3 rows (90 px) are the status bar.
    private const int GridW = 36, GridH = 78, SkipTopRows = 3;

    private static byte[] Fingerprint(byte[] jpeg)
    {
        using var bmp = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length)!;
        using var small = Bitmap.CreateScaledBitmap(bmp, GridW, GridH, true);
        var px = new int[GridW * GridH];
        small.GetPixels(px, 0, GridW, 0, 0, GridW, GridH);
        var print = new byte[px.Length];
        for (int i = 0; i < px.Length; i++) print[i] = (byte)((((px[i] >> 16) & 0xFF) + ((px[i] >> 8) & 0xFF) + (px[i] & 0xFF)) / 3);
        return print;
    }
}
