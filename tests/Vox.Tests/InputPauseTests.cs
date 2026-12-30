using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core.ComputerUse;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

/// <summary>The user grabbed the mouse and decides whether Vox must stop. (InputPause is static: never alongside other tests.)</summary>
[Collection(ConfirmGateCollection.Name)]
public class InputPauseTests : IDisposable
{
    public void Dispose() => InputPause.Stop();

    private static ToolRegistry Registry(ConcurrentQueue<string> done, TimeSpan? limit = null)
    {
        var r = new ToolRegistry();
        ToolDefinition Tool(string name, Func<CancellationToken, Task> work) => new()
        {
            Name = name, Description = "test", RefreshScreen = false, Timeout = limit ?? TimeSpan.FromSeconds(10),
            Handler = async (_, ct) => { await work(ct); done.Enqueue(name); return ToolResult.Success("gedaan"); },
        };
        r.Add(Tool("click", _ => Task.CompletedTask));
        // Like typing a long text: pieces of input with a moment in between.
        r.Add(Tool("type", async ct => { for (int i = 0; i < 10; i++) { InputPause.Run(() => done.Enqueue("stuk")); await Task.Delay(40, ct); } }));
        r.Add(Tool("computer_use_stop", _ => Task.CompletedTask));
        return r;
    }

    private static Task<JsonObject> Do(ToolExecutor exec, string tool)
    {
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        exec.Enqueue(new FunctionCall(Guid.NewGuid().ToString(), tool, new JsonObject()), r => answer.TrySetResult(r));
        return answer.Task;
    }

    private static Task<T> Soon<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Nothing_starts_while_the_question_is_open()
    {
        var done = new ConcurrentQueue<string>();
        using var exec = new ToolExecutor(Registry(done), () => null);
        InputPause.Begin();
        var click = Do(exec, "click");
        await Task.Delay(250);
        Assert.Empty(done);
        InputPause.Continue(moved: false);
        Assert.True((bool)(await Soon(click))["ok"]!);
        Assert.Equal(["click"], done);
    }

    [Fact]
    public async Task A_running_step_stands_still_and_goes_on_where_it_was()
    {
        var done = new ConcurrentQueue<string>();
        using var exec = new ToolExecutor(Registry(done), () => null);
        var typing = Do(exec, "type");
        await Task.Delay(100);
        InputPause.Begin();
        int before = done.Count;
        await Task.Delay(300);
        Assert.InRange(before, 1, 9);
        Assert.Equal(before, done.Count);
        InputPause.Continue(moved: false);
        Assert.True((bool)(await Soon(typing))["ok"]!);
        Assert.Equal(11, done.Count);
    }

    [Theory]
    [InlineData("click")]
    [InlineData("type")]
    public async Task After_the_user_did_something_the_model_must_look_first(string tool)
    {
        var done = new ConcurrentQueue<string>();
        using var exec = new ToolExecutor(Registry(done), () => null);
        if (tool == "click") InputPause.Begin();
        var step = Do(exec, tool);
        await Task.Delay(100);
        InputPause.Begin();
        await Task.Delay(100);
        InputPause.Continue(moved: true);
        var answer = await Soon(step);
        Assert.False((bool)answer["ok"]!);
        Assert.Equal(InputPause.Moved, (string?)answer["error"]);
        Assert.DoesNotContain(tool, done);
    }

    [Fact]
    public async Task Stopping_cancels_the_waiting_step()
    {
        var done = new ConcurrentQueue<string>();
        using var exec = new ToolExecutor(Registry(done), () => null);
        var typing = Do(exec, "type");
        await Task.Delay(100);
        InputPause.Begin();
        int before = done.Count;
        exec.CancelAll("gestopt");
        InputPause.Stop();
        Assert.Equal("gestopt", (string?)(await Soon(typing))["error"]);
        await Task.Delay(150);
        Assert.Equal(before, done.Count);
    }

    [Fact]
    public async Task Thinking_about_it_does_not_cost_the_step_its_time()
    {
        var done = new ConcurrentQueue<string>();
        using var exec = new ToolExecutor(Registry(done, TimeSpan.FromMilliseconds(900)), () => null);
        var typing = Do(exec, "type");
        await Task.Delay(100);
        InputPause.Begin();
        await Task.Delay(1300);
        InputPause.Continue(moved: false);
        Assert.True((bool)(await Soon(typing))["ok"]!);
    }

    [Fact]
    public async Task A_background_task_can_be_stopped_while_the_question_is_open()
    {
        var done = new ConcurrentQueue<string>();
        using var exec = new ToolExecutor(Registry(done), () => null);
        InputPause.Begin();
        Assert.True((bool)(await Soon(Do(exec, "computer_use_stop")))["ok"]!);
    }

    [Fact]
    public async Task The_time_limit_of_a_background_task_stands_still_too()
    {
        var clock = new TaskClock();
        clock.Restart();
        InputPause.Begin();
        var result = new TaskCompletionSource<int>();
        var waiting = clock.WaitAsync(result.Task, TimeSpan.FromMilliseconds(1100), default);
        await Task.Delay(1500);
        InputPause.Continue(moved: false);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 900);
        await Assert.ThrowsAsync<TimeoutException>(() => Soon(waiting));
    }

    [Fact]
    public async Task No_answer_means_stop_but_not_doing_an_important_step()
    {
        var broker = new ConfirmBroker();
        var shown = new List<ConfirmPrompt?>();
        broker.Changed += shown.Add;
        Assert.True(await broker.AskAsync(new ImportantAction(ImportantKind.Interrupt, "Vox staat stil."), false, TimeSpan.FromMilliseconds(80), default));
        Assert.False(await broker.AskAsync(new ImportantAction(ImportantKind.Send, "klikken"), false, TimeSpan.FromMilliseconds(80), default));
        var q = shown[0]!;
        Assert.Equal(("Weet je zeker dat je wilt onderbreken?", "Vox staat stil.", "Ja, onderbreek", "Nee, ga verder"), (q.Title, q.Sentence, q.Yes, q.No));
        Assert.Equal("dan stopt Vox", q.NoAnswer);
        Assert.False(q.Keys);
        Assert.Equal("Vox wil: klikken.", shown[2]!.Sentence);
        Assert.Equal("dan gebeurt het niet", shown[2]!.NoAnswer);
    }

    [Theory]
    [InlineData("ja", true)]
    [InlineData("stop", true)]
    [InlineData("ja, onderbreek maar", true)]
    [InlineData("nee", false)]
    [InlineData("ga maar verder", false)]
    [InlineData("nee niet stoppen", false)]
    [InlineData("eh", null)]
    public void Spoken_answer_to_the_interruption(string text, bool? stop) => Assert.Equal(stop, ConfirmRules.ParseSpokenInterrupt(text));
}
