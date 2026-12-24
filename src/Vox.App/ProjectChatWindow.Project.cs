using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Vox.Core.Claude;
using Vox.Shared;

namespace Vox.App;

/// <summary>
/// Choosing the project, and the two panels beside the chat: all conversations on the left, the flows on the right. The
/// chat itself stays where it is when a panel unfolds.
/// </summary>
public partial class ProjectChatWindow
{
    /// <summary>The project was chosen or closed here.</summary>
    public event Action? ProjectChanged;

    // ================================================================== project

    private void AttachProject()
    {
        ProjectButton.Click += (_, _) => ShowProjectMenu();
        ChatArea.SizeChanged += (_, _) => FitTitleBar();
    }

    /// <summary>A narrow chat keeps the icons and drops the words.</summary>
    private void FitTitleBar()
    {
        ConversationsLabel.Visibility = ChatArea.ActualWidth >= 600 ? Visibility.Visible : Visibility.Collapsed;
        FlowsLabel.Visibility = ChatArea.ActualWidth >= 480 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The name of the project, or the choice of one with everything else out of use.</summary>
    private void ShowProject(string? folder)
    {
        bool chosen = folder is not null;
        ProjectName.Text = folder is null ? "Kies een project" : ClaudeProject.Name(folder);
        ProjectButton.ToolTip = folder is null ? "Een project kiezen" : folder + "\nKlik om een ander project te kiezen";
        EmptyText.Text = folder is null ? "" : "Nog geen gesprek in dit project. Typ hieronder of in de balk van Vox wat Claude moet doen."
            + (ClaudeProject.IsGitRepo(folder) ? "" : "\n\nLet op: dit is geen git-repository, dus wijzigingen van Claude zijn niet makkelijk terug te draaien.")
            + (ClaudeProject.HasClaudeMd(folder) ? "" : "\n\nEr is geen CLAUDE.md; daarin kun je Claude uitleg over het project geven.")
            + (ClaudeProject.IsVoxItself(folder) ? "\n\nDit is de map van Vox zelf: Claude bouwt dan alleen naar bin en laat de draaiende Vox met rust." : "");
        EmptyText.Visibility = chosen && EntriesPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChooseView.Visibility = chosen ? Visibility.Collapsed : Visibility.Visible;
        Scroll.Visibility = chosen ? Visibility.Visible : Visibility.Collapsed;
        InputBox.IsEnabled = SendButton.IsEnabled = NewButton.IsEnabled = FlowsButton.IsEnabled = chosen;
        if (!chosen) BuildChoice();
    }

    private void BuildChoice()
    {
        ChoosePanel.Children.Clear();
        ChoosePanel.Children.Add(new TextBlock { Text = "In welk project wil je werken?", FontSize = 17, FontWeight = FontWeights.SemiBold });
        ChoosePanel.Children.Add(new TextBlock
        {
            Text = "Claude leest en wijzigt daar bestanden, bouwt en test. Zolang dit venster dicht is, zit Vox in geen project.",
            Foreground = Subtle, TextWrapping = TextWrapping.Wrap, FontSize = StepSize, LineHeight = Leading(StepSize), Margin = new Thickness(0, 6, 0, 14),
        });
        foreach (var folder in ClaudeProject.Recent())
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = ClaudeProject.Name(folder), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = folder, FontSize = SmallSize, Foreground = Subtle, TextTrimming = TextTrimming.CharacterEllipsis });
            var row = new Button { Style = (Style)FindResource("ChatButton"), Content = text, HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8), ToolTip = folder };
            System.Windows.Automation.AutomationProperties.SetName(row, ClaudeProject.Name(folder));
            row.Click += (_, _) => _ = SetProjectAsync(folder);
            ChoosePanel.Children.Add(row);
        }
        var other = new Button { Style = (Style)FindResource("ChatButton"), Content = "Map kiezen…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        other.Click += (_, _) => _ = BrowseProjectAsync();
        ChoosePanel.Children.Add(other);
    }

    private void ShowProjectMenu()
    {
        var menu = new ContextMenu { PlacementTarget = ProjectButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, FontSize = 13.5 };
        var current = _session.ProjectFolder;
        // (A TextBlock: a plain string header would turn "_" into an access key.)
        static TextBlock Label(string folder) => new() { Text = ClaudeProject.Name(folder) + "  —  " + folder, MaxWidth = 460, TextTrimming = TextTrimming.CharacterEllipsis };
        MenuItem Item(object header, Action click, ItemsControl to)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => click();
            to.Items.Add(mi);
            return mi;
        }
        var recent = ClaudeProject.Recent();
        foreach (var folder in recent)
            Item(Label(folder), () => _ = SetProjectAsync(folder), menu).IsChecked = string.Equals(folder, current, StringComparison.OrdinalIgnoreCase);
        if (recent.Count > 0) menu.Items.Add(new Separator());
        Item("Andere map kiezen…", () => _ = BrowseProjectAsync(), menu);
        var others = recent.Where(f => !string.Equals(f, current, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count > 0)
        {
            var forget = new MenuItem { Header = "Uit deze lijst halen" };
            foreach (var folder in others)
                Item(Label(folder), () => { ClaudeProject.ForgetRecent(folder); if (_session.ProjectFolder is null) BuildChoice(); RefreshConversations(); }, forget);
            menu.Items.Add(forget);
        }
        menu.IsOpen = true;
    }

    private async Task BrowseProjectAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Kies de projectmap voor Claude" };
        if (_session.ProjectFolder is { } current) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) == true) await SetProjectAsync(dialog.FolderName);
    }

    private Task SetProjectAsync(string folder) => GoToProjectAsync(folder, () => _session.SetProjectFolderAsync(folder));

    /// <summary>A conversation of another project: goes to that project too.</summary>
    private Task OpenOtherAsync(string folder, ProjectConversation c) => GoToProjectAsync(folder, () => _session.OpenProjectConversationAsync(folder, c.Id));

    private async Task GoToProjectAsync(string folder, Func<Task> go)
    {
        if (string.Equals(folder, _session.ProjectFolder, StringComparison.OrdinalIgnoreCase)) return;
        if (_live.Busy) { Notice(BusyNotice); return; }
        CloseView();
        try { await go(); }
        catch (Exception ex) { Notice("Dit project kan niet worden geopend. " + ex.Message); return; }
        _settings.ProjectFolder = ClaudeProject.Normalize(folder); // the session keeps its own copy of the settings
        _saveSettings();
        Refresh();
        RefreshConversations();
        ProjectChanged?.Invoke();
        InputBox.Focus();
    }

    // ================================================================== the panels on both sides

    private const double ConversationsWidth = 300, FlowsWidth = 360, ChatMinWidth = 380;

    private double SidesWidth => (_settings.ProjectConversationsOpen ? ConversationsWidth : 0) + (_settings.ProjectFlowsOpen ? FlowsWidth : 0);

    private void AttachSides()
    {
        FlowsPanel.CollapseRequested += () => SetSideOpen(left: false, open: false);
        FlowsButton.Click += (_, _) => SetSideOpen(left: false, !_settings.ProjectFlowsOpen);
        ConversationsPanel.Closed += () => SetSideOpen(left: true, open: false);
        ConversationsButton.Click += (_, _) => SetSideOpen(left: true, !_settings.ProjectConversationsOpen);
        _conversationsTimer.Tick += (_, _) => { _conversationsTimer.Stop(); _ = LoadConversationsAsync(); };
        RefreshConversations();
    }

    private void ShowSides()
    {
        bool conversations = _settings.ProjectConversationsOpen, flows = _settings.ProjectFlowsOpen;
        ConversationsColumn.Width = new GridLength(conversations ? ConversationsWidth : 0);
        ConversationsBorder.Visibility = conversations ? Visibility.Visible : Visibility.Collapsed;
        FlowsColumn.Width = new GridLength(flows ? FlowsWidth : 0);
        FlowsBorder.Visibility = flows ? Visibility.Visible : Visibility.Collapsed;
        MinWidth = ChatMinWidth + SidesWidth;
    }

    private void SetSideOpen(bool left, bool open)
    {
        if (open == (left ? _settings.ProjectConversationsOpen : _settings.ProjectFlowsOpen)) return;
        double panel = left ? ConversationsWidth : FlowsWidth, width = Width, x = Left;
        if (left) _settings.ProjectConversationsOpen = open; else _settings.ProjectFlowsOpen = open;
        // On the main screen the window stays inside the work area; elsewhere inside all screens together.
        var area = SystemParameters.WorkArea;
        if (!area.Contains(new Point(x + width / 2, Math.Clamp(Top + 20, area.Top, area.Bottom))))
            area = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        double min = ChatMinWidth + SidesWidth;
        double wide = Math.Max(min, open ? Math.Min(width + panel, area.Width) : width - panel);
        if (left) x += open ? -panel : panel;
        if (open) x = Math.Max(area.Left, Math.Min(x, area.Right - wide)); // no room on that side: it grows to the other
        if (!open) Width = wide; // the smallest width goes up before, and down after, the width itself
        ShowSides();
        Width = wide;
        Left = x;
        _saveSettings();
        RememberBounds();
        if (left && open) { ConversationsPanel.FocusSearch(); RefreshConversations(); }
    }

    // ================================================================== the list of conversations

    private readonly DispatcherTimer _conversationsTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _wasBusy;

    /// <summary>Something changed in the list: read it again, once for a few changes in a row.</summary>
    private void RefreshConversations()
    {
        if (!_settings.ProjectConversationsOpen) return;
        _conversationsTimer.Stop();
        _conversationsTimer.Start();
    }

    private async Task LoadConversationsAsync()
    {
        try { await ConversationsPanel.LoadAsync(_session); }
        catch (Exception ex) { VoxLog.Write("Gesprekkenlijst laden mislukt: " + ex.Message); }
    }
}
