using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Vox.Audio;
using Vox.Gemini;

namespace Vox.Core.ChatGpt;

/// <summary>
/// "Invoer: ChatGPT": the session's live conversation, on top of ChatGPT turns through Codex. Typed text and spoken
/// requests (cut at pauses by a simple voice detector) become turns with the latest screenshot; ChatGPT hears the
/// recording itself. Answers come back as text and, when a Dutch Windows voice is installed, as speech.
/// </summary>
public sealed class CodexLiveConnection : ILiveConnection, IVoiceSink
{
    internal const string Guide = """
        ## Werken via ChatGPT
        - Bij een opdracht krijg je het actuele schermbeeld (als het veranderd is) en daarna de opdracht: getypte tekst, of een spraakopname met de stem van de gebruiker. Voer uit wat er gezegd wordt.
        - Antwoord kort, in gewone spreektaal (het antwoord kan worden voorgelezen): één of twee zinnen, geen opsommingen, opmaak of links.
        - Je hebt het schermbeeld al: bij de opdracht (of het vorige beeld als het scherm niet veranderd is) en na elke actie. Roep look_at_screen of list_windows niet aan als dat beeld je al vertelt wat je moet weten; elke extra ronde maakt Vox trager.
        - Stuur stappen die bij elkaar horen in één keer (bijv. win, typen met Enter en wait_for) en kijk dan naar het nieuwe beeld.
        """;

    internal const string SilentGuide = """
        - Is een spraakopname niet voor jou bedoeld (een gesprek met iemand anders, geluid, twijfel), roep dan geen functies aan en antwoord met precies één streepje: -
        """;

    private readonly string? _model;
    private readonly Func<bool> _speak;
    private readonly bool _silentAllowed;
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, (JsonNode Rpc, string? Turn)> _calls = new();
    private readonly StringBuilder _reply = new();
    private readonly StringBuilder _unspoken = new();
    private readonly object _sync = new();
    private CodexAppServer? _server;
    private WindowsSpeech? _tts;
    private Task _speech = Task.CompletedTask;
    private string? _threadId;
    private string? _turnId;
    private int _generation;
    private bool _released;   // the reply is not the "not for me" dash: show and speak it
    private byte[]? _image;
    private bool _hasAudio;
    private volatile bool _disposed;
    private int _silenceMs = 700;

    // A fresh conversation now and then: every model step re-reads the whole conversation, screenshots included.
    private string _instructions = "";
    private JsonArray _tools = [];
    private bool _webSearch;
    private DateTime _lastUse = DateTime.UtcNow;
    private long _contextTokens;              // size of the conversation at the last model step
    private readonly ConversationDigest _digest = new(); // what was asked, done and answered, for the next conversation

    /// <summary>After this long without use the provider's cache has expired: the old conversation would be read at full price.</summary>
    internal static readonly TimeSpan FreshAfterIdle = TimeSpan.FromMinutes(5);
    /// <summary>Above this the old screenshots cost more than starting over with a short summary.</summary>
    internal const long FreshAboveTokens = 40_000;

    internal static bool NeedsFreshThread(TimeSpan idle, long contextTokens) => idle > FreshAfterIdle || contextTokens > FreshAboveTokens;

    private void Remember(string who, string text)
    {
        if (who == "Gebruiker") _digest.User(text);
        else _digest.Reply(text);
    }

    /// <summary>Starts a new conversation before a new request when the old one has grown or gone cold.</summary>
    private async Task RenewIfNeededAsync(JsonArray input)
    {
        if (_server is null || !NeedsFreshThread(DateTime.UtcNow - _lastUse, Interlocked.Read(ref _contextTokens))) return;
        var reason = Interlocked.Read(ref _contextTokens) > FreshAboveTokens ? $"gesprek {Interlocked.Read(ref _contextTokens)} tokens" : "lang stil";
        string? recap;
        recap = _digest.Render();
        var id = await _server.StartThreadAsync(ModelId!, _instructions, _tools, _webSearch, CancellationToken.None).ConfigureAwait(false);
        lock (_sync) _threadId = id;
        Interlocked.Exchange(ref _contextTokens, 0);
        if (recap is not null) input.Insert(input.Count - 1, CodexAppServer.TextInput(recap));
        VoxLog.Write($"Nieuw ChatGPT-gesprek ({reason}), met samenvatting van {(recap is null ? 0 : _digest.TurnCount)} opdrachten");
    }

    public event Action<LiveEvent>? EventReceived;
    public event Action<LiveCloseInfo>? Closed;
    public event Action<string>? Log;

    public bool IsReady => _threadId is not null && IsOpen;
    public bool IsOpen => !_disposed && _server is { HasExited: false };
    public string? ModelId { get; private set; }

    /// <param name="speak">Whether answers should be spoken (the response mode).</param>
    /// <param name="silentAllowed">"Alleen reageren op opdrachten": the model may answer "-" to stay silent.</param>
    public CodexLiveConnection(string? model, Func<bool> speak, bool silentAllowed)
    {
        _model = string.IsNullOrWhiteSpace(model) ? null : model;
        _speak = speak;
        _silentAllowed = silentAllowed;
        _ = Task.Run(WorkLoopAsync);
    }

    public async Task ConnectAsync(string apiKey, LiveSessionConfig config, TimeSpan timeout, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        _server = CodexAppServer.Shared;
        _server.Log += OnLog;
        var model = await _server.PickModelAsync(_model, limit.Token).ConfigureAwait(false);
        ModelId = model.Id;
        _hasAudio = model.Audio;
        _silenceMs = Math.Max(600, config.SilenceDurationMs + 200);
        _vad.SilenceMs = _silenceMs;
        _instructions = (config.SystemInstruction ?? "") + "\n\n" + Guide + (_silentAllowed ? SilentGuide : "");
        _tools = CodexAppServer.DynamicTools(config.FunctionDeclarations);
        _webSearch = config.WebSearch;
        _server.Event += OnServerEvent;
        _threadId = await _server.StartThreadAsync(model.Id, _instructions, _tools, _webSearch, limit.Token).ConfigureAwait(false);
        _lastUse = DateTime.UtcNow;
        _tts = new WindowsSpeech("nl");
        Log?.Invoke($"ChatGPT-gesprek gestart met {model.Id}" + (_tts.Available ? $", stem {_tts.VoiceName}" : ", geen Nederlandse Windows-stem: antwoorden alleen als tekst"));
    }

    private void OnLog(string line) => Log?.Invoke(line);

    // ================================================================== input

    public void SendImage(ReadOnlySpan<byte> jpeg)
    {
        var copy = jpeg.ToArray();
        lock (_sync) _image = copy;
    }

    public void SendText(string text, bool useClientContent = false) => Submit(CodexAppServer.TextInput(text));

    public void SendAudio(ReadOnlySpan<byte> pcm16k) => _vad.Push(pcm16k, this);

    public void SendAudioStreamEnd() => _vad.Flush(this);

    public void SendToolResponse(string id, string name, JsonObject response, string? scheduling, byte[]? image)
    {
        _digest.Result(id, response);
        if (_server is null || _threadId is null || !_calls.TryRemove(id, out var call)) return;
        string? turn = call.Turn;
        if (turn is null) lock (_sync) turn = _turnId;
        _ = _server.RespondToolAsync(_threadId, turn, call.Rpc, name, response, image);
    }

    void IVoiceSink.OnUtterance(byte[] pcm)
    {
        Emit(new InputTranscriptEvent("🎤"));
        if (!_hasAudio)
        {
            Emit(new ModelTextEvent($"Het ChatGPT-model {ModelId} kan geen spraak verstaan. Typ je opdracht, of kies in de instellingen een model dat audio hoort."));
            Emit(new TurnCompleteEvent());
            return;
        }
        Submit(CodexAppServer.AudioInput(pcm));
    }

    void IVoiceSink.OnSpeechStart()
    {
        // The user talks over the spoken answer: stop speaking (like Gemini's barge-in).
        bool speaking;
        lock (_sync) speaking = !_speech.IsCompleted || _turnId is not null;
        if (speaking) { Interlocked.Increment(ref _generation); Emit(new InterruptedEvent()); }
    }

    /// <summary>Queues a request: a new turn, or (while ChatGPT is still busy) extra input for the running turn.</summary>
    private void Submit(JsonObject request)
    {
        byte[]? image;
        lock (_sync) { image = _image; _image = null; }
        var input = new JsonArray();
        if (image is not null) input.Add(CodexAppServer.ImageInput(image));
        input.Add(request);
        // Vox's own messages ("[Controle door Vox] ...") are not requests of the user.
        if ((string?)request["type"] == "audio") Remember("Gebruiker", "(gesproken opdracht)");
        else if ((string?)request["text"] is { } text && !text.StartsWith('[')) Remember("Gebruiker", text);
        _work.Writer.TryWrite(() => StartOrSteerAsync(input));
    }

    private async Task StartOrSteerAsync(JsonArray input)
    {
        if (_server is null || _threadId is null || _disposed) return;
        string? running;
        lock (_sync) running = _turnId;
        if (running is not null)
        {
            try
            {
                await _server.RequestAsync("turn/steer", new JsonObject { ["threadId"] = _threadId, ["expectedTurnId"] = running, ["input"] = input }).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) { Log?.Invoke("Bijsturen lukte niet, nieuwe beurt: " + ex.Message); }
        }
        lock (_sync)
        {
            _reply.Clear();
            _unspoken.Clear();
            _released = !_silentAllowed;
            _generation++;
        }
        try
        {
            try { await RenewIfNeededAsync(input).ConfigureAwait(false); }
            catch (Exception ex) { Log?.Invoke("Nieuw gesprek starten mislukt, het oude loopt door: " + ex.Message); }
            _lastUse = DateTime.UtcNow;
            var res = await _server.RequestAsync("turn/start", new JsonObject { ["threadId"] = _threadId, ["input"] = input.DeepClone(), ["effort"] = "low" }).ConfigureAwait(false);
            lock (_sync) _turnId ??= (string?)res?["turn"]?["id"];
        }
        catch (Exception ex)
        {
            Emit(new ModelTextEvent("ChatGPT gaf een fout: " + ex.Message));
            Emit(new TurnCompleteEvent());
        }
    }

    private async Task WorkLoopAsync()
    {
        await foreach (var work in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { Log?.Invoke("ChatGPT: " + ex.Message); }
        }
    }

    // ================================================================== output

    private void OnServerEvent(string method, JsonObject? p, JsonNode? id)
    {
        if (p is null || (string?)p["threadId"] != _threadId || _disposed) return;
        var turn = (string?)p["turnId"] ?? (string?)p["turn"]?["id"];
        lock (_sync) if (turn is not null && _turnId is null && method != "turn/completed") _turnId = turn;
        switch (method)
        {
            case "item/tool/call" when id is not null:
                var callId = "c" + id.ToJsonString();
                _calls[callId] = (id, turn);
                var args = (p["arguments"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
                _digest.Call(callId, (string?)p["tool"] ?? "", args);
                Emit(new ToolCallEvent([new FunctionCall(callId, (string?)p["tool"] ?? "", args)]));
                break;
            case "item/agentMessage/delta" when (string?)p["delta"] is { } delta:
                OnText(delta, final: false);
                break;
            case "item/completed" when ((string?)p["item"]?["type"] == "agentMessage" && (string?)p["item"]?["text"] is { } full):
                bool none;
                lock (_sync) none = _reply.Length == 0;
                if (none) OnText(full, final: false);
                lock (_sync) _reply.Append(' ');
                break;
            case "thread/tokenUsage/updated":
                if (CodexAppServer.DescribeUsage(p) is { } usage) VoxLog.Write("ChatGPT-gesprek " + usage);
                if (p["tokenUsage"]?["last"]?["inputTokens"] is JsonValue size && size.TryGetValue<long>(out var tokens))
                    Interlocked.Exchange(ref _contextTokens, tokens);
                break;
            case "item/completed" when ((string?)p["item"]?["type"] == "webSearch"):
                VoxLog.Write("ChatGPT zocht op het web: " + (((string?)p["item"]?["query"] is { Length: > 0 } q) ? q : "(zoekvraag onbekend)"));
                break;
            case "turn/completed":
                _ = FinishTurnAsync(turn, (string?)p["turn"]?["status"] ?? "completed", (string?)p["turn"]?["error"]?["message"]);
                break;
        }
    }

    private void OnText(string delta, bool final)
    {
        string? show = null;
        lock (_sync)
        {
            _reply.Append(delta);
            if (!_released)
            {
                var sofar = _reply.ToString().Trim();
                // Wait until it is clear whether the answer is just "-" (not meant for Vox).
                if (sofar.Length >= 2 && !IsSilent(sofar)) { _released = true; show = _reply.ToString(); }
            }
            else show = delta;
            if (show is not null) _unspoken.Append(show);
        }
        if (show is null) return;
        Emit(new ModelTextEvent(show));
        SpeakCompleteSentences(final);
    }

    internal static bool IsSilent(string reply) => reply.Trim() is "-" or "–" or "—" or "";

    private async Task FinishTurnAsync(string? turn, string status, string? error)
    {
        string reply;
        bool released;
        lock (_sync)
        {
            if (turn is not null && _turnId is not null && turn != _turnId) return;
            _turnId = null;
            reply = _reply.ToString().Trim();
            released = _released;
        }
        if (!released && !IsSilent(reply))
        {
            lock (_sync) { _released = true; _unspoken.Append(reply); }
            Emit(new ModelTextEvent(reply));
        }
        if (!IsSilent(reply)) Remember("Vox", reply);
        _lastUse = DateTime.UtcNow;
        if (status is "failed") Emit(new ModelTextEvent("ChatGPT gaf een fout: " + (error ?? status)));
        if (status is "interrupted") return;
        SpeakCompleteSentences(final: true);
        Task speech;
        lock (_sync) speech = _speech;
        try { await speech.ConfigureAwait(false); } catch { }
        Emit(new TurnCompleteEvent());
    }

    private void SpeakCompleteSentences(bool final)
    {
        if (_tts is not { Available: true } tts || !_speak()) { lock (_sync) _unspoken.Clear(); return; }
        string? sentence;
        lock (_sync)
        {
            var text = _unspoken.ToString();
            int cut = final ? text.Length : LastSentenceEnd(text);
            if (cut <= 0) return;
            sentence = text[..cut].Trim();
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

    internal static int LastSentenceEnd(string text)
    {
        for (int i = text.Length - 2; i >= 0; i--)
            if (text[i] is '.' or '!' or '?' or ':' or '\n' && char.IsWhiteSpace(text[i + 1])) return i + 1;
        return 0;
    }

    private void Emit(LiveEvent ev)
    {
        try { EventReceived?.Invoke(ev); }
        catch (Exception ex) { Log?.Invoke("Verwerken van ChatGPT-antwoord mislukt: " + ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _work.Writer.TryComplete();
        if (_server is not null)
        {
            _server.Event -= OnServerEvent;
            _server.Log -= OnLog;
            string? turn;
            lock (_sync) turn = _turnId;
            if (turn is not null && _threadId is not null)
                try { await _server.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = _threadId, ["turnId"] = turn }, TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _tts?.Dispose();
        Closed?.Invoke(new LiveCloseInfo(null, "Gesloten", null));
    }

    // ================================================================== voice detection

    private readonly VoiceDetector _vad = new();

    /// <summary>
    /// Cuts the microphone stream into spoken requests: speech starts after ~120 ms above the noise floor and ends after
    /// a pause. A little audio before the start is kept so the first syllable is not lost.
    /// </summary>
    internal sealed class VoiceDetector
    {
        private const int Rate = 16000;
        private readonly List<byte> _speech = [];
        private readonly Queue<byte[]> _preroll = new();
        private int _prerollBytes;
        private double _noise = 300;
        private int _loudMs, _quietMs, _voicedMs;
        private bool _inSpeech;

        public int SilenceMs { get; set; } = 700;
        public const int MaxMs = 30000;

        public void Push(ReadOnlySpan<byte> pcm, IVoiceSink owner)
        {
            if (pcm.Length < 2) return;
            int ms = pcm.Length / 2 * 1000 / Rate;
            double rms = Rms(pcm);
            double threshold = Math.Max(_noise * 3.0, 450);
            bool loud = rms > threshold;
            if (!_inSpeech)
            {
                _noise = loud ? _noise : _noise * 0.97 + rms * 0.03;
                var copy = pcm.ToArray();
                _preroll.Enqueue(copy); _prerollBytes += copy.Length;
                while (_prerollBytes > Rate * 2 * 4 / 10) _prerollBytes -= _preroll.Dequeue().Length; // 400 ms
                _loudMs = loud ? _loudMs + ms : 0;
                if (_loudMs >= 120)
                {
                    _inSpeech = true;
                    _quietMs = 0;
                    _voicedMs = _loudMs;
                    foreach (var b in _preroll) _speech.AddRange(b);
                    _preroll.Clear(); _prerollBytes = 0;
                    owner.OnSpeechStart();
                }
                return;
            }
            _speech.AddRange(pcm.ToArray());
            if (loud) { _voicedMs += ms; _quietMs = 0; } else _quietMs += ms;
            if (_quietMs >= SilenceMs || _speech.Count / 2 * 1000 / Rate >= MaxMs) End(owner);
        }

        public void Flush(IVoiceSink owner) { if (_inSpeech) End(owner); }

        private void End(IVoiceSink owner)
        {
            var audio = _speech.ToArray();
            bool enough = _voicedMs >= 250;
            _speech.Clear();
            _inSpeech = false;
            _loudMs = _quietMs = _voicedMs = 0;
            if (enough) owner.OnUtterance(audio);
        }

        internal static double Rms(ReadOnlySpan<byte> pcm)
        {
            double sum = 0;
            int n = pcm.Length / 2;
            for (int i = 0; i < n; i++) { short s = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)); sum += (double)s * s; }
            return n == 0 ? 0 : Math.Sqrt(sum / n);
        }
    }
}

/// <summary>Receives what the voice detector hears: the start of speech and a finished spoken request.</summary>
internal interface IVoiceSink
{
    void OnSpeechStart();
    void OnUtterance(byte[] pcm);
}
