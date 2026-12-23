using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Shared;

namespace Vox.App;

/// <summary>
/// The project chat window: the whole conversation of the projectmodus as Claude Code shows it — requests, answers,
/// thinking summaries, every step with its result, diffs — plus the changed files, the model/effort/scope choices and
/// the size of the conversation. Movable and resizable; hidden from screenshots and click-through while Vox acts, so
/// Claude neither sees nor clicks it.
/// </summary>
public partial class ProjectChatWindow : Window
{
    private readonly VoxSession _session;
    private readonly VoxSettings _settings;
    private readonly Action _saveSettings;
    private readonly ProjectTranscript _live; // the conversation Vox works in
    private ProjectTranscript? _view; // a conversation of the user's own Claude Code, to read
    private AppConversation? _viewed;
    private int _reading;
    private bool _continuing;
    /// <summary>The conversation this window shows now.</summary>
    private ProjectTranscript _transcript => _view ?? _live;
    private readonly Dictionary<string, FrameworkElement> _views = [];
    private readonly DispatcherTimer _busyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _busySinceUtc;
    private IntPtr _hwnd;
    private int _clickThrough;
    private bool _updatingChoices;
    private bool _quitting;

    private static readonly Brush Subtle = new SolidColorBrush(Color.FromRgb(0xA0, 0xA4, 0xB0));
    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x7F));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xFF, 0x7B, 0x7B));
    private static readonly Brush Yellow = new SolidColorBrush(Color.FromRgb(0xF5, 0xC4, 0x51));
    private static readonly Brush AddedBg = new SolidColorBrush(Color.FromArgb(0x40, 0x2E, 0xA0, 0x43));
    private static readonly Brush RemovedBg = new SolidColorBrush(Color.FromArgb(0x40, 0xD0, 0x3A, 0x3A));
    private static readonly Brush CodeBg = new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00));
    private static readonly Brush UserBg = new SolidColorBrush(Color.FromArgb(0x2B, 0x7F, 0xA2, 0xFF)); // see-through, like the window
    /// <summary>The conversation itself, the steps between it, and small print. Code is a little smaller.</summary>
    private const double TextSize = 14.5, StepSize = 13.5, SmallSize = 12.5, CodeSize = 13.5;
    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono");

    public ProjectChatWindow(VoxSession session, VoxSettings settings, Action saveSettings)
    {
        InitializeComponent();
        _session = session;
        _settings = settings;
        _saveSettings = saveSettings;
        _live = session.ProjectTranscript;

        foreach (var m in ClaudeChat.Models) ModelBox.Items.Add(new ComboBoxItem { Content = VoxSession.ModelLabel(m.Id).Replace("Claude ", ""), Tag = m.Id });
        if (_settings.ProjectFlowsOpen) ShowFlowsColumn(true);
        PlaceWindow();
        FlowsPanel.Attach(session, settings);
        FlowsPanel.CollapseRequested += () => SetFlowsOpen(false);
        FlowsButton.Click += (_, _) => SetFlowsOpen(!_settings.ProjectFlowsOpen);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            // Claude's screenshots never show this window (it would hide the app under test).
            if (Environment.GetEnvironmentVariable("VOX_ALLOW_CAPTURE") != "1")
                Native.SetWindowDisplayAffinity(_hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        };
        TitleBar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        CloseButton.Click += (_, _) => HideByUser();
        Closing += (_, e) => { if (!_quitting) { e.Cancel = true; HideByUser(); } };
        PinButton.Click += (_, _) => { Topmost = !Topmost; PinButton.Foreground = Topmost ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xEC)); PinButton.Content = Topmost ? "\uE840" : "\uE718"; };
        StopButton.Click += (_, _) => _session.EmergencyStop();
        NewButton.Click += (_, _) => _ = NewConversationAsync();
        AttachConversations();
        AttachNext();
        AttachTransparency();
        SendButton.Click += (_, _) => Send();
        InputBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; Send(); }
        };
        ModelBox.SelectionChanged += async (_, _) => await ChoicesChangedAsync();
        EffortBox.SelectionChanged += async (_, _) => await ChoicesChangedAsync();
        ScopeBox.SelectionChanged += async (_, _) => await ChoicesChangedAsync();
        PermissionBox.SelectionChanged += async (_, _) => await ChoicesChangedAsync();
        LocationChanged += (_, _) => RememberBounds();
        SizeChanged += (_, _) => RememberBounds();
        _busyTimer.Tick += (_, _) => UpdateBusy();

        _live.Added += e => Ui(() =>
        {
            if (_view is not null)
            {
                if (e.Kind == ProjectEntryKind.User) CloseView(); // a new request (by voice, a flow): show what happens
                return;
            }
            Add(e, scroll: true);
            if (e.Kind == ProjectEntryKind.User && ConversationTitle.ToolTip is null) UpdateConversationTitle();
        });
        _live.Updated += e => Ui(() => { if (_view is null) Replace(e); });
        _live.Reset += () => Ui(() =>
        {
            if (_view is null) Rebuild();
            else if (_view.Folder != (_live.Folder ?? "")) { HideConversations(); CloseView(); } // another project
        });
        _live.StateChanged += () => Ui(() => { if (_view is null) UpdateState(); });

        Refresh();
        Rebuild();
    }

    /// <summary>Runs a chat update on the UI thread. A failure is logged, never shown: one popup per step of Claude would bury the user.</summary>
    private void Ui(Action a)
    {
        void Safe()
        {
            try { a(); }
            catch (Exception ex) { VoxLog.Write("Chatvenster bijwerken mislukt: " + ex.Message); }
        }
        if (Dispatcher.CheckAccess()) Safe();
        else Dispatcher.BeginInvoke(Safe);
    }


    // ================================================================== conversations

    private void Notice(string text) => MessageBox.Show(this, text, "Vox", MessageBoxButton.OK, MessageBoxImage.Information);

    private const string BusyNotice = "Claude is nog bezig; wacht tot hij klaar is of stop hem eerst.";

    private void AttachConversations()
    {
        // The list lies over the conversation; with a see-through window the text under it would show.
        ConversationsPanel.IsVisibleChanged += (_, _) => FilesExpander.Opacity = Scroll.Opacity = EmptyText.Opacity = ConversationsPanel.IsVisible ? 0 : 1;
        HistoryButton.Click += (_, _) => { if (ConversationsPanel.IsVisible) HideConversations(); else ShowConversations(); };
        ConversationsPanel.Closed += HideConversations;
        ConversationsPanel.NewRequested += () => _ = NewConversationAsync();
        ConversationsPanel.OwnChosen += c => _ = OpenOwnAsync(c);
        ConversationsPanel.OwnRemoved += c => _ = RemoveOwnAsync(c);
        ConversationsPanel.AppChosen += c => _ = ReadAsync(c);
        BackButton.Click += (_, _) => CloseView();
        ContinueButton.Click += async (_, _) => { if (await ContinueViewedAsync()) InputBox.Focus(); };
    }

    /// <summary>The clock button: all conversations of the project, also those of the user's own Claude Code.</summary>
    public void ShowConversations()
    {
        if (_session.ProjectFolder is null) return;
        ConversationsPanel.Visibility = Visibility.Visible;
        _ = LoadConversationsAsync(keepSearch: false);
    }

    private async Task LoadConversationsAsync(bool keepSearch)
    {
        try { await ConversationsPanel.LoadAsync(_session, keepSearch); }
        catch (Exception ex) { VoxLog.Write("Gesprekkenlijst laden mislukt: " + ex.Message); }
    }

    private void HideConversations() => ConversationsPanel.Visibility = Visibility.Collapsed;

    private async Task NewConversationAsync()
    {
        if (_live.Busy) { Notice(BusyNotice); return; }
        HideConversations();
        CloseView();
        await _session.NewProjectConversationAsync(); // the current one stays in the list
    }

    private async Task OpenOwnAsync(ProjectConversation c)
    {
        if (!c.Current)
        {
            if (_live.Busy) { Notice(BusyNotice); return; }
            try { await _session.SwitchProjectConversationAsync(c.Id); }
            catch (Exception ex) { Notice("Gesprek openen: " + ex.Message); return; }
        }
        HideConversations();
        CloseView();
    }

    private async Task RemoveOwnAsync(ProjectConversation c)
    {
        if (c.Current && _live.Busy) { Notice(BusyNotice); return; }
        try { await _session.RemoveProjectConversationAsync(c.Id); }
        catch (Exception ex) { Notice("Uit de lijst halen: " + ex.Message); }
        await LoadConversationsAsync(keepSearch: true);
    }

    /// <summary>Shows a conversation of the user's own Claude Code. Reading only: Vox's own conversation goes on in the background.</summary>
    private async Task ReadAsync(AppConversation c)
    {
        HideConversations();
        int read = ++_reading;
        ConversationTitle.Text = "· laden…";
        ProjectTranscript view;
        try { view = await Task.Run(() => _session.ReadAppConversation(c)); }
        catch (Exception ex) { Notice("Gesprek openen: " + ex.Message); UpdateConversationTitle(); return; }
        if (read != _reading) return; // something else was opened meanwhile
        (_view, _viewed) = (view, c);
        ViewBannerText.Text = "Uit Claude Code, om te lezen. Typ hieronder om in een kopie verder te gaan.";
        ViewBanner.Visibility = Visibility.Visible;
        Rebuild();
    }

    /// <summary>Back to Vox's own conversation.</summary>
    private void CloseView()
    {
        _reading++;
        if (_view is null) { UpdateConversationTitle(); return; }
        (_view, _viewed) = (null, null);
        ViewBanner.Visibility = Visibility.Collapsed;
        Rebuild();
    }

    /// <summary>
    /// Goes on in a copy of the conversation shown. Asks first, every time: the whole history goes to the Claude account
    /// of Vox, which can belong to another organisation than the one the conversation was started in.
    /// </summary>
    private async Task<bool> ContinueViewedAsync()
    {
        if (_viewed is not { } c || _continuing) return false;
        if (_live.Busy) { Notice(BusyNotice); return false; }
        _continuing = true;
        ContinueButton.IsEnabled = false;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var who = await _session.DescribeClaudeAccountAsync(limit.Token);
            var answer = MessageBox.Show(this,
                $"Verdergaan in een kopie van “{c.Title}”?\n\n" +
                $"Vox werkt met dit Claude-account: {who}.\n" +
                "Bij je eerste vraag gaat de hele geschiedenis van dit gesprek daarheen. Is het gesprek in een andere organisatie gestart, " +
                "dan kunnen de beheerders van de organisatie van dit account het mogelijk lezen.\n\n" +
                "Het gesprek in Claude Code zelf blijft ongewijzigd.",
                "Vox", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes || _viewed != c) return false;
            await _session.ContinueAppConversationAsync(c);
            CloseView();
            return true;
        }
        catch (Exception ex)
        {
            VoxLog.Write("Claude Code-gesprek voortzetten mislukt: " + ex.Message);
            Notice("Verdergaan lukte niet: " + ex.Message);
            return false;
        }
        finally { _continuing = false; ContinueButton.IsEnabled = true; }
    }

    /// <summary>The title of the conversation (or its first request), next to the project name.</summary>
    private void UpdateConversationTitle()
    {
        var first = _viewed?.Title ?? _transcript.Snapshot().FirstOrDefault(e => e.Kind == ProjectEntryKind.User)?.Text;
        ConversationTitle.Text = first is null ? (_transcript.ConversationId is null ? "nieuw gesprek" : "") : "· " + first.ReplaceLineEndings(" ");
        ConversationTitle.ToolTip = first;
    }

    // ================================================================== settings and window state

    /// <summary>Project name and the choices, after a change of the settings.</summary>
    public void Refresh()
    {
        var folder = _session.ProjectFolder;
        ProjectName.Text = folder is null ? "Geen project" : ClaudeProject.Name(folder);
        ToolTip = folder;
        Title = folder is null ? "Vox: projectgesprek" : "Vox: " + ClaudeProject.Name(folder);
        _updatingChoices = true;
        Select(ModelBox, _settings.ProjectModel);
        if (ModelBox.SelectedItem is null && _settings.ProjectModel.Length > 0)
        {
            ModelBox.Items.Add(new ComboBoxItem { Content = _settings.ProjectModel, Tag = _settings.ProjectModel });
            Select(ModelBox, _settings.ProjectModel);
        }
        Select(EffortBox, _settings.ProjectEffort);
        Select(ScopeBox, _settings.ProjectTestOwnWindowsOnly ? "project" : "all");
        Select(PermissionBox, _settings.ProjectAutoMode ? "auto" : "ask");
        _updatingChoices = false;
        UpdateState();
        ApplyTransparency();
        FlowsPanel.Reload();
    }

    // ================================================================== transparency

    private void AttachTransparency()
    {
        TransparencySlider.Maximum = VoxSettings.MaxChatTransparency;
        TransparencySlider.ValueChanged += (_, e) =>
        {
            if (!TransparencyPopup.IsOpen) return; // ApplyTransparency shows a value that is already set
            _settings.ProjectChatTransparency = (int)Math.Round(e.NewValue);
            ApplyTransparency();
        };
        var closed = DateTime.MinValue;
        TransparencyPopup.Closed += (_, _) => { closed = DateTime.UtcNow; _saveSettings(); };
        // The press on the button already closed an open popup; the click must not open it again.
        TransparencyButton.Click += (_, _) => { if (DateTime.UtcNow - closed > TimeSpan.FromMilliseconds(300)) TransparencyPopup.IsOpen = true; };
    }

    private void ApplyTransparency()
    {
        Shell.Background = new SolidColorBrush(Color.FromArgb(_settings.ProjectChatAlpha, 0x19, 0x1A, 0x20));
        int percent = Math.Clamp(_settings.ProjectChatTransparency, 0, VoxSettings.MaxChatTransparency);
        TransparencySlider.Value = percent;
        TransparencyValue.Text = $"{percent}%";
    }

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == tag);

    private static string? TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private async Task ChoicesChangedAsync()
    {
        if (_updatingChoices) return;
        string? model = TagOf(ModelBox), effort = TagOf(EffortBox), scope = TagOf(ScopeBox);
        bool whole = scope == "all", auto = TagOf(PermissionBox) == "auto";
        if (auto == _settings.ProjectAutoMode && model == _settings.ProjectModel && effort == _settings.ProjectEffort && whole == !_settings.ProjectTestOwnWindowsOnly) return;
        if (model is not null) _settings.ProjectModel = model;
        if (effort is not null) _settings.ProjectEffort = effort;
        _settings.ProjectTestOwnWindowsOnly = !whole;
        _settings.ProjectAutoMode = auto;
        _saveSettings();
        try { await _session.SetProjectChoicesAsync(model, effort, whole, auto); }
        catch (Exception ex) { VoxLog.Write("Projectkeuzes toepassen mislukt: " + ex.Message); }
    }

    private void HideByUser()
    {
        Hide();
        _settings.ProjectChatVisible = false;
        _saveSettings();
    }

    /// <summary>Vox quits: really close.</summary>
    public void Quit()
    {
        _quitting = true;
        Close();
    }

    private void PlaceWindow()
    {
        var b = _settings.ProjectChatBounds;
        var wa = SystemParameters.WorkArea;
        if (b is { Length: 4 } && b[2] >= MinWidth && b[3] >= MinHeight
            && b[0] < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 && b[0] + b[2] > SystemParameters.VirtualScreenLeft + 80
            && b[1] >= SystemParameters.VirtualScreenTop - 10 && b[1] < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = b[0]; Top = b[1]; Width = b[2]; Height = b[3];
        }
        else
        {
            // Right side of the screen, under the overlay.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Height = Math.Min(Height, wa.Height - 120);
            if (_settings.ProjectFlowsOpen) Width += FlowsWidth;
            Left = Math.Max(wa.Left + 8, wa.Right - Width - 24);
            Top = wa.Top + 90;
        }
    }

    // ================================================================== flows panel

    private const double FlowsWidth = 360;

    private void ShowFlowsColumn(bool open)
    {
        FlowsColumn.Width = new GridLength(open ? FlowsWidth : 0);
        FlowsBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        MinWidth = 380 + (open ? FlowsWidth : 0);
    }

    /// <summary>Unfolds the flows to the left of the chat (the chat stays where it is) or folds them away.</summary>
    private void SetFlowsOpen(bool open)
    {
        if (open == _settings.ProjectFlowsOpen) return;
        _settings.ProjectFlowsOpen = open;
        var wa = SystemParameters.WorkArea;
        if (open)
        {
            ShowFlowsColumn(true);
            double left = Left - FlowsWidth;
            if (left < wa.Left) left = wa.Left; // no room on the left: the window grows to the right instead
            Width += FlowsWidth;
            Left = left;
        }
        else
        {
            Left += FlowsWidth;
            Width = Math.Max(380, Width - FlowsWidth);
            ShowFlowsColumn(false);
        }
        _saveSettings();
        RememberBounds();
    }

    private void RememberBounds()
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        _settings.ProjectChatBounds = [Math.Round(Left), Math.Round(Top), Math.Round(Width), Math.Round(Height)];
        _boundsSave ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) => { _boundsSave!.Stop(); _saveSettings(); }, Dispatcher);
        _boundsSave.Stop();
        _boundsSave.Start();
    }
    private DispatcherTimer? _boundsSave;

    /// <summary>While Vox clicks or draws, mouse input goes through this window to the app under it.</summary>
    public void SetClickThrough(bool on)
    {
        if (_hwnd == IntPtr.Zero) return;
        _clickThrough = Math.Max(0, _clickThrough + (on ? 1 : -1));
        bool through = _clickThrough > 0;
        Native.SetExStyle(_hwnd, through ? Native.WS_EX_TRANSPARENT : 0, through ? 0 : Native.WS_EX_TRANSPARENT);
    }

    // ================================================================== input

    private async void Send()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        if (_view is not null && !await ContinueViewedAsync()) return; // the text stays
        HideConversations();
        InputBox.Clear();
        await SendToClaudeAsync(text);
    }

    /// <summary>Sends an answer from a button; while reading a conversation of Claude Code, that first asks to go on in a copy.</summary>
    private async Task SendAsync(string text)
    {
        if (_view is not null && !await ContinueViewedAsync()) return;
        HideConversations();
        await SendToClaudeAsync(text);
    }

    private async Task SendToClaudeAsync(string text)
    {
        try { await _session.SendTextAsync(text); }
        catch (Exception ex) { VoxLog.Write("Versturen uit het chatvenster mislukt: " + ex.Message); }
    }

    // ================================================================== state: busy, context, files

    private void UpdateState()
    {
        long tokens = _transcript.ContextTokens;
        ContextText.Text = tokens > 0 ? $"{tokens / 1000}k / {ClaudeProject.CompactWindowTokens / 1000}k" : "";
        ContextBar.Width = 90 * Math.Clamp(tokens / (double)ClaudeProject.CompactWindowTokens, 0, 1);
        if (_transcript.Busy && !_busyTimer.IsEnabled) { _busySinceUtc = DateTime.UtcNow; _busyTimer.Start(); }
        else if (!_transcript.Busy) _busyTimer.Stop();
        UpdateBusy();
        UpdateFiles();
        UpdateNext();
    }

    private void UpdateBusy()
    {
        BusyText.Visibility = _transcript.Busy ? Visibility.Visible : Visibility.Collapsed;
        var t = DateTime.UtcNow - _busySinceUtc;
        BusyText.Text = $"● bezig {(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    private void UpdateFiles()
    {
        var files = _transcript.ChangedFiles();
        FilesExpander.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesHeader.Text = $"Gewijzigde bestanden ({files.Count})";
        FilesPanel.Children.Clear();
        foreach (var f in files)
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = f.Path + "\nKlik: naar de wijziging · dubbelklik: tonen in Verkenner" };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = Relative(f.Path) + (f.Created ? "  (nieuw)" : ""), FontFamily = Mono, FontSize = CodeSize, TextTrimming = TextTrimming.CharacterEllipsis });
            var counts = new TextBlock { FontFamily = Mono, FontSize = CodeSize, Margin = new Thickness(10, 0, 0, 0) };
            counts.Inlines.Add(new System.Windows.Documents.Run($"+{f.Added} ") { Foreground = Green });
            counts.Inlines.Add(new System.Windows.Documents.Run($"−{f.Removed}") { Foreground = Red });
            Grid.SetColumn(counts, 1);
            row.Children.Add(counts);
            var path = f.Path;
            row.MouseLeftButtonUp += (_, _) => GoToFile(path);
            row.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2 && File.Exists(path))
                    try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
            };
            FilesPanel.Children.Add(row);
        }
    }

    private void GoToFile(string path)
    {
        var last = _transcript.Snapshot().LastOrDefault(e => e.Kind == ProjectEntryKind.Tool && string.Equals(e.FilePath, path, StringComparison.OrdinalIgnoreCase) && e.Diff is { Count: > 0 });
        if (last is null) return;
        while (!_views.ContainsKey(last.Id) && EntriesPanel.Children.OfType<Button>().FirstOrDefault() is { Tag: IReadOnlyList<ProjectEntry> earlier } more) ShowEarlier(more, earlier);
        if (!_views.TryGetValue(last.Id, out var view)) return;
        if (view is Expander ex) ex.IsExpanded = true;
        view.BringIntoView();
    }

    private string Relative(string path) => _transcript.RelativePath(path);

    // ================================================================== entries

    private void Rebuild()
    {
        EntriesPanel.Children.Clear();
        _views.Clear();
        var all = _transcript.Snapshot();
        int hidden = Math.Max(0, all.Count - FirstShown);
        if (hidden > 0) EntriesPanel.Children.Add(EarlierButton(all.Take(hidden).ToList()));
        foreach (var e in all.Skip(hidden)) Add(e, scroll: false);
        EmptyText.Visibility = EntriesPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateConversationTitle();
        UpdateState();
        Scroll.ScrollToEnd();
    }

    /// <summary>A long conversation opens with its last entries; building thousands at once would freeze the window.</summary>
    private const int FirstShown = 300;

    private Button EarlierButton(IReadOnlyList<ProjectEntry> earlier)
    {
        var button = new Button { Style = (Style)FindResource("ChatButton"), Content = $"Eerdere {earlier.Count} regels tonen", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 8), Tag = earlier };
        button.Click += (_, _) => ShowEarlier(button, earlier);
        return button;
    }

    /// <summary>Puts the previous part above what is shown, and keeps the view where it was.</summary>
    private void ShowEarlier(Button button, IReadOnlyList<ProjectEntry> earlier)
    {
        int at = EntriesPanel.Children.IndexOf(button);
        if (at < 0) return;
        double fromEnd = Scroll.ScrollableHeight - Scroll.VerticalOffset;
        EntriesPanel.Children.RemoveAt(at);
        int hidden = Math.Max(0, earlier.Count - FirstShown);
        if (hidden > 0) EntriesPanel.Children.Insert(at++, EarlierButton(earlier.Take(hidden).ToList()));
        foreach (var e in earlier.Skip(hidden))
        {
            var view = Build(e);
            _views[e.Id] = view;
            EntriesPanel.Children.Insert(at++, view);
        }
        Scroll.UpdateLayout();
        Scroll.ScrollToVerticalOffset(Scroll.ScrollableHeight - fromEnd);
    }

    private void Add(ProjectEntry e, bool scroll)
    {
        bool atEnd = Scroll.VerticalOffset >= Scroll.ScrollableHeight - 40;
        var view = Build(e);
        _views[e.Id] = view;
        EntriesPanel.Children.Add(view);
        while (EntriesPanel.Children.Count > ProjectTranscript.MaxEntries) EntriesPanel.Children.RemoveAt(0);
        EmptyText.Visibility = Visibility.Collapsed;
        if (scroll && atEnd) Dispatcher.BeginInvoke(Scroll.ScrollToEnd, DispatcherPriority.Background);
    }

    private void Replace(ProjectEntry e)
    {
        if (!_views.TryGetValue(e.Id, out var old)) return;
        int i = EntriesPanel.Children.IndexOf(old);
        if (i < 0) return;
        bool wasOpen = old is Expander { IsExpanded: true };
        var view = Build(e);
        if (wasOpen && view is Expander ex) ex.IsExpanded = true;
        // (Children[i] = view throws "Specified index is already in use": WPF needs remove, then insert.)
        EntriesPanel.Children.RemoveAt(i);
        EntriesPanel.Children.Insert(i, view);
        _views[e.Id] = view;
    }

    private FrameworkElement Build(ProjectEntry e) => e.Kind switch
    {
        ProjectEntryKind.User => new Border
        {
            Background = UserBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 9, 14, 10), Margin = new Thickness(48, 16, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = Selectable(e.Text),
            ToolTip = e.Detail,
        },
        ProjectEntryKind.Assistant => new Border { Margin = new Thickness(0, 10, 0, 10), Child = MarkdownView.Build(e.Text, _transcript.Folder, TextSize) },
        ProjectEntryKind.Files => FilesCard(e),
        ProjectEntryKind.Thinking => Thinking(e),
        ProjectEntryKind.Tool => Tool(e),
        ProjectEntryKind.Error => new TextBlock { Text = e.Text, Foreground = Red, FontSize = TextSize, LineHeight = Leading(TextSize), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) },
        _ => new TextBlock { Text = e.Text, Foreground = Subtle, FontSize = StepSize, LineHeight = Leading(StepSize), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) },
    };

    /// <summary>Room between the lines: what makes a long text pleasant to read.</summary>
    private static double Leading(double size) => Math.Round(size * 1.5);

    /// <summary>Text the user can select and copy.</summary>
    private static TextBox Selectable(string text, bool mono = false, double size = TextSize)
    {
        var box = SelectableBox(text, mono, size);
        TextBlock.SetLineHeight(box, mono ? Math.Round(size * 1.4) : Leading(size));
        return box;
    }

    private static TextBox SelectableBox(string text, bool mono, double size) => new()
    {
        Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        Padding = new Thickness(0), Margin = new Thickness(0), MinHeight = 0, FontFamily = mono ? Mono : new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = size,
        Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xEC)), Cursor = Cursors.IBeam,
    };

    private FrameworkElement Thinking(ProjectEntry e)
    {
        var first = e.Text.Split('\n')[0];
        if (first.Length > 90) first = first[..90] + "…";
        var body = Selectable(e.Text, size: StepSize);
        body.Foreground = Subtle;
        return new Expander
        {
            Style = (Style)FindResource("QuietExpander"), Margin = new Thickness(-8, 0, -8, 0),
            Header = new TextBlock { Text = "∴ " + first, Foreground = Subtle, FontSize = StepSize, TextTrimming = TextTrimming.CharacterEllipsis },
            Content = new Border { Margin = new Thickness(26, 2, 8, 8), Child = body },
        };
    }

    private FrameworkElement Tool(ProjectEntry e)
    {
        var (mark, brush) = e.Ok switch { true => ("✓", Green), false => ("✗", Red), null => ("●", Yellow) };
        var header = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = StepSize };
        header.Inlines.Add(new System.Windows.Documents.Run(mark + " ") { Foreground = brush, FontWeight = FontWeights.Bold });
        header.Inlines.Add(new System.Windows.Documents.Run(e.Display ?? e.Tool ?? ""));
        if (e.Diff is { Count: > 0 } && e.Ok == true && e.Output is { } counts)
            header.Inlines.Add(new System.Windows.Documents.Run("  " + counts) { Foreground = Subtle, FontSize = SmallSize });
        else if (e.Ok == false && e.Output is { Length: > 0 } why)
            header.Inlines.Add(new System.Windows.Documents.Run("  — " + why.Split('\n')[0]) { Foreground = Red, FontSize = SmallSize });

        var body = new StackPanel { Margin = new Thickness(26, 2, 8, 8) };
        if (!string.IsNullOrWhiteSpace(e.Detail))
            body.Children.Add(Code(e.Detail!, null));
        if (e.Diff is { Count: > 0 } diff)
            body.Children.Add(Diff(diff));
        else if (!string.IsNullOrWhiteSpace(e.Output))
            body.Children.Add(Code(e.Output!, e.Ok == false ? Red : Subtle));
        if (body.Children.Count == 0) return new Border { Padding = new Thickness(0, 4, 0, 4), Child = header };
        return new Expander { Style = (Style)FindResource("QuietExpander"), Margin = new Thickness(-8, 0, -8, 0), Header = header, Content = body };
    }

    private static FrameworkElement Code(string text, Brush? foreground)
    {
        var box = Selectable(text, mono: true, size: CodeSize);
        if (foreground is not null) box.Foreground = foreground;
        return new Border
        {
            Background = CodeBg, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 3, 0, 3),
            Child = new ScrollViewer { MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = box },
        };
    }

    private static FrameworkElement Diff(IReadOnlyList<DiffLine> lines)
    {
        var panel = new StackPanel();
        foreach (var l in lines)
            panel.Children.Add(new TextBlock
            {
                Text = (l.Kind == ' ' ? "  " : l.Kind + " ") + l.Text,
                FontFamily = Mono, FontSize = CodeSize, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6, 1, 6, 1),
                Background = l.Kind switch { '+' => AddedBg, '-' => RemovedBg, _ => Brushes.Transparent },
                Foreground = l.Kind == ' ' ? Subtle : new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xEC)),
            });
        return new Border
        {
            Background = CodeBg, CornerRadius = new CornerRadius(6), Padding = new Thickness(4, 6, 4, 6), Margin = new Thickness(0, 2, 0, 2),
            Child = new ScrollViewer { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel },
        };
    }
}
