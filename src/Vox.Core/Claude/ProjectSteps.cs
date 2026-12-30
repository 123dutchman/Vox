namespace Vox.Core.Claude;

/// <summary>
/// The steps between two answers as one line, like Claude Code shows them once Claude has answered
/// ("2 opdrachten en 3 acties uitgevoerd"). The chat window folds the steps under that line.
/// </summary>
public static class ProjectSteps
{
    private const string Vox = "mcp__" + VoxMcpServer.Name + "__";

    /// <summary>Part of the work between two answers: a step, a thought, or a note about a step (a permission question).</summary>
    public static bool IsStep(ProjectEntry e) => e.Kind is ProjectEntryKind.Tool or ProjectEntryKind.Thinking || e.AboutStep;

    /// <summary>Whether there is something to fold: thoughts alone are one line each already.</summary>
    public static bool CanFold(IEnumerable<ProjectEntry> steps) => steps.Any(e => e.Kind == ProjectEntryKind.Tool);

    public static int Failed(IEnumerable<ProjectEntry> steps) => steps.Count(e => e.Kind == ProjectEntryKind.Tool && e.Ok == false);

    /// <summary>Moves a split point back so that it never lies in the middle of a series of steps.</summary>
    public static int SplitBefore(IReadOnlyList<ProjectEntry> entries, int at)
    {
        while (at > 0 && at < entries.Count && IsStep(entries[at]) && IsStep(entries[at - 1])) at--;
        return at;
    }

    public static string Summary(IReadOnlyCollection<ProjectEntry> steps)
    {
        bool plan = false;
        int commands = 0, actions = 0, searches = 0, pages = 0, other = 0;
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tools = steps.Where(e => e.Kind == ProjectEntryKind.Tool).ToList();
        foreach (var e in tools)
            switch (e.Tool)
            {
                case "Bash" or "PowerShell": commands++; break;
                case "Read": read.Add(e.FilePath ?? e.Id); break;
                // Only what really changed; a failed edit shows in the number of failed steps.
                case "Edit" or "Write" or "NotebookEdit": if (e.Ok == true) changed.Add(e.FilePath ?? e.Id); break;
                case "Grep" or "Glob" or "WebSearch": searches++; break;
                case "WebFetch": pages++; break;
                case { } t when t.StartsWith(Vox, StringComparison.Ordinal):
                    // Ticking off the plan is no work by itself.
                    if (Tools.PlanTools.IsPlanTool(t[Vox.Length..])) plan = true; else actions++;
                    break;
                default: other++; break;
            }

        var parts = new List<string>();
        string[] done = [.. Some(commands, "opdracht", "opdrachten"), .. Some(actions, "actie", "acties")];
        if (done.Length > 0) parts.Add(string.Join(" en ", done) + " uitgevoerd");
        parts.AddRange(Some(changed.Count, "bestand gewijzigd", "bestanden gewijzigd"));
        parts.AddRange(Some(read.Count, "bestand gelezen", "bestanden gelezen"));
        parts.AddRange(Some(pages, "webpagina gelezen", "webpagina's gelezen"));
        parts.AddRange(Some(searches, "keer gezocht", "keer gezocht"));
        if (plan) parts.Add("plan bijgewerkt");
        if (parts.Count == 0) parts.AddRange(Some(tools.Count, "stap", "stappen"));
        else parts.AddRange(Some(other, "andere stap", "andere stappen"));
        var line = string.Join(", ", parts);
        return line.Length == 0 ? line : char.ToUpperInvariant(line[0]) + line[1..];

        static IEnumerable<string> Some(int n, string one, string more) => n == 0 ? [] : [$"{n} {(n == 1 ? one : more)}"];
    }
}
