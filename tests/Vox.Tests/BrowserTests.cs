using Vox.Automation;

namespace Vox.Tests;

public class BrowserTests
{
    [Theory]
    [InlineData("Google Chrome", "chrome")]
    [InlineData("chrome", "chrome")]
    [InlineData("Microsoft Edge", "edge")]
    [InlineData("edge", "edge")]
    [InlineData("Mozilla Firefox", "firefox")]
    [InlineData("Brave", "brave")]
    [InlineData("Kladblok", null)]
    [InlineData("", null)]
    public void Browser_names_are_recognised(string input, string? expected) =>
        Assert.Equal(expected, Browsers.Normalize(input));

    [Theory]
    [InlineData("chrome", "chrome")]
    [InlineData("msedge", "edge")]
    [InlineData("notepad", null)]
    public void Browser_processes_are_recognised(string process, string? expected) =>
        Assert.Equal(expected, Browsers.FromProcess(process));

    [Fact]
    public void Edge_is_found_on_windows()
    {
        var edge = Browsers.Find("edge");
        Assert.NotNull(edge);
        Assert.EndsWith("msedge.exe", edge, StringComparison.OrdinalIgnoreCase);
        Assert.Null(Browsers.Find("netscape"));
    }
}
