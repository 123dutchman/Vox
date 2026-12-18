using System.Diagnostics;
using System.Text.Json.Nodes;
using Anthropic.Models.Beta.Messages;
using Vox.Core.ComputerUse;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Core.Claude;

/// <summary>
/// The background task ("Besturing: Claude"): a Claude conversation that works through a goal with Vox's own mouse and
/// keyboard tools. Every step goes through a ToolExecutor with the same guards as the live model, and each result
/// carries a fresh screenshot.
/// </summary>
public sealed class ClaudeComputerUseAgent : IComputerUseAgent
{
    private readonly ClaudeChat _chat;
    private readonly ToolExecutor _executor;
    private readonly Func<CancellationToken, Task<byte[]?>> _screenshot;
    private readonly Stopwatch _clock = new();
    private int _steps;

    public int MaxSteps { get; init; } = 40;
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(5);
    public event Action<string>? Progress;
    public bool IsPaused { get; private set; }

    public ClaudeComputerUseAgent(ClaudeChat chat, ToolExecutor executor, Func<CancellationToken, Task<byte[]?>> screenshot)
    {
        _chat = chat;
        _executor = executor;
        _screenshot = screenshot;
        _executor.Started += a => Progress?.Invoke(a.Display);
        _chat.WebSearched += q => { Progress?.Invoke("opzoeken op internet"); VoxLog.Write("Claude zocht op het web: " + q); };
    }

    public async Task<ComputerUseResult> StartAsync(string goal, CancellationToken ct)
    {
        _clock.Restart();
        VoxLog.Write($"Claude-besturing gestart met {_chat.Model}");
        var content = new List<BetaContentBlockParam>();
        if (await _screenshot(ct).ConfigureAwait(false) is { } jpeg) content.Add(ClaudeChat.Image(jpeg));
        content.Add(ClaudeChat.Text("Doel: " + goal));
        return await RunAsync(content, ct).ConfigureAwait(false);
    }

    public async Task<ComputerUseResult> ContinueAsync(bool approve, CancellationToken ct)
    {
        IsPaused = false;
        var content = new List<BetaContentBlockParam>();
        if (await _screenshot(ct).ConfigureAwait(false) is { } jpeg) content.Add(ClaudeChat.Image(jpeg));
        content.Add(ClaudeChat.Text(approve
            ? "De gebruiker staat deze stap toe. Ga verder met het doel."
            : "De gebruiker weigert deze stap. Doe hem niet; stop en zeg kort wat er wel gedaan is."));
        return await RunAsync(content, ct).ConfigureAwait(false);
    }

    private async Task<ComputerUseResult> RunAsync(List<BetaContentBlockParam> content, CancellationToken ct)
    {
        var remaining = TimeLimit - _clock.Elapsed;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1));
        bool overLimit = false;
        try
        {
            while (true)
            {
                var reply = await _chat.SendAsync(content, limit.Token).ConfigureAwait(false);
                if (reply.Calls.Count == 0 || overLimit)
                {
                    var text = reply.Text;
                    if (text.StartsWith("BEVESTIGING:", StringComparison.OrdinalIgnoreCase) && !overLimit)
                    {
                        IsPaused = true;
                        return new ComputerUseResult(ComputerUseOutcome.NeedsConfirmation, text["BEVESTIGING:".Length..].Trim(), _steps, _clock.ElapsedMilliseconds);
                    }
                    if (reply.StopReason == "refusal")
                        return new ComputerUseResult(ComputerUseOutcome.Failed, text, _steps, _clock.ElapsedMilliseconds);
                    return new ComputerUseResult(overLimit ? ComputerUseOutcome.Limit : ComputerUseOutcome.Done,
                        text.Length > 0 ? text : "Klaar.", _steps, _clock.ElapsedMilliseconds);
                }
                _steps += reply.Calls.Count;
                overLimit = _steps > MaxSteps;
                content = overLimit ? LimitResults(reply.Calls) : await RunCallsAsync(reply.Calls, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _executor.CancelAll("De achtergrondtaak is gestopt.");
            return new ComputerUseResult(ComputerUseOutcome.Limit, "De tijdslimiet van de taak is bereikt.", _steps, _clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            _executor.CancelAll("De achtergrondtaak is gestopt.");
            throw;
        }
        catch (Exception ex)
        {
            return new ComputerUseResult(ComputerUseOutcome.Failed, ClaudeErrors.Describe(ex), _steps, _clock.ElapsedMilliseconds);
        }
    }

    /// <summary>Runs the calls of one step in order (the executor skips the rest of a plan after a failure) and collects their results.</summary>
    private async Task<List<BetaContentBlockParam>> RunCallsAsync(IReadOnlyList<ClaudeToolCall> calls, CancellationToken ct)
    {
        var answers = calls.Select(_ => new TaskCompletionSource<BetaContentBlockParam>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        for (int i = 0; i < calls.Count; i++)
        {
            var (call, answer) = (calls[i], answers[i]);
            _executor.Enqueue(new FunctionCall(call.Id, call.Name, call.Arguments), (response, image) => answer.TrySetResult(ClaudeChat.ToolResult(call.Id, response, image)));
        }
        using (ct.Register(() => _executor.CancelAll("De achtergrondtaak is gestopt.")))
            await Task.WhenAll(answers.Select(a => a.Task)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return answers.Select(a => a.Task.Result).ToList();
    }

    private static List<BetaContentBlockParam> LimitResults(IReadOnlyList<ClaudeToolCall> calls) =>
        calls.Select(c => ClaudeChat.ToolResult(c.Id, new JsonObject { ["ok"] = false, ["error"] = "Limiet bereikt: stop nu en zeg kort hoe ver je bent." }, null)).ToList();

    public void Dispose() => _executor.Dispose();
}
