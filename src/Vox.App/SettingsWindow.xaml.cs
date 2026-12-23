using System.Windows;
using System.Windows.Controls;
using Vox.Core;

namespace Vox.App;

public partial class SettingsWindow : Window
{
    private readonly VoxSettings _original;
    private readonly bool _hasExistingKey;
    private readonly bool _hasClaudeKey;

    /// <summary>The edited settings (valid after the dialog returns true).</summary>
    public VoxSettings Result { get; private set; }

    /// <summary>The API key to use (existing or newly entered).</summary>
    public string? ApiKey { get; private set; }

    /// <summary>The user asked for the setup wizard instead; nothing of this window is saved.</summary>
    public bool SetupRequested { get; private set; }

    public SettingsWindow(VoxSettings settings, string? deviceInfo = null)
    {
        InitializeComponent();
        _original = settings;
        Result = settings.Clone();
        ApiKey = VoxSettings.LoadApiKey();
        _hasExistingKey = !string.IsNullOrEmpty(ApiKey);

        if (VoxSettings.ApiKeyFromEnvironment)
            ApiKeyHint.Text = "De key komt nu uit de omgevingsvariabele GEMINI_API_KEY. Die heeft voorrang op een opgeslagen key.";
        else if (!_hasExistingKey)
            ApiKeyHint.Text = "Wordt versleuteld opgeslagen voor jouw Windows-account (DPAPI).";

        ModelBox.Text = settings.Model;
        VoiceBox.Text = settings.Voice;
        SelectByTag(ListenModeBox, settings.ListeningMode.ToString());
        SelectByTag(ResponseModeBox, settings.ResponseMode.ToString());
        SilenceSlider.Value = settings.SilenceDurationMs;
        SilenceValue.Text = $"{settings.SilenceDurationMs}";
        SilenceSlider.ValueChanged += (_, e) => SilenceValue.Text = $"{(int)e.NewValue}";
        AecBox.IsChecked = settings.EchoCancellation;
        MuteWhileSpeakingBox.IsChecked = settings.MuteMicWhileSpeaking;
        KeepMicOpenBox.IsChecked = settings.PushToTalkKeepMicOpen;
        DeviceInfo.Text = deviceInfo ?? "";
        HotkeyInputBox.Text = settings.Hotkeys.FocusInput;
        HotkeyListenBox.Text = settings.Hotkeys.Listen;
        HotkeyStopBox.Text = settings.Hotkeys.EmergencyStop;
        SelectByTag(PositionBox, settings.OverlayPosition);
        AutostartBox.IsChecked = Autostart.IsOn;
        SetupButton.Click += (_, _) => { SetupRequested = true; DialogResult = false; };
        AutoCollapseBox.IsChecked = settings.OverlayAutoCollapse;
        DebugMessagesBox.IsChecked = settings.ShowDebugMessages;
        StopOnMouseBox.IsChecked = settings.StopOnMouseMove;
        ShowMouseMovementBox.IsChecked = settings.ShowMouseMovement;
        FlashWhenDoneBox.IsChecked = settings.FlashWhenDone;
        FlashTestButton.Click += (_, _) => EdgeFlash.Show();
        SystemPromptBox.Text = settings.SystemPrompt;
        CustomInstructionsBox.Text = settings.CustomInstructions;
        SelectByTag(TextMethodBox, settings.TextInputMethod);
        VerboseLogBox.IsChecked = settings.VerboseProtocolLog;
        ComputerControlBox.IsChecked = settings.EnableComputerControl;
        ConfirmActionsBox.IsChecked = settings.ConfirmImportantActions;
        OnlyRequestsBox.IsChecked = settings.OnlyRespondToRequests;
        ActWhileTalkingBox.IsChecked = settings.ActWhileTalking;
        AllowCommandsBox.IsChecked = settings.AllowCommands;
        WebSearchBox.IsChecked = settings.AllowWebSearch;
        MemoryBox.IsChecked = settings.EnableMemory;
        UpdateMemoryStatus();
        MemoryShowButton.Click += (_, _) => ShowMemory();
        MemoryClearButton.Click += (_, _) => ClearMemory();
        SelectByTag(ComputerUseModelBox, settings.ComputerUseModel);
        SelectByTag(ToolBehaviorBox, settings.ToolBehavior);
        SelectByTag(ScreenSharingBox, settings.ScreenSharing.ToString());
        SelectByTag(VisionSizeBox, settings.VisionMaxSize.ToString());
        if (VisionSizeBox.SelectedItem is null) SelectByTag(VisionSizeBox, "1920");
        SelectByTag(MediaResolutionBox, settings.MediaResolution);
        PrimaryMonitorBox.IsChecked = settings.VisionPrimaryMonitor;

        SelectByTag(InputProviderBox, settings.InputProvider.ToString());
        SelectByTag(ControlProviderBox, settings.ControlProvider.ToString());
        if (settings.ChatGptModel.Length > 0) ChatGptModelBox.Items.Add(new ComboBoxItem { Content = settings.ChatGptModel, Tag = settings.ChatGptModel });
        SelectByTag(ChatGptModelBox, settings.ChatGptModel);
        foreach (var m in Vox.Core.Claude.ClaudeChat.Models) ClaudeModelBox.Items.Add(new ComboBoxItem { Content = m.Label, Tag = m.Id });
        if (!Vox.Core.Claude.ClaudeChat.Models.Any(m => m.Id == settings.ClaudeModel) && settings.ClaudeModel.Length > 0)
            ClaudeModelBox.Items.Add(new ComboBoxItem { Content = settings.ClaudeModel, Tag = settings.ClaudeModel });
        SelectByTag(ClaudeModelBox, settings.ClaudeModel);
        _hasClaudeKey = !string.IsNullOrEmpty(VoxSettings.LoadClaudeKey());
        ClaudeKeyHint.Text = VoxSettings.ClaudeKeyFromEnvironment && !_hasClaudeKey
            ? "De sleutel komt nu uit de omgevingsvariabele ANTHROPIC_API_KEY. Een sleutel die je hier invult, heeft voorrang."
            : _hasClaudeKey ? "Er is een sleutel opgeslagen (versleuteld met DPAPI). Laat leeg om die te houden." : "Wordt versleuteld opgeslagen voor jouw Windows-account (DPAPI).";
        InputProviderBox.SelectionChanged += (_, _) => UpdateProviderHint();
        ControlProviderBox.SelectionChanged += (_, _) => UpdateProviderHint();
        ComputerUseModelBox.SelectionChanged += (_, _) => UpdateProviderHint();
        SelectByTag(ClaudeAccessBox, settings.ClaudeAccess.ToString());
        ClaudeAccessBox.SelectionChanged += (_, _) => UpdateProviderHint();
        ChatGptLoginButton.Click += async (_, _) => await SignInAsync();
        _claudeAccount = settings.ClaudeAccount;
        ClaudeAccountBox.SelectionChanged += (_, _) => UpdateClaudeAccountButtons();
        ClaudeAddAccountButton.Click += async (_, _) => await AddClaudeAccountAsync();
        ClaudeLoginButton.Click += async (_, _) => await LoginClaudeAccountAsync();
        ClaudeRemoveAccountButton.Click += async (_, _) => await RemoveClaudeAccountAsync();
        Loaded += async (_, _) => await LoadClaudeAccountsAsync(_claudeAccount);
        foreach (var folder in Vox.Core.Claude.ClaudeProject.Recent()) ProjectFolderBox.Items.Add(folder);
        ProjectFolderBox.Text = settings.ProjectFolder;
        SelectByTag(ProjectEffortBox, settings.ProjectEffort);
        if (ProjectEffortBox.SelectedItem is null) SelectByTag(ProjectEffortBox, Vox.Core.Claude.ClaudeProject.DefaultEffort);
        ProjectSafeCommandsBox.IsChecked = settings.ProjectAllowSafeCommands;
        ProjectAutoBox.IsChecked = settings.ProjectAutoMode;
        foreach (var m in Vox.Core.Claude.ClaudeChat.Models) ProjectModelBox.Items.Add(new ComboBoxItem { Content = m.Label, Tag = m.Id });
        if (!Vox.Core.Claude.ClaudeChat.Models.Any(m => m.Id == settings.ProjectModel) && settings.ProjectModel.Length > 0)
            ProjectModelBox.Items.Add(new ComboBoxItem { Content = settings.ProjectModel, Tag = settings.ProjectModel });
        SelectByTag(ProjectModelBox, settings.ProjectModel);
        SelectByTag(ProjectScopeBox, settings.ProjectTestOwnWindowsOnly ? "project" : "all");
        ProjectChatBox.IsChecked = settings.ProjectChatVisible;
        ChatTransparencySlider.Maximum = VoxSettings.MaxChatTransparency;
        ChatTransparencySlider.ValueChanged += (_, e) => ChatTransparencyValue.Text = $"{(int)e.NewValue}%";
        ChatTransparencySlider.Value = settings.ProjectChatTransparency;
        ChatTransparencyValue.Text = $"{(int)ChatTransparencySlider.Value}%";
        ProjectBrowseButton.Click += (_, _) => BrowseProject();
        ProjectClearButton.Click += (_, _) => { ProjectFolderBox.Text = ""; UpdateProjectHint(); };
        ProjectFolderBox.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateProjectHint()));
        ProjectFolderBox.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(UpdateProjectHint);
        UpdateProviderHint();
        Loaded += async (_, _) => await CheckChatGptAsync();

        ResetPromptButton.Click += (_, _) => SystemPromptBox.Text = VoxSettings.DefaultSystemPrompt;
        SaveButton.Click += (_, _) => Save();
        TestButton.Click += async (_, _) => await TestAsync();
        // Opened from the tray or the overlay (which never takes focus), Windows would leave it behind other windows.
        ContentRendered += (_, _) => BringToFront(this);
    }

    private void UpdateProviderHint()
    {
        var input = TagOf(InputProviderBox);
        var control = TagOf(ControlProviderBox);
        ProviderHint.Text = (input, control) switch
        {
            ("ChatGpt", "ChatGpt") => "ChatGPT hoort en leest je opdrachten, kijkt mee en bedient de computer zelf. Elke opdracht duurt een paar seconden.",
            ("Claude", "Claude") => "Claude leest je getypte opdrachten, kijkt mee en bedient de computer zelf. Claude verstaat geen spraak: typ in de Vox-balk.",
            ("ChatGpt", _) => $"ChatGPT hoort en leest je opdrachten en geeft elke actie als taak door aan {Name(control)}.",
            ("Claude", _) => $"Claude leest je getypte opdrachten (geen spraak) en geeft elke actie als taak door aan {Name(control)}.",
            (_, "ChatGpt") => "Gemini Live praat met je (snel); ChatGPT voert elke actie op de computer uit als taak: nauwkeuriger, maar enkele seconden per stap.",
            (_, "Claude") => "Gemini Live praat met je (snel); Claude voert elke actie op de computer uit als taak: nauwkeurig, enkele seconden per stap.",
            _ => "Gemini Live praat met je en bedient de computer zelf; lastige taken gaan naar het model voor de achtergrond (tabblad Bediening, standaard Claude).",
        };
        static string Name(string tag) => tag switch { "ChatGpt" => "ChatGPT", "Claude" => "Claude", _ => "Gemini (Computer Use)" };
        // Background tasks: the control choice, or with Gemini as control the Computer Use model (Claude or a Gemini model).
        var background = control != "Gemini" ? control : TagOf(ComputerUseModelBox) == VoxSettings.ClaudeComputerUse ? "Claude" : "Gemini";
        ComputerUseModelBox.Visibility = control == "Gemini" ? Visibility.Visible : Visibility.Collapsed;
        ComputerUseHint.Text = control == "Gemini"
            ? (background == "Claude"
                ? "Gemini Live bedient de computer zelf; lastige taken geeft het aan Claude, met de Claude-toegang hieronder bij Modellen (abonnement of API-sleutel)."
                : "Gemini Live bedient de computer zelf; lastige taken gaan naar dit Gemini-model.")
            : $"Lastige taken op de achtergrond doet {Name(control)}, net als de besturing (Modellen → Besturing). Een apart model kiezen kan alleen als Gemini de computer bedient.";
        ClaudePanel.Visibility = input == "Claude" || background == "Claude" ? Visibility.Visible : Visibility.Collapsed;
        bool subscription = TagOf(ClaudeAccessBox) != "ApiKey";
        ClaudeKeyPanel.Visibility = subscription ? Visibility.Collapsed : Visibility.Visible;
        ClaudeAccountPanel.Visibility = subscription ? Visibility.Visible : Visibility.Collapsed;
        ClaudePriceHint.Visibility = subscription ? Visibility.Collapsed : Visibility.Visible;
        ClaudeAccessHint.Text = subscription
            ? "Vox start de Claude-CLI (Claude Code) met jouw Claude-login; gebruik telt mee voor je abonnement. Eenmalig inloggen in een terminal: claude auth login. Vox gebruikt geen eigen instellingen, plugins of MCP-servers van Claude Code. Volgens Anthropic mogen apps van derden deze login niet aan anderen aanbieden: alleen voor eigen gebruik."
            : "Vox praat rechtstreeks met de Claude API. Je betaalt per token aan Anthropic.";
        if (input is "ChatGpt" or "Claude")
            ProviderHint.Text += Vox.Audio.WindowsSpeech.FindVoice("nl") is { } voice
                ? $" Antwoorden worden voorgelezen met de Windows-stem {voice.DisplayName}."
                : " Er is geen Nederlandse Windows-stem geïnstalleerd, dus antwoorden komen alleen als tekst (toevoegen: Windows-instellingen → Tijd en taal → Spraak → Stemmen toevoegen → Nederlands).";
        ChatGptPanel.Visibility = input == "ChatGpt" || control == "ChatGpt" ? Visibility.Visible : Visibility.Collapsed;
        // The projectmodus needs Claude Code itself: Claude as input, through the subscription.
        ProjectPanel.Visibility = input == "Claude" && subscription ? Visibility.Visible : Visibility.Collapsed;
        UpdateProjectHint();
    }

    // ================================================================== projectmodus

    private string ProjectFolderText => ProjectFolderBox.Text.Trim();

    private void BrowseProject()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Kies de projectmap voor Claude" };
        if (System.IO.Directory.Exists(ProjectFolderText)) dialog.InitialDirectory = ProjectFolderText;
        if (dialog.ShowDialog(this) == true) ProjectFolderBox.Text = dialog.FolderName;
        UpdateProjectHint();
    }

    private void UpdateProjectHint()
    {
        var folder = ProjectFolderText;
        ProjectClearButton.IsEnabled = folder.Length > 0;
        if (folder.Length == 0)
        {
            ProjectHint.Text = "Geen projectmap: Claude werkt zoals altijd, zonder toegang tot je bestanden.";
            return;
        }
        if (Vox.Core.Claude.ClaudeProject.Problem(folder) is { } problem) { ProjectHint.Text = "✗ " + problem; return; }
        var notes = new List<string> { $"Claude werkt in {Vox.Core.Claude.ClaudeProject.Name(folder)} en onthoudt het gesprek per project." };
        if (!Vox.Core.Claude.ClaudeProject.IsGitRepo(folder))
            notes.Add("Let op: dit is geen git-repository, dus wijzigingen van Claude zijn niet makkelijk terug te draaien.");
        notes.Add(Vox.Core.Claude.ClaudeProject.HasClaudeMd(folder)
            ? "Claude leest de CLAUDE.md van het project."
            : "Er is geen CLAUDE.md; daarin kun je Claude uitleg over het project geven.");
        if (Vox.Core.Claude.ClaudeProject.IsVoxItself(folder))
            notes.Add("Dit is de map van Vox zelf: Claude bouwt dan alleen naar bin en laat de draaiende Vox met rust.");
        ProjectHint.Text = string.Join(" ", notes);
    }

    // ================================================================== memory

    private void UpdateMemoryStatus()
    {
        int n = Vox.Shared.GlobalMemory.Shared.Count;
        MemoryStatus.Text = n == 0 ? "Nog niets onthouden." : $"{n} dingen onthouden.";
        MemoryClearButton.IsEnabled = n > 0;
    }

    /// <summary>Shows what Vox remembers, as readable text in Notepad.</summary>
    private void ShowMemory()
    {
        var notes = Vox.Shared.GlobalMemory.Shared.All;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Vox-geheugen.txt");
        var lines = new List<string>
        {
            "Wat Vox onthoudt (" + notes.Count + " dingen). Dit is een kopie om te lezen; aanpassen kan door Vox te vragen iets te vergeten of opnieuw vast te leggen.",
            "Opgeslagen in: " + Vox.Shared.GlobalMemory.Shared.FilePath,
            "",
        };
        foreach (var g in notes.GroupBy(n => n.About.Length == 0 ? "Algemeen" : n.About).OrderBy(g => g.Key))
        {
            lines.Add(g.Key);
            foreach (var n in g.OrderBy(n => n.Kind)) lines.Add($"  [{n.Kind}] {n.Text}   (gebruikt {n.Uses}x, laatst {n.LastUsed.ToLocalTime():d-M-yyyy})");
            lines.Add("");
        }
        System.IO.File.WriteAllLines(path, lines);
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", "\"" + path + "\"") { UseShellExecute = true }); }
        catch (Exception ex) { MemoryStatus.Text = "Openen lukte niet: " + ex.Message; }
    }

    private void ClearMemory()
    {
        var n = Vox.Shared.GlobalMemory.Shared.Count;
        if (MessageBox.Show(this, $"Alles wat Vox onthouden heeft ({n} dingen) wissen? Dit kan niet ongedaan worden gemaakt.", "Vox",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        Vox.Shared.GlobalMemory.Shared.Clear();
        UpdateMemoryStatus();
    }

    // ================================================================== Claude accounts

    private string _claudeAccount = "";
    private bool _claudeBusy;

    /// <summary>Puts the window in front of everything, also when Windows' foreground lock would keep it behind.</summary>
    internal static void BringToFront(Window window)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (Vox.Automation.WindowManager.Activate(hwnd)) return;
        window.Topmost = true; // last resort: at least visible on top
        window.Topmost = false;
        window.Activate();
    }

    /// <summary>Fills the account list with the sign-in state of each account (organisation, plan, e-mail).</summary>
    private async Task LoadClaudeAccountsAsync(string select)
    {
        _claudeBusy = true;
        UpdateClaudeAccountButtons();
        try
        {
            var ids = Vox.Core.Claude.ClaudeAccounts.List();
            if (!ids.Contains(select)) select = "";
            ClaudeAccountBox.Items.Clear();
            foreach (var id in ids)
                ClaudeAccountBox.Items.Add(new ComboBoxItem { Content = id.Length == 0 ? "Standaard (login van de Claude-CLI) — controleren…" : "Controleren…", Tag = id });
            SelectByTag(ClaudeAccountBox, select);
            if (Vox.Core.Claude.ClaudeCli.FindClaude() is null)
            {
                ClaudeAccountHint.Text = "De Claude-CLI is niet gevonden. Installeer Claude Code (claude.com/claude-code).";
                return;
            }
            var statuses = await Task.WhenAll(ids.Select(id => Task.Run(() => Vox.Core.Claude.ClaudeAccounts.StatusAsync(id))));
            foreach (var status in statuses)
                if (ClaudeAccountBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == status.Id) is { } item)
                    item.Content = status.Label;
        }
        catch (Exception ex) { ClaudeAccountHint.Text = "De Claude-accounts konden niet gelezen worden: " + ex.Message; }
        finally
        {
            _claudeBusy = false;
            UpdateClaudeAccountButtons();
        }
    }

    private string SelectedClaudeAccount => ClaudeAccountBox.SelectedItem is ComboBoxItem { Tag: string id } ? id : "";

    private void UpdateClaudeAccountButtons()
    {
        bool own = SelectedClaudeAccount.Length > 0;
        ClaudeAddAccountButton.IsEnabled = !_claudeBusy;
        ClaudeLoginButton.IsEnabled = !_claudeBusy && own;
        ClaudeRemoveAccountButton.IsEnabled = !_claudeBusy && own;
        ClaudeLoginButton.ToolTip = own ? null : "De standaardlogin wijzig je in een terminal met: claude auth login";
    }

    private async Task AddClaudeAccountAsync()
    {
        var id = Vox.Core.Claude.ClaudeAccounts.Create();
        if (!await RunClaudeLoginAsync(id))
        {
            try { await Vox.Core.Claude.ClaudeAccounts.RemoveAsync(id); } catch { }
            await LoadClaudeAccountsAsync(SelectedClaudeAccount);
            return;
        }
        await LoadClaudeAccountsAsync(id);
    }

    private async Task LoginClaudeAccountAsync()
    {
        var id = SelectedClaudeAccount;
        if (id.Length == 0) return;
        await RunClaudeLoginAsync(id);
        await LoadClaudeAccountsAsync(id);
    }

    /// <summary>Runs "claude auth login" for an account in its own window; true when signed in afterwards.</summary>
    private async Task<bool> RunClaudeLoginAsync(string id)
    {
        _claudeBusy = true;
        UpdateClaudeAccountButtons();
        ClaudeAccountHint.Text = "Er opent een venster van de Claude-CLI en je browser. Log in en kies de organisatie; het venster sluit daarna vanzelf.";
        try
        {
            await Vox.Core.Claude.ClaudeAccounts.LoginAsync(id);
            var status = await Task.Run(() => Vox.Core.Claude.ClaudeAccounts.StatusAsync(id));
            ClaudeAccountHint.Text = status.LoggedIn && !status.ApiKey
                ? "✓ Ingelogd: " + status.Label + ". Klik op Opslaan om dit account te gebruiken."
                : status.ApiKey ? "Dit account is met een API-sleutel ingelogd, niet met een abonnement. Log opnieuw in met je Claude-account."
                : "Inloggen is niet afgerond.";
            return status.LoggedIn;
        }
        catch (Exception ex)
        {
            ClaudeAccountHint.Text = "Inloggen lukte niet: " + ex.Message;
            return false;
        }
        finally
        {
            _claudeBusy = false;
            UpdateClaudeAccountButtons();
        }
    }

    private async Task RemoveClaudeAccountAsync()
    {
        var id = SelectedClaudeAccount;
        if (id.Length == 0) return;
        var label = (ClaudeAccountBox.SelectedItem as ComboBoxItem)?.Content as string ?? id;
        if (MessageBox.Show(this, $"Account '{label}' uitloggen en uit Vox verwijderen?", "Vox", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        _claudeBusy = true;
        UpdateClaudeAccountButtons();
        try
        {
            await Vox.Core.Claude.ClaudeAccounts.RemoveAsync(id);
            ClaudeAccountHint.Text = "Account verwijderd. Vox gebruikt nu de standaardlogin, tenzij je een ander account kiest.";
        }
        catch (Exception ex) { ClaudeAccountHint.Text = "Verwijderen lukte niet: " + ex.Message; }
        if (_claudeAccount == id) _claudeAccount = "";
        await LoadClaudeAccountsAsync("");
    }

    private async Task CheckChatGptAsync()
    {
        if (Vox.Core.ChatGpt.CodexAppServer.FindCodex() is null)
        {
            ChatGptStatus.Text = "De Codex-CLI van OpenAI is niet geïnstalleerd. Installeer hem met: npm install -g @openai/codex";
            ChatGptLoginButton.IsEnabled = false;
            return;
        }
        ChatGptStatus.Text = "Controleren…";
        try
        {
            var server = Vox.Core.ChatGpt.CodexAppServer.Shared;
            if (!await Task.Run(() => server.IsSignedInAsync()))
            {
                ChatGptStatus.Text = "Nog niet ingelogd.";
                return;
            }
            var models = await Task.Run(() => server.ModelsAsync());
            ChatGptStatus.Text = "✓ Ingelogd met ChatGPT.";
            ChatGptLoginButton.Content = "Opnieuw inloggen";
            var selected = TagOf(ChatGptModelBox);
            while (ChatGptModelBox.Items.Count > 1) ChatGptModelBox.Items.RemoveAt(1);
            foreach (var m in models)
                ChatGptModelBox.Items.Add(new ComboBoxItem { Content = m.Id + (m.IsDefault ? " (standaard)" : "") + (m.Audio ? "" : " — hoort geen spraak"), Tag = m.Id });
            SelectByTag(ChatGptModelBox, selected);
        }
        catch (Exception ex) { ChatGptStatus.Text = "ChatGPT controleren mislukt: " + ex.Message; }
    }

    private async Task SignInAsync()
    {
        ChatGptLoginButton.IsEnabled = false;
        ChatGptStatus.Text = "Log in via de browser die nu opent…";
        try
        {
            await Task.Run(() => Vox.Core.ChatGpt.CodexAppServer.Shared.SignInAsync(
                url => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.ToString()) { UseShellExecute = true }), CancellationToken.None));
            await CheckChatGptAsync();
        }
        catch (Exception ex) { ChatGptStatus.Text = "Inloggen mislukt: " + ex.Message; }
        finally { ChatGptLoginButton.IsEnabled = true; }
    }

    private static void SelectByTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
            if ((string?)item.Tag == tag) { box.SelectedItem = item; return; }
        box.SelectedIndex = 0;
    }

    private static string TagOf(ComboBox box) => (string?)((ComboBoxItem?)box.SelectedItem)?.Tag ?? "";

    private bool TryCollect(out VoxSettings s, out string? key, out string? error)
    {
        s = _original.Clone();
        key = string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? ApiKey : ApiKeyBox.Password.Trim();
        error = null;

        s.Model = ModelBox.Text.Trim();
        s.Voice = VoiceBox.Text.Trim();
        s.ListeningMode = Enum.Parse<ListeningMode>(TagOf(ListenModeBox));
        s.ResponseMode = Enum.Parse<ResponseMode>(TagOf(ResponseModeBox));
        s.SilenceDurationMs = (int)SilenceSlider.Value;
        s.EchoCancellation = AecBox.IsChecked == true;
        s.MuteMicWhileSpeaking = MuteWhileSpeakingBox.IsChecked == true;
        s.PushToTalkKeepMicOpen = KeepMicOpenBox.IsChecked == true;
        s.Hotkeys = new HotkeySettings
        {
            FocusInput = HotkeyInputBox.Text.Trim(),
            Listen = HotkeyListenBox.Text.Trim(),
            EmergencyStop = HotkeyStopBox.Text.Trim(),
        };
        s.OverlayPosition = TagOf(PositionBox);
        s.OverlayAutoCollapse = AutoCollapseBox.IsChecked == true;
        s.ShowDebugMessages = DebugMessagesBox.IsChecked == true;
        s.StopOnMouseMove = StopOnMouseBox.IsChecked == true;
        s.ShowMouseMovement = ShowMouseMovementBox.IsChecked == true;
        s.FlashWhenDone = FlashWhenDoneBox.IsChecked == true;
        s.SystemPrompt = SystemPromptBox.Text.Trim();
        s.CustomInstructions = CustomInstructionsBox.Text.Trim();
        s.TextInputMethod = TagOf(TextMethodBox);
        s.VerboseProtocolLog = VerboseLogBox.IsChecked == true;
        s.EnableComputerControl = ComputerControlBox.IsChecked == true;
        s.ConfirmImportantActions = ConfirmActionsBox.IsChecked == true;
        s.OnlyRespondToRequests = OnlyRequestsBox.IsChecked == true;
        s.ActWhileTalking = ActWhileTalkingBox.IsChecked == true;
        s.AllowCommands = AllowCommandsBox.IsChecked == true;
        s.AllowWebSearch = WebSearchBox.IsChecked == true;
        if (TagOf(ComputerUseModelBox) is { Length: > 0 } cuModel) s.ComputerUseModel = cuModel;
        s.ToolBehavior = TagOf(ToolBehaviorBox);
        s.ScreenSharing = Enum.TryParse<ScreenSharing>(TagOf(ScreenSharingBox), out var sharing) ? sharing : ScreenSharing.OnCommand;
        s.VisionMaxSize = int.TryParse(TagOf(VisionSizeBox), out var size) ? size : 1920;
        s.MediaResolution = TagOf(MediaResolutionBox);
        s.VisionPrimaryMonitor = PrimaryMonitorBox.IsChecked == true;
        s.InputProvider = Enum.TryParse<AiProvider>(TagOf(InputProviderBox), out var input) ? input : AiProvider.Gemini;
        s.ControlProvider = Enum.TryParse<AiProvider>(TagOf(ControlProviderBox), out var control) ? control : AiProvider.Gemini;
        s.ChatGptModel = TagOf(ChatGptModelBox);
        if (TagOf(ClaudeModelBox) is { Length: > 0 } claudeModel) s.ClaudeModel = claudeModel;
        s.ClaudeAccess = TagOf(ClaudeAccessBox) == "ApiKey" ? ClaudeAccess.ApiKey : ClaudeAccess.Subscription;
        s.EnableMemory = MemoryBox.IsChecked == true;
        s.ClaudeAccount = ClaudeAccountBox.SelectedItem is ComboBoxItem { Tag: string account } ? account : _claudeAccount;
        var projectFolder = ProjectFolderText;
        var projectProblem = projectFolder.Length > 0 ? Vox.Core.Claude.ClaudeProject.Problem(projectFolder) : null;
        s.ProjectFolder = projectFolder.Length > 0 && projectProblem is null ? Vox.Core.Claude.ClaudeProject.Normalize(projectFolder) : projectFolder;
        if (TagOf(ProjectEffortBox) is { Length: > 0 } effort) s.ProjectEffort = effort;
        s.ProjectAllowSafeCommands = ProjectSafeCommandsBox.IsChecked == true;
        s.ProjectAutoMode = ProjectAutoBox.IsChecked == true;
        s.ProjectTestOwnWindowsOnly = TagOf(ProjectScopeBox) != "all";
        if (TagOf(ProjectModelBox) is { Length: > 0 } projectModel) s.ProjectModel = projectModel;
        s.ProjectChatVisible = ProjectChatBox.IsChecked == true;
        s.ProjectChatTransparency = (int)ChatTransparencySlider.Value;

        if (string.IsNullOrWhiteSpace(key) && s.NeedsGeminiKey) error = "Vul een Gemini API-key in (of kies ChatGPT of Claude voor zowel invoer als besturing).";
        else if (s.UsesClaude && s.ClaudeAccess == ClaudeAccess.ApiKey && string.IsNullOrWhiteSpace(ClaudeKeyBox.Password) && !_hasClaudeKey && !VoxSettings.ClaudeKeyFromEnvironment)
            error = "Vul een Claude API-sleutel in. Je maakt er een aan op platform.claude.com (API keys).";
        else if (projectProblem is not null && s.InputProvider == AiProvider.Claude && s.ClaudeAccess == ClaudeAccess.Subscription)
            error = "Projectmap: " + projectProblem;
        else if (s.Model.Length == 0) error = "Vul een modelnaam in.";
        else
        {
            foreach (var (name, value) in new[] { ("Invoerveld", s.Hotkeys.FocusInput), ("Luisteren", s.Hotkeys.Listen), ("Noodstop", s.Hotkeys.EmergencyStop) })
                if (!HotkeyChord.TryParse(value, out _)) { error = $"Sneltoets '{name}' is ongeldig: '{value}'."; break; }
        }
        return error is null;
    }

    private void Save()
    {
        if (!TryCollect(out var s, out var key, out var error))
        {
            MessageBox.Show(this, error, "Vox", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!string.IsNullOrWhiteSpace(ApiKeyBox.Password) && !VoxSettings.ApiKeyFromEnvironment)
            VoxSettings.SaveApiKey(ApiKeyBox.Password);
        if (!string.IsNullOrWhiteSpace(ClaudeKeyBox.Password))
            VoxSettings.SaveClaudeKey(ClaudeKeyBox.Password);
        if (s.ProjectFolder.Length > 0 && Vox.Core.Claude.ClaudeProject.Problem(s.ProjectFolder) is null)
            Vox.Core.Claude.ClaudeProject.Touch(s.ProjectFolder);
        if (Autostart.Set(AutostartBox.IsChecked == true) is { } autostartError)
            MessageBox.Show(this, autostartError, "Vox", MessageBoxButton.OK, MessageBoxImage.Warning);
        Result = s;
        ApiKey = key;
        DialogResult = true;
    }

    private async Task TestAsync()
    {
        if (!TryCollect(out var s, out var key, out var error))
        {
            TestResult.Text = error;
            return;
        }
        TestButton.IsEnabled = false;
        TestResult.Text = "Bezig met testen…";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string claude = "";
        if (s.UsesClaude)
        {
            if (s.ClaudeAccess == ClaudeAccess.Subscription)
            {
                // Checks the sign-in of the Claude CLI without spending anything.
                var problem = await Vox.Core.Claude.ClaudeCli.SignInProblemAsync(s.ClaudeAccount, CancellationToken.None);
                claude = problem is null
                    ? "✓ Claude is ingelogd: " + (await Vox.Core.Claude.ClaudeAccounts.StatusAsync(s.ClaudeAccount)).Label
                    : "✗ " + problem;
            }
            else
            {
                // Checks the key and the model without spending tokens.
                var claudeKey = string.IsNullOrWhiteSpace(ClaudeKeyBox.Password) ? VoxSettings.LoadClaudeKey() : ClaudeKeyBox.Password.Trim();
                try
                {
                    var id = await Task.Run(() => Vox.Core.Claude.ClaudeChat.CheckAsync(Vox.Core.Claude.ClaudeChat.CreateClient(claudeKey), s.ClaudeModel, CancellationToken.None));
                    claude = $"✓ Claude-sleutel werkt, model {id}";
                }
                catch (Exception ex) { claude = "✗ " + Vox.Core.Claude.ClaudeErrors.Describe(ex); }
            }
            if (s.InputProvider == AiProvider.Claude)
            {
                TestResult.Text = claude + $" ({sw.ElapsedMilliseconds} ms)";
                TestButton.IsEnabled = true;
                return;
            }
            claude += "\n";
        }
        if (s.InputProvider == AiProvider.ChatGpt)
        {
            try
            {
                var model = await Task.Run(() => Vox.Core.ChatGpt.CodexAppServer.Shared.PickModelAsync(s.ChatGptModel, CancellationToken.None));
                TestResult.Text = claude + $"✓ Verbonden met ChatGPT, model {model.Id}{(model.Audio ? "" : " (hoort geen spraak)")} ({sw.ElapsedMilliseconds} ms)";
            }
            catch (Exception ex) { TestResult.Text = claude + "✗ " + ex.Message; }
            TestButton.IsEnabled = true;
            return;
        }
        var result = await VoxSession.TestConnectionAsync(s, key!);
        TestResult.Text = claude + (result is null
            ? $"✓ Verbonden met {s.Model} ({sw.ElapsedMilliseconds} ms)"
            : "✗ " + result);
        TestButton.IsEnabled = true;
    }
}
