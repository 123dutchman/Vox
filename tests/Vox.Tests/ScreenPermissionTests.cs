using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Tools;
using Vox.Gemini;
using Vox.Shared;
using Xunit;

namespace Vox.Tests;

public class ScreenPermissionTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    private static ScreenPermission Asked()
    {
        var p = new ScreenPermission();
        p.Request(T0);
        return p;
    }

    [Fact]
    public void A_direct_order_needs_no_question()
    {
        var p = Asked();
        Assert.False(p.Needed(At(1)));
        Assert.False(p.Needed(At(90))); // only thinking
        p.OwnStep("Read"); // a quick look at CLAUDE.md
        Assert.False(p.Needed(At(5)));
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("Write")]
    public void After_changing_code_Vox_asks_at_once(string tool)
    {
        var p = Asked();
        p.OwnStep(tool);
        Assert.True(p.Needed(At(2)));
    }

    [Fact]
    public void After_a_longer_build_Vox_asks()
    {
        var p = Asked();
        p.OwnStep("Bash");
        Assert.False(p.Needed(At(10)));
        Assert.True(p.Needed(T0 + ScreenPermission.AfterRequest + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void One_yes_covers_the_test_until_Claude_works_on_code_again()
    {
        var p = Asked();
        p.OwnStep("Edit");
        p.Answer(yes: true, At(60));
        Assert.False(p.Needed(At(61)));
        p.ScreenStep(At(70));
        p.OwnStep("Bash"); // starts the app again
        Assert.False(p.Needed(At(80)));
        p.ScreenStep(At(82));
        Assert.False(p.Needed(At(400))); // no own work: still the same test
        p.OwnStep("Edit"); // solves what it found
        Assert.True(p.Needed(At(401)));
    }

    [Fact]
    public void Long_own_work_during_a_test_asks_again()
    {
        var p = Asked();
        p.ScreenStep(At(5));
        p.OwnStep("Bash");
        Assert.False(p.Needed(At(5) + ScreenPermission.AfterStep));
        Assert.True(p.Needed(At(6) + ScreenPermission.AfterStep));
    }

    [Fact]
    public void A_no_holds_until_the_next_request()
    {
        var p = Asked();
        p.OwnStep("Edit");
        p.Answer(yes: false, At(30));
        Assert.True(p.WasRefused);
        p.ScreenStep(At(31)); // a refused step gives no right to the next one
        Assert.True(p.Needed(At(32)));
        p.TurnEnded();
        p.Request(At(100));
        Assert.False(p.WasRefused);
        Assert.False(p.Needed(At(101)));
    }

    [Fact]
    public void Something_said_during_the_work_is_no_permission()
    {
        var p = Asked();
        p.OwnStep("Edit");
        p.Request(At(20)); // "maak hem ook groter"
        Assert.True(p.Needed(At(21)));
        p.Answer(yes: false, At(30));
        p.Request(At(40)); // after a no: ask again, still not just start
        Assert.False(p.WasRefused);
        Assert.True(p.Needed(At(41)));
    }

    [Fact]
    public void The_mouse_is_the_users_until_the_yes_and_just_after_it()
    {
        var p = Asked();
        p.OwnStep("Edit");
        Assert.True(p.MouseIsUsers(At(5)));
        p.Answer(yes: true, At(6));
        Assert.True(p.MouseIsUsers(At(7))); // the hand that clicked "Ga je gang"
        Assert.False(p.MouseIsUsers(At(8)));
    }

    [Theory]
    [InlineData("click_at", true)]
    [InlineData("focus_window", true)]
    [InlineData("computer_use_task", true)]
    [InlineData("look_at_screen", false)]
    [InlineData("save_flow", false)]
    [InlineData("computer_use_stop", false)]
    public void Only_steps_that_take_the_mouse_or_keyboard(string tool, bool applies) => Assert.Equal(applies, ScreenPermission.Applies(tool));

    [Fact]
    public async Task A_refused_tool_does_not_run()
    {
        var ran = new List<string>();
        var registry = new ToolRegistry();
        foreach (var name in new[] { "look", "click" })
            registry.Add(new ToolDefinition { Name = name, Description = name, RefreshScreen = false, Handler = (_, _) => { ran.Add(name); return Task.FromResult(ToolResult.Success("ok")); } });
        using var executor = new ToolExecutor(registry, () => null)
        {
            BeforeTool = (tool, _, _) => Task.FromResult(tool.Name == "click" ? ToolResult.Fail("nu niet") : null),
        };
        var look = new TaskCompletionSource<JsonObject>();
        var click = new TaskCompletionSource<JsonObject>();
        executor.Enqueue(new FunctionCall("1", "look", new JsonObject()), r => look.TrySetResult(r));
        Assert.True((bool)(await look.Task.WaitAsync(TimeSpan.FromSeconds(5)))["ok"]!);
        executor.Enqueue(new FunctionCall("2", "click", new JsonObject()), r => click.TrySetResult(r));
        var refused = await click.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False((bool)refused["ok"]!);
        Assert.Equal("nu niet", (string?)refused["error"]);
        Assert.Equal(["look"], ran);
    }

    [Fact]
    public async Task The_question_to_take_over_is_not_answered_with_Enter()
    {
        var broker = new ConfirmBroker();
        var shown = new List<ConfirmPrompt?>();
        broker.Changed += shown.Add;
        foreach (var kind in new[] { ImportantKind.TakeOver, ImportantKind.Send })
        {
            var answer = broker.AskAsync(new ImportantAction(kind, "x"), false, TimeSpan.FromSeconds(5), default);
            broker.Answer(true);
            Assert.True(await answer);
        }
        Assert.False(shown[0]!.Keys);
        Assert.Equal("Ga je gang", shown[0]!.Yes);
        Assert.True(shown[2]!.Keys);
        Assert.Equal("Bevestigen", shown[2]!.Yes);
    }
}
