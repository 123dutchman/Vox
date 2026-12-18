using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vox.Core.ChatGpt;

/// <summary>A ChatGPT model the signed-in account may use.</summary>
public sealed record ChatGptModel(string Id, bool Audio, bool IsDefault);

/// <summary>
/// The official Codex CLI in app-server mode ("codex app-server --stdio"), signed in with the user's ChatGPT account.
/// Requests count toward the ChatGPT plan; Vox never sees or stores the sign-in itself. JSON-RPC over stdin/stdout,
/// one message per line. Several conversations (threads) share one server; events carry their threadId.
/// </summary>
public sealed class CodexAppServer : IDisposable
{
    private static readonly object SharedLock = new();
    private static CodexAppServer? _shared;

    /// <summary>One server for the whole app (starting one costs ~0.4 s); replaced when it stopped.</summary>
    public static CodexAppServer Shared
    {
        get
        {
            lock (SharedLock)
            {
                if (_shared is null || _shared.HasExited) { _shared?.Dispose(); _shared = new CodexAppServer(); }
                return _shared;
            }
        }
    }

    private readonly Process _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _initialized;
    private long _seq;
    private volatile bool _closed;

    /// <summary>A notification or a request from the server: method, params, and the request id (null for notifications).</summary>
    public event Action<string, JsonObject?, JsonNode?>? Event;
    public event Action<string>? Log;

    public bool HasExited => _closed || _process.HasExited;

    public CodexAppServer()
    {
        var exe = FindCodex() ?? throw new InvalidOperationException(
            "De Codex-CLI van OpenAI is niet gevonden. Installeer hem met 'npm install -g @openai/codex' en log daarna in Vox-instellingen in met ChatGPT.");
        var psi = new ProcessStartInfo(exe.Program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in exe.Args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("app-server");
        psi.ArgumentList.Add("--stdio");
        foreach (var a in Arguments()) psi.ArgumentList.Add(a);
        // Vox's own Codex folder: not the user's own Codex settings, plugins, skills, MCP servers, hooks or rules.
        var home = Home;
        Directory.CreateDirectory(home);
        psi.Environment["CODEX_HOME"] = home;
        // Never let an API key in the environment switch the plan to API billing.
        psi.Environment.Remove("OPENAI_API_KEY");
        psi.Environment.Remove("CODEX_API_KEY");
        _process = Process.Start(psi) ?? throw new InvalidOperationException("Codex kon niet starten.");
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => Close("Codex is gestopt.");
        _process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) Log?.Invoke("codex: " + (d.Length > 300 ? d[..300] : d)); };
        _process.BeginErrorReadLine();
        _ = Task.Run(ReadLoopAsync);
        _initialized = InitializeAsync();
    }

    public sealed record Executable(string Program, string[] Args);

    /// <summary>
    /// Codex's settings folder for Vox (%LOCALAPPDATA%\Vox\codex), with its own ChatGPT sign-in. Not ~/.codex: with the
    /// user's own Codex settings every Vox turn carried their plugins, skills, approved commands and MCP servers (about
    /// 4,000 extra tokens per model step, and tools such as a JavaScript runner that Vox must not offer).
    /// </summary>
    public static string Home => HomeOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vox", "codex");

    /// <summary>For tests only: another Codex folder, plus extra arguments.</summary>
    public static string? HomeOverride { get; set; }
    public static string[] ExtraArguments { get; set; } = [];

    /// <summary>
    /// Codex features Vox does not use. Each adds instructions or tool definitions to every model step. Not
    /// "code_mode_host": Codex offers Vox's own functions (dynamic tools) through it; without it ChatGPT sees none.
    /// </summary>
    internal static readonly string[] DisabledFeatures =
    [
        "shell_tool", "apps", "plugins", "multi_agent", "goals", "image_generation", "view_image", "sleep_tool", "tool_suggest",
        "unified_exec", "browser_use", "computer_use", "in_app_browser", "hooks", "skill_mcp_dependency_install",
    ];

    /// <summary>
    /// Only the conversation and Vox's own functions. Web search stays off unless a thread turns it on ("Opzoeken op
    /// internet"). Every key is checked by Codex: an unknown one stops it from starting.
    /// </summary>
    internal static List<string> Arguments()
    {
        var args = new List<string>
        {
            "-c", "model_provider=\"openai\"", "-c", "web_search=\"disabled\"",
            "-c", "include_permissions_instructions=false", "-c", "include_environment_context=false",
            "-c", "include_apps_instructions=false", "-c", "skills.include_instructions=false",
        };
        foreach (var f in DisabledFeatures) { args.Add("-c"); args.Add($"features.{f}=false"); }
        args.AddRange(ExtraArguments);
        return args;
    }

    /// <summary>Where the Codex CLI lives: the native exe of the npm package, the standalone install, or PATH.</summary>
    public static Executable? FindCodex()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var npm = Path.Combine(appData, "npm", "node_modules", "@openai", "codex");
        var candidates = new List<string>
        {
            Path.Combine(npm, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin", "codex.exe"),
            Path.Combine(home, ".codex", "packages", "standalone", "current", "bin", "codex.exe"),
            Path.Combine(home, ".local", "bin", "codex.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim('"'), "codex.exe"));
        foreach (var c in candidates)
            if (File.Exists(c)) return new Executable(c, []);
        var js = Path.Combine(npm, "bin", "codex.js");
        return File.Exists(js) ? new Executable("node.exe", [js]) : null;
    }

    private async Task InitializeAsync()
    {
        await RequestCoreAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "vox", ["title"] = "Vox", ["version"] = "1.0" },
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true },
        }, TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false);
        await SendAsync(new JsonObject { ["method"] = "initialized", ["params"] = new JsonObject() }).ConfigureAwait(false);
    }

    public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        await _initialized.WaitAsync(ct).ConfigureAwait(false);
        return await RequestCoreAsync(method, parameters ?? new JsonObject(), timeout ?? TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
    }

    private async Task<JsonNode?> RequestCoreAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken ct)
    {
        if (_closed) throw new InvalidOperationException("De verbinding met Codex is verbroken.");
        long id = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { throw new TimeoutException($"Codex reageerde niet op tijd ({method})."); }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>Answers a request the server sent (a tool call).</summary>
    public Task RespondAsync(JsonNode id, JsonObject result) =>
        SendAsync(new JsonObject { ["id"] = id.DeepClone(), ["result"] = result });

    private async Task SendAsync(JsonObject message)
    {
        if (_closed) return;
        var line = message.ToJsonString();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { Close("Verbinding met Codex verbroken: " + ex.Message); }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_closed && await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                JsonObject? msg;
                try { msg = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (msg is null) continue;
                var method = (string?)msg["method"];
                var id = msg["id"];
                if (method is not null)
                {
                    try { Event?.Invoke(method, msg["params"] as JsonObject, id); }
                    catch (Exception ex) { Log?.Invoke("Codex-event fout: " + ex.Message); }
                }
                else if (id is not null && id.GetValueKind() == JsonValueKind.Number && _pending.TryRemove(id.GetValue<long>(), out var tcs))
                {
                    if (msg["error"] is JsonObject err) tcs.TrySetException(new InvalidOperationException((string?)err["message"] ?? "Codex-fout."));
                    else tcs.TrySetResult(msg["result"]);
                }
            }
        }
        catch (Exception ex) { Log?.Invoke("Codex lezen mislukt: " + ex.Message); }
        Close("Codex is gestopt.");
    }

    // ------------------------------------------------------------------ account

    /// <summary>True when Codex is signed in with a ChatGPT account (not an API key).</summary>
    public async Task<bool> IsSignedInAsync(CancellationToken ct = default)
    {
        var res = await RequestAsync("account/read", new JsonObject { ["refreshToken"] = false }, ct: ct).ConfigureAwait(false);
        return (string?)res?["account"]?["type"] == "chatgpt";
    }

    /// <summary>Models of the account that can see screenshots, the default first.</summary>
    public async Task<List<ChatGptModel>> ModelsAsync(CancellationToken ct = default)
    {
        var res = await RequestAsync("model/list", ct: ct).ConfigureAwait(false);
        var list = new List<ChatGptModel>();
        if (res?["data"] is JsonArray data)
            foreach (var m in data.OfType<JsonObject>())
            {
                var modalities = (m["inputModalities"] as JsonArray)?.Select(x => (string?)x).ToList() ?? [];
                if (!modalities.Contains("image") || m["hidden"]?.GetValue<bool>() == true || (string?)m["model"] is not { } id) continue;
                list.Add(new ChatGptModel(id, modalities.Contains("audio"), m["isDefault"]?.GetValue<bool>() == true));
            }
        return list.OrderByDescending(m => m.IsDefault).ThenByDescending(m => m.Audio).ToList();
    }

    /// <summary>Signs in with ChatGPT: opens OpenAI's sign-in page in the browser and waits until it is done.</summary>
    public async Task SignInAsync(Action<Uri> openBrowser, CancellationToken ct)
    {
        var res = await RequestAsync("account/login/start", new JsonObject { ["type"] = "chatgpt" }, ct: ct).ConfigureAwait(false);
        var url = new Uri((string?)res?["authUrl"] ?? throw new InvalidOperationException("Codex gaf geen inlogpagina."));
        var loginId = (string?)res?["loginId"];
        if (url.Scheme != "https" || url.Host != "auth.openai.com") throw new InvalidOperationException("Onverwachte inlogpagina: " + url.Host);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEvent(string method, JsonObject? p, JsonNode? _)
        {
            if (method == "account/login/completed" && (string?)p?["loginId"] == loginId)
                done.TrySetResult(p?["success"]?.GetValue<bool>() == true);
        }
        Event += OnEvent;
        try
        {
            openBrowser(url);
            if (!await done.Task.WaitAsync(TimeSpan.FromMinutes(3), ct).ConfigureAwait(false))
                throw new InvalidOperationException("Inloggen is geannuleerd.");
        }
        finally { Event -= OnEvent; }
    }

    private void Close(string reason)
    {
        if (_closed) return;
        _closed = true;
        foreach (var p in _pending.Values) p.TrySetException(new InvalidOperationException(reason));
        _pending.Clear();
        Log?.Invoke(reason);
    }

    public void Dispose()
    {
        Close("Codex afgesloten.");
        try { if (!_process.HasExited) _process.Kill(); } catch { }
        _process.Dispose();
    }

    /// <summary>
    /// One line for the log from a "thread/tokenUsage/updated" event: what the last model step cost and the thread's
    /// total. Cached input is the part of the history the model had already seen (cheaper, but it still counts).
    /// </summary>
    public static string? DescribeUsage(JsonObject? p)
    {
        if (p?["tokenUsage"] is not JsonObject u || u["last"] is not JsonObject last || u["total"] is not JsonObject total) return null;
        static long N(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
        return $"tokens stap: invoer {N(last, "inputTokens")} (waarvan cache {N(last, "cachedInputTokens")}), uitvoer {N(last, "outputTokens")} (denken {N(last, "reasoningOutputTokens")}); "
            + $"gesprek totaal: invoer {N(total, "inputTokens")} (cache {N(total, "cachedInputTokens")}), uitvoer {N(total, "outputTokens")}";
    }

    // ------------------------------------------------------------------ helpers shared by the conversation and the agent

    /// <summary>Gemini-style function declarations (type "STRING", "OBJECT") as Codex dynamic tools (JSON Schema).</summary>
    public static JsonArray DynamicTools(IEnumerable<JsonObject> declarations)
    {
        var tools = new JsonArray();
        foreach (var d in declarations)
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = (string?)d["name"],
                ["description"] = (string?)d["description"],
                ["inputSchema"] = d["parameters"] is JsonObject p ? ToJsonSchema(p) : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            });
        return tools;
    }

    internal static JsonObject ToJsonSchema(JsonObject s)
    {
        var o = new JsonObject();
        foreach (var kv in s)
        {
            o[kv.Key] = kv.Key switch
            {
                "type" => ((string?)kv.Value)?.ToLowerInvariant(),
                "properties" when kv.Value is JsonObject props => new JsonObject(props.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)(p.Value is JsonObject po ? ToJsonSchema(po) : p.Value?.DeepClone())))),
                "items" when kv.Value is JsonObject items => ToJsonSchema(items),
                _ => kv.Value?.DeepClone(),
            };
        }
        if ((string?)o["type"] == "object") o["properties"] ??= new JsonObject();
        return o;
    }

    /// <summary>A tool response for Codex: the JSON as text.</summary>
    public static JsonObject ToolResult(JsonObject response)
    {
        var items = new JsonArray(new JsonObject { ["type"] = "inputText", ["text"] = response.ToJsonString() });
        bool ok = response["ok"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
        return new JsonObject { ["success"] = ok, ["contentItems"] = items };
    }

    internal const string ScreenNote = "Het actuele schermbeeld staat in het bericht \"[Vox] Schermbeeld\" hierna.";

    /// <summary>
    /// Answers a tool call, with the screenshot after the action. The model does not see images inside a tool result
    /// (measured: it answered "geen beeld" for PNG and JPEG alike), so the screenshot goes in as extra input for the
    /// running turn (turn/steer) just before the result: the model reads both in its next step.
    /// </summary>
    public async Task RespondToolAsync(string threadId, string? turnId, JsonNode rpcId, string tool, JsonObject response, byte[]? jpeg)
    {
        if (jpeg is not null && turnId is not null)
        {
            try
            {
                await RequestAsync("turn/steer", new JsonObject
                {
                    ["threadId"] = threadId,
                    ["expectedTurnId"] = turnId,
                    ["input"] = new JsonArray(ImageInput(jpeg), TextInput($"[Vox] Schermbeeld na {tool}.")),
                }, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                response["screen"] = response["screen"] is JsonValue note && note.TryGetValue<string>(out var s) && s.Length > 0 ? s + " " + ScreenNote : ScreenNote;
            }
            catch (Exception ex) { Log?.Invoke("Schermbeeld meesturen mislukt: " + ex.Message); }
        }
        await RespondAsync(rpcId, ToolResult(response)).ConfigureAwait(false);
    }

    public static JsonObject ImageInput(byte[] jpeg) =>
        new() { ["type"] = "image", ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) };

    public static JsonObject TextInput(string text) =>
        new() { ["type"] = "text", ["text"] = text, ["text_elements"] = new JsonArray() };

    /// <summary>16 kHz mono PCM as a WAV data URL, for models that hear audio.</summary>
    public static JsonObject AudioInput(byte[] pcm16k) =>
        new() { ["type"] = "audio", ["url"] = "data:audio/wav;base64," + Convert.ToBase64String(Wav(pcm16k, 16000)) };

    internal static byte[] Wav(byte[] pcm, int rate)
    {
        using var ms = new MemoryStream(44 + pcm.Length);
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Starts an ephemeral conversation that may only use the given functions and, with <paramref name="webSearch"/>,
    /// OpenAI's own web search (the server starts with it off; the thread turns it on).
    /// </summary>
    public async Task<string> StartThreadAsync(string model, string instructions, JsonArray tools, bool webSearch, CancellationToken ct)
    {
        var res = await RequestAsync("thread/start", new JsonObject
        {
            ["model"] = model,
            ["modelProvider"] = "openai",
            ["ephemeral"] = true,
            ["cwd"] = Path.GetTempPath(),
            ["sandbox"] = "read-only",
            ["approvalPolicy"] = "never",
            ["environments"] = new JsonArray(),
            ["config"] = new JsonObject { ["web_search"] = webSearch ? "live" : "disabled" },
            ["baseInstructions"] = instructions + (webSearch
                ? "\n\nGebruik alleen de functies van Vox en je zoekfunctie voor het web. Geen shell, bestanden of andere tools."
                : "\n\nGebruik alleen de functies van Vox. Geen shell, bestanden, web of andere tools."),
            ["dynamicTools"] = tools,
        }, ct: ct).ConfigureAwait(false);
        return (string?)res?["thread"]?["id"] ?? throw new InvalidOperationException("Codex startte geen gesprek.");
    }

    /// <summary>Picks the model: the one in the settings when the account has it, else the account default.</summary>
    public async Task<ChatGptModel> PickModelAsync(string? wanted, CancellationToken ct)
    {
        if (!await IsSignedInAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("Vox is nog niet ingelogd bij ChatGPT. Open de instellingen en kies 'Inloggen met ChatGPT'.");
        var models = await ModelsAsync(ct).ConfigureAwait(false);
        return models.FirstOrDefault(m => m.Id == wanted) ?? models.FirstOrDefault()
            ?? throw new InvalidOperationException("Je ChatGPT-account heeft geen model dat schermbeelden kan zien.");
    }
}
