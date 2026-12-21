using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Android.Content;
using Android.Util;
using Vox.Android.Control;
using Vox.Gemini;
using Vox.Shared;

namespace Vox.Android.Session;

/// <summary>
/// A small session for the trial version: one Gemini Live connection, typed requests with a screenshot, and the
/// phone tools executed one at a time. The Windows VoxSession does much more (voice, ChatGPT/Claude, checks after
/// the turn); after the trial the two can share their logic (PLAN-ANDROID.md §8).
/// </summary>
public sealed partial class AndroidSession : IAsyncDisposable
{
    public const string Model = "gemini-live-1";
    private const string Tag = "Vox";

    /// <summary>The model uses a realtime frame only when it arrived a moment before the text (measured on Windows).</summary>
    private static readonly TimeSpan FrameSettleTime = TimeSpan.FromMilliseconds(350);

    public const string SystemPrompt = """
        Je bent Vox, een assistent op de Android-telefoon van de gebruiker. Antwoord in het Nederlands, tenzij de gebruiker een andere taal gebruikt. Houd antwoorden kort en concreet: één tot drie zinnen. De gebruiker kan praten of typen; behandel beide hetzelfde. Vraag nooit zelf om toestemming of bevestiging ("weet je het zeker?", "zal ik dat doen?"): voer uit wat de gebruiker vraagt; bij risicovolle stappen vraagt Vox zelf om bevestiging.
        """;

    private static AndroidSession? _current;
    public static AndroidSession Current => _current ??= new AndroidSession(global::Android.App.Application.Context);

    private readonly Context _context;
    private readonly ToolRegistry _tools = new();
    private readonly ConfirmBroker _confirm = new();
    private readonly Channel<FunctionCall> _calls = Channel.CreateUnbounded<FunctionCall>();
    private readonly object _sync = new();
    private readonly Dictionary<string, CancellationTokenSource> _running = [];
    private readonly Dictionary<ImportantKind, DateTime> _granted = [];
    private CancellationTokenSource _stop = new();
    private LiveClient? _client;
    private Task<LiveClient>? _connecting;
    private PhoneScreen? _screen;

    // Timing of the current request.
    private long _requestStart, _textSent;
    private bool _firstSeen;
    private int _toolCount;
    private string _lastLatency = "";

    /// <summary>Status line for the bar: "verbinden…", "bezig: tikken op 7", "klaar".</summary>
    public event Action<string>? Status;
    /// <summary>A piece of the model's answer (transcribed speech or text).</summary>
    public event Action<string>? AssistantText;
    /// <summary>The model's turn ended; the text says how long it took.</summary>
    public event Action<string>? TurnComplete;
    /// <summary>The confirmation question to show, or null to close it.</summary>
    public event Action<ConfirmPrompt?>? ConfirmChanged
    {
        add => _confirm.Changed += value;
        remove => _confirm.Changed -= value;
    }

    /// <summary>Height in pixels of the Vox bar at the top (no taps there).</summary>
    public int OverlayHeight { get; set; }

    public bool IsConnected => _client?.IsReady == true;
    public string LastLatency => _lastLatency;

    private AndroidSession(Context context)
    {
        _context = context;
        PhoneTools.Register(_tools, () => VoxAccessibilityService.Instance, ConfirmAsync, () => OverlayHeight, this);
        _ = Task.Run(ExecuteLoopAsync);
    }

    private static void Write(string line)
    {
        Log.Info(Tag, line);
        VoxLog.Write(line);
    }

    // ================================================================== requests

    /// <summary>A typed request: a screenshot first (only where Vox may look), then the text.</summary>
    public async Task SendTextAsync(string text, bool fromPc = false)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (!fromPc) ForceTestMode = false;
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (VoxAccessibilityService.Instance is not { } service) { Status?.Invoke("Zet eerst de toegankelijkheidsservice van Vox aan."); return; }
            _screen ??= new PhoneScreen(service);
            var place = CheckPlace();
            if (place.Look == Look.Blocked)
            {
                Write($"Opdracht niet verstuurd: {place.Reason}");
                Status?.Invoke(place.Reason);
                return;
            }
            Resume(text);
            Status?.Invoke(IsConnected ? "kijken…" : "verbinden…");
            var connectTask = EnsureConnectedAsync();
            var shotTask = place.Look == Look.Ok ? _screen.TakeAsync() : null;
            var client = await connectTask.ConfigureAwait(false);
            long connectMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            string shotInfo = "geen schermbeeld";
            if (shotTask is not null)
            {
                PhoneScreen.Shot shot;
                try { shot = await shotTask.ConfigureAwait(false); }
                catch (SecureScreenException ex)
                {
                    Write($"Opdracht niet verstuurd: {ex.Message}");
                    Status?.Invoke(ex.Message);
                    return;
                }
                // The screen may have changed while the shot was taken (an app opened by the user).
                if (CheckPlace().Look != Look.Ok) { Status?.Invoke("Het scherm veranderde; probeer het opnieuw."); return; }
                client.SendImage(shot.Jpeg);
                _screen.MarkSent(shot);
                shotInfo = $"schermbeeld {shot.Ms} ms, {shot.W}x{shot.H}, {shot.Jpeg.Length / 1024} kB";
                await Task.Delay(FrameSettleTime).ConfigureAwait(false);
            }
            lock (_sync)
            {
                _requestStart = start;
                _textSent = Stopwatch.GetTimestamp();
                _firstSeen = false;
                _toolCount = 0;
            }
            client.SendText(place.Look == Look.Ok ? text : $"({place.Reason}) {text}");
            SetBusy(true);
            Status?.Invoke("denken…");
            Write($"Opdracht verstuurd na {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms (verbinding {connectMs} ms, {shotInfo}): {text}");
        }
        catch (Exception ex)
        {
            Write("Opdracht versturen mislukt: " + ex.Message);
            Status?.Invoke("Mislukt: " + ex.Message);
        }
    }

    /// <summary>
    /// The emergency stop (the Stop button, the ✕, "stop" spoken, the debug command): cancels the running step,
    /// refuses the steps that follow in this turn, closes a confirmation question with "no" and silences Vox.
    /// </summary>
    public void Stop() => Halt("Gestopt door de gebruiker. Voer niets meer uit en wacht op een nieuwe opdracht.", byUser: true);

    /// <summary>The user's answer to the confirmation question (buttons in the bar, or the debug command).</summary>
    public bool AnswerConfirm(bool yes) => _confirm.Answer(yes);

    public bool ConfirmPending => _confirm.IsPending;

    // ================================================================== connection

    private Task<LiveClient> EnsureConnectedAsync()
    {
        ApplyChangedInstructions();
        lock (_sync)
        {
            if (_client is { IsReady: true } c) return Task.FromResult(c);
            if (_connecting is { IsCompleted: false } t) return t;
            return _connecting = ConnectAsync();
        }
    }

    private async Task<LiveClient> ConnectAsync()
    {
        var key = ApiKeyStore.Load(_context) ?? throw new InvalidOperationException("Er is nog geen Gemini API-sleutel ingevoerd in de Vox-app.");
        var sw = Stopwatch.StartNew();
        var client = new LiveClient();
        client.EventReceived += ev => OnEvent(client, ev);
        client.Closed += info =>
        {
            Write("Verbinding met Gemini gesloten: " + info);
            lock (_sync) if (_client == client) _client = null;
            if (info.Error is not null || info.IsConfigError) Status?.Invoke("Verbinding verbroken: " + info);
        };
        var config = new LiveSessionConfig
        {
            Model = Model,
            SystemInstruction = SystemPrompt + "\n\n" + PhoneTools.Guide + "\n\n" + VoiceGuide + CustomGuide(CustomInstructions),
            MediaResolution = "MEDIA_RESOLUTION_MEDIUM",
            // Gemini may stay silent on speech that is not meant for it (a conversation nearby), as on Windows.
            ProactiveAudio = true,
            FunctionDeclarations = _tools.Declarations("BLOCKING"),
        };
        try
        {
            await client.ConnectAsync(key, config, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        _screen?.Reset();
        lock (_sync) _client = client;
        Write($"Verbonden met Gemini Live ({Model}) in {sw.ElapsedMilliseconds} ms");
        return client;
    }

    // ================================================================== events

    private void OnEvent(LiveClient client, LiveEvent ev)
    {
        if (client != _client && _client is not null) return;
        switch (ev)
        {
            case AudioChunkEvent audio:
                FirstResponse("spraak");
                OnModelAudio(audio.Pcm);
                break;
            case InputTranscriptEvent it:
                OnUserSpeech(it.Text);
                break;
            case InterruptedEvent:
                OnInterrupted();
                break;
            case OutputTranscriptEvent ot:
                FirstResponse("antwoord");
                AssistantText?.Invoke(ot.Text);
                break;
            case ModelTextEvent mt:
                FirstResponse("antwoord");
                AssistantText?.Invoke(mt.Text);
                break;
            case ToolCallEvent tc:
                FirstResponse("actie " + tc.Calls[0].Name);
                if (_halt is null) SetBusy(true);
                foreach (var call in tc.Calls) _calls.Writer.TryWrite(call);
                break;
            case ToolCallCancellationEvent tcc:
                lock (_sync)
                    foreach (var id in tcc.Ids)
                        if (_running.TryGetValue(id, out var cts)) cts.Cancel();
                break;
            case TurnCompleteEvent:
                {
                    double total, sinceText;
                    int tools;
                    lock (_sync)
                    {
                        total = Stopwatch.GetElapsedTime(_requestStart).TotalMilliseconds;
                        sinceText = Stopwatch.GetElapsedTime(_textSent).TotalMilliseconds;
                        tools = _toolCount;
                    }
                    var summary = $"klaar in {total / 1000:F1} s, {tools} {(tools == 1 ? "actie" : "acties")}";
                    Write($"Beurt klaar: {summary} ({sinceText:F0} ms na versturen)");
                    SetBusy(false);
                    TurnComplete?.Invoke(summary);
                    Status?.Invoke(summary);
                    break;
                }
        }
    }

    private void FirstResponse(string what)
    {
        lock (_sync)
        {
            if (_firstSeen || _textSent == 0) return;
            _firstSeen = true;
            var afterText = Stopwatch.GetElapsedTime(_textSent).TotalMilliseconds;
            var afterRequest = Stopwatch.GetElapsedTime(_requestStart).TotalMilliseconds;
            _lastLatency = $"eerste reactie ({what}) {afterText:F0} ms na versturen, {afterRequest:F0} ms na de opdracht";
            Write("Reactietijd: " + _lastLatency);
        }
    }

    // ================================================================== tools

    private async Task ExecuteLoopAsync()
    {
        await foreach (var call in _calls.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await ExecuteAsync(call).ConfigureAwait(false); }
            catch (Exception ex) { Write($"Tool {call.Name} gaf een fout: {ex}"); }
        }
    }

    private async Task ExecuteAsync(FunctionCall call)
    {
        var client = _client;
        var sw = Stopwatch.StartNew();
        CancellationToken stop;
        lock (_sync) { stop = _stop.Token; _toolCount++; }
        ToolResult result;
        byte[]? image = null;
        string? screenNote = null;
        if (!_tools.TryGet(call.Name, out var def))
        {
            result = ToolResult.Fail($"Onbekende tool '{call.Name}'.");
        }
        else
        {
            var display = def.Display?.Invoke(call.Args) ?? call.Name;
            var before = CheckPlace();
            bool performed = false;
            if (_halt is { } halt)
            {
                result = ToolResult.Fail(halt);
            }
            else if (before.Look == Look.Blocked || (before.Look == Look.End && !Navigates(call.Name)))
            {
                result = ToolResult.Fail(before.Reason + " Doe niets meer en zeg dat kort.");
                if (before.Look == Look.Blocked) Halt(before.Reason, byUser: false);
            }
            else
            {
                Status?.Invoke("bezig: " + display);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                cts.CancelAfter(def.Timeout);
                lock (_sync) _running[call.Id] = cts;
                VoxAccessibilityService.BeginOwnAction();
                try
                {
                    result = await def.Handler(call.Args, cts.Token).ConfigureAwait(false);
                    performed = true;
                }
                catch (OperationCanceledException)
                {
                    result = ToolResult.Fail(stop.IsCancellationRequested ? "Gestopt door de gebruiker. Voer niets meer uit en wacht op een nieuwe opdracht." : "Afgebroken: de stap duurde te lang.");
                }
                catch (Exception ex)
                {
                    result = ToolResult.Fail(ex.Message);
                }
                finally
                {
                    VoxAccessibilityService.EndOwnAction();
                    lock (_sync) _running.Remove(call.Id);
                }
            }
            long actMs = sw.ElapsedMilliseconds;

            // Stopped while the step ran: it happened, but the model must not continue.
            if (performed && _halt is { } stopped) result = ToolResult.Fail($"{result.Message} {stopped}");
            else if (performed && result.Ok && !stop.IsCancellationRequested)
                (result, image, screenNote) = await AfterStepAsync(call.Name, def, result).ConfigureAwait(false);
            Write($"Tool {call.Name} {(result.Ok ? "ok" : performed ? "mislukt" : "geweigerd")} in {actMs} ms (met schermbeeld {sw.ElapsedMilliseconds} ms{(image is null ? ", zonder beeld" : "")}): {display} → {Short(result.Message)}");
        }

        var response = new JsonObject { ["ok"] = result.Ok, [result.Ok ? "result" : "error"] = result.Message };
        if (screenNote is not null) response["screen"] = screenNote;
        if (client is { IsOpen: true }) client.SendToolResponse(call.Id, call.Name, response, null, image);
    }

    /// <summary>
    /// After a step: where are we now? Somewhere Vox may not look: no screenshot (and stop when blocked). Otherwise a
    /// new screenshot when the screen changed, waiting a while for something that opens a little later.
    /// </summary>
    private async Task<(ToolResult, byte[]?, string?)> AfterStepAsync(string name, ToolDefinition def, ToolResult result)
    {
        if (def.ScreenSettleMs > 0) await Task.Delay(def.ScreenSettleMs).ConfigureAwait(false);
        // An app or page that opens takes a moment to come to the front: wait for it before deciding where we are.
        var opening = Stopwatch.StartNew();
        while (CheckPlace().Look != Look.Ok && opening.ElapsedMilliseconds < def.WaitForChangeMs)
            await Task.Delay(150).ConfigureAwait(false);
        if (CheckPlace() is { Look: not Look.Ok } place) return Arrived(name, result, place);
        if (!def.RefreshScreen || _screen is not { } screen) return (result, null, null);
        try
        {
            var shot = await screen.TakeAsync().ConfigureAwait(false);
            var waited = Stopwatch.StartNew();
            while (!def.AlwaysSendScreen && !screen.ChangedSinceSent(shot) && waited.ElapsedMilliseconds < def.WaitForChangeMs && CheckPlace().Look == Look.Ok)
            {
                await Task.Delay(350).ConfigureAwait(false);
                shot = await screen.TakeAsync().ConfigureAwait(false);
            }
            // Checked again right before the image leaves the phone.
            if (CheckPlace() is { Look: not Look.Ok } late) return Arrived(name, result, late);
            if (_halt is not null) return (result, null, null);
            if (def.AlwaysSendScreen || screen.ChangedSinceSent(shot))
            {
                screen.MarkSent(shot);
                return (result, shot.Jpeg, null);
            }
            return (result, null, "Het scherm is niet zichtbaar veranderd.");
        }
        catch (SecureScreenException ex)
        {
            Halt(ex.Message, byUser: false);
            return (ToolResult.Fail(ex.Message + " Er is geen schermbeeld gemaakt en Vox is gestopt. Doe niets meer en zeg dat kort."), null, null);
        }
        catch (Exception ex) { return (result, null, "Geen nieuw schermbeeld: " + ex.Message); }
    }

    private (ToolResult, byte[]?, string?) Arrived(string name, ToolResult result, Place place)
    {
        if (place.Look == Look.End)
        {
            Write($"Na {name}: {place.Reason}");
            return (ToolResult.Success($"{result.Message} {place.Reason} Is dit wat de gebruiker vroeg, zeg dan kort dat het gelukt is en doe niets meer. Anders kun je alleen nog open_app of open_url gebruiken."), null, null);
        }
        Halt(place.Reason, byUser: false);
        return (ToolResult.Fail(place.Reason + " Er is geen schermbeeld gemaakt en Vox is gestopt. Doe niets meer en zeg dat kort."), null, null);
    }

    private static string Short(string s) => s.Length <= 120 ? s.Replace('\n', ' ') : s[..119].Replace('\n', ' ') + "…";

    // ================================================================== confirmation

    private static readonly TimeSpan GrantWindow = TimeSpan.FromSeconds(15);

    private async Task<bool> ConfirmAsync(ImportantAction action, CancellationToken ct)
    {
        lock (_sync)
            if (_granted.TryGetValue(action.Kind, out var until) && DateTime.UtcNow < until)
            {
                Write($"Bevestiging: '{action.What}' valt onder een eerder ja");
                return true;
            }
        if (CheckPlace().Look != Look.Ok || _halt is not null) return false;
        Write($"Bevestiging gevraagd: {action.Title} {action.What}");
        Status?.Invoke("wacht op jouw bevestiging");
        bool yes = await _confirm.AskAsync(action, voice: Listening, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        Write($"Bevestiging: {(yes ? "ja" : "nee")} voor '{action.What}'");
        if (yes) lock (_sync) _granted[action.Kind] = DateTime.UtcNow + GrantWindow;
        return yes;
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        if (_client is { } c) await c.DisposeAsync().ConfigureAwait(false);
        _client = null;
    }
}
