using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Vox.Gemini;

/// <summary>One action the Computer Use model wants (a predefined UI action such as click or type).</summary>
public sealed record ComputerAction(string Id, string Name, JsonObject Args)
{
    /// <summary>"require_confirmation" / "blocked" when the model's safety check flags this step; null otherwise.</summary>
    public string? SafetyDecision => Args["safety_decision"]?["decision"]?.GetValue<string>();
    public string? SafetyExplanation => Args["safety_decision"]?["explanation"]?.GetValue<string>();
    public string? Intent => Args["intent"]?.GetValue<string>();
}

/// <summary>The model's answer to one step: actions to run, or (no actions) a final text.</summary>
public sealed record ComputerUseTurn(JsonObject? Content, IReadOnlyList<ComputerAction> Actions, string Text, string? FinishReason, long ElapsedMs);

/// <summary>
/// The Gemini Computer Use tool over generateContent (REST, stateless): the caller keeps the conversation and sends it
/// every step. Desktop environment: actions are in 0–1000 coordinates on the screenshot.
/// </summary>
public sealed class ComputerUseClient : IDisposable
{
    private const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/models/{0}:generateContent";
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly string _apiKey;
    public string Model { get; }

    public ComputerUseClient(string apiKey, string model)
    {
        _apiKey = apiKey;
        Model = model;
    }

    public static JsonObject BuildRequest(JsonArray contents, string systemInstruction) => new()
    {
        ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = systemInstruction }) },
        ["contents"] = contents.DeepClone(),
        ["tools"] = new JsonArray(new JsonObject
        {
            ["computerUse"] = new JsonObject
            {
                ["environment"] = "ENVIRONMENT_DESKTOP",
                ["enablePromptInjectionDetection"] = true,
            },
        }),
    };

    public static JsonObject UserTurn(string text, byte[] png) => new()
    {
        ["role"] = "user",
        ["parts"] = new JsonArray(
            new JsonObject { ["text"] = text },
            new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) } }),
    };

    /// <summary>The results of the executed actions, with the new screenshot attached to the last one.</summary>
    public static JsonObject ResultsTurn(IReadOnlyList<(ComputerAction Action, JsonObject Result)> results, byte[]? png)
    {
        var parts = new JsonArray();
        for (int i = 0; i < results.Count; i++)
        {
            var (action, result) = results[i];
            var fr = new JsonObject { ["name"] = action.Name, ["id"] = action.Id, ["response"] = result.DeepClone() };
            if (png is not null && i == results.Count - 1)
                fr["parts"] = new JsonArray(new JsonObject
                {
                    ["inlineData"] = new JsonObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) },
                });
            parts.Add(new JsonObject { ["functionResponse"] = fr });
        }
        return new JsonObject { ["role"] = "user", ["parts"] = parts };
    }

    public static ComputerUseTurn ParseResponse(JsonNode root, long elapsedMs)
    {
        if (root["error"] is JsonObject err)
            throw new ComputerUseException($"{err["code"]} {err["message"]}");
        var cand = root["candidates"]?[0];
        var content = (cand?["content"] as JsonObject)?.DeepClone() as JsonObject; // detached: the caller adds it to its history
        var finish = cand?["finishReason"]?.GetValue<string>();
        var actions = new List<ComputerAction>();
        var text = new StringBuilder();
        foreach (var part in content?["parts"]?.AsArray() ?? [])
        {
            if (part?["functionCall"] is JsonObject fc)
                actions.Add(new ComputerAction(fc["id"]?.GetValue<string>() ?? "", fc["name"]?.GetValue<string>() ?? "",
                    fc["args"] as JsonObject ?? new JsonObject()));
            else if (part?["text"]?.GetValue<string>() is { } t && part["thought"]?.GetValue<bool>() != true)
                text.Append(t);
        }
        if (content is null && root["promptFeedback"]?["blockReason"]?.GetValue<string>() is { } block)
            throw new ComputerUseException("Geblokkeerd door Gemini: " + block);
        return new ComputerUseTurn(content, actions, text.ToString().Trim(), finish, elapsedMs);
    }

    public async Task<ComputerUseTurn> NextAsync(JsonArray contents, string systemInstruction, CancellationToken ct)
    {
        var body = BuildRequest(contents, systemInstruction).ToJsonString();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var req = new HttpRequestMessage(HttpMethod.Post, string.Format(Endpoint, Model))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", _apiKey);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var root = JsonNode.Parse(json) ?? throw new ComputerUseException($"Leeg antwoord ({(int)resp.StatusCode}).");
        if (!resp.IsSuccessStatusCode && root["error"] is null)
            throw new ComputerUseException($"HTTP {(int)resp.StatusCode}");
        return ParseResponse(root, sw.ElapsedMilliseconds);
    }

    public void Dispose() => _http.Dispose();
}

public sealed class ComputerUseException(string message) : Exception(message);
