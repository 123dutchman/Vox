using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vox.Core.Claude;
using Vox.Shared;

namespace Vox.App;

/// <summary>
/// Images the user adds to a request: read from the clipboard, a drop or a file, and made ready for Claude (not bigger
/// than he looks at, PNG when that stays small). They are always written anew, so what a camera adds (the place a photo
/// was taken) does not go along.
/// </summary>
internal static class Pictures
{
    public const string FileFilter = "Afbeeldingen|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff";
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };

    /// <summary>
    /// There is an image to add. Not when there is text too: a copied piece of Word or Excel carries a picture of
    /// itself, and there the text is meant.
    /// </summary>
    public static bool IsIn(IDataObject? data)
    {
        try
        {
            if (data is null) return false;
            if (ImageFiles(data).Count > 0) return true;
            return (data.GetDataPresent("PNG") || data.GetDataPresent(DataFormats.Bitmap)) && !data.GetDataPresent(DataFormats.UnicodeText);
        }
        catch (ExternalException) { return false; } // another program holds the clipboard
    }

    /// <summary>The clipboard; another program can hold it for a moment, so a few tries.</summary>
    public static IDataObject? Clipboard()
    {
        for (int i = 0; ; i++)
        {
            try { return System.Windows.Clipboard.GetDataObject(); }
            catch (ExternalException) when (i < 4) { Thread.Sleep(40); }
            catch (ExternalException) { return null; }
        }
    }

    /// <summary>The images in a paste or drop, and the names of files that are no readable image.</summary>
    public static (List<AttachedImage> Images, List<string> Failed) From(IDataObject data)
    {
        if (ImageFiles(data) is { Count: > 0 } files) return FromFiles(files);
        try
        {
            BitmapSource? source = null;
            // PNG first: a bitmap on the clipboard has lost its transparency, or has it wrong.
            if (data.GetDataPresent("PNG") && data.GetData("PNG") is Stream png) source = Read(png);
            else if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap) source = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0);
            if (source is not null) return ([Prepare(source)], []);
        }
        catch (Exception ex) { VoxLog.Write("Afbeelding van het klembord niet gelezen: " + ex.Message); }
        return ([], ["de afbeelding op het klembord"]);
    }

    public static (List<AttachedImage> Images, List<string> Failed) FromFiles(IEnumerable<string> files)
    {
        var images = new List<AttachedImage>();
        var failed = new List<string>();
        foreach (var file in files.Take(AttachedImage.MaxPerRequest + 1)) // one more shows that there were too many
        {
            try
            {
                using var stream = File.OpenRead(file);
                images.Add(Prepare(Read(stream)));
            }
            catch (Exception ex)
            {
                VoxLog.Write("Afbeelding niet gelezen: " + ex.Message);
                failed.Add(Path.GetFileName(file));
            }
        }
        return (images, failed);
    }

    private static List<string> ImageFiles(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(f => Extensions.Contains(Path.GetExtension(f))).ToList() : [];

    private static BitmapSource Read(Stream stream)
    {
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        double turn = 0;
        try
        {
            // How the camera was held: the turn is only noted in a photo.
            if (frame.Metadata is BitmapMetadata meta && meta.GetQuery("System.Photo.Orientation") is ushort o) turn = o switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException or IOException) { }
        return turn == 0 ? frame : new TransformedBitmap(frame, new RotateTransform(turn));
    }

    internal static AttachedImage Prepare(BitmapSource source)
    {
        double scale = Math.Min(1, AttachedImage.MaxSide / (double)Math.Max(source.PixelWidth, source.PixelHeight));
        if (scale < 1) source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        var png = Encode(new PngBitmapEncoder(), source);
        if (png.Length <= AttachedImage.MaxPngBytes) return new AttachedImage(png, "image/png");
        return new AttachedImage(Encode(new JpegBitmapEncoder { QualityLevel = 88 }, OnWhite(source)), "image/jpeg");
    }

    private static byte[] Encode(BitmapEncoder encoder, BitmapSource source)
    {
        encoder.Frames.Add(BitmapFrame.Create(source, null, null, null)); // the pixels only
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>JPEG has no transparency: what is see-through would turn black.</summary>
    private static BitmapSource OnWhite(BitmapSource source)
    {
        var visual = new DrawingVisual();
        var area = new Rect(0, 0, source.PixelWidth, source.PixelHeight);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, area);
            dc.DrawImage(source, area);
        }
        var flat = new RenderTargetBitmap(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        flat.Render(visual);
        return flat;
    }

    /// <summary>An image to show, read no bigger than needed; null when it cannot be read.</summary>
    public static BitmapSource? Load(AttachedImage image, int maxHeight = 0)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (maxHeight > 0) bitmap.DecodePixelHeight = maxHeight;
            bitmap.StreamSource = new MemoryStream(image.Data);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) { VoxLog.Write("Afbeelding niet getoond: " + ex.Message); return null; }
    }
}
