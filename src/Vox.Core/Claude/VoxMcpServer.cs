using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Vox.Core.ChatGpt;

namespace Vox.Core.Claude;

/// <summary>
/// Vox's functions as an MCP server for the Claude CLI: a minimal "streamable HTTP" server on 127.0.0.1 with a random
/// port and a secret token, so only the CLI that Vox started can call it. Each call goes to the handler (the session
/// or the background task) and comes back as text plus the screenshot after the action.
/// </summary>
public sealed class VoxMcpServer : IDisposable
{
    public const string Name = "vox";

    /// <summary>Runs one tool call: Vox's result (JSON) and optionally a screenshot.</summary>
    public delegate Task<(JsonObject Response, byte[]? Image)> ToolHandler(string name, JsonObject args, CancellationToken ct);

    /// <summary>
    /// How long the CLI waits for one of Vox's functions; without it, it gives up after 60 s (measured), while the
    /// function may still be waiting for the user's answer in a popup. Longer than the longest function.
    /// </summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(15);

    private readonly HttpListener _listener = new();
    private readonly JsonArray _tools;
    private readonly ToolHandler _handler;
    private readonly CancellationTokenSource _stop = new();

    public string Url { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    public VoxMcpServer(IEnumerable<JsonObject> declarations, ToolHandler handler)
    {
        _handler = handler;
        _tools = new JsonArray(CodexAppServer.DynamicTools(declarations).OfType<JsonObject>()
            .Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t["name"]!.DeepClone(),
                ["description"] = t["description"]?.DeepClone(),
                ["inputSchema"] = t["inputSchema"]!.DeepClone(),
            }).ToArray());
        int port = FreePort();
        Url = $"http://127.0.0.1:{port}/mcp";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    /// <summary>The --mcp-config for the CLI: only this server, with the token.</summary>
    public string ConfigJson() => new JsonObject
    {
        ["mcpServers"] = new JsonObject
        {
            [Name] = new JsonObject
            {
                ["type"] = "http",
                ["url"] = Url,
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + Token },
                ["timeout"] = (int)CallTimeout.TotalMilliseconds,
            },
        },
    }.ToJsonString();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var res = ctx.Response;
        try
        {
            if (ctx.Request.Headers["Authorization"] != "Bearer " + Token) { res.StatusCode = 401; return; }
            if (ctx.Request.HttpMethod == "DELETE") { res.StatusCode = 200; return; }
            if (ctx.Request.HttpMethod != "POST") { res.StatusCode = 405; return; }
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await reader.ReadToEndAsync().ConfigureAwait(false);
            var msg = JsonNode.Parse(body) as JsonObject;
            if (msg is null || msg["id"] is null) { res.StatusCode = 202; return; } // a notification
            var reply = await AnswerAsync(msg).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
            res.ContentType = "application/json";
            await res.OutputStream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            VoxLog.Write("Vox-toolserver: " + ex.Message);
            try { res.StatusCode = 500; } catch { }
        }
        finally { try { res.Close(); } catch { } }
    }

    internal async Task<JsonObject> AnswerAsync(JsonObject msg)
    {
        var id = msg["id"]!.DeepClone();
        var p = msg["params"] as JsonObject;
        JsonNode? result;
        switch ((string?)msg["method"])
        {
            case "initialize":
                result = new JsonObject
                {
                    ["protocolVersion"] = (string?)p?["protocolVersion"] ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = Name, ["version"] = "1.0" },
                };
                break;
            case "ping":
                result = new JsonObject();
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = _tools.DeepClone() };
                break;
            case "tools/call":
                var name = (string?)p?["name"] ?? "";
                var args = p?["arguments"] as JsonObject ?? new JsonObject();
                JsonObject response;
                byte[]? image;
                try { (response, image) = await _handler(name, (JsonObject)args.DeepClone(), _stop.Token).ConfigureAwait(false); }
                catch (Exception ex) { (response, image) = (new JsonObject { ["ok"] = false, ["error"] = ex.Message }, null); }
                bool ok = response["ok"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
                var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = response.ToJsonString() });
                if (image is not null)
                    content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(image), ["mimeType"] = "image/jpeg" });
                result = new JsonObject { ["content"] = content, ["isError"] = !ok };
                break;
            default:
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Onbekende methode" } };
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Close(); } catch { }
    }
}
