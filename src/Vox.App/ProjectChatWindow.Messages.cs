using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vox.Core.Claude;
using Vox.Shared;

namespace Vox.App;

/// <summary>
/// Requests and answers with, under them while the mouse is over them, what can be done with that message: copy it, and
/// for a request also change it or go back to it. Going back leaves the conversation as it was in the list.
/// </summary>
public partial class ProjectChatWindow
{
    private const string IconCopy = "\uE8C8", IconDone = "\uE73E", IconEdit = "\uE70F", IconRewind = "\uE7A7";
    private bool _rewinding;

    private FrameworkElement Request(ProjectEntry e)
    {
        var bubble = new Border
        {
            Background = UserBg, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 9, 14, 10), Margin = new Thickness(48, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right, Child = RequestBody(e), ToolTip = e.Detail,
        };
        var root = new StackPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 16, 0, 2) };
        root.Children.Add(bubble);
        var actions = Actions(root, e, right: true);
        if (_view is null && e.Uuid is not null) // a conversation of the Claude Code app is only read here
        {
            actions.Children.Add(Action(IconRewind, "Terugspoelen naar vóór dit bericht", _ => OpenRewind(e, root, bubble, actions)));
            // A test flow is a long request made by Vox: change the flow itself instead.
            if (e.Detail is null) actions.Children.Add(Action(IconEdit, "Bericht bewerken en opnieuw versturen", _ => OpenEdit(e, root, bubble, actions)));
        }
        actions.Children.Add(e.Text.Length == 0 && e.Images.Count > 0 ? CopyAction(() => Task.FromResult(CopyPicture(e.Images[0]))) : CopyAction(e.Text));
        return root;
    }

    private FrameworkElement Answer(ProjectEntry e)
    {
        var root = new StackPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 10, 0, 2) };
        root.Children.Add(MarkdownView.Build(e.Text, _transcript.Folder, TextSize, ShowPicture));
        var actions = Actions(root, e, right: false);
        actions.Children.Insert(0, CopyAction(e.Text));
        return root;
    }

    /// <summary>The row under a message. It always takes its room, so nothing moves when the mouse passes.</summary>
    private static StackPanel Actions(StackPanel message, ProjectEntry e, bool right)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Height = 26, Opacity = 0, HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = right ? new Thickness(0) : new Thickness(-6, 0, 0, 0) };
        row.Children.Add(new TextBlock
        {
            Text = When.Short(e.TimeUtc), ToolTip = e.TimeUtc.ToLocalTime().ToString("dddd d MMMM yyyy HH:mm", new System.Globalization.CultureInfo("nl-NL")),
            Foreground = Subtle, FontSize = SmallSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0),
        });
        message.Children.Add(row);
        message.MouseEnter += (_, _) => row.Opacity = 1;
        message.MouseLeave += (_, _) => row.Opacity = 0;
        return row;
    }

    private Button Action(string icon, string tip, Action<Button> click)
    {
        var button = new Button { Style = (Style)FindResource("IconButton"), Content = icon, ToolTip = tip, Width = 26, Height = 26, FontSize = 13, Foreground = Subtle };
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => click(button);
        return button;
    }

    private Button CopyAction(string text) => CopyAction(() => CopyAsync(text));

    private Button CopyAction(Func<Task<bool>> copy) => Action(IconCopy, "Kopiëren", async b =>
    {
        if (!await copy()) { Notice("Kopiëren lukte niet: een ander programma houdt het klembord bezet. Probeer het nog eens."); return; }
        b.Content = IconDone;
        await Task.Delay(1500);
        b.Content = IconCopy;
    });

    /// <summary>Another program can hold the clipboard for a moment: try a few times.</summary>
    private static async Task<bool> CopyAsync(string text)
    {
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(text, copy: true); return true; }
            catch (ExternalException) { await Task.Delay(60); }
        }
        return false;
    }

    // ================================================================== change a request, or go back to it

    private void OpenEdit(ProjectEntry e, StackPanel root, Border bubble, StackPanel actions)
    {
        if (_live.Busy) { Notice(BusyNotice); return; }
        var box = new TextBox { Text = e.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = TextSize };
        System.Windows.Automation.AutomationProperties.SetName(box, "Bericht bewerken");
        var tray = new ImageTray();
        Prepare(tray, box);
        tray.Set(e.Images);
        var editor = new StackPanel();
        editor.Children.Add(tray);
        editor.Children.Add(box);
        var send = OpenPanel(e, root, bubble, actions, editor, "Het gesprek gaat vanaf dit bericht opnieuw verder. Zoals het nu is, blijft het bewaard bij de gesprekken.", "Versturen",
            async files =>
            {
                var text = box.Text.Trim();
                var images = tray.Images.ToList();
                if (text.Length + images.Count > 0 && await RewindAsync(e, files)) await SendToClaudeAsync(text, images);
            });
        _editing = (editor, tray);
        void CanSend() => send.IsEnabled = box.Text.Trim().Length + tray.Images.Count > 0;
        box.TextChanged += (_, _) => CanSend();
        tray.Changed += CanSend;
        box.PreviewKeyDown += (_, k) =>
        {
            if (k.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
            k.Handled = true;
            if (send.IsEnabled) send.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        };
        Activate();
        box.Focus();
        box.CaretIndex = box.Text.Length;
    }

    private void OpenRewind(ProjectEntry e, StackPanel root, Border bubble, StackPanel actions)
    {
        if (_live.Busy) { Notice(BusyNotice); return; }
        OpenPanel(e, root, bubble, actions, null, "Terug naar vóór dit bericht? Dit bericht en alles erna verdwijnt uit dit gesprek. Zoals het nu is, blijft het bewaard bij de gesprekken.", "Terugspoelen",
            async files =>
            {
                if (!await RewindAsync(e, files)) return;
                // The request is ready to be sent again, unless the user was typing something else.
                if (e.Detail is null && InputBox.Text.Trim().Length == 0 && Tray.Images.Count == 0) { InputBox.Text = e.Text; Tray.Set(e.Images); }
                InputBox.Focus();
                InputBox.CaretIndex = InputBox.Text.Length;
            });
    }

    /// <summary>The panel under (or, with a box, in place of) a request, with the choice to put files back too.</summary>
    private Button OpenPanel(ProjectEntry e, StackPanel root, Border bubble, StackPanel actions, FrameworkElement? box, string explain, string label, Func<bool, Task> go)
    {
        _closePanel?.Invoke(); // one at a time
        var changed = _live.ChangedSince(e);
        var body = new StackPanel();
        if (box is not null) { box.Margin = new Thickness(0, 0, 0, 8); body.Children.Add(box); }
        body.Children.Add(new TextBlock { Text = explain, TextWrapping = TextWrapping.Wrap, FontSize = StepSize, LineHeight = Leading(StepSize), Foreground = Subtle });
        CheckBox? files = null;
        if (changed.Count > 0)
        {
            const int named = 4;
            var names = string.Join(", ", changed.Take(named).Select(f => System.IO.Path.GetFileName(f.Path))) + (changed.Count > named ? $" en {changed.Count - named} meer" : "");
            files = new CheckBox
            {
                Margin = new Thickness(0, 8, 0, 0), Focusable = false,
                Content = new TextBlock { Text = $"Zet ook de bestanden terug die sindsdien zijn gewijzigd: {names}", TextWrapping = TextWrapping.Wrap, FontSize = StepSize },
                ToolTip = string.Join("\n", changed.Take(20).Select(f => Relative(f.Path) + (f.Created ? "  (nieuw: gaat naar de prullenbak)" : "")))
                    + "\n\nHeb je dezelfde regels daarna zelf gewijzigd, dan blijft dat bestand zoals het is. Wat een opdracht (zoals een script) veranderde, komt niet terug.",
            };
            body.Children.Add(files);
        }
        var ok = new Button { Style = (Style)FindResource("PrimaryChoice"), Content = new TextBlock { Text = label, Foreground = PrimaryText } };
        var cancel = new Button { Style = (Style)FindResource("ChatButton"), Content = "Annuleren", Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        body.Children.Add(buttons);
        var panel = new Border { Background = CardBg, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(48, box is null ? 8 : 0, 0, 8), Child = body };

        if (box is not null) bubble.Visibility = Visibility.Collapsed;
        actions.Visibility = Visibility.Collapsed;
        root.Children.Add(panel);
        void Close()
        {
            root.Children.Remove(panel);
            bubble.Visibility = actions.Visibility = Visibility.Visible;
            _closePanel = null;
            _editing = null;
        }
        _closePanel = Close;
        cancel.Click += (_, _) => Close();
        panel.PreviewKeyDown += (_, k) => { if (k.Key == Key.Escape) { k.Handled = true; Close(); } };
        ok.Click += async (_, _) =>
        {
            if (_rewinding) return;
            ok.IsEnabled = cancel.IsEnabled = false;
            try { await go(files?.IsChecked == true); }
            finally { ok.IsEnabled = cancel.IsEnabled = true; }
        };
        Dispatcher.BeginInvoke(() => panel.BringIntoView(), DispatcherPriority.Background);
        return ok;
    }

    private Action? _closePanel;

    private async Task<bool> RewindAsync(ProjectEntry e, bool files)
    {
        if (_live.Busy) { Notice(BusyNotice); return false; }
        _rewinding = true;
        try
        {
            var left = await _session.RewindProjectAsync(e, files);
            if (left.Count > 0)
                Notice("Het gesprek is teruggespoeld, maar deze bestanden zijn niet teruggezet:\n\n"
                    + string.Join("\n", left.Take(10).Select(r => $"• {Relative(r.Path)}: {r.Problem}")) + (left.Count > 10 ? $"\n… en {left.Count - 10} meer" : ""));
            return true;
        }
        catch (Exception ex)
        {
            VoxLog.Write("Terugspoelen mislukt: " + ex.Message);
            Notice("Terugspoelen lukte niet. " + ex.Message);
            return false;
        }
        finally { _rewinding = false; }
    }
}
