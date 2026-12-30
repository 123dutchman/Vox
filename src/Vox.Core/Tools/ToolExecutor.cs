using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Vox.Automation;
using Vox.Gemini;

namespace Vox.Core.Tools;

/// <summary>What the overlay shows about one tool call.</summary>
public sealed record ToolActivity(string Id, string Name, string Display)
{
    public bool? Ok { get; init; }
    public string? Message { get; init; }
    public long DurationMs { get; init; }
}

/// <summary>The result of a call the model stopped waiting for (see <see cref="ToolExecutor.Detached"/>).</summary>
public sealed record DetachedResult(string Name, string Display, bool Ok, string Message, byte[]? Image);

/// <summary>
/// Runs tool calls strictly one after another, in the order the model sent them
/// (so "open Kladblok" always finishes before "type hello"). Supports cancellation by the
/// server (barge-in) and by the user (emergency stop).
/// </summary>
public sealed class ToolExecutor : IDisposable
{
    private sealed class Job(FunctionCall call, Action<JsonObject, byte[]?> respond)
    {
        public FunctionCall Call { get; } = call;
        public Action<JsonObject, byte[]?> Respond { get; } = respond;
        public CancellationTokenSource Cts { get; } = new();
        public string? CancelReason { get; set; } // non-null: respond with this error
        private int _responded;
        public long EnqueuedAt { get; } = Stopwatch.GetTimestamp();
        public bool IsBackground { get; set; }
        /// <summary>The call waits for the user's answer in the confirmation popup.</summary>
        public volatile bool Confirming;
        /// <summary>The server cancelled the call while the popup was open: the result goes back as a message instead.</summary>
        public volatile bool Detached;
        public bool TryMarkResponded() => Interlocked.Exchange(ref _responded, 1) == 0;
    }

    private readonly ToolRegistry _registry;
    private readonly Func<JsonObject?> _context;
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    private int _busy;
    private int _background;

    /// <summary>A background tool (Computer Use task) is running.</summary>
    public bool BackgroundRunning => Volatile.Read(ref _background) > 0;
    private int _skip; // queued calls to skip because an earlier call of the same burst failed

    public event Action<ToolActivity>? Started;
    public event Action<ToolActivity>? Finished;
    /// <summary>
    /// A call the server cancelled while the user was answering the popup (Gemini cancels pending calls when the
    /// user starts talking, e.g. "ja"): the model no longer waits for its result, so the session tells it in a message.
    /// </summary>
    public event Action<DetachedResult>? Detached;

    /// <param name="context">Extra state added to every response (e.g. the active window); may return null.</param>
    public ToolExecutor(ToolRegistry registry, Func<JsonObject?> context)
    {
        _registry = registry;
        _context = context;
        _worker = Task.Run(WorkLoopAsync);
    }

    public bool IsBusy => Volatile.Read(ref _busy) > 0 || !_jobs.IsEmpty;

    /// <summary>A call to one of these tools runs or waits in the queue.</summary>
    public bool IsRunning(Func<string, bool> tool)
    {
        foreach (var job in _jobs)
            if (tool(job.Value.Call.Name)) return true;
        return false;
    }

    /// <summary>
    /// Called after each tool with <see cref="ToolDefinition.RefreshScreen"/> (unless the tool attached its own
    /// image): returns a fresh screenshot and/or a note, so the model sees the result of its action.
    /// </summary>
    public Func<ToolDefinition, CancellationToken, Task<ToolScreen?>>? AfterTool { get; set; }
    /// <summary>Tools the model may use now (e.g. no shortcuts without "Snelle commando's"); others answer as unknown.</summary>
    public Func<ToolDefinition, bool>? Allowed { get; set; }

    /// <summary>
    /// Called right before a tool runs, with its text for the user: a result means that it may not run now (that
    /// result goes to the model). May wait for the user's answer.
    /// </summary>
    public Func<ToolDefinition, string, CancellationToken, Task<ToolResult?>>? BeforeTool { get; set; }

    /// <summary>Called when a tool really starts (allowed, and nothing to wait for any more), with its name.</summary>
    public Action<string>? StepStarts { get; set; }

    /// <summary>After the last step of a burst: a short memory hint about the program in front (or null).</summary>
    public Func<string?>? MemoryHint { get; set; }

    public void Enqueue(FunctionCall call, Action<JsonObject> respond) => Enqueue(call, (r, _) => respond(r));

    public void Enqueue(FunctionCall call, Action<JsonObject, byte[]?> respond)
    {
        var job = new Job(call, respond);
        _jobs[call.Id] = job;
        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite(job)) Interlocked.Decrement(ref _queued);
    }

    /// <summary>The server cancelled these calls (user barged in): stop them, send nothing back.</summary>
    public void CancelFromServer(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (_jobs.TryGetValue(id, out var job) && !job.IsBackground) // a background task is stopped explicitly, not by talking
            {
                job.TryMarkResponded();
                if (job.Confirming)
                {
                    // The user is answering the popup (perhaps by saying "ja"): that answer decides, not the barge-in.
                    job.Detached = true;
                    VoxLog.Write($"Tool {job.Call.Name}: geannuleerd door de server tijdens de bevestiging; het antwoord van de gebruiker beslist");
                    continue;
                }
                job.Cts.Cancel();
            }
    }

    /// <summary>Stops all queued and running calls and tells the model why.</summary>
    public void CancelAll(string reason)
    {
        _skip = 0;
        _newDialog = null;
        Interlocked.Exchange(ref _failStart, long.MinValue);
        Interlocked.Exchange(ref _failEnd, long.MinValue);
        foreach (var job in _jobs.Values)
        {
            job.CancelReason = reason;
            job.Cts.Cancel();
            RespondOnce(job, Response(ToolResult.Fail(reason)), null);
        }
    }

    private async Task WorkLoopAsync()
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _queued);
                Interlocked.Increment(ref _busy);
                try
                {
                    if (_skip > 0)
                    {
                        _skip--;
                        Skip(job);
                    }
                    else if (ArrivedRightAfterFailure(job))
                    {
                        // Still part of the plan that just failed: the model cannot have seen the failure yet.
                        Skip(job);
                    }
                    else if (_registry.TryGet(job.Call.Name, out var def) && def.Background)
                    {
                        // Long task: runs beside the queue so other tools (and the conversation) carry on.
                        Interlocked.Increment(ref _background);
                        job.IsBackground = true;
                        _ = Task.Run(async () =>
                        {
                            try { await RunAsync(job).ConfigureAwait(false); }
                            finally
                            {
                                _jobs.TryRemove(job.Call.Id, out _);
                                Interlocked.Decrement(ref _background);
                            }
                        });
                        continue;
                    }
                    else if (BackgroundRunning && _registry.TryGet(job.Call.Name, out var other) && other.RefreshScreen)
                    {
                        // Two agents moving one mouse ends badly: input tools wait for the background task.
                        RespondOnce(job, Response(ToolResult.Fail(
                            "Er loopt nog een taak op de achtergrond die de muis en het toetsenbord gebruikt. Wacht tot die klaar is, of stop hem met computer_use_stop.")), null);
                    }
                    else await RunAsync(job).ConfigureAwait(false);
                }
                finally
                {
                    if (!job.IsBackground) _jobs.TryRemove(job.Call.Id, out _);
                    Interlocked.Decrement(ref _busy);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// The model sends the steps of a plan together (a burst); they were planned assuming every step works.
    /// After a failed step the rest of that burst is skipped, so nothing is typed into or clicked in the wrong place.
    /// </summary>
    private string? _failedStep;

    /// <summary>A dialog that opened during a burst: the remaining keyboard and coordinate steps were planned without it.</summary>
    private string? _newDialog;

    /// <summary>Steps that find their target by name or only look: safe to run when a dialog has just opened.</summary>
    private static readonly HashSet<string> DialogSafe =
        ["click_element", "set_text", "wait_for", "get_ui_elements", "look_at_screen", "list_windows", "wait", "computer_use_stop"];

    private static IntPtr FrontWindow()
    {
        var fg = WindowManager.Foreground();
        return fg is null || WindowManager.IsOwnWindow(fg.Handle) ? IntPtr.Zero : WindowManager.Root(fg.Handle);
    }

    /// <summary>
    /// Some models (ChatGPT through Codex) send the steps of one plan as separate calls, a little apart. A call that
    /// arrives while a step is failing or just after its error went out belongs to that plan: the model needs far
    /// longer than this to read an error and plan again (ChatGPT 1.5 s or more, Gemini Live ~0.6 s).
    /// </summary>
    internal static readonly TimeSpan LateBurstWindow = TimeSpan.FromMilliseconds(350);
    private long _failStart = long.MinValue, _failEnd = long.MinValue;

    private bool ArrivedRightAfterFailure(Job job)
    {
        long start = Interlocked.Read(ref _failStart), end = Interlocked.Read(ref _failEnd);
        if (start == long.MinValue || job.EnqueuedAt < start || job.IsBackground) return false;
        return end == long.MinValue || Stopwatch.GetElapsedTime(end, job.EnqueuedAt) <= LateBurstWindow;
    }

    private void Skip(Job job)
    {
        if (job.Cts.IsCancellationRequested) return;
        var activity = new ToolActivity(job.Call.Id, job.Call.Name, job.Call.Name);
        Started?.Invoke(activity);
        var msg = $"Overgeslagen omdat een eerdere stap mislukte ({_failedStep}). Bekijk het resultaat daarvan en plan opnieuw.";
        VoxLog.Write($"Tool {job.Call.Name} overgeslagen");
        RespondOnce(job, Response(ToolResult.Fail(msg)), null);
        Finished?.Invoke(activity with { Ok = false, Message = "overgeslagen", DurationMs = 0 });
    }

    /// <summary>Calls waiting behind the current one (the rest of the burst).</summary>
    private int Pending => Math.Max(0, Volatile.Read(ref _queued));
    private int _queued; // the single-reader channel cannot count itself

    private async Task RunAsync(Job job)
    {
        var call = job.Call;
        if (job.Cts.IsCancellationRequested) return;

        if (!_registry.TryGet(call.Name, out var tool) || Allowed?.Invoke(tool) == false)
        {
            RespondOnce(job, Response(ToolResult.Fail($"Onbekende tool '{call.Name}'.")), null);
            return;
        }

        string display;
        try { display = tool.Display?.Invoke(call.Args) ?? call.Name; }
        catch { display = call.Name; }
        var activity = new ToolActivity(call.Id, call.Name, display);
        Started?.Invoke(activity);
        VoxLog.Write($"Tool {call.Name} {call.Args.ToJsonString()}");

        var sw = Stopwatch.StartNew();
        ToolResult? result;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token, _shutdown.Token);
        timeout.CancelAfter(tool.Timeout);
        var frontBefore = job.IsBackground ? IntPtr.Zero : FrontWindow();
        var dialog = _newDialog;
        if (dialog is not null && DialogSafe.Contains(call.Name)) _newDialog = dialog = null;
        var time = new ToolBudget(timeout, tool.Timeout, on => job.Confirming = on);
        ConfirmGate.Budget.Value = time;
        void OnPause(bool on) { if (on) time.Pause(); else time.Resume(); }
        InputPause.Changed += OnPause;
        try
        {
            result = ProjectWindowGuard.RefuseTool(call.Name) is { } refusal ? ToolResult.Fail(refusal)
                : dialog is not null
                // Keys or clicks meant for the window behind it would land in the dialog: stop and let the model look.
                ? ToolResult.Fail($"Niet uitgevoerd: na de vorige stap opende het venster '{dialog}'. De rest van de stappen was gepland zonder dat venster. Bekijk het schermbeeld en handel het eerst af (een knop, escape of enter).")
                : await PausedAsync(tool, time, timeout.Token).ConfigureAwait(false)
                ?? (BeforeTool is { } before ? await before(tool, display, timeout.Token).ConfigureAwait(false) : null);
            if (result is null)
            {
                if (!job.IsBackground) frontBefore = FrontWindow(); // the user can have gone on elsewhere while Vox asked
                StepStarts?.Invoke(call.Name);
                result = await tool.Handler(call.Args, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            result = ToolResult.Fail(job.CancelReason
                ?? (job.Cts.IsCancellationRequested ? "Geannuleerd." : $"Duurde te lang (meer dan {tool.Timeout.TotalSeconds:0} s)."));
        }
        catch (Exception ex)
        {
            VoxLog.Write($"Tool {call.Name} fout: {ex}");
            result = ToolResult.Fail(ex.Message);
        }
        finally { InputPause.Changed -= OnPause; }
        sw.Stop();

        VoxLog.Write($"Tool {call.Name} {(result.Ok ? "ok" : "mislukt")} in {sw.ElapsedMilliseconds} ms: {result.Message}");
        if (result.Ok && !job.IsBackground && ScreenFreshness.Invalidates(call.Name, call.Args)) ScreenFreshness.Changed(display);
        var response = Response(result);
        byte[]? image = result.Image;
        int pending = Pending;
        if (dialog is not null) _newDialog = null;
        else if (result.Ok && pending > 0 && !job.IsBackground && FrontWindow() is var front && front != IntPtr.Zero && front != frontBefore && WindowManager.IsDialog(front))
        {
            var w = WindowManager.Describe(front);
            _newDialog = string.IsNullOrEmpty(w?.Title) ? "een dialoogvenster" : w!.Title;
            VoxLog.Write($"Dialoog verschenen midden in een reeks: {_newDialog}");
        }
        if (pending == 0) _newDialog = null;
        bool failed = !result.Ok && !job.Cts.IsCancellationRequested && !job.IsBackground;
        if (failed)
        {
            _failedStep = $"{call.Name}: {result.Message}";
            Interlocked.Exchange(ref _failEnd, long.MinValue);
            Interlocked.Exchange(ref _failStart, Stopwatch.GetTimestamp());
            if (pending > 0) _skip = pending;
        }
        // Mid-burst the model does not look until the last step: skip the screenshot (saves ~300 ms per step).
        bool lastOfBurst = pending == 0 || !result.Ok;
        if (!lastOfBurst) response["screen"] = "Schermbeeld volgt na de laatste stap.";
        if (image is null && lastOfBurst && tool.RefreshScreen && AfterTool is { } after && !job.Cts.IsCancellationRequested)
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token, _shutdown.Token);
                budget.CancelAfter(TimeSpan.FromSeconds(5)); // settle + capture + watching for a dialog + its element list
                if (await after(tool, budget.Token).ConfigureAwait(false) is { } screen)
                {
                    image = screen.Image;
                    if (screen.Note is not null) response["screen"] = screen.Note;
                    if (screen.Ui is not null) response["ui_elements"] = screen.Ui;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !job.Cts.IsCancellationRequested)
            {
                VoxLog.Write("Schermbeeld na actie mislukt: " + ex.Message);
            }
            catch (OperationCanceledException) { }
        }
        if (lastOfBurst && MemoryHint is { } hint && !job.IsBackground)
        {
            try { if (hint() is { } h) { response["geheugen"] = h; VoxLog.Write("Geheugen-hint: " + h); } }
            catch (Exception ex) { VoxLog.Write("Geheugen-hint mislukt: " + ex.Message); }
        }
        if (job.Detached)
        {
            try { Detached?.Invoke(new DetachedResult(call.Name, display, result.Ok, result.Message, image)); }
            catch (Exception ex) { VoxLog.Write("Resultaat na bevestiging melden mislukt: " + ex.Message); }
        }
        RespondOnce(job, response, image);
        if (failed) Interlocked.Exchange(ref _failEnd, Stopwatch.GetTimestamp());
        Finished?.Invoke(activity with { Ok = result.Ok, Message = result.Message, DurationMs = sw.ElapsedMilliseconds });
    }

    /// <summary>The user is deciding whether to interrupt Vox: nothing starts until then (stopping a task may).</summary>
    private static async Task<ToolResult?> PausedAsync(ToolDefinition tool, ToolBudget time, CancellationToken ct)
    {
        if (!InputPause.Active || tool.Name == "computer_use_stop") return null;
        time.Pause(); // it began before this step
        try { await InputPause.WaitAsync(ct).ConfigureAwait(false); return null; }
        catch (InputInterruptedException ex) { return ToolResult.Fail(ex.Message); }
        finally { time.Resume(); }
    }

    private void RespondOnce(Job job, JsonObject response, byte[]? image)
    {
        if (!job.TryMarkResponded()) return;
        try { job.Respond(response, image); }
        catch (Exception ex) { VoxLog.Write("Tool-antwoord versturen mislukt: " + ex.Message); }
    }

    private JsonObject Response(ToolResult r)
    {
        var o = new JsonObject { ["ok"] = r.Ok, [r.Ok ? "result" : "error"] = r.Message };
        if (r.Data is not null)
            foreach (var kv in r.Data) o[kv.Key] = kv.Value?.DeepClone();
        if (!o.ContainsKey("active_window"))
        {
            try
            {
                if (_context() is { } ctx)
                    foreach (var kv in ctx) o[kv.Key] = kv.Value?.DeepClone();
            }
            catch { /* context is best effort */ }
        }
        return o;
    }

    public void Dispose()
    {
        CancelAll("Vox wordt afgesloten.");
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
    }
}
