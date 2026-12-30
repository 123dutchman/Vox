namespace Vox.Shared;

/// <summary>The kinds of steps Vox lets the user confirm first: they reach other people, keep or destroy work, or cost money.</summary>
public enum ImportantKind { Send, Save, Delete, Buy, Other, Command, OutsideProject, TakeOver, Interrupt }

/// <summary>A step that waits for the user's yes: what kind it is and, in words, what Vox is about to do.</summary>
public sealed record ImportantAction(ImportantKind Kind, string What)
{
    public string Title => Kind switch
    {
        ImportantKind.Send => "Versturen?",
        ImportantKind.Save => "Opslaan?",
        ImportantKind.Delete => "Verwijderen?",
        ImportantKind.Buy => "Kopen of betalen?",
        ImportantKind.Command => "Opdracht uitvoeren?",
        ImportantKind.OutsideProject => "Buiten het project?",
        ImportantKind.TakeOver => "Mag Vox de computer besturen?",
        ImportantKind.Interrupt => "Weet je zeker dat je wilt onderbreken?",
        _ => "Deze stap toestaan?",
    };

    /// <summary>
    /// Enter and Esc answer the popup, wherever the user is typing. Not when Vox asks to take over the computer: the
    /// user is then busy with something else, and an Enter meant for that must not hand over the mouse. The same when
    /// the user just grabbed the mouse from Vox.
    /// </summary>
    public bool KeysAnswer => Kind is not (ImportantKind.TakeOver or ImportantKind.Interrupt);

    public string YesText => Kind switch { ImportantKind.TakeOver => "Ga je gang", ImportantKind.Interrupt => "Ja, onderbreek", _ => "Bevestigen" };
    public string NoText => Kind switch { ImportantKind.TakeOver => "Nu niet", ImportantKind.Interrupt => "Nee, ga verder", _ => "Annuleren" };

    /// <summary>The line under the title.</summary>
    public string Sentence => Kind == ImportantKind.Interrupt ? What : "Vox wil: " + What + ".";

    /// <summary>No answer in time counts as this. Vox only does something, or goes on, when the user says so.</summary>
    public bool IfNoAnswer => Kind == ImportantKind.Interrupt;

    /// <summary>What happens then, in words: "Geen antwoord binnen 1:30, …".</summary>
    public string NoAnswerText => Kind == ImportantKind.Interrupt ? "dan stopt Vox" : "dan gebeurt het niet";
}

/// <summary>
/// The rules behind the confirmation popup that do not depend on the platform: which names and texts mean sending,
/// saving, deleting or buying, and how a spoken "ja"/"nee" is read. Windows (ConfirmGate) and Android apply them to
/// what they know about the screen: a button name, a key or the focused element.
/// </summary>
public static class ConfirmRules
{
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

    /// <summary>What a name means if it is on a button: null for anything that is not important.</summary>
    public static ImportantKind? KindOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (TextNorm.Normalize(name).Length > 50) return null; // a sentence, a mail subject or an article title, not a command
        return KindIn(name);
    }

    /// <summary>The first important word in any text (e.g. a background task's question), whatever its length.</summary>
    public static ImportantKind? KindIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var n = TextNorm.Normalize(text);
        foreach (var phrase in BuyPhrases)
            if (n.Contains(phrase, StringComparison.Ordinal)) return ImportantKind.Buy;
        var words = TextNorm.Words(n);
        if (words.Count == 0) return null;
        foreach (var (kind, exact, stems) in Vocabulary)
            foreach (var w in words)
                if (exact.Contains(w) || stems.Any(s => w.StartsWith(s, StringComparison.Ordinal)))
                    return kind;
        return null;
    }

    // ================================================================== spoken answers (Gemini)

    private static readonly string[] YesWords =
        ["ja", "jawel", "jazeker", "jep", "yes", "yep", "ok", "oke", "okay", "okee", "prima", "akkoord", "bevestig", "bevestigen", "bevestigd", "toestaan", "goed", "zeker"];
    private static readonly string[] YesPhrases = ["doe maar", "doe het", "ga je gang", "ga maar", "is goed", "mag", "dat mag"];
    private static readonly string[] NoWords =
        ["nee", "neen", "no", "nope", "niet", "stop", "annuleer", "annuleren", "cancel", "weigeren", "weiger", "wacht", "niks", "nooit"];
    private static readonly string[] NoPhrases = ["laat maar", "liever niet", "toch niet", "niet doen"];

    private static readonly string[] GoOnWords = ["verder", "door", "doorgaan"];

    /// <summary>The spoken answer to "wil je onderbreken?": here "stop" means yes, and "ga maar verder" no.</summary>
    public static bool? ParseSpokenInterrupt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var words = TextNorm.Words(TextNorm.Normalize(text));
        if (words.Count == 0 || words.Count > 6) return null;
        bool not = words.Contains("niet");
        if (words.Any(w => w is "stop" or "stoppen" or "onderbreek" or "onderbreken" or "annuleer" or "annuleren" or "wacht")) return !not;
        if (words.Any(w => GoOnWords.Contains(w))) return not;
        return ParseSpoken(text);
    }

    /// <summary>
    /// The user's spoken answer to the popup: true for yes, false for no, null when it is neither (yet). Any no-word
    /// wins ("ja, nee wacht" is no), and only short answers count: a long sentence is talk, not an answer.
    /// </summary>
    public static bool? ParseSpoken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var n = TextNorm.Normalize(text);
        var words = TextNorm.Words(n);
        if (words.Count == 0 || words.Count > 6) return null;
        var joined = " " + string.Join(" ", words) + " ";
        if (words.Any(w => NoWords.Contains(w)) || NoPhrases.Any(p => joined.Contains(" " + p + " ", StringComparison.Ordinal))) return false;
        if (words.Any(w => YesWords.Contains(w)) || YesPhrases.Any(p => joined.Contains(" " + p + " ", StringComparison.Ordinal))) return true;
        return null;
    }
}
