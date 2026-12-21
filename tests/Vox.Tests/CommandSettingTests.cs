using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

// Makes a VoxSession, which sets the shared confirmation popup (ConfirmGate): not at the same time as ConfirmTests.
[Collection(ConfirmGateCollection.Name)]
public class CommandSettingTests
{
    private static readonly string[] Commands = ["open_app", "open_url", "focus_window", "seek_video"];

    [Fact]
    public async Task Shortcut_tools_are_marked_as_commands()
    {
        await using var session = new VoxSession(new VoxSettings(), "test");
        var tools = Tools(session);
        foreach (var name in Commands) { Assert.True(tools.TryGet(name, out var t)); Assert.True(t.IsCommand, name); }
        foreach (var name in new[] { "click_element", "type_text", "press_key", "hotkey", "click_at", "list_windows", "computer_use_task" })
        { Assert.True(tools.TryGet(name, out var t)); Assert.False(t.IsCommand, name); }
    }

    [Fact]
    public async Task Without_commands_the_model_only_gets_click_and_type_tools()
    {
        await using var session = new VoxSession(new VoxSettings(), "test");
        var tools = Tools(session);
        var off = new VoxSettings { AllowCommands = false };
        var on = new VoxSettings { AllowCommands = true };
        var namesOff = tools.Declarations("BLOCKING", t => VoxSession.ToolAllowed(off, t)).Select(d => (string?)d["name"]).ToList();
        var namesOn = tools.Declarations("BLOCKING", t => VoxSession.ToolAllowed(on, t)).Select(d => (string?)d["name"]).ToList();
        foreach (var c in Commands) { Assert.DoesNotContain(c, namesOff); Assert.Contains(c, namesOn); }
        Assert.Contains("click_element", namesOff);
        Assert.Contains("type_text", namesOff);
    }

    [Fact]
    public void Commands_are_off_by_default()
    {
        Assert.False(new VoxSettings().AllowCommands);
    }

    [Fact]
    public void The_guide_matches_the_setting()
    {
        var off = VoxSession.ControlGuide(new VoxSettings { AllowCommands = false });
        var on = VoxSession.ControlGuide(new VoxSettings { AllowCommands = true });
        foreach (var c in Commands) Assert.DoesNotContain(c, off);
        Assert.Contains("Alleen klikken en typen", off);
        Assert.Contains("open_url", on);
        Assert.Contains("seek_video", on);
        Assert.DoesNotContain("Alleen klikken en typen", on);
    }

    [Fact]
    public async Task A_command_the_model_calls_anyway_is_refused()
    {
        var r = new ToolRegistry();
        bool ran = false;
        r.Add(new ToolDefinition { Name = "open_app", Description = "d", IsCommand = true, RefreshScreen = false,
            Handler = (_, _) => { ran = true; return Task.FromResult(ToolResult.Success("open")); } });
        using var exec = new ToolExecutor(r, () => null) { Allowed = t => !t.IsCommand };
        var got = new ConcurrentDictionary<string, JsonObject>();
        exec.Enqueue(new FunctionCall("1", "open_app", new JsonObject()), x => got["1"] = x);
        for (int i = 0; i < 100 && got.IsEmpty; i++) await Task.Delay(20);
        Assert.False((bool)got["1"]["ok"]!);
        Assert.False(ran);
    }

    private static ToolRegistry Tools(VoxSession s) =>
        (ToolRegistry)typeof(VoxSession).GetField("_tools", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(s)!;
}

public class OnlyRequestsTests
{
    [Fact]
    public void Proactive_audio_and_the_guide_follow_the_setting()
    {
        var on = Vox.Gemini.LiveProtocol.BuildSetup(new Vox.Gemini.LiveSessionConfig { Model = "m", ProactiveAudio = true });
        var off = Vox.Gemini.LiveProtocol.BuildSetup(new Vox.Gemini.LiveSessionConfig { Model = "m" });
        Assert.Contains("\"proactivity\":{\"proactiveAudio\":true}", on);
        Assert.DoesNotContain("proactivity", off);
        Assert.True(new Vox.Core.VoxSettings().OnlyRespondToRequests);
    }
}
