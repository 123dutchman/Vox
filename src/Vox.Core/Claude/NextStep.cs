using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vox.Core.Claude;

/// <summary>
/// The question Claude ends a task with ("Zal ik de fout oplossen?"), with short answers the user can click. In the
/// projectmodus Claude writes it as a ```vox-next block at the end of its answer; the Claude Code app has a tool for the
/// same thing (wrap_up), which this reads too.
/// </summary>
/// <param name="Recap">What is true now, in one or two sentences (may be empty).</param>
/// <param name="Choices">Answers for the buttons, the recommended one first; empty: the user types the answer.</param>
public sealed record NextStep(string Recap, string Question, IReadOnlyList<string> Choices)
{
    internal const int MaxChoices = 4;

    // The block, also when the answer was cut off before the closing fence.
    private static readonly Regex Block = new(@"\n?[ \t]*```[ \t]*vox-next[^\n]*\n(?<json>.*?)(?:\n[ \t]*```[ \t]*(?=\n|$)|\z)", RegexOptions.Singleline);

    /// <summary>The answer without the block, and the question in it (null: none, or unreadable).</summary>
    public static (string Text, NextStep? Next) Split(string text)
    {
        if (!text.Contains("vox-next", StringComparison.Ordinal)) return (text, null);
        NextStep? next = null;
        var rest = Block.Replace(text, m =>
        {
            try { next = From(JsonNode.Parse(m.Groups["json"].Value) as JsonObject, "question", "choices") ?? next; }
            catch (Exception ex) { VoxLog.Write("Vervolgvraag van Claude onleesbaar: " + ex.Message); }
            return "";
        });
        return (rest.Trim(), next);
    }

    /// <summary>The same from the Claude Code app: the input of its wrap_up tool.</summary>
    public static NextStep? FromWrapUp(JsonObject? input) => From(input, "ask", "actions");

    private static NextStep? From(JsonObject? o, string question, string choices)
    {
        static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        // Without a question there is nothing to answer: no box.
        if (o is null || S(o[question]) is not { Length: > 0 } ask) return null;
        var list = o[choices];
        if (list is JsonValue && S(list) is { Length: > 0 } raw) { try { list = JsonNode.Parse(raw); } catch { list = null; } }
        var labels = (list as JsonArray ?? []).Select(n => n is JsonObject a ? ActionLabel(S(a["action"])) ?? S(a["label"]) : S(n))
            .Where(l => l.Length is > 0 and <= 80).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxChoices).ToList();
        return new NextStep(S(o["recap"]), ask, labels);
    }

    /// <summary>The Claude Code app has buttons that do something in that app; here they are a request to Claude.</summary>
    private static string? ActionLabel(string action) => action switch
    {
        "commit" => "Maak een commit",
        "create_pr" => "Maak een pull request",
        "merge" => "Voeg de pull request samen",
        "fix_ci" => "Los de CI-fouten op",
        "address_comments" => "Verwerk de opmerkingen",
        "resolve_conflicts" => "Los de conflicten op",
        "verify" => "Controleer het in de app",
        _ => null, // archive, new_session: only make sense there
    };

    /// <summary>The question as one line of text, for the overlay and the voice.</summary>
    public string AsText() => Question;
}
