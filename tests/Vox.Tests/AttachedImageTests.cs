using System.Text.Json.Nodes;
using Vox.Core.Claude;

namespace Vox.Tests;

public class AttachedImageTests
{
    private static readonly byte[] Screen = [1, 2, 3], Mine = [4, 5, 6, 7];

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject Request(string? entrypoint, params JsonObject[] content)
    {
        var ev = new JsonObject { ["type"] = "user", ["uuid"] = "u1", ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray([.. content]) } };
        if (entrypoint is not null) ev["entrypoint"] = entrypoint;
        return ev;
    }

    private static T InFile<T>(JsonObject line, Func<string, T> read)
    {
        var file = Path.GetTempFileName();
        try { File.WriteAllText(file, line.ToJsonString() + "\n"); return read(file); }
        finally { File.Delete(file); }
    }

    private static ProjectEntry Loaded(JsonObject line) => InFile(line, file =>
    {
        var t = new ProjectTranscript();
        t.Begin(@"C:\proj", "c1", file);
        return Assert.Single(t.Snapshot());
    });

    [Fact]
    public void Only_the_images_of_the_user_come_back_not_the_screen_vox_sent()
    {
        var e = Loaded(Request("sdk-cli", ClaudeCli.Image(Screen), Text(AttachedImage.Note(1)), new AttachedImage(Mine, "image/png").Block(), Text("Wat is dit?")));
        Assert.Equal("Wat is dit?", e.Text);
        var image = Assert.Single(e.Images);
        Assert.Equal(Mine, image.Data);
        Assert.Equal("image/png", image.MediaType);
    }

    [Theory]
    [InlineData("sdk-cli")]
    [InlineData(null)]
    public void The_screen_alone_is_no_image_of_the_user(string? entrypoint) =>
        Assert.Empty(Loaded(Request(entrypoint, ClaudeCli.Image(Screen), Text("Klik op opslaan"))).Images);

    [Fact]
    public void In_a_conversation_of_claude_code_every_image_is_the_users() =>
        Assert.Equal(Mine, Assert.Single(Loaded(Request("claude-desktop", new AttachedImage(Mine, "image/png").Block(), Text("Zo dus"))).Images).Data);

    [Fact]
    public void A_request_can_be_only_an_image()
    {
        var line = Request("sdk-cli", Text(AttachedImage.Note(2)), new AttachedImage(Mine, "image/png").Block(), new AttachedImage(Screen, "image/jpeg").Block());
        var e = Loaded(line);
        Assert.Equal("", e.Text);
        Assert.Equal(2, e.Images.Count);
        Assert.Equal("2 afbeeldingen", e.Title);
        Assert.Equal("2 afbeeldingen", InFile(line, ClaudeProject.TitleOf));
    }

    private static string Queued(JsonNode prompt, string mode = "prompt", string? origin = null, bool meta = false)
    {
        var sent = new JsonObject { ["type"] = "queued_command", ["prompt"] = prompt, ["commandMode"] = mode };
        if (origin is not null) sent["origin"] = new JsonObject { ["kind"] = origin };
        if (meta) sent["isMeta"] = true;
        return new JsonObject { ["type"] = "attachment", ["uuid"] = "a1", ["entrypoint"] = "sdk-cli", ["attachment"] = sent }.ToJsonString();
    }

    [Fact]
    public void Requests_sent_while_claude_worked_come_back_inside_the_same_turn()
    {
        const string edit = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"ID","name":"Edit","input":{"file_path":"C:\\proj\\a.cs","old_string":"a","new_string":"b"}}]}}""";
        const string done = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"ID","content":"ok"}]},"toolUseResult":{"structuredPatch":[{"newStart":1,"lines":["-a","+b"]}]}}""";
        string[] lines =
        [
            Request("sdk-cli", Text("Maak het")).ToJsonString(),
            edit.Replace("ID", "1"), done.Replace("ID", "1"),
            Queued("en ook dit", origin: "human"),
            Queued(new JsonArray(ClaudeCli.Image(Screen), Text(AttachedImage.Note(1)), new AttachedImage(Mine, "image/png").Block(), Text("zoals hier"))),
            Queued("<task-notification>klaar</task-notification>", mode: "task-notification", origin: "task-notification"),
            Queued("verslag van een andere agent", origin: "peer", meta: true),
            Queued(VoxMessages.CheckPrefix + "Kijk nog eens."),
            edit.Replace("ID", "2"), done.Replace("ID", "2"),
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Klaar."}]}}""",
        ];
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, lines);
            var t = new ProjectTranscript();
            t.Begin(@"C:\proj", "c1", file);
            var all = t.Snapshot();
            var asked = all.Where(e => e.Kind == ProjectEntryKind.User).ToList();
            Assert.Equal(["Maak het", "en ook dit", "zoals hier"], asked.Select(e => e.Text));
            Assert.Equal(["u1", null, null], asked.Select(e => e.Uuid));
            Assert.Equal(Mine, Assert.Single(asked[2].Images).Data);
            Assert.Equal(VoxMessages.CheckLine, Assert.Single(all, e => e.Kind == ProjectEntryKind.Info).Text);
            // One turn, so one card with the files, at the end.
            Assert.Equal(2, Assert.Single(Assert.Single(all, e => e.Files is not null).Files!).Steps.Count);
            Assert.NotNull(all[^1].Files);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void A_live_request_keeps_its_images()
    {
        var t = new ProjectTranscript();
        t.Begin(@"C:\proj", null, null);
        t.UserSaid("Kijk", "u1", [new AttachedImage(Mine, "image/png")]);
        var e = Assert.Single(t.Snapshot());
        Assert.Equal(("Kijk", 1), (e.Title, e.Images.Count));
    }
}
