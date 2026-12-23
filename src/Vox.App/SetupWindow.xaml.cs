using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vox.Audio;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Setup;

namespace Vox.App;

/// <summary>
/// The setup wizard: at the first start after installing, and again from the settings. One question per page: which AI,
/// connecting to it, talking, what Vox may do, hotkeys. Nothing is saved before the last button.
/// </summary>
public partial class SetupWindow : Window
{
    private const int StepService = 0, StepConnect = 1, StepTalk = 2, StepControl = 3, StepKeys = 4, StepDone = 5;
    private static readonly string[] StepNames = ["AI-service", "Verbinden", "Praten en typen", "Zien en bedienen", "Sneltoetsen", "Klaar"];

    private readonly VoxSettings _original;
    private readonly bool _firstRun;
    private readonly SetupBackend _backend;
    private readonly ScrollViewer[] _pages;
    private readonly List<Button> _stepButtons = [];
    private int _step;
    private int _reached;
    private bool _busy;
    private bool _closed;

    /// <summary>The Gemini key that connected, so going back and forth does not test it again.</summary>
    private string? _workingGeminiKey;
    /// <summary>What was wrong on the connect page when the user pressed Next; pressing again goes on anyway.</summary>
    private string? _connectProblem;
    private ChatGptState? _chatGpt;

    /// <summary>The user went through to the end; <see cref="Result"/> and <see cref="ApiKey"/> count.</summary>
    public bool Finished { get; private set; }
    public VoxSettings Result { get; private set; }
    /// <summary>The Gemini key to use (existing or newly entered).</summary>
    public string? ApiKey { get; private set; }

    public SetupWindow(VoxSettings settings, bool firstRun, SetupBackend? backend = null)
    {
        InitializeComponent();
        _original = settings;
        _firstRun = firstRun;
        _backend = backend ?? new SetupBackend();
        Result = settings.Clone();
        ApiKey = _backend.GeminiKey;
        _pages = [ServicePage, ConnectPage, TalkPage, ControlPage, KeysPage, DonePage];

        BuildSteps();
        Fill(settings);
        Wire();
        ShowStep(StepService);
        Loaded += async (_, _) => await RefreshClaudeAsync(settings.ClaudeAccount);
        ContentRendered += (_, _) => SettingsWindow.BringToFront(this);
    }

    // ================================================================== filling

    private void Fill(VoxSettings s)
    {
        if (!_firstRun) CardOf(s.InputProvider).IsChecked = true;
        SelectByTag(HelperBox, (_firstRun ? GeminiHelper.None : SetupChoices.HelperOf(s)).ToString());
        bool hasKey = !string.IsNullOrWhiteSpace(_backend.GeminiKey);
        GeminiBadge.Text = hasKey ? "✓ Sleutel aanwezig" : "";
        GeminiHint.Text = _backend.GeminiKeyFromEnvironment
            ? "De sleutel komt uit de omgevingsvariabele GEMINI_API_KEY; je hoeft niets in te vullen."
            : hasKey ? "Er is al een sleutel opgeslagen. Laat leeg om die te houden."
            : "Klik op Sleutel aanmaken, log in bij Google, kopieer de sleutel en plak hem hier. Vox bewaart hem versleuteld op deze pc.";
        GeminiKeyBox.IsEnabled = !_backend.GeminiKeyFromEnvironment;

        SelectByTag(ClaudeAccessBox, s.ClaudeAccess.ToString());
        // Without the price per token: that does not hold for a subscription (the settings show it).
        foreach (var m in ClaudeChat.Models) ClaudeModelBox.Items.Add(new ComboBoxItem { Content = m.Label.Split(" (")[0], Tag = m.Id });
        if (s.ClaudeModel.Length > 0 && !ClaudeChat.Models.Any(m => m.Id == s.ClaudeModel))
            ClaudeModelBox.Items.Add(new ComboBoxItem { Content = s.ClaudeModel, Tag = s.ClaudeModel });
        SelectByTag(ClaudeModelBox, s.ClaudeModel);
        ClaudeKeyHint.Text = _backend.HasClaudeKey
            ? "Er is al een sleutel. Laat leeg om die te houden."
            : "Je maakt een sleutel op platform.claude.com (API keys). Vox bewaart hem versleuteld op deze pc.";
        ClaudeCommand.Text = SetupChoices.InstallCommand(AiProvider.Claude);
        ChatGptCommand.Text = SetupChoices.InstallCommand(AiProvider.ChatGpt);
        ChatGptBadge.Text = _backend.IsInstalled(AiProvider.ChatGpt) ? "✓ Codex-CLI gevonden" : "";

        // Claude had no microphone: that says nothing about what the user wants with another service.
        var listen = s.InputProvider == AiProvider.Claude ? ListeningMode.On : s.ListeningMode;
        (listen switch { ListeningMode.PushToTalk => ListenPttCard, ListeningMode.Off => ListenOffCard, _ => ListenOnCard }).IsChecked = true;
        SelectByTag(ResponseBox, s.ResponseMode.ToString());

        SelectByTag(ScreenBox, s.ScreenSharing.ToString());
        ControlBox.IsChecked = s.EnableComputerControl;
        ConfirmBox.IsChecked = s.ConfirmImportantActions;
        MouseStopBox.IsChecked = s.StopOnMouseMove;

        InputKeyBox.Text = s.Hotkeys.FocusInput;
        ListenKeyBox.Text = s.Hotkeys.Listen;
        StopKeyBox.Text = s.Hotkeys.EmergencyStop;
        AutostartBox.IsChecked = _backend.AutostartOn;
        SelectByTag(PositionBox, s.OverlayPosition);
    }

    private void Wire()
    {
        BackButton.Click += (_, _) => ShowStep(_step - 1);
        NextButton.Click += async (_, _) => await NextAsync();
        CancelButton.Click += (_, _) => Close();
        CancelButton.IsCancel = !_firstRun;
        CancelButton.Visibility = _firstRun ? Visibility.Collapsed : Visibility.Visible;

        foreach (var card in new[] { GeminiCard, ClaudeCard, ChatGptCard })
            card.Checked += (_, _) => { ConnectChanged(); UpdateButtons(); };
        GeminiKeyBox.PasswordChanged += (_, _) => { ConnectChanged(); SetStatus(GeminiStatus, null); };
        GeminiTestButton.Click += async (_, _) => await RunAsync(async () => await TestGeminiAsync(Collect()));
        GeminiPageButton.Click += (_, _) => OpenPage(SetupChoices.GeminiKeyPage);
        HelperBox.SelectionChanged += async (_, _) => { ConnectChanged(); await UpdateConnectPageAsync(); };

        ClaudeAccessBox.SelectionChanged += (_, _) => { ConnectChanged(); UpdateClaudePanel(); };
        ClaudeAccountBox.SelectionChanged += (_, _) => ConnectChanged();
        ClaudeKeyBox.PasswordChanged += (_, _) => { ConnectChanged(); UpdateClaudePanel(); };
        ClaudeInstallButton.Click += async (_, _) => await InstallAsync(AiProvider.Claude);
        ClaudeRecheckButton.Click += async (_, _) => await RunAsync(() => RefreshClaudeAsync(SelectedClaudeAccount));
        ClaudeLoginButton.Click += async (_, _) => await RunAsync(LoginClaudeAsync);
        ChatGptInstallButton.Click += async (_, _) => await InstallAsync(AiProvider.ChatGpt);
        ChatGptRecheckButton.Click += async (_, _) => await RunAsync(RefreshChatGptAsync);
        ChatGptLoginButton.Click += async (_, _) => await RunAsync(LoginChatGptAsync);

        foreach (var card in new[] { ListenOnCard, ListenPttCard, ListenOffCard }) card.Checked += (_, _) => UpdateTalkPage();
        ResponseBox.SelectionChanged += (_, _) => UpdateTalkPage();
        MicTestButton.Click += (_, _) => { if (_mic is null) StartMicTest(); else StopMicTest(); };
        VoiceButton.Click += (_, _) => OpenPage("ms-settings:speech");
        ScreenBox.SelectionChanged += (_, _) => UpdateControlPage();
        ControlBox.Click += (_, _) => UpdateControlPage();
        foreach (var box in new[] { InputKeyBox, ListenKeyBox, StopKeyBox }) box.PreviewKeyDown += CaptureHotkey;
    }

    // ================================================================== steps

    private void BuildSteps()
    {
        for (int i = 0; i < StepNames.Length; i++)
        {
            int step = i;
            var button = new Button { Style = (Style)FindResource("StepButton"), Content = StepNames[i], Tag = (i + 1).ToString() };
            button.Click += (_, _) => { if (!_busy && step <= _reached) ShowStep(step); };
            _stepButtons.Add(button);
            StepsPanel.Children.Add(button);
        }
    }

    internal void ShowStep(int step)
    {
        if (step is < 0 or > StepDone) return;
        if (_step == StepTalk) StopMicTest();
        _step = step;
        _reached = Math.Max(_reached, step);
        Message.Text = "";
        for (int i = 0; i < _pages.Length; i++) _pages[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        _pages[step].ScrollToTop();
        if (step == StepConnect) _ = UpdateConnectPageAsync();
        if (step == StepTalk) UpdateTalkPage();
        if (step == StepControl) UpdateControlPage();
        if (step == StepKeys) ListenKeyPanel.Visibility = HasMicrophone ? Visibility.Visible : Visibility.Collapsed;
        if (step == StepDone) UpdateDonePage();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        for (int i = 0; i < _stepButtons.Count; i++)
        {
            var b = _stepButtons[i];
            b.IsEnabled = i <= _reached;
            b.Tag = i < _reached && i != _step ? "✓" : (i + 1).ToString();
            b.Background = i == _step ? (Brush)FindResource("AccentSoft") : Brushes.Transparent;
            b.FontWeight = i == _step ? FontWeights.SemiBold : FontWeights.Normal;
        }
        BackButton.Visibility = _step > 0 ? Visibility.Visible : Visibility.Hidden;
        BackButton.IsEnabled = !_busy;
        NextButton.IsEnabled = !_busy && Service is not null;
        NextButton.Content = _step == StepDone ? (_firstRun ? "Vox starten" : "Opslaan")
            : _step == StepConnect && _connectProblem is not null ? "Toch verder" : "Volgende";
    }

    private async Task NextAsync()
    {
        if (_busy || Service is null) return;
        Message.Text = "";
        switch (_step)
        {
            case StepConnect when _connectProblem is null:
                await RunAsync(CheckConnectionsAsync);
                if (_closed || _step != StepConnect || Message.Text.Length > 0) return;
                break;
            case StepKeys when SetupChoices.HotkeyProblem(Collect().Hotkeys) is { } problem:
                Message.Text = problem;
                return;
            case StepDone:
                Finish();
                return;
        }
        ShowStep(_step + 1);
    }

    /// <summary>Runs something that takes a while, with the buttons off; an error becomes the message at the bottom.</summary>
    private async Task RunAsync(Func<Task> work)
    {
        if (_busy) return;
        _busy = true;
        ConnectPage.IsEnabled = false;
        UpdateButtons();
        try { await work(); }
        catch (Exception ex)
        {
            VoxLog.Write("Setup: " + ex.Message);
            Message.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            ConnectPage.IsEnabled = true;
            UpdateButtons();
        }
    }

    // ================================================================== choices

    private AiProvider? Service =>
        GeminiCard.IsChecked == true ? AiProvider.Gemini : ClaudeCard.IsChecked == true ? AiProvider.Claude
        : ChatGptCard.IsChecked == true ? AiProvider.ChatGpt : null;

    private RadioButton CardOf(AiProvider p) => p switch { AiProvider.Claude => ClaudeCard, AiProvider.ChatGpt => ChatGptCard, _ => GeminiCard };

    private bool HasMicrophone => Service != AiProvider.Claude && ListenOffCard.IsChecked != true;

    private string SelectedClaudeAccount => (ClaudeAccountBox.SelectedItem as ComboBoxItem)?.Tag as string ?? _original.ClaudeAccount;

    /// <summary>The settings as chosen so far; what the wizard does not ask keeps its value.</summary>
    internal VoxSettings Collect()
    {
        var s = _original.Clone();
        var service = Service ?? s.InputProvider;
        s.ListeningMode = ListenPttCard.IsChecked == true ? ListeningMode.PushToTalk : ListenOffCard.IsChecked == true ? ListeningMode.Off : ListeningMode.On;
        SetupChoices.UseService(s, service);
        if (service == AiProvider.Gemini) SetupChoices.UseHelper(s, Enum.Parse<GeminiHelper>(TagOf(HelperBox)));
        s.ClaudeAccess = Enum.Parse<ClaudeAccess>(TagOf(ClaudeAccessBox));
        s.ClaudeAccount = SelectedClaudeAccount;
        s.ClaudeModel = TagOf(ClaudeModelBox);
        s.ResponseMode = Enum.Parse<ResponseMode>(TagOf(ResponseBox));
        s.ScreenSharing = Enum.Parse<ScreenSharing>(TagOf(ScreenBox));
        s.EnableComputerControl = ControlBox.IsChecked == true;
        s.ConfirmImportantActions = ConfirmBox.IsChecked == true;
        s.StopOnMouseMove = MouseStopBox.IsChecked == true;
        s.Hotkeys = new HotkeySettings { FocusInput = InputKeyBox.Text, Listen = ListenKeyBox.Text, EmergencyStop = StopKeyBox.Text };
        s.OverlayPosition = TagOf(PositionBox);
        return s;
    }

    private string? GeminiKey => GeminiKeyBox.Password.Trim() is { Length: > 0 } typed ? typed : _backend.GeminiKey;

    // ================================================================== connecting

    /// <summary>Something about the connection changed: check it again, and the pages after it are no longer reached.</summary>
    private void ConnectChanged()
    {
        if (_step > StepConnect) return; // a check that finished late
        _connectProblem = null;
        _reached = _step;
        Message.Text = "";
        UpdateButtons();
    }

    private async Task UpdateConnectPageAsync()
    {
        var services = SetupChoices.Services(Collect());
        ConnectTitle.Text = "Verbinden met " + SetupChoices.Join(services.Select(SetupChoices.Name));
        ConnectIntro.Text = Service switch
        {
            AiProvider.Claude => "Vox gebruikt de Claude-CLI op deze pc met jouw eigen login.",
            AiProvider.ChatGpt => "Vox gebruikt de Codex-CLI van OpenAI met jouw ChatGPT-login.",
            _ => "Met een API-sleutel mag Vox namens jou met Gemini praten.",
        };
        GeminiPanel.Visibility = Shown(services.Contains(AiProvider.Gemini) || Service == AiProvider.Gemini);
        HelperPanel.Visibility = Shown(Service == AiProvider.Gemini);
        ClaudePanel.Visibility = Shown(services.Contains(AiProvider.Claude));
        ChatGptPanel.Visibility = Shown(services.Contains(AiProvider.ChatGpt));
        UpdateClaudePanel();
        if (_step == StepConnect && services.Contains(AiProvider.ChatGpt) && _chatGpt is not { SignedIn: true })
            await RunAsync(RefreshChatGptAsync);
    }

    private static Visibility Shown(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateClaudePanel()
    {
        bool subscription = TagOf(ClaudeAccessBox) != nameof(ClaudeAccess.ApiKey);
        bool installed = _backend.IsInstalled(AiProvider.Claude);
        ClaudeInstallPanel.Visibility = Shown(subscription && !installed);
        ClaudeAccountPanel.Visibility = Shown(subscription && installed);
        ClaudeAccountBox.Visibility = Shown(ClaudeAccountBox.Items.Count > 0);
        ClaudeLoginButton.Content = ClaudeAccountBox.Items.Count > 0 ? "Ander account toevoegen" : "Inloggen met een Claude-account";
        ClaudeKeyPanel.Visibility = Shown(!subscription);
        if (!subscription) SetStatus(ClaudeStatus, null);
        else if (installed && !_claudeChecking) SetStatus(ClaudeStatus, ClaudeAccountBox.Items.Count > 0 ? "✓ Ingelogd." : "Nog niet ingelogd.");
    }

    private bool _claudeChecking;
    private Task _claudeCheck = Task.CompletedTask;

    /// <summary>Looks for the CLI and its sign-ins; only those with a subscription can be chosen.</summary>
    private Task RefreshClaudeAsync(string select) => _claudeChecking ? _claudeCheck : _claudeCheck = CheckClaudeAsync(select);

    private async Task CheckClaudeAsync(string select)
    {
        if (!_backend.IsInstalled(AiProvider.Claude)) { UpdateClaudePanel(); return; }
        _claudeChecking = true;
        SetStatus(ClaudeStatus, "Controleren of je bent ingelogd…");
        string? error = null;
        try
        {
            var usable = (await _backend.ClaudeAccountsAsync()).Where(a => a.LoggedIn && !a.ApiKey).ToList();
            if (_closed) return;
            ClaudeAccountBox.Items.Clear();
            foreach (var a in usable) ClaudeAccountBox.Items.Add(new ComboBoxItem { Content = a.Label, Tag = a.Id });
            if (usable.Count > 0) SelectByTag(ClaudeAccountBox, select);
            ClaudeBadge.Text = usable.Count > 0 ? "✓ Ingelogd" : "✓ Claude-CLI gevonden";
        }
        catch (Exception ex) { error = "De Claude-login kon niet worden gecontroleerd: " + ex.Message; }
        finally { _claudeChecking = false; }
        UpdateClaudePanel();
        if (error is not null) SetStatus(ClaudeStatus, error);
    }

    private async Task LoginClaudeAsync()
    {
        SetStatus(ClaudeStatus, "Er opent een venster van de Claude-CLI en je browser. Log daar in; dit venster gaat daarna vanzelf verder.");
        var account = await _backend.AddClaudeAccountAsync();
        if (account is null) { SetStatus(ClaudeStatus, "Inloggen is niet afgerond. Probeer het opnieuw."); return; }
        await RefreshClaudeAsync(account.Id);
        if (account.ApiKey) SetStatus(ClaudeStatus, "Deze login gebruikt een API-sleutel, geen abonnement. Log in met je Claude-account.");
    }

    private async Task RefreshChatGptAsync()
    {
        bool installed = _backend.IsInstalled(AiProvider.ChatGpt);
        ChatGptInstallPanel.Visibility = Shown(!installed);
        ChatGptLoginButton.Visibility = Shown(installed);
        if (!installed) { SetStatus(ChatGptStatus, null); return; }
        ChatGptBadge.Text = "✓ Codex-CLI gevonden";
        SetStatus(ChatGptStatus, "Controleren of je bent ingelogd…");
        try { _chatGpt = await _backend.ChatGptAsync(_original.ChatGptModel); }
        catch (Exception ex) { SetStatus(ChatGptStatus, "ChatGPT controleren lukte niet: " + ex.Message); return; }
        if (_closed) return;
        SetStatus(ChatGptStatus, _chatGpt.SignedIn ? "✓ Ingelogd." : "Nog niet ingelogd.");
        ChatGptLoginButton.Content = _chatGpt.SignedIn ? "Opnieuw inloggen" : "Inloggen met ChatGPT";
    }

    private async Task LoginChatGptAsync()
    {
        SetStatus(ChatGptStatus, "Log in via de browser die nu opent. Dit venster gaat daarna vanzelf verder.");
        try { await _backend.SignInChatGptAsync(); }
        catch (Exception ex) when (ex is TimeoutException) { SetStatus(ChatGptStatus, "Inloggen duurde te lang. Probeer het opnieuw."); return; }
        catch (Exception ex) { SetStatus(ChatGptStatus, "Inloggen lukte niet: " + ex.Message); return; }
        ConnectChanged();
        await RefreshChatGptAsync();
    }

    private Task InstallAsync(AiProvider service) => RunAsync(async () =>
    {
        Message.Text = "Volg de installatie in het PowerShell-venster.";
        await _backend.InstallAsync(service);
        if (_closed) return;
        Message.Text = "";
        ConnectChanged();
        if (service == AiProvider.Claude) await RefreshClaudeAsync(SelectedClaudeAccount);
        else await RefreshChatGptAsync();
        if (!_backend.IsInstalled(service)) Message.Text = "De CLI is nog niet gevonden. Probeer de installatie opnieuw, of start Vox opnieuw als die wel gelukt is.";
    });

    private async Task<string?> TestGeminiAsync(VoxSettings s)
    {
        if (GeminiKey is not { } key) { SetStatus(GeminiStatus, "Vul eerst je sleutel in."); return "Vul eerst je Gemini-sleutel in."; }
        if (key == _workingGeminiKey) return null;
        SetStatus(GeminiStatus, "Verbinding testen…");
        var error = await _backend.TestGeminiAsync(s, key);
        if (error is null) _workingGeminiKey = key;
        SetStatus(GeminiStatus, error is null ? "✓ De sleutel werkt." : "Verbinden lukte niet: " + error);
        return error is null ? null : "Verbinden met Gemini lukte niet.";
    }

    /// <summary>
    /// Checks every service these choices need. Without a Gemini key Vox cannot start; anything else (no internet, not
    /// signed in yet) the user may leave for later.
    /// </summary>
    private async Task CheckConnectionsAsync()
    {
        await _claudeCheck; // the one started when the window opened
        var s = Collect();
        var problems = new List<string>();
        foreach (var service in SetupChoices.Services(s))
        {
            string? problem = null;
            if (service == AiProvider.Gemini)
            {
                if (GeminiKey is null) { Message.Text = "Vul je Gemini-sleutel in om verder te gaan."; GeminiKeyBox.Focus(); return; }
                problem = await TestGeminiAsync(s);
            }
            else if (service == AiProvider.ChatGpt)
            {
                if (_chatGpt is not { SignedIn: true }) problem = _backend.IsInstalled(service) ? "Je bent nog niet ingelogd bij ChatGPT." : "De Codex-CLI is nog niet geïnstalleerd.";
            }
            else if (s.ClaudeAccess == ClaudeAccess.ApiKey)
            {
                var typed = ClaudeKeyBox.Password.Trim();
                if (typed.Length == 0 && !_backend.HasClaudeKey) problem = "Vul je Claude-sleutel in.";
                else
                {
                    SetStatus(ClaudeStatus, "Sleutel testen…");
                    var error = await _backend.TestClaudeKeyAsync(s, typed.Length > 0 ? typed : null);
                    SetStatus(ClaudeStatus, error ?? "✓ De sleutel werkt.");
                    if (error is not null) problem = "De Claude-sleutel werkt niet.";
                }
            }
            else if (!_backend.IsInstalled(service)) problem = "De Claude-CLI is nog niet geïnstalleerd.";
            else if (ClaudeAccountBox.Items.Count == 0) problem = "Je bent nog niet ingelogd bij Claude.";
            if (_closed) return;
            if (problem is not null) problems.Add(problem);
        }
        if (problems.Count == 0) return;
        _connectProblem = string.Join(" ", problems);
        Message.Text = _connectProblem + " Je kunt dit ook later regelen.";
    }

    // ================================================================== talking

    private void UpdateTalkPage()
    {
        bool hears = Service != AiProvider.Claude;
        ListenPanel.Visibility = Shown(hears);
        MicCard.Visibility = Shown(HasMicrophone);
        if (!HasMicrophone) StopMicTest();
        TalkIntro.Text = !hears ? "Claude verstaat geen spraak. Je typt je opdrachten in de Vox-balk en kiest hier hoe Vox antwoordt."
            : Service == AiProvider.ChatGpt && _chatGpt is { SignedIn: true, HearsSpeech: false }
                ? "Let op: het standaardmodel van je ChatGPT-account verstaat geen spraak. Typen werkt wel; een ander model kies je in de instellingen."
                : "Typen kan altijd. Kies wanneer Vox ook naar je luistert.";
        VoicePanel.Visibility = Shown(Service != AiProvider.Gemini && TagOf(ResponseBox) != nameof(ResponseMode.TextOnly) && !_backend.HasDutchVoice);
    }

    private IMicCapture? _mic;

    /// <summary>Shows how loud the microphone is, here on the pc; nothing is recorded or sent.</summary>
    private void StartMicTest()
    {
        try
        {
            var mic = _backend.OpenMicrophone();
            var meter = new LevelMeter();
            var last = DateTime.MinValue;
            bool heard = false;
            _mic = mic;
            mic.FrameAvailable += frame =>
            {
                var now = DateTime.UtcNow;
                meter.Process(frame.Span, now);
                heard |= meter.IsSpeaking;
                if (now - last < TimeSpan.FromMilliseconds(60)) return;
                last = now;
                double level = Math.Min(100, Math.Sqrt(meter.Level) * 160);
                bool ok = heard;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_mic != mic) return;
                    MicLevel.Value = level;
                    if (ok) MicStatus.Text = $"✓ Vox hoort je via {mic.DeviceName}.";
                });
            };
            mic.Failed += ex => Dispatcher.BeginInvoke(() => { if (_mic == mic) MicFailed(ex); });
            MicStatus.Text = $"Zeg iets. Vox luistert via {mic.DeviceName}. Beweegt de balk niet? Kies dan een andere microfoon in Windows, bij Systeem → Geluid.";
            MicTestButton.Content = "Stoppen";
            mic.Start();
        }
        catch (Exception ex) { MicFailed(ex); }
    }

    private void MicFailed(Exception ex)
    {
        StopMicTest();
        VoxLog.Write("Setup: microfoon testen mislukt: " + ex.Message);
        MicStatus.Text = "De microfoon werkt niet. Sluit er een aan, of geef bureaublad-apps toegang in Windows bij Privacy en beveiliging → Microfoon.";
    }

    private void StopMicTest()
    {
        if (_mic is null) return;
        var mic = _mic;
        _mic = null;
        try { mic.Dispose(); } catch { }
        MicLevel.Value = 0;
        MicTestButton.Content = "Microfoon testen";
    }

    // ================================================================== seeing, hotkeys, done

    private void UpdateControlPage()
    {
        var companies = SetupChoices.Join(SetupChoices.Services(Collect()).Select(SetupChoices.Company));
        ScreenHint.Text = TagOf(ScreenBox) == nameof(ScreenSharing.Off)
            ? "Vox werkt dan blind: klikken en controleren of iets gelukt is, gaat veel minder goed."
            : $"Schermbeelden gaan naar {companies}. Zet dit op Nooit als er iets op je scherm staat dat niemand mag zien.";
        ConfirmBox.IsEnabled = MouseStopBox.IsEnabled = ControlBox.IsChecked == true;
    }

    private void CaptureHotkey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        var pressed = Keyboard.Modifiers;
        // Tab and Enter alone keep walking through the window.
        if (key is Key.Tab or Key.Enter && (pressed & ~ModifierKeys.Shift) == 0) return;
        e.Handled = true;
        SetHotkey((TextBox)sender, key, pressed);
    }

    internal void SetHotkey(TextBox box, Key key, ModifierKeys pressed)
    {
        var mods = KeyModifiers.None;
        if (pressed.HasFlag(ModifierKeys.Control)) mods |= KeyModifiers.Ctrl;
        if (pressed.HasFlag(ModifierKeys.Alt)) mods |= KeyModifiers.Alt;
        if (pressed.HasFlag(ModifierKeys.Shift)) mods |= KeyModifiers.Shift;
        if (pressed.HasFlag(ModifierKeys.Windows)) mods |= KeyModifiers.Win;
        var chord = new HotkeyChord(mods, KeyInterop.VirtualKeyFromKey(key));
        if (!HotkeyChord.TryParse(chord.ToString(), out var same) || same != chord)
        {
            Message.Text = "Deze toets kan geen sneltoets zijn. Kies een letter, cijfer, spatie of functietoets.";
            return;
        }
        box.Text = chord.ToString();
        Message.Text = SetupChoices.HotkeyProblem(Collect().Hotkeys) ?? "";
    }

    private void UpdateDonePage()
    {
        var s = Collect();
        SummaryPanel.Children.Clear();
        var rows = SetupChoices.Summary(s).Append(("Starten met Windows", AutostartBox.IsChecked == true ? "Ja" : "Nee")).ToList();
        int[] steps = [StepService, StepTalk, StepControl, StepKeys, StepKeys];
        for (int i = 0; i < rows.Count; i++)
        {
            int step = steps[i];
            var row = new DockPanel { Margin = new Thickness(0, i == 0 ? 0 : 12, 0, 0) };
            var change = new Button { Content = "Wijzigen", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            change.Click += (_, _) => ShowStep(step);
            DockPanel.SetDock(change, Dock.Right);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = rows[i].Item1, FontSize = 12.5, Foreground = (Brush)FindResource("Muted") });
            text.Children.Add(new TextBlock { Text = rows[i].Item2, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(change);
            row.Children.Add(text);
            SummaryPanel.Children.Add(row);
        }
        TryText.Text = $"Druk op {s.Hotkeys.FocusInput} en typ: “Open Kladblok en zet er een boodschappenlijstje in.”"
            + (s.ListeningMode == ListeningMode.On ? $"\nDruk op {s.Hotkeys.Listen} en zeg: “Zoek het weer voor morgen op.”"
                : s.ListeningMode == ListeningMode.PushToTalk ? $"\nHoud {s.Hotkeys.Listen} ingedrukt en zeg: “Zoek het weer voor morgen op.”" : "")
            + $"\nIets stoppen? Druk op {s.Hotkeys.EmergencyStop}.";
        DoneTitle.Text = _connectProblem is null ? "Alles staat klaar" : "Bijna klaar";
        if (_connectProblem is not null) Message.Text = "Nog te regelen: " + _connectProblem;
    }

    private void Finish()
    {
        var s = Collect();
        if (SetupChoices.HotkeyProblem(s.Hotkeys) is { } problem)
        {
            ShowStep(StepKeys);
            Message.Text = problem;
            return;
        }
        var newKey = GeminiKeyBox.Password.Trim();
        var claudeKey = ClaudeKeyBox.Password.Trim();
        string? error;
        try { error = _backend.Save(newKey, claudeKey, AutostartBox.IsChecked == true); }
        catch (Exception ex)
        {
            Message.Text = "Opslaan lukte niet: " + ex.Message;
            return;
        }
        if (error is not null) MessageBox.Show(this, error, "Vox", MessageBoxButton.OK, MessageBoxImage.Warning);
        Result = s;
        ApiKey = GeminiKey;
        Finished = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_firstRun && !Finished && MessageBox.Show(this, "Vox is nog niet ingesteld. Toch stoppen? De volgende keer dat je Vox start, kun je het alsnog instellen.",
                "Vox", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            e.Cancel = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        StopMicTest();
        base.OnClosed(e);
    }

    // ================================================================== small helpers

    private void OpenPage(string url)
    {
        try { _backend.OpenPage(url); }
        catch (Exception ex) { Message.Text = "Openen lukte niet: " + ex.Message; }
    }

    private static void SetStatus(TextBlock block, string? text)
    {
        block.Text = text ?? "";
        block.Visibility = Shown(!string.IsNullOrEmpty(text));
    }

    private static void SelectByTag(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == tag) ?? box.Items[0];

    private static string TagOf(ComboBox box) => (string?)(box.SelectedItem as ComboBoxItem)?.Tag ?? "";
}
