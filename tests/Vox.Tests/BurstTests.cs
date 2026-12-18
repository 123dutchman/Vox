using System.Collections.Concurrent;
using System.Drawing;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

public class BurstTests
{
    private static ToolRegistry Registry(ConcurrentQueue<string> log)
    {
        var r = new ToolRegistry();
        r.Add(new ToolDefinition
        {
            Name = "step",
            Description = "test",
            Parameters = ToolRegistry.Schema(("n", "STRING", "n", true)),
            Handler = async (a, ct) =>
            {
                var n = ToolRegistry.Str(a, "n");
                log.Enqueue("run " + n);
                await Task.Delay(40, ct);
                return n.StartsWith("fail") ? ToolResult.Fail("kapot") : ToolResult.Success("ok " + n);
            },
        });
        return r;
    }

    private static FunctionCall Call(string id, string n) => new(id, "step", new JsonObject { ["n"] = n });

    private static async Task WaitUntil(Func<bool> cond)
    {
        for (int i = 0; i < 200 && !cond(); i++) await Task.Delay(20);
        Assert.True(cond());
    }

    [Fact]
    public async Task Only_the_last_step_of_a_burst_gets_a_screenshot()
    {
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentDictionary<string, (JsonObject R, byte[]? Img)>();
        int shots = 0;
        using var exec = new ToolExecutor(Registry(log), () => null)
        {
            AfterTool = (_, _) => { Interlocked.Increment(ref shots); return Task.FromResult<ToolScreen?>(new ToolScreen([1, 2, 3], "beeld", "[1] knop \"OK\"")); },
        };
        foreach (var (id, n) in new[] { ("1", "a"), ("2", "b"), ("3", "c") })
            exec.Enqueue(Call(id, n), (r, img) => responses[id] = (r, img));
        await WaitUntil(() => responses.Count == 3);

        Assert.Equal(1, shots);
        Assert.Null(responses["1"].Img);
        Assert.Null(responses["2"].Img);
        Assert.NotNull(responses["3"].Img);
        Assert.Contains("laatste stap", (string?)responses["1"].R["screen"]);
        Assert.Equal("[1] knop \"OK\"", (string?)responses["3"].R["ui_elements"]);
    }

    [Fact]
    public async Task A_failed_step_skips_the_rest_of_its_burst_but_not_later_calls()
    {
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentDictionary<string, JsonObject>();
        int shots = 0;
        using var exec = new ToolExecutor(Registry(log), () => null)
        {
            AfterTool = (_, _) => { Interlocked.Increment(ref shots); return Task.FromResult<ToolScreen?>(new ToolScreen(null, "beeld")); },
        };
        foreach (var (id, n) in new[] { ("1", "a"), ("2", "fail"), ("3", "c"), ("4", "d") })
            exec.Enqueue(Call(id, n), r => responses[id] = r);
        await WaitUntil(() => responses.Count == 4);

        Assert.Equal(["run a", "run fail"], log);
        Assert.False((bool)responses["2"]["ok"]!);
        Assert.Equal(1, shots); // the failed step shows the screen
        foreach (var id in new[] { "3", "4" })
        {
            Assert.False((bool)responses[id]["ok"]!);
            Assert.Contains("Overgeslagen", (string?)responses[id]["error"]);
            Assert.Contains("kapot", (string?)responses[id]["error"]);
        }

        // the model's next plan (after reading the failure, which takes a model far longer than the window) runs normally
        await Task.Delay(ToolExecutor.LateBurstWindow + TimeSpan.FromMilliseconds(150));
        exec.Enqueue(Call("5", "e"), r => responses["5"] = r);
        await WaitUntil(() => responses.ContainsKey("5"));
        Assert.True((bool)responses["5"]["ok"]!);
    }

    [Fact]
    public async Task A_step_of_the_same_plan_that_arrives_just_after_a_failure_is_skipped()
    {
        // ChatGPT (Codex) sends the steps of one plan as separate calls, ~150 ms apart: after "type_text" failed,
        // "wait_for" came in just after and waited 30 s for a program that was never started.
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentDictionary<string, JsonObject>();
        using var exec = new ToolExecutor(Registry(log), () => null);
        exec.Enqueue(Call("1", "fail"), r => responses["1"] = r);
        await WaitUntil(() => responses.ContainsKey("1"));
        await Task.Delay(100);
        exec.Enqueue(Call("2", "late"), r => responses["2"] = r);
        await WaitUntil(() => responses.ContainsKey("2"));

        Assert.Equal(["run fail"], log);
        Assert.Contains("Overgeslagen", (string?)responses["2"]["error"]);

        await Task.Delay(ToolExecutor.LateBurstWindow + TimeSpan.FromMilliseconds(150));
        exec.Enqueue(Call("3", "next"), r => responses["3"] = r);
        await WaitUntil(() => responses.ContainsKey("3"));
        Assert.True((bool)responses["3"]["ok"]!);
    }

    [Fact]
    public async Task A_call_after_a_success_is_never_skipped()
    {
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentDictionary<string, JsonObject>();
        using var exec = new ToolExecutor(Registry(log), () => null);
        exec.Enqueue(Call("1", "a"), r => responses["1"] = r);
        await WaitUntil(() => responses.ContainsKey("1"));
        exec.Enqueue(Call("2", "b"), r => responses["2"] = r);
        await WaitUntil(() => responses.ContainsKey("2"));
        Assert.True((bool)responses["2"]["ok"]!);
    }

    private static UiElement El(int type, Rectangle b) => new() { Id = 1, ControlType = type, Name = "x", Bounds = b };

    [Fact]
    public void Web_content_means_an_element_inside_a_document()
    {
        var doc = El(UiAutomation.Document, new Rectangle(0, 100, 1000, 800));
        var tab = El(UiAutomation.TabItem, new Rectangle(10, 10, 200, 30));
        var field = El(UiAutomation.Edit, new Rectangle(50, 200, 300, 30));
        Assert.False(UiAutomation.HasWebContent([tab]));
        Assert.False(UiAutomation.HasWebContent([doc, tab]));
        Assert.True(UiAutomation.HasWebContent([doc, tab, field]));
    }
}
