using System.Drawing;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core.Tools;
using Vox.Vision;

namespace Vox.Tests;

public class UiTests
{
    private static UiElement El(string name, int type = UiAutomation.Button, string? autoId = null, string? value = null) => new()
    {
        Id = 1, ControlType = type, Name = name, AutomationId = autoId, Value = value, Bounds = new Rectangle(10, 10, 80, 24),
    };

    [Theory]
    [InlineData("Verzenden", "verzenden", 100)]
    [InlineData("Verzenden en archiveren", "verzenden", 80)]
    [InlineData("Nu verzenden", "verzenden", 70)]
    [InlineData("Herverzenden", "verzenden", 60)]
    [InlineData("Annuleren", "verzenden", 0)]
    [InlineData("Foto’s bekijken", "fotos", 80)]
    public void Name_matching_scores(string name, string query, int expected) =>
        Assert.Equal(expected, UiAutomation.Matches(El(name), query));

    [Fact]
    public void Name_beats_automation_id()
    {
        Assert.Equal(85, UiAutomation.Matches(El("Iets anders", autoId: "send"), "send"));
        Assert.True(UiAutomation.Matches(El("Send"), "send") > UiAutomation.Matches(El("x", autoId: "send"), "send"));
    }

    [Fact]
    public void Describe_is_compact_and_shows_state()
    {
        var e = new UiElement
        {
            Id = 7, ControlType = UiAutomation.CheckBox, Name = "Herinnering", Bounds = new Rectangle(0, 0, 10, 10), State = "aan", HasFocus = true,
        };
        Assert.Equal("[7] selectievakje \"Herinnering\" (aan, focus)", e.Describe());
        var edit = new UiElement { Id = 2, ControlType = UiAutomation.Edit, Name = "Zoeken", Value = "weer", Bounds = Rectangle.Empty, IsEnabled = false };
        Assert.Equal("[2] invoerveld \"Zoeken\" = \"weer\" (uitgeschakeld)", edit.Describe());
        Assert.True(edit.IsTextInput);
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(500, 500, 1720, 720)]
    [InlineData(1000, 1000, 3439, 1439)]
    public void Normalised_coordinates_map_to_the_monitor(int x, int y, int px, int py)
    {
        var p = UiTools.MapPoint(new Rectangle(0, 0, 3440, 1440), x, y);
        Assert.NotNull(p);
        Assert.InRange(p!.Value.X, px - 2, px + 2);
        Assert.InRange(p.Value.Y, py - 2, py + 2);
    }

    [Fact]
    public void Coordinates_on_a_second_monitor_are_offset_and_out_of_range_is_rejected()
    {
        Assert.Equal(new Point(3440 + 960, 357 + 540), UiTools.MapPoint(new Rectangle(3440, 357, 1920, 1080), 500, 500));
        Assert.Null(UiTools.MapPoint(new Rectangle(0, 0, 100, 100), 1001, 5));
        Assert.Null(UiTools.MapPoint(new Rectangle(0, 0, 100, 100), -1, 5));
    }

    [Fact]
    public async Task Ui_tools_declarations_are_valid()
    {
        var r = new ToolRegistry();
        var uia = await Task.Run(() => new UiAutomation());
        UiTools.Register(r, uia, () => Task.CompletedTask, () => true, (_, _, _) => Task.FromResult<ScreenFrame?>(null), () => null);
        var decls = r.Declarations("BLOCKING");
        foreach (var name in new[] { "get_ui_elements", "click_element", "set_text", "scroll", "click_at" })
            Assert.Contains(decls, d => (string?)d["name"] == name);
        foreach (var d in decls)
            foreach (var prop in (d["parameters"]?["properties"]?.AsObject() ?? new JsonObject()))
                Assert.Matches("^(STRING|INTEGER|NUMBER|BOOLEAN)$", (string?)prop.Value!["type"]);
    }
}
