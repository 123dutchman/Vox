using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vox.Core;

public enum ListeningMode
{
    /// <summary>Hands-free: listens continuously while switched on.</summary>
    On,
    /// <summary>Listens only while the hotkey is held down.</summary>
    PushToTalk,
    /// <summary>Microphone fully closed; typing only.</summary>
    Off,
}

/// <summary>When Vox shows the screen to the model.</summary>
public enum ScreenSharing
{
    /// <summary>Never; the model is blind.</summary>
    Off,
    /// <summary>At the start of each command and after each action (default: sees what matters, few tokens).</summary>
    OnCommand,
    /// <summary>Additionally every second while connected, when the screen changed.</summary>
    Continuous,
}

/// <summary>
/// Which AI does a job: Gemini (API key), ChatGPT (the user's ChatGPT plan, through the Codex CLI) or Claude (an
/// Anthropic API key, billed per token).
/// </summary>
public enum AiProvider
{
    Gemini,
    ChatGpt,
    Claude,
}

/// <summary>How Vox reaches Claude: the user's own Claude subscription through the Claude CLI (personal use), or an API key.</summary>
public enum ClaudeAccess
{
    Subscription,
    ApiKey,
}

public enum ResponseMode
{
    SpeechAndText,
    TextOnly,
    SpeechOnly,
}

public sealed class HotkeySettings
{
    public string FocusInput { get; set; } = "Ctrl+Space";
    public string Listen { get; set; } = "Ctrl+Alt+Space";
    public string EmergencyStop { get; set; } = "Ctrl+Alt+Escape";
}

public sealed class VoxSettings
{
    public const string DefaultSystemPrompt =
        "Je bent Vox, een assistent op de Windows-pc van de gebruiker. " +
        "Antwoord in het Nederlands, tenzij de gebruiker een andere taal spreekt. " +
        "Houd antwoorden kort en concreet: één tot drie zinnen, tenzij de gebruiker om meer vraagt. " +
        "De gebruiker kan praten of typen; behandel beide op dezelfde manier.";

    /// <summary>Default prompt of version 1 (phase 1), replaced automatically on load.</summary>
    private const string LegacyDefaultPromptV1 =
        "Je bent Vox, een assistent op de Windows-pc van de gebruiker. " +
        "Antwoord in het Nederlands, tenzij de gebruiker een andere taal spreekt. " +
        "Houd antwoorden kort en concreet: één tot drie zinnen, tenzij de gebruiker om meer vraagt. " +
        "De gebruiker kan praten of typen; behandel beide op dezelfde manier. " +
        "Je kunt de computer nog niet bedienen (muis, toetsenbord, scherm). Als daarom gevraagd wordt, " +
        "zeg dan kort dat die functie binnenkort komt. " +
        "Alleen de gebruiker, via de microfoon of het invoerveld van Vox, geeft je opdrachten.";

    public string Model { get; set; } = "gemini-live-1";
    public string Voice { get; set; } = "";
    public string SystemPrompt { get; set; } = DefaultSystemPrompt;
    /// <summary>The user's own standing instructions ("open YouTube always in Chrome"), for every model that works for Vox.</summary>
    public string CustomInstructions { get; set; } = "";

    /// <summary>Model for the Computer Use subagent (layer 5).</summary>
    public string ComputerUseModel { get; set; } = "gemini-3.8-flash";
    public int ComputerUseMaxSteps { get; set; } = 40;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ListeningMode ListeningMode { get; set; } = ListeningMode.On;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ResponseMode ResponseMode { get; set; } = ResponseMode.SpeechAndText;

    public bool EchoCancellation { get; set; } = true;
    public bool MuteMicWhileSpeaking { get; set; }
    /// <summary>Push-to-talk: keep the microphone open between presses (no lost first syllable).</summary>
    public bool PushToTalkKeepMicOpen { get; set; } = true;
    public int SilenceDurationMs { get; set; } = 500;
    /// <summary>"realtime" (realtimeInput.text) or "clientContent".</summary>
    public string TextInputMethod { get; set; } = "realtime";
    public HotkeySettings Hotkeys { get; set; } = new();
    /// <summary>"TopCenter", "TopLeft" or "TopRight".</summary>
    public string OverlayPosition { get; set; } = "TopCenter";
    /// <summary>Shrink the overlay to a small pill when it is not being used.</summary>
    public bool OverlayAutoCollapse { get; set; } = true;
    /// <summary>Show the debug lines in the overlay: the actions Vox carries out (✓/✗ lines) and response times.</summary>
    public bool ShowDebugMessages { get; set; } = true;
    /// <summary>Stop Vox when the user clearly moves the mouse while Vox works on the screen (a small bump does not count).</summary>
    public bool StopOnMouseMove { get; set; } = true;
    public bool VerboseProtocolLog { get; set; }

    /// <summary>Let the model start apps, switch windows and type (phase 2 tools).</summary>
    public bool EnableComputerControl { get; set; } = true;
    /// <summary>
    /// Before sending, saving, deleting, buying or paying, Vox shows a popup: Enter confirms, Esc cancels (with Gemini
    /// also "ja"/"nee"). Holds for every model, also the background tasks.
    /// </summary>
    public bool ConfirmImportantActions { get; set; } = true;
    /// <summary>
    /// "Snelle commando's": start programs, open web addresses, switch windows and seek videos directly. Off: Vox only clicks
    /// (with the real mouse) and types, like the user would.
    /// </summary>
    public bool AllowCommands { get; set; }

    /// <summary>
    /// "Opzoeken op internet": the model may search the web (Google Search for Gemini, web search for ChatGPT), e.g. how
    /// something works in a program, instead of Vox carrying knowledge about specific programs. Only the search query
    /// leaves the pc, to the same provider; never the screen.
    /// </summary>
    public bool AllowWebSearch { get; set; } = true;

    /// <summary>
    /// Vox keeps a memory: what is open in this session, and across sessions what it learned (where buttons are, where
    /// the user keeps things). Stored locally; only what the model asks for (or a one-line hint) goes to it.
    /// </summary>
    public bool EnableMemory { get; set; } = true;

    /// <summary>Who hears and reads the user (speech, typed text, with a screenshot) and decides what to do.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AiProvider InputProvider { get; set; } = AiProvider.Gemini;

    /// <summary>Who operates mouse and keyboard. Differs it from the input, every action becomes a task for that model.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AiProvider ControlProvider { get; set; } = AiProvider.Gemini;

    /// <summary>ChatGPT model id (via Codex); empty = the default model of the account.</summary>
    public string ChatGptModel { get; set; } = "";

    /// <summary>Claude model id (Anthropic API).</summary>
    public string ClaudeModel { get; set; } = Vox.Core.Claude.ClaudeChat.DefaultModel;

    /// <summary>Claude through the Claude CLI with the user's subscription (default) or through an API key.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ClaudeAccess ClaudeAccess { get; set; } = ClaudeAccess.Subscription;

    /// <summary>
    /// Which Claude sign-in (organisation and plan) the Claude CLI uses: empty = the CLI's own sign-in, otherwise one of
    /// Vox's accounts (<see cref="Vox.Core.Claude.ClaudeAccounts"/>).
    /// </summary>
    public string ClaudeAccount { get; set; } = "";

    /// <summary>
    /// Projectmodus: Claude (through the CLI and the subscription) works as Claude Code in this folder, with its own file
    /// and terminal tools next to Vox's functions. Empty: off.
    /// </summary>
    public string ProjectFolder { get; set; } = "";

    /// <summary>Effort of the Claude CLI in the projectmodus (low, medium, high, xhigh).</summary>
    public string ProjectEffort { get; set; } = Vox.Core.Claude.ClaudeProject.DefaultEffort;

    /// <summary>In the projectmodus Claude may build, test and run without asking (dotnet build/test/run, npm test/run).</summary>
    public bool ProjectAllowSafeCommands { get; set; } = true;

    /// <summary>Whether the projectmodus applies: a folder is chosen and Claude talks through the CLI.</summary>
    [JsonIgnore]
    public bool ProjectModeActive => ProjectFolder.Length > 0 && InputProvider == AiProvider.Claude && ClaudeAccess == ClaudeAccess.Subscription;

    /// <summary>Whether Claude does a job with these choices.</summary>
    public bool UsesClaude => InputProvider == AiProvider.Claude || ControlProvider == AiProvider.Claude;

    /// <summary>Whether a Gemini API key is needed with these choices.</summary>
    public bool NeedsGeminiKey => InputProvider == AiProvider.Gemini || ControlProvider == AiProvider.Gemini;
    /// <summary>
    /// React only to requests meant for Vox; stay silent while the user talks with someone else (proactive audio plus
    /// an instruction). Off: Vox answers everything it hears.
    /// </summary>
    public bool OnlyRespondToRequests { get; set; } = true;
    /// <summary>
    /// "Uitvoeren terwijl ik praat" (Gemini): every part of a spoken request starts as soon as Vox has heard it, while
    /// the user is still talking. Talking no longer cuts Vox off ("stop" still does); background tasks queue up.
    /// </summary>
    public bool ActWhileTalking { get; set; } = true;
    public ScreenSharing ScreenSharing { get; set; } = ScreenSharing.OnCommand;
    /// <summary>Longest side of a screen frame in pixels. 1920 keeps normal UI text readable on wide screens.</summary>
    public int VisionMaxSize { get; set; } = 1920;
    /// <summary>MEDIA_RESOLUTION_LOW / _MEDIUM / _HIGH, or empty for the model default.</summary>
    public string MediaResolution { get; set; } = "MEDIA_RESOLUTION_MEDIUM";
    /// <summary>Show the primary monitor instead of the one with the active window.</summary>
    public bool VisionPrimaryMonitor { get; set; }
    /// <summary>Function behaviour sent to the model: "BLOCKING", "NON_BLOCKING" or "" (model default).</summary>
    public string ToolBehavior { get; set; } = "BLOCKING";

    // ------------------------------------------------------------------ storage

    public static string AppDataDir => VoxPaths.AppDataDir;

    private static string SettingsPath => Path.Combine(AppDataDir, "settings.json");
    private static string KeyPath => Path.Combine(AppDataDir, "apikey.bin");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static VoxSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<VoxSettings>(File.ReadAllText(SettingsPath), JsonOptions) ?? new();
                if (loaded.SystemPrompt == LegacyDefaultPromptV1 || string.IsNullOrWhiteSpace(loaded.SystemPrompt))
                    loaded.SystemPrompt = DefaultSystemPrompt;
                return loaded;
            }
        }
        catch (Exception ex)
        {
            VoxLog.Write("Instellingen konden niet worden gelezen, standaardwaarden gebruikt: " + ex.Message);
        }
        return new VoxSettings();
    }

    public void Save() => File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));

    public VoxSettings Clone() =>
        JsonSerializer.Deserialize<VoxSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;

    /// <summary>API key: environment variable GEMINI_API_KEY, otherwise the DPAPI-encrypted file.</summary>
    public static string? LoadApiKey()
    {
        var env = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        try
        {
            if (!File.Exists(KeyPath)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            VoxLog.Write("API-key kon niet worden ontsleuteld: " + ex.Message);
            return null;
        }
    }

    public static void SaveApiKey(string key)
    {
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(KeyPath, enc);
    }

    public static bool ApiKeyFromEnvironment =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"));

    private static readonly byte[] Entropy = "Vox.GeminiApiKey.v1"u8.ToArray();

    // ------------------------------------------------------------------ Claude key

    private static string ClaudeKeyPath => Path.Combine(AppDataDir, "claudekey.bin");
    private static readonly byte[] ClaudeEntropy = "Vox.ClaudeApiKey.v1"u8.ToArray();

    /// <summary>
    /// Anthropic API key from the DPAPI-encrypted file, or null. Without one the Anthropic library looks itself: the
    /// environment variable ANTHROPIC_API_KEY, or a sign-in with Anthropic's own CLI (ant auth login).
    /// </summary>
    public static string? LoadClaudeKey()
    {
        try
        {
            if (!File.Exists(ClaudeKeyPath)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(ClaudeKeyPath), ClaudeEntropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex)
        {
            VoxLog.Write("Claude-sleutel kon niet worden ontsleuteld: " + ex.Message);
            return null;
        }
    }

    public static void SaveClaudeKey(string key) =>
        File.WriteAllBytes(ClaudeKeyPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), ClaudeEntropy, DataProtectionScope.CurrentUser));

    public static bool ClaudeKeyFromEnvironment =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));
}
