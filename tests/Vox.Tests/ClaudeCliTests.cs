using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Tools;

namespace Vox.Tests;

public class ClaudeCliTests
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
    public void The_cli_is_shielded_from_the_users_own_claude_code()
    {
        var args = ClaudeCli.Arguments("claude-opus-5-5", "p.txt", "m.json", webSearch: false, "low");
        string After(string flag) => args[args.IndexOf(flag) + 1];
        Assert.Equal("", After("--tools"));
        Assert.Equal("", After("--setting-sources"));
        Assert.Equal("dontAsk", After("--permission-mode"));
        Assert.Equal("mcp__vox", After("--allowedTools"));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--disable-slash-commands", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.Equal("p.txt", After("--system-prompt-file"));

        var search = ClaudeCli.Arguments("claude-opus-5-5", "p.txt", "m.json", webSearch: true, "low");
        Assert.Equal("WebSearch", search[search.IndexOf("--tools") + 1]);

        // Never an API key (that would bill the API), never the variables of a Claude Code session Vox runs in.
        var env = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = "x", ["CLAUDECODE"] = "1", ["CLAUDE_CODE_ENTRYPOINT"] = "y", ["PATH"] = "p" };
        ClaudeCli.Shield(env);
        Assert.Equal(["PATH"], env.Keys);
    }

    [Fact]
    public async Task The_tool_server_answers_only_with_the_token_and_returns_the_screenshot()
    {
        JsonObject? got = null;
        using var server = new VoxMcpServer(Declarations(), (name, args, ct) =>
        {
            got = new JsonObject { ["name"] = name, ["args"] = args };
            return Task.FromResult((new JsonObject { ["ok"] = true, ["result"] = "geklikt" }, (byte[]?)[1, 2, 3]));
        });
        using var http = new HttpClient();

        async Task<(HttpStatusCode, JsonNode?)> Post(object body, string? token)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, server.Url)
            {
                Content = new StringContent(JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(body))!.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await http.SendAsync(req);
            var text = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
        }

        var (status, _) = await Post(new { jsonrpc = "2.0", id = 1, method = "tools/list" }, "fout");
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        var (_, init) = await Post(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18" } }, server.Token);
        Assert.Equal("2025-06-18", (string?)init!["result"]!["protocolVersion"]);

        var (accepted, _) = await Post(new { jsonrpc = "2.0", method = "notifications/initialized" }, server.Token);
        Assert.Equal(HttpStatusCode.Accepted, accepted);

        var (_, list) = await Post(new { jsonrpc = "2.0", id = 2, method = "tools/list" }, server.Token);
        var tool = list!["result"]!["tools"]![0]!;
        Assert.Equal("click_at", (string?)tool["name"]);
        Assert.Equal("object", (string?)tool["inputSchema"]!["type"]);

        var (_, call) = await Post(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "click_at", arguments = new { x = 5, y = 6 } } }, server.Token);
        Assert.Equal("click_at", (string?)got!["name"]);
        Assert.Equal(5, (int)got["args"]!["x"]!);
        var content = call!["result"]!["content"]!.AsArray();
        Assert.Contains("geklikt", (string?)content[0]!["text"]);
        Assert.Equal("image", (string?)content[1]!["type"]);
        Assert.Equal(Convert.ToBase64String([1, 2, 3]), (string?)content[1]!["data"]);
        Assert.False((bool)call["result"]!["isError"]!);

        Assert.Contains(server.Token, server.ConfigJson());
        Assert.Contains(server.Url, server.ConfigJson());
        // The CLI must wait longer than the user may take to answer a popup (its own limit is 60 s).
        Assert.True((int)JsonNode.Parse(server.ConfigJson())!["mcpServers"]!["vox"]!["timeout"]! > (VoxSession.TakeOverTimeout + TimeSpan.FromMinutes(6)).TotalMilliseconds);
    }

    [Fact]
    public void Claude_uses_the_subscription_by_default()
    {
        var s = new VoxSettings();
        Assert.Equal(ClaudeAccess.Subscription, s.ClaudeAccess);
        Assert.Contains("claude auth login", ClaudeCliLiveConnection.Friendly("Not logged in · Please run /login"));
        Assert.Contains("mcp__vox__", ClaudeCliLiveConnection.Guide);
    }
}

public class ScreenSettleTests
{
    [Theory]
    [InlineData(500, null, 10000, null)]                 // nothing changed yet: keep looking
    [InlineData(2000, null, 10000, ScreenSettle.Outcome.NothingChanged)] // 2 s nothing: stop, not 10 s
    [InlineData(1000, null, 1000, ScreenSettle.Outcome.NothingChanged)]  // a short maximum is respected
    [InlineData(1200, 800L, 10000, null)]                // changed 400 ms ago: not calm yet
    [InlineData(1500, 800L, 10000, ScreenSettle.Outcome.Calm)]           // 700 ms calm after a change: done
    [InlineData(10000, 9900L, 10000, ScreenSettle.Outcome.KeptChanging)] // still changing at the maximum
    public void Waiting_stops_as_soon_as_the_screen_is_calm(long elapsed, long? lastChange, int max, ScreenSettle.Outcome? expected) =>
        Assert.Equal(expected, ScreenSettle.Decide(elapsed, lastChange, max));
}

public class ScreenSettleChangeTests
{
    [Theory]
    [InlineData(15, 3360, false)]  // animations, a spinner, the caret
    [InlineData(55, 3360, true)]   // a dialog or part of a page
    [InlineData(320, 3360, true)]  // a new page
    public void Small_animations_do_not_count_as_change(int changed, int cells, bool real) =>
        Assert.Equal(real, ScreenSettle.IsRealChange(changed, cells));
}

public class ProgramStartTests
{
    [Fact]
    public void A_program_started_through_start_counts_as_starting_until_its_window_is_there()
    {
        var before = ComputerTools.LastStart;
        try
        {
            ComputerTools.LastStart = ("Vox-testprogramma-dat-niet-bestaat", DateTime.UtcNow);
            Assert.True(ComputerTools.ProgramStarting());
            ComputerTools.LastStart = ("Vox-testprogramma-dat-niet-bestaat", DateTime.UtcNow.AddMinutes(-2));
            Assert.False(ComputerTools.ProgramStarting());
            Assert.Null(Vox.Automation.WindowManager.FindOpen("Vox-testprogramma-dat-niet-bestaat"));
        }
        finally { ComputerTools.LastStart = before; }
    }
}

public class OpenProgramRecognitionTests
{
    [Fact]
    public void An_open_edge_window_is_recognised_despite_its_invisible_character()
    {
        // Edge writes "Microsoft\u200B Edge" in its title; the process is msedge.
        var title = Vox.Automation.WindowManager.Normalize("Manage deployment token - Microsoft Azure - Work - Microsoft\u200B Edge");
        Assert.EndsWith("microsoft edge", title);
        Assert.True(Vox.Automation.WindowManager.Score("edge", title, "msedge") >= 80);
        Assert.True(Vox.Automation.WindowManager.Score("code", "readme.md - vox - visual studio code", "code") >= 80);
        // A web page that only mentions a program is not that program.
        Assert.True(Vox.Automation.WindowManager.IsProgram("edge", title, "msedge"));
        Assert.True(Vox.Automation.WindowManager.IsProgram("photoshop", "untitled-1 @ 66,7% (rgb/8) - adobe photoshop 2026", "photoshop"));
        Assert.False(Vox.Automation.WindowManager.IsProgram("photoshop", "photoshop tips - google chrome", "chrome"));
        Assert.False(Vox.Automation.WindowManager.IsProgram("edge", "knowledge base", "winword"));
    }
}
