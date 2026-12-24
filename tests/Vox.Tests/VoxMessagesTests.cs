using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;

namespace Vox.Tests;

/// <summary>What Vox itself tells Claude is one quiet line in the project chat (PLAN-PROJECT.md §25).</summary>
public sealed class VoxMessagesTests
{
    private const string Question = "Klaar.\n```vox-next\n{\"recap\":\"r\",\"question\":\"Zal ik committen?\",\"choices\":[\"Ja\",\"Nee\"]}\n```";

    private static JsonObject Block(string type, string text) => new()
    {
        ["type"] = "assistant",
        ["message"] = new JsonObject { ["content"] = new JsonArray(type == "tool_use"
            ? new JsonObject { ["type"] = type, ["id"] = text, ["name"] = "mcp__vox__click_at", ["input"] = new JsonObject() }
            : new JsonObject { ["type"] = type, [type] = text }) },
    };

    private static JsonObject User(string text) => new()
    {
        ["type"] = "user", ["uuid"] = Guid.NewGuid().ToString(),
        // As the CLI keeps it: the image, and the text.
        ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "image" }, new JsonObject { ["type"] = "text", ["text"] = text }) },
    };

    private static readonly string Done = """{"type":"result","subtype":"success","is_error":false}""";

    /// <summary>A question with buttons, then the check of Vox with this reaction; live and as read back from the file.</summary>
    private static ProjectTranscript Checked(bool history, params JsonObject[] reaction)
    {
        var t = new ProjectTranscript();
        if (history)
        {
            var file = Path.GetTempFileName();
            try
            {
                File.WriteAllLines(file, new[] { User("Test de editor"), Block("text", Question), User(VoxSession.CheckPrompt) }.Concat(reaction).Select(e => e.ToJsonString()));
                t.Begin(@"C:\proj", "c", file);
            }
            finally { File.Delete(file); }
            return t;
        }
        t.Begin(@"C:\proj", null, null);
        t.UserSaid("Test de editor");
        t.Apply(Block("text", Question));
        t.Apply(JsonNode.Parse(Done)!.AsObject());
        t.VoxSaid(VoxSession.CheckPrompt);
        foreach (var e in reaction) t.Apply(e);
        t.Apply(JsonNode.Parse(Done)!.AsObject());
        return t;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_check_that_is_fine_is_one_line_and_the_question_stays(bool history)
    {
        var t = Checked(history, Block("thinking", "Even kijken."), Block("text", "Klopt."));
        Assert.Equal([ProjectEntryKind.User, ProjectEntryKind.Assistant, ProjectEntryKind.Info], t.Snapshot().Select(e => e.Kind));
        Assert.Equal(VoxMessages.CheckedLine, t.Snapshot()[^1].Text);
        Assert.Equal("Zal ik committen?", t.Next?.Question);
        t.UserSaid("Ja");
        Assert.Equal("Claude vroeg: Zal ik committen?", t.Snapshot()[^2].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_an_answer_the_line_claims_nothing(bool history) =>
        Assert.Equal(VoxMessages.CheckLine, Checked(history).Snapshot()[^1].Text);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_a_check_finds_or_does_is_shown(bool history)
    {
        var found = Checked(history, Block("thinking", "Er staat een fout."), Block("text", "Niet gelukt.")).Snapshot();
        Assert.Equal([ProjectEntryKind.Info, ProjectEntryKind.Thinking, ProjectEntryKind.Assistant], found.TakeLast(3).Select(e => e.Kind));
        Assert.Equal("Niet gelukt.", found[^1].Text);

        var fixedIt = Checked(history, Block("tool_use", "k"), Block("text", "Klaar.")).Snapshot();
        Assert.Equal([ProjectEntryKind.Info, ProjectEntryKind.Tool, ProjectEntryKind.Assistant], fixedIt.TakeLast(3).Select(e => e.Kind));
        Assert.Equal(VoxMessages.CheckLine, fixedIt[^3].Text);
    }

    [Fact]
    public void After_the_check_a_short_answer_is_an_answer_again()
    {
        var t = Checked(history: false, Block("text", "Klopt."));
        t.UserSaid("Is het klaar?");
        t.Apply(Block("text", "Ja."));
        Assert.Equal((ProjectEntryKind.Assistant, "Ja."), (t.Snapshot()[^1].Kind, t.Snapshot()[^1].Text));
    }

    [Theory]
    [InlineData("Klopt.", true)]
    [InlineData("Alles in orde.", true)]
    [InlineData("**Klopt**", true)]
    [InlineData("Niet gelukt.", false)]
    [InlineData("Klopt, maar de popup staat nog open.", false)]
    [InlineData("Foutmelding.", false)]
    [InlineData("...", false)]
    public void Only_plain_agreement_is_left_out(string answer, bool agrees) => Assert.Equal(agrees, VoxMessages.Agrees(answer));

    [Fact]
    public void An_answer_in_the_popup_is_one_line_too()
    {
        Assert.Equal("Bevestigd en uitgevoerd: Klik op Opslaan", VoxMessages.Line(VoxMessages.ConfirmedPrefix + "Klik op Opslaan." + VoxMessages.ResultMark + "Geklikt. Ga verder."));
        Assert.Equal("Niet uitgevoerd: Klik op Opslaan. Geweigerd.", VoxMessages.Line(VoxMessages.NotePrefix + "Niet uitgevoerd: Klik op Opslaan. Geweigerd."));
        Assert.False(VoxMessages.IsOurs("[Bug] de knop doet niets"));
    }
}
