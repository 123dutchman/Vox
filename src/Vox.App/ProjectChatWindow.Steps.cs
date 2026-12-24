using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>
/// The steps between two answers. While Claude works they are all visible; once he says something (or stops) they fold
/// into one line that opens again with a click, like Claude Code does.
/// </summary>
public partial class ProjectChatWindow
{
    private sealed class StepGroup
    {
        public readonly List<ProjectEntry> Entries = [];
        public readonly StackPanel Root = new();
        public readonly StackPanel Steps = new();
        public readonly Border Body;
        /// <summary>The line the steps are folded under; null while they are still shown as they come.</summary>
        public Expander? Line;
        /// <summary>The steps have their views; those of a folded group are made when it opens.</summary>
        public bool Built = true;

        public StepGroup() => Root.Children.Add(Body = new Border { Child = Steps });
    }

    /// <summary>The group at the end of the conversation; null once something else came after it.</summary>
    private StepGroup? _steps;
    private readonly Dictionary<string, StepGroup> _groups = [];

    private void AddStep(StepGroup g, ProjectEntry e)
    {
        g.Entries.Add(e);
        _groups[e.Id] = g;
        if (g.Built) BuildStep(g, e);
        if (g.Line is not null) UpdateLine(g);
    }

    private void BuildStep(StepGroup g, ProjectEntry e)
    {
        var view = Build(e);
        _views[e.Id] = view;
        g.Steps.Children.Add(view);
    }

    /// <summary>Folds the steps into one line.</summary>
    /// <param name="open">The steps stay visible under the line.</param>
    private void Fold(StepGroup g, bool open = false)
    {
        if (g.Line is not null || !ProjectSteps.CanFold(g.Entries)) return;
        g.Line = new Expander { Style = (Style)FindResource("QuietExpander"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-8, 2, 0, 2), IsExpanded = open, ToolTip = "Klik om de stappen te tonen of te verbergen" };
        UpdateLine(g);
        g.Root.Children.Insert(0, g.Line);
        g.Body.BorderBrush = CardLine;
        g.Body.BorderThickness = new Thickness(1, 0, 0, 0);
        g.Body.Margin = new Thickness(4, 0, 0, 6);
        g.Body.Padding = new Thickness(14, 0, 0, 0);
        if (!open)
        {
            // Made again when the line opens: a long conversation has thousands of steps.
            g.Body.Visibility = Visibility.Collapsed;
            g.Steps.Children.Clear();
            foreach (var e in g.Entries) _views.Remove(e.Id);
            g.Built = false;
        }
        g.Line.Expanded += (_, _) =>
        {
            if (!g.Built)
            {
                g.Built = true;
                foreach (var e in g.Entries) BuildStep(g, e);
            }
            g.Body.Visibility = Visibility.Visible;
        };
        g.Line.Collapsed += (_, _) => g.Body.Visibility = Visibility.Collapsed;
    }

    private static void UpdateLine(StepGroup g)
    {
        var text = new TextBlock { Foreground = Subtle, FontSize = StepSize, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines.Add(new Run(ProjectSteps.Summary(g.Entries)));
        if (ProjectSteps.Failed(g.Entries) is > 0 and var failed) text.Inlines.Add(new Run($"  · {failed} mislukt") { Foreground = Red, FontSize = SmallSize });
        g.Line!.Header = text;
    }

    /// <summary>Folds the last steps, unless the user scrolled back and is reading one of them.</summary>
    private void FoldLast(bool atEnd)
    {
        if (_steps is { } g) Fold(g, open: !atEnd && g.Steps.Children.OfType<Expander>().Any(x => x.IsExpanded));
    }

    /// <summary>The views for a part of the conversation, with the steps in it folded.</summary>
    /// <param name="end">This is the end of the conversation: new steps join the last ones, which stay visible while Claude works.</param>
    private List<FrameworkElement> BuildPart(IEnumerable<ProjectEntry> entries, bool end)
    {
        bool live = end && _transcript.Busy;
        var views = new List<FrameworkElement>();
        var groups = new List<StepGroup>();
        StepGroup? last = null;
        foreach (var e in entries)
        {
            if (ProjectSteps.IsStep(e))
            {
                if (last is null)
                {
                    groups.Add(last = new StepGroup { Built = false });
                    views.Add(last.Root);
                }
                AddStep(last, e);
                continue;
            }
            last = null;
            views.Add(_views[e.Id] = Build(e));
        }
        foreach (var g in groups)
        {
            // Very many steps at once would freeze the window: those start folded, also while Claude works.
            if (!(live && g == last && g.Entries.Count <= FirstShown)) Fold(g);
            if (g.Line is not null) continue;
            g.Built = true;
            foreach (var e in g.Entries) BuildStep(g, e);
        }
        if (end) _steps = last;
        return views;
    }
}
