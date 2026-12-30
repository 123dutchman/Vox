using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>The images that go with a request, small, above the box it is typed in; each with a button to take it off.</summary>
public sealed class ImageTray : WrapPanel
{
    private const double ThumbHeight = 64;
    private readonly List<AttachedImage> _images = [];

    public IReadOnlyList<AttachedImage> Images => _images;
    public event Action? Changed;
    /// <summary>Something the user must know (a file that is no image, too many).</summary>
    public event Action<string>? Problem;
    /// <summary>An image was clicked, to see it whole.</summary>
    public event Action<AttachedImage>? Opened;

    public ImageTray() => Visibility = Visibility.Collapsed;

    /// <summary>Pasting an image in this box puts it here; pasting text stays as it is.</summary>
    public void PasteFrom(TextBox box)
    {
        CommandManager.AddPreviewCanExecuteHandler(box, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || !Pictures.IsIn(Pictures.Clipboard())) return;
            e.CanExecute = e.Handled = true; // a text box only knows text
        });
        CommandManager.AddPreviewExecutedHandler(box, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Paste || Pictures.Clipboard() is not { } data || !Pictures.IsIn(data)) return;
            e.Handled = true;
            Add(data);
        });
    }

    public void Add(IDataObject data) => Add(() => Pictures.From(data));

    public void Add(IEnumerable<string> files) => Add(() => Pictures.FromFiles(files));

    private void Add(Func<(List<AttachedImage>, List<string>)> read)
    {
        List<AttachedImage> images;
        List<string> failed;
        Mouse.OverrideCursor = Cursors.Wait; // a big photo takes a moment
        try { (images, failed) = read(); }
        finally { Mouse.OverrideCursor = null; }
        int room = AttachedImage.MaxPerRequest - _images.Count;
        _images.AddRange(images.Take(room));
        Render();
        var problems = new List<string>();
        if (failed.Count > 0) problems.Add("Niet te lezen als afbeelding: " + string.Join(", ", failed) + ".");
        if (images.Count > room) problems.Add($"Er kunnen {AttachedImage.MaxPerRequest} afbeeldingen mee per bericht; de rest is niet toegevoegd.");
        if (problems.Count > 0) Problem?.Invoke(string.Join("\n\n", problems));
    }

    public void Set(IEnumerable<AttachedImage> images)
    {
        _images.Clear();
        _images.AddRange(images);
        Render();
    }

    public void Clear() => Set([]);

    private void Render()
    {
        Children.Clear();
        foreach (var image in _images)
        {
            var cell = new Grid { Margin = new Thickness(0, 0, 8, 6) };
            cell.Children.Add(Thumb(image, 160, ThumbHeight, () => Opened?.Invoke(image)));
            var remove = new Button
            {
                Style = (Style)FindResource("IconButton"), Content = "\uE711", FontSize = 9, Width = 20, Height = 20, ToolTip = "Afbeelding weghalen", Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 3, 0),
            };
            AutomationProperties.SetName(remove, "Afbeelding weghalen");
            remove.Click += (_, _) => { _images.Remove(image); Render(); };
            // Readable on a light and on a dark image.
            cell.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x19, 0x1A, 0x20)), CornerRadius = new CornerRadius(5), Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 3, 0) });
            cell.Children.Add(remove);
            Children.Add(cell);
        }
        Visibility = _images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Changed?.Invoke();
    }

    /// <summary>A small image to click on.</summary>
    internal static FrameworkElement Thumb(AttachedImage image, double maxWidth, double height, Action open)
    {
        var source = Pictures.Load(image, (int)height * 2); // sharp on a scaled screen
        if (source is null) return new TextBlock { Text = "(afbeelding niet te tonen)" };
        // As wide as the image asks; a very wide or very narrow one is cut off.
        double width = Math.Clamp(height * source.PixelWidth / source.PixelHeight, height * 0.6, maxWidth);
        var thumb = new Border
        {
            Width = width, Height = height, CornerRadius = new CornerRadius(6), Cursor = Cursors.Hand, ToolTip = "Klik om groot te bekijken",
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Background = new ImageBrush(source) { Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
        };
        AutomationProperties.SetName(thumb, "Afbeelding");
        thumb.MouseLeftButtonUp += (_, e) => { e.Handled = true; open(); };
        return thumb;
    }
}
