using System.Text;
using System.Text.Json.Nodes;
using Vox.Core.Claude;

namespace Vox.Tests;

public class NextStepTests
{
    private const string Block = "```vox-next\n{\"recap\":\"De knop is blauw.\",\"question\":\"Zal ik committen?\",\"choices\":[\"Ja, commit\",\"Nu niet\"]}\n```";

    [Fact]
    public void The_block_leaves_the_text_and_becomes_a_question()
    {
        var (text, next) = NextStep.Split("De knop is nu blauw.\n\n" + Block);
        Assert.Equal("De knop is nu blauw.", text);
        Assert.Equal("Zal ik committen?", next!.Question);
        Assert.Equal(["Ja, commit", "Nu niet"], next.Choices);
        Assert.Equal("De knop is blauw.", next.Recap);
    }

    [Theory]
    [InlineData("Gewoon antwoord.")]
    [InlineData("```csharp\nvar x = 1;\n```")]
    public void Other_answers_stay_as_they_are(string text)
    {
        var (rest, next) = NextStep.Split(text);
        Assert.Equal(text, rest);
        Assert.Null(next);
    }

    [Fact]
    public void A_broken_or_cut_off_block_is_never_shown()
    {
        Assert.Equal(("Klaar.", null), NextStep.Split("Klaar.\n```vox-next\n{\"question\":\"Zal i"));
        Assert.Equal(("Klaar.", null), NextStep.Split("Klaar.\n```vox-next\n{kapot}\n```"));
        Assert.Equal("Klaar.\n\nEn nog iets.", NextStep.Split("Klaar.\n" + Block + "\n\nEn nog iets.").Text);
    }

    [Fact]
    public void The_question_box_of_the_app_is_read_too()
    {
        var next = NextStep.FromWrapUp(JsonNode.Parse("""{"recap":"r","ask":"Wat nu?","actions":[{"action":"commit"},{"label":"Nu niet"},{"action":"archive"}]}""")!.AsObject());
        Assert.Equal(["Maak een commit", "Nu niet"], next!.Choices);
        Assert.Null(NextStep.FromWrapUp(JsonNode.Parse("""{"recap":"alleen dit"}""")!.AsObject()));
        Assert.Equal(["Ja"], NextStep.FromWrapUp(JsonNode.Parse("""{"ask":"x?","actions":"[{\"label\":\"Ja\"}]"}""")!.AsObject())!.Choices);
    }
}

public class MarkdownTests
{
    private static string Show(IReadOnlyList<MdInline> parts) => string.Join("|", parts.Select(p => p.Kind + ":" + p.Text + (p.Url is null ? "" : ">" + p.Url)));

    [Theory]
    [InlineData("a **b** c", "Text:a |Bold:b|Text: c")]
    [InlineData("*schuin* en _ook_", "Italic:schuin|Text: en |Italic:ook")]
    [InlineData("`a_b*c*`", "Code:a_b*c*")]
    [InlineData("snake_case_naam en 2 * 3 * 4", "Text:snake_case_naam en 2 * 3 * 4")]
    [InlineData("**vet met `code` erin**", "Bold:vet met |Code:code|Bold: erin")]
    [InlineData("zie [App.cs:42](src/App.cs:42).", "Text:zie |Link:App.cs:42>src/App.cs:42|Text:.")]
    [InlineData("ga naar https://a.nl/x?y=1.", "Text:ga naar |Link:https://a.nl/x?y=1>https://a.nl/x?y=1|Text:.")]
    [InlineData("**/*.cs en **/*.xaml", "Text:**/*.cs en **/*.xaml")]
    [InlineData("\\*geen\\*", "Text:*geen*")]
    [InlineData("~~weg~~", "Strike:weg")]
    public void Inline_markup(string text, string expected) => Assert.Equal(expected, Show(Markdown.Inlines(text)));

    [Fact]
    public void Blocks()
    {
        var b = Markdown.Parse("## Kop\nTekst\nverder\n\n- een\n  vervolg\n  - binnen\n1. eerst\n\n```cs\nvar a = \"**\";\n\nb();\n```\n> citaat\n\n---\n| A | B |\n|---|:-:|\n| 1 | `x|y` |\n");
        Assert.Equal(2, Assert.IsType<MdHeading>(b[0]).Level);
        Assert.Equal("Text:Tekst\nverder", Show(Assert.IsType<MdParagraph>(b[1]).Inlines));
        Assert.Equal("Text:een vervolg", Show(Assert.IsType<MdItem>(b[2]).Inlines));
        Assert.Equal(1, Assert.IsType<MdItem>(b[3]).Indent);
        Assert.Equal("1.", Assert.IsType<MdItem>(b[4]).Marker);
        Assert.Equal("var a = \"**\";\n\nb();", Assert.IsType<MdCode>(b[5]).Text);
        Assert.IsType<MdQuote>(b[6]);
        Assert.IsType<MdRule>(b[7]);
        var t = Assert.IsType<MdTable>(b[8]);
        Assert.Equal(2, t.Rows.Count);
        Assert.Equal("Code:x|y", Show(t.Rows[1][1]));
        Assert.Equal(9, b.Count);
    }

    [Fact]
    public void Unclosed_code_and_strange_text_never_fail()
    {
        Assert.IsType<MdCode>(Markdown.Parse("```\nabc")[0]);
        foreach (var t in new[] { "", "   ", "|", "**", "[a](", "```", "> ", "- ", "#", new string('*', 5000), string.Concat(Enumerable.Repeat("[a](b ", 2000)), string.Concat(Enumerable.Repeat("**a *b ", 2000)) })
            Markdown.Parse(t);
    }

    [Fact]
    public void Plain_and_spoken_text()
    {
        const string text = "## Klaar\nDe **knop** is blauw, zie [App.cs](src/App.cs).\n\n- een\n- twee\n\n```\ncode\n```";
        Assert.Equal("Klaar\nDe knop is blauw, zie App.cs.\n\n• een\n• twee\n\ncode", Markdown.Plain(text));
        var spoken = Markdown.Spoken(text, "Zal ik committen?");
        Assert.DoesNotContain("code\n", spoken);
        Assert.EndsWith("Zal ik committen?", spoken);
        var longText = Markdown.Spoken(string.Concat(Enumerable.Repeat("Dit is een zin van een gewone lengte. ", 60)), "En nu?");
        Assert.True(longText.Length < 600);
        Assert.Contains("De rest staat in het projectvenster.\nEn nu?", longText);
    }
}

public class TurnFilesTests
{
    private static JsonObject J(string s) => JsonNode.Parse(s)!.AsObject();
    private static string Q(string s) => JsonValue.Create(s)!.ToJsonString();

    private static void Edit(ProjectTranscript t, string id, string path, string old, string @new, string hunks, string? original = null)
    {
        t.Apply(J($$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{id}}}","name":"Edit","input":{"file_path":{{{Q(path)}}},"old_string":{{{Q(old)}}},"new_string":{{{Q(@new)}}}}}]}}"""));
        t.Apply(J($$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":"ok"}]},"tool_use_result":{"filePath":{{{Q(path)}}},"oldString":{{{Q(old)}}},"newString":{{{Q(@new)}}},"originalFile":{{{(original is null ? "null" : Q(original))}}},"structuredPatch":{{{hunks}}}}}"""));
    }

    private static void Create(ProjectTranscript t, string id, string path, string content)
    {
        t.Apply(J($$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"{{{id}}}","name":"Write","input":{"file_path":{{{Q(path)}}},"content":{{{Q(content)}}}}}]}}"""));
        t.Apply(J($$$"""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"{{{id}}}","content":"ok"}]},"tool_use_result":{"type":"create","filePath":{{{Q(path)}}},"content":{{{Q(content)}}},"originalFile":null,"structuredPatch":[]}}"""));
    }

    private static void Result(ProjectTranscript t) => t.Apply(J("""{"type":"result","subtype":"success","is_error":false}"""));

    private static string TempDir() => Directory.CreateTempSubdirectory("vox-undo").FullName;

    [Fact]
    public void A_turn_ends_with_a_card_and_the_question()
    {
        var t = new ProjectTranscript();
        t.Begin(@"C:\p", null, null);
        t.UserSaid("Maak hem blauw");
        Edit(t, "a", @"C:\p\a.cs", "x", "y", """[{"oldStart":1,"oldLines":1,"newStart":1,"newLines":1,"lines":["-x","+y"]}]""");
        Create(t, "b", @"C:\p\b.cs", "1\n2\n3\n");
        t.Apply(J("""{"type":"assistant","message":{"content":[{"type":"text","text":"Klaar.\n```vox-next\n{\"question\":\"Committen?\",\"choices\":[\"Ja\"]}\n```"}]}}"""));
        Assert.Null(t.Next); // still busy
        Result(t);
        var card = t.Snapshot()[^1];
        Assert.Equal(ProjectEntryKind.Files, card.Kind);
        Assert.Equal([(1, 1, false), (3, 0, true)], card.Files!.Select(f => (f.Added, f.Removed, f.Created)));
        Assert.Equal("Klaar.", t.Snapshot().Last(e => e.Kind == ProjectEntryKind.Assistant).Text);
        Assert.Equal("Committen?", t.Next!.Question);

        t.UserSaid("Ja");
        Assert.Null(t.Next);
        Assert.Equal(["Claude vroeg: Committen?", "Ja"], t.Snapshot().TakeLast(2).Select(e => e.Text));
        Result(t);
        Assert.Single(t.Snapshot(), e => e.Kind == ProjectEntryKind.Files); // nothing changed in this turn: no card
        Assert.Null(t.Next);
    }

    [Fact]
    public void Closing_the_question_and_stopping_a_turn()
    {
        var t = new ProjectTranscript();
        t.Begin(@"C:\p", null, null);
        t.UserSaid("x");
        Create(t, "b", @"C:\p\b.cs", "1");
        t.Apply(J("""{"type":"assistant","message":{"content":[{"type":"text","text":"```vox-next\n{\"question\":\"Verder?\"}\n```"}]}}"""));
        t.SetBusy(false); // the CLI stopped without a result
        Assert.Equal(ProjectEntryKind.Files, t.Snapshot()[^1].Kind);
        Assert.NotNull(t.Next);
        t.HideNext();
        Assert.Null(t.Next);
    }

    [Fact]
    public void A_saved_conversation_gets_the_same_cards()
    {
        var file = Path.Combine(TempDir(), "c.jsonl");
        File.WriteAllLines(file,
        [
            """{"type":"user","message":{"content":"Eerste"}}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"w","name":"Write","input":{"file_path":"C:\\p\\n.txt","content":"a"}}]}}""",
            """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"w","content":"ok"}]},"toolUseResult":{"type":"create","content":"a","structuredPatch":[]}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Gedaan."}]}}""",
            """{"type":"user","message":{"content":"Tweede"}}""",
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"p","name":"mcp__ccd_turn__update_plan","input":{}},{"type":"tool_use","id":"q","name":"mcp__ccd_turn__wrap_up","input":{"recap":"r","ask":"Doorgaan?","actions":[{"label":"Ja"}]}}]}}""",
        ]);
        var t = new ProjectTranscript();
        t.Begin(@"C:\p", "id", file);
        Assert.Equal([ProjectEntryKind.User, ProjectEntryKind.Tool, ProjectEntryKind.Assistant, ProjectEntryKind.Files, ProjectEntryKind.User], t.Snapshot().Select(e => e.Kind));
        Assert.Equal("Doorgaan?", t.Next!.Question);
    }

    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", true)]
    public void Undo_puts_the_exact_bytes_back(string nl, bool bom)
    {
        var dir = TempDir();
        string a = Path.Combine(dir, "a.txt"), b = Path.Combine(dir, "nieuw.txt");
        byte[] before = [.. bom ? Encoding.UTF8.GetPreamble() : [], .. Encoding.UTF8.GetBytes(string.Join(nl, "één", "twee", "drie", "vier", "vijf"))];
        var after = string.Join(nl, "één", "TWEE", "extra", "drie", "VIER", "vijf");
        File.WriteAllBytes(a, [.. bom ? Encoding.UTF8.GetPreamble() : [], .. Encoding.UTF8.GetBytes(after)]);
        File.WriteAllText(b, "x\ny\n");

        var t = new ProjectTranscript();
        t.Begin(dir, null, null);
        t.UserSaid("x");
        Edit(t, "1", a, "twee", "TWEE\nextra", """[{"newStart":1,"lines":[" één","-twee","+TWEE","+extra"," drie"]}]""");
        Edit(t, "2", a, "vier", "VIER", """[{"newStart":4,"lines":[" drie","-vier","+VIER"," vijf"]}]""", string.Join("\n", "één", "TWEE", "extra", "drie", "vier", "vijf"));
        Create(t, "3", b, "x\ny\n");
        Result(t);
        var card = t.Snapshot()[^1];
        var results = t.UndoFiles(card, File.Delete);
        Assert.All(results, r => Assert.Null(r.Problem));
        Assert.Equal(before, File.ReadAllBytes(a));
        Assert.False(File.Exists(b));
        Assert.Empty(Directory.GetFiles(dir, "*.vox-undo"));
        Assert.Empty(t.ChangedFiles());
        Assert.Equal(2, card.Undone.Count);
        Assert.Contains("nieuw.txt", t.TakeUndoNote());
        Assert.Null(t.TakeUndoNote());
        Assert.Empty(t.UndoFiles(card, File.Delete)); // nothing left to undo
    }

    [Theory] // Claude Code 2.1.352 shows a tab in its patch as two spaces
    [InlineData("\n", true, "\tint x = 10;")]
    [InlineData("\r\n", false, "\tint x = 10;")]
    [InlineData("\n", false, "    int x = 10;")] // changed since: stays
    public void Undo_in_a_file_with_tabs(string nl, bool withOriginal, string now)
    {
        const string before = "class A\n{\n\tint x = 1;\n\tint y = 2;\n}\n";
        var file = Path.Combine(TempDir(), "a.cs");
        var after = before.Replace("\tint x = 1;", now).Replace("\n", nl);
        File.WriteAllText(file, after);
        var t = new ProjectTranscript();
        t.Begin(Path.GetDirectoryName(file)!, null, null);
        t.UserSaid("x");
        Edit(t, "1", file, "int x = 1;", "int x = 10;", """[{"newStart":1,"lines":[" class A"," {","-  int x = 1;","+  int x = 10;","   int y = 2;"," }"]}]""", withOriginal ? before : null);
        Result(t);
        var result = Assert.Single(t.UndoFiles(t.Snapshot()[^1], File.Delete));
        bool same = now.StartsWith('\t');
        Assert.Equal(same, result.Problem is null);
        Assert.Equal(same ? before.Replace("\n", nl) : after, File.ReadAllText(file));
    }

    [Theory] // the last line without a line end, before and/or after
    [InlineData("a\nb", "a\nB", """[" a","-b","\\ No newline at end of file","+B","\\ No newline at end of file"]""")]
    [InlineData("a\nb\n", "a\nB", """[" a","-b","+B","\\ No newline at end of file"]""")]
    [InlineData("a\nb", "a\nB\n", """[" a","-b","\\ No newline at end of file","+B"]""")]
    [InlineData("a\nb", "A\nb", """["-a","+A"," b","\\ No newline at end of file"]""")]
    [InlineData("a\nb", "a\nb\nc", """[" a","-b","\\ No newline at end of file","+b","+c","\\ No newline at end of file"]""")]
    public void Undo_at_the_end_of_a_file(string before, string after, string lines)
    {
        var patch = JsonNode.Parse(lines)!.AsArray().Select(l => (string)l!).ToList();
        Assert.Equal((before, null), FileUndo.Reverse(after, new FileChange([(1, patch)], false, null, before, null)));
        string W(string s) => s.Replace("\n", "\r\n");
        Assert.Equal((W(before), null), FileUndo.Reverse(W(after), new FileChange([(1, patch)], false, null, null, "")));
    }

    [Fact]
    public void Undo_of_a_file_that_was_written_anew()
    {
        var file = Path.Combine(TempDir(), "a.txt");
        File.WriteAllText(file, "nieuw\r\n");
        var t = new ProjectTranscript();
        t.Begin(Path.GetDirectoryName(file)!, null, null);
        t.UserSaid("x");
        t.Apply(J($$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"w","name":"Write","input":{"file_path":{{{Q(file)}}},"content":"nieuw\n"}}]}}"""));
        t.Apply(J("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"w","content":"ok"}]},"tool_use_result":{"type":"update","content":"nieuw\n","originalFile":"\toud\nwas\n","structuredPatch":[{"newStart":1,"lines":["-  oud","-was","+nieuw"]}]}}"""));
        Result(t);
        Assert.Null(Assert.Single(t.UndoFiles(t.Snapshot()[^1], File.Delete)).Problem);
        Assert.Equal("\toud\r\nwas\r\n", File.ReadAllText(file));
    }

    [Fact]
    public void Undo_leaves_files_that_changed_since()
    {
        var dir = TempDir();
        string a = Path.Combine(dir, "a.txt"), b = Path.Combine(dir, "b.txt"), c = Path.Combine(dir, "c.txt"), gone = Path.Combine(dir, "weg.txt");
        File.WriteAllText(a, "iets anders\n");
        File.WriteAllText(b, "x\nen meer\n");
        File.WriteAllText(c, "nieuw\n");
        var t = new ProjectTranscript();
        t.Begin(dir, null, null);
        t.UserSaid("x");
        Edit(t, "1", a, "een", "twee", """[{"newStart":1,"lines":["-een","+twee"]}]""");
        Create(t, "2", b, "x\n");
        Edit(t, "3", c, "\toud", "nieuw", """[{"newStart":1,"lines":["-    oud","+nieuw"]}]"""); // a patch that shows a tab as spaces
        Create(t, "4", gone, "x");
        Result(t);
        var results = t.UndoFiles(t.Snapshot()[^1], File.Delete);
        Assert.All(results, r => Assert.NotNull(r.Problem));
        Assert.Equal("iets anders\n", File.ReadAllText(a));
        Assert.Equal("x\nen meer\n", File.ReadAllText(b));
        Assert.Equal("nieuw\n", File.ReadAllText(c));
        Assert.Null(t.TakeUndoNote());
    }
}
