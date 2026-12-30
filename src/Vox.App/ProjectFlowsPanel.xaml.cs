using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>
/// The flows of the project chat window: happy and unhappy test flows the user sets up (name, description, kind,
/// steps with an optional check, end goal) and starts with play. Claude walks through a flow in the running app with
/// Vox's screen tools; moving the mouse stops it, like any work of Vox on the screen.
/// </summary>
public partial class ProjectFlowsPanel : UserControl
{
    private VoxSession? _session;
    private VoxSettings? _settings;
    private string? _folder;
    private List<ProjectFlow> _flows = [];
    private ProjectFlow? _editing;          // a copy while editing (null: the list shows)
    private string _opened = "";            // the flow as it was when the editor opened, to notice changes
    private string? _running;               // id of the flow Claude is walking through
    private DateTime _runStartUtc;          // live entries from this moment on belong to the run
    private bool _runSawBusy;
    private string? _generating;            // id of the flow whose steps Claude is working out
    private DateTime _generateStartUtc;
    private bool _generateSawBusy;

    private static readonly Brush HappyBrush = new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x7F));
    private static readonly Brush UnhappyBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0xA3, 0x5B));
    private static readonly Brush Subtle = new SolidColorBrush(Color.FromRgb(0xA0, 0xA4, 0xB0));
    private static readonly Brush CardBg = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CardBorder = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

    /// <summary>The user collapses the panel.</summary>
    public event Action? CollapseRequested;

    public ProjectFlowsPanel()
    {
        InitializeComponent();
        AddButton.Click += (_, _) => Edit(new ProjectFlow { Steps = [new FlowStep()] }, isNew: true);
        CollapseButton.Click += (_, _) => CollapseRequested?.Invoke();
        AddStepButton.Click += (_, _) =>
        {
            if (_editing is null) return;
            ReadEditor();
            _editing.Steps.Add(new FlowStep());
            BuildSteps(focusLast: true);
        };
        SaveButton.Click += (_, _) => SaveEditor(run: false);
        SaveRunButton.Click += (_, _) => SaveEditor(run: true);
        CancelButton.Click += (_, _) => ShowList();
        BackButton.Click += (_, _) => Back();
        GenerateButton.Click += (_, _) => _ = GenerateAsync();
        _askSave = text => MessageBox.Show(Window.GetWindow(this), text, "Vox", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
    }

    public void Attach(VoxSession session, VoxSettings settings)
    {
        _session = session;
        _settings = settings;
        session.ProjectTranscript.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            try { OnTranscriptState(); }
            catch (Exception ex) { VoxLog.Write("Flowpaneel bijwerken mislukt: " + ex.Message); }
        });
        // (Another conversation was loaded: a running flow or generation keeps going; its entries are found by time.)
        session.ProjectTranscript.Reset += () => Dispatcher.BeginInvoke(() => { UpdateGenerate(); RenderList(); });
        // Claude saved a flow himself, or its outcome. (An open editor works on a copy and stays.)
        ProjectFlows.Changed += folder => Dispatcher.BeginInvoke(() =>
        {
            if (_folder is null || !string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) return;
            _flows = ProjectFlows.Load(_folder);
            RenderList();
        });
        Reload();
    }

    /// <summary>The project (or the choice "alleen het project / hele computer") may have changed.</summary>
    public void Reload()
    {
        var folder = _session?.ProjectFolder;
        if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase))
        {
            _folder = folder;
            _flows = folder is null ? [] : ProjectFlows.Load(folder);
            _running = null;
            _generating = null;
            ShowList();
        }
        UpdateHint();
        RenderList();
    }

    private void UpdateHint()
    {
        var stop = _settings?.StopOnMouseMove == true ? "Beweeg de muis terwijl Claude klikt of typt om een flow te onderbreken." : "Stoppen kan met de noodstop.";
        ScopeHint.Text = _settings?.ProjectTestOwnWindowsOnly == true
            ? stop + " Claude bedient nu alleen het project: draait je app in een browser, kies dan bovenin \"Hele computer\"."
            : stop;
    }

    // ================================================================== list

    private void ShowList()
    {
        _editing = null;
        ShowHeader("Flows", back: false);
        EditorView.Visibility = Visibility.Collapsed;
        ListView.Visibility = Visibility.Visible;
        AddButton.IsEnabled = _folder is not null;
        RenderList();
    }

    /// <summary>The header stays in view while scrolling: in the editor it has the way back.</summary>
    private void ShowHeader(string title, bool back)
    {
        HeaderText.Text = title;
        BackButton.Visibility = back ? Visibility.Visible : Visibility.Collapsed;
        HeaderIcon.Visibility = AddButton.Visibility = back ? Visibility.Collapsed : Visibility.Visible; // + would throw away what is being edited
    }

    private Func<string, MessageBoxResult> _askSave = _ => MessageBoxResult.Cancel;

    /// <summary>Back to the list; "Annuleren" at the bottom drops changes, here Vox asks first.</summary>
    private void Back()
    {
        if (_editing is null) { ShowList(); return; }
        ReadEditor();
        if (Snapshot(_editing) != _opened)
        {
            var name = _editing.Name.Trim();
            var answer = _askSave(name.Length > 0 ? $"Wijzigingen in \"{name}\" opslaan?" : "Deze flow opslaan?");
            if (answer == MessageBoxResult.Yes) { SaveEditor(run: false); return; }
            if (answer != MessageBoxResult.No) return;
        }
        ShowList();
    }

    private static string Snapshot(ProjectFlow flow) => System.Text.Json.JsonSerializer.Serialize(flow);

    private void RenderList()
    {
        FlowList.Children.Clear();
        EmptyText.Visibility = _editing is null && _flows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool busy = _session?.ProjectTranscript.Busy == true;
        foreach (var flow in _flows) FlowList.Children.Add(FlowRow(flow, busy));
    }

    private FrameworkElement FlowRow(ProjectFlow flow, bool busy)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        bool running = flow.Id == _running;
        bool generating = flow.Id == _generating;
        bool noSteps = flow.Steps.Count == 0;
        var play = IconButton(running ? "\uE71A" : "\uE768", running ? "Claude doorloopt deze flow; druk op stop om te onderbreken" : "Flow starten");
        play.Foreground = running ? new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A)) : HappyBrush;
        play.IsEnabled = running || (!busy && !noSteps && !generating);
        if (!play.IsEnabled)
        {
            play.ToolTip = busy ? "Claude is nog bezig; wacht tot hij klaar is." : "Deze flow heeft nog geen stappen.";
            play.Opacity = 0.35;
            ToolTipService.SetShowOnDisabled(play, true);
        }
        play.Click += (_, _) =>
        {
            if (flow.Id == _running) _session?.EmergencyStop();
            else _ = RunAsync(flow);
        };
        grid.Children.Add(play);

        var text = new StackPanel { Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = flow.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var sub = new TextBlock { FontSize = 12.5, Foreground = Subtle, TextTrimming = TextTrimming.CharacterEllipsis };
        sub.Inlines.Add(new System.Windows.Documents.Run(flow.Kind == FlowKind.Happy ? "happy" : "unhappy") { Foreground = flow.Kind == FlowKind.Happy ? HappyBrush : UnhappyBrush });
        sub.Inlines.Add(new System.Windows.Documents.Run($" · {flow.Steps.Count} {(flow.Steps.Count == 1 ? "stap" : "stappen")}"));
        if (generating) sub.Inlines.Add(new System.Windows.Documents.Run(" · genereren…") { Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xC4, 0x51)) });
        else if (running) sub.Inlines.Add(new System.Windows.Documents.Run(" · bezig…") { Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xC4, 0x51)) });
        else if (flow.LastOutcome != FlowOutcome.None)
        {
            var (label, brush) = flow.LastOutcome switch
            {
                FlowOutcome.Passed => ("✓ geslaagd", HappyBrush),
                FlowOutcome.Failed => ("✗ mislukt", new SolidColorBrush(Color.FromRgb(0xFF, 0x7B, 0x7B))),
                FlowOutcome.Stopped => ("onderbroken", Subtle),
                _ => ("uitslag onduidelijk", Subtle),
            };
            sub.Inlines.Add(new System.Windows.Documents.Run(" · " + label) { Foreground = brush });
            if (flow.LastRunUtc is { } at) sub.Inlines.Add(new System.Windows.Documents.Run(" " + When(at)));
        }
        text.Children.Add(sub);
        if (flow.Description.Length > 0) text.ToolTip = flow.Description;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var edit = IconButton("\uE70F", "Bewerken");
        edit.IsEnabled = !running && !generating;
        edit.Click += (_, _) => Edit(flow.Copy(), isNew: false);
        var delete = IconButton("\uE74D", "Verwijderen");
        delete.IsEnabled = !running && !generating;
        delete.Click += (_, _) =>
        {
            if (MessageBox.Show(Window.GetWindow(this), $"Flow \"{flow.Name}\" verwijderen?", "Vox", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _flows.RemoveAll(f => f.Id == flow.Id);
            Save();
            RenderList();
        };
        actions.Children.Add(edit);
        actions.Children.Add(delete);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        var card = new Border
        {
            Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 5, 2, 5), Margin = new Thickness(0, 0, 0, 6), Child = grid,
        };
        card.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2 && !running && !generating) Edit(flow.Copy(), isNew: false); };
        return card;
    }

    private static string When(DateTime utc)
    {
        var local = utc.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("d MMM HH:mm");
    }

    private static Button IconButton(string glyph, string tip) => new()
    {
        Style = (Style)Application.Current.FindResource("IconButton"), Content = glyph, ToolTip = tip,
    };

    // ================================================================== running

    private async Task RunAsync(ProjectFlow flow)
    {
        if (_session is null || _settings is null || _folder is null || _session.ProjectTranscript.Busy) return;
        _running = flow.Id;
        _runStartUtc = DateTime.UtcNow;
        _runSawBusy = false;
        flow.LastRunUtc = DateTime.UtcNow;
        flow.LastOutcome = FlowOutcome.None;
        Save();
        RenderList();
        VoxLog.Write($"Flow gestart: {flow.Name} ({flow.Kind}, {flow.Steps.Count} stappen)");
        try { await _session.SendTextAsync(ProjectFlows.Request(flow, wholeComputer: !_settings.ProjectTestOwnWindowsOnly)); }
        catch (Exception ex)
        {
            VoxLog.Write("Flow starten mislukt: " + ex.Message);
            _running = null;
            RenderList();
        }
    }


    /// <summary>The live entries of the chat from a moment on (a run or a generation started then).</summary>
    private static List<ProjectEntry> Since(ProjectTranscript t, DateTime startUtc) =>
        t.Snapshot().Where(e => !e.History && e.TimeUtc >= startUtc).ToList();
    /// <summary>Claude's turn ended: read the outcome of the running flow from the chat.</summary>
    private void OnTranscriptState()
    {
        if (_session is null) return;
        var t = _session.ProjectTranscript;
        if (_running is { } id)
        {
            if (t.Busy) _runSawBusy = true;
            else if (_runSawBusy)
            {
                var entries = Since(t, _runStartUtc);
                var flow = _flows.FirstOrDefault(f => f.Id == id);
                _running = null;
                if (flow is not null)
                {
                    bool stopped = entries.Any(e => e.Kind == ProjectEntryKind.Info && e.Text.StartsWith("Onderbroken", StringComparison.Ordinal));
                    var report = entries.LastOrDefault(e => e.Kind == ProjectEntryKind.Assistant)?.Text ?? "";
                    flow.LastOutcome = stopped ? FlowOutcome.Stopped : ProjectFlows.OutcomeOf(report);
                    flow.LastRunUtc = DateTime.UtcNow;
                    Save();
                    VoxLog.Write($"Flow klaar: {flow.Name} → {flow.LastOutcome}");
                }
            }
        }
        if (_generating is not null) OnGenerateState(t);
        UpdateGenerate();
        if (_editing is null) RenderList();
    }


    // ================================================================== generating steps

    /// <summary>
    /// Claude carries out the instruction in the app and writes one step per click or input. The flow is saved at once
    /// (a name is made from the instruction if it has none) and the list shows; the steps go into the saved flow when
    /// Claude is done, so nothing is lost when the editor closes.
    /// </summary>
    private async Task GenerateAsync()
    {
        if (_session is null || _settings is null || _editing is null || _generating is not null) return;
        ReadEditor();
        var instruction = _editing.Instruction.Trim();
        if (instruction.Length == 0)
        {
            ShowGenerateStatus("Beschrijf eerst wat de flow moet doen.", error: true);
            GenerateBox.Focus();
            return;
        }
        if (_session.ProjectTranscript.Busy)
        {
            ShowGenerateStatus("Claude is nog bezig; wacht tot hij klaar is.", error: true);
            return;
        }
        if (_editing.Steps.Any(s => s.Action.Trim().Length > 0)
            && MessageBox.Show(Window.GetWindow(this), "De stappen die er nu staan worden vervangen door de gegenereerde stappen. Doorgaan?", "Vox",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        var flow = ProjectFlows.Cleaned(_editing);
        if (flow.Name.Length == 0) flow.Name = ProjectFlows.NameFrom(instruction);
        Upsert(flow);
        Save();
        _generating = flow.Id;
        _generateStartUtc = DateTime.UtcNow;
        _generateSawBusy = false;
        ShowList();
        ShowListStatus($"Claude zoekt de stappen uit voor “{flow.Name}”. " + (_settings.StopOnMouseMove ? "Beweeg de muis terwijl Claude klikt of typt om te onderbreken. " : "")
                       + "De voortgang zie je in het gesprek hiernaast; de stappen komen daarna vanzelf in de flow.", error: false);
        UpdateGenerate();
        VoxLog.Write($"Flowstappen uitzoeken: {flow.Name}: {instruction}");
        try { await _session.SendTextAsync(ProjectFlows.GenerateRequest(flow, instruction, wholeComputer: !_settings.ProjectTestOwnWindowsOnly)); }
        catch (Exception ex)
        {
            VoxLog.Write("Flowstappen uitzoeken mislukt: " + ex.Message);
            _generating = null;
            ShowListStatus("Starten mislukt: " + ex.Message, error: true);
            UpdateGenerate();
            RenderList();
        }
    }

    /// <summary>Claude's turn ended: the steps it worked out go into the saved flow.</summary>
    private void OnGenerateState(ProjectTranscript t)
    {
        if (t.Busy) { _generateSawBusy = true; return; }
        if (!_generateSawBusy) return;
        var id = _generating;
        _generating = null;
        var entries = Since(t, _generateStartUtc);
        bool stopped = entries.Any(e => e.Kind == ProjectEntryKind.Info && e.Text.StartsWith("Onderbroken", StringComparison.Ordinal));
        var reply = entries.LastOrDefault(e => e.Kind == ProjectEntryKind.Assistant)?.Text ?? "";
        var result = ProjectFlows.ParseGenerated(reply);
        VoxLog.Write($"Flowstappen uitgezocht: {(result is { } r ? r.Steps.Count + " stappen" : stopped ? "onderbroken" : "geen stappen in het antwoord")}");
        var flow = _flows.FirstOrDefault(f => f.Id == id);
        if (flow is null) return; // deleted meanwhile
        if (result is not { } found)
        {
            ShowListStatus(stopped
                ? $"“{flow.Name}”: onderbroken; er zijn geen stappen gemaakt."
                : $"“{flow.Name}”: Claude gaf geen stappen terug. Kijk in het gesprek wat er gebeurde, pas zo nodig de instructie aan en genereer opnieuw.", error: true);
            RenderList();
            return;
        }
        flow.Steps = found.Steps;
        if (flow.Goal.Length == 0) flow.Goal = found.Goal;
        flow.LastOutcome = FlowOutcome.None;
        Save();
        int checks = found.Steps.Count(s => s.Check.Length > 0);
        ShowListStatus($"“{flow.Name}”: {found.Steps.Count} {(found.Steps.Count == 1 ? "stap" : "stappen")} gemaakt en opgeslagen"
                       + (checks > 0 ? $", {checks} met een controle" : "") + (stopped ? " (onderbroken: de stappen tot dat punt)" : "")
                       + ". Met het potlood bewerk je ze.", error: false);
        // Open in the editor right now? Then show the new steps there.
        if (_editing?.Id == flow.Id) Edit(flow.Copy(), isNew: false);
        else RenderList();
    }

    private void Upsert(ProjectFlow flow)
    {
        int at = _flows.FindIndex(f => f.Id == flow.Id);
        if (at >= 0) _flows[at] = flow;
        else _flows.Add(flow);
    }

    private void ShowListStatus(string text, bool error)
    {
        ListStatus.Text = text;
        ListStatus.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xFF, 0x7B, 0x7B)) : new SolidColorBrush(Color.FromRgb(0x9F, 0xE7, 0xDA));
        ListStatus.Visibility = Visibility.Visible;
    }

    private void ShowGenerateStatus(string text, bool error)
    {
        GenerateStatus.Text = text;
        GenerateStatus.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xFF, 0x7B, 0x7B)) : Subtle;
        GenerateStatus.Visibility = Visibility.Visible;
    }

    private void UpdateGenerate()
    {
        bool busy = _session?.ProjectTranscript.Busy == true;
        bool mine = _generating is not null && _generating == _editing?.Id;
        GenerateButton.IsEnabled = _generating is null && !busy;
        GenerateButton.Opacity = GenerateButton.IsEnabled ? 1 : 0.5;
        GenerateButtonText.Text = mine ? "Bezig met uitzoeken…" : _editing?.Steps.Any(s => s.Action.Trim().Length > 0) == true && _editing.Instruction.Trim().Length > 0 ? "Opnieuw genereren" : "Stappen genereren";
        // While Claude works out the steps, saving would store an unfinished flow.
        SaveButton.IsEnabled = SaveRunButton.IsEnabled = !mine;
    }
    // ================================================================== editor

    private void Edit(ProjectFlow flow, bool isNew)
    {
        if (_folder is null) return;
        _editing = flow;
        ShowHeader(isNew ? "Nieuwe flow" : "Flow bewerken", back: true);
        NameBox.Text = flow.Name;
        DescriptionBox.Text = flow.Description;
        KindBox.SelectedIndex = flow.Kind == FlowKind.Happy ? 0 : 1;
        GoalBox.Text = flow.Goal;
        GenerateBox.Text = flow.Instruction;
        GenerateStatus.Visibility = Visibility.Collapsed;
        UpdateGenerate();
        EditorError.Visibility = Visibility.Collapsed;
        BuildSteps(focusLast: false);
        ReadEditor();
        _opened = Snapshot(flow);
        ListView.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        EditorView.Visibility = Visibility.Visible;
        EditorView.ScrollToTop();
        Dispatcher.BeginInvoke(() => { NameBox.Focus(); Keyboard.Focus(NameBox); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void BuildSteps(bool focusLast)
    {
        StepsPanel.Children.Clear();
        if (_editing is null) return;
        TextBox? lastAction = null;
        for (int i = 0; i < _editing.Steps.Count; i++)
        {
            var step = _editing.Steps[i];
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(new TextBlock { Text = $"Stap {i + 1}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var remove = IconButton("\uE74D", "Stap verwijderen");
            remove.Width = remove.Height = 26;
            remove.FontSize = 13;
            int index = i;
            remove.Click += (_, _) =>
            {
                ReadEditor();
                _editing.Steps.RemoveAt(index);
                BuildSteps(focusLast: false);
            };
            Grid.SetColumn(remove, 1);
            grid.Children.Add(remove);

            var action = new TextBox { Text = step.Action, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120, Tag = "action" };
            var check = new TextBox { Text = step.Check, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120, Tag = "check" };
            var body = new StackPanel();
            body.Children.Add(grid);
            body.Children.Add(new TextBlock { Text = "Wat moet ik doen?", FontSize = 13, Foreground = Subtle, Margin = new Thickness(0, 4, 0, 3) });
            body.Children.Add(action);
            body.Children.Add(new TextBlock { Text = "Moet ik na deze stap iets controleren? (optioneel)", FontSize = 13, Foreground = Subtle, Margin = new Thickness(0, 8, 0, 3) });
            body.Children.Add(check);
            StepsPanel.Children.Add(new Border
            {
                Background = CardBg, BorderBrush = CardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 6, 10), Margin = new Thickness(0, 0, 0, 8), Child = body,
            });
            lastAction = action;
        }
        if (_editing.Steps.Count == 0)
            StepsPanel.Children.Add(new TextBlock { Text = "Nog geen stappen.", FontSize = 13, Foreground = Subtle });
        if (focusLast && lastAction is not null)
            Dispatcher.BeginInvoke(() => { lastAction.BringIntoView(); lastAction.Focus(); Keyboard.Focus(lastAction); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Copies the fields into the flow being edited.</summary>
    private void ReadEditor()
    {
        if (_editing is null) return;
        _editing.Name = NameBox.Text;
        _editing.Description = DescriptionBox.Text;
        _editing.Kind = KindBox.SelectedIndex == 1 ? FlowKind.Unhappy : FlowKind.Happy;
        _editing.Goal = GoalBox.Text;
        _editing.Instruction = GenerateBox.Text;
        int i = 0;
        foreach (var card in StepsPanel.Children.OfType<Border>())
        {
            if (i >= _editing.Steps.Count) break;
            var boxes = ((StackPanel)card.Child).Children.OfType<TextBox>().ToList();
            _editing.Steps[i].Action = boxes.First(b => (string)b.Tag == "action").Text;
            _editing.Steps[i].Check = boxes.First(b => (string)b.Tag == "check").Text;
            i++;
        }
    }

    private void SaveEditor(bool run)
    {
        if (_editing is null) return;
        ReadEditor();
        if (ProjectFlows.Problem(_editing) is { } problem)
        {
            EditorError.Text = problem;
            EditorError.Visibility = Visibility.Visible;
            EditorError.BringIntoView();
            return;
        }
        var flow = ProjectFlows.Cleaned(_editing);
        int at = _flows.FindIndex(f => f.Id == flow.Id);
        if (at >= 0)
        {
            // Editing keeps the last outcome only while the steps stay the same.
            if (!SameSteps(_flows[at], flow)) flow.LastOutcome = FlowOutcome.None;
            _flows[at] = flow;
        }
        else _flows.Add(flow);
        Save();
        ShowList();
        if (run) _ = RunAsync(flow);
    }

    private static bool SameSteps(ProjectFlow a, ProjectFlow b) =>
        a.Kind == b.Kind && a.Goal == b.Goal && a.Steps.Count == b.Steps.Count
        && a.Steps.Zip(b.Steps).All(p => p.First.Action == p.Second.Action && p.First.Check == p.Second.Check);

    private void Save()
    {
        if (_folder is not null) ProjectFlows.Save(_folder, _flows);
    }
}
