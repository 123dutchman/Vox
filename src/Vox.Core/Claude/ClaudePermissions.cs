using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

/// <summary>What Vox answers to a question of the Claude CLI in the projectmodus.</summary>
public abstract record PermissionDecision
{
    public sealed record Allow : PermissionDecision;
    /// <summary>Refused without asking; the message goes to Claude.</summary>
    public sealed record Deny(string Message) : PermissionDecision;
    /// <summary>Only with the user's yes in the confirmation popup.</summary>
    public sealed record Ask(ImportantAction Action) : PermissionDecision;
}

/// <summary>
/// The rules for what the Claude CLI asks in the projectmodus (PLAN-PROJECT.md §5 and §10). The CLI decides most things
/// itself: reading, read-only commands, edits inside the folder and the safe commands go without a question. What it
/// does send (any other command, anything outside the folder, the always-ask rules) is decided here from what Vox
/// knows for sure: the tool, the command or path, and the CLI's reason. Claude cannot talk its way past it.
/// </summary>
public static class ClaudePermissions
{
    private static readonly string[] PathTools = ["Read", "Edit", "Write", "Glob", "Grep", "NotebookEdit"];
    private static readonly string[] WriteTools = ["Edit", "Write", "NotebookEdit"];

    public const string Refused = "De gebruiker weigerde dit in Vox. Probeer het niet langs een andere weg; zeg kort wat je wilde doen en vraag wat de gebruiker wil.";
    public const string NoAnswer = "De gebruiker gaf in Vox geen antwoord op de vraag; niet uitgevoerd. Probeer het niet langs een andere weg; vraag de gebruiker of het mag.";
    public const string CannotAsk = "Vox kan de gebruiker nu niet om toestemming vragen; niet uitgevoerd.";

    /// <param name="folder">The project folder (full path).</param>
    /// <param name="tool">tool_name of the can_use_tool request.</param>
    /// <param name="input">The tool's input.</param>
    /// <param name="reasonType">decision_reason_type of the request (e.g. "workingDir").</param>
    public static PermissionDecision Decide(string folder, string tool, JsonObject? input, string? reasonType = null)
    {
        var project = ClaudeProject.Name(folder);
        if (tool == "Bash")
        {
            var command = Shorten(((string?)input?["command"] ?? "").Trim(), 400);
            if (command.Length == 0) return new PermissionDecision.Deny("Lege opdracht.");
            if (ClaudeProject.IsVoxItself(folder) && VoxRefusal(command) is { } refusal) return new PermissionDecision.Deny(refusal);
            return new PermissionDecision.Ask(new ImportantAction(KindOfCommand(command), $"Claude wil in {project} uitvoeren: {command}"));
        }
        if (PathTools.Contains(tool))
        {
            var path = (string?)input?["file_path"] ?? (string?)input?["notebook_path"] ?? (string?)input?["path"] ?? "";
            bool writes = WriteTools.Contains(tool);
            string? full = null;
            try { if (path.Length > 0) full = Path.GetFullPath(path, folder); } catch { }
            bool inside = full is not null && IsInside(full, folder);
            if (writes && full is not null && InGitFolder(full))
                return new PermissionDecision.Deny("Bestanden in de map .git past Claude niet rechtstreeks aan. Gebruik daarvoor git-opdrachten.");
            if (writes && full is not null && ClaudeProject.IsVoxItself(folder) && IsInside(full, Path.Combine(folder, "publish")))
                return new PermissionDecision.Deny(VoxPublish);
            if (!inside || reasonType == "workingDir")
            {
                var verb = writes ? "wijzigen" : tool == "Read" ? "lezen" : "doorzoeken";
                return new PermissionDecision.Ask(new ImportantAction(ImportantKind.OutsideProject,
                    $"Claude wil buiten {project} {verb}: {Shorten(full ?? path, 300)}"));
            }
            if (writes && IsClaudeSettings(full!, folder))
                return new PermissionDecision.Ask(new ImportantAction(ImportantKind.Save,
                    $"Claude wil de Claude-instellingen van {project} wijzigen: {Path.GetRelativePath(folder, full!)}"));
            return new PermissionDecision.Ask(new ImportantAction(writes ? ImportantKind.Save : ImportantKind.Other,
                $"Claude wil {(writes ? "wijzigen" : "lezen")}: {Path.GetRelativePath(folder, full!)}"));
        }
        if (tool == "WebFetch")
            return new PermissionDecision.Ask(new ImportantAction(ImportantKind.Other, $"Claude wil een webpagina ophalen: {Shorten((string?)input?["url"] ?? "", 300)}"));
        return new PermissionDecision.Ask(new ImportantAction(ImportantKind.Other, $"Claude wil {tool} gebruiken in {project}."));
    }

    private const string VoxPublish = "Niet toegestaan: dit is Vox zelf en de gebruiker draait Vox uit de map publish. Bouw alleen naar bin (dotnet build); publiceren en de map publish laat je aan de gebruiker.";
    private const string VoxStop = "Niet toegestaan: de draaiende Vox stop of vervang je nooit; daar praat de gebruiker via met jou. Start zo nodig een test-Vox uit bin.";

    /// <summary>Working on Vox itself: commands that would replace or stop the Vox the user is talking through.</summary>
    internal static string? VoxRefusal(string command)
    {
        var c = command.ToLowerInvariant();
        if (c.Contains("publish")) return VoxPublish;
        bool stops = c.Contains("taskkill") || c.Contains("stop-process") || c.Contains("kill ") || c.Contains("pkill") || c.Contains("wmic");
        return stops && c.Contains("vox") ? VoxStop : null;
    }

    /// <summary>The kind of popup for a command: deleting, sending to others (git push), or running something.</summary>
    internal static ImportantKind KindOfCommand(string command)
    {
        var parts = command.Split(["&&", "||", ";", "|", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kinds = parts.Select(p =>
        {
            var words = p.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var first = words.Length > 0 ? Path.GetFileNameWithoutExtension(words[0]).ToLowerInvariant() : "";
            if (first == "git") words = GitWords(words);
            var second = words.Length > 1 ? words[1].ToLowerInvariant() : "";
            var third = words.Length > 2 ? words[2].ToLowerInvariant() : "";
            if (first is "rm" or "rmdir" or "rd" or "del" or "erase" or "shred" or "unlink" or "remove-item") return ImportantKind.Delete;
            if (first == "git" && second is "clean" or "reset" or "checkout" or "restore" or "rebase" or "stash") return ImportantKind.Delete;
            if (first == "git" && second == "branch" && words.Skip(2).Any(w => w is "-D" or "-d" or "--delete")) return ImportantKind.Delete;
            if (first == "find" && words.Contains("-delete")) return ImportantKind.Delete;
            if (first == "git" && second == "push") return ImportantKind.Send;
            if (first == "gh" && (second is "release" or "repo" || second is "pr" or "issue" && third is "create" or "merge" or "comment" or "review" or "close")) return ImportantKind.Send;
            if (first is "npm" or "pnpm" or "yarn" && (second == "publish" || third == "publish")) return ImportantKind.Send;
            if (first is "scp" or "sftp" || first == "docker" && second == "push" || first == "dotnet" && second == "nuget" && third == "push") return ImportantKind.Send;
            return ImportantKind.Command;
        }).ToList();
        return kinds.Contains(ImportantKind.Delete) ? ImportantKind.Delete : kinds.Contains(ImportantKind.Send) ? ImportantKind.Send : ImportantKind.Command;
    }

    /// <summary>A git command without the options before its verb: "git -C map push" is a push.</summary>
    private static string[] GitWords(string[] words)
    {
        int i = 1;
        while (i < words.Length && words[i].StartsWith('-')) i += words[i] is "-C" or "-c" or "--git-dir" or "--work-tree" ? 2 : 1;
        return ["git", .. words.Skip(i)];
    }

    internal static bool IsInside(string full, string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(ClaudeProject.LongPath(Path.GetFullPath(folder))) + Path.DirectorySeparatorChar;
        full = ClaudeProject.LongPath(full);
        return (Path.TrimEndingDirectorySeparator(full) + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool InGitFolder(string full) =>
        full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s.Equals(".git", StringComparison.OrdinalIgnoreCase));

    private static bool IsClaudeSettings(string full, string folder)
    {
        var rel = Path.GetRelativePath(folder, full).Replace('\\', '/');
        return rel.StartsWith(".claude/", StringComparison.OrdinalIgnoreCase) && rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || rel.Equals(".mcp.json", StringComparison.OrdinalIgnoreCase);
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>The control_response for a can_use_tool request.</summary>
    internal static JsonObject Response(bool allow, JsonObject? input, string? message = null) => allow
        ? new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input?.DeepClone() ?? new JsonObject() }
        : new JsonObject { ["behavior"] = "deny", ["message"] = message ?? Refused };
}
