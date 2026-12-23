using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Vox.Core;
using Vox.Core.Tools;

namespace Vox.App;

public partial class OverlayWindow : Window
{
    private readonly VoxSession _session;
    private readonly VoxSettings _settings;
    private readonly Action _saveSettings;
    private readonly Action _openSettings;
    private readonly Action _quit;

    private readonly ObservableCollection<ConversationEntry> _history = [];
    private ConversationEntry? _currentUser;
    private ConversationEntry? _currentAssistant;
    private bool _awaitingUser = true;

    private IntPtr _hwnd;
    private IntPtr _prevForeground;
    private bool _inputActive;
    private bool _menuOpen;
    private bool _collapsed;
    private DateTime _lastWantedExpanded = DateTime.UtcNow;
    private DateTime _keepExpandedUntil = DateTime.UtcNow.AddSeconds(5);
    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _hideAnswerTimer;
    private readonly List<string> _sent = [];
    private int _sentIndex = -1;
    private VoxStatus _status = VoxStatus.Disconnected;
    private float _micLevel;

    private static readonly Brush NormalAnswerBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF5));
    private static readonly Brush ErrorAnswerBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x9B, 0x9F));

    public OverlayWindow(VoxSession session, VoxSettings settings, Action saveSettings, Action openSettings, Action quit)
    {
        InitializeComponent();
        _session = session;
        _settings = settings;
        _saveSettings = saveSettings;
        _openSettings = openSettings;
        _quit = quit;

        HistoryList.ItemsSource = _history;

        _collapseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => CheckCollapse(), Dispatcher);
        _hideAnswerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _hideAnswerTimer.Tick += (_, _) => { _hideAnswerTimer.Stop(); AnswerPanel.Visibility = Visibility.Collapsed; };

        // ---------------------------------------------------------------- session events → UI thread
        _session.StatusChanged += s => Ui(() => { _status = s; UpdateStatusVisual(); });
        _session.ListeningChanged += _ => Ui(UpdateMicVisual);
        _session.MicLevel += l => Ui(() => { _micLevel = l; UpdateMicLevel(); });
        _session.UserSpeech += t => Ui(() => OnUserSpeech(t));
        _session.AssistantText += t => Ui(() => OnAssistantText(t));
        _session.AssistantTurnComplete += ms => Ui(() => OnTurnComplete(ms));
        _session.Interrupted += () => Ui(OnInterrupted);
        _session.ErrorOccurred += m => Ui(() => OnError(m));
        _session.Info += m => Ui(() => OnInfo(m));
        _session.TaskFinished += () => Ui(() => { if (_settings.FlashWhenDone) EdgeFlash.Show(); });
        _session.ToolStarted += a => Ui(() => OnToolStarted(a));
        _session.ToolFinished += a => Ui(() => OnToolFinished(a));
        _session.ComputerUseProgress += p => Ui(() => OnBackgroundProgress(p));
        _session.ComputerUseConfirmation += q => Ui(() => ShowConfirmation(q));
        ConfirmYes.Click += (_, _) => AnswerConfirmation("Ja, dat mag.");
        ConfirmNo.Click += (_, _) => AnswerConfirmation("Nee, niet doen.");
        _session.FrameSent += _ => Ui(FlashEye);

        // ---------------------------------------------------------------- input
        MicButton.MouseLeftButtonDown += MicButton_Down;
        MicButton.MouseLeftButtonUp += MicButton_Up;
        ModeButton.Click += (_, _) => ShowModeMenu();
        ProjectButton.Click += (_, _) => ShowProjectMenu();
        ResponseButton.Click += (_, _) => ShowResponseMenu();
        EyeButton.Click += (_, _) => ShowScreenMenu();
        _eyeFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _eyeFlashTimer.Tick += (_, _) => { _eyeFlashTimer.Stop(); UpdateEyeVisual(); };
        HistoryButton.Click += (_, _) => ToggleHistory();
        MoreButton.Click += (_, _) => ShowMoreMenu();
        StopButton.Click += (_, _) => _session.EmergencyStop();
        Pill.MouseEnter += (_, _) => Expand();
        Pill.MouseLeftButtonDown += (_, _) => Expand();

        InputBox.PreviewMouseLeftButtonDown += (_, _) => { if (!_inputActive) BeginTextInput(); };
        InputBox.KeyDown += InputBox_KeyDown;
        InputBox.TextChanged += (_, _) => UpdatePlaceholder();
        InputBox.GotKeyboardFocus += (_, _) => UpdatePlaceholder();
        InputBox.LostKeyboardFocus += (_, _) => UpdatePlaceholder();

        AnswerPanel.MouseEnter += (_, _) => _hideAnswerTimer.Stop();
        AnswerPanel.MouseLeave += (_, _) => RestartHideTimer(TimeSpan.FromSeconds(3));

        Deactivated += (_, _) => { if (_inputActive) EndTextInput(restoreFocus: false); };
        SizeChanged += (_, _) => Reposition();
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            Reposition();
            UpdatePlaceholder();
            UpdateMicVisual();
            UpdateResponseVisual();
            UpdateEyeVisual();
            UpdateProjectVisual();
            UpdateStatusVisual();
            _collapseTimer.Start();
        };
    }

    private void Ui(Action a) => Dispatcher.BeginInvoke(a);

    // ===================================================================== window plumbing

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        // Tool window (no Alt+Tab / taskbar) that does not steal focus when clicked.
        Native.SetExStyle(_hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, 0);
        // Hide the overlay from screen capture, so the AI never sees (or clicks) its own UI.
        // VOX_ALLOW_CAPTURE=1 keeps the overlay visible in screenshots (for development/screen recordings).
        if (Environment.GetEnvironmentVariable("VOX_ALLOW_CAPTURE") == "1") return;
        if (!Native.SetWindowDisplayAffinity(_hwnd, Native.WDA_EXCLUDEFROMCAPTURE))
            VoxLog.Write("SetWindowDisplayAffinity mislukt: " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    }

    private void Reposition()
    {
        var wa = SystemParameters.WorkArea;
        Top = wa.Top;
        Left = _settings.OverlayPosition switch
        {
            "TopLeft" => wa.Left + 8,
            "TopRight" => wa.Right - ActualWidth - 8,
            _ => wa.Left + (wa.Width - ActualWidth) / 2,
        };
    }

    /// <summary>Re-reads the shared settings after the settings window was saved.</summary>
    public void RefreshFromSettings()
    {
        UpdateProjectVisual();
        UpdatePlaceholder();
        UpdateMicVisual();
        UpdateResponseVisual();
        UpdateEyeVisual();
        Reposition();
        RenderActions(); // debug lines on or off
        if (!_settings.ShowDebugMessages)
        {
            MetaLine.Visibility = Visibility.Collapsed;
            foreach (var e in _history.Where(e => e.Role == EntryRole.Action).ToList()) _history.Remove(e);
        }
    }

    public void ToggleVisibility()
    {
        if (IsVisible) Hide();
        else { Show(); Expand(); }
    }

    // ===================================================================== collapse / expand

    private bool WantExpanded =>
        !_settings.OverlayAutoCollapse
        || IsMouseOver
        || _inputActive
        || _menuOpen
        || AnswerPanel.Visibility == Visibility.Visible
        || HistoryPanel.Visibility == Visibility.Visible
        || DateTime.UtcNow < _keepExpandedUntil;

    private void CheckCollapse()
    {
        var now = DateTime.UtcNow;
        if (WantExpanded)
        {
            _lastWantedExpanded = now;
            if (_collapsed) Expand();
        }
        else if (!_collapsed && now - _lastWantedExpanded > TimeSpan.FromSeconds(1.2))
        {
            Collapse();
        }
    }

    private void Expand()
    {
        _lastWantedExpanded = DateTime.UtcNow;
        if (!_collapsed) return;
        _collapsed = false;
        Pill.Visibility = Visibility.Collapsed;
        Expanded.Visibility = Visibility.Visible;
    }

    private void Collapse()
    {
        if (_collapsed) return;
        _collapsed = true;
        Expanded.Visibility = Visibility.Collapsed;
        Pill.Visibility = Visibility.Visible;
    }

    // ===================================================================== text input & focus

    /// <summary>Puts the cursor in the input box (hotkey or click), remembering the window to return to.</summary>
    public void BeginTextInput()
    {
        if (!IsVisible) Show();
        Expand();
        var fg = Native.GetForegroundWindow();
        if (fg != _hwnd && fg != IntPtr.Zero) _prevForeground = fg;
        Native.SetExStyle(_hwnd, 0, Native.WS_EX_NOACTIVATE);
        _inputActive = true;
        UpdateLayout();
        Native.ForceForeground(_hwnd);
        Activate();
        InputBox.Focus();
        Keyboard.Focus(InputBox);
        _session.UserStartedTyping();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    private void EndTextInput(bool restoreFocus)
    {
        if (!_inputActive) return;
        _inputActive = false;
        Native.SetExStyle(_hwnd, Native.WS_EX_NOACTIVATE, 0);
        Keyboard.ClearFocus();
        UpdatePlaceholder();
        if (restoreFocus && _prevForeground != IntPtr.Zero && Native.IsWindow(_prevForeground))
            Native.SetForegroundWindow(_prevForeground);
    }

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                Submit();
                break;
            case Key.Escape:
                e.Handled = true;
                if (InputBox.Text.Length > 0) InputBox.Clear();
                else EndTextInput(restoreFocus: true);
                break;
            case Key.Up when _sent.Count > 0:
                e.Handled = true;
                _sentIndex = _sentIndex <= 0 ? _sent.Count - 1 : _sentIndex - 1;
                InputBox.Text = _sent[_sentIndex];
                InputBox.CaretIndex = InputBox.Text.Length;
                break;
            case Key.Down when _sent.Count > 0 && _sentIndex >= 0:
                e.Handled = true;
                _sentIndex++;
                if (_sentIndex >= _sent.Count) { _sentIndex = -1; InputBox.Clear(); }
                else { InputBox.Text = _sent[_sentIndex]; InputBox.CaretIndex = InputBox.Text.Length; }
                break;
        }
    }

    private void Submit()
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        _sent.Add(text);
        _sentIndex = -1;
        InputBox.Clear();
        OnTextSent(text);
        _ = _session.SendTextAsync(text);
        EndTextInput(restoreFocus: true);
    }

    private void UpdatePlaceholder()
    {
        Placeholder.Text = $"Typ een opdracht…  ({_settings.Hotkeys.FocusInput})";
        Placeholder.Visibility = InputBox.Text.Length == 0 && !InputBox.IsKeyboardFocused
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===================================================================== listen button

    private bool _micMouseHeld;

    private void MicButton_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_session.ListeningMode == ListeningMode.PushToTalk)
        {
            _micMouseHeld = true;
            MicButton.CaptureMouse();
            _ = _session.ListenPressedAsync();
        }
        else
        {
            _ = ToggleListenAndRefreshAsync();
        }
    }

    private void MicButton_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_micMouseHeld) return;
        _micMouseHeld = false;
        MicButton.ReleaseMouseCapture();
        _session.ListenReleased();
    }

    private async Task ToggleListenAndRefreshAsync()
    {
        var before = _session.ListeningMode;
        await _session.ToggleListeningAsync();
        if (_session.ListeningMode != before)
        {
            _settings.ListeningMode = _session.ListeningMode;
            _saveSettings();
        }
        UpdateMicVisual();
    }

    private void UpdateMicVisual()
    {
        var mode = _session.ListeningMode;
        bool listening = _session.IsListening;
        ModeLabel.Text = mode switch
        {
            ListeningMode.On => "Aan",
            ListeningMode.PushToTalk => "PTT",
            _ => "Uit",
        };
        MicSlash.Visibility = mode == ListeningMode.Off ? Visibility.Visible : Visibility.Collapsed;
        MicGlyph.Foreground = mode == ListeningMode.Off ? new SolidColorBrush(Color.FromRgb(0x8A, 0x8E, 0x99)) : Brushes.White;
        MicBackground.Fill = listening
            ? (Brush)FindResource("ListenRed")
            : new SolidColorBrush(Color.FromArgb(mode == ListeningMode.Off ? (byte)0x14 : (byte)0x26, 255, 255, 255));
        MicButton.ToolTip = mode switch
        {
            ListeningMode.On => listening
                ? $"Luistert — klik om te stoppen ({_settings.Hotkeys.Listen})"
                : $"Klik om te luisteren ({_settings.Hotkeys.Listen})",
            ListeningMode.PushToTalk => $"Ingedrukt houden om te praten ({_settings.Hotkeys.Listen})",
            _ => "Microfoon staat uit — klik om luisteren aan te zetten",
        };
        PillMic.Foreground = listening ? (Brush)FindResource("ListenRed") : Brushes.White;
        PillMic.Opacity = mode == ListeningMode.Off ? 0.45 : 1.0;
        UpdateMicLevel();
    }

    private void UpdateMicLevel()
    {
        bool listening = _session.IsListening;
        double boost = listening ? Math.Min(_micLevel * 8, 0.55) : 0;
        MicLevelRing.Opacity = listening ? 0.35 : 0;
        MicLevelScale.ScaleX = MicLevelScale.ScaleY = 1 + boost;
    }

    // ===================================================================== menus

    private ContextMenu NewMenu(UIElement target)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            // The menu inherits from its button, whose font is the icon font (no letters): set a text font.
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 13,
        };
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => _menuOpen = false;
        return menu;
    }

    private static MenuItem Item(string header, bool isChecked, Action onClick)
    {
        var mi = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private void ShowModeMenu()
    {
        var menu = NewMenu(ModeButton);
        var m = _session.ListeningMode;
        menu.Items.Add(Item("Aan — handsfree, starten en stoppen met een klik", m == ListeningMode.On, () => SetMode(ListeningMode.On)));
        menu.Items.Add(Item("Push-to-talk — ingedrukt houden om te praten", m == ListeningMode.PushToTalk, () => SetMode(ListeningMode.PushToTalk)));
        menu.Items.Add(Item("Uit — microfoon dicht, alleen typen", m == ListeningMode.Off, () => SetMode(ListeningMode.Off)));
        menu.IsOpen = true;
    }

    private async void SetMode(ListeningMode mode)
    {
        await _session.SetListeningModeAsync(mode);
        _settings.ListeningMode = mode;
        _saveSettings();
        UpdateMicVisual();
        OnInfo(mode switch
        {
            ListeningMode.On => $"Luistermodus: aan. Klik op de microfoon of druk {_settings.Hotkeys.Listen} om te starten en te stoppen.",
            ListeningMode.PushToTalk => $"Luistermodus: push-to-talk. Houd {_settings.Hotkeys.Listen} of de microfoonknop ingedrukt.",
            _ => "Luistermodus: uit. De microfoon is dicht; je kunt typen.",
        });
    }

    private void ShowResponseMenu()
    {
        var menu = NewMenu(ResponseButton);
        var r = _session.ResponseMode;
        menu.Items.Add(Item("Spraak en tekst", r == ResponseMode.SpeechAndText, () => SetResponse(ResponseMode.SpeechAndText)));
        menu.Items.Add(Item("Alleen tekst (stil)", r == ResponseMode.TextOnly, () => SetResponse(ResponseMode.TextOnly)));
        menu.Items.Add(Item("Alleen spraak", r == ResponseMode.SpeechOnly, () => SetResponse(ResponseMode.SpeechOnly)));
        menu.IsOpen = true;
    }

    private void SetResponse(ResponseMode mode)
    {
        _session.SetResponseMode(mode);
        _settings.ResponseMode = mode;
        _saveSettings();
        UpdateResponseVisual();
    }

    private void UpdateResponseVisual()
    {
        var r = _session.ResponseMode;
        ResponseSpeechGlyph.Visibility = r == ResponseMode.TextOnly ? Visibility.Collapsed : Visibility.Visible;
        ResponseTextGlyph.Visibility = r == ResponseMode.SpeechOnly ? Visibility.Collapsed : Visibility.Visible;
        ResponseTextGlyph.Margin = r == ResponseMode.TextOnly ? new Thickness(0) : new Thickness(5, 0, 0, 0);
        ResponseButton.ToolTip = r switch
        {
            ResponseMode.SpeechAndText => "Antwoord: spraak en tekst",
            ResponseMode.TextOnly => "Antwoord: alleen tekst (stil)",
            _ => "Antwoord: alleen spraak",
        };
    }

    // ===================================================================== screen sharing

    private readonly DispatcherTimer _eyeFlashTimer;
    private static readonly Brush EyeOnBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF5));
    private static readonly Brush EyeOffBrush = new SolidColorBrush(Color.FromRgb(0x7C, 0x80, 0x8C));
    private static readonly Brush EyeLiveBrush = new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF));

    private void ShowScreenMenu()
    {
        var menu = NewMenu(EyeButton);
        var s = _session.ScreenSharing;
        menu.Items.Add(Item("Bij opdrachten — Vox kijkt bij elke opdracht en na elke actie", s == ScreenSharing.OnCommand, () => SetScreen(ScreenSharing.OnCommand)));
        menu.Items.Add(Item("Doorlopend — ook tussendoor, elke seconde als er iets verandert", s == ScreenSharing.Continuous, () => SetScreen(ScreenSharing.Continuous)));
        menu.Items.Add(Item("Uit — Vox ziet het scherm niet", s == ScreenSharing.Off, () => SetScreen(ScreenSharing.Off)));
        menu.IsOpen = true;
    }

    private void SetScreen(ScreenSharing mode)
    {
        _session.SetScreenSharing(mode);
        _settings.ScreenSharing = mode;
        _saveSettings();
        UpdateEyeVisual();
        OnInfo(mode switch
        {
            ScreenSharing.OnCommand => "Scherm delen: bij opdrachten. Vox kijkt mee als je iets vraagt en na elke actie.",
            ScreenSharing.Continuous => "Scherm delen: doorlopend. Vox ziet elke seconde wat er verandert (kost meer tokens).",
            _ => "Scherm delen: uit. Vox ziet je scherm niet meer.",
        });
    }

    private void UpdateEyeVisual()
    {
        var s = _session.ScreenSharing;
        EyeGlyph.Text = s == ScreenSharing.Off ? "\uED1A" : "\uE890";
        EyeGlyph.Foreground = s switch
        {
            ScreenSharing.Off => EyeOffBrush,
            ScreenSharing.Continuous => EyeLiveBrush,
            _ => EyeOnBrush,
        };
        EyeButton.ToolTip = s switch
        {
            ScreenSharing.OnCommand => "Scherm delen: bij opdrachten",
            ScreenSharing.Continuous => "Scherm delen: doorlopend",
            _ => "Scherm delen: uit",
        };
    }

    /// <summary>Brief teal blink whenever a screen frame goes to the model.</summary>
    private void FlashEye()
    {
        EyeGlyph.Foreground = EyeLiveBrush;
        EyeGlyph.Opacity = 1;
        _eyeFlashTimer.Stop();
        _eyeFlashTimer.Start();
    }

    private void ShowMoreMenu()
    {
        var menu = NewMenu(MoreButton);
        void Add(string header, Action a)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        Add("Instellingen…", _openSettings);
        if (_session.ProjectModeAvailable && _session.ProjectFolder is null) Add("Werken in een project…", () => _ = ChooseProjectAsync());
        Add("Logmap openen", () => System.Diagnostics.Process.Start("explorer.exe", VoxLog.LogDir));
        Add("Geschiedenis wissen", () => { _history.Clear(); AnswerPanel.Visibility = Visibility.Collapsed; });
        Add("Overlay verbergen", Hide);
        menu.Items.Add(new Separator());
        Add("Vox afsluiten", _quit);
        menu.IsOpen = true;
    }

    // ===================================================================== projectmodus

    private void UpdateProjectVisual()
    {
        var folder = _session.ProjectFolder;
        // Visible whenever the projectmodus can be used, also while it is off: then it opens the list of recent projects.
        ProjectButton.Visibility = folder is not null || _settings.ProjectModeAvailable ? Visibility.Visible : Visibility.Collapsed;
        ProjectButton.Opacity = folder is null ? 0.6 : 1;
        ProjectLabel.Text = folder is null ? "Project" : Vox.Core.Claude.ClaudeProject.Name(folder);
        ProjectButton.ToolTip = folder is null
            ? "Projectmodus uit. Klik om een project te kiezen; Vox onthoudt de projecten die je opende."
            : "Claude werkt in " + folder;
    }

    private void ShowProjectMenu()
    {
        var menu = NewMenu(ProjectButton);
        var current = _session.ProjectFolder;
        void Add(string header, Action a)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        if (current is not null)
        {
            Add("Chatvenster tonen", () => ShowProjectChat?.Invoke());
            Add("Nieuw gesprek in dit project", () => _ = NewProjectConversationAsync());
            var conversations = new MenuItem { Header = "Gesprekken" };
            ProjectConversationMenu.AddTo(conversations, _session, OnError, () => OnInfo("Terug in het eerdere gesprek; Claude gaat daar verder."));
            conversations.Items.Add(new Separator());
            var fromApp = new MenuItem { Header = "Uit Claude Code…" };
            fromApp.Click += (_, _) => ShowProjectConversations?.Invoke();
            conversations.Items.Add(fromApp);
            menu.Items.Add(conversations);
            var model = new MenuItem { Header = "Model: " + VoxSession.ModelLabel(_settings.ProjectModel) };
            foreach (var m in Vox.Core.Claude.ClaudeChat.Models)
            {
                var id = m.Id;
                model.Items.Add(Item(m.Label, id == _settings.ProjectModel, () => _ = SetProjectChoicesAsync(model: id)));
            }
            menu.Items.Add(model);
            var effort = new MenuItem { Header = "Denkniveau: " + EffortLabel(_settings.ProjectEffort) };
            foreach (var e in Vox.Core.Claude.ClaudeProject.Efforts)
            {
                var level = e;
                effort.Items.Add(Item(EffortLabel(level), level == _settings.ProjectEffort, () => _ = SetProjectChoicesAsync(effort: level)));
            }
            menu.Items.Add(effort);
            var scope = new MenuItem { Header = _settings.ProjectTestOwnWindowsOnly ? "Bedienen: alleen het project" : "Bedienen: hele computer" };
            scope.Items.Add(Item("Alleen het project", _settings.ProjectTestOwnWindowsOnly, () => _ = SetProjectChoicesAsync(wholeComputer: false)));
            scope.Items.Add(Item("De hele computer", !_settings.ProjectTestOwnWindowsOnly, () => _ = SetProjectChoicesAsync(wholeComputer: true)));
            menu.Items.Add(scope);
            var permission = new MenuItem { Header = _settings.ProjectAutoMode ? "Opdrachten: auto-modus" : "Opdrachten: toestemming vragen" };
            permission.Items.Add(Item("Toestemming vragen", !_settings.ProjectAutoMode, () => _ = SetProjectChoicesAsync(auto: false)));
            permission.Items.Add(Item("Auto-modus (versturen en weggooien bevestig je nog)", _settings.ProjectAutoMode, () => _ = SetProjectChoicesAsync(auto: true)));
            menu.Items.Add(permission);
            menu.Items.Add(new Separator());
        }
        var recent = Vox.Core.Claude.ClaudeProject.Recent();
        if (recent.Count > 0) menu.Items.Add(new MenuItem { Header = "Recente projecten", IsEnabled = false });
        foreach (var folder in recent)
        {
            var f = folder;
            menu.Items.Add(Item(Vox.Core.Claude.ClaudeProject.Name(f) + "  —  " + f,
                string.Equals(f, current, StringComparison.OrdinalIgnoreCase), () => _ = SetProjectAsync(f)));
        }
        Add("Andere map kiezen…", () => _ = ChooseProjectAsync());
        var others = recent.Where(f => !string.Equals(f, current, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count > 0)
        {
            var forget = new MenuItem { Header = "Uit de lijst halen" };
            foreach (var folder in others)
            {
                var f = folder;
                var mi = new MenuItem { Header = Vox.Core.Claude.ClaudeProject.Name(f) + "  —  " + f };
                mi.Click += (_, _) => Vox.Core.Claude.ClaudeProject.ForgetRecent(f);
                forget.Items.Add(mi);
            }
            menu.Items.Add(forget);
        }
        if (current is not null)
        {
            menu.Items.Add(new Separator());
            Add("Projectmodus uit", () => _ = SetProjectAsync(""));
        }
        menu.IsOpen = true;
    }

    private async Task ChooseProjectAsync()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Kies de projectmap voor Claude" };
        if (_session.ProjectFolder is { } current) dialog.InitialDirectory = current;
        if (dialog.ShowDialog() == true) await SetProjectAsync(dialog.FolderName);
    }

    private async Task SetProjectAsync(string folder)
    {
        try { await _session.SetProjectFolderAsync(folder); }
        catch (Exception ex) { OnError("Projectmap: " + ex.Message); return; }
        _settings.ProjectFolder = _session.ProjectFolder ?? "";
        _saveSettings();
        UpdateProjectVisual();
        ProjectChoicesChanged?.Invoke();
        OnInfo(_session.ProjectFolder is { } f
            ? $"Claude werkt nu in {Vox.Core.Claude.ClaudeProject.Name(f)}."
              + (Vox.Core.Claude.ClaudeProject.Conversation(f, _settings.ClaudeAccount) is null ? "" : " Het vorige gesprek in dit project gaat verder.")
            : "Projectmodus uit: Claude werkt weer zonder toegang tot je bestanden.");
    }

    /// <summary>Set by the app: shows the project chat window.</summary>
    public Action? ShowProjectChat { get; set; }
    /// <summary>Opens the project chat with the list of all conversations, also those of the user's own Claude Code.</summary>
    public Action? ShowProjectConversations { get; set; }

    /// <summary>Set by the app: the project (or its model, effort or scope) changed here.</summary>
    public Action? ProjectChoicesChanged { get; set; }

    internal static string EffortLabel(string effort) => effort switch
    {
        "low" => "laag",
        "medium" => "gemiddeld",
        "high" => "hoog",
        "xhigh" => "zeer hoog",
        _ => effort,
    };

    private async Task SetProjectChoicesAsync(string? model = null, string? effort = null, bool? wholeComputer = null, bool? auto = null)
    {
        // The session keeps its own copy of the settings: both change.
        if (model is not null) _settings.ProjectModel = model;
        if (effort is not null) _settings.ProjectEffort = effort;
        if (wholeComputer is { } whole) _settings.ProjectTestOwnWindowsOnly = !whole;
        if (auto is { } on) _settings.ProjectAutoMode = on;
        _saveSettings();
        try { await _session.SetProjectChoicesAsync(model, effort, wholeComputer, auto); }
        catch (Exception ex) { OnError("Projectkeuze: " + ex.Message); return; }
        ProjectChoicesChanged?.Invoke();
        OnInfo($"Projectwerk: {VoxSession.ModelLabel(_settings.ProjectModel)}, denkniveau {EffortLabel(_settings.ProjectEffort)}, " +
               (_settings.ProjectTestOwnWindowsOnly ? "alleen het project bedienen" : "hele computer bedienen") +
               (_settings.ProjectAutoMode ? ", auto-modus aan." : "."));
    }

    private async Task NewProjectConversationAsync()
    {
        await _session.NewProjectConversationAsync();
        OnInfo("Nieuw gesprek. Het vorige blijft bewaard: terug via Project → Gesprekken of de klok in het chatvenster.");
    }

    private void ToggleHistory()
    {
        bool show = HistoryPanel.Visibility != Visibility.Visible;
        HistoryPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            AnswerPanel.Visibility = Visibility.Collapsed;
            HistoryScroll.ScrollToEnd();
        }
    }

    // ===================================================================== status

    private void UpdateStatusVisual()
    {
        (Color color, string text) = _status switch
        {
            VoxStatus.Connecting => (Color.FromRgb(0xF5, 0xA5, 0x24), "Verbinden…"),
            VoxStatus.Idle => (Color.FromRgb(0x3F, 0xB9, 0x50), "Klaar"),
            VoxStatus.Listening => (Color.FromRgb(0xE5, 0x48, 0x4D), "Luistert"),
            VoxStatus.Thinking => (Color.FromRgb(0xA7, 0x8B, 0xFA), "Denkt na"),
            VoxStatus.Speaking => (Color.FromRgb(0x4C, 0x9A, 0xFF), "Spreekt"),
            VoxStatus.Acting => (Color.FromRgb(0x2D, 0xD4, 0xBF), "Voert uit"),
            VoxStatus.Error => (Color.FromRgb(0xFF, 0x5F, 0x5F), "Fout — zie melding"),
            _ => (Color.FromRgb(0x6B, 0x72, 0x80), "Niet verbonden (verbindt bij je eerste opdracht)"),
        };
        var brush = new SolidColorBrush(color);
        StatusDot.Fill = brush;
        PillDot.Fill = brush;
        StatusHost.ToolTip = text;
        PillLabel.Text = _status switch
        {
            VoxStatus.Listening => "Luistert",
            VoxStatus.Thinking => "Denkt na",
            VoxStatus.Speaking => "Spreekt",
            VoxStatus.Acting => "Voert uit",
            VoxStatus.Connecting => "Verbinden",
            VoxStatus.Error => "Fout",
            _ => "Vox",
        };
        UpdateMicVisual();
    }

    // ===================================================================== conversation

    private bool ShowsText => _session.ResponseMode != ResponseMode.SpeechOnly || (_actionLines.Count > 0 && _settings.ShowDebugMessages);

    private void AddHistory(ConversationEntry e)
    {
        _history.Add(e);
        while (_history.Count > 200) _history.RemoveAt(0);
        if (HistoryPanel.Visibility == Visibility.Visible) HistoryScroll.ScrollToEnd();
    }

    private void StartNewTurnDisplay()
    {
        AnswerText.Text = "";
        AnswerText.Foreground = NormalAnswerBrush;
        MetaLine.Visibility = Visibility.Collapsed;
        ActionsText.Text = "";
        ActionsText.Visibility = Visibility.Collapsed;
        _actionLines.Clear();
        _currentAssistant = null;
        _awaitingUser = false;
    }

    // ----------------------------------------------------------------- actions

    private readonly List<(string Id, string Line)> _actionLines = [];
    private readonly Dictionary<string, ConversationEntry> _actionEntries = [];

    private string? _backgroundActionId;

    /// <summary>The background task reports its current step: show it on its action line.</summary>
    private void OnBackgroundProgress(string step)
    {
        int i = _backgroundActionId is null ? -1 : _actionLines.FindIndex(l => l.Id == _backgroundActionId);
        if (i < 0) return;
        var line = _actionLines[i].Line;
        int cut = line.IndexOf(" — ", StringComparison.Ordinal);
        _actionLines[i] = (_backgroundActionId!, (cut >= 0 ? line[..cut] : line.TrimEnd(' ', '…')) + " — " + step);
        RenderActions();
        if (!_settings.ShowDebugMessages) return;
        ShowAnswerPanel();
        RestartHideTimer(TimeSpan.FromSeconds(20));
    }

    private void ShowConfirmation(string? question)
    {
        if (question is null)
        {
            ConfirmPanel.Visibility = Visibility.Collapsed;
            return;
        }
        ConfirmText.Text = "Mag Vox deze stap doen? " + question;
        ConfirmPanel.Visibility = Visibility.Visible;
        ShowAnswerPanel();
        _hideAnswerTimer.Stop();
    }

    /// <summary>The buttons answer like the user would by typing, so the conversation model hears it too.</summary>
    private void AnswerConfirmation(string text)
    {
        ConfirmPanel.Visibility = Visibility.Collapsed;
        OnTextSent(text);
        _ = _session.SendTextAsync(text);
    }

    // Click-through is asked for by every action that clicks under the overlay; several can overlap (a background task
    // and the conversation model). Counted, so the last one to finish turns it off, and guarded by a timer: the
    // overlay must never stay unclickable (it holds the stop button).
    private int _clickThroughCount;
    private DateTime _clickThroughSinceUtc;
    private DispatcherTimer? _clickThroughGuard;
    private static readonly TimeSpan MaxClickThrough = TimeSpan.FromSeconds(15);

    /// <summary>Lets mouse clicks pass through the overlay (Vox clicks what lies under it). Always called in pairs.</summary>
    public void SetClickThrough(bool on)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (on)
        {
            if (_clickThroughCount++ == 0) _clickThroughSinceUtc = DateTime.UtcNow;
            ApplyClickThrough(true);
            _clickThroughGuard ??= NewClickThroughGuard();
            _clickThroughGuard.Start();
        }
        else if (_clickThroughCount > 0 && --_clickThroughCount == 0) ApplyClickThrough(false);
    }

    private void ApplyClickThrough(bool on) =>
        Native.SetExStyle(_hwnd, on ? Native.WS_EX_TRANSPARENT : 0, on ? 0 : Native.WS_EX_TRANSPARENT);

    private bool IsClickThrough => (Native.GetExStyle(_hwnd) & Native.WS_EX_TRANSPARENT) != 0;

    /// <summary>Every second: click-through that outlived its actions (or lasts too long) is undone and logged.</summary>
    private DispatcherTimer NewClickThroughGuard()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (_, _) =>
        {
            if (_hwnd == IntPtr.Zero) return;
            if (_clickThroughCount == 0)
            {
                if (IsClickThrough)
                {
                    VoxLog.Write("Overlay liet klikken door zonder lopende actie; hersteld");
                    ApplyClickThrough(false);
                }
                t.Stop();
            }
            else if (DateTime.UtcNow - _clickThroughSinceUtc > MaxClickThrough)
            {
                VoxLog.Write($"Overlay liet al {(DateTime.UtcNow - _clickThroughSinceUtc).TotalSeconds:0} s klikken door ({_clickThroughCount} actie(s) open); hersteld");
                _clickThroughCount = 0;
                ApplyClickThrough(false);
                t.Stop();
            }
        };
        return t;
    }

    private void OnToolStarted(ToolActivity a)
    {
        _toolsThisTurn = true;
        if (a.Name is "computer_use_task" or "computer_use_continue") _backgroundActionId = a.Id;
        if (_awaitingUser && _currentAssistant is null && _actionLines.Count == 0)
        {
            // Actions without a visible user line (e.g. no transcription yet): keep the user line, clear the rest.
            AnswerText.Text = "";
            MetaLine.Visibility = Visibility.Collapsed;
        }
        _actionLines.Add((a.Id, "▸ " + a.Display + " …"));
        RenderActions();
        if (!_settings.ShowDebugMessages) return; // debug lines hidden: no action entries, no panel just for actions
        var entry = new ConversationEntry(EntryRole.Action) { Text = a.Display };
        _actionEntries[a.Id] = entry;
        AddHistory(entry);
        ShowAnswerPanel();
    }

    private void OnToolFinished(ToolActivity a)
    {
        int i = _actionLines.FindIndex(l => l.Id == a.Id);
        var line = (a.Ok == true ? "✓ " : "✗ ") + a.Display + (a.Ok == true ? "" : " — " + a.Message);
        if (i >= 0) _actionLines[i] = (a.Id, line);
        else _actionLines.Add((a.Id, line));
        RenderActions();
        if (_actionEntries.Remove(a.Id, out var entry))
        {
            entry.Text = a.Ok == true ? a.Display : $"{a.Display} — mislukt: {a.Message}";
            entry.LatencyMs = (int)a.DurationMs;
        }
        if (_status != VoxStatus.Speaking && _status != VoxStatus.Thinking)
            RestartHideTimer(TimeSpan.FromSeconds(8));
    }

    private void RenderActions()
    {
        ActionsText.Text = string.Join("\n", _actionLines.TakeLast(6).Select(l => l.Line));
        ActionsText.Visibility = _actionLines.Count > 0 && (_settings.ShowDebugMessages || _settings.ProjectModeActive) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Called before Vox types: give the keyboard back to the window the user was working in.</summary>
    public void RestoreUserFocus()
    {
        if (_inputActive)
        {
            EndTextInput(restoreFocus: true);
            return;
        }
        var fg = Native.GetForegroundWindow();
        if (fg == _hwnd && _prevForeground != IntPtr.Zero && Native.IsWindow(_prevForeground))
            Native.SetForegroundWindow(_prevForeground);
    }

    private void OnTextSent(string text)
    {
        StartNewTurnDisplay();
        _currentUser = new ConversationEntry(EntryRole.UserText) { Text = text };
        AddHistory(_currentUser);
        UserLine.Text = "Jij: " + text;
        UserLine.Visibility = Visibility.Visible;
        if (ShowsText) ShowAnswerPanel();
    }

    private void OnUserSpeech(string delta)
    {
        if (_awaitingUser || _currentUser is null || _currentUser.Role != EntryRole.UserVoice || _currentAssistant is not null)
        {
            StartNewTurnDisplay();
            _currentUser = new ConversationEntry(EntryRole.UserVoice);
            AddHistory(_currentUser);
        }
        _currentUser.Text += delta;
        UserLine.Text = "Jij: " + _currentUser.Text.Trim();
        UserLine.Visibility = Visibility.Visible;
        if (ShowsText) ShowAnswerPanel();
    }

    private void OnAssistantText(string delta)
    {
        if (_currentAssistant is null)
        {
            if (_awaitingUser)
            {
                StartNewTurnDisplay();
                UserLine.Visibility = Visibility.Collapsed;
            }
            _currentAssistant = new ConversationEntry(EntryRole.Assistant);
            AddHistory(_currentAssistant);
            AnswerText.Foreground = NormalAnswerBrush;
        }
        _currentAssistant.Text += delta;
        AnswerText.Text = _currentAssistant.Text.Trim();
        if (ShowsText)
        {
            ShowAnswerPanel();
            AnswerScroll.ScrollToEnd();
        }
    }

    private bool _toolsThisTurn;

    private void OnTurnComplete(int? latencyMs)
    {
        if (_currentAssistant is null && !_toolsThisTurn && _currentUser is { Role: EntryRole.UserVoice } ignored)
        {
            // Vox stayed silent: speech that was not meant for it (a talk with a colleague) does not stay on screen.
            _history.Remove(ignored);
            UserLine.Visibility = Visibility.Collapsed;
            if (ConfirmPanel.Visibility != Visibility.Visible && AnswerText.Text.Length == 0 && _actionLines.Count == 0) RestartHideTimer(TimeSpan.FromSeconds(1));
        }
        _toolsThisTurn = false;
        if (_currentAssistant is not null)
        {
            if (_settings.ShowDebugMessages) _currentAssistant.LatencyMs = latencyMs;
            if (latencyMs is { } ms && _settings.ShowDebugMessages)
            {
                MetaLine.Text = $"Eerste reactie na {ms} ms";
                MetaLine.Visibility = Visibility.Visible;
            }
            int chars = _currentAssistant.Text.Length;
            RestartHideTimer(TimeSpan.FromSeconds(Math.Clamp(4 + chars * 0.05, 6, 30)));
        }
        _awaitingUser = true;
        _currentUser = null;
        _currentAssistant = null;
    }

    private void OnInterrupted()
    {
        if (_currentAssistant is not null)
        {
            _currentAssistant.Text += " …";
            AnswerText.Text = _currentAssistant.Text.Trim();
        }
        _currentAssistant = null;
        _awaitingUser = true;
    }

    private void OnError(string message)
    {
        AddHistory(new ConversationEntry(EntryRole.System) { Text = message });
        UserLine.Visibility = Visibility.Collapsed;
        AnswerText.Text = "⚠ " + message;
        AnswerText.Foreground = ErrorAnswerBrush;
        MetaLine.Visibility = Visibility.Collapsed;
        ShowAnswerPanel();
        RestartHideTimer(TimeSpan.FromSeconds(15));
        _awaitingUser = true;
        _currentAssistant = null;
    }

    private void OnInfo(string message)
    {
        MetaLine.Text = message;
        MetaLine.Visibility = Visibility.Visible;
        if (AnswerText.Text.Length == 0 && UserLine.Visibility != Visibility.Visible)
            AnswerText.Text = "";
        ShowAnswerPanel();
        if (!_hideAnswerTimer.IsEnabled || _hideAnswerTimer.Interval < TimeSpan.FromSeconds(6))
            RestartHideTimer(TimeSpan.FromSeconds(6));
    }

    private void ShowAnswerPanel()
    {
        if (HistoryPanel.Visibility == Visibility.Visible) return;
        Expand();
        AnswerPanel.Visibility = Visibility.Visible;
        _hideAnswerTimer.Stop();
    }

    private void RestartHideTimer(TimeSpan after)
    {
        if (AnswerPanel.IsMouseOver || ConfirmPanel.Visibility == Visibility.Visible) return; // a pending question stays visible
        _hideAnswerTimer.Stop();
        _hideAnswerTimer.Interval = after;
        _hideAnswerTimer.Start();
    }
}
