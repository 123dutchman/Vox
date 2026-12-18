using System.Text.Json.Nodes;
using Vox.Core.Tools;

namespace Vox.Tests;

[Collection("freshness")] // static state
public class FreshnessTests
{
    [Theory]
    [InlineData("press_key", "{\"key\":\"b\"}", false)]
    [InlineData("press_key", "{\"key\":\"enter\"}", true)]
    [InlineData("press_key", "{\"key\":\"escape\"}", true)]
    [InlineData("hotkey", "{\"keys\":\"ctrl+n\"}", true)]
    [InlineData("hotkey", "{\"keys\":\"shift+]\"}", false)]
    [InlineData("draw_shape", "{}", false)]
    [InlineData("click_element", "{}", false)]
    [InlineData("wait_for", "{}", true)]
    [InlineData("type_text", "{}", true)]
    [InlineData("click_at", "{}", true)]
    public void Steps_that_change_the_screen_are_recognised(string tool, string args, bool expected) =>
        Assert.Equal(expected, ScreenFreshness.Invalidates(tool, JsonNode.Parse(args)!.AsObject()));

    [Fact]
    public void Coordinates_need_a_look_after_a_change()
    {
        var look = DateTime.UtcNow.AddSeconds(-1);
        var old = ScreenFreshness.LastLook;
        try
        {
            ScreenFreshness.LastLook = () => look;
            ScreenFreshness.Reset();
            Assert.Null(ScreenFreshness.Check());
            ScreenFreshness.Changed("ctrl+n ingedrukt");
            var fail = ScreenFreshness.Check();
            Assert.NotNull(fail);
            Assert.Contains("ctrl+n", fail!.Message);
            look = DateTime.UtcNow.AddSeconds(1); // the model got the screen again
            Assert.Null(ScreenFreshness.Check());
        }
        finally { ScreenFreshness.LastLook = old; ScreenFreshness.Reset(); }
    }
}
