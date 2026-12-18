using System.Drawing;
using Vox.Automation;
using Vox.Core.Tools;

namespace Vox.Tests;

public class DrawTests
{
    [Fact]
    public void Points_parse_in_several_notations()
    {
        Assert.Equal([new Point(400, 300), new Point(500, 250)], DrawTools.ParsePoints("400,300; 500,250"));
        Assert.Equal([new Point(1, 2), new Point(3, 4)], DrawTools.ParsePoints("(1,2) (3,4)"));
        Assert.Equal([new Point(10, 20), new Point(30, 40)], DrawTools.ParsePoints("10 20, 30 40"));
        Assert.Null(DrawTools.ParsePoints("400,300; 500"));
        Assert.Null(DrawTools.ParsePoints("400,300; 1200,5"));
        Assert.Null(DrawTools.ParsePoints("400,300"));
    }

    [Theory]
    [InlineData("circle")]
    [InlineData("ellipse")]
    [InlineData("rectangle")]
    [InlineData("triangle")]
    [InlineData("star")]
    [InlineData("heart")]
    public void Closed_shapes_end_where_they_start_and_fit_their_box(string shape)
    {
        var c = new Point(1000, 600);
        var strokes = DrawTools.ShapeStrokes(shape, c, 400, 200);
        var s = Assert.Single(strokes);
        Assert.True(Math.Abs(s[0].X - s[^1].X) <= 1 && Math.Abs(s[0].Y - s[^1].Y) <= 1, $"{shape} is not closed");
        Assert.All(s, p =>
        {
            Assert.InRange(p.X, c.X - 201, c.X + 201);
            Assert.InRange(p.Y, c.Y - 101, c.Y + 101);
        });
        // uses most of the box
        Assert.True(s.Max(p => p.X) - s.Min(p => p.X) > 300);
        Assert.True(s.Max(p => p.Y) - s.Min(p => p.Y) > 150);
    }

    [Fact]
    public void Arrow_is_two_strokes_and_rotation_turns_a_line()
    {
        Assert.Equal(2, DrawTools.ShapeStrokes("arrow", new Point(0, 0), 200, 0).Count);
        var down = Assert.Single(DrawTools.ShapeStrokes("line", new Point(500, 500), 200, 0, 90));
        Assert.Equal(new Point(500, 400), down[0]);
        Assert.Equal(new Point(500, 600), down[^1]);
    }

    [Fact]
    public void Drag_paths_are_interpolated_in_small_steps()
    {
        var steps = MouseInput.Interpolate([new Point(0, 0), new Point(100, 0), new Point(100, 30)], 4);
        Assert.Equal(new Point(100, 30), steps[^1]);
        Assert.Equal(25 + 8, steps.Count);
        Point prev = new(0, 0);
        foreach (var p in steps)
        {
            Assert.True(Math.Abs(p.X - prev.X) <= 4 && Math.Abs(p.Y - prev.Y) <= 4);
            prev = p;
        }
    }
}

public class DrawPaceTests
{
    [Fact]
    public void Corners_of_a_rectangle_are_found_but_not_the_points_of_a_circle()
    {
        var rect = new List<System.Drawing.Point> { new(0, 0), new(400, 0), new(400, 300), new(0, 300), new(0, 0) };
        var steps = Vox.Automation.MouseInput.Interpolate(rect, 4, out var at);
        var corners = Vox.Automation.MouseInput.Corners(rect, at, Vox.Automation.MouseInput.CornerAngle);
        Assert.Equal(3, corners.Count);
        Assert.Equal(new System.Drawing.Point(400, 0), steps[at[1]]);
        Assert.Contains(at[1], corners);

        var circle = Enumerable.Range(0, 73).Select(i => new System.Drawing.Point(
            (int)Math.Round(500 + 200 * Math.Cos(i * Math.PI / 36)), (int)Math.Round(500 + 200 * Math.Sin(i * Math.PI / 36)))).ToList();
        Vox.Automation.MouseInput.Interpolate(circle, 4, out var cat);
        Assert.Empty(Vox.Automation.MouseInput.Corners(circle, cat, Vox.Automation.MouseInput.CornerAngle));
    }
}
