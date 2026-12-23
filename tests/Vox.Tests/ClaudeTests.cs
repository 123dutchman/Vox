using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Anthropic;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

public class ClaudeTests
{
    private static List<JsonObject> Declarations() =>
    [
        new JsonObject
        {
            ["name"] = "click_at",
            ["description"] = "Klik",
            ["parameters"] = ToolRegistry.Schema(("x", "INTEGER", "x", true), ("y", "INTEGER", "y", true)),
        },
    ];

    [Fact]
    public void Vox_functions_become_claude_tools_and_search_only_when_allowed()
    {
        var with = ClaudeChat.Tools(Declarations(), webSearch: true);
        var without = ClaudeChat.Tools(Declarations(), webSearch: false);
        Assert.Equal(2, with.Count);
        Assert.Single(without);
        var json = System.Text.Json.JsonSerializer.Serialize(without[0]);
        Assert.Contains("\"click_at\"", json);
        Assert.Contains("\"integer\"", json);
        Assert.Contains("web_search", System.Text.Json.JsonSerializer.Serialize(with[1]));
    }

    [Theory]
    [InlineData("claude-opus-5-6", true)]
    [InlineData("claude-opus-5-5", true)]
    [InlineData("claude-sonnet-5-6", true)]
    [InlineData("claude-sonnet-5-5", true)]
    [InlineData("claude-haiku-5-5", false)] // Haiku has no server-side refusal fallback
    public void The_refusal_fallback_is_only_asked_where_the_model_has_one(string model, bool fallback)
    {
        var chat = new ClaudeChat(new AnthropicClient { ApiKey = "test" }, model, "s", Declarations(), false);
        var json = System.Text.Json.JsonSerializer.Serialize(chat.BuildRequest());
        Assert.Equal(fallback, json.Contains("\"fallbacks\""));
        Assert.Contains("\"low\"", json);           // effort low: quick steps
        Assert.Contains("\"cache_control\"", json); // the conversation is cached
    }

    [Theory]
    [InlineData(AiProvider.Claude, AiProvider.Claude, "click_at", true)]
    [InlineData(AiProvider.Claude, AiProvider.Claude, "computer_use_task", false)]
    [InlineData(AiProvider.Gemini, AiProvider.Claude, "click_at", false)]
    [InlineData(AiProvider.Gemini, AiProvider.Claude, "computer_use_task", true)]
    [InlineData(AiProvider.Claude, AiProvider.ChatGpt, "computer_use_task", true)]
    public void Tools_follow_who_operates_the_computer(AiProvider input, AiProvider control, string tool, bool expected)
    {
        var s = new VoxSettings { InputProvider = input, ControlProvider = control, EnableComputerControl = true };
        var def = new ToolDefinition { Name = tool, Description = "d", Handler = (_, _) => Task.FromResult(ToolResult.Success("")) };
        Assert.Equal(expected, VoxSession.ToolAllowed(s, def));
    }

    [Fact]
    public void Settings_for_claude()
    {
        var s = new VoxSettings { InputProvider = AiProvider.Claude, ControlProvider = AiProvider.Claude };
        Assert.False(s.NeedsGeminiKey);
        Assert.True(s.UsesClaude);
        Assert.Equal(ClaudeChat.DefaultModel, s.ClaudeModel);
        Assert.Equal(1280, VoxSession.VisionMaxSide(new VoxSettings { ControlProvider = AiProvider.Claude, VisionMaxSize = 1920 }));
        Assert.Contains("dat doet Claude", VoxSession.ControlGuide(new VoxSettings { ControlProvider = AiProvider.Claude, EnableComputerControl = true }));
        Assert.Equal(AiProvider.Claude, new VoxSettings { ControlProvider = AiProvider.Claude }.Clone().ControlProvider);
    }

    [Fact]
    public void Errors_are_explained()
    {
        Assert.Contains("tegoed", ClaudeErrors.Describe(new Exception("Your credit balance is too low")));
        Assert.Contains("API-sleutel", ClaudeErrors.Describe(new Exception("401 authentication_error")));
    }

    // ------------------------------------------------------------------ the whole tool round, against a local test server

    [Fact]
    public async Task A_tool_call_round_goes_back_with_its_result_and_screenshot()
    {
        using var server = new FakeAnthropic(
            """{"id":"m1","type":"message","role":"assistant","model":"claude-opus-5-5","content":[{"type":"text","text":"Ik klik."},{"type":"tool_use","id":"toolu_1","name":"click_at","input":{"x":10,"y":20}}],"stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":12,"output_tokens":5,"cache_read_input_tokens":3,"cache_creation_input_tokens":0}}""",
            """{"id":"m2","type":"message","role":"assistant","model":"claude-opus-5-5","content":[{"type":"text","text":"Klaar."}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":20,"output_tokens":2,"cache_read_input_tokens":15,"cache_creation_input_tokens":0}}""");
        ClaudeChat.ClientOverride = () => new AnthropicClient { ApiKey = "test", BaseUrl = server.Url, MaxRetries = 0 };
        try
        {
            await using var conn = new ClaudeLiveConnection("test", "claude-opus-5-5", () => false);
            var events = new ConcurrentQueue<LiveEvent>();
            var done = new TaskCompletionSource();
            conn.EventReceived += ev =>
            {
                events.Enqueue(ev);
                if (ev is ToolCallEvent call)
                    foreach (var c in call.Calls)
                        conn.SendToolResponse(c.Id, c.Name, new JsonObject { ["ok"] = true, ["result"] = "geklikt" }, null, [1, 2, 3]);
                if (ev is TurnCompleteEvent) done.TrySetResult();
            };
            await conn.ConnectAsync("", new LiveSessionConfig { Model = "claude-opus-5-5", SystemInstruction = "Je bent Vox.", FunctionDeclarations = Declarations() }, TimeSpan.FromSeconds(10));
            conn.SendImage([9, 9, 9]);
            conn.SendText("klik op de knop");
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var call = Assert.Single(events.OfType<ToolCallEvent>()).Calls.Single();
            Assert.Equal(("toolu_1", "click_at", 10), (call.Id, call.Name, (int)call.Args["x"]!));
            Assert.Equal("Ik klik. Klaar.", string.Concat(events.OfType<ModelTextEvent>().Select(e => e.Text)).Trim());

            Assert.Equal(2, server.Requests.Count);
            var first = JsonNode.Parse(server.Requests[0])!;
            var second = JsonNode.Parse(server.Requests[1])!;
            // The request went in with the screenshot first.
            Assert.Equal("image", (string?)first["messages"]![0]!["content"]![0]!["type"]);
            // The second step re-sends the conversation: request, Claude's answer unchanged, then the tool result with the image.
            var messages = second["messages"]!.AsArray();
            Assert.Equal(3, messages.Count);
            Assert.Equal("tool_use", (string?)messages[1]!["content"]![1]!["type"]);
            var result = messages[2]!["content"]![0]!;
            Assert.Equal(("tool_result", "toolu_1"), ((string?)result["type"], (string?)result["tool_use_id"]));
            Assert.Equal("image", (string?)result["content"]![1]!["type"]);
            Assert.Contains("server-side-fallback", server.Betas[0]);
        }
        finally { ClaudeChat.ClientOverride = null; }
    }

    [Fact]
    public async Task The_executor_runs_the_steps_and_reports_back()
    {
        using var server = new FakeAnthropic(
            """{"id":"m1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"tool_use","id":"t1","name":"click_at","input":{"x":1,"y":2}},{"type":"tool_use","id":"t2","name":"click_at","input":{"x":3,"y":4}}],"stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":5,"output_tokens":5}}""",
            """{"id":"m2","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"text","text":"BEVESTIGING: Mag ik de mail versturen?"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":5,"output_tokens":5}}""");
        var clicks = new ConcurrentQueue<string>();
        var registry = new ToolRegistry();
        registry.Add(new ToolDefinition
        {
            Name = "click_at",
            Description = "Klik",
            Parameters = ToolRegistry.Schema(("x", "INTEGER", "x", true), ("y", "INTEGER", "y", true)),
            RefreshScreen = false,
            Handler = (a, _) => { clicks.Enqueue($"{a["x"]},{a["y"]}"); return Task.FromResult(ToolResult.Success("geklikt")); },
        });
        var chat = new ClaudeChat(new AnthropicClient { ApiKey = "test", BaseUrl = server.Url, MaxRetries = 0 }, "claude-haiku-5-5", "s", registry.Declarations(null), false);
        using var agent = new ClaudeComputerUseAgent(chat, new ToolExecutor(registry, () => null), _ => Task.FromResult<byte[]?>([7]));

        var result = await agent.StartAsync("verstuur de mail", CancellationToken.None);

        Assert.Equal(["1,2", "3,4"], clicks.ToArray());
        Assert.Equal(Vox.Core.ComputerUse.ComputerUseOutcome.NeedsConfirmation, result.Outcome);
        Assert.Equal("Mag ik de mail versturen?", result.Message);
        Assert.True(agent.IsPaused);
        Assert.Equal(2, result.Steps);
        // Both results go back in one message, in order.
        var results = JsonNode.Parse(server.Requests[1])!["messages"]![2]!["content"]!.AsArray();
        Assert.Equal(["t1", "t2"], results.Select(r => (string?)r!["tool_use_id"]).ToArray());
        Assert.Equal("", server.Betas[0]); // Haiku: no fallback beta
    }

    /// <summary>A minimal stand-in for the Anthropic API on localhost: model lookup and canned message replies.</summary>
    private sealed class FakeAnthropic : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Queue<string> _replies;
        public List<string> Requests { get; } = [];
        public List<string> Betas { get; } = [];
        public string Url { get; }

        public FakeAnthropic(params string[] replies)
        {
            _replies = new Queue<string>(replies);
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                string body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                string reply;
                if (ctx.Request.HttpMethod == "GET")
                    reply = """{"type":"model","id":"claude-opus-5-5","display_name":"Claude Opus 5.5","created_at":"2026-01-01T00:00:00Z"}""";
                else
                {
                    lock (Requests) { Requests.Add(body); Betas.Add(ctx.Request.Headers["anthropic-beta"] ?? ""); }
                    lock (_replies) reply = _replies.Count > 0 ? _replies.Dequeue() : "{}";
                }
                var bytes = Encoding.UTF8.GetBytes(reply);
                ctx.Response.ContentType = "application/json";
                ctx.Response.Headers["request-id"] = "req_test";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
