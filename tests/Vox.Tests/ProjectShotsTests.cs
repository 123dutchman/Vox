using System.Drawing;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Tools;
using Vox.Vision;

namespace Vox.Tests;

public sealed class ProjectShotsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vox-shots-").FullName;
    private readonly string _project;

    public ProjectShotsTests()
    {
        ProjectShots.StoreDirOverride = Path.Combine(_root, "store");
        _project = Directory.CreateDirectory(Path.Combine(_root, "Mijn app")).FullName;
    }

    public void Dispose() { ProjectShots.StoreDirOverride = null; Directory.Delete(_root, true); }

    private static byte[] Png(Color color, bool text = false)
    {
        using var b = new Bitmap(200, 150);
        using (var g = Graphics.FromImage(b)) { g.Clear(color); if (text) g.FillRectangle(Brushes.White, 40, 90, 50, 20); }
        return WindowPicture.Png(b);
    }

    [Fact]
    public void A_kept_picture_is_found_again_for_its_own_project_only()
    {
        var now = new DateTime(2026, 12, 30, 14, 15, 30);
        var a = ProjectShots.Save(_project, Png(Color.Navy), now);
        var b = ProjectShots.Save(_project, Png(Color.Red), now);
        Assert.Equal("vox-beeld:20261230-141530.png", a);
        Assert.Equal("vox-beeld:20261230-141530-2.png", b);
        Assert.True(File.Exists(ProjectShots.FileOf(a, _project)));
        Assert.NotEqual(ProjectShots.FileOf(a, _project), ProjectShots.FileOf(b, _project));
        Assert.Null(ProjectShots.FileOf(a, Directory.CreateDirectory(Path.Combine(_root, "Andere")).FullName));
        Assert.Empty(Directory.GetFiles(_project)); // nothing in the project itself
    }

    [Theory]
    [InlineData("vox-beeld:../../geheim.png")]
    [InlineData("vox-beeld:20261230-000000.png")]
    [InlineData("https://example.com/a.png")]
    [InlineData(@"\\server\deel\a.png")]
    [InlineData("//server/deel/a.png")]
    [InlineData("../buiten.png")]
    [InlineData("notitie.txt")]
    [InlineData("weg.png")]
    public void Other_images_are_not_shown(string url)
    {
        File.WriteAllBytes(Path.Combine(_root, "buiten.png"), Png(Color.Red));
        File.WriteAllText(Path.Combine(_project, "notitie.txt"), "x");
        Assert.Null(ProjectShots.FileOf(url, _project));
    }

    [Fact]
    public void An_image_in_the_project_is_shown()
    {
        Directory.CreateDirectory(Path.Combine(_project, "docs"));
        var file = Path.Combine(_project, "docs", "nieuw scherm.png");
        File.WriteAllBytes(file, Png(Color.Red));
        foreach (var url in new[] { "docs/nieuw scherm.png", "docs/nieuw%20scherm.png", file, new Uri(file).AbsoluteUri })
            Assert.Equal(file, ProjectShots.FileOf(url, _project));
        Assert.Null(ProjectShots.FileOf("docs/nieuw scherm.png", null));
    }

    [Fact]
    public void Markdown_knows_an_image_and_the_voice_skips_it()
    {
        const string answer = "De knop staat er.\n\n![De nieuwe knop](vox-beeld:20261230-141530.png)\n\nDe tests slagen.";
        var image = Assert.Single(Markdown.Parse(answer).OfType<MdParagraph>().SelectMany(p => p.Inlines), i => i.Kind == MdInlineKind.Image);
        Assert.Equal(("De nieuwe knop", "vox-beeld:20261230-141530.png"), (image.Text, image.Url));
        Assert.Equal("De knop staat er.\n\nDe tests slagen.", Markdown.Plain(answer, spoken: true));
        Assert.Contains("[beeld: De nieuwe knop]", Markdown.Plain(answer));
        Assert.Equal(MdInlineKind.Link, Assert.Single(Markdown.Parse("[App.cs](src/App.cs)").OfType<MdParagraph>().Single().Inlines).Kind);
    }

    [Theory]
    [InlineData("http://localhost:5173/klanten?x=1", true)]
    [InlineData("localhost:3000", true)]
    [InlineData("https://127.0.0.1:8443/", true)]
    [InlineData("http://[::1]:80/", true)]
    [InlineData("http://app.localhost:3000/", true)]
    [InlineData("index.html", true)]
    [InlineData("https://example.com/", false)]
    [InlineData("http://localhost.example.com/", false)]
    [InlineData("http://naam:geheim@localhost/", false)]
    [InlineData("../buiten.html", false)]
    [InlineData("weg.html", false)]
    [InlineData("file://server/deel/index.html", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Only_pages_of_the_project_itself(string url, bool allowed)
    {
        File.WriteAllText(Path.Combine(_project, "index.html"), "<p>x");
        File.WriteAllText(Path.Combine(_root, "buiten.html"), "<p>x");
        Assert.Equal(allowed, ShotTools.PageOf(url, _project) is not null);
    }

    [Fact]
    public void An_empty_window_is_no_picture()
    {
        using var empty = new Bitmap(new MemoryStream(Png(Color.White)));
        using var filled = new Bitmap(new MemoryStream(Png(Color.Navy, text: true)));
        Assert.True(WindowPicture.IsBlank(empty));
        Assert.False(WindowPicture.IsBlank(filled));
    }

    [Fact]
    public void Making_a_picture_is_no_computer_control()
    {
        Assert.False(ScreenControl.Operates(ShotTools.Save));
        Assert.False(ScreenPermission.Applies(ShotTools.Save));
        Assert.False(ScreenFreshness.Invalidates(ShotTools.Save, new()));
        var guide = ClaudeProject.Guide(_project);
        Assert.Contains("save_screenshot", guide);
        Assert.Contains("save_screenshot", ClaudeProject.Guide(_project, screen: false));
    }
}
