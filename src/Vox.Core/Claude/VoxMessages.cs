namespace Vox.Core.Claude;

/// <summary>
/// What Vox itself tells Claude during a task (look once more at the screen, the user said yes in the popup). Claude
/// reads the whole text; the project chat shows one quiet line, because the user did not ask it.
/// </summary>
public static class VoxMessages
{
    public const string CheckPrefix = "[Controle door Vox, niet van de gebruiker] ";
    public const string NotePrefix = "[Vox, niet van de gebruiker] ";
    public const string ConfirmedPrefix = NotePrefix + "De gebruiker heeft in de bevestigingspopup ja gezegd; uitgevoerd: ";
    /// <summary>The user changed the plan while Claude works; the first line says what.</summary>
    public const string PlanPrefix = NotePrefix + "De gebruiker heeft het plan aangepast: ";
    public const string ResultMark = " Resultaat: ";

    public const string CheckLine = "Scherm nog een keer gecontroleerd";
    public const string CheckedLine = CheckLine + ": alles in orde";

    private static readonly HashSet<string> Agreeing = new(StringComparer.OrdinalIgnoreCase)
    {
        "klopt", "ja", "ok", "oke", "oké", "gelukt", "gedaan", "klaar", "alles", "het", "dat", "is", "goed", "in", "orde", "prima", "correct",
        "bevestigd", "gecontroleerd", "done", "yes", "confirmed", "all", "good", "✓", "✅",
    };

    public static bool IsCheck(string text) => text.StartsWith(CheckPrefix.TrimEnd(), StringComparison.Ordinal);

    public static bool IsOurs(string text) => IsCheck(text) || text.StartsWith(NotePrefix.TrimEnd(), StringComparison.Ordinal);

    /// <summary>The line the chat shows for a message of Vox.</summary>
    public static string Line(string text)
    {
        if (IsCheck(text)) return CheckLine;
        if (text.StartsWith(PlanPrefix, StringComparison.Ordinal)) return "Je hebt het plan aangepast: " + text[PlanPrefix.Length..].Split('\n')[0].Trim();
        if (!text.StartsWith(ConfirmedPrefix, StringComparison.Ordinal)) return text[NotePrefix.TrimEnd().Length..].Trim();
        var done = text[ConfirmedPrefix.Length..];
        int end = done.IndexOf(ResultMark, StringComparison.Ordinal);
        return "Bevestigd en uitgevoerd: " + (end < 0 ? done : done[..end]).TrimEnd('.');
    }

    /// <summary>
    /// The answer to a check only says that all is well ("Klopt."). Anything with another word in it is shown in full:
    /// it may say what went wrong.
    /// </summary>
    public static bool Agrees(string answer)
    {
        var words = answer.Split((char[])[' ', '\n', '\r', '\t', '.', ',', '!', '*'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length is > 0 and <= 5 && words.All(Agreeing.Contains);
    }
}
