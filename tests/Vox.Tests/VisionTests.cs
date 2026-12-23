using System.Collections.Concurrent;
using System.Drawing;
using System.Text.Json.Nodes;
using Vox.Core.Tools;
using Vox.Gemini;
using Vox.Vision;

namespace Vox.Tests;

[Collection("freshness")] // runs tools through the executor, which changes ScreenFreshness
public class VisionTests
{
    private static byte[] Frame(int w, int h, Action<byte[]>? paint = null)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 240; px[i + 1] = 240; px[i + 2] = 240; }
        paint?.Invoke(px);
        return px;
    }

    private static void Rect(byte[] px, int w, int x0, int y0, int x1, int y1, byte v)
    {
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++) { int i = (y * w + x) * 4; px[i] = px[i + 1] = px[i + 2] = v; }
    }

    [Fact]
    public void Fingerprint_ignores_caret_but_sees_new_content()
    {
        const int w = 1920, h = 804;
        var a = FrameFingerprint.From(Frame(w, h), w, h);
        var same = FrameFingerprint.From(Frame(w, h), w, h);
        var caret = FrameFingerprint.From(Frame(w, h, p => Rect(p, w, 500, 300, 502, 318, 0)), w, h); // 2x18 px caret
        var dialog = FrameFingerprint.From(Frame(w, h, p => Rect(p, w, 600, 250, 1300, 600, 40)), w, h);
        var textLine = FrameFingerprint.From(Frame(w, h, p => { for (int x = 100; x < 400; x += 6) Rect(p, w, x, 100, x + 3, 112, 20); }), w, h);

        Assert.False(a.DiffersFrom(same));
        Assert.False(a.DiffersFrom(caret));
        Assert.True(a.DiffersFrom(dialog));
        Assert.True(a.DiffersFrom(textLine)); // a new line of text is a real change
        Assert.True(a.DiffersFrom(null));
    }

    [Theory]
    [InlineData(3440, 1440, 1920, 1920, 804)]
    [InlineData(1920, 1080, 1920, 1920, 1080)]
    [InlineData(1280, 720, 1920, 1280, 720)]
    [InlineData(1440, 2560, 1920, 1080, 1920)] // portrait monitor
    public void Target_size_keeps_aspect_ratio_and_never_upscales(int w, int h, int max, int ew, int eh) =>
        Assert.Equal(new Size(ew, eh), ScreenCapturer.TargetSize(new Size(w, h), max));

    [Fact]
    public void Tool_response_can_carry_an_image()
    {
        var json = JsonNode.Parse(LiveProtocol.BuildToolResponse("1", "open_app", new JsonObject { ["ok"] = true }, null, [1, 2, 3]))!;
        var fr = json["toolResponse"]!["functionResponses"]![0]!;
        Assert.Equal("image/jpeg", (string?)fr["parts"]![0]!["inlineData"]!["mimeType"]);
        Assert.Equal("AQID", (string?)fr["parts"]![0]!["inlineData"]!["data"]);
        var plain = JsonNode.Parse(LiveProtocol.BuildToolResponse("1", "x", new JsonObject()))!;
        Assert.Null(plain["toolResponse"]!["functionResponses"]![0]!["parts"]);
    }

    [Fact]
    public void Setup_includes_media_resolution_when_set()
    {
        var with = JsonNode.Parse(LiveProtocol.BuildSetup(new LiveSessionConfig { Model = "m", MediaResolution = "MEDIA_RESOLUTION_MEDIUM" }))!;
        Assert.Equal("MEDIA_RESOLUTION_MEDIUM", (string?)with["setup"]!["generationConfig"]!["mediaResolution"]);
        var without = JsonNode.Parse(LiveProtocol.BuildSetup(new LiveSessionConfig { Model = "m" }))!;
        Assert.Null(without["setup"]!["generationConfig"]!["mediaResolution"]);
    }

    [Fact]
    public async Task Executor_attaches_screen_after_actions_but_not_for_passive_tools()
    {
        var r = new ToolRegistry();
        r.Add(new ToolDefinition { Name = "act", Description = "d", Handler = (_, _) => Task.FromResult(ToolResult.Success("ok")) });
        r.Add(new ToolDefinition { Name = "passive", Description = "d", RefreshScreen = false, Handler = (_, _) => Task.FromResult(ToolResult.Success("ok")) });
        r.Add(new ToolDefinition { Name = "look", Description = "d", Handler = (_, _) => Task.FromResult(ToolResult.Success("ok") with { Image = [9] }) });
        int hookCalls = 0;
        using var exec = new ToolExecutor(r, () => null)
        {
            AfterTool = (_, _) => { Interlocked.Increment(ref hookCalls); return Task.FromResult<ToolScreen?>(new ToolScreen([7], "nieuw beeld")); },
        };
        var got = new ConcurrentDictionary<string, (JsonObject R, byte[]? Img)>();
        // one call per model round (a burst would only get a screenshot after its last step)
        foreach (var name in new[] { "act", "passive", "look" })
        {
            exec.Enqueue(new FunctionCall(name, name, new JsonObject()), (resp, img) => got[name] = (resp, img));
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!got.ContainsKey(name) && DateTime.UtcNow < until) await Task.Delay(10);
        }

        Assert.Equal([7], got["act"].Img);
        Assert.Equal("nieuw beeld", (string?)got["act"].R["screen"]);
        Assert.Null(got["passive"].Img);
        Assert.Equal([9], got["look"].Img);
        Assert.Equal(1, hookCalls);
    }

    [Fact]
    public async Task Look_at_screen_is_declared_and_respects_the_off_switch()
    {
        var r = new ToolRegistry();
        bool enabled = false;
        VisionTools.Register(r, () => enabled, _ => Task.FromResult<ScreenFrame?>(null));
        var visionOnly = r.Declarations("BLOCKING", t => t.Name == VisionTools.LookAtScreen);
        Assert.Single(visionOnly);
        Assert.True(r.TryGet(VisionTools.LookAtScreen, out var tool));
        var result = await tool.Handler(new JsonObject(), CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Contains("uit", result.Message);
    }
}
