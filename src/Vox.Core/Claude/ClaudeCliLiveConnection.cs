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
    private readonly Func<ImportantAction, CancellationToken, Task<bool>>? _ask;
    private readonly ProjectTranscript? _transcript; // projectmodus: the whole conversation for the chat window
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _questions = new(); // open can_use_tool requests
    private readonly ConcurrentDictionary<string, (string Name, string Display)> _steps = new(); // Claude Code's own tool calls
    private string? _conversation; // projectmodus: the CLI's session id, kept per folder
    private volatile bool _auto; // auto mode: asked for, and the CLI has it
    private bool _restart; // the CLI turned out to have no auto mode: the next request starts it with the ordinary rules
    private TaskCompletionSource<string?>? _modeAnswer; // null = the CLI has the mode, else why not
    private string _instruction = "";
    private readonly PlanSync? _plan;
    private volatile bool _planFresh; // Claude may not know the plan: the next request tells it
    private string? _copy; // the copy this conversation was continued from, to delete once the CLI has its own

    /// <summary>Projectmodus: the folder Claude works in (null: shielded).</summary>
    public string? ProjectFolder => _project?.Folder;

    /// <summary>The process id of the running CLI; 0 when none.</summary>
    public int CliProcessId => _cli is { HasExited: false } cli ? cli.ProcessId : 0;

    /// <param name="project">Projectmodus: Claude works as Claude Code in this folder (null: shielded, as before).</param>
    /// <param name="ask">Projectmodus: asks the user in the confirmation popup (true = yes); null refuses what the CLI asks.</param>
    public ClaudeCliLiveConnection(string? model, Func<bool> speak, string? account = null, ClaudeProjectOptions? project = null,
        Func<ImportantAction, CancellationToken, Task<bool>>? ask = null, ProjectTranscript? transcript = null, PlanSync? plan = null)
    {
        _plan = project is null ? null : plan;
        _account = account;
        _project = project;
        _ask = ask;
        _transcript = project is null ? null : transcript;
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
            throw new InvalidOperationException($"De projectmap {_project.Folder} kan niet: {bad} Kies in het chatvenster een andere map, of sluit het om zonder project te werken.");
        _instruction = config.SystemInstruction ?? "";
        _auto = _project is { Auto: true };
        _webSearch = config.WebSearch;
        _mcp = new VoxMcpServer(config.FunctionDeclarations, HandleToolAsync);
        StartCli();
        if (_auto && await AutoModeProblemAsync(limit.Token).ConfigureAwait(false) is { } noAuto)
        {
            AutoModeOff(noAuto);
            var first = _cli!;
            StartCli(); // nothing was sent yet: the same conversation, with the ordinary rules
            await first.DisposeAsync().ConfigureAwait(false);
        }
        _tts = new WindowsSpeech("nl");
        var who = await ClaudeCli.DescribeAccountAsync(_account, limit.Token).ConfigureAwait(false);
        Log?.Invoke($"Claude-gesprek (abonnement, CLI, {who}) gestart met {ModelId}"
            + (_project is null ? "" : $", projectmodus in {_project.Folder} ({(_conversation is null ? "nieuw gesprek" : "gesprek " + _conversation + " hervat")}, effort {_project.Effort}{(_auto ? ", auto-modus" : "")})")
            + (_tts.Available ? $", stem {_tts.VoiceName}" : ", geen Nederlandse Windows-stem: antwoorden alleen als tekst"));
    }

    /// <summary>
    /// Whether the CLI really has the auto mode: an administrator can switch it off and not every model has it. Its
    /// start message says "auto" even then (measured), so Vox asks. Null: it has it, or did not answer in time.
    /// </summary>
    private async Task<string?> AutoModeProblemAsync(CancellationToken ct)
    {
        _modeAnswer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _cli!.SetPermissionMode("auto");
            return await _modeAnswer.Task.WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            VoxLog.Write("Auto-modus: geen antwoord van de CLI (" + ex.Message + ")");
            return null;
        }
    }

    private void AutoModeOff(string why)
    {
        _auto = false;
        VoxLog.Write("Auto-modus niet beschikbaar: " + why);
        _transcript?.Note("De auto-modus is niet beschikbaar voor dit account of model. Vox vraagt toestemming per opdracht.");
    }

    /// <summary>The answer to the question for a mode: null when the CLI has it, else its reason.</summary>
    internal static string? ModeProblem(JsonObject response) =>
        (string?)response["subtype"] == "success" ? null : (string?)response["error"] ?? "onbekende reden";

    private void StartCli()
    {
        _restart = false;
        _system = _instruction + "\n\n" + Guide + (_project is null ? "" : "\n\n" + ClaudeProject.Guide(_project.Folder, _project.WholeComputer, _auto, _project.Screen));
        ClaudeCli cli;
        if (_project is null) cli = ClaudeCli.Start(ModelId, _system, _mcp!, _webSearch, _account);
        else
        {
            _conversation = ClaudeProject.Conversation(_project.Folder, _account);
            cli = ClaudeCli.Start(ModelId, _system, _mcp!, _webSearch, _account, _project.Effort, _project with
            {
                Auto = _auto, ResumeId = _conversation, Fork = _conversation is not null && ClaudeProject.NeedsFork(_project.Folder, _account, _conversation),
            });
            _transcript?.Begin(_project.Folder, _conversation, _conversation is null ? null : ClaudeProject.ConversationFile(_conversation, _account));
        }
        cli.Event += ev => OnEvent(cli, ev);
        cli.Exited += err => OnExited(cli, err);
        _cli = cli;
        _contextTokens = 0;
        _planFresh = true;
    }

    // ================================================================== input

    public void SendImage(ReadOnlySpan<byte> jpeg)
    {
        var copy = jpeg.ToArray();
        lock (_sync) _image = copy;
    }

    public void SendText(string text, bool useClientContent = false) => SendRequest(text, []);

    /// <summary>A request with the images the user added; the text may be empty then.</summary>
    public void SendRequest(string text, IReadOnlyList<AttachedImage> images)
    {
        // Vox's own messages ("[Controle door Vox] ...") are not requests of the user.
        bool ours = VoxMessages.IsOurs(text);
        if (!ours) Remember("Gebruiker", images.Count == 0 ? text : $"{text} [{AttachedImage.Label(images.Count).ToLowerInvariant()} bijgevoegd]".Trim());
        // The id under which the request is kept: the chat window can go back to it.
        string? uuid = _transcript is null || ours ? null : Guid.NewGuid().ToString();
        if (uuid is not null) _transcript!.UserSaid(text, uuid, images);
        else if (ours) _transcript?.VoxSaid(text);
        var content = new JsonArray();
        lock (_sync)
        {
            if (_image is not null) content.Add(ClaudeCli.Image(_image));
            _image = null;
        }
        if (_transcript?.TakeUndoNote() is { } undone) content.Add(ClaudeCli.Text(undone));
        if (!ours && _plan is not null)
        {
            var plan = _plan.ForRequest(_planFresh);
            _planFresh = false;
            if (plan is not null) content.Add(ClaudeCli.Text($"<system-reminder>{plan}</system-reminder>"));
        }
        if (images.Count > 0)
        {
            content.Add(ClaudeCli.Text(AttachedImage.Note(images.Count)));
            foreach (var image in images) content.Add(image.Block());
            VoxLog.Write($"Vraag met {images.Count} afbeelding(en), {images.Sum(i => i.Data.Length) / 1024} KB");
        }
        if (text.Length > 0) content.Add(ClaudeCli.Text(text));
        Submit(content, uuid);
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

    private void Submit(JsonArray content, string? uuid = null)
    {
        if (_disposed) return;
        bool idle;
        lock (_sync) idle = _turns == 0;
        if (idle)
        {
            lock (_sync) { _reply.Clear(); _unspoken.Clear(); _generation++; }
            _interrupted = false;
            RenewIfNeeded(content);
            if (_project is not null) StartProgress();
        }
        lock (_sync) _turns++;
        _lastUse = DateTime.UtcNow;
        try { _cli!.Send(content, uuid); }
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
            if (!stopped && !_restart) return;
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
        Interlocked.Increment(ref _stepCount);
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
        if (_transcript is not null && (string?)ev["type"] is "user" or "assistant" or "system" or "result")
        {
            try { _transcript.Apply(ev); } catch (Exception ex) { VoxLog.Write("Projectgesprek bijwerken mislukt: " + ex.Message); }
        }
        switch ((string?)ev["type"])
        {
            case "control_response" when ev["response"] is JsonObject answer && (string?)answer["request_id"] == ClaudeCli.ModeRequest:
                _modeAnswer?.TrySetResult(ModeProblem(answer));
                break;
            case "system" when (string?)ev["subtype"] == "status" && (string?)ev["permissionMode"] is { } mode && mode != "auto" && _auto && cli == _cli:
                // Switched off while running: this turn the CLI asks about everything, the next request starts it anew.
                AutoModeOff("de CLI ging over op " + mode);
                _restart = true;
                break;
            case "system" when (string?)ev["subtype"] == "init":
                if (_project is not null && (string?)ev["session_id"] is { Length: > 0 } session && session != _conversation)
                {
                    if (_conversation is not null && ClaudeProject.NeedsFork(_project.Folder, _account, _conversation)) _copy = _conversation;
                    ClaudeProject.SaveConversation(_project.Folder, _account, session, replaces: _conversation);
                    var before = _conversation;
                    _conversation = session;
                    _transcript?.SetConversation(session);
                    ProjectPlans.Rename(_project.Folder, before, session);
                }
                break;
            case "system" when (string?)ev["subtype"] == "compact_boundary":
                _planFresh = true;
                break;
            case "control_request" when _project is not null && IsQuestion(ev):
                _ = AnswerQuestionAsync(cli, ev);
                break;
            case "control_cancel_request":
                // The CLI no longer needs the answer (e.g. after an interrupt): close the popup.
                if ((string?)ev["request_id"] is { } cancelled && _questions.TryRemove(cancelled, out var question)) question.Cancel();
                break;
            case "user" when _project is not null:
                OnStepResults(ev);
                break;
            case "assistant":
                // The CLI writes its own errors as a "<synthetic>" assistant message; the result reports them once.
                if ((string?)ev["message"]?["model"] == "<synthetic>") break;
                if (ClaudeCli.ContextTokens(ev) is > 0 and var size) Interlocked.Exchange(ref _contextTokens, size);
                foreach (var use in (ev["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>().Where(b => (string?)b["type"] == "tool_use"))
                {
                    var tool = (string?)use["name"] ?? "";
                    if (tool == "WebSearch") VoxLog.Write("Claude zocht op het web: " + ((string?)use["input"]?["query"] ?? "(zoekvraag onbekend)"));
                    else if (_project is not null && !tool.StartsWith("mcp__", StringComparison.Ordinal) && (string?)use["id"] is { } stepId)
                    {
                        var input = use["input"] as JsonObject;
                        VoxLog.Write("Claude (project): " + DescribeBuiltInTool(tool, input));
                        var display = DisplayStep(tool, input, _project.Folder);
                        _steps[stepId] = (tool, display);
                        Interlocked.Increment(ref _stepCount);
                        Emit(new ExternalStepEvent(stepId, tool, display));
                    }
                }
                var text = ClaudeCli.AssistantText(ev).Trim();
                string spoken = text;
                if (_project is not null && text.Length > 0)
                {
                    // The chat window shows the markup and the buttons; the overlay and the voice get plain words and the question.
                    var (answer, next) = NextStep.Split(text);
                    text = (Markdown.Plain(answer) + (next is null ? "" : "\n\n" + next.Question)).Trim();
                    spoken = Markdown.Spoken(answer, next?.Question);
                }
                if (text.Length == 0) break;
                lock (_sync)
                {
                    _reply.Append(text).Append(' ');
                    // Projectmodus: a turn can take minutes of work with notes in between; only the last words are read out.
                    if (_project is not null) _unspoken.Clear();
                    _unspoken.Append(spoken).Append(' ');
                }
                Emit(new ModelTextEvent(text + " "));
                if (_project is null) Speak(final: false);
                break;
            case "result":
                VoxLog.Write("Claude-gesprek " + ClaudeCli.DescribeResult(ev));
                // The CLI has its own conversation now: Vox's copy of the one from Claude Code is no longer needed.
                if (_copy is { } copy && _conversation is not null && copy != _conversation && ClaudeProject.ConversationExists(_conversation, _account))
                {
                    _copy = null;
                    ClaudeProject.DeleteCopy(copy, _account);
                }
                bool replied;
                lock (_sync) replied = _reply.Length > 0;
                if (ev["is_error"]?.GetValue<bool>() == true)
                    Emit(new ModelTextEvent((replied ? "\n" : "") + (_interrupted ? "Onderbroken." : Friendly((string?)ev["result"] ?? (string?)ev["subtype"] ?? "onbekende fout"))));
                int handled;
                lock (_sync) handled = _turns; // every request sent until now: they joined this turn
                _ = FinishTurnAsync(handled);
                break;
        }
    }

    // ================================================================== projectmodus: questions, steps, interrupt

    private static bool IsQuestion(JsonObject ev) => (string?)ev["request"]?["subtype"] == "can_use_tool";

    /// <summary>A question of the CLI (can_use_tool): decided by the rules, or put to the user in the popup.</summary>
    private async Task AnswerQuestionAsync(ClaudeCli cli, JsonObject ev)
    {
        var requestId = (string?)ev["request_id"];
        var request = ev["request"] as JsonObject;
        if (requestId is null || request is null || _project is null) return;
        var tool = (string?)request["tool_name"] ?? "";
        var input = request["input"] as JsonObject;
        var decision = ClaudePermissions.Decide(_project.Folder, tool, input, (string?)request["decision_reason_type"]);
        // The user is deciding whether to interrupt Vox: until then Claude's own steps wait too.
        try { await Vox.Automation.InputPause.WaitAsync().ConfigureAwait(false); }
        catch (Vox.Automation.InputInterruptedException) { }
        catch (OperationCanceledException) { decision = new PermissionDecision.Deny("De gebruiker heeft Vox onderbroken."); }
        JsonObject response;
        switch (decision)
        {
            case PermissionDecision.Allow:
                response = ClaudePermissions.Response(true, input);
                break;
            case PermissionDecision.Deny deny:
                response = ClaudePermissions.Response(false, input, deny.Message);
                break;
            case PermissionDecision.Ask ask when _ask is null:
                VoxLog.Write("Claude (project): vraag zonder popup geweigerd: " + ask.Action.What);
                response = ClaudePermissions.Response(false, input, ClaudePermissions.CannotAsk);
                break;
            case PermissionDecision.Ask ask:
                using (var cts = new CancellationTokenSource())
                {
                    _questions[requestId] = cts;
                    bool yes, cancelled = false;
                    try { yes = await _ask(ask.Action, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { yes = false; }
                    catch (Exception ex) { VoxLog.Write("Toestemming vragen mislukt: " + ex.Message); yes = false; }
                    finally { cancelled = cts.IsCancellationRequested && !_questions.ContainsKey(requestId); _questions.TryRemove(requestId, out _); }
                    VoxLog.Write($"Claude (project): {ask.Action.Title} {ask.Action.What} → {(cancelled ? "vraag vervallen" : yes ? "ja" : "nee")}");
                    _transcript?.Note($"{ask.Action.Title} {ask.Action.What} → {(cancelled ? "vraag vervallen" : yes ? "toegestaan" : "geweigerd")}", aboutStep: true);
                    if (cancelled) return; // the CLI withdrew the question: no answer
                    response = ClaudePermissions.Response(yes, input, ClaudePermissions.Refused);
                }
                break;
            default:
                return;
        }
        if (cli != _cli || _disposed || cli.HasExited) return;
        try { cli.Respond(requestId, response); }
        catch (Exception ex) { VoxLog.Write("Antwoord aan de Claude-CLI mislukt: " + ex.Message); }
    }

    /// <summary>Results of Claude Code's own tools: each step in the overlay gets its ✓ or ✗.</summary>
    private void OnStepResults(JsonObject ev)
    {
        foreach (var block in (ev["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>().Where(b => (string?)b["type"] == "tool_result"))
        {
            if ((string?)block["tool_use_id"] is not { } id || !_steps.TryRemove(id, out var step)) continue;
            bool failed = block["is_error"] is JsonValue v && v.TryGetValue<bool>(out var e) && e;
            string? message = null;
            if (failed)
            {
                var content = block["content"] is JsonValue s && s.TryGetValue<string>(out var str) ? str
                    : string.Concat((block["content"] as JsonArray ?? []).OfType<JsonObject>().Select(c => (string?)c["text"] ?? ""));
                message = _interrupted ? "onderbroken" : FirstLine(content, 160);
                VoxLog.Write($"Claude (project): {step.Display} mislukt of geweigerd: {message}");
            }
            Emit(new ExternalStepEvent(id, step.Name, step.Display, !failed, message));
        }
    }

    /// <summary>Stops what Claude is doing (the noodstop): the CLI ends the turn, the conversation stays.</summary>
    public void Interrupt(string? reason = null)
    {
        foreach (var question in _questions.Values) question.Cancel();
        bool busy;
        lock (_sync) busy = _turns > 0;
        if (!busy || _cli is not { HasExited: false } cli) return;
        _interrupted = true;
        _transcript?.Note(reason is not null && reason.Contains("muis") ? "Onderbroken: je bewoog de muis." : reason is not null && reason.Contains("zei stop") ? "Onderbroken: je zei stop." : "Onderbroken met de noodstop.");
        try { cli.Interrupt(); VoxLog.Write("Claude-CLI onderbroken" + (reason is null ? "" : ": " + reason)); }
        catch (Exception ex) { VoxLog.Write("Onderbreken van de Claude-CLI mislukt: " + ex.Message); }
    }

    /// <summary>A step of Claude Code's own tools as the overlay shows it, in Dutch, with paths relative to the project.</summary>
    internal static string DisplayStep(string tool, JsonObject? input, string folder)
    {
        string? S(string key) => (string?)input?[key];
        string Rel(string? path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                var full = Path.GetFullPath(path, folder);
                return ClaudePermissions.IsInside(full, folder) ? Path.GetRelativePath(folder, full) : full;
            }
            catch { return path; }
        }
        var line = tool switch
        {
            "Bash" or "PowerShell" => "Voert uit: " + FirstLine(S("command") ?? "", 120),
            "Read" => "Leest " + Rel(S("file_path")),
            "Edit" => "Bewerkt " + Rel(S("file_path")),
            "Write" => "Schrijft " + Rel(S("file_path")),
            "Glob" => "Zoekt bestanden: " + S("pattern"),
            "Grep" => "Zoekt in bestanden: " + S("pattern"),
            "WebSearch" => "Zoekt op het web: " + S("query"),
            _ => tool.Split("__", 3) is ["mcp", var server, var function] ? $"{server}: {function}" : tool, // a connector of the user's own Claude Code
        };
        return line.TrimEnd(' ', ':');
    }

    internal static string FirstLine(string text, int max)
    {
        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length <= max ? line : line[..max] + "…";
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

    private async Task FinishTurnAsync(int handled)
    {
        string reply;
        lock (_sync) { reply = _reply.ToString().Trim(); _reply.Clear(); }
        if (reply.Length > 0) Remember("Vox", reply);
        _lastUse = DateTime.UtcNow;
        Speak(final: true);
        Task speech;
        lock (_sync) speech = _speech;
        try { await speech.ConfigureAwait(false); } catch { }
        bool done;
        // A message sent while Claude was busy joins the running turn (measured: one result for both), so a result
        // ends every request sent so far; one that arrives just after it gets a result of its own.
        lock (_sync) { _turns = Math.Max(0, _turns - Math.Max(1, handled)); done = _turns == 0; }
        if (done) { StopProgress(); _transcript?.SetBusy(false); }
        Emit(new TurnCompleteEvent());
    }

    // ================================================================== projectmodus: progress

    /// <summary>After this long a project turn gets a line about its progress, and again every interval.</summary>
    internal static readonly TimeSpan ProgressAfter = TimeSpan.FromSeconds(30);
    private Timer? _progress;
    private DateTime _turnStartUtc;
    private int _stepCount;
    private volatile bool _interrupted; // the noodstop stopped this turn: its error result is no error

    private void StartProgress()
    {
        lock (_sync)
        {
            _turnStartUtc = DateTime.UtcNow;
            _stepCount = 0;
            _progress?.Dispose();
            _progress = new Timer(_ => ReportProgress(), null, ProgressAfter, ProgressAfter);
        }
    }

    private void StopProgress()
    {
        lock (_sync) { _progress?.Dispose(); _progress = null; }
    }

    private void ReportProgress()
    {
        if (_disposed || _project is null) return;
        TimeSpan busy;
        lock (_sync)
        {
            if (_turns == 0) return;
            busy = DateTime.UtcNow - _turnStartUtc;
        }
        Emit(new ProgressEvent(ProgressLine(ClaudeProject.Name(_project.Folder), busy, Volatile.Read(ref _stepCount))));
    }

    internal static string ProgressLine(string project, TimeSpan busy, int steps)
    {
        var time = busy.TotalMinutes < 1 ? $"{(int)busy.TotalSeconds} s" : $"{(int)busy.TotalMinutes} min";
        return $"Claude werkt aan {project} ({time}, {steps} {(steps == 1 ? "stap" : "stappen")}). Noodstop onderbreekt.";
    }

    private void OnExited(ClaudeCli cli, string error)
    {
        if (cli != _cli || _disposed) return;
        VoxLog.Write("Claude-CLI gestopt" + (error.Length > 0 ? ": " + error : ""));
        // A kept conversation the CLI cannot continue: the next start begins a new one.
        if (_project is not null && _conversation is not null && error.Contains("conversation", StringComparison.OrdinalIgnoreCase))
        {
            ClaudeProject.RemoveConversation(_project.Folder, _account, _conversation);
            _conversation = null;
        }
        foreach (var call in _calls.Values) call.TrySetResult((new JsonObject { ["ok"] = false, ["error"] = "Claude is gestopt." }, null));
        bool busy;
        lock (_sync) { busy = _turns > 0; _turns = 0; }
        StopProgress();
        _transcript?.SetBusy(false);
        if (busy)
        {
            Emit(new ModelTextEvent("De Claude-CLI stopte onverwacht" + (error.Length > 0 ? ": " + error.Split('\n')[0] : ".")));
            _transcript?.Note("De Claude-CLI stopte onverwacht" + (error.Length > 0 ? ": " + error.Split('\n')[0] : "."), error: true);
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
        foreach (var question in _questions.Values) question.Cancel();
        StopProgress();
        if (_cli is not null) await _cli.DisposeAsync().ConfigureAwait(false);
        _mcp?.Dispose();
        _tts?.Dispose();
        Closed?.Invoke(new LiveCloseInfo(null, "Gesloten", null));
    }
}
