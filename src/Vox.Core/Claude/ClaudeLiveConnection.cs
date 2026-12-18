using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Vox.Audio;
using Vox.Core.ChatGpt;
using Vox.Gemini;

namespace Vox.Core.Claude;

/// <summary>
/// "Invoer: Claude": the session's live conversation on top of Claude (Anthropic API). Typed requests go in with the
/// latest screenshot; Claude answers in text (spoken by a Dutch Windows voice when installed) and calls Vox's
/// functions directly. Claude does not hear audio: speech gets a short notice instead.
/// </summary>
public sealed class ClaudeLiveConnection : ILiveConnection, IVoiceSink
{
    internal const string Guide = """
        ## Werken via Claude
        - Bij een opdracht krijg je het actuele schermbeeld (als het veranderd is) en daarna de getypte opdracht. Voer uit wat er gevraagd wordt.
        - Antwoord kort, in gewone spreektaal (het antwoord kan worden voorgelezen): één of twee zinnen, geen opsommingen, opmaak of links.
        - Na elke actie zit het nieuwe schermbeeld bij het resultaat. Roep look_at_screen of list_windows niet aan als dat beeld je al vertelt wat je moet weten; elke extra ronde maakt Vox trager.
        - Roep stappen die bij elkaar horen in één keer aan (bijv. win, typen met Enter en wait_for): Vox voert ze op volgorde uit en stopt bij de eerste die mislukt. Kijk daarna naar het nieuwe beeld.
        """;

    internal const string NoSpeechNotice =
        "Claude kan geen spraak verstaan. Typ je opdracht in de Vox-balk, of kies in de instellingen Gemini of ChatGPT voor de invoer; Claude kan dan wel de besturing doen.";

    private readonly string? _apiKey;
    private readonly string? _model;
    private readonly Func<bool> _speak;
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sync = new();
    private readonly HashSet<string> _pending = [];               // tool calls of the last step still running
    private readonly List<BetaContentBlockParam> _results = [];   // their results so far
    private readonly List<BetaContentBlockParam> _queued = [];    // requests typed while Claude was busy
    private readonly ConversationDigest _digest = new();          // what was asked, done and answered, for a fresh conversation
    private readonly StringBuilder _unspoken = new();
    private readonly CodexLiveConnection.VoiceDetector _vad = new();
    private ClaudeChat? _chat;
    private WindowsSpeech? _tts;
    private Task _speech = Task.CompletedTask;
    private byte[]? _image;
    private bool _busy;
    private int _generation;
    private DateTime _lastUse = DateTime.UtcNow;
    private DateTime _lastNotice = DateTime.MinValue;
    private volatile bool _disposed;

    public event Action<LiveEvent>? EventReceived;
    public event Action<LiveCloseInfo>? Closed;
    public event Action<string>? Log;

    public bool IsReady => _chat is not null && IsOpen;
    public bool IsOpen => !_disposed;
    public string? ModelId => _chat?.Model;

    /// <param name="apiKey">Anthropic API key; empty: the environment variable or Anthropic's CLI sign-in.</param>
    /// <param name="speak">Whether answers should be spoken (the response mode).</param>
    public ClaudeLiveConnection(string? apiKey, string? model, Func<bool> speak)
    {
        _apiKey = apiKey;
        _model = model;
        _speak = speak;
        _ = Task.Run(WorkLoopAsync);
    }

    /// <param name="apiKey">The Gemini key of the session: not used.</param>
    public async Task ConnectAsync(string apiKey, LiveSessionConfig config, TimeSpan timeout, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var client = ClaudeChat.CreateClient(_apiKey);
        var model = string.IsNullOrWhiteSpace(_model) ? ClaudeChat.DefaultModel : _model;
        await ClaudeChat.CheckAsync(client, model, limit.Token).ConfigureAwait(false);
        var system = (config.SystemInstruction ?? "") + "\n\n" + Guide;
        _chat = new ClaudeChat(client, model, system, config.FunctionDeclarations, config.WebSearch) { LogName = "Claude-gesprek" };
        _chat.WebSearched += q => VoxLog.Write("Claude zocht op het web: " + q);
        _tts = new WindowsSpeech("nl");
        Log?.Invoke($"Claude-gesprek gestart met {model}" + (_tts.Available ? $", stem {_tts.VoiceName}" : ", geen Nederlandse Windows-stem: antwoorden alleen als tekst"));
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
        Submit(ClaudeChat.Text(text));
    }

    public void SendAudio(ReadOnlySpan<byte> pcm16k) => _vad.Push(pcm16k, this);

    public void SendAudioStreamEnd() => _vad.Flush(this);

    void IVoiceSink.OnSpeechStart()
    {
        // The user talks over the spoken answer: stop speaking.
        if (!_speech.IsCompleted) { Interlocked.Increment(ref _generation); Emit(new InterruptedEvent()); }
    }

    void IVoiceSink.OnUtterance(byte[] pcm)
    {
        lock (_sync)
        {
            if (_busy || DateTime.UtcNow - _lastNotice < TimeSpan.FromSeconds(30)) return;
            _lastNotice = DateTime.UtcNow;
        }
        Emit(new ModelTextEvent(NoSpeechNotice));
        Emit(new TurnCompleteEvent());
    }

    /// <summary>A new request: a new step, or (while Claude is busy) added to the next step it takes.</summary>
    private void Submit(BetaContentBlockParam request)
    {
        List<BetaContentBlockParam> content;
        lock (_sync)
        {
            content = [];
            if (_image is not null) content.Add(ClaudeChat.Image(_image));
            _image = null;
            content.Add(request);
            if (_busy) { _queued.AddRange(content); return; }
            _busy = true;
        }
        _work.Writer.TryWrite(() => StepAsync(content, newRequest: true));
    }

    public void SendToolResponse(string id, string name, JsonObject response, string? scheduling, byte[]? image)
    {
        _digest.Result(id, response);
        List<BetaContentBlockParam>? next = null;
        lock (_sync)
        {
            if (!_pending.Remove(id)) return;
            _results.Add(ClaudeChat.ToolResult(id, response, image));
            if (_pending.Count == 0)
            {
                // Claude needs all results of a step in one message; anything typed meanwhile goes along after them.
                next = [.. _results, .. _queued];
                _results.Clear();
                _queued.Clear();
            }
        }
        if (next is not null) _work.Writer.TryWrite(() => StepAsync(next, newRequest: false));
    }

    // ================================================================== steps

    private async Task StepAsync(List<BetaContentBlockParam> content, bool newRequest)
    {
        if (_chat is null || _disposed) return;
        if (newRequest)
        {
            lock (_sync) { _unspoken.Clear(); _generation++; }
            RenewIfNeeded(content);
        }
        _lastUse = DateTime.UtcNow;
        ClaudeReply reply;
        try { reply = await _chat.SendAsync(content, _stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (!_disposed)
        {
            lock (_sync) { _pending.Clear(); _results.Clear(); }
            Emit(new ModelTextEvent(ClaudeErrors.Describe(ex)));
            await FinishAsync("").ConfigureAwait(false);
            return;
        }
        catch { return; }

        if (reply.Text.Length > 0)
        {
            lock (_sync) _unspoken.Append(reply.Text).Append(' ');
            Emit(new ModelTextEvent(reply.Text + (reply.Calls.Count > 0 ? " " : "")));
            Speak(final: reply.Calls.Count == 0);
        }
        if (reply.Calls.Count > 0)
        {
            lock (_sync)
            {
                _pending.Clear();
                foreach (var c in reply.Calls) _pending.Add(c.Id);
            }
            foreach (var c in reply.Calls) _digest.Call(c.Id, c.Name, c.Arguments);
            Emit(new ToolCallEvent(reply.Calls.Select(c => new FunctionCall(c.Id, c.Name, c.Arguments)).ToList()));
            return; // the next step starts when every call has a result
        }
        await FinishAsync(reply.Text).ConfigureAwait(false);
    }

    private async Task FinishAsync(string reply)
    {
        if (reply.Length > 0) Remember("Vox", reply);
        _lastUse = DateTime.UtcNow;
        Task speech;
        lock (_sync) speech = _speech;
        try { await speech.ConfigureAwait(false); } catch { }
        Emit(new TurnCompleteEvent());
        List<BetaContentBlockParam>? next = null;
        lock (_sync)
        {
            if (_queued.Count > 0) { next = [.. _queued]; _queued.Clear(); }
            else _busy = false;
        }
        if (next is not null) _work.Writer.TryWrite(() => StepAsync(next, newRequest: true));
    }

    /// <summary>
    /// A fresh conversation before a new request when the old one has gone cold (the cache expires after 5 minutes) or
    /// grown big (every step re-reads all old screenshots), with the last requests and answers as text.
    /// </summary>
    private void RenewIfNeeded(List<BetaContentBlockParam> content)
    {
        if (_chat is null || _chat.MessageCount == 0 || !CodexLiveConnection.NeedsFreshThread(DateTime.UtcNow - _lastUse, _chat.ContextTokens)) return;
        var reason = _chat.ContextTokens > CodexLiveConnection.FreshAboveTokens ? $"gesprek {_chat.ContextTokens} tokens" : "lang stil";
        string? recap;
        recap = _digest.Render();
        _chat.Reset();
        if (recap is not null) content.Insert(0, ClaudeChat.Text(recap));
        VoxLog.Write($"Nieuw Claude-gesprek ({reason}), samenvatting {recap?.Length ?? 0} tekens van {_digest.TurnCount} opdrachten");
    }

    private void Remember(string who, string text)
    {
        if (who == "Gebruiker") _digest.User(text);
        else _digest.Reply(text);
    }

    private async Task WorkLoopAsync()
    {
        await foreach (var work in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { Log?.Invoke("Claude: " + ex.Message); }
        }
    }

    // ================================================================== output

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

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _stop.Cancel();
        _work.Writer.TryComplete();
        _tts?.Dispose();
        Closed?.Invoke(new LiveCloseInfo(null, "Gesloten", null));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Anthropic errors in words the user can act on.</summary>
public static class ClaudeErrors
{
    public static string Describe(Exception ex)
    {
        var msg = ex.Message;
        if (ex is OperationCanceledException or TaskCanceledException) return "Claude reageerde niet op tijd. Controleer je internetverbinding.";
        if (msg.Contains("credit balance", StringComparison.OrdinalIgnoreCase))
            return "Je Anthropic-tegoed is op. Koop tegoed bij Billing in de Claude Console (platform.claude.com).";
        if (msg.Contains("401") || msg.Contains("authentication", StringComparison.OrdinalIgnoreCase) || msg.Contains("api key", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("credentials", StringComparison.OrdinalIgnoreCase))
            return "Claude kon niet inloggen: controleer de Claude API-sleutel in de instellingen. (" + msg + ")";
        if (msg.Contains("429") || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            return "Claude is even te druk of je limiet is bereikt. Probeer het zo opnieuw.";
        if (msg.Contains("404") || msg.Contains("not_found", StringComparison.OrdinalIgnoreCase))
            return "Het gekozen Claude-model is niet beschikbaar voor je account. Kies een ander model in de instellingen. (" + msg + ")";
        return "Claude gaf een fout: " + msg;
    }
}
