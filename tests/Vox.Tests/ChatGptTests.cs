using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.ChatGpt;
using Vox.Core.Tools;

namespace Vox.Tests;

public class ChatGptTests
{
    [Fact]
    public void Gemini_schemas_become_json_schema()
    {
        var gemini = ToolRegistry.Schema(("x", "INTEGER", "x", true), ("keys", "STRING", "k", false));
        var tools = CodexAppServer.DynamicTools([new JsonObject { ["name"] = "click_at", ["description"] = "Klik", ["parameters"] = gemini }]);
        var schema = tools[0]!["inputSchema"]!;
        Assert.Equal("function", (string?)tools[0]!["type"]);
        Assert.Equal("object", (string?)schema["type"]);
        Assert.Equal("integer", (string?)schema["properties"]!["x"]!["type"]);
        Assert.Equal("string", (string?)schema["properties"]!["keys"]!["type"]);
        Assert.Equal("x", (string?)schema["required"]![0]);
    }

    [Fact]
    public void Tool_results_carry_text_and_success()
    {
        // The screenshot does not go in the tool result (the model never sees it there) but as steer input beside it.
        var ok = CodexAppServer.ToolResult(new JsonObject { ["ok"] = true, ["result"] = "Geklikt." });
        Assert.True((bool)ok["success"]!);
        Assert.Single(ok["contentItems"]!.AsArray());
        Assert.Equal("inputText", (string?)ok["contentItems"]![0]!["type"]);
        var fail = CodexAppServer.ToolResult(new JsonObject { ["ok"] = false, ["error"] = "Nee." });
        Assert.False((bool)fail["success"]!);
        Assert.Single(fail["contentItems"]!.AsArray());
    }

    [Fact]
    public void Recordings_are_wav()
    {
        var wav = CodexAppServer.Wav(new byte[3200], 16000);
        Assert.Equal(44 + 3200, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
    }

    [Fact]
    public void Speech_is_resampled_to_24k()
    {
        var wav = CodexAppServer.Wav(new byte[16000 * 2], 16000); // 1 s
        Assert.Equal(24000 * 2, Vox.Audio.WindowsSpeech.ToPcm24k(wav).Length);
    }

    [Theory]
    [InlineData("-", true)]
    [InlineData(" – ", true)]
    [InlineData("", true)]
    [InlineData("Oké, ik open Paint.", false)]
    public void A_dash_means_not_for_vox(string reply, bool silent) => Assert.Equal(silent, CodexLiveConnection.IsSilent(reply));

    [Theory]
    [InlineData("Ik open Paint. Daarna", 14)]
    [InlineData("Klaar! Wat nu? Nog", 14)]
    [InlineData("Geen einde", 0)]
    public void Sentences_are_spoken_as_soon_as_they_end(string text, int cut) => Assert.Equal(cut, CodexLiveConnection.LastSentenceEnd(text));

    [Fact]
    public void The_voice_detector_cuts_at_a_pause()
    {
        var vad = new CodexLiveConnection.VoiceDetector { SilenceMs = 600 };
        Assert.Equal(0, CodexLiveConnection.VoiceDetector.Rms(new byte[640]));
        var loud = new byte[640];
        for (int i = 0; i < 320; i++) { short s = (short)(i % 2 == 0 ? 8000 : -8000); loud[2 * i] = (byte)s; loud[2 * i + 1] = (byte)(s >> 8); }
        Assert.True(CodexLiveConnection.VoiceDetector.Rms(loud) > 7000);
    }

    [Theory]
    [InlineData(AiProvider.Gemini, AiProvider.Gemini, "click_at", true)]
    [InlineData(AiProvider.Gemini, AiProvider.Gemini, "computer_use_task", true)]
    [InlineData(AiProvider.Gemini, AiProvider.ChatGpt, "click_at", false)]
    [InlineData(AiProvider.Gemini, AiProvider.ChatGpt, "computer_use_task", true)]
    [InlineData(AiProvider.Gemini, AiProvider.ChatGpt, "look_at_screen", true)]
    [InlineData(AiProvider.ChatGpt, AiProvider.ChatGpt, "click_at", true)]
    [InlineData(AiProvider.ChatGpt, AiProvider.ChatGpt, "computer_use_task", false)]
    [InlineData(AiProvider.ChatGpt, AiProvider.Gemini, "type_text", false)]
    [InlineData(AiProvider.ChatGpt, AiProvider.Gemini, "computer_use_task", true)]
    public void Tools_follow_who_operates_the_computer(AiProvider input, AiProvider control, string tool, bool expected)
    {
        var s = new VoxSettings { InputProvider = input, ControlProvider = control, EnableComputerControl = true };
        var def = new ToolDefinition { Name = tool, Description = "d", Handler = (_, _) => Task.FromResult(ToolResult.Success("")) };
        Assert.Equal(expected, VoxSession.ToolAllowed(s, def));
    }

    [Fact]
    public void No_gemini_key_needed_when_chatgpt_does_everything()
    {
        Assert.False(new VoxSettings { InputProvider = AiProvider.ChatGpt, ControlProvider = AiProvider.ChatGpt }.NeedsGeminiKey);
        Assert.True(new VoxSettings { InputProvider = AiProvider.ChatGpt, ControlProvider = AiProvider.Gemini }.NeedsGeminiKey);
        Assert.Contains("computer_use_task", VoxSession.ControlGuide(new VoxSettings { ControlProvider = AiProvider.ChatGpt, EnableComputerControl = true }));
    }

    [Theory]
    [InlineData(AiProvider.Gemini, AiProvider.Gemini)]
    [InlineData(AiProvider.ChatGpt, AiProvider.ChatGpt)]
    [InlineData(AiProvider.Gemini, AiProvider.ChatGpt)]
    [InlineData(AiProvider.ChatGpt, AiProvider.Gemini)]
    public void The_guide_teaches_looking_things_up_instead_of_knowing_programs(AiProvider input, AiProvider control)
    {
        var on = new VoxSettings { InputProvider = input, ControlProvider = control, AllowWebSearch = true };
        var off = new VoxSettings { InputProvider = input, ControlProvider = control, AllowWebSearch = false };
        Assert.Contains("Opzoeken op internet", VoxSession.ControlGuide(on));
        Assert.DoesNotContain("Opzoeken op internet", VoxSession.ControlGuide(off));
        Assert.DoesNotContain("Opzoeken op internet", VoxSession.ControlGuide(on, webSearch: false));
        // Gemini Computer Use cannot search: the model that talks looks it up for it.
        Assert.Equal(input == AiProvider.ChatGpt && control == AiProvider.Gemini, VoxSession.ControlGuide(on).Contains("De uitvoerder kan zelf niets opzoeken"));
        foreach (var s in new[] { on, off })
            Assert.DoesNotContain("Photoshop", VoxSession.ControlGuide(s) + VoxSession.DirectGuide(s));
    }

    [Fact]
    public void Gemini_gets_google_search_only_when_allowed()
    {
        var with = JsonNode.Parse(Vox.Gemini.LiveProtocol.BuildSetup(new Vox.Gemini.LiveSessionConfig { Model = "m", WebSearch = true }))!;
        var without = JsonNode.Parse(Vox.Gemini.LiveProtocol.BuildSetup(new Vox.Gemini.LiveSessionConfig { Model = "m" }))!;
        Assert.NotNull(with["setup"]?["tools"]?[0]?["googleSearch"]);
        Assert.Null(without["setup"]?["tools"]);
    }

    [Fact]
    public void Web_search_is_on_by_default_and_survives_a_copy()
    {
        Assert.True(new VoxSettings().AllowWebSearch);
        Assert.False(new VoxSettings { AllowWebSearch = false }.Clone().AllowWebSearch);
    }

    [Fact]
    public void Codex_runs_in_its_own_folder_with_unused_features_off()
    {
        Assert.EndsWith(Path.Combine("Vox", "codex"), CodexAppServer.Home);
        var args = string.Join(" ", CodexAppServer.Arguments());
        foreach (var f in new[] { "shell_tool", "plugins", "multi_agent", "hooks", "computer_use", "browser_use" })
            Assert.Contains($"features.{f}=false", args);
        Assert.Contains("include_permissions_instructions=false", args);
        Assert.Contains("skills.include_instructions=false", args);
        Assert.Contains("web_search=\"disabled\"", args);
        // Codex offers Vox's own functions through code mode: off, and ChatGPT sees no tools at all (measured).
        Assert.DoesNotContain("code_mode_host", args);
    }

    [Theory]
    [InlineData(1, 10_000, false)]
    [InlineData(6, 10_000, true)]    // cache expired: the old conversation would cost full price
    [InlineData(1, 45_000, true)]    // too many old screenshots
    public void A_fresh_conversation_starts_when_the_old_one_is_cold_or_big(int idleMinutes, long tokens, bool fresh) =>
        Assert.Equal(fresh, CodexLiveConnection.NeedsFreshThread(TimeSpan.FromMinutes(idleMinutes), tokens));

    [Fact]
    public void Screenshots_for_chatgpt_are_at_most_1280_pixels()
    {
        var s = new VoxSettings { VisionMaxSize = 1920 };
        Assert.Equal(1920, VoxSession.VisionMaxSide(s));
        s.ControlProvider = AiProvider.ChatGpt;
        Assert.Equal(1280, VoxSession.VisionMaxSide(s));
        s.VisionMaxSize = 1024;
        Assert.Equal(1024, VoxSession.VisionMaxSide(s));
    }

    [Fact]
    public void The_drawing_guide_stays_short() =>
        Assert.True(DrawTools.Guide.Length < 2500, $"Tekengids is {DrawTools.Guide.Length} tekens: die gaat bij elke modelstap mee.");
}
