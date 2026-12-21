using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vox.Gemini;

/// <summary>Configuration for one Live session (sent in the first <c>setup</c> message).</summary>
public sealed record LiveSessionConfig
{
    /// <summary>Model id without the "models/" prefix, e.g. "gemini-live-1".</summary>
    public required string Model { get; init; }
    public string? SystemInstruction { get; init; }
    /// <summary>Prebuilt voice name; null/empty means the model default.</summary>
    public string? Voice { get; init; }
    /// <summary>Thinking level (minimal/low/medium/high); null keeps the default (lowest latency).</summary>
    public string? ThinkingLevel { get; init; }
    /// <summary>MEDIA_RESOLUTION_LOW / _MEDIUM / _HIGH for images; null = model default.</summary>
    public string? MediaResolution { get; init; }
    public int SilenceDurationMs { get; init; } = 500;
    public int PrefixPaddingMs { get; init; } = 20;
    /// <summary>START_SENSITIVITY_HIGH / START_SENSITIVITY_LOW, or null for the default.</summary>
    public string? StartSensitivity { get; init; }
    /// <summary>END_SENSITIVITY_HIGH / END_SENSITIVITY_LOW, or null for the default.</summary>
    public string? EndSensitivity { get; init; }
    /// <summary>START_OF_ACTIVITY_INTERRUPTS (default: talking cuts the model off) or NO_INTERRUPTION; null keeps the default.</summary>
    public string? ActivityHandling { get; init; }
    public bool InputTranscription { get; init; } = true;
    /// <summary>proactivity.proactiveAudio: the model may stay silent on input that is not meant for it (e.g. a conversation with a colleague).</summary>
    public bool ProactiveAudio { get; init; }
    public bool OutputTranscription { get; init; } = true;
    public bool ContextCompression { get; init; } = true;
    /// <summary>Resumption handle from a previous session, or null for a new one.</summary>
    public string? ResumptionHandle { get; init; }
    /// <summary>Function declarations (each a JSON object). Empty means no tools.</summary>
    public IReadOnlyList<JsonObject> FunctionDeclarations { get; init; } = [];
    /// <summary>The model may look things up on the web itself (Gemini: the built-in Google Search tool).</summary>
    public bool WebSearch { get; init; }
}

/// <summary>Builds client messages and parses server messages of the BidiGenerateContent protocol.</summary>
public static class LiveProtocol
{
    public const string Endpoint =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    public const string InputAudioMime = "audio/pcm;rate=16000";

    public static Uri BuildUri(string apiKey) => new($"{Endpoint}?key={Uri.EscapeDataString(apiKey)}");

    public static string BuildSetup(LiveSessionConfig c)
    {
        var generationConfig = new JsonObject
        {
            ["responseModalities"] = new JsonArray("AUDIO"),
        };
        if (!string.IsNullOrWhiteSpace(c.Voice))
        {
            generationConfig["speechConfig"] = new JsonObject
            {
                ["voiceConfig"] = new JsonObject
                {
                    ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = c.Voice },
                },
            };
        }
        if (!string.IsNullOrWhiteSpace(c.MediaResolution))
            generationConfig["mediaResolution"] = c.MediaResolution;
        if (!string.IsNullOrWhiteSpace(c.ThinkingLevel))
        {
            generationConfig["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = c.ThinkingLevel };
        }

        var vad = new JsonObject
        {
            ["silenceDurationMs"] = c.SilenceDurationMs,
            ["prefixPaddingMs"] = c.PrefixPaddingMs,
        };
        if (!string.IsNullOrWhiteSpace(c.StartSensitivity)) vad["startOfSpeechSensitivity"] = c.StartSensitivity;
        if (!string.IsNullOrWhiteSpace(c.EndSensitivity)) vad["endOfSpeechSensitivity"] = c.EndSensitivity;

        var setup = new JsonObject
        {
            ["model"] = c.Model.StartsWith("models/", StringComparison.Ordinal) ? c.Model : "models/" + c.Model,
            ["generationConfig"] = generationConfig,
            ["realtimeInputConfig"] = new JsonObject { ["automaticActivityDetection"] = vad },
        };
        if (!string.IsNullOrWhiteSpace(c.ActivityHandling))
            setup["realtimeInputConfig"]!["activityHandling"] = c.ActivityHandling;

        if (!string.IsNullOrWhiteSpace(c.SystemInstruction))
        {
            setup["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = c.SystemInstruction }),
            };
        }
        if (c.InputTranscription) setup["inputAudioTranscription"] = new JsonObject();
        if (c.ProactiveAudio) setup["proactivity"] = new JsonObject { ["proactiveAudio"] = true };
        if (c.OutputTranscription) setup["outputAudioTranscription"] = new JsonObject();
        if (c.ContextCompression) setup["contextWindowCompression"] = new JsonObject { ["slidingWindow"] = new JsonObject() };

        var resumption = new JsonObject();
        if (!string.IsNullOrEmpty(c.ResumptionHandle)) resumption["handle"] = c.ResumptionHandle;
        setup["sessionResumption"] = resumption;

        var tools = new JsonArray();
        if (c.FunctionDeclarations.Count > 0)
        {
            var decls = new JsonArray();
            foreach (var d in c.FunctionDeclarations) decls.Add(d.DeepClone());
            tools.Add(new JsonObject { ["functionDeclarations"] = decls });
        }
        if (c.WebSearch) tools.Add(new JsonObject { ["googleSearch"] = new JsonObject() });
        if (tools.Count > 0) setup["tools"] = tools;

        return new JsonObject { ["setup"] = setup }.ToJsonString();
    }

    private static readonly byte[] AudioPrefix =
        Encoding.UTF8.GetBytes("{\"realtimeInput\":{\"audio\":{\"mimeType\":\"" + InputAudioMime + "\",\"data\":\"");
    private static readonly byte[] AudioSuffix = Encoding.UTF8.GetBytes("\"}}}");

    /// <summary>
    /// Builds a realtimeInput audio message as UTF-8 bytes without intermediate strings
    /// (this is the hot path: ~25-50 messages per second).
    /// </summary>
    public static byte[] BuildAudioMessage(ReadOnlySpan<byte> pcm16k)
    {
        int b64Len = Base64.GetMaxEncodedToUtf8Length(pcm16k.Length);
        var result = new byte[AudioPrefix.Length + b64Len + AudioSuffix.Length];
        AudioPrefix.CopyTo(result, 0);
        var status = Base64.EncodeToUtf8(pcm16k, result.AsSpan(AudioPrefix.Length), out _, out int written);
        if (status != OperationStatus.Done) throw new InvalidOperationException("Base64 encoding failed");
        AudioSuffix.CopyTo(result, AudioPrefix.Length + written);
        return result.Length == AudioPrefix.Length + written + AudioSuffix.Length
            ? result
            : result.AsSpan(0, AudioPrefix.Length + written + AudioSuffix.Length).ToArray();
    }

    public static string BuildAudioStreamEnd() => "{\"realtimeInput\":{\"audioStreamEnd\":true}}";

    public static string BuildRealtimeText(string text) =>
        new JsonObject { ["realtimeInput"] = new JsonObject { ["text"] = text } }.ToJsonString();

    public static string BuildClientContentText(string text) =>
        new JsonObject
        {
            ["clientContent"] = new JsonObject
            {
                ["turns"] = new JsonArray(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray(new JsonObject { ["text"] = text }),
                }),
                ["turnComplete"] = true,
            },
        }.ToJsonString();

    public static string BuildImageMessage(ReadOnlySpan<byte> jpeg) =>
        new JsonObject
        {
            ["realtimeInput"] = new JsonObject
            {
                ["video"] = new JsonObject { ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(jpeg) },
            },
        }.ToJsonString();

    /// <param name="scheduling">INTERRUPT, WHEN_IDLE or SILENT; null to omit.</param>
    /// <param name="image">Optional JPEG attached to the response (multimodal function response). The model
    /// does look at this image before continuing, unlike a realtime video frame sent mid-turn.</param>
    public static string BuildToolResponse(string id, string name, JsonObject response, string? scheduling = null, byte[]? image = null)
    {
        var fr = new JsonObject { ["id"] = id, ["name"] = name, ["response"] = response };
        if (scheduling is not null) fr["scheduling"] = scheduling;
        if (image is not null)
            fr["parts"] = new JsonArray(new JsonObject
            {
                ["inlineData"] = new JsonObject { ["mimeType"] = "image/jpeg", ["data"] = Convert.ToBase64String(image) },
            });
        return new JsonObject
        {
            ["toolResponse"] = new JsonObject { ["functionResponses"] = new JsonArray(fr) },
        }.ToJsonString();
    }

    /// <summary>Parses one complete server message (UTF-8 JSON) into zero or more events, in order.</summary>
    public static List<LiveEvent> Parse(ReadOnlySpan<byte> utf8Json)
    {
        var events = new List<LiveEvent>(2);
        var reader = new Utf8JsonReader(utf8Json);
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return events;

        if (root.TryGetProperty("setupComplete", out _)) events.Add(new SetupCompleteEvent());

        if (root.TryGetProperty("serverContent", out var sc))
        {
            if (sc.TryGetProperty("interrupted", out var intr) && intr.ValueKind == JsonValueKind.True)
                events.Add(new InterruptedEvent());

            if (sc.TryGetProperty("inputTranscription", out var it) && it.TryGetProperty("text", out var itText)
                && itText.GetString() is { Length: > 0 } inText)
                events.Add(new InputTranscriptEvent(inText));

            if (sc.TryGetProperty("modelTurn", out var mt) && mt.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("inlineData", out var inline) && inline.TryGetProperty("data", out var data))
                    {
                        var mime = inline.TryGetProperty("mimeType", out var m) ? m.GetString() : null;
                        if (mime is null || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                            events.Add(new AudioChunkEvent(data.GetBytesFromBase64()));
                    }
                    else if (part.TryGetProperty("text", out var t) && t.GetString() is { Length: > 0 } txt
                             && !(part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True))
                    {
                        events.Add(new ModelTextEvent(txt));
                    }
                }
            }

            if (sc.TryGetProperty("outputTranscription", out var ot) && ot.TryGetProperty("text", out var otText)
                && otText.GetString() is { Length: > 0 } outText)
                events.Add(new OutputTranscriptEvent(outText));

            if (sc.TryGetProperty("generationComplete", out var gc) && gc.ValueKind == JsonValueKind.True)
                events.Add(new GenerationCompleteEvent());
            if (sc.TryGetProperty("turnComplete", out var tc) && tc.ValueKind == JsonValueKind.True)
                events.Add(new TurnCompleteEvent());
        }

        if (root.TryGetProperty("toolCall", out var toolCall) && toolCall.TryGetProperty("functionCalls", out var fcs)
            && fcs.ValueKind == JsonValueKind.Array)
        {
            var calls = new List<FunctionCall>();
            foreach (var fc in fcs.EnumerateArray())
            {
                var id = fc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var args = fc.TryGetProperty("args", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                    ? JsonNode.Parse(aEl.GetRawText())!.AsObject()
                    : new JsonObject();
                calls.Add(new FunctionCall(id, name, args));
            }
            events.Add(new ToolCallEvent(calls));
        }

        if (root.TryGetProperty("toolCallCancellation", out var tcc) && tcc.TryGetProperty("ids", out var ids)
            && ids.ValueKind == JsonValueKind.Array)
        {
            events.Add(new ToolCallCancellationEvent(ids.EnumerateArray().Select(i => i.GetString() ?? "").ToList()));
        }

        if (root.TryGetProperty("goAway", out var ga))
            events.Add(new GoAwayEvent(ga.TryGetProperty("timeLeft", out var tl) ? tl.ToString() : null));

        if (root.TryGetProperty("sessionResumptionUpdate", out var sru))
        {
            var handle = sru.TryGetProperty("newHandle", out var h) ? h.GetString() : null;
            var resumable = sru.TryGetProperty("resumable", out var r) && r.ValueKind == JsonValueKind.True;
            events.Add(new ResumptionUpdateEvent(handle, resumable));
        }

        if (root.TryGetProperty("usageMetadata", out var um) && um.TryGetProperty("totalTokenCount", out var ttc)
            && ttc.TryGetInt32(out var total))
            events.Add(new UsageEvent(total));

        return events;
    }
}
