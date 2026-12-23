using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;
using Xunit;

namespace Vox.Tests;

public class ProjectTranscriptTests
{
    private const string Folder = @"C:\proj";

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();

    private static ProjectTranscript Started()
    {
        var t = new ProjectTranscript((name, args) => name == "click_at" ? "Klikt op " + args["x"] : null);
        t.Begin(Folder, null, null);
        return t;
    }

    [Fact]
    public void Live_turn_shows_request_thinking_answer_and_context()
    {
        var t = Started();
        t.UserSaid("Maak de knop blauw");
        Assert.True(t.Busy);
        t.Apply(J("""{"type":"assistant","message":{"model":"claude-opus-5-5","content":[{"type":"thinking","thinking":"Eerst de stijl zoeken.","signature":"x"},{"type":"thinking","thinking":"","signature":"y"},{"type":"text","text":"Klaar."}],"usage":{"input_tokens":10,"cache_read_input_tokens":12000,"cache_creation_input_tokens":500}}}"""));
        t.Apply(J("""{"type":"result","subtype":"success","is_error":false,"result":"Klaar."}"""));

        var kinds = t.Snapshot().Select(e => e.Kind).ToList();
        Assert.Equal([ProjectEntryKind.User, ProjectEntryKind.Thinking, ProjectEntryKind.Assistant], kinds);
        Assert.Equal(12510, t.ContextTokens);
        Assert.False(t.Busy);
    }

    [Fact]
    public void Edit_result_gives_diff_and_changed_file()
    {
        var t = Started();
        var updated = new List<ProjectEntry>();
        t.Updated += updated.Add;
        t.Apply(J("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu1","name":"Edit","input":{"file_path":"C:\\proj\\src\\App.cs","old_string":"a","new_string":"b"}}]}}"""));
        var tool = Assert.Single(t.Snapshot());
        Assert.Null(tool.Ok);
        Assert.Equal([new DiffLine('-', "a"), new DiffLine('+', "b")], tool.Diff);

        t.Apply(J("""
            {"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu1","content":"The file has been updated."}]},
             "tool_use_result":{"filePath":"C:\\proj\\src\\App.cs","structuredPatch":[{"oldStart":1,"oldLines":3,"newStart":1,"newLines":4,
               "lines":[" using System;","-var x = 1;","+var x = 2;","+var y = 3;"," end"]}]}}
            """));
        Assert.True(tool.Ok);
        Assert.Same(tool, Assert.Single(updated));
        Assert.Equal(5, tool.Diff!.Count);
        Assert.Equal('+', tool.Diff[2].Kind);
        Assert.Equal("+2 −1", tool.Output);
        var file = Assert.Single(t.ChangedFiles());
        Assert.Equal((2, 1, false), (file.Added, file.Removed, file.Created));

        // A second change of the same file adds up.
        t.Apply(J("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu2","name":"Edit","input":{"file_path":"C:\\proj\\src\\App.cs","old_string":"c","new_string":"d"}}]}}"""));
        t.Apply(J("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu2","content":"ok"}]},"tool_use_result":{"structuredPatch":[{"lines":["-c","+d"]}]}}"""));
        Assert.Equal((3, 2), (t.ChangedFiles()[0].Added, t.ChangedFiles()[0].Removed));
    }

    [Fact]
    public void New_file_and_failed_command()
    {
        var t = Started();
        t.Apply(J("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"w","name":"Write","input":{"file_path":"C:\\proj\\new.txt","content":"een\ntwee"}},{"type":"tool_use","id":"b","name":"Bash","input":{"command":"dotnet build"}}]}}"""));
        t.Apply(J("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"w","content":"created"}]},"tool_use_result":{"type":"create","filePath":"C:\\proj\\new.txt","content":"een\ntwee","structuredPatch":[]}}"""));
        t.Apply(J("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"b","is_error":true,"content":"Build FAILED"}]}}"""));

        var entries = t.Snapshot();
        Assert.Equal("+2 −0 (nieuw bestand)", entries[0].Output);
        Assert.True(Assert.Single(t.ChangedFiles()).Created);
        Assert.False(entries[1].Ok);
        Assert.Equal("dotnet build", entries[1].Detail);
        Assert.Equal("Build FAILED", entries[1].Output);
    }

    [Fact]
    public void Vox_functions_use_the_registry_description()
    {
        var t = Started();
        t.Apply(J("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"v","name":"mcp__vox__click_at","input":{"x":10,"y":20}}]}}"""));
        var e = Assert.Single(t.Snapshot());
        Assert.Equal("Vox: Klikt op 10", e.Display);
        Assert.Contains("\"y\":20", e.Detail);
    }

    [Fact]
    public void History_is_read_from_the_conversation_file_and_kept_on_resume()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vox-transcript-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "c.jsonl");
            File.WriteAllLines(file,
            [
                """{"type":"queue-operation","operation":"enqueue"}""",
                """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"Voeg een test toe"}]}}""",
                """{"type":"user","isMeta":true,"message":{"role":"user","content":"<command-name>x</command-name>"}}""",
                """{"type":"user","message":{"role":"user","content":"<system-reminder>geheim</system-reminder>"}}""",
                """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"r1","name":"Read","input":{"file_path":"C:\\proj\\a.cs"}}]}}""",
                """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"r1","content":"inhoud"}]},"toolUseResult":{"type":"text","file":{}}}""",
                """{"type":"assistant","isSidechain":true,"message":{"content":[{"type":"text","text":"subagent"}]}}""",
                """{"type":"system","subtype":"compact_boundary","compactMetadata":{"trigger":"auto","preTokens":401000}}""",
                """{"type":"assistant","message":{"content":[{"type":"text","text":"Test toegevoegd."}]}}""",
                "niet-json",
            ]);
            var t = new ProjectTranscript();
            int resets = 0;
            t.Reset += () => resets++;
            t.Begin(Folder, "11111111-1111-1111-1111-111111111111", file);

            var entries = t.Snapshot();
            Assert.Equal([ProjectEntryKind.User, ProjectEntryKind.Tool, ProjectEntryKind.Info, ProjectEntryKind.Assistant], entries.Select(e => e.Kind).ToList());
            Assert.All(entries, e => Assert.True(e.History));
            Assert.True(entries[1].Ok);
            Assert.Contains("401k", entries[2].Text);
            Assert.Equal(1, resets);

            // The same conversation again (Vox restarts the CLI with --resume): nothing is reloaded.
            t.UserSaid("Nog een");
            t.Begin(Folder, "11111111-1111-1111-1111-111111111111", file);
            Assert.Equal(5, t.Snapshot().Count);
            Assert.Equal(1, resets);

            // Another conversation empties it.
            t.Restart(Folder);
            Assert.Empty(t.Snapshot());
            Assert.Equal(2, resets);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Interrupted_turn_ends_busy_without_error_line()
    {
        var t = Started();
        t.UserSaid("Doe iets");
        t.Apply(J("""{"type":"result","subtype":"error_during_execution","is_error":true}"""));
        Assert.False(t.Busy);
        Assert.DoesNotContain(t.Snapshot(), e => e.Kind == ProjectEntryKind.Error);
        t.Apply(J("""{"type":"result","subtype":"error_max_turns","is_error":true}"""));
        Assert.Contains(t.Snapshot(), e => e.Kind == ProjectEntryKind.Error);
    }

    [Fact]
    public void Long_output_is_shortened()
    {
        var s = ProjectTranscript.Shorten(new string('x', ProjectTranscript.MaxOutputChars + 50));
        Assert.EndsWith("(50 tekens meer)", s);
    }

    [Theory]
    [InlineData("hallo", "hallo")]
    [InlineData("  <system-reminder>x</system-reminder>", null)]
    [InlineData("[Request interrupted by user]", null)]
    [InlineData("", null)]
    public void User_text_skips_what_the_cli_adds(string text, string? expected) => Assert.Equal(expected, ProjectTranscript.UserText(text));

    [Fact]
    public void Project_model_is_separate_from_the_claude_model()
    {
        var s = new VoxSettings { ClaudeModel = "claude-haiku-5-5", ProjectModel = "claude-sonnet-5-5", InputProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.Subscription };
        Assert.Equal("claude-haiku-5-5", VoxSession.CliModel(s));
        s.ProjectFolder = Folder;
        Assert.Equal("claude-sonnet-5-5", VoxSession.CliModel(s));
    }

    [Fact]
    public void Settings_show_thinking_and_guide_follows_scope()
    {
        Assert.Equal(true, (bool?)JsonNode.Parse(ClaudeProject.SettingsJson(Folder))!["showThinkingSummaries"]);
        Assert.Contains("open_url", ClaudeProject.Guide(Folder));
        Assert.DoesNotContain("open_url", ClaudeProject.Guide(Folder, wholeComputer: true));
        Assert.Equal(400_000, ClaudeProject.CompactWindowTokens);
    }
}

public class LongPathTests
{
    [Fact]
    public void Short_and_long_names_of_one_folder_are_the_same_place()
    {
        var longTemp = ClaudeProject.LongPath(Path.GetFullPath(Path.GetTempPath()));
        var dir = Directory.CreateDirectory(Path.Combine(longTemp, "Vox lange naam " + Guid.NewGuid().ToString("N")[..6])).FullName;
        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            int n = GetShortPathName(dir, buffer, buffer.Capacity);
            var shortDir = n > 0 ? buffer.ToString() : dir;
            // Short names may be off on this volume: then there is nothing to compare, but it must still work.
            Assert.True(ClaudePermissions.IsInside(Path.Combine(dir, "a.txt"), shortDir));
            Assert.True(ClaudePermissions.IsInside(Path.Combine(shortDir, "sub", "nieuw.txt"), dir));
            Assert.False(ClaudePermissions.IsInside(Path.Combine(longTemp, "ander", "a.txt"), shortDir));
            Assert.Equal(dir, ClaudeProject.Normalize(shortDir), ignoreCase: true);
        }
        finally { Directory.Delete(dir, true); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetShortPathName(string longPath, System.Text.StringBuilder shortPath, int bufferLength);
}

public class TranscriptPathTests
{
    [Fact]
    public void Paths_inside_the_project_are_relative()
    {
        var t = new ProjectTranscript();
        t.Begin(@"C:\proj", null, null);
        Assert.Equal(Path.Combine("src", "a.cs"), t.RelativePath(@"C:\proj\src\a.cs"));
        Assert.Equal(@"C:\ander\a.cs", t.RelativePath(@"C:\ander\a.cs"));
        Assert.Equal(@"C:\project2\a.cs", t.RelativePath(@"C:\project2\a.cs"));
    }
}

public class BackgroundProviderTests
{
    [Theory]
    [InlineData(AiProvider.Gemini, "claude", AiProvider.Claude)]
    [InlineData(AiProvider.Gemini, "gemini-3.5-flash-lite", AiProvider.Gemini)]
    [InlineData(AiProvider.Claude, "gemini-3.5-flash-lite", AiProvider.Claude)]
    [InlineData(AiProvider.ChatGpt, "claude", AiProvider.ChatGpt)]
    public void Background_tasks_follow_control_or_the_computer_use_model(AiProvider control, string model, AiProvider expected)
    {
        var s = new VoxSettings { InputProvider = AiProvider.Gemini, ControlProvider = control, ComputerUseModel = model };
        Assert.Equal(expected, s.BackgroundProvider);
        Assert.Equal(expected == AiProvider.Claude, s.UsesClaude);
    }

    [Fact]
    public void Claude_is_the_default_and_the_move_happens_once()
    {
        Assert.Equal(VoxSettings.ClaudeComputerUse, new VoxSettings().ComputerUseModel);
        // An old settings file (without the flag) is moved to Claude; one saved after that keeps its choice.
        var old = System.Text.Json.JsonSerializer.Deserialize<VoxSettings>("""{"ComputerUseModel":"gemini-3.5-flash-lite"}""")!;
        Assert.False(old.ComputerUseClaudeDefaulted);
        var kept = System.Text.Json.JsonSerializer.Deserialize<VoxSettings>("""{"ComputerUseModel":"gemini-3.5-flash-lite","ComputerUseClaudeDefaulted":true}""")!;
        Assert.True(kept.ComputerUseClaudeDefaulted);
    }

    [Fact]
    public void Project_button_shows_when_project_mode_is_possible()
    {
        Assert.True(new VoxSettings { InputProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.Subscription }.ProjectModeAvailable);
        Assert.False(new VoxSettings { InputProvider = AiProvider.Gemini, ClaudeAccess = ClaudeAccess.Subscription }.ProjectModeAvailable);
        Assert.False(new VoxSettings { InputProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.ApiKey }.ProjectModeAvailable);
    }
}
