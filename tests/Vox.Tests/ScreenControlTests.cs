using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Tools;
using Vox.Gemini;
using Xunit;

namespace Vox.Tests;

public class ScreenControlTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("click_at", true)]
    [InlineData("type_text", true)]
    [InlineData("select_tab", true)]
    [InlineData("open_app", true)]
    [InlineData("look_at_screen", false)]
    [InlineData("list_windows", false)]
    [InlineData("wait_for", false)]
    [InlineData("remember", false)]
    [InlineData("recall", false)]
    public void Only_steps_that_operate_the_computer_count(string tool, bool operates)
    {
        Assert.Equal(operates, ScreenControl.Operates(tool));
        var c = new ScreenControl();
        c.Step(tool, T0);
        Assert.Equal(operates, c.BetweenSteps(inProject: true, T0.AddSeconds(2)));
        Assert.Equal(operates, c.BetweenSteps(inProject: false, T0.AddSeconds(2)));
    }

    [Fact]
    public void Working_on_code_leaves_the_mouse_to_the_user()
    {
        var c = new ScreenControl();
        Assert.False(c.BetweenSteps(inProject: true, T0)); // only code so far
        c.Step("click_at", T0);
        Assert.True(c.BetweenSteps(inProject: true, T0.AddSeconds(5)));
        c.End(); // Claude edits a file
        Assert.False(c.BetweenSteps(inProject: true, T0.AddSeconds(5)));
        c.Step("look_at_screen", T0.AddSeconds(6));
        Assert.False(c.BetweenSteps(inProject: true, T0.AddSeconds(7)));
        c.Step("click_at", T0.AddSeconds(8)); // and tests again
        Assert.True(c.BetweenSteps(inProject: true, T0.AddSeconds(9)));
    }

    [Fact]
    public void In_a_project_the_mouse_is_free_after_a_pause_but_not_during_an_ordinary_task()
    {
        var c = new ScreenControl();
        c.Step("click_at", T0);
        var later = T0 + ScreenControl.ProjectPause;
        Assert.False(c.BetweenSteps(inProject: true, later));
        Assert.True(c.BetweenSteps(inProject: false, later));
    }

    [Fact]
    public async Task Executor_tells_which_kind_of_tool_runs()
    {
        var release = new TaskCompletionSource();
        var registry = new ToolRegistry();
        foreach (var name in new[] { "remember", "click_at" })
            registry.Add(new ToolDefinition { Name = name, Description = name, RefreshScreen = false, Handler = async (_, _) => { await release.Task; return ToolResult.Success("ok"); } });
        using var executor = new ToolExecutor(registry, () => null);

        var done = new TaskCompletionSource();
        executor.Enqueue(new FunctionCall("1", "remember", new JsonObject()), _ => { });
        Assert.True(executor.IsBusy);
        Assert.False(executor.IsRunning(ScreenControl.Operates));
        executor.Enqueue(new FunctionCall("2", "click_at", new JsonObject()), _ => done.TrySetResult());
        Assert.True(executor.IsRunning(ScreenControl.Operates));
        release.SetResult();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 100 && executor.IsBusy; i++) await Task.Delay(20);
        Assert.False(executor.IsRunning(ScreenControl.Operates));
    }

    [Fact]
    public void Claude_offers_a_screen_test_and_waits_for_a_yes()
    {
        var guide = ClaudeProject.Guide(@"C:\proj");
        Assert.Contains("pas na een ja", guide);
        Assert.Contains("via computerbesturing", guide);
        Assert.Contains("vox-next", guide);
        // Without computer control there is nothing to offer.
        var off = ClaudeProject.Guide(@"C:\proj", screen: false);
        Assert.DoesNotContain("pas na een ja", off);
        Assert.Contains("bied geen test op het scherm of testflow aan", off);
    }
}
