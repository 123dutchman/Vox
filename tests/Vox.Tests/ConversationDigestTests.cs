using System.Text.Json.Nodes;
using Vox.Core;

namespace Vox.Tests;

public class ConversationDigestTests
{
    [Fact]
    public void Nothing_happened_gives_no_summary() => Assert.Null(new ConversationDigest().Render());

    [Fact]
    public void A_turn_keeps_request_actions_failures_and_answer()
    {
        var d = new ConversationDigest();
        d.User("open de pagina Template-updates in Sentinel");
        d.Call("1", "select_tab", new JsonObject { ["title"] = "Sentinel" });
        d.Result("1", new JsonObject { ["ok"] = true });
        d.Call("2", "look_at_screen", null); // not worth remembering
        d.Call("3", "click_element", new JsonObject { ["name"] = "Template-updates" });
        d.Result("3", new JsonObject { ["ok"] = false, ["error"] = "Geen element" });
        d.Call("4", "click_at", new JsonObject { ["x"] = 120, ["y"] = 340 });
        d.Reply("De pagina Template-updates staat open.");
        var text = d.Render()!;
        Assert.Contains("open de pagina Template-updates in Sentinel", text);
        Assert.Contains("select_tab \"Sentinel\"", text);
        Assert.Contains("click_element \"Template-updates\" ✗ mislukt", text);
        Assert.Contains("click_at (120,340)", text);
        Assert.DoesNotContain("look_at_screen", text);
        Assert.Contains("De pagina Template-updates staat open.", text);
        Assert.Contains("nieuwe opdracht", text);
    }

    [Fact]
    public void Older_turns_are_shortened_and_the_oldest_dropped_but_the_newest_stay_whole()
    {
        var d = new ConversationDigest();
        for (int i = 1; i <= 200; i++)
        {
            d.User($"opdracht nummer {i} " + new string('x', 100));
            d.Call($"c{i}", "click_element", new JsonObject { ["name"] = $"knop {i}" });
            d.Reply($"antwoord {i}");
        }
        var text = d.Render()!;
        Assert.True(text.Length < ConversationDigest.DefaultBudget + 1500, $"lengte {text.Length}");
        Assert.Contains("opdracht nummer 200", text);
        Assert.Contains("knop 200", text);                 // newest: in full, with actions
        Assert.Contains("eerdere opdrachten weggelaten", text);
        Assert.DoesNotContain("opdracht nummer 1 ", text);  // oldest dropped
        Assert.Contains("[1 stappen]", text);              // middle: one line
        int first = text.IndexOf("opdracht nummer 199", StringComparison.Ordinal);
        Assert.True(first > 0 && first < text.IndexOf("opdracht nummer 200", StringComparison.Ordinal)); // oldest first
    }

    [Fact]
    public void Actions_before_the_transcript_belong_to_the_same_turn()
    {
        var d = new ConversationDigest();
        d.Call("1", "open_app", new JsonObject { ["name"] = "Kladblok" });
        d.User("open kladblok");
        d.Reply("Kladblok staat open.");
        var text = d.Render()!;
        Assert.Equal(1, d.TurnCount);
        Assert.Contains("Gebruiker: open kladblok\n  Vox deed: open_app \"Kladblok\"", text.Replace("\r", ""));
    }
}
