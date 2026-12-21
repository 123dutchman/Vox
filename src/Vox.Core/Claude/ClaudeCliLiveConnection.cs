using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Vox.Audio;
using Vox.Core.ChatGpt;
using Vox.Gemini;

namespace Vox.Core.Claude;

/// <summary>
/// "Invoer: Claude" through the Claude CLI with the user's own subscription. Typed requests go in with the latest
/// screenshot; the CLI calls Vox's functions through the local tool server, and every call is handed to the session as
/// a tool call. Answers come as text and, with a Dutch Windows voice, as speech. Claude does not hear audio.
/// </summary>
public sealed class ClaudeCliLiveConnection : ILiveConnection, IVoiceSink
{
    internal const string Guide = """
        ## Werken via Claude
        - Bij een opdracht krijg je het actuele schermbeeld (als het veranderd is) en daarna de getypte opdracht. Voer uit wat er gevraagd wordt.
        - Antwoord kort, in gewone spreektaal (het antwoord kan worden voorgelezen): één of twee zinnen, geen opsommingen, opmaak of links.
        - De functies van Vox heten bij jou mcp__vox__<naam> (bijv. mcp__vox__click_at); in deze uitleg staan ze zonder dat voorvoegsel.
        - Na elke actie zit het nieuwe schermbeeld bij het resultaat. Roep look_at_screen of list_windows niet aan als dat beeld je al vertelt wat je moet weten; elke extra ronde maakt Vox trager.
        """;

    private readonly string? _model;
    private readonly Func<bool> _speak;
    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(JsonObject, byte[]?)>> _calls = new();
    private readonly ConversationDigest _digest = new(); // what was asked, done and answered, for a fresh conversation
    private readonly StringBuilder _reply = new();
    private readonly StringBuilder _unspoken = new();
    private readonly CodexLiveConnection.VoiceDetector _vad = new();
    private VoxMcpServer? _mcp;
    private ClaudeCli? _cli;
    private WindowsSpeech? _tts;
    private Task _speech = Task.CompletedTask;
    private string _system = "";
    private bool _webSearch;
    private byte[]? _image;
    private int _turns;          // requests sent and not yet finished
    private int _callNumber;
    private int _generation;
    private long _contextTokens;
    private DateTime _lastUse = DateTime.UtcNow;
    private DateTime _lastNotice = DateTime.MinValue;
    private volatile bool _disposed;

    public event Action<LiveEvent>? EventReceived;
    public event Action<LiveCloseInfo>? Closed;
    public event Action<string>? Log;

    public bool IsReady => _cli is not null && IsOpen;
    public bool IsOpen => !_disposed && _cli is { HasExited: false };
    public string ModelId { get; }

    private readonly string? _account;
    private readonly ClaudeProjectOptions? _project;
    private string? _conversation; // projectmodus: the CLI's session id, kept per folder

    /// <param name="project">Projectmodus: Claude works as Claude Code in this folder (null: shielded, as before).</param>
    public ClaudeCliLiveConnection(string? model, Func<bool> speak, string? account = null, ClaudeProjectOptions? project = null)
    {
        _account = account;
        _project = project;
        _model = model;
        ModelId = string.IsNullOrWhiteSpace(model) ? ClaudeChat.DefaultModel : model.Trim();
        _speak = speak;
    }

    /// <param name="apiKey">The Gemini key of the session: not used.</param>
    public async Task ConnectAsync(string apiKey, LiveSessionConfig config, TimeSpan timeout, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        if (await ClaudeCli.SignInProblemAsync(_account, limit.Token).ConfigureAwait(false) is { } problem) throw new InvalidOperationException(problem);
        if (_project is not null && ClaudeProject.Problem(_project.Folder) is { } bad)
            throw new InvalidOperationException($"De projectmap {_project.Folder} kan niet: {bad} Kies een andere map in de instellingen of zet de projectmodus uit.");
        _system = (config.SystemInstruction ?? "") + "\n\n" + Guide + (_project is null ? "" : "\n\n" + ClaudeProject.Guide(_project.Folder));
        _webSearch = config.WebSearch;
        _mcp = new VoxMcpServer(config.FunctionDeclarations, HandleToolAsync);
        StartCli();
        _tts = new WindowsSpeech("nl");
        var who = await ClaudeCli.DescribeAccountAsync(_account, limit.Token).ConfigureAwait(false);
        Log?.Invoke($"Claude-gesprek (abonnement, CLI, {who}) gestart met {ModelId}"
            + (_project is null ? "" : $", projectmodus in {_project.Folder} ({(_conversation is null ? "nieuw gesprek" : "gesprek " + _conversation + " hervat")}, effort {_project.Effort})")
            + (_tts.Available ? $", stem {_tts.VoiceName}" : ", geen Nederlandse Windows-stem: antwoorden alleen als tekst"));
    }

    private void StartCli()
    {
        ClaudeCli cli;
        if (_project is null) cli = ClaudeCli.Start(ModelId, _system, _mcp!, _webSearch, _account);
        else
        {
            _conversation = ClaudeProject.Conversation(_project.Folder, _account);
            cli = ClaudeCli.Start(ModelId, _system, _mcp!, _webSearch, _account, _project.Effort, _project with { ResumeId = _conversation });
        }
        cli.Event += ev => OnEvent(cli, ev);
        cli.Exited += err => OnExited(cli, err);
        _cli = cli;
        _contextTokens = 0;
    }

    // ================================================================== input

    public void SendImage(ReadOnlySpan<byte> jpeg)
    {
        var copy = jpeg.ToArray();
        lock (_sync) _image = copy;
    }

    public void SendText(string text, bool useClientContent = false)
    {
        // Vox's own messages ("[Controle door Vox] ...") are not requests of the user.
        if (!text.StartsWith('[')) Remember("Gebruiker", text);
        var content = new JsonArray();
        lock (_sync)
        {
            if (_image is not null) content.Add(ClaudeCli.Image(_image));
            _image = null;
        }
        content.Add(ClaudeCli.Text(text));
        Submit(content);
    }

    public void SendAudio(ReadOnlySpan<byte> pcm16k) => _vad.Push(pcm16k, this);

    public void SendAudioStreamEnd() => _vad.Flush(this);

    void IVoiceSink.OnSpeechStart()
    {
        if (!_speech.IsCompleted) { Interlocked.Increment(ref _generation); Emit(new InterruptedEvent()); }
    }

    void IVoiceSink.OnUtterance(byte[] pcm)
    {
        lock (_sync)
        {
            if (_turns > 0 || DateTime.UtcNow - _lastNotice < TimeSpan.FromSeconds(30)) return;
            _lastNotice = DateTime.UtcNow;
        }
        Emit(new ModelTextEvent(ClaudeLiveConnection.NoSpeechNotice));
        Emit(new TurnCompleteEvent());
    }

    private void Submit(JsonArray content)
    {
        if (_disposed) return;
        bool idle;
        lock (_sync) idle = _turns == 0;
        if (idle)
        {
            lock (_sync) { _reply.Clear(); _unspoken.Clear(); _generation++; }
            RenewIfNeeded(content);
        }
        lock (_sync) _turns++;
        _lastUse = DateTime.UtcNow;
        try { _cli!.Send(content); }
        catch (Exception ex)
        {
            lock (_sync) _turns = Math.Max(0, _turns - 1);
            Emit(new ModelTextEvent("Claude is niet bereikbaar: " + ex.Message));
            Emit(new TurnCompleteEvent());
        }
    }

    /// <summary>A fresh conversation (a new CLI process) when the old one went cold or grew big, with the last requests as text.</summary>
    private void RenewIfNeeded(JsonArray content)
    {
        if (_cli is null) return;
        long tokens = Interlocked.Read(ref _contextTokens);
        bool stopped = _cli.HasExited;
        if (_project is not null)
        {
            // Projectmodus: the CLI keeps and compacts the conversation itself; a stopped CLI continues it.
            if (!stopped) return;
            var stoppedCli = _cli;
            StartCli();
            _ = stoppedCli.DisposeAsync().AsTask();
            VoxLog.Write("Claude-CLI opnieuw gestart in het project" + (_conversation is null ? " (nieuw gesprek)" : ", gesprek " + _conversation + " hervat"));
            return;
        }
        bool stale = tokens > 0 && CodexLiveConnection.NeedsFreshThread(DateTime.UtcNow - _lastUse, tokens);
        if (!stopped && !stale) return;
        string? recap;
        recap = _digest.Render();
        var old = _cli;
        StartCli();
        _ = old.DisposeAsync().AsTask();
        if (recap is not null) content.Insert(0, ClaudeCli.Text(recap));
        VoxLog.Write($"Nieuw Claude-gesprek ({(stopped ? "vorige gestopt" : tokens > CodexLiveConnection.FreshAboveTokens ? $"gesprek {tokens} tokens" : "lang stil")}), samenvatting {recap?.Length ?? 0} tekens van {_digest.TurnCount} opdrachten");
    }

    /// <summary>A function call of the CLI: handed to the session like any tool call, answered when the session responds.</summary>
    private async Task<(JsonObject, byte[]?)> HandleToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        var id = "k" + Interlocked.Increment(ref _callNumber);
        var answer = new TaskCompletionSource<(JsonObject, byte[]?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = answer;
        _digest.Call(id, name, args);
        Emit(new ToolCallEvent([new FunctionCall(id, name, args)]));
        try { return await answer.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally { _calls.TryRemove(id, out _); }
    }

    public void SendToolResponse(string id, string name, JsonObject response, string? scheduling, byte[]? image)
    {
        _digest.Result(id, response);
        if (_calls.TryRemove(id, out var answer)) answer.TrySetResult((response, image));
    }

    // ================================================================== output

    private void OnEvent(ClaudeCli cli, JsonObject ev)
    {
        if (cli != _cli || _disposed) return;
        switch ((string?)ev["type"])
        {
            case "system" when (string?)ev["subtype"] == "init":
                if (_project is not null && (string?)ev["session_id"] is { Length: > 0 } session && session != _conversation)
                {
                    _conversation = session;
                    ClaudeProject.SaveConversation(_project.Folder, _account, session);
                }
                break;
            case "user" when _project is not null:
                // Results of Claude Code's own tools: for the log, refusals included.
                foreach (var meta in (ev["tool_result_meta"] as JsonArray ?? []).OfType<JsonObject>())
                    if ((string?)meta["permission_decision"]?["decision"] == "reject")
                        VoxLog.Write("Claude (project): stap geweigerd zonder te vragen (" + ((string?)meta["permission_decision"]?["source"] ?? "?") + ")");
                break;
            case "assistant":
                // The CLI writes its own errors as a "<synthetic>" assistant message; the result reports them once.
                if ((string?)ev["message"]?["model"] == "<synthetic>") break;
                if (ClaudeCli.ContextTokens(ev) is > 0 and var size) Interlocked.Exchange(ref _contextTokens, size);
                foreach (var use in (ev["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>().Where(b => (string?)b["type"] == "tool_use"))
                {
                    var tool = (string?)use["name"] ?? "";
                    if (tool == "WebSearch") VoxLog.Write("Claude zocht op het web: " + ((string?)use["input"]?["query"] ?? "(zoekvraag onbekend)"));
                    else if (_project is not null && !tool.StartsWith("mcp__", StringComparison.Ordinal))
                        VoxLog.Write("Claude (project): " + DescribeBuiltInTool(tool, use["input"] as JsonObject));
                }
                var text = ClaudeCli.AssistantText(ev).Trim();
                if (text.Length == 0) break;
                lock (_sync) { _reply.Append(text).Append(' '); _unspoken.Append(text).Append(' '); }
                Emit(new ModelTextEvent(text + " "));
                Speak(final: false);
                break;
            case "result":
                VoxLog.Write("Claude-gesprek " + ClaudeCli.DescribeResult(ev));
                bool replied;
                lock (_sync) replied = _reply.Length > 0;
                if (ev["is_error"]?.GetValue<bool>() == true)
                    Emit(new ModelTextEvent((replied ? "\n" : "") + Friendly((string?)ev["result"] ?? (string?)ev["subtype"] ?? "onbekende fout")));
                _ = FinishTurnAsync();
                break;
        }
    }

    /// <summary>One line about a call of Claude Code's own tools: what it does to which file or command.</summary>
    internal static string DescribeBuiltInTool(string tool, JsonObject? input)
    {
        string? S(string key) => (string?)input?[key];
        var what = tool switch
        {
            "Bash" => S("command"),
            "Read" or "Edit" or "Write" => S("file_path"),
            "Glob" or "Grep" => S("pattern"),
            _ => null,
        };
        if (what is { Length: > 200 }) what = what[..200] + "…";
        return what is null ? tool : $"{tool}: {what}";
    }

    internal static string Friendly(string error) =>
        error.Contains("does not support this model", StringComparison.OrdinalIgnoreCase) || error.Contains("or newer is required", StringComparison.OrdinalIgnoreCase)
            ? "Je Claude-CLI is te oud voor dit model. Werk hem bij in een terminal met: claude update"
            : error.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || error.Contains("/login", StringComparison.OrdinalIgnoreCase)
            ? "De Claude-CLI is niet ingelogd. Open een terminal en voer uit: claude auth login"
            : "Claude gaf een fout: " + error;

    private async Task FinishTurnAsync()
    {
        string reply;
        lock (_sync) { reply = _reply.ToString().Trim(); _reply.Clear(); }
        if (reply.Length > 0) Remember("Vox", reply);
        _lastUse = DateTime.UtcNow;
        Speak(final: true);
        Task speech;
        lock (_sync) speech = _speech;
        try { await speech.ConfigureAwait(false); } catch { }
        lock (_sync) _turns = Math.Max(0, _turns - 1);
        Emit(new TurnCompleteEvent());
    }

    private void OnExited(ClaudeCli cli, string error)
    {
        if (cli != _cli || _disposed) return;
        VoxLog.Write("Claude-CLI gestopt" + (error.Length > 0 ? ": " + error : ""));
        // A kept conversation the CLI cannot continue: the next start begins a new one.
        if (_project is not null && _conversation is not null && error.Contains("conversation", StringComparison.OrdinalIgnoreCase))
        {
            ClaudeProject.ForgetConversation(_project.Folder, _account);
            _conversation = null;
        }
        foreach (var call in _calls.Values) call.TrySetResult((new JsonObject { ["ok"] = false, ["error"] = "Claude is gestopt." }, null));
        bool busy;
        lock (_sync) { busy = _turns > 0; _turns = 0; }
        if (busy)
        {
            Emit(new ModelTextEvent("De Claude-CLI stopte onverwacht" + (error.Length > 0 ? ": " + error.Split('\n')[0] : ".")));
            Emit(new TurnCompleteEvent());
        }
    }

    private void Remember(string who, string text)
    {
        if (who == "Gebruiker") _digest.User(text);
        else _digest.Reply(text);
    }

    private void Speak(bool final)
    {
        if (_tts is not { Available: true } tts || !_speak()) { lock (_sync) _unspoken.Clear(); return; }
        lock (_sync)
        {
            var text = _unspoken.ToString();
            int cut = final ? text.Length : CodexLiveConnection.LastSentenceEnd(text);
            if (cut <= 0) return;
            var sentence = text[..cut].Trim();
            _unspoken.Remove(0, cut);
            if (sentence.Length == 0) return;
            int gen = _generation;
            _speech = _speech.ContinueWith(async _ =>
            {
                if (gen != Volatile.Read(ref _generation)) return;
                var pcm = await tts.SynthesizeAsync(sentence).ConfigureAwait(false);
                for (int i = 0; i < pcm.Length && gen == Volatile.Read(ref _generation); i += 9600)
                    Emit(new AudioChunkEvent(pcm[i..Math.Min(pcm.Length, i + 9600)]));
            }).Unwrap();
        }
    }

    private void Emit(LiveEvent ev)
    {
        try { EventReceived?.Invoke(ev); }
        catch (Exception ex) { Log?.Invoke("Verwerken van Claude-antwoord mislukt: " + ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var call in _calls.Values) call.TrySetResult((new JsonObject { ["ok"] = false, ["error"] = "Gestopt." }, null));
        if (_cli is not null) await _cli.DisposeAsync().ConfigureAwait(false);
        _mcp?.Dispose();
        _tts?.Dispose();
        Closed?.Invoke(new LiveCloseInfo(null, "Gesloten", null));
    }
}
