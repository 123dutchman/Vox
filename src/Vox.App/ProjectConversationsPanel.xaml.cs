using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.App;

/// <summary>
/// The list of conversations over the project chat: those of Vox, and those of the user's own Claude Code (to read, and
/// to continue in a copy), with a search box.
/// </summary>
public partial class ProjectConversationsPanel : UserControl
{
    private static readonly Brush Subtle = new SolidColorBrush(Color.FromRgb(0xA0, 0xA4, 0xB0));
    private static readonly Brush RowBg = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
    private static readonly Brush RowHover = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CurrentBorder = new SolidColorBrush(Color.FromRgb(0x7F, 0xA2, 0xFF));

    private VoxSession? _session;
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

    /// <summary>Reads the lists again (in the background: there can be more than a hundred files).</summary>
    public async Task LoadAsync(VoxSession session, bool keepSearch = false)
    {
        _session = session;
        int load = ++_load;
        if (!keepSearch) SearchBox.Text = "";
        _app = null;
        _own = [];
        Render();
        var (own, app) = await Task.Run(() => (session.ProjectConversations(), session.AppConversations()));
        if (load != _load) return; // opened again meanwhile
        (_own, _app) = (own, app);
        Render();
        SearchBox.Focus();
    }

    private void Render()
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListPanel.Children.Clear();
        if (_app is null) { ListPanel.Children.Add(Hint("Gesprekken laden…")); return; }
        var words = SearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool Match(string title) => words.All(w => title.Contains(w, StringComparison.CurrentCultureIgnoreCase));

        var own = _own.Where(c => Match(c.Title)).ToList();
        Header("In Vox", own.Count, _own.Count);
        if (own.Count == 0) ListPanel.Children.Add(Hint(_own.Count == 0 ? "Nog geen gesprekken in Vox." : "Niets gevonden."));
        foreach (var c in own)
            ListPanel.Children.Add(Row(c.Title, ProjectConversationMenu.When(c.LastUsedUtc) + (c.Current ? " · nu open" : ""), c.Current,
                () => OwnChosen?.Invoke(c), () => OwnRemoved?.Invoke(c)));

        var app = _app.Where(c => Match(c.Title)).ToList();
        Header("Uit Claude Code", app.Count, _app.Count);
        if (app.Count == 0) ListPanel.Children.Add(Hint(_app.Count == 0 ? "Geen gesprekken van Claude Code in deze map op deze pc." : "Niets gevonden."));
        foreach (var c in app)
            ListPanel.Children.Add(Row(c.Title, ProjectConversationMenu.When(c.LastUsedUtc) + " · " + Size(c.Bytes), false, () => AppChosen?.Invoke(c), null));
    }

    private void Header(string text, int shown, int total) => ListPanel.Children.Add(new TextBlock
    {
        Text = $"{text} ({(shown == total ? total.ToString() : $"{shown} van {total}")})",
        FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Subtle, Margin = new Thickness(2, 10, 0, 4),
    });

    private static TextBlock Hint(string text) => new() { Text = text, Foreground = Subtle, FontSize = 13.5, Margin = new Thickness(2, 2, 0, 4), TextWrapping = TextWrapping.Wrap };

    private static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} kB" : $"{bytes / 1024.0 / 1024:0.0} MB";

    private Border Row(string title, string sub, bool current, Action open, Action? remove)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = sub, FontSize = 12.5, Foreground = Subtle });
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
