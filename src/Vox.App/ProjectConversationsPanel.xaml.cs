using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>
/// All conversations, beside the project chat: those of Vox in this project and in the other ones, and those of the user's
/// own Claude Code (to read, and to continue in a copy), with a search box.
/// </summary>
public partial class ProjectConversationsPanel : UserControl
{
    private static readonly Brush Subtle = new SolidColorBrush(Color.FromRgb(0xA0, 0xA4, 0xB0));
    private static readonly Brush RowBg = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
    private static readonly Brush RowHover = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CurrentBorder = new SolidColorBrush(Color.FromRgb(0x7F, 0xA2, 0xFF));

    private const int FirstShown = 8, FirstShownOther = 3;
    private readonly HashSet<string> _all = []; // headings the user asked to see everything of
    private string? _folder;
    private IReadOnlyList<(string Folder, IReadOnlyList<ProjectConversation> Conversations)> _others = [];
    private IReadOnlyList<ProjectConversation> _own = [];
    private IReadOnlyList<AppConversation>? _app; // null: still loading
    private int _load;

    public ProjectConversationsPanel()
    {
        InitializeComponent();
        SearchBox.TextChanged += (_, _) => Render();
        ClosePanelButton.Click += (_, _) => Closed?.Invoke();
        NewConversationButton.Click += (_, _) => NewRequested?.Invoke();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Closed?.Invoke(); } };
    }

    public event Action? Closed;
    public event Action? NewRequested;
    public event Action<ProjectConversation>? OwnChosen;
    public event Action<ProjectConversation>? OwnRemoved;
    public event Action<AppConversation>? AppChosen;
    /// <summary>A conversation of Vox in another project (its folder).</summary>
    public event Action<string, ProjectConversation>? OtherChosen;

    public void FocusSearch() => SearchBox.Focus();

    /// <summary>Reads the lists again (in the background: there can be more than a hundred files).</summary>
    public async Task LoadAsync(VoxSession session)
    {
        int load = ++_load;
        var folder = session.ProjectFolder;
        if (_app is null || !string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase))
        {
            (_folder, _app, _own, _others) = (folder, null, [], []);
            _all.Clear();
            Render();
        }
        var (own, others, app) = await Task.Run(() => (session.ProjectConversations(), session.OtherProjectConversations(), session.AppConversations()));
        if (load != _load) return; // read again meanwhile
        (_own, _others, _app) = (own, others, app);
        Render();
    }

    private void Render()
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NewConversationButton.IsEnabled = _folder is not null;
        ListPanel.Children.Clear();
        if (_app is null) { ListPanel.Children.Add(Hint("Gesprekken laden…")); return; }
        var words = SearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool Match(string title) => words.All(w => title.Contains(w, StringComparison.CurrentCultureIgnoreCase));

        if (_folder is not null)
        {
            Section(ClaudeProject.Name(_folder), _own, c => Match(c.Title), FirstShown, "Nog geen gesprekken in dit project.",
                c => Row(c.Title, When.Short(c.LastUsedUtc) + (c.Current ? " · nu open" : ""), c.Current, () => OwnChosen?.Invoke(c), () => OwnRemoved?.Invoke(c)));
            Section("Uit Claude Code", _app, c => Match(c.Title), FirstShown, "Geen gesprekken van Claude Code in deze map op deze pc.",
                c => Row(c.Title, When.Short(c.LastUsedUtc) + " · " + Size(c.Bytes), false, () => AppChosen?.Invoke(c), null));
        }
        foreach (var (folder, conversations) in _others)
            if (words.Length == 0 || conversations.Any(c => Match(c.Title)))
                Section(ClaudeProject.Name(folder), conversations, c => Match(c.Title), FirstShownOther, "",
                    c => Row(c.Title, When.Short(c.LastUsedUtc), false, () => OtherChosen?.Invoke(folder, c), null), key: folder);
        if (ListPanel.Children.Count == 0) ListPanel.Children.Add(Hint(words.Length > 0 ? "Niets gevonden." : "Nog geen gesprekken in Vox."));
    }

    /// <summary>A heading with its conversations: the first few, and the rest after a click. Searching shows all that is found.</summary>
    private void Section<T>(string title, IReadOnlyList<T> items, Func<T, bool> match, int first, string none, Func<T, Border> row, string? key = null)
    {
        key ??= title;
        var found = items.Where(match).ToList();
        ListPanel.Children.Add(new TextBlock
        {
            Text = $"{title} ({(found.Count == items.Count ? items.Count.ToString() : $"{found.Count} van {items.Count}")})", ToolTip = key,
            FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Subtle, Margin = new Thickness(2, 12, 0, 5), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (found.Count == 0) { ListPanel.Children.Add(Hint(items.Count == 0 ? none : "Niets gevonden.")); return; }
        // One more row is shorter than a button that shows it.
        bool all = SearchBox.Text.Trim().Length > 0 || _all.Contains(key) || found.Count <= first + 1;
        foreach (var c in all ? found : found.Take(first)) ListPanel.Children.Add(row(c));
        if (all) return;
        var more = new Button { Style = (Style)FindResource("ChatButton"), Content = $"Toon {found.Count - first} meer", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 2) };
        more.Click += (_, _) => { _all.Add(key); Render(); };
        ListPanel.Children.Add(more);
    }

    private static TextBlock Hint(string text) => new() { Text = text, Foreground = Subtle, FontSize = 13.5, Margin = new Thickness(2, 2, 0, 4), TextWrapping = TextWrapping.Wrap };

    private static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} kB" : $"{bytes / 1024.0 / 1024:0.0} MB";

    private Border Row(string title, string sub, bool current, Action open, Action? remove)
    {
        if (title.EndsWith(ClaudeProject.RewoundMark, StringComparison.Ordinal)) // at the end of a long title it would not be seen
            (title, sub) = (title[..^ClaudeProject.RewoundMark.Length], sub + " · vóór terugspoelen");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = sub, FontSize = 12.5, Foreground = Subtle, TextTrimming = TextTrimming.CharacterEllipsis });
        grid.Children.Add(text);
        if (remove is not null)
        {
            var b = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE74D", FontSize = 12, ToolTip = "Uit de lijst halen" };
            b.Click += (_, e) => { e.Handled = true; remove(); };
            Grid.SetColumn(b, 1);
            grid.Children.Add(b);
        }
        var row = new Border
        {
            Child = grid, Background = RowBg, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 7, 6, 8), Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand, ToolTip = title, BorderThickness = new Thickness(1), BorderBrush = current ? CurrentBorder : Brushes.Transparent,
        };
        row.MouseEnter += (_, _) => row.Background = RowHover;
        row.MouseLeave += (_, _) => row.Background = RowBg;
        // (The remove button handles its own click, so it does not open the conversation.)
        row.MouseLeftButtonUp += (_, _) => open();
        return row;
    }
}
