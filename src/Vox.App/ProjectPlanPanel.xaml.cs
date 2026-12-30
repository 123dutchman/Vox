using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>
/// The plan of the conversation beside the chat: Claude ticks off its steps, the user can tick, change, add, move and cancel
/// them at any time. What the user changes reaches Claude by itself (<see cref="PlanSync"/>).
/// </summary>
public partial class ProjectPlanPanel : UserControl
{
    private VoxSession? _session;
    private string? _folder;
    private PlanBook _book = new();
    private bool _creating;      // "Nieuw plan" shows while there is a plan
    private bool _reading;       // the chat shows a conversation of Claude Code, which has no plan in Vox
    private bool _busy;
    private StepEditor? _editor; // the step being changed; stays open when Claude ticks off another one

    private static readonly Brush Subtle = Frozen(0xFF, 0xA0, 0xA4, 0xB0), Green = Frozen(0xFF, 0x6C, 0xCB, 0x7F), Yellow = Frozen(0xFF, 0xF5, 0xC4, 0x51);
    private static readonly Brush Normal = Frozen(0xFF, 0xE8, 0xE8, 0xEC), Dark = Frozen(0xFF, 0x19, 0x1A, 0x20);
    private static readonly Brush HoverBg = Frozen(0x14, 0xFF, 0xFF, 0xFF), DoingBg = Frozen(0x1E, 0xF5, 0xC4, 0x51), ActionsBg = Frozen(0xFF, 0x2F, 0x31, 0x3A);

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public event Action? CollapseRequested;
    /// <summary>The plan changed: the button in the title bar shows how far it is.</summary>
    public event Action? ProgressChanged;

    /// <summary>"3/7", or null without a plan.</summary>
    public string? Progress => !_reading && _book.Active is { TotalCount: > 0 } p ? $"{p.DoneCount}/{p.TotalCount}" : null;

    public ProjectPlanPanel()
    {
        InitializeComponent();
        CollapseButton.Click += (_, _) => CollapseRequested?.Invoke();
        NewPlanButton.Click += (_, _) => StartNew();
        EarlierButton.Click += (_, _) => ShowEarlier();
        PlanMenuButton.Click += (_, _) => ShowPlanMenu();
        TitleRow.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) EditTitle(); };
        TitleSave.Click += (_, _) => SaveTitle();
        TitleCancel.Click += (_, _) => CloseTitleEditor();
        TitleBox.PreviewKeyDown += (_, e) => Keys(e, SaveTitle, CloseTitleEditor);
        GoalBox.PreviewKeyDown += (_, e) => Keys(e, null, CloseTitleEditor);
        AddBox.TextChanged += (_, _) => AddHint.Visibility = AddBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddBox.PreviewKeyDown += (_, e) => Keys(e, AddStep, AddBox.Clear);
        AutomationProperties.SetName(AddBox, "Stap toevoegen");
        AutomationProperties.SetName(WishBox, "Wat wil je bereiken?");
        GoButton.Click += (_, _) => Go();
        AskButton.Click += (_, _) => _ = AskPlanAsync();
        OwnButton.Click += (_, _) => MakeOwn();
        NewCancel.Click += (_, _) => { _creating = false; Render(); };
        BackButton.Click += (_, _) => { _creating = false; Render(); };
        ProgressTrack.SizeChanged += (_, _) => ShowProgress();
    }

    public void Attach(VoxSession session)
    {
        _session = session;
        ProjectPlans.Changed += (folder, _) => Dispatcher.BeginInvoke(() =>
        {
            if (string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) Load();
        });
        session.ProjectTranscript.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (_busy != session.ProjectTranscript.Busy) { _busy = !_busy; Render(); }
        });
        // Another conversation: it has its own plan.
        session.ProjectTranscript.Reset += () => Dispatcher.BeginInvoke(StartOver);
        Reload();
    }

    /// <summary>The chat shows a conversation of Claude Code to read, or goes back to that of Vox.</summary>
    public void SetReading(bool reading)
    {
        if (_reading == reading) return;
        _reading = reading;
        Render();
        ProgressChanged?.Invoke();
    }

    /// <summary>The project may have changed.</summary>
    public void Reload()
    {
        var folder = _session?.ProjectFolder;
        if (_folder is not null && string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) return;
        StartOver();
    }

    private void StartOver()
    {
        _folder = _session?.ProjectFolder;
        _creating = false;
        _editor = null;
        CloseTitleEditor();
        AddBox.Clear();
        WishBox.Clear();
        NewStatus.Visibility = Visibility.Collapsed;
        Load();
    }

    private void Load()
    {
        var was = _book.ActiveId;
        _book = _session?.PlanPlace is { } place ? ProjectPlans.Load(place) : new();
        if (_book.ActiveId != was)
        {
            // Another plan, perhaps the one just asked for.
            _creating = false;
            CloseTitleEditor();
            WishBox.Clear();
            NewStatus.Visibility = Visibility.Collapsed;
        }
        Render();
        ProgressChanged?.Invoke();
    }

    /// <summary>A change by the user. Claude hears of it through the session.</summary>
    private void Change(Func<PlanBook, bool> change)
    {
        if (_session?.PlanPlace is not { } place) return;
        ShowError(ProjectPlans.Change(place, byUser: true, change));
    }

    private void ShowError(string? error)
    {
        ErrorText.Text = "Opslaan is niet gelukt: " + error;
        ErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        Load();
    }

    private void ChangeStep(string planId, string stepId, Action<ProjectPlan, PlanStep> change) => Change(book =>
    {
        // The plan on screen, not whichever Claude made the current one meanwhile.
        if (book.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan || plan.Step(stepId) is not { } step) return false;
        change(plan, step);
        return true;
    });

    // ================================================================== showing

    private void Render()
    {
        var plan = _book.Active;
        bool create = plan is null || _creating;
        ReadingText.Visibility = _reading ? Visibility.Visible : Visibility.Collapsed;
        bool back = !_reading && create && plan is not null; // a new plan next to the one that is there
        BackButton.Visibility = back ? Visibility.Visible : Visibility.Collapsed;
        HeaderIcon.Visibility = back ? Visibility.Collapsed : Visibility.Visible;
        HeaderText.Text = back ? "Nieuw plan" : "Plan";
        if (_reading)
        {
            PlanView.Visibility = NewView.Visibility = Visibility.Collapsed;
            NewPlanButton.IsEnabled = EarlierButton.IsEnabled = false;
            return;
        }
        PlanView.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
        NewView.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        NewView.IsEnabled = NewPlanButton.IsEnabled = _folder is not null;
        EarlierButton.IsEnabled = _book.Plans.Count > 0 || _folder is not null && ProjectPlans.Loose(_folder).Count > 0;
        NewCancel.Visibility = plan is null ? Visibility.Collapsed : Visibility.Visible;
        AskButton.IsEnabled = !_busy;
        AskButton.ToolTip = _busy ? "Claude is nog bezig; wacht tot hij klaar is." : null;
        ToolTipService.SetShowOnDisabled(AskButton, true);
        if (plan is null) return;

        TitleText.Text = plan.Title;
        GoalText.Text = plan.Goal;
        GoalText.Visibility = plan.Goal.Length > 0 && TitleRow.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        ShowProgress();

        if (_editor is not null && (_editor.PlanId != plan.Id || plan.Step(_editor.StepId) is null)) _editor = null;
        var focus = _editor is not null && _editor.Root.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
        StepList.Children.Clear();
        int number = 0;
        foreach (var step in plan.Steps)
        {
            bool counts = step.Status is not (PlanStatus.Cancelled or PlanStatus.Skipped);
            if (counts) number++;
            StepList.Children.Add(_editor?.StepId == step.Id ? _editor.Root : Row(plan, step, counts ? number : 0));
        }
        if (focus is not null) Keyboard.Focus(focus);

        bool open = plan.Steps.Any(s => s.IsOpen);
        StateText.Text = plan.Steps.Count == 0 ? "Vul hierboven de stappen in."
            : _busy && open ? "Claude is bezig. Wat je hier aanpast, krijgt hij meteen door."
            : !open ? "Alle stappen zijn afgehandeld."
            : plan.DoneCount > 0 || plan.Steps.Any(s => s.Status == PlanStatus.Doing) ? "Claude staat stil. Je aanpassingen neemt hij mee als hij verdergaat."
            : "Pas de stappen aan zoals je wilt en laat Claude dan beginnen.";
        GoButton.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        GoButton.IsEnabled = !_busy;
        GoText.Text = _busy ? "Bezig…" : plan.DoneCount > 0 || plan.Steps.Any(s => s.Status == PlanStatus.Doing) ? "Verdergaan" : "Beginnen";
    }

    private void ShowProgress()
    {
        if (_book.Active is not { } plan) return;
        ProgressText.Visibility = ProgressTrack.Visibility = plan.Steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        int total = plan.TotalCount, dropped = plan.Steps.Count - total;
        ProgressText.Text = $"{plan.DoneCount} van {total} klaar" + (dropped > 0 ? $" · {dropped} vervallen" : "");
        ProgressBar.Width = total == 0 ? 0 : ProgressTrack.ActualWidth * plan.DoneCount / total;
    }

    private FrameworkElement Row(ProjectPlan plan, PlanStep step, int number)
    {
        bool dropped = step.Status is PlanStatus.Cancelled or PlanStatus.Skipped;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var mark = new Button { Style = (Style)FindResource("IconButton"), Content = Mark(step.Status), Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Top, IsEnabled = !dropped };
        mark.ToolTip = step.Status == PlanStatus.Done ? "Klaar; klik om weer open te zetten" : dropped ? DroppedWord(step.Status) : (step.Status == PlanStatus.Doing ? "Claude is hiermee bezig" : "Nog te doen") + "; klik om af te vinken";
        ToolTipService.SetShowOnDisabled(mark, true);
        AutomationProperties.SetName(mark, (step.Status == PlanStatus.Done ? "Weer openzetten: " : "Afvinken: ") + step.Title);
        mark.Click += (_, _) => ChangeStep(plan.Id, step.Id, (_, s) => { s.Status = s.Status == PlanStatus.Done ? PlanStatus.Todo : PlanStatus.Done; if (s.Status == PlanStatus.Todo) s.Note = ""; });
        grid.Children.Add(mark);

        var text = new StackPanel { Margin = new Thickness(5, 4, 4, 5) };
        text.Children.Add(new TextBlock
        {
            Text = (number > 0 ? number + ". " : "") + step.Title, TextWrapping = TextWrapping.Wrap,
            Foreground = dropped || step.Status == PlanStatus.Done ? Subtle : Normal,
            FontWeight = step.Status == PlanStatus.Doing ? FontWeights.SemiBold : FontWeights.Normal,
            TextDecorations = dropped ? TextDecorations.Strikethrough : null,
        });
        void Small(string s, Brush brush) => text.Children.Add(new TextBlock { Text = s, FontSize = 12.5, Foreground = brush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        if (step.Detail.Length > 0 && step.IsOpen) Small(step.Detail, Subtle);
        if (dropped) Small(DroppedWord(step.Status) + (step.Note.Length > 0 ? ": " + step.Note : ""), Subtle);
        else if (step.Note.Length > 0) Small(step.Note, step.Status == PlanStatus.Done ? Green : Subtle);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // The buttons lie over the text while the mouse is on the step, so the text keeps the full width.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var actions = new Border { Background = ActionsBg, CornerRadius = new CornerRadius(13), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 1, 0), Child = buttons, Opacity = 0 };
        Button AddAction(string glyph, string tip, Action click)
        {
            var b = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, ToolTip = tip, Width = 26, Height = 26, FontSize = 12 };
            AutomationProperties.SetName(b, tip + ": " + step.Title);
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
            return b;
        }
        if (dropped) AddAction("\uE7A7", "Stap terugzetten", () => Restore(plan, step));
        else
        {
            AddAction("\uE70F", "Stap aanpassen", () => Edit(plan, step));
            if (step.IsOpen) AddAction("\uE711", "Stap annuleren", () => Cancel(plan, step));
        }
        Button? more = null;
        more = AddAction("\uE712", "Meer", () => Open(StepMenu(plan, step), more!));
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        var normal = step.Status == PlanStatus.Doing ? DoingBg : Brushes.Transparent;
        var row = new Border { Background = normal, CornerRadius = new CornerRadius(8), Padding = new Thickness(1), Margin = new Thickness(0, 0, 0, 2), Child = grid, Tag = step.Id };
        row.MouseEnter += (_, _) => { actions.Opacity = 1; if (step.Status != PlanStatus.Doing) row.Background = HoverBg; };
        row.MouseLeave += (_, _) => { actions.Opacity = 0; row.Background = normal; };
        row.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2 && !dropped) { e.Handled = true; Edit(plan, step); } };
        row.MouseRightButtonUp += (_, e) => { e.Handled = true; Open(StepMenu(plan, step), null); };
        return row;
    }

    private static string DroppedWord(PlanStatus s) => s == PlanStatus.Cancelled ? "Geannuleerd" : "Overgeslagen door Claude";

    private static UIElement Mark(PlanStatus status)
    {
        var icon = new TextBlock { FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1.5), BorderBrush = Subtle, Background = Brushes.Transparent };
        switch (status)
        {
            case PlanStatus.Doing:
                circle.BorderBrush = Yellow;
                circle.Child = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Yellow };
                break;
            case PlanStatus.Done:
                circle.BorderBrush = circle.Background = Green;
                icon.Text = "\uE73E";
                icon.Foreground = Dark;
                circle.Child = icon;
                break;
            case PlanStatus.Cancelled:
                icon.Text = "\uE711";
                icon.FontSize = 8;
                icon.Foreground = Subtle;
                circle.Child = icon;
                break;
            case PlanStatus.Skipped:
                circle.Child = new Border { Width = 8, Height = 1.5, Background = Subtle };
                break;
        }
        return circle;
    }

    // ================================================================== steps

    private void Cancel(ProjectPlan plan, PlanStep step) => ChangeStep(plan.Id, step.Id, (_, s) => { s.Status = PlanStatus.Cancelled; s.Note = ""; });

    private void Restore(ProjectPlan plan, PlanStep step) => ChangeStep(plan.Id, step.Id, (_, s) => { s.Status = PlanStatus.Todo; s.Note = ""; });

    private void Move(ProjectPlan plan, PlanStep step, int by) => ChangeStep(plan.Id, step.Id, (p, s) =>
    {
        int at = p.Steps.IndexOf(s), to = Math.Clamp(at + by, 0, p.Steps.Count - 1);
        p.Steps.RemoveAt(at);
        p.Steps.Insert(to, s);
    });

    private ContextMenu StepMenu(ProjectPlan plan, PlanStep step)
    {
        var menu = NewMenu();
        int at = plan.Steps.IndexOf(step);
        if (step.IsOpen) Item(menu, "Alleen deze stap nu doen", () => Send($"Voer nu alleen deze stap van het plan uit: “{step.Title}”. Stop daarna."), !_busy);
        if (step.Status is not (PlanStatus.Cancelled or PlanStatus.Skipped)) Item(menu, "Aanpassen", () => Edit(plan, step));
        Item(menu, "Omhoog", () => Move(plan, step, -1), at > 0);
        Item(menu, "Omlaag", () => Move(plan, step, 1), at < plan.Steps.Count - 1);
        Item(menu, "Nieuwe stap hieronder", () =>
        {
            string? added = null;
            ChangeStep(plan.Id, step.Id, (p, s) => added = p.Add("Nieuwe stap", after: s.Id).Id);
            if (_book.Active is { } now && now.Id == plan.Id && added is not null && now.Step(added) is { } fresh) Edit(now, fresh, isNew: true);
        });
        menu.Items.Add(new Separator());
        if (step.IsOpen) Item(menu, "Annuleren (blijft doorgestreept staan)", () => Cancel(plan, step));
        else if (step.Status != PlanStatus.Done) Item(menu, "Terugzetten", () => Restore(plan, step));
        Item(menu, "Verwijderen", () => ChangeStep(plan.Id, step.Id, (p, s) => p.Steps.Remove(s)));
        return menu;
    }

    /// <summary>With the font of the panel: a menu takes that of the button it opens under, and the icon font has no letters.</summary>
    private ContextMenu NewMenu() => new() { FontSize = 13.5, FontFamily = FontFamily };

    private static MenuItem Item(ItemsControl menu, object header, Action click, bool enabled = true)
    {
        var item = new MenuItem { Header = header is string s ? new TextBlock { Text = s, MaxWidth = 380, TextTrimming = TextTrimming.CharacterEllipsis } : header, IsEnabled = enabled };
        if (header is string name) AutomationProperties.SetName(item, name);
        item.Click += (_, _) => click();
        menu.Items.Add(item);
        return item;
    }

    private static void Open(ContextMenu menu, UIElement? under)
    {
        if (under is not null)
        {
            menu.PlacementTarget = under;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        }
        menu.IsOpen = true;
    }

    private void AddStep()
    {
        var text = AddBox.Text.Trim();
        if (text.Length == 0 || _book.Active is not { } plan) return;
        Change(book =>
        {
            if (book.Plans.FirstOrDefault(p => p.Id == plan.Id) is not { } now) return false;
            now.Add(text);
            return true;
        });
        if (ErrorText.Visibility == Visibility.Visible) return;
        AddBox.Clear();
        Later(() => AddBox.BringIntoView());
    }

    /// <summary>The fields of the step being changed, in the place of that step.</summary>
    private sealed class StepEditor(string planId, string stepId, FrameworkElement root)
    {
        public string PlanId => planId;
        public string StepId => stepId;
        public FrameworkElement Root => root;
    }

    /// <param name="isNew">Just added: giving up removes it again.</param>
    private void Edit(ProjectPlan plan, PlanStep step, bool isNew = false)
    {
        var title = new TextBox { Text = isNew ? "" : step.Title, TextWrapping = TextWrapping.Wrap, MaxHeight = 110 };
        var detail = new TextBox { Text = step.Detail, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 48, MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(title, "Wat moet er gebeuren?");
        AutomationProperties.SetName(detail, "Toelichting");
        TextBlock Label(string s, double top) => new() { Text = s, FontSize = 12.5, Foreground = Subtle, Margin = new Thickness(0, top, 0, 3) };
        var body = new StackPanel();
        body.Children.Add(Label("Wat moet er gebeuren?", 0));
        body.Children.Add(title);
        body.Children.Add(Label("Toelichting (optioneel)", 8));
        body.Children.Add(detail);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var save = new Button { Style = (Style)FindResource("ChatButton"), Content = "Opslaan" };
        var cancel = new Button { Style = (Style)FindResource("ChatButton"), Content = "Annuleren", Margin = new Thickness(6, 0, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);

        void Close(bool store)
        {
            _editor = null;
            var text = OneLine(title.Text);
            if (store && text.Length > 0) ChangeStep(plan.Id, step.Id, (_, s) => { s.Title = text; s.Detail = detail.Text.Trim(); });
            else if (isNew) ChangeStep(plan.Id, step.Id, (p, s) => p.Steps.Remove(s));
            else Render();
        }
        save.Click += (_, _) => Close(store: true);
        cancel.Click += (_, _) => Close(store: false);
        title.PreviewKeyDown += (_, e) => Keys(e, () => Close(store: true), () => Close(store: false));
        detail.PreviewKeyDown += (_, e) => Keys(e, null, () => Close(store: false));

        _editor = new(plan.Id, step.Id, new Border
        {
            Background = HoverBg, BorderBrush = Frozen(0x30, 0xFF, 0xFF, 0xFF), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 10), Margin = new Thickness(0, 2, 0, 6), Child = body, Tag = step.Id,
        });
        Render();
        Later(() => { title.Focus(); Keyboard.Focus(title); title.CaretIndex = title.Text.Length; });
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void Keys(KeyEventArgs e, Action? enter, Action escape)
    {
        if (e.Key == Key.Escape) { e.Handled = true; escape(); }
        else if (e.Key == Key.Enter && enter is not null) { e.Handled = true; enter(); }
    }

    private void Later(Action a) => Dispatcher.BeginInvoke(a, DispatcherPriority.Input);

    // ================================================================== the plan itself

    private void EditTitle()
    {
        if (_book.Active is not { } plan) return;
        TitleBox.Text = plan.Title;
        GoalBox.Text = plan.Goal;
        TitleRow.Visibility = GoalText.Visibility = Visibility.Collapsed;
        TitleEditor.Visibility = Visibility.Visible;
        Later(() => { TitleBox.Focus(); Keyboard.Focus(TitleBox); TitleBox.SelectAll(); });
    }

    private void CloseTitleEditor()
    {
        TitleEditor.Visibility = Visibility.Collapsed;
        TitleRow.Visibility = Visibility.Visible;
        GoalText.Visibility = GoalText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveTitle()
    {
        var title = OneLine(TitleBox.Text);
        var goal = GoalBox.Text.Trim();
        if (title.Length == 0 || _book.Active is not { } plan) return;
        CloseTitleEditor();
        Change(book =>
        {
            if (book.Plans.FirstOrDefault(p => p.Id == plan.Id) is not { } now) return false;
            (now.Title, now.Goal) = (title, goal);
            return true;
        });
    }

    private void ShowPlanMenu()
    {
        if (_book.Active is not { } plan) return;
        var menu = NewMenu();
        Item(menu, "Naam en doel aanpassen", EditTitle);
        Item(menu, "Plan verwijderen…", () =>
        {
            if (MessageBox.Show(Window.GetWindow(this), $"Plan “{plan.Title}” met {plan.Steps.Count} {(plan.Steps.Count == 1 ? "stap" : "stappen")} verwijderen? Dit kan niet ongedaan worden gemaakt. Wat Claude al gedaan heeft, blijft staan.", "Vox",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            Change(book =>
            {
                book.Plans.RemoveAll(p => p.Id == plan.Id);
                if (book.ActiveId == plan.Id) book.ActiveId = null;
                return true;
            });
        });
        Open(menu, PlanMenuButton);
    }

    private void ShowEarlier()
    {
        var menu = NewMenu();
        static string Line(ProjectPlan plan) => $"{plan.Title}  —  {plan.DoneCount} van {plan.TotalCount} klaar, {When.Short(plan.UpdatedUtc)}";
        foreach (var plan in _book.Plans.OrderByDescending(p => p.UpdatedUtc))
        {
            var id = plan.Id;
            Item(menu, Line(plan), () =>
            {
                _creating = false;
                Change(book =>
                {
                    if (book.ActiveId == id || book.Plans.All(p => p.Id != id)) return false;
                    book.ActiveId = id;
                    return true;
                });
            }).IsChecked = id == _book.ActiveId;
        }
        var loose = _folder is null ? [] : ProjectPlans.Loose(_folder);
        if (loose.Count > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            Item(menu, "Hoort nog bij geen gesprek; klik om hier te gebruiken:", () => { }, enabled: false);
            foreach (var plan in loose)
                Item(menu, Line(plan), () => { if (_session?.PlanPlace is { } place) ShowError(ProjectPlans.Adopt(place, plan.Id)); });
        }
        Open(menu, EarlierButton);
    }

    private void StartNew()
    {
        _creating = _book.Active is not null;
        NewStatus.Visibility = Visibility.Collapsed;
        Render();
        Later(() => { WishBox.Focus(); Keyboard.Focus(WishBox); });
    }

    private void MakeOwn()
    {
        var title = OneLine(WishBox.Text);
        if (title.Length == 0) { AskForWish(); return; }
        Change(book => { book.Start(new ProjectPlan { Title = title }); return true; });
        Later(() => { AddBox.Focus(); Keyboard.Focus(AddBox); });
    }

    private void AskForWish()
    {
        NewStatus.Text = "Vul eerst in wat je wilt bereiken.";
        NewStatus.Visibility = Visibility.Visible;
        WishBox.Focus();
    }

    private async Task AskPlanAsync()
    {
        var wish = WishBox.Text.Trim();
        if (wish.Length == 0) { AskForWish(); return; }
        if (_session is null || _session.ProjectTranscript.Busy) return;
        NewStatus.Text = "Claude maakt het plan. Het verschijnt hier zodra het klaar is.";
        NewStatus.Visibility = Visibility.Visible;
        bool instead = _book.Active is { IsFinished: false, Steps.Count: > 0 };
        await SendAsync($"Maak een {(instead ? "nieuw plan, in plaats van het huidige," : "plan")} voor: {wish}\n\nVoer nog niets uit.");
    }

    private void Go()
    {
        if (_book.Active is not { } plan) return;
        Send(GoText.Text == "Verdergaan" ? $"Ga verder met het plan “{plan.Title}”." : $"Voer het plan “{plan.Title}” uit.");
    }

    private void Send(string text) => _ = SendAsync(text);

    private async Task SendAsync(string text)
    {
        if (_session is null || _session.ProjectTranscript.Busy) return;
        try { await _session.SendTextAsync(text); }
        catch (Exception ex)
        {
            VoxLog.Write("Verzoek over het plan mislukt: " + ex.Message);
            NewStatus.Text = ErrorText.Text = "Starten is niet gelukt: " + ex.Message;
            NewStatus.Visibility = ErrorText.Visibility = Visibility.Visible;
        }
    }
}
