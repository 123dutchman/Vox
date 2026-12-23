using System.Text.Json.Nodes;
using Vox.Core.ComputerUse;
using Vox.Gemini;
using static Vox.Shared.ToolRegistry;

namespace Vox.Core.Tools;

/// <summary>Live-model tools around the Computer Use subagent: start, answer a confirmation, stop.</summary>
public sealed class ComputerUseTools : IDisposable
{
    public const string Guide = """
        ## Lastige taken op de achtergrond
        - computer_use_task laat een apart model een taak zelfstandig uitvoeren met muis en toetsenbord, stap voor stap op basis van schermbeelden. Het is trager (enkele seconden per stap) maar werkt ook waar klikken op naam niet lukt.
        - Gebruik het voor taken met meerdere stappen in apps of webapps waar get_ui_elements weinig bruikbaars geeft (bijv. alleen een document of canvas), of na een mislukte poging met de andere tools, of als de gebruiker erom vraagt. Het leest ook kleine tekst en getallen nauwkeuriger dan jij op het schermbeeld. Eenvoudige dingen in gewone apps doe je zelf: dat is sneller.
        - Geef een volledig, zelfstandig doel mee: wat er moet gebeuren, in welk programma of op welke site, en met welke gegevens.
        - Roep computer_use_task meteen aan; zeg nooit dat je iets gaat doen zonder de tool aan te roepen. Ook een vervolgopdracht ("en verstuur het nu") is een nieuwe computer_use_task met het volledige doel.
        - De taak loopt op de achtergrond. Zeg kort dat je ermee bezig bent; het resultaat komt later binnen en dan vertel je het kort. Gebruik intussen geen andere tools die de muis of het toetsenbord gebruiken.
        - Vraagt de taak om bevestiging (status needs_confirmation), stel de vraag dan aan de gebruiker en roep daarna computer_use_continue aan met approve=true of approve=false.
        - Zegt de gebruiker stop of laat maar, roep dan computer_use_stop aan.
        """;

    private readonly Func<string> _apiKey;
    private readonly Func<VoxSettings> _settings;
    private readonly Func<IntPtr> _userWindow;
    private readonly ComputerTools.EnsureUserFocus _ensureUserFocus;
    private readonly object _sync = new();
    private IComputerUseAgent? _agent;

    /// <summary>Makes the ChatGPT variant ("Besturing: ChatGPT"); set by the session.</summary>
    public Func<VoxSettings, IComputerUseAgent>? CreateChatGptAgent { get; set; }
    /// <summary>Makes the Claude variant ("Besturing: Claude"); set by the session.</summary>
    public Func<VoxSettings, IComputerUseAgent>? CreateClaudeAgent { get; set; }
    private ComputerUseClient? _client;
    private CancellationTokenSource? _run;
    /// <summary>With "Uitvoeren terwijl ik praat" the tasks of one spoken request run one after another.</summary>
    private readonly SemaphoreSlim _queue = new(1, 1);
    /// <summary>Bumped by <see cref="Stop"/>: tasks still waiting in the queue do not start any more.</summary>
    private int _stops;

    /// <summary>Current step of the running task (intent), for the overlay.</summary>
    public event Action<string>? Progress;
    /// <summary>The task waits for the user's yes or no (question), or no longer does (null).</summary>
    public event Action<string?>? ConfirmationChanged;

    public ComputerUseTools(Func<string> apiKey, Func<VoxSettings> settings, Func<IntPtr> userWindow, ComputerTools.EnsureUserFocus ensureUserFocus)
    {
        _apiKey = apiKey;
        _settings = settings;
        _userWindow = userWindow;
        _ensureUserFocus = ensureUserFocus;
    }

    public bool IsPaused { get { lock (_sync) return _agent?.IsPaused == true; } }

    /// <summary>A background task is working on the screen now (not paused for a question).</summary>
    public bool IsWorking { get { lock (_sync) return _run is not null && _agent?.IsPaused != true; } }

    public void Register(ToolRegistry r)
    {
        r.Add(new ToolDefinition
        {
            Name = "computer_use_task",
            Description = "Laat een taak met veel stappen zelfstandig uitvoeren op de achtergrond, met muis en toetsenbord op basis van schermbeelden. Trager, maar werkt in elke app en webapp.",
            Parameters = Schema(("goal", "STRING", "Het volledige doel, bijv. 'Zoek in de webapp van de bibliotheek het boek X op en reserveer het op naam van de gebruiker'.", true)),
            Display = a => $"achtergrondtaak: {Short(Str(a, "goal"), 60)}",
            Background = true,
            RefreshScreen = false,
            Timeout = TimeSpan.FromMinutes(6),
            Handler = (a, ct) => StartAsync(Str(a, "goal"), ct),
        });

        r.Add(new ToolDefinition
        {
            Name = "computer_use_continue",
            Description = "Geef het antwoord van de gebruiker door aan de achtergrondtaak die om bevestiging vroeg, zodat die verder gaat (approve=true) of stopt (approve=false).",
            Parameters = Schema(("approve", "BOOLEAN", "true als de gebruiker de stap toestaat, false als niet.", true)),
            Display = a => Bool(a, "approve") ? "achtergrondtaak: toegestaan" : "achtergrondtaak: geweigerd",
            Background = true,
            RefreshScreen = false,
            Timeout = TimeSpan.FromMinutes(6),
            Handler = (a, ct) => ContinueAsync(Bool(a, "approve"), ct),
        });

        r.Add(new ToolDefinition
        {
            Name = "computer_use_stop",
            Description = "Stop de achtergrondtaak direct.",
            Display = _ => "achtergrondtaak stoppen",
            RefreshScreen = false,
            Handler = (_, _) => Task.FromResult(Stop() ? ToolResult.Success("De achtergrondtaak is gestopt.") : ToolResult.Success("Er liep geen achtergrondtaak.")),
        });
    }

    private async Task<ToolResult> StartAsync(string goal, CancellationToken ct)
    {
        var s = _settings();
        if (string.IsNullOrWhiteSpace(goal)) return ToolResult.Fail("Geef een doel op.");
        if (s.ScreenSharing == ScreenSharing.Off)
            return ToolResult.Fail("Scherm delen staat uit; een achtergrondtaak werkt op basis van schermbeelden. De gebruiker kan het aanzetten met de oog-knop.");
        if (VoxSession.ActsWhileTalking(s))
        {
            // The user is still talking: this is the next step of the same request. It waits for the running task.
            int stops = Volatile.Read(ref _stops);
            if (_queue.CurrentCount == 0) VoxLog.Write($"Computer Use in de wachtrij: {goal}");
            try { await _queue.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return ToolResult.Fail("De achtergrondtaak is gestopt voordat hij begon."); }
            try
            {
                if (stops != Volatile.Read(ref _stops))
                    return ToolResult.Fail("Niet gestart: de taken zijn gestopt voordat deze aan de beurt was.", new JsonObject { ["status"] = "stopped" });
                return await StartNowAsync(s, goal, ct).ConfigureAwait(false);
            }
            finally { _queue.Release(); }
        }
        Stop(); // one task at a time; a newer request replaces an old or paused one
        return await StartNowAsync(s, goal, ct).ConfigureAwait(false);
    }

    private async Task<ToolResult> StartNowAsync(VoxSettings s, string goal, CancellationToken ct)
    {
        if (IsPaused) Stop(); // a task that waits for a yes is not "running": the next step replaces it
        IComputerUseAgent agent;
        var create = s.BackgroundProvider switch { AiProvider.ChatGpt => CreateChatGptAgent, AiProvider.Claude => CreateClaudeAgent, _ => null };
        try
        {
            lock (_sync)
            {
                if (create is not null) _agent = agent = create(s);
                else
                {
                    _client = new ComputerUseClient(_apiKey(), s.ComputerUseModel);
                    _agent = agent = new ComputerUseAgent(_client, _userWindow, _ensureUserFocus) { MaxSteps = Math.Clamp(s.ComputerUseMaxSteps, 5, 100) };
                }
                agent.Progress += p => Progress?.Invoke(p);
            }
        }
        catch (Exception ex) { return ToolResult.Fail("De achtergrondtaak kon niet starten: " + ex.Message); }
        VoxLog.Write($"Computer Use start ({(create is not null ? s.BackgroundProvider.ToString() : s.ComputerUseModel)}): {goal}");
        return await RunAsync(agent, c => agent.StartAsync(goal, c), ct).ConfigureAwait(false);
    }

    private async Task<ToolResult> ContinueAsync(bool approve, CancellationToken ct)
    {
        IComputerUseAgent? agent;
        lock (_sync) agent = _agent;
        if (agent is null || !agent.IsPaused) return ToolResult.Fail("Er wacht geen achtergrondtaak op bevestiging.");
        ConfirmationChanged?.Invoke(null);
        VoxLog.Write($"Computer Use: gebruiker {(approve ? "staat de stap toe" : "weigert de stap")}");
        return await RunAsync(agent, c => agent.ContinueAsync(approve, c), ct).ConfigureAwait(false);
    }

    private async Task<ToolResult> RunAsync(IComputerUseAgent agent, Func<CancellationToken, Task<ComputerUseResult>> run, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_sync) _run = linked;
        ComputerUseResult result;
        try { result = await run(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            Clear(agent);
            return ToolResult.Fail("De achtergrondtaak is gestopt.");
        }
        catch (Exception ex)
        {
            VoxLog.Write("Computer Use fout: " + ex);
            Clear(agent);
            return ToolResult.Fail("De achtergrondtaak ging mis: " + ex.Message);
        }
        finally { lock (_sync) if (_run == linked) _run = null; }

        // With Vox' own confirmation popup the task asks the user directly (Enter/Esc, or "ja"/"nee"), for every
        // model alike, instead of through the conversation model.
        while (result.Outcome == ComputerUseOutcome.NeedsConfirmation && ConfirmGate.Active && agent.IsPaused)
        {
            VoxLog.Write($"Computer Use vraagt bevestiging via de popup: {result.Message}");
            bool yes;
            try
            {
                lock (_sync) _run = linked;
                yes = await AskAsync(result.Message, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested(); // stopped while asking: not a refusal
                if (yes) ConfirmGate.GrantAll(ConfirmGate.GrantWindow * 4); // the step itself must not ask a second time
                result = await agent.ContinueAsync(yes, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Clear(agent);
                return ToolResult.Fail("De achtergrondtaak is gestopt.");
            }
            catch (Exception ex)
            {
                VoxLog.Write("Computer Use fout: " + ex);
                Clear(agent);
                return ToolResult.Fail("De achtergrondtaak ging mis: " + ex.Message);
            }
            finally { lock (_sync) if (_run == linked) _run = null; }
            if (!yes)
            {
                Clear(agent);
                return ToolResult.Fail("Niet uitgevoerd: de gebruiker weigerde de stap in de bevestigingspopup van Vox; de taak is gestopt. Doe het niet opnieuw. Zeg kort dat het geannuleerd is.",
                    new JsonObject { ["status"] = "stopped" });
            }
        }

        VoxLog.Write($"Computer Use {result.Outcome} na {result.Steps} stappen, {result.ElapsedMs / 1000.0:0.0} s: {result.Message}");
        var data = new JsonObject { ["status"] = result.Outcome.ToString().ToLowerInvariant(), ["steps"] = result.Steps, ["seconds"] = Math.Round(result.ElapsedMs / 1000.0, 1) };
        switch (result.Outcome)
        {
            case ComputerUseOutcome.NeedsConfirmation:
                ConfirmationChanged?.Invoke(result.Message);
                data["status"] = "needs_confirmation";
                return ToolResult.Success($"De taak wacht op bevestiging van de gebruiker voor deze stap: {result.Message}. Vraag de gebruiker kort of dit mag en roep daarna computer_use_continue aan.", data);
            case ComputerUseOutcome.Done:
                Clear(agent);
                return ToolResult.Success(result.Message, data);
            default:
                Clear(agent);
                return ToolResult.Fail(result.Message, data);
        }
    }

    private static Task<bool> AskAsync(string question, CancellationToken ct) => ConfirmGate.Ask is { } ask
        ? ask(new ImportantAction(ConfirmGate.KindIn(question) ?? ImportantKind.Other, question), ct)
        : Task.FromResult(false);

    /// <summary>Stops a running or paused task. True when there was one.</summary>
    public bool Stop()
    {
        CancellationTokenSource? run;
        IComputerUseAgent? agent;
        Interlocked.Increment(ref _stops);
        lock (_sync) (run, agent) = (_run, _agent);
        try { run?.Cancel(); } catch (ObjectDisposedException) { }
        if (agent is not null) Clear(agent);
        return run is not null || agent is not null;
    }

    private void Clear(IComputerUseAgent agent)
    {
        bool wasPaused;
        lock (_sync)
        {
            if (_agent != agent) return;
            wasPaused = agent.IsPaused;
            _agent = null;
            _client?.Dispose();
            _client = null;
        }
        agent.Dispose();
        if (wasPaused) ConfirmationChanged?.Invoke(null);
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public void Dispose() => Stop();
}
