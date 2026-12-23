namespace Vox.Core.Setup;

/// <summary>With Gemini as the service that listens: who operates the computer (the setup wizard offers this as one choice).</summary>
public enum GeminiHelper
{
    /// <summary>Gemini does everything; only a Gemini key is needed.</summary>
    None,
    /// <summary>Gemini operates the computer; Claude does the difficult background tasks.</summary>
    ClaudeForTasks,
    /// <summary>Claude does every action.</summary>
    Claude,
    /// <summary>ChatGPT does every action.</summary>
    ChatGpt,
}

/// <summary>What the setup wizard decides, without its window: which settings follow from a choice and what is still missing.</summary>
public static class SetupChoices
{
    /// <summary>The Computer Use model when Gemini does everything itself (first Gemini choice in the settings).</summary>
    public const string GeminiComputerUse = "gemini-3.8-flash";

    /// <summary>The page where Google makes an API key.</summary>
    public const string GeminiKeyPage = "https://aistudio.google.com/apikey";

    /// <summary>
    /// The official install command for the CLI of a service, to run in PowerShell (code.claude.com/docs/en/setup and
    /// github.com/openai/codex, 23-12-2026). Both install for this user only, without administrator rights.
    /// </summary>
    public static string? InstallCommand(AiProvider service) => service switch
    {
        AiProvider.Claude => "irm https://claude.ai/install.ps1 | iex",
        AiProvider.ChatGpt => "irm https://chatgpt.com/codex/install.ps1 | iex",
        _ => null,
    };

    /// <summary>
    /// The wizard is needed: Vox was never set up here (no settings saved), or it cannot work because the Gemini key is gone.
    /// </summary>
    public static bool Needed(VoxSettings settings, string? geminiKey, bool settingsExist) =>
        !settingsExist || (settings.NeedsGeminiKey && string.IsNullOrWhiteSpace(geminiKey));

    /// <summary>
    /// Makes one service do everything. Already the chosen service: nothing changes, so a combination made in the
    /// settings (one listens, another operates) survives going through the wizard again.
    /// </summary>
    public static void UseService(VoxSettings s, AiProvider service)
    {
        if (s.InputProvider != service)
        {
            s.InputProvider = service;
            s.ControlProvider = service;
            if (service == AiProvider.Gemini) s.ComputerUseModel = GeminiComputerUse;
        }
        // Claude does not hear speech: no microphone.
        if (service == AiProvider.Claude) s.ListeningMode = ListeningMode.Off;
    }

    public static GeminiHelper HelperOf(VoxSettings s) => s.ControlProvider switch
    {
        AiProvider.Claude => GeminiHelper.Claude,
        AiProvider.ChatGpt => GeminiHelper.ChatGpt,
        _ => s.ComputerUseModel == VoxSettings.ClaudeComputerUse ? GeminiHelper.ClaudeForTasks : GeminiHelper.None,
    };

    public static void UseHelper(VoxSettings s, GeminiHelper helper)
    {
        if (helper == HelperOf(s)) return; // keeps another Gemini model chosen in the settings
        s.ControlProvider = helper switch
        {
            GeminiHelper.Claude => AiProvider.Claude,
            GeminiHelper.ChatGpt => AiProvider.ChatGpt,
            _ => AiProvider.Gemini,
        };
        if (helper == GeminiHelper.None) s.ComputerUseModel = GeminiComputerUse;
        else if (helper == GeminiHelper.ClaudeForTasks) s.ComputerUseModel = VoxSettings.ClaudeComputerUse;
    }

    /// <summary>The services that have to be connected with these settings, the one the user talks to first.</summary>
    public static IReadOnlyList<AiProvider> Services(VoxSettings s) =>
        new[] { s.InputProvider, s.ControlProvider, s.BackgroundProvider }.Distinct().ToList();

    public static string Name(AiProvider p) => p switch { AiProvider.ChatGpt => "ChatGPT", AiProvider.Claude => "Claude", _ => "Gemini" };

    /// <summary>The company that receives commands and screen images.</summary>
    public static string Company(AiProvider p) => p switch { AiProvider.ChatGpt => "OpenAI", AiProvider.Claude => "Anthropic", _ => "Google" };

    /// <summary>"Google", "Google en Anthropic", "Google, OpenAI en Anthropic".</summary>
    public static string Join(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count < 2 ? string.Concat(list) : string.Join(", ", list.Take(list.Count - 1)) + " en " + list[^1];
    }

    /// <summary>What is wrong with the hotkeys, or null. They work everywhere, so a bare letter would make typing impossible.</summary>
    public static string? HotkeyProblem(HotkeySettings keys)
    {
        var seen = new Dictionary<HotkeyChord, string>();
        foreach (var (name, value) in new[] { ("Een opdracht typen", keys.FocusInput), ("Praten", keys.Listen), ("Noodstop", keys.EmergencyStop) })
        {
            if (!HotkeyChord.TryParse(value, out var chord)) return $"De sneltoets voor '{name}' klopt niet: '{value}'.";
            bool functionKey = chord.Key is >= 0x70 and <= 0x87;
            if (!functionKey && (chord.Modifiers & ~KeyModifiers.Shift) == 0)
                return $"De sneltoets voor '{name}' heeft Ctrl, Alt of Win nodig: '{value}' alleen zou je dan nergens meer kunnen typen.";
            if (seen.TryGetValue(chord, out var other)) return $"'{other}' en '{name}' hebben dezelfde sneltoets: {value}.";
            seen[chord] = name;
        }
        return null;
    }

    /// <summary>The choices in short lines (heading, value) for the last page.</summary>
    public static IReadOnlyList<(string Heading, string Value)> Summary(VoxSettings s)
    {
        var ai = Name(s.InputProvider);
        if (s.ControlProvider != s.InputProvider) ai += $", {Name(s.ControlProvider)} bedient de computer";
        else if (s.BackgroundProvider != s.InputProvider) ai += $", {Name(s.BackgroundProvider)} voor lastige taken";
        var listen = s.InputProvider == AiProvider.Claude ? "Alleen typen" : s.ListeningMode switch
        {
            ListeningMode.On => "Handsfree praten of typen",
            ListeningMode.PushToTalk => "Toets ingedrukt houden of typen",
            _ => "Alleen typen",
        };
        var answer = s.ResponseMode switch
        {
            ResponseMode.TextOnly => "antwoord als tekst",
            ResponseMode.SpeechOnly => "gesproken antwoord",
            _ => "antwoord in spraak en tekst",
        };
        var screen = s.ScreenSharing switch
        {
            ScreenSharing.Off => "Vox ziet je scherm niet",
            ScreenSharing.Continuous => "Vox kijkt doorlopend mee",
            _ => "Vox kijkt mee bij opdrachten",
        };
        var control = !s.EnableComputerControl ? "bedient niets"
            : s.ConfirmImportantActions ? "vraagt eerst bij belangrijke acties" : "vraagt niets bij belangrijke acties";
        return
        [
            ("AI-service", ai),
            ("Praten en typen", $"{listen}, {answer}"),
            ("Zien en bedienen", $"{screen}, {control}"),
            ("Sneltoetsen", $"Typen {s.Hotkeys.FocusInput}"
                + (listen == "Alleen typen" ? "" : $", praten {s.Hotkeys.Listen}") + $", noodstop {s.Hotkeys.EmergencyStop}"),
        ];
    }
}
