using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.Tests;

/// <summary>Projectmodus: Claude Code in a folder the user chose (PLAN-PROJECT.md, fases 1 en 2).</summary>
[Collection("ClaudeProjectStore")]
public sealed class ClaudeProjectTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vox-project-tests-" + Guid.NewGuid().ToString("N"));

    public ClaudeProjectTests()
    {
        Directory.CreateDirectory(_dir);
        ClaudeProject.StorePathOverride = Path.Combine(_dir, "projects.json");
    }

    public void Dispose()
    {
        ClaudeProject.StorePathOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string NewFolder(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string After(List<string> args, string flag) => args[args.IndexOf(flag) + 1];

    [Fact]
    public void In_a_project_the_cli_gets_its_own_tools_but_none_of_the_users_settings()
    {
        var args = ClaudeCli.Arguments("claude-opus-5-5", "p.txt", "m.json", webSearch: false, "low",
            new ClaudeProjectOptions(@"D:\proj", "medium", AllowSafeCommands: false));

        Assert.Equal("Read,Edit,Write,Glob,Grep,Bash", After(args, "--tools"));
        Assert.Equal("medium", After(args, "--effort"));   // the project's effort, not the spoken one
        Assert.Equal("acceptEdits", After(args, "--permission-mode"));
        Assert.Equal("none", After(args, "--permission-prompts")); // what would need a question is refused
        Assert.Equal("project", After(args, "--setting-sources"));  // CLAUDE.md and the project's settings, not ~/.claude
        Assert.Contains("--strict-mcp-config", args);                // only Vox's MCP server, not the project's .mcp.json
        Assert.Equal("m.json", After(args, "--mcp-config"));
        Assert.Contains("--disable-slash-commands", args);
        // Claude Code's own prompt stays; Vox's instructions come after it, also when a conversation continues.
        Assert.Equal("p.txt", After(args, "--append-system-prompt-file"));
        Assert.DoesNotContain("--system-prompt-file", args);
        Assert.Equal("off", After(args, "--system-prompt-snapshot"));
        // The conversation is kept, and a new one starts without --resume.
        Assert.DoesNotContain("--no-session-persistence", args);
        Assert.DoesNotContain("--resume", args);
        // Only Vox's functions are allowed up front; no command rules without the setting.
        Assert.Equal("mcp__vox", After(args, "--allowedTools"));
        Assert.DoesNotContain(args, a => a.StartsWith("Bash(", StringComparison.Ordinal));
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
        Assert.DoesNotContain("bypassPermissions", args);

        // acceptEdits would run rm -rf inside the folder without asking: deleting and destructive git always ask.
        var ask = JsonNode.Parse(After(args, "--settings"))!["permissions"]!["ask"]!.AsArray().Select(n => (string?)n).ToList();
        Assert.Contains("Bash(rm *)", ask);
        Assert.Contains("Bash(git push *)", ask);
        Assert.Contains("Bash(git reset *)", ask);
        Assert.DoesNotContain(ask, rule => ClaudeProject.SafeCommandRules.Contains(rule));
    }

    [Fact]
    public void Safe_commands_web_search_and_a_kept_conversation_are_passed_on()
    {
        var id = Guid.NewGuid().ToString();
        var args = ClaudeCli.Arguments("claude-opus-5-5", "p.txt", "m.json", webSearch: true, "low",
            new ClaudeProjectOptions(@"D:\proj", "high", AllowSafeCommands: true, ResumeId: id));

        Assert.Equal("Read,Edit,Write,Glob,Grep,Bash,WebSearch", After(args, "--tools"));
        Assert.Equal(id, After(args, "--resume"));
        // --allowedTools takes the rules as separate arguments, up to the next flag.
        int from = args.IndexOf("--allowedTools") + 1;
        var allowed = args.Skip(from).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "mcp__vox", "WebSearch" }.Concat(ClaudeProject.SafeCommandRules), allowed);
        Assert.Contains("Bash(dotnet build *)", allowed);
        Assert.DoesNotContain(allowed, a => a.Contains("git push") || a.Contains("rm ") || a == "Bash");
    }

    [Fact]
    public void Without_a_project_the_cli_stays_shielded()
    {
        var args = ClaudeCli.Arguments("claude-opus-5-5", "p.txt", "m.json", webSearch: false, "low", project: null);
        Assert.Equal("", After(args, "--tools"));
        Assert.Equal("dontAsk", After(args, "--permission-mode"));
        Assert.Equal("p.txt", After(args, "--system-prompt-file"));
        Assert.Contains("--no-session-persistence", args);
    }

    [Fact]
    public void Only_a_real_narrow_folder_can_be_a_project()
    {
        Assert.Null(ClaudeProject.Problem(NewFolder("app")));
        Assert.Null(ClaudeProject.Problem(""));
        Assert.NotNull(ClaudeProject.Problem(Path.Combine(_dir, "bestaat-niet")));
        Assert.NotNull(ClaudeProject.Problem(Path.GetPathRoot(_dir)!));
        Assert.NotNull(ClaudeProject.Problem(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.NotNull(ClaudeProject.Problem(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)));
        Assert.NotNull(ClaudeProject.Problem("C:\\a\0b"));
    }

    [Fact]
    public void The_folder_is_checked_for_git_claude_md_and_vox_itself()
    {
        var app = NewFolder("app");
        Assert.False(ClaudeProject.IsGitRepo(app));
        Assert.False(ClaudeProject.HasClaudeMd(app));
        Directory.CreateDirectory(Path.Combine(app, ".git"));
        File.WriteAllText(Path.Combine(app, "CLAUDE.md"), "# app");
        Assert.True(ClaudeProject.IsGitRepo(app));
        Assert.True(ClaudeProject.HasClaudeMd(app));
        Assert.Equal("app", ClaudeProject.Name(app + Path.DirectorySeparatorChar));
        Assert.DoesNotContain("publish", ClaudeProject.Guide(app));

        var vox = NewFolder("vox");
        File.WriteAllText(Path.Combine(vox, "Vox.slnx"), "");
        Directory.CreateDirectory(Path.Combine(vox, "src", "Vox.Core"));
        Assert.True(ClaudeProject.IsVoxItself(vox));
        Assert.Contains("nooit naar publish", ClaudeProject.Guide(vox));
    }

    [Fact]
    public void Recent_folders_are_kept_most_recent_first_without_doubles()
    {
        var a = NewFolder("a");
        var b = NewFolder("b");
        ClaudeProject.Touch(a);
        ClaudeProject.Touch(b);
        ClaudeProject.Touch(a.ToUpperInvariant() + Path.DirectorySeparatorChar);
        Assert.Equal(new[] { a.ToUpperInvariant(), b }, ClaudeProject.Recent());

        Directory.Delete(b);
        Assert.Equal(new[] { a.ToUpperInvariant() }, ClaudeProject.Recent()); // a folder that is gone is left out
        for (int i = 0; i < 12; i++) ClaudeProject.Touch(NewFolder("p" + i));
        Assert.Equal(8, ClaudeProject.Recent().Count);
    }

    [Fact]
    public void A_conversation_is_kept_per_folder_and_account_and_only_while_the_cli_has_it()
    {
        var folder = NewFolder("app");
        var config = NewFolder("config");
        var id = Guid.NewGuid().ToString();

        Assert.False(ClaudeProject.ConversationExists(id, null, config));
        var transcript = Path.Combine(config, "projects", "D--app");
        Directory.CreateDirectory(transcript);
        File.WriteAllText(Path.Combine(transcript, id + ".jsonl"), "{}");
        Assert.True(ClaudeProject.ConversationExists(id, null, config));
        Assert.False(ClaudeProject.ConversationExists("../" + id, null, config)); // only real session ids

        ClaudeProject.SaveConversation(folder, "", id);
        Assert.NotEqual(ClaudeProject.Key(folder, ""), ClaudeProject.Key(folder, "werk"));
        Assert.Equal(ClaudeProject.Key(folder, ""), ClaudeProject.Key(folder.ToUpperInvariant() + "\\", ""));
        var stored = JsonNode.Parse(File.ReadAllText(ClaudeProject.StorePathOverride!))!["sessions"]![ClaudeProject.Key(folder, "")];
        Assert.Equal(id, (string?)stored);

        // Claude's default config folder does not have this transcript: the kept id is dropped, a new conversation starts.
        Assert.Null(ClaudeProject.Conversation(folder, ""));
        Assert.Null(JsonNode.Parse(File.ReadAllText(ClaudeProject.StorePathOverride!))!["sessions"]![ClaudeProject.Key(folder, "")]);
    }

    [Fact]
    public void The_projectmodus_applies_only_when_claude_talks_through_the_subscription()
    {
        var folder = NewFolder("app");
        var s = new VoxSettings { ProjectFolder = folder, InputProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.Subscription, ProjectEffort = "bogus" };
        Assert.True(s.ProjectModeActive);
        var options = VoxSession.ProjectOptions(s)!;
        Assert.Equal(folder, options.Folder);
        Assert.Equal(ClaudeProject.DefaultEffort, options.Effort); // an unknown effort falls back
        Assert.True(options.AllowSafeCommands);
        Assert.Null(options.ResumeId);

        s.ClaudeAccess = ClaudeAccess.ApiKey;
        Assert.Null(VoxSession.ProjectOptions(s));
        s.ClaudeAccess = ClaudeAccess.Subscription;
        s.InputProvider = AiProvider.Gemini;
        s.ControlProvider = AiProvider.Claude; // Claude only operating the computer: not Claude Code
        Assert.Null(VoxSession.ProjectOptions(s));
        s.InputProvider = AiProvider.Claude;
        s.ProjectFolder = "";
        Assert.Null(VoxSession.ProjectOptions(s));

        // Stored with the other settings, but not the derived flag.
        var json = System.Text.Json.JsonSerializer.Serialize(new VoxSettings { ProjectFolder = folder });
        Assert.Contains("ProjectFolder", json);
        Assert.DoesNotContain("ProjectModeActive", json);
    }

    [Fact]
    public void Calls_of_claude_codes_own_tools_are_described_for_the_log()
    {
        Assert.Equal("Bash: dotnet build", ClaudeCliLiveConnection.DescribeBuiltInTool("Bash", new JsonObject { ["command"] = "dotnet build", ["description"] = "x" }));
        Assert.Equal(@"Edit: D:\p\a.cs", ClaudeCliLiveConnection.DescribeBuiltInTool("Edit", new JsonObject { ["file_path"] = @"D:\p\a.cs" }));
        Assert.Equal("Grep: TODO", ClaudeCliLiveConnection.DescribeBuiltInTool("Grep", new JsonObject { ["pattern"] = "TODO" }));
        Assert.Equal("Agent", ClaudeCliLiveConnection.DescribeBuiltInTool("Agent", null));
        Assert.EndsWith("…", ClaudeCliLiveConnection.DescribeBuiltInTool("Bash", new JsonObject { ["command"] = new string('x', 500) }));
    }
}
