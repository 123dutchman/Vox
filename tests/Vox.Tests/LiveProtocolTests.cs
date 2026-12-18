using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vox.Gemini;

namespace Vox.Tests;

public class LiveProtocolTests
{
    [Fact]
    public void Setup_contains_model_vad_transcription_compression_and_resumption()
    {
        var json = LiveProtocol.BuildSetup(new LiveSessionConfig
        {
            Model = "gemini-live-1",
            SystemInstruction = "Wees kort.",
            Voice = "Kore",
            SilenceDurationMs = 450,
        });
        var setup = JsonNode.Parse(json)!["setup"]!;

        Assert.Equal("models/gemini-live-1", (string?)setup["model"]);
        Assert.Equal("AUDIO", (string?)setup["generationConfig"]!["responseModalities"]![0]);
        Assert.Equal("Kore", (string?)setup["generationConfig"]!["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]);
        Assert.Null(setup["generationConfig"]!["thinkingConfig"]); // default = lowest latency
        Assert.Equal(450, (int)setup["realtimeInputConfig"]!["automaticActivityDetection"]!["silenceDurationMs"]!);
        Assert.Equal("Wees kort.", (string?)setup["systemInstruction"]!["parts"]![0]!["text"]);
        Assert.NotNull(setup["inputAudioTranscription"]);
        Assert.NotNull(setup["outputAudioTranscription"]);
        Assert.NotNull(setup["contextWindowCompression"]!["slidingWindow"]);
        Assert.NotNull(setup["sessionResumption"]);
        Assert.Null(setup["sessionResumption"]!["handle"]);
        Assert.Null(setup["tools"]);
    }

    [Fact]
    public void Setup_keeps_models_prefix_and_passes_resumption_handle()
    {
        var json = LiveProtocol.BuildSetup(new LiveSessionConfig { Model = "models/x", ResumptionHandle = "abc" });
        var setup = JsonNode.Parse(json)!["setup"]!;
        Assert.Equal("models/x", (string?)setup["model"]);
        Assert.Equal("abc", (string?)setup["sessionResumption"]!["handle"]);
        Assert.Null(setup["generationConfig"]!["speechConfig"]);
    }

    [Fact]
    public void Audio_message_is_valid_json_with_base64_pcm()
    {
        var pcm = new byte[640];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (byte)i;
        var msg = LiveProtocol.BuildAudioMessage(pcm);
        using var doc = JsonDocument.Parse(msg);
        var audio = doc.RootElement.GetProperty("realtimeInput").GetProperty("audio");
        Assert.Equal("audio/pcm;rate=16000", audio.GetProperty("mimeType").GetString());
        Assert.Equal(pcm, audio.GetProperty("data").GetBytesFromBase64());
    }

    [Fact]
    public void Text_messages_have_expected_shape()
    {
        var rt = JsonNode.Parse(LiveProtocol.BuildRealtimeText("hallo \"wereld\""))!;
        Assert.Equal("hallo \"wereld\"", (string?)rt["realtimeInput"]!["text"]);

        var cc = JsonNode.Parse(LiveProtocol.BuildClientContentText("hoi"))!["clientContent"]!;
        Assert.True((bool)cc["turnComplete"]!);
        Assert.Equal("user", (string?)cc["turns"]![0]!["role"]);
        Assert.Equal("hoi", (string?)cc["turns"]![0]!["parts"]![0]!["text"]);

        Assert.Equal("{\"realtimeInput\":{\"audioStreamEnd\":true}}", LiveProtocol.BuildAudioStreamEnd());
    }

    [Fact]
    public void Parses_server_content_in_order()
    {
        var audio = Convert.ToBase64String([1, 2, 3, 4]);
        var json = $$$"""
        {"serverContent":{
            "inputTranscription":{"text":"open kladblok"},
            "modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"{{{audio}}}"}},{"text":"denk","thought":true}]},
            "outputTranscription":{"text":"Oké"},
            "generationComplete":true,
            "turnComplete":true}}
        """;
        var events = LiveProtocol.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Collection(events,
            e => Assert.Equal("open kladblok", Assert.IsType<InputTranscriptEvent>(e).Text),
            e => Assert.Equal(new byte[] { 1, 2, 3, 4 }, Assert.IsType<AudioChunkEvent>(e).Pcm),
            e => Assert.Equal("Oké", Assert.IsType<OutputTranscriptEvent>(e).Text),
            e => Assert.IsType<GenerationCompleteEvent>(e),
            e => Assert.IsType<TurnCompleteEvent>(e));
    }

    [Fact]
    public void Parses_setup_interrupt_tools_goaway_and_resumption()
    {
        Assert.IsType<SetupCompleteEvent>(Assert.Single(LiveProtocol.Parse("""{"setupComplete":{}}"""u8)));
        Assert.IsType<InterruptedEvent>(Assert.Single(LiveProtocol.Parse("""{"serverContent":{"interrupted":true}}"""u8)));

        var tc = Assert.IsType<ToolCallEvent>(Assert.Single(LiveProtocol.Parse(
            """{"toolCall":{"functionCalls":[{"id":"1","name":"open_app","args":{"name":"notepad"}}]}}"""u8)));
        Assert.Equal("open_app", tc.Calls[0].Name);
        Assert.Equal("notepad", (string?)tc.Calls[0].Args["name"]);

        var cancel = Assert.IsType<ToolCallCancellationEvent>(Assert.Single(LiveProtocol.Parse(
            """{"toolCallCancellation":{"ids":["1","2"]}}"""u8)));
        Assert.Equal(["1", "2"], cancel.Ids);

        Assert.Equal("50s", Assert.IsType<GoAwayEvent>(Assert.Single(LiveProtocol.Parse("""{"goAway":{"timeLeft":"50s"}}"""u8))).TimeLeft);

        var ru = Assert.IsType<ResumptionUpdateEvent>(Assert.Single(LiveProtocol.Parse(
            """{"sessionResumptionUpdate":{"newHandle":"h1","resumable":true}}"""u8)));
        Assert.Equal("h1", ru.NewHandle);
        Assert.True(ru.Resumable);
    }

    [Fact]
    public void Tool_response_has_id_name_response_and_scheduling()
    {
        var json = LiveProtocol.BuildToolResponse("7", "open_app", new JsonObject { ["ok"] = true }, "SILENT");
        var fr = JsonNode.Parse(json)!["toolResponse"]!["functionResponses"]![0]!;
        Assert.Equal("7", (string?)fr["id"]);
        Assert.Equal("open_app", (string?)fr["name"]);
        Assert.True((bool)fr["response"]!["ok"]!);
        Assert.Equal("SILENT", (string?)fr["scheduling"]);
    }
}
