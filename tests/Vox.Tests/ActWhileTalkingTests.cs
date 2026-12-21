using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.ComputerUse;
using Vox.Core.Tools;
using Vox.Gemini;
using Xunit;

namespace Vox.Tests;

/// <summary>"Uitvoeren terwijl ik praat": Gemini is not cut off by talking, pieces start at once, tasks queue up.</summary>
[Collection(ConfirmGateCollection.Name)]
public class ActWhileTalkingTests
{
    private static VoxSettings Settings(bool on = true, AiProvider input = AiProvider.Gemini, AiProvider control = AiProvider.Gemini) => new()
    {
        ActWhileTalking = on,
        InputProvider = input,
        ControlProvider = control,
        SilenceDurationMs = 500,
        ScreenSharing = ScreenSharing.OnCommand,
    };

    [Fact]
    public void Setup_contains_no_interruption_only_when_asked()
    {
        var on = JsonNode.Parse(LiveProtocol.BuildSetup(new LiveSessionConfig { Model = "m", ActivityHandling = "NO_INTERRUPTION" }))!;
        var off = JsonNode.Parse(LiveProtocol.BuildSetup(new LiveSessionConfig { Model = "m" }))!;
        Assert.Equal("NO_INTERRUPTION", on["setup"]!["realtimeInputConfig"]!["activityHandling"]!.GetValue<string>());
        Assert.NotNull(on["setup"]!["realtimeInputConfig"]!["automaticActivityDetection"]);
        Assert.Null(off["setup"]!["realtimeInputConfig"]!["activityHandling"]);
    }

    [Fact]
    public void Config_with_the_setting_on_does_not_interrupt_and_ends_pieces_sooner()
    {
        var c = VoxSession.BuildConfig(Settings(), new ToolRegistry(), null, false);
        Assert.Equal("NO_INTERRUPTION", c.ActivityHandling);
        Assert.Equal(VoxSession.ActWhileTalkingSilenceMs, c.SilenceDurationMs);
        Assert.Contains("## Uitvoeren terwijl de gebruiker praat", c.SystemInstruction);
    }

    [Fact]
    public void Config_with_the_setting_off_is_unchanged()
    {
        var c = VoxSession.BuildConfig(Settings(on: false), new ToolRegistry(), null, false);
        Assert.Null(c.ActivityHandling);
        Assert.Equal(500, c.SilenceDurationMs);
        Assert.DoesNotContain("Uitvoeren terwijl de gebruiker praat", c.SystemInstruction);
    }

    [Fact]
    public void A_shorter_pause_of_the_user_is_kept()
    {
        var s = Settings();
        s.SilenceDurationMs = 250;
        Assert.Equal(250, VoxSession.BuildConfig(s, new ToolRegistry(), null, false).SilenceDurationMs);
    }

    [Fact]
    public void Only_for_gemini_as_listener()
    {
        Assert.True(VoxSession.ActsWhileTalking(Settings()));
        Assert.True(VoxSession.ActsWhileTalking(Settings(control: AiProvider.Claude)));
        Assert.False(VoxSession.ActsWhileTalking(Settings(input: AiProvider.ChatGpt)));
        Assert.False(VoxSession.ActsWhileTalking(Settings(on: false)));
    }

    [Fact]
    public void Delegating_guide_says_tasks_queue_up()
    {
        Assert.Contains("na elkaar", VoxSession.ActWhileTalkingGuide(Settings(control: AiProvider.Claude)));
    }

    [Theory]
    [InlineData("Stop!")]
    [InlineData("stop")]
    [InlineData(" Vox, hou op.")]
    [InlineData("Houd ermee op")]
    [InlineData("laat maar")]
    [InlineData("stop maar")]
    [InlineData("Stop, stop.")]
    [InlineData("nee stop alsjeblieft")]
    public void Recognises_stop(string text) => Assert.True(SpokenStop.IsStop(text));

    [Theory]
    [InlineData("stop het in de map afbeeldingen")]
    [InlineData("open paint")]
    [InlineData("wacht even")]
    [InlineData("niet stoppen met tekenen")]
    [InlineData("")]
    [InlineData("Vox")]
    public void Ignores_other_speech(string text) => Assert.False(SpokenStop.IsStop(text));

    [Fact]
    public void Stop_in_pieces_fires_once_per_utterance()
    {
        var stop = new SpokenStop();
        var t = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(stop.Heard(" Hou", t));
        Assert.True(stop.Heard(" op.", t.AddMilliseconds(200)));
        Assert.False(stop.Heard(" Stop!", t.AddMilliseconds(400)));
        // A new utterance after a pause can stop again.
        Assert.True(stop.Heard(" Stop.", t.AddSeconds(5)));
    }

    [Fact]
    public void Stop_at_the_end_of_a_longer_sentence_counts_as_its_own_piece()
    {
        var stop = new SpokenStop();
        var t = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(stop.Heard(" en deel hem via Gmail.", t));
        Assert.True(stop.Heard(" Stop!", t.AddMilliseconds(300)));
    }

    // ------------------------------------------------------------------ background tasks queue up

    private sealed class FakeAgent(string goalLog, List<string> log, TaskCompletionSource gate) : IComputerUseAgent
    {
        public event Action<string>? Progress { add { } remove { } }
        public bool IsPaused => false;

        public async Task<ComputerUseResult> StartAsync(string goal, CancellationToken ct)
        {
            lock (log) log.Add("start " + goal);
            await gate.Task.WaitAsync(ct);
            lock (log) log.Add("klaar " + goal);
            return new ComputerUseResult(ComputerUseOutcome.Done, "klaar: " + goal, 1, 1);
        }

        public Task<ComputerUseResult> ContinueAsync(bool approve, CancellationToken ct) => throw new NotSupportedException(goalLog);
        public void Dispose() { }
    }

    private static (ToolDefinition Start, ComputerUseTools Tools, List<string> Log, Dictionary<string, TaskCompletionSource> Gates) Tasks(VoxSettings s)
    {
        var log = new List<string>();
        var gates = new Dictionary<string, TaskCompletionSource>();
        var tools = new ComputerUseTools(() => "", () => s, () => IntPtr.Zero, () => Task.CompletedTask);
        string? next = null;
        tools.CreateClaudeAgent = _ => new FakeAgent("", log, gates[next!]);
        var registry = new ToolRegistry();
        tools.Register(registry);
        Assert.True(registry.TryGet("computer_use_task", out var start));
        var wrapped = new ToolDefinition
        {
            Name = start.Name,
            Description = start.Description,
            Handler = (a, ct) => { next = a["goal"]!.GetValue<string>(); return start.Handler(a, ct); },
        };
        return (wrapped, tools, log, gates);
    }

    private static JsonObject Goal(string g) => new() { ["goal"] = g };

    [Fact]
    public async Task A_second_task_waits_for_the_first_instead_of_replacing_it()
    {
        var (start, tools, log, gates) = Tasks(Settings(control: AiProvider.Claude));
        gates["open paint"] = new TaskCompletionSource();
        gates["teken een huisje"] = new TaskCompletionSource();
        gates["teken een huisje"].SetResult();

        var first = start.Handler(Goal("open paint"), CancellationToken.None);
        await WaitUntil(() => { lock (log) return log.Contains("start open paint"); });
        // The fake picks its gate from the latest goal: create the second agent only after the first is running.
        var second = Task.Run(() => start.Handler(Goal("teken een huisje"), CancellationToken.None));
        await Task.Delay(150);
        lock (log) Assert.Equal(new[] { "start open paint" }, log.ToArray());

        gates["open paint"].SetResult();
        var r1 = await first;
        var r2 = await second;
        Assert.True(r1.Ok, r1.Message);
        Assert.True(r2.Ok, r2.Message);
        lock (log) Assert.Equal(new[] { "start open paint", "klaar open paint", "start teken een huisje", "klaar teken een huisje" }, log.ToArray());
        tools.Dispose();
    }

    [Fact]
    public async Task Stop_also_drops_the_waiting_tasks()
    {
        var (start, tools, log, gates) = Tasks(Settings(control: AiProvider.Claude));
        gates["open paint"] = new TaskCompletionSource();
        gates["teken"] = new TaskCompletionSource();

        var first = start.Handler(Goal("open paint"), CancellationToken.None);
        await WaitUntil(() => { lock (log) return log.Contains("start open paint"); });
        var second = Task.Run(() => start.Handler(Goal("teken"), CancellationToken.None));
        await Task.Delay(150);

        tools.Stop();
        var r1 = await first;
        var r2 = await second;
        Assert.False(r1.Ok);
        Assert.False(r2.Ok);
        lock (log) Assert.DoesNotContain("start teken", log);
    }

    [Fact]
    public async Task Without_the_setting_a_new_task_replaces_the_running_one()
    {
        var (start, tools, log, gates) = Tasks(Settings(on: false, control: AiProvider.Claude));
        gates["open paint"] = new TaskCompletionSource();
        gates["teken"] = new TaskCompletionSource();
        gates["teken"].SetResult();

        var first = start.Handler(Goal("open paint"), CancellationToken.None);
        await WaitUntil(() => { lock (log) return log.Contains("start open paint"); });
        var r2 = await start.Handler(Goal("teken"), CancellationToken.None);
        var r1 = await first;
        Assert.True(r2.Ok, r2.Message);
        Assert.False(r1.Ok);
        tools.Dispose();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
