using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Core.Claude;
using Vox.Shared;

namespace Vox.App;

/// <summary>The end of a turn as Claude Code shows it: a card with the changed files, and Claude's question with buttons.</summary>
public partial class ProjectChatWindow
{
    private static readonly Brush CardBg = new SolidColorBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CardLine = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PrimaryText = new SolidColorBrush(Color.FromRgb(0x19, 0x1A, 0x20));
    private const int FilesFirstShown = 3;

    // ================================================================== changed files

    private FrameworkElement FilesCard(ProjectEntry card)
    {
        var files = card.Files ?? [];
        var panel = new StackPanel();
        var rows = new List<Expander>();

        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        title.Inlines.Add(new Run(files.Count == 1 ? "1 bestand gewijzigd  " : $"{files.Count} bestanden gewijzigd  ") { FontWeight = FontWeights.SemiBold });
        title.Inlines.Add(new Run($"+{files.Sum(f => f.Added):N0} ") { Foreground = Green, FontSize = CodeSize });
        title.Inlines.Add(new Run($"−{files.Sum(f => f.Removed):N0}") { Foreground = Red, FontSize = CodeSize });
        title.ToolTip = "Wat Claude met zijn eigen bewerkingen veranderde. Wijzigingen door een opdracht (zoals een script of git) staan hier niet bij.";

        var view = new Button { Style = (Style)FindResource("ChatButton"), Content = "Bekijk wijzigingen", Margin = new Thickness(8, 0, 0, 0) };
        var header = new DockPanel { Margin = new Thickness(14, 10, 10, 10), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.Children.Add(view);
        bool open = files.Any(f => !card.Undone.Contains(f.Path));
        if (_view is null) // a conversation of the Claude Code app is only read here
        {
            var undo = new Button
            {
                Style = (Style)FindResource("ChatButton"), Content = open ? "Ongedaan maken" : "Ongedaan gemaakt", IsEnabled = open, Opacity = open ? 1 : 0.5, Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "Zet deze bestanden terug zoals ze voor deze beurt waren. Zijn die regels daarna nog gewijzigd, dan blijft dat bestand zoals het is.",
            };
            undo.Click += async (_, _) => await UndoAsync(card, undo);
            buttons.Children.Add(undo);
        }
        header.Children.Add(buttons);
        header.Children.Add(title);
        panel.Children.Add(header);

        void AddRows(IEnumerable<TurnFile> some)
        {
            foreach (var f in some)
            {
                var row = FileRow(f, card.Undone.Contains(f.Path));
                rows.Add(row);
                panel.Children.Add(new Border { BorderBrush = CardLine, BorderThickness = new Thickness(0, 1, 0, 0), Child = row });
            }
        }
        // One more row is shorter than a button that shows it.
        int first = files.Count <= FilesFirstShown + 1 ? files.Count : FilesFirstShown;
        AddRows(files.Take(first));
        Button? more = null;
        void ShowAll()
        {
            if (more is null) return;
            panel.Children.Remove(more);
            more = null;
            AddRows(files.Skip(first));
        }
        if (files.Count > first)
        {
            more = new Button { Style = (Style)FindResource("ChatButton"), Content = $"Toon {files.Count - first} meer", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(14, 8, 0, 10) };
            more.Click += (_, _) => ShowAll();
            panel.Children.Add(more);
        }
        view.Click += (_, _) =>
        {
            bool expand = rows.Any(r => !r.IsExpanded) || more is not null;
            if (expand && files.Count <= 30) ShowAll(); // more than that at once would only be slow
            foreach (var r in rows) r.IsExpanded = expand;
            view.Content = expand ? "Verberg wijzigingen" : "Bekijk wijzigingen";
        };
        return new Border { Background = CardBg, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 10, 0, 6), Child = panel };
    }

    private Expander FileRow(TurnFile f, bool undone)
    {
        var relative = Relative(f.Path);
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new TextBlock { FontSize = StepSize, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        name.Inlines.Add(new Run(Path.GetFileName(f.Path)));
        if (Path.GetDirectoryName(relative) is { Length: > 0 } dir) name.Inlines.Add(new Run("  " + dir) { Foreground = Subtle, FontSize = SmallSize });
        if (undone) { name.TextDecorations = TextDecorations.Strikethrough; name.Opacity = 0.6; }
        grid.Children.Add(name);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
        Grid.SetColumn(right, 1);
        if (f.Created) right.Children.Add(new TextBlock { Text = "A", Foreground = Green, FontFamily = Mono, FontSize = SmallSize, Margin = new Thickness(0, 0, 8, 0), ToolTip = "Nieuw bestand" });
        right.Children.Add(ChangeBar(f.Added, f.Removed));
        grid.Children.Add(right);

        var row = new Expander { Style = (Style)FindResource("QuietExpander"), Header = grid, Margin = new Thickness(4, 1, 4, 1), Padding = new Thickness(10, 6, 6, 6) };
        grid.ToolTip = $"{f.Path}\n+{f.Added} −{f.Removed}";
        // The diffs are made when the row opens: a big turn has thousands of lines.
        row.Expanded += (_, _) =>
        {
            if (row.Content is not null) return;
            var body = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
            foreach (var step in f.Steps)
                if (step.Diff is { Count: > 0 } diff) body.Children.Add(Diff(diff));
            if (body.Children.Count == 0) body.Children.Add(new TextBlock { Text = "Van deze wijziging zijn geen regels bekend.", Foreground = Subtle, FontSize = SmallSize });
            row.Content = body;
        };
        return row;
    }

    /// <summary>Five blocks, green for added and red for removed, in proportion.</summary>
    private static StackPanel ChangeBar(int added, int removed)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        int total = added + removed;
        int used = total == 0 ? 0 : Math.Min(5, total);
        int green = total == 0 ? 0 : (int)Math.Round(used * added / (double)total);
        if (added > 0 && green == 0) green = 1;
        if (removed > 0 && green == used && used > 1) green = used - 1;
        for (int i = 0; i < 5; i++)
            bar.Children.Add(new Border { Width = 6, Height = 8, CornerRadius = new CornerRadius(1), Margin = new Thickness(1, 0, 0, 0), Background = i < green ? Green : i < used ? Red : CardLine });
        return bar;
    }

    private async Task UndoAsync(ProjectEntry card, Button button)
    {
        if (_live.Busy) { Notice(BusyNotice); return; }
        var open = (card.Files ?? []).Where(f => !card.Undone.Contains(f.Path)).ToList();
        if (open.Count == 0) return;
        const int named = 8;
        var names = string.Join("\n", open.Take(named).Select(f => "• " + Relative(f.Path) + (f.Created ? "  (nieuw: gaat naar de prullenbak)" : ""))) + (open.Count > named ? $"\n… en {open.Count - named} meer" : "");
        var answer = MessageBox.Show(this,
            $"De wijzigingen van deze beurt ongedaan maken?\n\n{names}\n\nZijn dezelfde regels daarna nog gewijzigd, dan blijft dat bestand zoals het is. Wat een opdracht (zoals een script) veranderde, komt niet terug.",
            "Vox", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes || _live.Busy) return;
        button.IsEnabled = false;
        try
        {
            var left = (await Task.Run(() => _live.UndoFiles(card))).Where(r => r.Problem is not null).ToList();
            if (left.Count > 0)
                Notice((left.Count == open.Count ? "Er is niets teruggezet.\n\n" : "De rest is teruggezet, maar deze bestanden niet:\n\n")
                    + string.Join("\n", left.Take(10).Select(r => $"• {Relative(r.Path)}: {r.Problem}")) + (left.Count > 10 ? $"\n… en {left.Count - 10} meer" : ""));
        }
        catch (Exception ex)
        {
            VoxLog.Write("Ongedaan maken mislukt: " + ex.Message);
            Notice("Ongedaan maken lukte niet: " + ex.Message);
        }
        finally { if (card.Undone.Count < (card.Files?.Count ?? 0)) button.IsEnabled = true; }
    }

    // ================================================================== Claude's question

    private NextStep? _asked;

    private void AttachNext()
    {
        NextClose.Click += (_, _) => _transcript.HideNext();
        PreviewKeyDown += (_, e) =>
        {
            // Ctrl+Enter gives the recommended answer, unless the user is typing one.
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control || _asked is not { Choices.Count: > 0 } asked || InputBox.Text.Trim().Length > 0) return;
            e.Handled = true;
            _ = AnswerAsync(asked, asked.Choices[0]);
        };
    }

    private void UpdateNext()
    {
        var next = _transcript.Next;
        if (ReferenceEquals(next, _asked)) return;
        _asked = next;
        NextCard.Visibility = next is null ? Visibility.Collapsed : Visibility.Visible;
        NextButtons.Children.Clear();
        if (next is null) return;
        NextRecap.Text = Markdown.Plain(next.Recap);
        NextRecap.Visibility = next.Recap.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextQuestion.Text = Markdown.Plain(next.Question);
        for (int i = 0; i < next.Choices.Count; i++)
        {
            var choice = next.Choices[i];
            var button = new Button { Style = (Style)FindResource(i == 0 ? "PrimaryChoice" : "ChatButton"), Margin = new Thickness(0, 0, 8, 4), ToolTip = i == 0 ? "Ctrl+Enter" : null };
            button.Content = new TextBlock { Text = choice, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320, Foreground = i == 0 ? PrimaryText : Brushes.White };
            button.Click += (_, _) => _ = AnswerAsync(next, choice);
            NextButtons.Children.Add(button);
        }
        NextButtons.Visibility = next.Choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _answering;

    private async Task AnswerAsync(NextStep asked, string choice)
    {
        if (_answering || !ReferenceEquals(asked, _asked)) return; // a double click, or the question is gone
        _answering = true;
        try { await SendAsync(choice); }
        finally { _answering = false; }
    }
}
