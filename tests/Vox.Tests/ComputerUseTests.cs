using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Vox.Core.ComputerUse;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

public class ComputerUseTests
{
    [Fact]
    public void Response_with_actions_and_safety_decision_is_parsed()
    {
        var root = JsonNode.Parse("""
            {"candidates":[{"content":{"role":"model","parts":[
              {"text":"denken...","thought":true},
              {"functionCall":{"id":"c1","name":"click","args":{"x":646,"y":733,"intent":"Klik op Verzenden",
                "safety_decision":{"decision":"require_confirmation","explanation":"Versturen is onomkeerbaar."}}}},
              {"functionCall":{"id":"c2","name":"type","args":{"text":"hallo","press_enter":true}}}]},
              "finishReason":"STOP"}]}
            """)!;
        var turn = ComputerUseClient.ParseResponse(root, 123);
        Assert.Equal(2, turn.Actions.Count);
        Assert.Equal("require_confirmation", turn.Actions[0].SafetyDecision);
        Assert.Equal("Versturen is onomkeerbaar.", turn.Actions[0].SafetyExplanation);
        Assert.Equal("Klik op Verzenden", turn.Actions[0].Intent);
        Assert.Null(turn.Actions[1].SafetyDecision);
        Assert.Equal("", turn.Text); // thoughts are not the answer
        Assert.NotNull(turn.Content);
        new JsonArray().Add(turn.Content); // can go into the history (no parent)
    }

    [Fact]
    public void Final_text_and_errors_are_parsed()
    {
        var done = ComputerUseClient.ParseResponse(JsonNode.Parse("""{"candidates":[{"content":{"parts":[{"text":"Het rapport staat open."}]}}]}""")!, 1);
        Assert.Empty(done.Actions);
        Assert.Equal("Het rapport staat open.", done.Text);
        Assert.Throws<ComputerUseException>(() => ComputerUseClient.ParseResponse(JsonNode.Parse("""{"error":{"code":400,"message":"kapot"}}""")!, 1));
    }

    [Fact]
    public void Results_carry_the_screenshot_on_the_last_response_only()
    {
        var a = new ComputerAction("c1", "click", new JsonObject());
        var b = new ComputerAction("c2", "type", new JsonObject());
        var turn = ComputerUseClient.ResultsTurn([(a, new JsonObject { ["status"] = "ok" }), (b, new JsonObject { ["error"] = "x" })], [1, 2, 3]);
        var parts = turn["parts"]!.AsArray();
        Assert.Equal("user", (string?)turn["role"]);
        Assert.Null(parts[0]!["functionResponse"]!["parts"]);
        Assert.Equal("c2", (string?)parts[1]!["functionResponse"]!["id"]);
        Assert.Equal("image/png", (string?)parts[1]!["functionResponse"]!["parts"]![0]!["inlineData"]!["mimeType"]);
        Assert.Equal("x", (string?)parts[1]!["functionResponse"]!["response"]!["error"]);
    }

    [Fact]
    public void Request_uses_the_desktop_environment_with_injection_detection()
    {
        var req = ComputerUseClient.BuildRequest([], "sys");
        var cu = req["tools"]![0]!["computerUse"]!;
        Assert.Equal("ENVIRONMENT_DESKTOP", (string?)cu["environment"]);
        Assert.True((bool)cu["enablePromptInjectionDetection"]!);
    }

    [Fact]
    public void Only_the_newest_screenshots_are_kept()
    {
        var contents = new JsonArray { ComputerUseClient.UserTurn("doel", [1]) };
        for (int i = 0; i < 5; i++)
        {
            contents.Add(new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = "click" } }) });
            contents.Add(ComputerUseClient.ResultsTurn([(new ComputerAction($"c{i}", "click", new JsonObject()), new JsonObject { ["status"] = "ok" })], [2]));
        }
        var pruned = ComputerUseAgent.Pruned(contents, 3);
        int images = pruned.ToJsonString().Split("inlineData").Length - 1;
        Assert.Equal(3, images);
        Assert.Null(pruned[0]!["parts"]![1]!["inlineData"]); // the first screenshot is the oldest
        Assert.Equal("doel", (string?)pruned[0]!["parts"]![0]!["text"]);
        Assert.NotNull(pruned[^1]!["parts"]![0]!["functionResponse"]!["parts"]);
        Assert.Equal(6, contents.ToJsonString().Split("inlineData").Length - 1); // the original is untouched
    }

    [Theory]
    [InlineData("Control+A", "ctrl+A")]
    [InlineData("Meta+L", "ctrl+L")]
    [InlineData("Enter", "Enter")]
    [InlineData("ArrowDown", "ArrowDown")]
    [InlineData("+", "+")]
    public void Key_names_are_translated_for_windows(string input, string expected) =>
        Assert.Equal(expected, ComputerUseAgent.NormalizeCombo(input));

    [Fact]
    public void Hotkey_lists_become_combos_that_parse()
    {
        var combo = ComputerUseAgent.ComboFromList(new JsonArray("Control", "Shift", "t"));
        Assert.Equal("ctrl+shift+t", combo);
        Assert.NotNull(Vox.Automation.KeyParser.ParseCombo(combo, out _));
    }

    [Fact]
    public async Task Background_tools_run_beside_the_queue_and_block_input_tools()
    {
        var r = new ToolRegistry();
        var release = new TaskCompletionSource();
        r.Add(new ToolDefinition { Name = "long", Description = "d", Background = true, RefreshScreen = false,
            Handler = async (_, ct) => { await release.Task.WaitAsync(ct); return ToolResult.Success("klaar"); } });
        r.Add(new ToolDefinition { Name = "click", Description = "d", Handler = (_, _) => Task.FromResult(ToolResult.Success("geklikt")) });
        r.Add(new ToolDefinition { Name = "list", Description = "d", RefreshScreen = false, Handler = (_, _) => Task.FromResult(ToolResult.Success("lijst")) });
        using var exec = new ToolExecutor(r, () => null);
        var got = new ConcurrentDictionary<string, JsonObject>();
        exec.Enqueue(new FunctionCall("1", "long", new JsonObject()), x => got["1"] = x);
        exec.Enqueue(new FunctionCall("2", "list", new JsonObject()), x => got["2"] = x);
        exec.Enqueue(new FunctionCall("3", "click", new JsonObject()), x => got["3"] = x);
        for (int i = 0; i < 100 && got.Count < 2; i++) await Task.Delay(20);

        Assert.True((bool)got["2"]["ok"]!);              // passive tools keep working
        Assert.False((bool)got["3"]["ok"]!);             // input tools wait for the background task
        Assert.Contains("achtergrond", (string?)got["3"]["error"]);
        Assert.False(got.ContainsKey("1"));
        Assert.True(exec.BackgroundRunning);

        release.SetResult();
        for (int i = 0; i < 100 && !got.ContainsKey("1"); i++) await Task.Delay(20);
        Assert.Equal("klaar", (string?)got["1"]["result"]);
        Assert.False(exec.BackgroundRunning);

        Assert.Equal("NON_BLOCKING", (string?)r.Declarations("BLOCKING").First(d => (string?)d["name"] == "long")["behavior"]);
        Assert.Equal("BLOCKING", (string?)r.Declarations("BLOCKING").First(d => (string?)d["name"] == "click")["behavior"]);
    }
}
