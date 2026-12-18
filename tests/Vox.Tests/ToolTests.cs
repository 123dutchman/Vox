using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

public class KeyParserTests
{
    [Theory]
    [InlineData("ctrl+t", new[] { 0x11 }, 'T')]
    [InlineData("Ctrl + Shift + Esc", new[] { 0x11, 0x10 }, 0x1B)]
    [InlineData("alt+tab", new[] { 0x12 }, 0x09)]
    [InlineData("win+d", new[] { 0x5B }, 'D')]
    [InlineData("win", new int[0], 0x5B)]
    [InlineData("ctrl+plus", new[] { 0x11 }, 0xBB)]
    [InlineData("ctrl++", new[] { 0x11 }, 0xBB)]
    [InlineData("f5", new int[0], 0x74)]
    public void Parses_combos(string text, int[] mods, int key)
    {
        var combo = KeyParser.ParseCombo(text, out var error);
        Assert.Null(error);
        Assert.NotNull(combo);
        Assert.Equal(mods, combo!.Modifiers);
        Assert.Equal(key, combo.Key);
    }

    [Theory]
    [InlineData("ctrl+a+b")]
    [InlineData("ctrl+bogus")]
    [InlineData("")]
    public void Rejects_bad_combos(string text) => Assert.Null(KeyParser.ParseCombo(text, out _));

    [Theory]
    [InlineData("enter", 0x0D)]
    [InlineData("PageDown", 0x22)]
    [InlineData("volume_up", 0xAF)]
    [InlineData("media_play_pause", 0xB3)]
    public void Parses_named_keys(string name, int vk)
    {
        Assert.True(KeyParser.TryParseKey(name, out int actual, out _));
        Assert.Equal(vk, actual);
    }

    [Fact]
    public void Arrow_and_navigation_keys_are_extended()
    {
        Assert.True(KeyParser.IsExtended(0x26)); // up
        Assert.True(KeyParser.IsExtended(0x2E)); // delete
        Assert.False(KeyParser.IsExtended('A'));
        Assert.False(KeyParser.IsExtended(0x0D)); // main enter
    }
}

public class MatchingTests
{
    private static readonly List<AppEntry> Apps =
    [
        new("Rekenmachine", "calc", AppKind.AppsFolder),
        new("Spotify", "spotify", AppKind.AppsFolder),
        new("Word", "word", AppKind.AppsFolder),
        new("WordPad", "wordpad", AppKind.AppsFolder),
        new("Microsoft Teams", "teams", AppKind.AppsFolder),
        new("Foto's", "photos", AppKind.AppsFolder),
        new("Adobe Photoshop 2025", "ps", AppKind.AppsFolder),
        new("Visual Studio Code", "code", AppKind.AppsFolder),
        new("Uninstall Spotify", "uninst", AppKind.Shortcut),
        new("Google Chrome", "chrome", AppKind.AppsFolder),
    ];

    [Theory]
    [InlineData("rekenmachine", "Rekenmachine")]
    [InlineData("spotify", "Spotify")]
    [InlineData("Word", "Word")]
    [InlineData("teams", "Microsoft Teams")]
    [InlineData("foto's", "Foto's")]
    [InlineData("fotos", "Foto's")]
    [InlineData("vs code", "Visual Studio Code")]
    [InlineData("chrome", "Google Chrome")]
    [InlineData("spotfy", "Spotify")] // typo / mis-transcription
    public void Finds_best_app(string query, string expected) =>
        Assert.Equal(expected, AppMatcher.Find(query, Apps).Best?.Name);

    [Fact]
    public void Returns_null_for_unknown_app() => Assert.Null(AppMatcher.Find("xyzzy", Apps).Best);

    [Fact]
    public void Window_scoring_prefers_process_then_title()
    {
        Assert.Equal(100, WindowManager.Score("outlook", "inbox - outlook", "outlook"));
        Assert.True(WindowManager.Score("kladblok", "naamloos - kladblok", "notepad") > 0);
        Assert.Equal(0, WindowManager.Score("excel", "naamloos - kladblok", "notepad"));
        Assert.Equal("fotos", WindowManager.Normalize("Foto’s"));
        Assert.Equal("cafe", WindowManager.Normalize("Café"));
    }
}

public class ToolExecutorTests
{
    private static ToolRegistry Registry(ConcurrentQueue<string> log, TimeSpan? slow = null)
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
                log.Enqueue("start " + n);
                await Task.Delay(slow ?? TimeSpan.FromMilliseconds(30), ct);
                log.Enqueue("end " + n);
                return ToolResult.Success("done " + n);
            },
        });
        return r;
    }

    private static FunctionCall Call(string id, string n) => new(id, "step", new JsonObject { ["n"] = n });

    [Fact]
    public async Task Runs_calls_sequentially_in_order_and_responds_once_each()
    {
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentQueue<(string Id, JsonObject R)>();
        using var exec = new ToolExecutor(Registry(log), () => new JsonObject { ["active_window"] = new JsonObject { ["title"] = "T" } });

        exec.Enqueue(Call("1", "a"), r => responses.Enqueue(("1", r)));
        exec.Enqueue(Call("2", "b"), r => responses.Enqueue(("2", r)));
        await WaitUntil(() => responses.Count == 2);

        Assert.Equal(["start a", "end a", "start b", "end b"], log);
        var first = responses.First(x => x.Id == "1").R;
        Assert.True((bool)first["ok"]!);
        Assert.Equal("done a", (string?)first["result"]);
        Assert.Equal("T", (string?)first["active_window"]!["title"]);
    }

    [Fact]
    public async Task Unknown_tool_fails_gracefully()
    {
        using var exec = new ToolExecutor(new ToolRegistry(), () => null);
        JsonObject? response = null;
        exec.Enqueue(new FunctionCall("x", "nope", new JsonObject()), r => response = r);
        await WaitUntil(() => response is not null);
        Assert.False((bool)response!["ok"]!);
    }

    [Fact]
    public async Task Emergency_stop_cancels_running_and_queued_calls_with_one_error_each()
    {
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentQueue<(string Id, JsonObject R)>();
        using var exec = new ToolExecutor(Registry(log, TimeSpan.FromSeconds(5)), () => null);
        exec.Enqueue(Call("1", "a"), r => responses.Enqueue(("1", r)));
        exec.Enqueue(Call("2", "b"), r => responses.Enqueue(("2", r)));
        await WaitUntil(() => log.Contains("start a"));

        exec.CancelAll("stop");
        await WaitUntil(() => !exec.IsBusy);
        await Task.Delay(100);

        Assert.Equal(2, responses.Count);
        Assert.All(responses, x => Assert.Equal("stop", (string?)x.R["error"]));
        Assert.DoesNotContain("start b", log);
    }

    [Fact]
    public async Task Server_cancellation_sends_no_response()
    {
        var log = new ConcurrentQueue<string>();
        var responses = new ConcurrentQueue<JsonObject>();
        using var exec = new ToolExecutor(Registry(log, TimeSpan.FromSeconds(5)), () => null);
        exec.Enqueue(Call("1", "a"), responses.Enqueue);
        await WaitUntil(() => log.Contains("start a"));
        exec.CancelFromServer(["1"]);
        await WaitUntil(() => !exec.IsBusy);
        await Task.Delay(100);
        Assert.Empty(responses);
    }

    [Fact]
    public void Declarations_have_uppercase_schema_and_behavior()
    {
        var r = new ToolRegistry();
        ComputerTools.Register(r, new AppLauncher(), () => Task.CompletedTask);
        var decls = r.Declarations("BLOCKING");
        Assert.Contains(decls, d => (string?)d["name"] == "open_app");
        Assert.Contains(decls, d => (string?)d["name"] == "type_text");
        foreach (var d in decls)
        {
            Assert.Equal("BLOCKING", (string?)d["behavior"]);
            Assert.False(string.IsNullOrWhiteSpace((string?)d["description"]));
            if (d["parameters"] is JsonObject p)
            {
                Assert.Equal("OBJECT", (string?)p["type"]);
                foreach (var prop in p["properties"]!.AsObject())
                    Assert.Matches("^(STRING|INTEGER|NUMBER|BOOLEAN)$", (string?)prop.Value!["type"]);
            }
        }
        Assert.DoesNotContain(r.Declarations(null), d => d.ContainsKey("behavior"));

        // The declarations must fit in a valid setup message.
        var setup = JsonNode.Parse(LiveProtocol.BuildSetup(new LiveSessionConfig { Model = "m", FunctionDeclarations = decls }))!;
        Assert.Equal(decls.Count, setup["setup"]!["tools"]![0]!["functionDeclarations"]!.AsArray().Count);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(10);
        }
    }
}

public class ExistingDocumentHeuristicTests
{
    [Theory]
    [InlineData("*Compo Settings.txt - Kladblok", "Kladblok", true)]
    [InlineData("rapport.docx - Word", "Word", true)]
    [InlineData("Naamloos - Kladblok", "Kladblok", false)]
    [InlineData("Kladblok", "Kladblok", false)]
    [InlineData("Document1 - Word", "Word", false)]
    [InlineData("Nieuw tabblad - Google Chrome", "Google Chrome", false)]
    public void Detects_existing_documents(string title, string app, bool expected) =>
        Assert.Equal(expected, AppLauncher.LooksLikeExistingDocument(title, app));
}
