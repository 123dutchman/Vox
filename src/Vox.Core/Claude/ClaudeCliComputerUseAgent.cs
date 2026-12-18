using System.Diagnostics;
using System.Text.Json.Nodes;
using Vox.Core.ComputerUse;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Core.Claude;

/// <summary>
/// "Besturing: Claude" through the Claude CLI with the user's subscription: one CLI process per task, with Vox's
/// functions through the local tool server. Each call goes through a ToolExecutor with the same guards as elsewhere.
/// </summary>
public sealed class ClaudeCliComputerUseAgent : IComputerUseAgent
{
    private readonly string _model;
    private readonly string _instructions;
    private readonly IReadOnlyList<JsonObject> _declarations;
    private readonly bool _webSearch;
    private readonly ToolExecutor _executor;
    private readonly Func<CancellationToken, Task<byte[]?>> _screenshot;
    private readonly Stopwatch _clock = new();
    private VoxMcpServer? _mcp;
    private ClaudeCli? _cli;
    private TaskCompletionSource<JsonObject>? _result;
    private int _steps;
    private bool _overLimit;

    private readonly string? _account;
    public int MaxSteps { get; init; } = 40;
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(5);
    public event Action<string>? Progress;
    public bool IsPaused { get; private set; }

    public ClaudeCliComputerUseAgent(string? model, string instructions, IReadOnlyList<JsonObject> declarations, bool webSearch,
        ToolExecutor executor, Func<CancellationToken, Task<byte[]?>> screenshot, string? account = null)
    {
        _account = account;
        _model = string.IsNullOrWhiteSpace(model) ? ClaudeChat.DefaultModel : model.Trim();
        _instructions = instructions + "\n\n- De functies van Vox heten bij jou mcp__vox__<naam> (bijv. mcp__vox__click_at); in deze uitleg staan ze zonder dat voorvoegsel.";
        _declarations = declarations;
        _webSearch = webSearch;
        _executor = executor;
        _screenshot = screenshot;
        _executor.Started += a => Progress?.Invoke(a.Display);
    }

    public async Task<ComputerUseResult> StartAsync(string goal, CancellationToken ct)
    {
        _clock.Restart();
        if (await ClaudeCli.SignInProblemAsync(_account, ct).ConfigureAwait(false) is { } problem)
            return new ComputerUseResult(ComputerUseOutcome.Failed, problem, 0, _clock.ElapsedMilliseconds);
        _mcp = new VoxMcpServer(_declarations, RunToolAsync);
        _cli = ClaudeCli.Start(_model, _instructions, _mcp, _webSearch, _account);
        _cli.Event += OnEvent;
        _cli.Exited += err => _result?.TrySetException(new InvalidOperationException("De Claude-CLI stopte" + (err.Length > 0 ? ": " + err.Split('\n')[0] : ".")));
        VoxLog.Write($"Claude-besturing (abonnement, CLI, {await ClaudeCli.DescribeAccountAsync(_account, ct).ConfigureAwait(false)}) gestart met {_model}");
        var content = new JsonArray();
        if (await _screenshot(ct).ConfigureAwait(false) is { } jpeg) content.Add(ClaudeCli.Image(jpeg));
        content.Add(ClaudeCli.Text("Doel: " + goal));
        return await RunTurnAsync(content, ct).ConfigureAwait(false);
    }

    public async Task<ComputerUseResult> ContinueAsync(bool approve, CancellationToken ct)
    {
        IsPaused = false;
        var content = new JsonArray();
        if (await _screenshot(ct).ConfigureAwait(false) is { } jpeg) content.Add(ClaudeCli.Image(jpeg));
        content.Add(ClaudeCli.Text(approve
            ? "De gebruiker staat deze stap toe. Ga verder met het doel."
            : "De gebruiker weigert deze stap. Doe hem niet; stop en zeg kort wat er wel gedaan is."));
        return await RunTurnAsync(content, ct).ConfigureAwait(false);
    }

    private async Task<ComputerUseResult> RunTurnAsync(JsonArray content, CancellationToken ct)
    {
        var result = _result = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _cli!.Send(content);
            var remaining = TimeLimit - _clock.Elapsed;
            var ev = await result.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            VoxLog.Write("Claude-besturing " + ClaudeCli.DescribeResult(ev));
            var text = ((string?)ev["result"] ?? "").Trim();
            long elapsed = _clock.ElapsedMilliseconds;
            if (ev["is_error"]?.GetValue<bool>() == true)
                return new ComputerUseResult(ComputerUseOutcome.Failed, ClaudeCliLiveConnection.Friendly(text.Length > 0 ? text : (string?)ev["subtype"] ?? "fout"), _steps, elapsed);
            if (text.StartsWith("BEVESTIGING:", StringComparison.OrdinalIgnoreCase) && !_overLimit)
            {
                IsPaused = true;
                return new ComputerUseResult(ComputerUseOutcome.NeedsConfirmation, text["BEVESTIGING:".Length..].Trim(), _steps, elapsed);
            }
            return new ComputerUseResult(_overLimit ? ComputerUseOutcome.Limit : ComputerUseOutcome.Done, text.Length > 0 ? text : "Klaar.", _steps, elapsed);
        }
        catch (TimeoutException)
        {
            Stop();
            return new ComputerUseResult(ComputerUseOutcome.Limit, "De tijdslimiet van de taak is bereikt.", _steps, _clock.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            Stop();
            throw;
        }
        catch (Exception ex)
        {
            Stop();
            return new ComputerUseResult(ComputerUseOutcome.Failed, ex.Message, _steps, _clock.ElapsedMilliseconds);
        }
    }

    private void OnEvent(JsonObject ev)
    {
        switch ((string?)ev["type"])
        {
            case "assistant":
                foreach (var use in (ev["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>().Where(b => (string?)b["type"] == "tool_use" && (string?)b["name"] == "WebSearch"))
                {
                    Progress?.Invoke("opzoeken op internet");
                    VoxLog.Write("Claude zocht op het web: " + ((string?)use["input"]?["query"] ?? "(zoekvraag onbekend)"));
                }
                break;
            case "result":
                _result?.TrySetResult(ev);
                break;
        }
    }

    private async Task<(JsonObject, byte[]?)> RunToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (++_steps > MaxSteps || _clock.Elapsed > TimeLimit)
        {
            _overLimit = true;
            return (new JsonObject { ["ok"] = false, ["error"] = "Limiet bereikt: stop nu en zeg kort hoe ver je bent." }, null);
        }
        var answer = new TaskCompletionSource<(JsonObject, byte[]?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _executor.Enqueue(new FunctionCall("k" + _steps, name, args), (response, image) => answer.TrySetResult((response, image)));
        return await answer.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private void Stop()
    {
        _executor.CancelAll("De achtergrondtaak is gestopt.");
        var cli = _cli;
        _cli = null;
        if (cli is not null) _ = cli.DisposeAsync().AsTask();
    }

    public void Dispose()
    {
        Stop();
        _mcp?.Dispose();
        _executor.Dispose();
    }
}
