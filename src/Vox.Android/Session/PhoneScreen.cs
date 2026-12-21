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
        catch (InvalidOperationException ex) when (ex.Message.Contains("beveiligd", StringComparison.Ordinal))
        {
            throw new SecureScreenException("Dit is een beveiligd scherm (bijvoorbeeld een bank-app of wachtwoord): daar kijkt en tikt Vox niet.");
        }
        var print = Fingerprint(r.Jpeg);
        if (IsBlack(print)) throw new SecureScreenException("Het schermbeeld is zwart: dit is een beveiligd scherm of het scherm staat uit. Daar kijkt en tikt Vox niet.");
        return new Shot(r.Jpeg, r.W, r.H, sw.ElapsedMilliseconds, print);
    }

    /// <summary>
    /// A secure screen (FLAG_SECURE) comes out black. Below the status bar almost every cell is black then; a dark app
    /// still has text and icons.
    /// </summary>
    private static bool IsBlack(byte[] print) => DarkShare(print) >= 0.99;

    /// <summary>
    /// Share of black cells between the status bar with the Vox bar (top 6 rows) and the navigation bar (bottom 4 rows):
    /// those stay visible on a secure screen.
    /// </summary>
    public static double DarkShare(byte[] print)
    {
        // Also not the outer column on each side: the glow along the edge while Vox works.
        int dark = 0, cells = 0;
        for (int row = 6; row < GridH - 4; row++)
            for (int col = 1; col < GridW - 1; col++, cells++)
                if (print[row * GridW + col] < 6) dark++;
        return dark / (double)cells;
    }

    /// <summary>For the debug command: a screenshot without the secure check, and how dark it is per band of rows.</summary>
    public async Task<string> DarkReportAsync()
    {
        var r = await service.ScreenshotAsync(MaxSide, 70).ConfigureAwait(false);
        var p = Fingerprint(r.Jpeg);
        var bands = Enumerable.Range(0, 13).Select(b =>
        {
            int from = b * 6 * GridW, to = Math.Min(p.Length, (b + 1) * 6 * GridW), dark = 0;
            for (int i = from; i < to; i++) if (p[i] < 6) dark++;
            return $"{dark * 100 / (to - from)}";
        });
        return $"zwart onder de statusbalk {DarkShare(p):P1}; per band van 6 rijen (% zwart): {string.Join(" ", bands)}";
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

/// <summary>The screen in front may not be captured: nothing goes to the model and Vox stops.</summary>
public sealed class SecureScreenException(string message) : Exception(message);
