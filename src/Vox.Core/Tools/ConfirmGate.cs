using System.Drawing;
using Vox.Automation;

namespace Vox.Core.Tools;

/// <summary>The kinds of steps Vox lets the user confirm first: they reach other people, keep or destroy work, or cost money.</summary>
public enum ImportantKind { Send, Save, Delete, Buy, Other }

/// <summary>A step that waits for the user's yes: what kind it is and, in words, what Vox is about to do.</summary>
public sealed record ImportantAction(ImportantKind Kind, string What)
{
    public string Title => Kind switch
    {
        ImportantKind.Send => "Versturen?",
        ImportantKind.Save => "Opslaan?",
        ImportantKind.Delete => "Verwijderen?",
        ImportantKind.Buy => "Kopen of betalen?",
        _ => "Deze stap toestaan?",
    };
}

/// <summary>Where the keyboard is: the program in front and the focused element.</summary>
public sealed record FocusInfo(string Process, string Title, int ControlType, string Name)
{
    public static readonly FocusInfo None = new("", "", 0, "");
}

/// <summary>
/// The confirmation popup in front of important steps (sending, saving, deleting, buying), for every model alike.
/// The tools ask it right before they click or press a key; while it waits, the user answers with Enter or Esc
/// (or, with Gemini, by saying "ja" or "nee"). Recognising a step is done from what Vox knows for sure at that moment:
/// the name of the button, the key combination and the focused element. A model cannot talk its way past it.
/// </summary>
public static class ConfirmGate
{
    /// <summary>Shows the popup and returns the answer (false on Esc, timeout or stop). Null: confirming is off.</summary>
    public static Func<ImportantAction, CancellationToken, Task<bool>>? Ask { get; set; }

    /// <summary>Reads the element under a point and the focused element; set by the session.</summary>
    public static UiAutomation? Uia { get; set; }

    /// <summary>After a yes, more steps of the same kind within this time pass without asking again (e.g. the app's own "Weet je zeker?").</summary>
    internal static readonly TimeSpan GrantWindow = TimeSpan.FromSeconds(15);

    /// <summary>Time to answer; after that the step is not done.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Set by the executor around a tool call: lets the tool's time limit stand still while the user decides.</summary>
    internal static readonly AsyncLocal<ToolBudget?> Budget = new();

    private static readonly object Sync = new();
    private static readonly Dictionary<ImportantKind, DateTime> Granted = [];
    private static DateTime _grantedAll = DateTime.MinValue;

    public static bool Active => Ask is not null;

    // ================================================================== what the models are told

    public const string Guide = """
        ## Bevestiging door de gebruiker
        - Vlak voordat er iets wordt verstuurd, opgeslagen, verwijderd, gekocht of betaald, vraagt Vox de gebruiker zelf om bevestiging in een popup (Enter of Esc, of "ja"/"nee"). Vraag daarvoor niet eerst zelf of het mag: voer de stap uit, de gebruiker beslist in de popup.
        - Meldt een tool dat de gebruiker het heeft geweigerd, doe het dan niet opnieuw en ook niet op een andere manier. Zeg kort dat het geannuleerd is.
        - Na een ja: vraagt het programma zelf nog "Weet je zeker...?" over dezelfde handeling, beantwoord dat dan met ja.
        - Zegt de gebruiker alleen "ja" of "nee" terwijl de popup openstaat, dan is dat het antwoord op de popup en geen nieuwe opdracht.
        """;

    private static readonly (string Starts, string? Replacement)[] ReplacedLines =
    [
        // ComputerTools.Guide: the popup now does the asking.
        ("- Vraag eerst bevestiging bij acties die iets verwijderen", "- Een programma sluiten waarin werk verloren kan gaan: vraag eerst. Betalen en kopen doe je alleen als de gebruiker daarom vraagt."),
        // UiTools.Guide
        ("- Klik niet op Verzenden, Kopen, Betalen, Verwijderen", "- Klik alleen op Verzenden, Kopen, Betalen, Verwijderen of iets vergelijkbaars als de gebruiker daarom vraagt; de bevestiging vraagt Vox met de popup."),
        // ChatGptComputerUseAgent.Guide (also used for Claude)
        ("- Vraag om bevestiging voordat je iets onomkeerbaars doet", "- Doe niets onomkeerbaars dat niet in het doel staat. Voor versturen, opslaan, verwijderen, kopen en betalen vraagt Vox de gebruiker zelf in een popup: vraag daarvoor geen BEVESTIGING, voer de stap uit. Voor iets anders onomkeerbaars dat niet in het doel staat (bijv. iets publiceren of een account wijzigen) antwoord je alleen met \"BEVESTIGING: \" gevolgd door een korte vraag, en doe je verder niets."),
    ];

    /// <summary>A guide for when the popup is on: lines that told the model to ask first are replaced, and <see cref="Guide"/> is added.</summary>
    public static string Adjust(string guide)
    {
        if (guide.Contains("## Bevestiging door de gebruiker", StringComparison.Ordinal)) return guide;
        var lines = guide.Split('\n').Select(l =>
        {
            var t = l.TrimStart();
            foreach (var (starts, replacement) in ReplacedLines)
                if (t.StartsWith(starts, StringComparison.Ordinal)) return l[..(l.Length - t.Length)] + replacement;
            return l;
        });
        return string.Join("\n", lines).TrimEnd() + "\n\n" + Guide;
    }

    /// <summary>The user said yes to a step of a background task: its next important step within the window needs no second popup.</summary>
    public static void GrantAll(TimeSpan window)
    {
        lock (Sync) _grantedAll = DateTime.UtcNow + window;
    }

    /// <summary>Forgets earlier yes-answers (emergency stop, new settings).</summary>
    public static void ResetGrants()
    {
        lock (Sync) { Granted.Clear(); _grantedAll = DateTime.MinValue; }
    }

    private static bool TakeGrant(ImportantKind kind)
    {
        lock (Sync)
        {
            var now = DateTime.UtcNow;
            if (now < _grantedAll) { _grantedAll = DateTime.MinValue; Granted[kind] = now + GrantWindow; return true; }
            return Granted.TryGetValue(kind, out var until) && now < until;
        }
    }

    private static void Grant(ImportantKind kind)
    {
        lock (Sync) Granted[kind] = DateTime.UtcNow + GrantWindow;
    }

    // ================================================================== asking

    /// <summary>
    /// Asks the user about <paramref name="action"/>. Null: go on (yes, or confirming is off). Otherwise the failed
    /// result the tool returns: the step was not done.
    /// </summary>
    public static async Task<ToolResult?> ConfirmAsync(ImportantAction? action, CancellationToken ct)
    {
        if (action is null || Ask is not { } ask) return null;
        if (TakeGrant(action.Kind))
        {
            VoxLog.Write($"Bevestiging: '{action.What}' valt onder een eerder ja");
            return null;
        }
        VoxLog.Write($"Bevestiging gevraagd: {action.Title} {action.What}");
        var budget = Budget.Value;
        budget?.Pause();
        bool yes;
        try { yes = await ask(action, ct).ConfigureAwait(false); }
        finally { budget?.Resume(); }
        ct.ThrowIfCancellationRequested();
        VoxLog.Write($"Bevestiging: {(yes ? "ja" : "nee")} voor '{action.What}'");
        if (!yes)
            return ToolResult.Fail($"Niet uitgevoerd: de gebruiker heeft dit geweigerd in de bevestigingspopup van Vox ({action.What}). "
                + "Doe het niet opnieuw en ook niet op een andere manier. Zeg kort dat het geannuleerd is.");
        Grant(action.Kind);
        return null;
    }

    /// <summary>Before clicking an element found by name or number.</summary>
    public static Task<ToolResult?> CheckElementAsync(UiElement e, CancellationToken ct)
    {
        if (!Active) return Task.FromResult<ToolResult?>(null);
        return ConfirmAsync(ForElement(e.ControlType, e.Name, ForegroundLabel()), ct);
    }

    /// <summary>Before a left click on a screen point: asks Windows what lies there.</summary>
    public static async Task<ToolResult?> CheckPointAsync(Point p, CancellationToken ct)
    {
        if (!Active || Uia is not { } uia) return null;
        var target = await WithTimeout(uia.ElementAtAsync(p, ct)).ConfigureAwait(false);
        if (target is not { } t) return null;
        return await ConfirmAsync(ForElement(t.ControlType, t.Name, ForegroundLabel()), ct).ConfigureAwait(false);
    }

    /// <summary>Before a key combination (hotkey, press_key, Computer Use keys).</summary>
    public static async Task<ToolResult?> CheckKeysAsync(KeyCombo combo, CancellationToken ct)
    {
        if (!Active || !CouldMatter(combo)) return null;
        var focus = await FocusAsync(ct).ConfigureAwait(false);
        return await ConfirmAsync(ForCombo(combo, focus), ct).ConfigureAwait(false);
    }

    /// <summary>Before Enter in the focused element (press_enter, a typed line break).</summary>
    public static async Task<ToolResult?> CheckEnterAsync(CancellationToken ct)
    {
        if (!Active) return null;
        var focus = await FocusAsync(ct).ConfigureAwait(false);
        return await ConfirmAsync(ForEnter(focus), ct).ConfigureAwait(false);
    }

    /// <summary>What Enter would do in a field Vox fills (set_text): the field has the focus then. Null: nothing to ask.</summary>
    public static ImportantAction? EnterIn(UiElement field)
    {
        if (!Active) return null;
        var fg = WindowManager.Foreground();
        return ForEnter(new FocusInfo(fg?.ProcessName ?? "", fg?.Title ?? "", field.ControlType, field.Name));
    }

    private static async Task<FocusInfo> FocusAsync(CancellationToken ct)
    {
        var fg = WindowManager.Foreground();
        if (fg is null || WindowManager.IsOwnWindow(fg.Handle)) return FocusInfo.None;
        UiTarget? t = Uia is { } uia ? await WithTimeout(uia.FocusedAsync(ct)).ConfigureAwait(false) : null;
        return new FocusInfo(fg.ProcessName, fg.Title, t?.ControlType ?? 0, t?.Name ?? "");
    }

    /// <summary>Reading UI Automation can hang on a busy app: never hold up the step for long.</summary>
    private static async Task<UiTarget?> WithTimeout(Task<UiTarget?> read)
    {
        var done = await Task.WhenAny(read, Task.Delay(700)).ConfigureAwait(false);
        if (done != read) { VoxLog.Write("Bevestiging: UI Automation antwoordde niet op tijd"); return null; }
        try { return await read.ConfigureAwait(false); } catch { return null; }
    }

    private static string? ForegroundLabel()
    {
        var fg = WindowManager.Foreground();
        if (fg is null || WindowManager.IsOwnWindow(fg.Handle)) return null;
        var title = fg.Title.Trim();
        if (title.Length == 0) return fg.ProcessName;
        return title.Length <= 60 ? title : title[..59] + "…";
    }

    // ================================================================== recognising (pure, tested)

    // Whole words; a word in a name like "Bestelling plaatsen" or "Prullenbak leegmaken".
    private static readonly (ImportantKind Kind, string[] Words, string[] Stems)[] Vocabulary =
    [
        (ImportantKind.Buy,
            ["kopen", "koop", "buy", "betalen", "betaal", "pay", "bestellen", "bestel", "afrekenen", "checkout", "purchase", "doneren", "donate"],
            ["afreken"]),
        (ImportantKind.Delete,
            ["delete", "remove", "empty", "discard", "weggooien", "uninstall"],
            ["verwijder", "leegma"]),
        (ImportantKind.Send,
            ["send", "post", "posten", "plaatsen", "tweet", "tweeten", "submit", "indienen"],
            ["verzend", "verstuur", "versturen", "publiceer", "publiceren", "publish"]),
        (ImportantKind.Save,
            ["save", "bewaren", "bewaar"],
            ["opslaan", "opslaa"]),
    ];

    /// <summary>Phrases that read as buying even though their words alone do not ("Place order", "Bestelling plaatsen").</summary>
    private static readonly string[] BuyPhrases = ["place order", "bestelling plaatsen", "order plaatsen", "nu kopen", "buy now", "bestelling afronden"];

    /// <summary>Clicking these is the same as pressing them; list rows, tree items and tabs only select or open.</summary>
    private static bool IsPressable(int controlType) => controlType is UiAutomation.Button or UiAutomation.SplitButton
        or UiAutomation.MenuItem or UiAutomation.Hyperlink;

    /// <summary>What a name means if it is on a button: null for anything that is not important.</summary>
    public static ImportantKind? KindOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (WindowManager.Normalize(name).Length > 50) return null; // a sentence, a mail subject or an article title, not a command
        return KindIn(name);
    }

    /// <summary>The first important word in any text (e.g. a background task's question), whatever its length.</summary>
    public static ImportantKind? KindIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var n = WindowManager.Normalize(text);
        foreach (var phrase in BuyPhrases)
            if (n.Contains(phrase, StringComparison.Ordinal)) return ImportantKind.Buy;
        var words = Words(n);
        if (words.Count == 0) return null;
        foreach (var (kind, exact, stems) in Vocabulary)
            foreach (var w in words)
                if (exact.Contains(w) || stems.Any(s => w.StartsWith(s, StringComparison.Ordinal)))
                    return kind;
        return null;
    }

    internal static List<string> Words(string normalized)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        foreach (var c in normalized)
        {
            if (char.IsLetter(c)) sb.Append(c);
            else if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    /// <summary>A click on an element: important when it is a button, link or menu item with an important name.</summary>
    public static ImportantAction? ForElement(int controlType, string? name, string? where)
    {
        if (!IsPressable(controlType) || KindOf(name) is not { } kind) return null;
        return new ImportantAction(kind, $"klikken op ‘{name!.Trim()}’" + In(where));
    }

    private static string In(string? where) => string.IsNullOrWhiteSpace(where) ? "" : $" in {where}";

    private static readonly HashSet<string> MailApps = ["outlook", "olk", "hxoutlook", "thunderbird", "mailbird", "em client", "mailclient"];

    private static readonly HashSet<string> ChatApps =
        ["whatsapp", "whatsapp.root", "ms-teams", "teams", "discord", "slack", "telegram", "signal", "messenger", "skype", "lync", "zoom", "element", "viber", "wechat"];

    private static readonly string[] ChatSites =
        ["whatsapp", "messenger", "microsoft teams", "slack", "discord", "telegram", "instagram", "google chat", "signal", "linkedin"];

    private static readonly HashSet<string> BrowserApps = ["chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc"];

    private static bool IsBrowser(string process) => BrowserApps.Contains(process.ToLowerInvariant());
    private static bool IsMailApp(string process) => MailApps.Contains(process.ToLowerInvariant());

    /// <summary>A chat where Enter in the message box sends the message: a chat program, or a chat site in a browser.</summary>
    public static bool IsChat(FocusInfo f)
    {
        var p = f.Process.ToLowerInvariant();
        if (ChatApps.Contains(p)) return true;
        if (!IsBrowser(p)) return false;
        var title = WindowManager.Normalize(f.Title);
        return ChatSites.Any(s => title.Contains(s, StringComparison.Ordinal));
    }

    private static bool IsTextInput(int controlType) => controlType is UiAutomation.Edit or UiAutomation.Document or UiAutomation.ComboBox;

    private static string Where(FocusInfo f)
    {
        var t = f.Title.Trim();
        if (t.Length == 0) return f.Process;
        return t.Length <= 60 ? t : t[..59] + "…";
    }

    /// <summary>Enter in the focused element.</summary>
    public static ImportantAction? ForEnter(FocusInfo f)
    {
        if (f.Process.Length == 0) return null;
        // A focused button: Enter presses it.
        if (IsPressable(f.ControlType) && KindOf(f.Name) is { } kind)
            return new ImportantAction(kind, $"Enter op ‘{f.Name.Trim()}’" + In(Where(f)));
        if (!IsTextInput(f.ControlType) && f.ControlType != 0) return null;
        if (IsChat(f))
            return new ImportantAction(ImportantKind.Send, "een bericht versturen met Enter" + In(Where(f)));
        var title = WindowManager.Normalize(f.Title);
        if (title is "opslaan als" or "save as" or "opslaan" or "save" or "bestand opslaan" or "save file" || title.StartsWith("opslaan als", StringComparison.Ordinal))
            return new ImportantAction(ImportantKind.Save, "opslaan met Enter" + In(Where(f)));
        return null;
    }

    private static bool Has(KeyCombo c, int vk) => c.Modifiers.Contains(vk);

    /// <summary>Cheap pre-check: only these combinations can be important, so most keys skip reading the focus.</summary>
    internal static bool CouldMatter(KeyCombo c)
    {
        bool ctrl = Has(c, KeyParser.VK_CONTROL), alt = Has(c, KeyParser.VK_MENU);
        return c.Key switch
        {
            KeyParser.VK_RETURN => true,
            KeyParser.VK_DELETE => !ctrl || !alt,
            0x53 /* S */ => ctrl || alt,
            0x44 /* D */ => ctrl,
            _ => false,
        };
    }

    /// <summary>A key combination in the focused element.</summary>
    public static ImportantAction? ForCombo(KeyCombo c, FocusInfo f)
    {
        bool ctrl = Has(c, KeyParser.VK_CONTROL), alt = Has(c, KeyParser.VK_MENU), shift = Has(c, KeyParser.VK_SHIFT);
        bool win = Has(c, KeyParser.VK_LWIN);
        if (win) return null;
        var p = f.Process.ToLowerInvariant();
        string where = In(f.Process.Length == 0 ? null : Where(f));
        switch (c.Key)
        {
            case KeyParser.VK_RETURN when !ctrl && !alt && !shift:
                return ForEnter(f);
            case KeyParser.VK_RETURN when ctrl && !alt && (IsMailApp(p) || IsBrowser(p) || IsChat(f)):
                // Ctrl+Enter sends in mail programs, webmail and chats (in Word it is a page break: not asked).
                return new ImportantAction(ImportantKind.Send, "versturen met Ctrl+Enter" + where);
            case 0x53 when ctrl && !alt:
                return new ImportantAction(ImportantKind.Save, (shift ? "opslaan als met Ctrl+Shift+S" : "opslaan met Ctrl+S") + where);
            case 0x53 when alt && !ctrl && !shift && IsMailApp(p):
                return new ImportantAction(ImportantKind.Send, "versturen met Alt+S" + where);
            case 0x44 when ctrl && !alt && !shift && IsMailApp(p):
                return new ImportantAction(ImportantKind.Delete, "verwijderen met Ctrl+D" + where);
            case KeyParser.VK_DELETE when !ctrl && !alt:
                // Delete removes the selected file, mail or item; in a text field it only removes a character.
                if (IsTextInput(f.ControlType)) return null;
                bool item = f.ControlType is UiAutomation.ListItem or UiAutomation.DataItem or UiAutomation.TreeItem;
                if (!item && p is not ("explorer" or "outlook" or "olk" or "hxoutlook" or "thunderbird")) return null;
                var what = f.Name.Trim().Length > 0 && item ? $"‘{f.Name.Trim()}’ verwijderen met {(shift ? "Shift+Delete (definitief)" : "Delete")}" : $"verwijderen met {(shift ? "Shift+Delete (definitief)" : "Delete")}";
                return new ImportantAction(ImportantKind.Delete, what + where);
            default:
                return null;
        }
    }

    // ================================================================== spoken answers (Gemini)

    private static readonly string[] YesWords =
        ["ja", "jawel", "jazeker", "jep", "yes", "yep", "ok", "oke", "okay", "okee", "prima", "akkoord", "bevestig", "bevestigen", "bevestigd", "toestaan", "goed", "zeker"];
    private static readonly string[] YesPhrases = ["doe maar", "doe het", "ga je gang", "ga maar", "is goed", "mag", "dat mag"];
    private static readonly string[] NoWords =
        ["nee", "neen", "no", "nope", "niet", "stop", "annuleer", "annuleren", "cancel", "weigeren", "weiger", "wacht", "niks", "nooit"];
    private static readonly string[] NoPhrases = ["laat maar", "liever niet", "toch niet", "niet doen"];

    /// <summary>
    /// The user's spoken answer to the popup: true for yes, false for no, null when it is neither (yet). Any no-word
    /// wins ("ja, nee wacht" is no), and only short answers count: a long sentence is talk, not an answer.
    /// </summary>
    public static bool? ParseSpoken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var n = WindowManager.Normalize(text);
        var words = Words(n);
        if (words.Count == 0 || words.Count > 6) return null;
        var joined = " " + string.Join(" ", words) + " ";
        if (words.Any(w => NoWords.Contains(w)) || NoPhrases.Any(p => joined.Contains(" " + p + " ", StringComparison.Ordinal))) return false;
        if (words.Any(w => YesWords.Contains(w)) || YesPhrases.Any(p => joined.Contains(" " + p + " ", StringComparison.Ordinal))) return true;
        return null;
    }
}

/// <summary>A tool call's time limit that can stand still while the user answers the popup.</summary>
internal sealed class ToolBudget(CancellationTokenSource timeout, TimeSpan limit, Action<bool> confirming)
{
    public void Pause()
    {
        confirming(true);
        try { timeout.CancelAfter(Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
    }

    public void Resume()
    {
        confirming(false);
        try { timeout.CancelAfter(limit); } catch (ObjectDisposedException) { }
    }
}
