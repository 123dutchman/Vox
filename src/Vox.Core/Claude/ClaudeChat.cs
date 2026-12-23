using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Vox.Core.ChatGpt;

namespace Vox.Core.Claude;

/// <summary>A Claude model Vox offers, with its price per million input and output tokens (Anthropic API).</summary>
public sealed record ClaudeModelInfo(string Id, string Label, bool RefusalFallback);

/// <summary>A tool call from Claude: Vox runs it and answers with a result (and a screenshot).</summary>
public sealed record ClaudeToolCall(string Id, string Name, JsonObject Arguments);

/// <summary>What Claude answered in one step: text, tool calls, or both.</summary>
public sealed record ClaudeReply(string Text, IReadOnlyList<ClaudeToolCall> Calls, string StopReason);

/// <summary>
/// One Claude conversation over the Anthropic Messages API (beta endpoint, for the refusal fallback). Vox keeps the
/// conversation itself and sends it whole every step; a cache breakpoint on the last message makes the repeated part
/// cheap (cache reads cost a tenth). Every block Claude returns goes back unchanged, thinking included.
/// </summary>
public sealed class ClaudeChat
{
    public const string DefaultModel = "claude-opus-5-6";

    public static readonly ClaudeModelInfo[] Models =
    [
        new("claude-opus-5-6", "Claude Opus 5.6 — nieuwste en slimst ($4 / $20 per miljoen tokens)", true),
        new("claude-opus-5-5", "Claude Opus 5.5 — vorige versie ($4 / $20 per miljoen tokens)", true),
        new("claude-sonnet-5-6", "Claude Sonnet 5.6 — snel en goed ($2 / $10)", true),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5 — vorige versie ($2 / $10)", true),
        new("claude-haiku-5-5", "Claude Haiku 5.5 — snelst en goedkoopst ($0,10 / $0,50)", false),
    ];

    /// <summary>Anthropic's own fallback when the safety classifier declines a request (only for some models).</summary>
    internal const string FallbackBeta = "server-side-fallback-2026-07-01";

    private readonly AnthropicClient _client;
    private readonly List<BetaMessageParam> _messages = [];
    private readonly List<BetaToolUnion> _tools;
    private readonly string _system;

    public string Model { get; }
    /// <summary>"low" by default: Vox needs quick, short steps; every step of a task pays for the thinking again.</summary>
    public Effort Effort { get; init; } = Effort.Low;
    /// <summary>Size of the conversation at the last step (all input tokens, cached or not).</summary>
    public long ContextTokens { get; private set; }
    public int MessageCount => _messages.Count;
    /// <summary>For the log: "Claude-gesprek" or "Claude-besturing".</summary>
    public string LogName { get; init; } = "Claude";

    public event Action<string>? WebSearched;

    public ClaudeChat(AnthropicClient client, string? model, string system, IEnumerable<JsonObject> declarations, bool webSearch)
    {
        _client = client;
        Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        _system = system;
        _tools = Tools(declarations, webSearch);
    }

    /// <summary>A client with the key from the settings, or (without one) what the Anthropic library finds itself.</summary>
    public static AnthropicClient CreateClient(string? apiKey) => ClientOverride?.Invoke() ?? (
        string.IsNullOrWhiteSpace(apiKey) ? new AnthropicClient() : new AnthropicClient { ApiKey = apiKey.Trim() });

    /// <summary>For tests only: a client for a local test server.</summary>
    internal static Func<AnthropicClient>? ClientOverride { get; set; }

    /// <summary>Checks the key and the model without spending tokens.</summary>
    public static async Task<string> CheckAsync(AnthropicClient client, string? model, CancellationToken ct)
    {
        var info = await client.Models.Retrieve(string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim(), cancellationToken: ct).ConfigureAwait(false);
        return info.ID;
    }

    /// <summary>Forgets the conversation (a fresh start, e.g. after a long pause or an error).</summary>
    public void Reset()
    {
        _messages.Clear();
        ContextTokens = 0;
    }

    // ------------------------------------------------------------------ content

    public static BetaContentBlockParam Text(string text) => new BetaTextBlockParam { Text = text };

    public static BetaContentBlockParam Image(byte[] jpeg) => new BetaImageBlockParam
    {
        Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(jpeg), MediaType = MediaType.ImageJpeg },
    };

    /// <summary>The answer to one tool call: Vox's result as JSON text, and the screenshot after the action (Claude sees images in tool results).</summary>
    public static BetaContentBlockParam ToolResult(string id, JsonObject response, byte[]? jpeg)
    {
        bool ok = response["ok"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
        List<Block> content = [new BetaTextBlockParam { Text = response.ToJsonString() }];
        if (jpeg is not null)
            content.Add(new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(jpeg), MediaType = MediaType.ImageJpeg } });
        return new BetaToolResultBlockParam { ToolUseID = id, Content = content, IsError = !ok };
    }

    /// <summary>Vox's functions (Gemini-style declarations) as Claude tools, plus web search when allowed.</summary>
    internal static List<BetaToolUnion> Tools(IEnumerable<JsonObject> declarations, bool webSearch)
    {
        var tools = new List<BetaToolUnion>();
        foreach (var t in CodexAppServer.DynamicTools(declarations).OfType<JsonObject>())
        {
            var schema = (JsonObject)t["inputSchema"]!;
            var props = new Dictionary<string, JsonElement>();
            if (schema["properties"] is JsonObject p)
                foreach (var kv in p) props[kv.Key] = JsonSerializer.SerializeToElement(kv.Value);
            tools.Add(new BetaTool
            {
                Name = (string)t["name"]!,
                Description = (string?)t["description"] ?? "",
                InputSchema = new()
                {
                    Properties = props,
                    Required = (schema["required"] as JsonArray)?.Select(x => (string)x!).ToList() ?? [],
                },
            });
        }
        if (webSearch) tools.Add(new BetaWebSearchTool20260318 { MaxUses = 3 });
        return tools;
    }

    // ------------------------------------------------------------------ a step

    /// <summary>
    /// Adds the user's content (a request, or the results of the last tool calls) and lets Claude take the next step.
    /// On an error the conversation is reset: half a step (tool calls without results) cannot be continued.
    /// </summary>
    public async Task<ClaudeReply> SendAsync(List<BetaContentBlockParam> content, CancellationToken ct)
    {
        _messages.Add(new BetaUserMessageParam { Content = content });
        try
        {
            while (true)
            {
                var response = await _client.Beta.Messages.Create(BuildRequest(), ct).ConfigureAwait(false);
                _messages.Add(new BetaAssistantMessageParam { Content = response.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList() });
                LogUsage(response.Usage);

                var text = new System.Text.StringBuilder();
                var calls = new List<ClaudeToolCall>();
                foreach (var block in response.Content)
                {
                    if (block.TryPickText(out var t)) text.Append(t.Text);
                    else if (block.TryPickToolUse(out var use))
                        calls.Add(new ClaudeToolCall(use.ID, use.Name, JsonSerializer.SerializeToNode(use.Input) as JsonObject ?? new JsonObject()));
                    else if (block.TryPickServerToolUse(out var server))
                        WebSearched?.Invoke(server.Input.TryGetValue("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString()! : "(zoekvraag onbekend)");
                }
                string stop = response.StopReason?.Raw() ?? "";
                // A long server-side search pauses the turn: send the conversation back as it is and Claude continues.
                if (stop == "pause_turn") continue;
                if (stop == "refusal")
                {
                    Reset();
                    return new ClaudeReply("Claude weigerde dit verzoek.", [], stop);
                }
                return new ClaudeReply(text.ToString().Trim(), calls, stop);
            }
        }
        catch
        {
            Reset();
            throw;
        }
    }

    internal MessageCreateParams BuildRequest()
    {
        bool fallback = Models.FirstOrDefault(m => m.Id == Model)?.RefusalFallback ?? false;
        var request = new MessageCreateParams
        {
            Model = Model,
            MaxTokens = 16000,
            System = new List<BetaTextBlockParam> { new() { Text = _system } },
            Tools = _tools,
            Messages = _messages,
            OutputConfig = new BetaOutputConfig { Effort = Effort },
            // Caches everything up to the last message: the next step reads it at a tenth of the price.
            CacheControl = new BetaCacheControlEphemeral(),
        };
        // Only where the model has one: the field itself (even empty) is refused otherwise.
        return fallback ? request with { Betas = [FallbackBeta], Fallbacks = new Default() } : request;
    }

    private void LogUsage(BetaUsage u)
    {
        long read = u.CacheReadInputTokens ?? 0, written = u.CacheCreationInputTokens ?? 0;
        ContextTokens = u.InputTokens + read + written;
        VoxLog.Write($"{LogName} tokens stap: invoer {ContextTokens} (cache gelezen {read}, cache geschreven {written}), uitvoer {u.OutputTokens}");
    }
}
