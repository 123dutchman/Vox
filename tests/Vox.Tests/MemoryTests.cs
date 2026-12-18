using Vox.Automation;
using Vox.Core;
using Vox.Core.Memory;
using Vox.Core.Tools;

namespace Vox.Tests;

public class MemoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vox-memtest-" + Guid.NewGuid().ToString("N"));
    private string File => Path.Combine(_dir, "memory.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Matching_ignores_case_accents_and_small_words()
    {
        var q = MemoryText.Tokens("Waar staat de offerte van Jansen?");
        Assert.Equal(["offerte", "jansen"], q);
        Assert.Equal(1, MemoryText.Score(q, "Offerte Jansen 2026.docx"));
        Assert.True(MemoryText.Score(MemoryText.Tokens("café"), "Cafe De Hoek") >= 1);
        Assert.True(MemoryText.Score(MemoryText.Tokens("export"), "knop Exporteren rechtsboven") >= 0.75);
        Assert.Equal(0, MemoryText.Score(q, "Photoshop penseel"));
    }

    [Theory]
    [InlineData("wachtwoord: geheim123", true)]
    [InlineData("API key = sk-abc", true)]
    [InlineData("de sleutel is QZ.Xy7RT2kLmN9pQrS4tUvW8xYz1aBcD", true)]
    [InlineData("kaart 4111 1111 1111 1111", true)]
    [InlineData("knop 'Publiceren' zit rechtsboven in de groene balk", false)]
    [InlineData("offertes staan in C:\\Users\\Thomas\\Documents\\Offertes2026", false)]
    [InlineData("het CMS staat op https://cms.example.com/admin/pages/overview", false)]
    public void Secrets_are_recognised(string text, bool secret) => Assert.Equal(secret, MemoryText.LooksSecret(text));

    [Fact]
    public void A_fact_said_again_replaces_the_old_one_and_survives_a_restart()
    {
        var m = new GlobalMemory(File);
        var first = m.Remember("Sentinel CMS", "knop 'Publiceren' zit rechtsboven", "knop");
        Assert.False(first!.Value.Replaced);
        var moved = m.Remember("Sentinel CMS", "knop 'Publiceren' zit nu linksonder in het menu", "knop");
        Assert.True(moved!.Value.Replaced);
        m.Remember("Photoshop", "exporteren als PNG: Bestand, Exporteren, Snel exporteren", "werkwijze");
        Assert.Equal(2, m.Count);
        Assert.Null(m.Remember("Bank", "wachtwoord: hallo123", "overig"));

        var again = new GlobalMemory(File);
        Assert.Equal(2, again.Count);
        var hit = Assert.Single(again.Search("publiceren sentinel"));
        Assert.Contains("linksonder", hit.Note.Text);
        Assert.Equal(1, hit.Note.Uses);
    }

    [Fact]
    public void Notes_come_up_for_the_program_or_website_in_front()
    {
        var m = new GlobalMemory(File);
        m.Remember("Sentinel Content Management", "knop 'Publiceren' zit rechtsboven", "knop");
        m.Remember("Photoshop", "penseel: toets b", "werkwijze");
        Assert.Single(m.ForContext("Sentinel Content Management - Work - Microsoft Edge msedge Edge"));
        Assert.Single(m.ForContext("Naamloos-1 @ 66,7% (RGB/8) Photoshop Photoshop"));
        Assert.Empty(m.ForContext("Inbox - Outlook olk Outlook"));
    }

    [Fact]
    public void Forget_removes_only_clear_matches()
    {
        var m = new GlobalMemory(File);
        m.Remember("Photoshop", "penseel: toets b", "werkwijze");
        m.Remember("Excel", "draaitabel via Invoegen", "werkwijze");
        Assert.Empty(m.Forget("Word"));
        var gone = Assert.Single(m.Forget("photoshop penseel"));
        Assert.Equal("Photoshop", gone.About);
        Assert.Equal(1, m.Count);
    }

    [Fact]
    public void Hints_come_once_per_quarter_and_learned_button_trouble_is_mentioned()
    {
        var m = new GlobalMemory(File);
        m.Remember("Photoshop", "penseel: toets b", "werkwijze");
        for (int i = 0; i < 3; i++) m.RecordUi("Photoshop", found: false);
        var tools = new MemoryTools(new SessionMemory(), m, new SystemIndex(), null!);
        var now = DateTime.UtcNow;
        var hint = tools.Hint("Naamloos-1 @ 66,7% (RGB/8)", "Photoshop", now);
        Assert.NotNull(hint);
        Assert.Contains("toets b", hint);
        Assert.Contains("click_at", hint);
        Assert.Null(tools.Hint("Naamloos-1", "Photoshop", now.AddMinutes(5)));
        Assert.NotNull(tools.Hint("Naamloos-1", "Photoshop", now.AddMinutes(16)));
        Assert.Null(tools.Hint("Inbox", "olk", now));

        m.RecordUi("Excel", found: true);
        for (int i = 0; i < 5; i++) m.RecordUi("Excel", found: false);
        Assert.Null(tools.Hint("Map1 - Excel", "EXCEL", now)); // buttons were found there once: no advice
    }

    [Fact]
    public void The_session_remembers_what_was_opened_and_closed()
    {
        var s = new SessionMemory();
        var t0 = DateTime.Now;
        var edge = new WindowInfo(1, "Inbox - Work - Microsoft Edge", "msedge", 10, false);
        var pad = new WindowInfo(2, "notities.txt - Kladblok", "notepad", 11, false);
        s.Update([edge], t0);
        s.Update([edge, pad], t0.AddMinutes(1));
        Assert.Contains("(geopend", s.Overview());
        s.Update([edge], t0.AddMinutes(2));
        var closed = s.Search(MemoryText.Tokens("notities"));
        Assert.Contains("gesloten", closed[0].Line);

        var root = new UiElement { Id = 1, ControlType = UiAutomation.TabItem, Name = "x", Bounds = default };
        s.UpdateTabs([new BrowserTab(edge, "Sentinel Content Management", 0, false, root), new BrowserTab(edge, "YouTube", 1, true, root)], [edge.Handle], t0.AddMinutes(3));
        Assert.Contains("select_tab", s.Search(MemoryText.Tokens("sentinel"))[0].Line);
        s.UpdateTabs([new BrowserTab(edge, "YouTube", 0, true, root)], [edge.Handle], t0.AddMinutes(4));
        Assert.Contains(s.Search(MemoryText.Tokens("sentinel")), h => h.Line.Contains("gesloten") && h.Line.Contains("tabblad"));
    }

    [Fact]
    public void Site_names_come_from_the_browser_title() =>
        Assert.Equal("Sentinel Content Management", MemoryTools.SiteName("Sentinel Content Management - Work - Microsoft​ Edge"));

    [Fact]
    public void Memory_tools_follow_the_memory_setting_also_without_computer_control()
    {
        ToolDefinition T(string n) => new() { Name = n, Description = "d", Handler = (_, _) => Task.FromResult(ToolResult.Success("")) };
        var on = new VoxSettings { EnableComputerControl = false };
        Assert.True(VoxSession.ToolAllowed(on, T("recall")));
        Assert.False(VoxSession.ToolAllowed(on, T("select_tab")));
        var off = new VoxSettings { EnableMemory = false };
        Assert.False(VoxSession.ToolAllowed(off, T("remember")));
        Assert.True(VoxSession.ToolAllowed(off, T("select_tab")));
        var delegating = new VoxSettings { InputProvider = AiProvider.Gemini, ControlProvider = AiProvider.Claude };
        Assert.True(VoxSession.ToolAllowed(delegating, T("recall")));
        Assert.False(VoxSession.ToolAllowed(delegating, T("select_tab")));
    }
}

public class BrowserTabTitleTests
{
    [Theory]
    [InlineData("Voxtest Alpha - Memory usage - 19.5 MB", "Voxtest Alpha")]
    [InlineData("YouTube - Audio playing", "YouTube")]
    [InlineData("Inbox - Pinned - Memory usage - 80 MB", "Inbox")]
    [InlineData("Sentinel Content Management", "Sentinel Content Management")]
    [InlineData("Jip - en Janneke - De film", "Jip - en Janneke - De film")]
    public void Tab_titles_lose_what_the_browser_adds(string name, string title) => Assert.Equal(title, UiAutomation.TabTitle(name));
}
