using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

/// <summary>
/// "Projectmodus": Claude works as Claude Code in a folder the user chose, with its own file and terminal tools next to
/// Vox's functions. This is what the CLI needs to know about that folder.
/// </summary>
/// <param name="Folder">Full path of the project folder.</param>
/// <param name="Effort">Effort of the CLI (low, medium, high, xhigh).</param>
/// <param name="AllowSafeCommands">Build, test and run commands go without asking (see <see cref="ClaudeProject.SafeCommandRules"/>).</param>
/// <param name="ResumeId">The conversation to continue; null starts a new one.</param>
public sealed record ClaudeProjectOptions(string Folder, string Effort, bool AllowSafeCommands, string? ResumeId = null);

/// <summary>A project folder: checks, and the conversations Vox keeps per folder and Claude account.</summary>
public static class ClaudeProject
{
    public const string DefaultEffort = "medium";
    public static readonly string[] Efforts = ["low", "medium", "high", "xhigh"];
    private const int MaxRecent = 8;

    /// <summary>
    /// Commands for building, testing and running that Claude may use without asking, as rules for the CLI's
    /// --allowedTools. The CLI splits chained commands itself and asks for anything with a variable, so a rule only
    /// covers the command it names. Read-only commands (git status, ls...) the CLI already allows by itself.
    /// </summary>
    public static readonly string[] SafeCommandRules =
    [
        "Bash(dotnet build)", "Bash(dotnet build *)",
        "Bash(dotnet test)", "Bash(dotnet test *)",
        "Bash(dotnet run)", "Bash(dotnet run *)",
        "Bash(dotnet restore)", "Bash(dotnet restore *)",
        "Bash(npm test)", "Bash(npm test *)",
        "Bash(npm run *)",
    ];

    /// <summary>
    /// Commands the CLI must always ask about. With acceptEdits it would otherwise run file commands inside the folder
    /// without asking, rm -rf included (measured, PLAN-PROJECT.md §10). "Ask" rules win over that mode and over allow
    /// rules; as long as Vox does not answer questions (--permission-prompts none), asking means refused.
    /// </summary>
    public static readonly string[] AlwaysAskRules =
    [
        "Bash(rm *)", "Bash(rmdir *)", "Bash(shred *)", "Bash(unlink *)",
        "Bash(git push)", "Bash(git push *)", "Bash(git reset *)", "Bash(git clean *)",
        "Bash(git checkout *)", "Bash(git restore *)", "Bash(git rebase *)", "Bash(git branch -D *)", "Bash(git stash drop *)",
    ];

    /// <summary>The --settings for the CLI in a project: only the always-ask rules.</summary>
    internal static string SettingsJson() => new JsonObject
    {
        ["permissions"] = new JsonObject { ["ask"] = new JsonArray(AlwaysAskRules.Select(r => (JsonNode)r).ToArray()) },
    }.ToJsonString();

    /// <summary>Display name: the folder's own name.</summary>
    public static string Name(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    /// <summary>Why a folder cannot be a project (null when it can): it must exist and be narrower than a drive or the user folder.</summary>
    public static string? Problem(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim())); }
        catch { return "Dit is geen geldig pad."; }
        if (!Directory.Exists(full)) return "Deze map bestaat niet.";
        if (Path.GetPathRoot(full) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase))
            return "Kies een projectmap, niet een hele schijf.";
        foreach (var broad in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles })
            if (Environment.GetFolderPath(broad) is { Length: > 0 } b && string.Equals(Path.TrimEndingDirectorySeparator(b), full, StringComparison.OrdinalIgnoreCase))
                return "Kies een projectmap, niet een algemene map zoals je gebruikersmap of Documenten.";
        return null;
    }

    public static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));

    public static bool IsGitRepo(string folder) =>
        Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git"));

    public static bool HasClaudeMd(string folder) =>
        File.Exists(Path.Combine(folder, "CLAUDE.md")) || File.Exists(Path.Combine(folder, ".claude", "CLAUDE.md"));

    /// <summary>The folder holds Vox's own source code: then the running Vox must stay out of reach.</summary>
    public static bool IsVoxItself(string folder) =>
        File.Exists(Path.Combine(folder, "Vox.slnx")) && Directory.Exists(Path.Combine(folder, "src", "Vox.Core"));

    /// <summary>The extra instructions for Claude in a project, after Vox's own.</summary>
    public static string Guide(string folder)
    {
        var guide = $"""
            ## Werken in een project
            - Je werkt in de projectmap {folder} (de gebruiker koos die in Vox). Je hebt je eigen tools om bestanden te lezen en te wijzigen en om opdrachten uit te voeren; je bent hier ook een programmeur, niet alleen een spraakassistent.
            - Lees eerst CLAUDE.md als die er is, en houd je aan wat daar staat.
            - Je Bash-tool is Git Bash op Windows: POSIX-syntax, paden met /.
            - Bouwen, testen en starten mag je zonder te vragen als de gebruiker dat heeft toegestaan. Wordt een opdracht of bestandswijziging geweigerd, probeer het dan niet langs een andere weg: zeg kort wat je wilde doen en waarom, zodat de gebruiker kan beslissen.
            - Testen met het scherm: bouw de app, start hem op de achtergrond, wacht tot het venster er is (list_windows), bedien het met de functies van Vox en controleer het resultaat met het schermbeeld. Sluit de app daarna weer.
            - Bedien alleen vensters van de app die je zelf startte, niet de andere programma's van de gebruiker.
            - Antwoord aan het eind kort, in spreektaal: wat je veranderde en of de test slaagde. Geen codeblokken in het slotantwoord; het kan worden voorgelezen.
            """;
        if (IsVoxItself(folder))
            guide += """

                - Dit is de broncode van Vox zelf, terwijl Vox draait. Bouw alleen naar bin; nooit naar publish of release. Stop of vervang de draaiende Vox nooit. Start een test-Vox alleen als de gebruiker dat vraagt.
                """;
        return guide;
    }

    // ------------------------------------------------------------------ storage: recent folders and conversations

    /// <summary>For tests: another file than %APPDATA%\Vox\projects.json.</summary>
    internal static string? StorePathOverride { get; set; }
    private static string StorePath => StorePathOverride ?? Path.Combine(VoxPaths.AppDataDir, "projects.json");
    private static readonly object Sync = new();

    /// <summary>Recently used project folders that still exist, most recent first.</summary>
    public static IReadOnlyList<string> Recent()
    {
        lock (Sync)
            return (Load()["recent"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(Directory.Exists).ToList();
    }

    /// <summary>Puts a folder at the top of the recent list.</summary>
    public static void Touch(string folder)
    {
        folder = Normalize(folder);
        lock (Sync)
        {
            var store = Load();
            var list = (store["recent"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>()
                .Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)).Prepend(folder).Take(MaxRecent);
            store["recent"] = new JsonArray(list.Select(f => (JsonNode)f).ToArray());
            Save(store);
        }
    }

    /// <summary>The conversation to continue in this folder with this Claude account, if Claude still has it.</summary>
    public static string? Conversation(string folder, string? account)
    {
        string? id;
        lock (Sync) id = (string?)(Load()["sessions"] as JsonObject)?[Key(folder, account)];
        if (id is null) return null;
        if (ConversationExists(id, account)) return id;
        ForgetConversation(folder, account);
        return null;
    }

    public static void SaveConversation(string folder, string? account, string id)
    {
        lock (Sync)
        {
            var store = Load();
            var sessions = store["sessions"] as JsonObject ?? new JsonObject();
            sessions[Key(folder, account)] = id;
            store["sessions"] = sessions;
            Save(store);
        }
    }

    /// <summary>"Nieuw gesprek": the next start in this folder begins a fresh conversation.</summary>
    public static void ForgetConversation(string folder, string? account)
    {
        lock (Sync)
        {
            var store = Load();
            if (store["sessions"] is JsonObject sessions && sessions.Remove(Key(folder, account))) Save(store);
        }
    }

    internal static string Key(string folder, string? account) => (account ?? "") + "|" + Normalize(folder).ToLowerInvariant();

    /// <summary>
    /// Whether the CLI still has a conversation: its transcript, &lt;config&gt;\projects\&lt;folder&gt;\&lt;id&gt;.jsonl. Without it,
    /// --resume would stop the CLI with an error; a missing one starts fresh instead.
    /// </summary>
    internal static bool ConversationExists(string id, string? account, string? configDir = null)
    {
        if (!Guid.TryParse(id, out _)) return false;
        // The CLI runs shielded (no CLAUDE_* of Vox's own environment): an account's folder, or the default ~/.claude.
        configDir ??= ClaudeAccounts.ConfigDir(account) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var projects = Path.Combine(configDir, "projects");
        try { return Directory.Exists(projects) && Directory.EnumerateDirectories(projects).Any(d => File.Exists(Path.Combine(d, id + ".jsonl"))); }
        catch { return false; }
    }

    private static JsonObject Load()
    {
        try { return File.Exists(StorePath) ? JsonNode.Parse(File.ReadAllText(StorePath)) as JsonObject ?? new() : new(); }
        catch (Exception ex) { VoxLog.Write("projects.json kon niet worden gelezen: " + ex.Message); return new(); }
    }

    private static void Save(JsonObject store)
    {
        try { File.WriteAllText(StorePath, store.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { VoxLog.Write("projects.json kon niet worden opgeslagen: " + ex.Message); }
    }
}
