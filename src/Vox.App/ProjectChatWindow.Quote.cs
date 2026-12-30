using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>
/// Quoting: text selected in the conversation (a request, an answer, thinking, code) gets a button next to it that puts
/// it as a quote in the input box. The button lies in this window, not in a popup of its own: Vox's screenshots and
/// clicks treat it as part of the chat.
/// </summary>
public partial class ProjectChatWindow
{
    private TextBoxBase? _selecting; // where the selection changed last, since the mouse went down
    private TextBoxBase? _quoteFrom; // what the button is shown for

    private void AttachQuote()
    {
        // Text boxes handle the mouse themselves: listen to handled events too.
        EntriesPanel.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => OfferQuoteSoon()), handledEventsToo: true);
        EntriesPanel.AddHandler(KeyUpEvent, new KeyEventHandler((_, _) => OfferQuoteSoon()), handledEventsToo: true);
        EntriesPanel.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => { _selecting = null; HideQuote(); }), handledEventsToo: true);
        EntriesPanel.AddHandler(TextBoxBase.SelectionChangedEvent, new RoutedEventHandler((_, e) =>
        {
            _selecting = e.OriginalSource as TextBoxBase;
            if (_selecting == _quoteFrom && _quoteFrom is not null && SelectedText(_quoteFrom).Length == 0) HideQuote();
        }), handledEventsToo: true);
        Scroll.ScrollChanged += (_, _) => PlaceQuote(); // new steps of Claude move the text; the button goes along
        Scroll.SizeChanged += (_, _) => PlaceQuote();
        QuoteButton.Click += (_, _) => QuoteSelection();
    }

    private void OfferQuoteSoon() => Dispatcher.BeginInvoke(() =>
    {
        if (_selecting is { } box && EntriesPanel.IsAncestorOf(box)) OfferQuote(box);
    }, DispatcherPriority.Input);

    private void OfferQuote(TextBoxBase box)
    {
        // Not while a request is being changed: that box is typed in.
        if (!box.IsReadOnly || QuotedText.Quote(SelectedText(box)).Length == 0) { HideQuote(); return; }
        _quoteFrom = box;
        PlaceQuote();
    }

    private void HideQuote()
    {
        _quoteFrom = null;
        QuoteBar.Visibility = Visibility.Collapsed;
    }

    private void QuoteSelection()
    {
        if (_quoteFrom is not { } box) return;
        var text = SelectedText(box);
        HideQuote();
        InputBox.Text = QuotedText.AddTo(InputBox.Text, text);
        Activate();
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
        InputBox.ScrollToEnd();
    }

    private static string SelectedText(TextBoxBase box) => box switch
    {
        RichTextBox rich => rich.Selection.Text,
        TextBox text => text.SelectedText,
        _ => "",
    };

    /// <summary>Above the start of the selection; under its end when there is no room above. Out of sight while the selection is.</summary>
    private void PlaceQuote()
    {
        if (_quoteFrom is not { } box) return;
        if (!EntriesPanel.IsAncestorOf(box)) { HideQuote(); return; } // its message was drawn again
        var (start, end) = box switch
        {
            RichTextBox rich => (rich.Selection.Start.GetCharacterRect(LogicalDirection.Forward), rich.Selection.End.GetCharacterRect(LogicalDirection.Backward)),
            TextBox text => (text.GetRectFromCharacterIndex(text.SelectionStart), text.GetRectFromCharacterIndex(text.SelectionStart + text.SelectionLength)),
            _ => (Rect.Empty, Rect.Empty),
        };
        if (start.IsEmpty || end.IsEmpty) { HideQuote(); return; }
        var toLayer = box.TransformToVisual(QuoteLayer);
        (start, end) = (toLayer.TransformBounds(start), toLayer.TransformBounds(end));
        if (end.Bottom < 0 || start.Top > QuoteLayer.ActualHeight) { QuoteBar.Visibility = Visibility.Hidden; return; }

        QuoteBar.Visibility = Visibility.Visible;
        QuoteBar.UpdateLayout();
        double width = QuoteBar.ActualWidth, height = QuoteBar.ActualHeight, gap = 4;
        double top = start.Top - height - gap;
        if (top < 0) top = end.Bottom + gap;
        Canvas.SetTop(QuoteBar, Math.Clamp(top, 0, Math.Max(0, QuoteLayer.ActualHeight - height)));
        Canvas.SetLeft(QuoteBar, Math.Clamp(start.Left, 0, Math.Max(0, QuoteLayer.ActualWidth - width)));
    }

    /// <summary>The text of a request, with what the user quoted shown as a quote.</summary>
    private static FrameworkElement RequestText(string text)
    {
        var parts = QuotedText.Parts(text);
        if (parts.All(p => !p.Quoted)) return Selectable(text);
        var panel = new StackPanel();
        foreach (var (quoted, part) in parts)
        {
            var box = Selectable(part);
            double above = panel.Children.Count > 0 ? 8 : 0;
            if (!quoted) { box.Margin = new Thickness(0, above, 0, 0); panel.Children.Add(box); continue; }
            box.Foreground = Subtle;
            panel.Children.Add(new Border { BorderBrush = Subtle, BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(8, 0, 0, 0), Margin = new Thickness(0, above, 0, 0), Child = box });
        }
        return panel;
    }
}
