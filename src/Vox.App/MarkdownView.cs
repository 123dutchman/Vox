using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Core.Claude;
using Vox.Shared;

namespace Vox.App;

/// <summary>An answer of Claude with its markup, as one text the user can select and copy across paragraphs.</summary>
internal static class MarkdownView
{
    private static readonly FontFamily Body = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono");
    private static readonly Brush Text = Frozen(0xFF, 0xE8, 0xE8, 0xEC);
    private static readonly Brush Quiet = Frozen(0xFF, 0xA0, 0xA4, 0xB0);
    private static readonly Brush CodeText = Frozen(0xFF, 0xF0, 0xC8, 0x9A);
    private static readonly Brush CodeBg = Frozen(0x40, 0x00, 0x00, 0x00);
    private static readonly Brush InlineCodeBg = Frozen(0x22, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LinkText = Frozen(0xFF, 0x8F, 0xB4, 0xFF);
    private static readonly Brush Line = Frozen(0x38, 0xFF, 0xFF, 0xFF);

    private static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>An image is not shown bigger than this; a click shows it whole.</summary>
    private const double ImageWidth = 560, ImageHeight = 360;

    /// <param name="folder">The project folder: links to files are relative to it.</param>
    /// <param name="open">Shows an image of the answer large.</param>
    public static FrameworkElement Build(string text, string? folder, double size, Action<AttachedImage>? open = null)
    {
        var images = new List<FrameworkElement>();
        _images = (images, open);
        var doc = new FlowDocument { PagePadding = new Thickness(0), FontFamily = Body, FontSize = size, LineHeight = Math.Round(size * 1.5), Foreground = Text, TextAlignment = TextAlignment.Left };
        MdBlock? previous = null;
        foreach (var block in Markdown.Parse(text))
        {
            doc.Blocks.Add(Block(block, previous, folder, size));
            previous = block;
        }
        if (doc.Blocks.FirstBlock is { } first) first.Margin = first.Margin with { Top = 0 };
        if (doc.Blocks.LastBlock is { } last) last.Margin = last.Margin with { Bottom = 0 };
        _images = default;
        var box = new RichTextBox(doc)
        {
            IsReadOnly = true, IsDocumentEnabled = true, IsUndoEnabled = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Padding = new Thickness(0), Margin = new Thickness(-5, 0, 0, 0), MinHeight = 0, FocusVisualStyle = null, // -5: RichTextBox's own inner edge
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        if (images.Count > 0)
            box.SizeChanged += (_, e) => { foreach (var image in images) image.MaxWidth = Math.Clamp(e.NewSize.Width - 16, 80, ImageWidth); };
        return box;
    }

    [ThreadStatic] private static (List<FrameworkElement>? Shown, Action<AttachedImage>? Open) _images; // of the answer being built

    /// <summary>An image of the answer with what it shows under it; null when there is nothing to show.</summary>
    private static FrameworkElement? Picture(MdInline part, string? folder, double size)
    {
        if (ProjectShots.FileOf(part.Url!, folder) is not { } file) return null;
        AttachedImage image;
        try
        {
            if (new FileInfo(file).Length > 25_000_000) return null;
            image = new AttachedImage(File.ReadAllBytes(file), "image/" + Path.GetExtension(file).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (Pictures.Load(image) is not { } source) return null;
        var open = _images.Open;
        var shown = new Image { Source = source, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxHeight = ImageHeight };
        RenderOptions.SetBitmapScalingMode(shown, BitmapScalingMode.HighQuality);
        var frame = new Border
        {
            Child = shown, BorderBrush = Line, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand, ToolTip = "Klik om groot te bekijken",
        };
        System.Windows.Automation.AutomationProperties.SetName(frame, part.Text.Length > 0 ? "Schermbeeld: " + part.Text : "Schermbeeld");
        frame.MouseLeftButtonUp += (_, e) => { e.Handled = true; open?.Invoke(image); };
        var all = new StackPanel { Margin = new Thickness(0, 4, 10, 4), MaxWidth = ImageWidth };
        all.Children.Add(frame);
        if (part.Text.Length > 0) all.Children.Add(new TextBlock { Text = part.Text, Foreground = Quiet, FontFamily = Body, FontSize = size - 1.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
        _images.Shown?.Add(all);
        return all;
    }

    private static Block Block(MdBlock block, MdBlock? previous, string? folder, double size)
    {
        Paragraph P(IReadOnlyList<MdInline> parts, Thickness margin)
        {
            var p = new Paragraph { Margin = margin };
            AddInlines(p.Inlines, parts, folder, size);
            return p;
        }
        switch (block)
        {
            case MdHeading h:
                var heading = P(h.Inlines, new Thickness(0, 18, 0, 6));
                heading.FontWeight = FontWeights.SemiBold;
                heading.FontSize = size + (h.Level switch { 1 => 5, 2 => 3, 3 => 1.5, _ => 0.5 });
                return heading;
            case MdItem i:
                var marker = i.Marker + (i.Marker.Length > 1 ? " " : "\u2002");
                double width = Width(marker, size);
                var item = P(i.Inlines, new Thickness(Math.Max(20, Math.Ceiling(width)) + i.Indent * 20, previous is MdItem ? 3 : 6, 0, 3));
                // The marker hangs left of the text, exactly as wide as it is: the next lines start under the first word.
                item.TextIndent = -width;
                item.Inlines.InsertBefore(item.Inlines.FirstInline ?? AddEmpty(item), new Run(marker) { Foreground = Quiet });
                return item;
            case MdCode c:
                return new Paragraph(new Run(c.Text))
                {
                    FontFamily = Mono, FontSize = size - 0.5, LineHeight = Math.Round(size * 1.35), Background = CodeBg, Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 10, 0, 10),
                };
            case MdQuote q:
                var quote = P(q.Inlines, new Thickness(0, 9, 0, 9));
                (quote.Foreground, quote.BorderBrush, quote.BorderThickness, quote.Padding) = (Quiet, Line, new Thickness(3, 0, 0, 0), new Thickness(12, 1, 0, 1));
                return quote;
            case MdTable t:
                return Table(t, folder, size);
            case MdRule:
                return new Paragraph { BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 14, 0, 14), FontSize = 1, LineHeight = 1 };
            case MdParagraph p:
                return P(p.Inlines, new Thickness(0, 8, 0, 8));
            default:
                return new Paragraph();
        }
    }

    private static double Width(string text, double size) =>
        new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Body, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, Text, 1).WidthIncludingTrailingWhitespace;

    private static Run AddEmpty(Paragraph p) { var run = new Run(""); p.Inlines.Add(run); return run; }

    private static Table Table(MdTable t, string? folder, double size)
    {
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 10, 0, 10), BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), FontSize = size - 0.5 };
        int columns = t.Rows.Max(r => r.Count);
        for (int c = 0; c < columns; c++)
        {
            // Wide columns get more room, but none disappears.
            int longest = t.Rows.Max(r => c < r.Count ? r[c].Sum(p => p.Text.Length) : 0);
            table.Columns.Add(new TableColumn { Width = new GridLength(Math.Clamp(longest, 6, 40), GridUnitType.Star) });
        }
        var group = new TableRowGroup();
        for (int r = 0; r < t.Rows.Count; r++)
        {
            var row = new TableRow { FontWeight = r == 0 ? FontWeights.SemiBold : FontWeights.Normal };
            for (int c = 0; c < columns; c++)
            {
                var cell = new Paragraph { Margin = new Thickness(0) };
                if (c < t.Rows[r].Count) AddInlines(cell.Inlines, t.Rows[r][c], folder, size);
                row.Cells.Add(new TableCell(cell) { Padding = new Thickness(0, 5, 10, 5), BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) });
            }
            group.Rows.Add(row);
        }
        table.RowGroups.Add(group);
        return table;
    }

    private static void AddInlines(InlineCollection to, IReadOnlyList<MdInline> parts, string? folder, double size)
    {
        foreach (var part in parts)
        {
            var run = new Run(part.Kind == MdInlineKind.Image && part.Text.Length == 0 ? part.Url : part.Text);
            switch (part.Kind)
            {
                case MdInlineKind.Bold: run.FontWeight = FontWeights.SemiBold; break;
                case MdInlineKind.Italic: run.FontStyle = FontStyles.Italic; break;
                case MdInlineKind.BoldItalic: (run.FontWeight, run.FontStyle) = (FontWeights.SemiBold, FontStyles.Italic); break;
                case MdInlineKind.Strike: run.TextDecorations = TextDecorations.Strikethrough; break;
                case MdInlineKind.Code: (run.FontFamily, run.FontSize, run.Foreground, run.Background) = (Mono, size - 0.5, CodeText, InlineCodeBg); break;
                case MdInlineKind.Image when Picture(part, folder, size) is { } picture:
                    to.Add(new InlineUIContainer(picture) { BaselineAlignment = BaselineAlignment.Bottom });
                    continue;
                case MdInlineKind.Image when ProjectShots.IsShot(part.Url!):
                    (run.Text, run.Foreground, run.FontStyle) = ($"[{(part.Text.Length > 0 ? part.Text : "schermbeeld")}: niet meer bewaard]", Quiet, FontStyles.Italic);
                    break;
                case MdInlineKind.Link or MdInlineKind.Image when Target(part.Url!, folder) is { } target:
                    var link = new Hyperlink(run) { Foreground = LinkText, TextDecorations = null, Cursor = Cursors.Hand, ToolTip = target.File is null ? target.Url : target.File + "\nKlik: tonen in Verkenner" };
                    link.Click += (_, _) => Open(target);
                    to.Add(link);
                    continue;
            }
            to.Add(run);
        }
    }

    /// <summary>Where a link may go: a web page, or an existing file or folder. Anything else is shown as text.</summary>
    internal static (string? Url, string? File)? Target(string url, string? folder)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") return (u.AbsoluteUri, null);
        try
        {
            var path = Uri.UnescapeDataString(url.Split('#')[0]);
            path = System.Text.RegularExpressions.Regex.Replace(path, @"(?<=[^\\/:]):\d+(?:[-:]\d+)?$", ""); // App.cs:42
            if (path.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) path = path[8..];
            // Never a network path: only looking at it would sign in to that server.
            if (path.Length == 0 || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;
            if (!Path.IsPathFullyQualified(path) && folder is null) return null;
            var full = Path.GetFullPath(path, folder ?? @"C:\");
            return !full.StartsWith(@"\\", StringComparison.Ordinal) || (folder?.StartsWith(@"\\", StringComparison.Ordinal) ?? false)
                ? File.Exists(full) || Directory.Exists(full) ? (null, full) : null
                : null;
        }
        catch { return null; }
    }

    private static void Open((string? Url, string? File) target)
    {
        try
        {
            // A file is only pointed at: opening it could run it.
            if (target.File is { } file) Process.Start("explorer.exe", $"/select,\"{file}\"");
            else Process.Start(new ProcessStartInfo(target.Url!) { UseShellExecute = true });
        }
        catch (Exception ex) { VoxLog.Write("Link openen mislukt: " + ex.Message); }
    }
}
