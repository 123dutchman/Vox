using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.Tests;

/// <summary>Going back to an earlier request (PLAN-PROJECT.md §23), and leaving the project with the chat window (§24).</summary>
[Collection("ClaudeProjectStore")]
public sealed class ProjectRewindTests : IDisposable
{
    private readonly string _dir = ClaudeProject.LongPath(Directory.CreateTempSubdirectory("vox-rewind-").FullName);
    private readonly string _config;

    public ProjectRewindTests()
    {
        _config = Path.Combine(_dir, "claude");
        Directory.CreateDirectory(Path.Combine(_config, "projects", "x"));
        ClaudeProject.StorePathOverride = Path.Combine(_dir, "projects.json");
    }

    public void Dispose()
    {
        ClaudeProject.StorePathOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Q(string s) => JsonValue.Create(s)!.ToJsonString();
    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
    private static JsonObject Say(string text, int tokens = 0) => J($$$"""{"type":"assistant","message":{"content":[{"type":"text","text":{{{Q(text)}}} }],"usage":{"input_tokens":{{{tokens}}} } } }""");
    private static readonly JsonObject Done = J("""{"type":"result","subtype":"success","is_error":false}""");

    /// <summary>Claude replaces the whole text of a one-line file.</summary>
    private static void Edit(ProjectTranscript t, string id, string path, string old, string @new)
    {
        File.WriteAllText(path, @new + "\n");
        t.Apply(J($$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{id}}}","name":"Edit","input":{"file_path":{{{Q(path)}}},"old_string":{{{Q(old)}}},"new_string":{{{Q(@new)}}} }}]}}"""));
        t.Apply(J($$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":"ok"}]},"tool_use_result":{"oldString":{{{Q(old)}}},"newString":{{{Q(@new)}}},"originalFile":{{{Q(old + "\n")}}},"structuredPatch":[{"newStart":1,"lines":[{{{Q("-" + old)}}},{{{Q("+" + @new)}}}]}]}}"""));
    }

    private static void Create(ProjectTranscript t, string id, string path, string content)
    {
        File.WriteAllText(path, content);
        t.Apply(J($$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{id}}}","name":"Write","input":{"file_path":{{{Q(path)}}},"content":{{{Q(content)}}} }}]}}"""));
        t.Apply(J($$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":"ok"}]},"tool_use_result":{"type":"create","content":{{{Q(content)}}},"structuredPatch":[]}}"""));
    }

    private static ProjectEntry Request(ProjectTranscript t, string text) => t.Snapshot().Single(e => e.Kind == ProjectEntryKind.User && e.Text == text);

    /// <summary>Three turns: a.txt goes een → twee → drie, b.txt is made in the second.</summary>
    private (ProjectTranscript T, string A, string B) ThreeTurns()
    {
        string a = Path.Combine(_dir, "a.txt"), b = Path.Combine(_dir, "b.txt");
        File.WriteAllText(a, "een\n");
        var t = new ProjectTranscript();
        t.Begin(_dir, "oud", null);
        t.UserSaid("eerste", "u1"); Edit(t, "1", a, "een", "twee"); t.Apply(Say("Klaar 1", 1000)); t.Apply(Done.DeepClone().AsObject());
        t.UserSaid("tweede", "u2"); Edit(t, "2", a, "twee", "drie"); Create(t, "3", b, "nieuw\n"); t.Apply(Say("Klaar 2", 5000)); t.Apply(Done.DeepClone().AsObject());
        t.UserSaid("derde", "u3"); t.Apply(Say("Klaar 3", 9000)); t.Apply(Done.DeepClone().AsObject());
        return (t, a, b);
    }

    [Fact]
    public void The_copy_stops_just_before_the_request_and_the_original_stays()
    {
        string id = Guid.NewGuid().ToString(), file = Path.Combine(_config, "projects", "x", id + ".jsonl");
        string[] lines =
        [
            "{\"type\":\"mode\",\"sessionId\":\"" + id + "\"}",
            "{\"type\":\"user\",\"uuid\":\"u1\",\"sessionId\":\"" + id + "\",\"message\":{\"content\":\"eerste\"}}",
            "{\"type\":\"assistant\",\"uuid\":\"a1\",\"sessionId\":\"" + id + "\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"noemt \\\"uuid\\\":\\\"u2\\\"\"}]}}",
            "{\"type\":\"user\",\"uuid\":\"u2\",\"parentUuid\":\"a1\",\"sessionId\":\"" + id + "\",\"message\":{\"content\":\"tweede\"}}",
            "{\"type\":\"assistant\",\"uuid\":\"a2\",\"parentUuid\":\"u2\",\"sessionId\":\"" + id + "\",\"message\":{\"content\":[]}}",
        ];
        File.WriteAllText(file, string.Join("\n", lines) + "\n");

        var copy = ConversationRewind.CopyBefore(file, id, "u2")!;
        var kept = File.ReadAllLines(Path.Combine(_config, "projects", "x", copy + ".jsonl"));
        Assert.Equal(lines.Take(3).Select(l => l.Replace(id, copy)), kept);
        Assert.Equal(lines, File.ReadAllLines(file));

        Assert.Null(ConversationRewind.CopyBefore(file, id, "u1")); // nothing before it: a new conversation
        Assert.Throws<InvalidOperationException>(() => ConversationRewind.CopyBefore(file, id, "onbekend"));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(file)!).Length);
    }

    [Fact]
    public void Going_back_leaves_the_conversation_as_it_was_then_and_tells_claude_about_the_files()
    {
        var (t, a, _) = ThreeTurns();
        int resets = 0;
        t.Reset += () => resets++;
        t.RewindTo(Request(t, "tweede"), "nieuw");

        Assert.Equal(1, resets);
        Assert.Equal("nieuw", t.ConversationId);
        Assert.Equal(1000, t.ContextTokens);
        Assert.Equal(["eerste"], t.Snapshot().Where(e => e.Kind == ProjectEntryKind.User).Select(e => e.Text));
        Assert.Equal(ProjectEntryKind.Files, t.Snapshot()[^1].Kind);
        Assert.Equal((a, 1, 1), t.ChangedFiles().Select(f => (f.Path, f.Added, f.Removed)).Single());
        Assert.Equal("drie\n", File.ReadAllText(a)); // the files were not asked for

        var note = t.TakeUndoNote()!;
        Assert.Contains("teruggespoeld", note);
        Assert.Contains("a.txt, b.txt", note);
        Assert.Null(t.TakeUndoNote());
        Assert.Null(ProjectTranscript.UserText(note)); // never shown as something the user said

        // The request that told Claude goes too: he must hear it again.
        t.UserSaid("anders", "u4"); t.Apply(Done.DeepClone().AsObject());
        t.RewindTo(Request(t, "anders"), "nog nieuwer");
        Assert.Contains("a.txt, b.txt", t.TakeUndoNote());
    }

    [Fact]
    public void The_files_go_back_too_when_asked()
    {
        var (t, a, b) = ThreeTurns();
        var request = Request(t, "tweede");
        Assert.Equal([a, b], t.ChangedSince(request).Select(f => f.Path));
        Assert.Empty(t.ChangedSince(Request(t, "derde")));

        Assert.All(t.UndoSince(request, File.Delete), r => Assert.Null(r.Problem));
        Assert.Equal("twee\n", File.ReadAllText(a));
        Assert.False(File.Exists(b));
        t.RewindTo(request, "nieuw");
        Assert.Null(t.TakeUndoNote()); // all is as Claude remembers it

        Assert.All(t.UndoSince(Request(t, "eerste"), File.Delete), r => Assert.Null(r.Problem));
        Assert.Equal("een\n", File.ReadAllText(a));
        t.RewindTo(Request(t, "eerste"), null);
        Assert.Empty(t.Snapshot());
        Assert.Empty(t.ChangedFiles());
        Assert.Null(t.ConversationId);
    }

    [Fact]
    public void A_file_the_user_changed_since_stays_in_every_turn()
    {
        var (t, a, b) = ThreeTurns();
        File.WriteAllText(a, "van mij\n");
        var results = t.UndoSince(Request(t, "eerste"), File.Delete);
        Assert.NotNull(results.Single(r => r.Path == a).Problem);
        Assert.Null(results.Single(r => r.Path == b).Problem);
        Assert.Equal("van mij\n", File.ReadAllText(a));
        t.RewindTo(Request(t, "eerste"), null);
        var note = t.TakeUndoNote()!;
        Assert.Contains("a.txt", note);
        Assert.DoesNotContain("b.txt", note);
    }

    [Fact]
    public void Files_put_back_by_hand_are_told_again()
    {
        var (t, _, b) = ThreeTurns();
        t.UndoFiles(t.Snapshot().Last(e => e.Files is not null), File.Delete);
        Assert.Contains("ongedaan gemaakt", t.TakeUndoNote()); // said with the third request, which now goes
        t.RewindTo(Request(t, "derde"), "nieuw");
        Assert.Contains("b.txt", t.TakeUndoNote());
        Assert.False(File.Exists(b));
    }

    [Fact]
    public void The_question_a_request_answered_is_open_again()
    {
        var t = new ProjectTranscript();
        t.Begin(_dir, "oud", null);
        t.UserSaid("maak het", "u1");
        t.Apply(Say("Klaar.\n```vox-next\n{\"recap\":\"r\",\"question\":\"Zal ik testen?\",\"choices\":[\"Ja\",\"Nee\"]}\n```"));
        t.Apply(Done.DeepClone().AsObject());
        Assert.Equal("Zal ik testen?", t.Next?.Question);
        t.UserSaid("Ja", "u2"); t.Apply(Done.DeepClone().AsObject());
        Assert.Null(t.Next);
        t.RewindTo(Request(t, "Ja"), "nieuw");
        Assert.Equal("Zal ik testen?", t.Next?.Question);
        Assert.DoesNotContain(t.Snapshot(), e => e.Text.StartsWith("Claude vroeg"));
    }

    [Fact]
    public void Kept_conversations_know_the_ids_and_times_of_the_requests()
    {
        var file = Path.Combine(_dir, "c.jsonl");
        File.WriteAllText(file, """{"type":"user","uuid":"u1","timestamp":"2026-12-01T10:00:00.000Z","message":{"content":"eerste"}}""" + "\n");
        var t = new ProjectTranscript();
        t.Begin(_dir, "c", file);
        var e = Assert.Single(t.Snapshot());
        Assert.Equal("u1", e.Uuid);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), e.TimeUtc);
    }

    [Fact]
    public void Both_conversations_are_in_the_list_and_can_be_told_apart()
    {
        string Conversation(string request)
        {
            var id = Guid.NewGuid().ToString();
            File.WriteAllText(Path.Combine(_config, "projects", "x", id + ".jsonl"), "{\"type\":\"user\",\"uuid\":\"u\",\"message\":{\"content\":\"" + request + "\"}}\n");
            return id;
        }
        string whole = Conversation("Maak de knop blauw"), copy = Conversation("Maak de knop blauw"), third = Conversation("Maak de knop blauw");
        ClaudeProject.SaveConversation(_dir, "", whole);
        ClaudeProject.SaveRewound(_dir, "", whole, copy, _config);
        ClaudeProject.SaveRewound(_dir, "", copy, third, _config);
        var list = ClaudeProject.Conversations(_dir, "", configDir: _config);
        Assert.Equal("Maak de knop blauw", list.Single(c => c.Id == third).Title);
        Assert.True(list.Single(c => c.Id == third).Current);
        Assert.All([whole, copy], id => Assert.Equal("Maak de knop blauw (vóór terugspoelen)", list.Single(c => c.Id == id).Title));

        ClaudeProject.SaveRewound(_dir, "", third, null, _config); // back to the very first request
        Assert.DoesNotContain(ClaudeProject.Conversations(_dir, "", configDir: _config), c => c.Current);
    }

    [Fact]
    public void Without_the_chat_window_vox_is_in_no_project()
    {
        var s = new VoxSettings { ProjectFolder = _dir, InputProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.Subscription };
        Assert.True(s.ProjectModeActive);
        s.ProjectChatVisible = false;
        Assert.False(s.ProjectModeActive);
        Assert.Null(VoxSession.ProjectOptions(s));
        Assert.False(VoxSession.GuardsWindows(s));
        Assert.True(s.ProjectModeAvailable);
    }
}
