using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Tools;
using Vox.Shared;
using Xunit;

namespace Vox.Tests;

public sealed class ProjectFlowsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vox-flows-" + Guid.NewGuid().ToString("N"));

    public ProjectFlowsTests()
    {
        Directory.CreateDirectory(_dir);
        ProjectFlows.StoreDirOverride = Path.Combine(_dir, "store");
    }

    public void Dispose()
    {
        ProjectFlows.StoreDirOverride = null;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static ProjectFlow Sample(FlowKind kind = FlowKind.Happy) => new()
    {
        Name = "Klant toevoegen",
        Description = "Nieuwe klant via het formulier",
        Kind = kind,
        Steps =
        [
            new FlowStep { Action = "Open het scherm Klanten", Check = "" },
            new FlowStep { Action = "Vul naam in en klik Opslaan", Check = "De klant staat in de lijst" },
        ],
        Goal = "Er is precies één nieuwe klant",
    };

    [Fact]
    public void Request_lists_steps_checks_goal_and_the_report_format()
    {
        var r = ProjectFlows.Request(Sample(), wholeComputer: true);
        Assert.StartsWith(ProjectFlows.RequestStart, r);
        Assert.Contains("happy flow", r);
        Assert.Contains("1. Doe: Open het scherm Klanten", r);
        Assert.DoesNotContain("1. Doe: Open het scherm Klanten\n   Controleer", r.Replace("\r", ""));
        Assert.Contains("2. Doe: Vul naam in en klik Opslaan\n   Controleer daarna: De klant staat in de lijst", r.Replace("\r", ""));
        Assert.Contains("Einddoel: Er is precies één nieuwe klant", r);
        Assert.Contains("Uitslag: GESLAAGD", r);
        Assert.DoesNotContain("browser", r);
        Assert.Contains("browser", ProjectFlows.Request(Sample(), wholeComputer: false));
        Assert.Contains("netjes afhandelt", ProjectFlows.Request(Sample(FlowKind.Unhappy), wholeComputer: true));
        Assert.False(r.StartsWith('[')); // "[" marks Vox's own messages, which the chat does not show
    }

    [Fact]
    public void Chat_shows_a_flow_request_as_one_line()
    {
        Assert.Equal("▶ Testflow “Klant toevoegen” (happy flow, 2 stappen)", ProjectFlows.ShortForm(ProjectFlows.Request(Sample(), true)));
        Assert.Equal("▶ Testflow “Klant toevoegen” (unhappy flow, 2 stappen)", ProjectFlows.ShortForm(ProjectFlows.Request(Sample(FlowKind.Unhappy), false)));
        Assert.Null(ProjectFlows.ShortForm("Maak de knop blauw"));

        var t = new ProjectTranscript();
        t.Begin(@"C:\proj", null, null);
        t.UserSaid(ProjectFlows.Request(Sample(), true));
        var e = Assert.Single(t.Snapshot());
        Assert.StartsWith("▶ Testflow", e.Text);
        Assert.StartsWith(ProjectFlows.RequestStart, e.Detail);
    }

    [Theory]
    [InlineData("Stap 1 ✓\nStap 2 ✓\nUitslag: GESLAAGD", FlowOutcome.Passed)]
    [InlineData("Stap 2 ✗ geen melding\nUitslag: MISLUKT", FlowOutcome.Failed)]
    [InlineData("Eerst leek het MISLUKT, maar na opnieuw laden...\nUitslag: geslaagd", FlowOutcome.Passed)]
    [InlineData("Ik kon de app niet starten.", FlowOutcome.Unclear)]
    public void Outcome_is_read_from_the_last_verdict(string report, FlowOutcome expected) =>
        Assert.Equal(expected, ProjectFlows.OutcomeOf(report));

    [Fact]
    public void A_flow_needs_a_name_and_a_step()
    {
        Assert.NotNull(ProjectFlows.Problem(new ProjectFlow { Steps = [new FlowStep { Action = "x" }] }));
        Assert.NotNull(ProjectFlows.Problem(new ProjectFlow { Name = "a", Steps = [new FlowStep { Action = "  ", Check = "c" }] }));
        Assert.Null(ProjectFlows.Problem(new ProjectFlow { Name = "a", Steps = [new FlowStep { Action = "x" }] }));

        var cleaned = ProjectFlows.Cleaned(new ProjectFlow { Name = " a ", Steps = [new FlowStep { Action = " x " }, new FlowStep { Action = "", Check = "c" }] });
        Assert.Equal("a", cleaned.Name);
        Assert.Equal("x", Assert.Single(cleaned.Steps).Action);
    }

    [Fact]
    public void Flows_are_kept_per_project_outside_the_project()
    {
        var a = Directory.CreateDirectory(Path.Combine(_dir, "one", "app")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_dir, "two", "app")).FullName;
        var flow = Sample(FlowKind.Unhappy);
        flow.LastOutcome = FlowOutcome.Failed;
        ProjectFlows.Save(a, [flow]);

        var loaded = Assert.Single(ProjectFlows.Load(a + Path.DirectorySeparatorChar));
        Assert.Equal(flow.Id, loaded.Id);
        Assert.Equal(FlowKind.Unhappy, loaded.Kind);
        Assert.Equal(FlowOutcome.Failed, loaded.LastOutcome);
        Assert.Equal("De klant staat in de lijst", loaded.Steps[1].Check);
        Assert.Empty(ProjectFlows.Load(b)); // same folder name, other project
        Assert.NotEqual(ProjectFlows.FileOf(a), ProjectFlows.FileOf(b));
        Assert.Empty(Directory.GetFiles(a)); // nothing written into the project
    }

    [Fact]
    public void Generate_request_asks_one_step_per_action_and_a_json_block()
    {
        var f = new ProjectFlow { Name = "Template", Kind = FlowKind.Happy };
        var r = ProjectFlows.GenerateRequest(f, "maak een template aan,\nkijk of hij in het overzicht staat", wholeComputer: true);
        Assert.StartsWith(ProjectFlows.GenerateStart, r);
        Assert.Contains("Instructie: maak een template aan, kijk of hij in het overzicht staat", r);
        Assert.Contains("precies één stap", r);
        Assert.Contains("```vox-flow", r);
        Assert.DoesNotContain("browser", r);
        Assert.Contains("browser", ProjectFlows.GenerateRequest(f, "x", wholeComputer: false));
        Assert.Contains("(nog zonder naam)", ProjectFlows.GenerateRequest(new ProjectFlow(), "x", true));
        Assert.Equal("▶ Flowstappen uitzoeken voor “Template”: maak een template aan, kijk of hij in het overzicht staat", ProjectFlows.ShortForm(r));
    }

    [Fact]
    public void Generated_steps_are_read_from_the_reply()
    {
        var reply = """
            Ik heb de flow doorlopen.
            ```json
            {"steps":[{"action":"oud","check":""}]}
            ```
            ```vox-flow
            {"steps":[
              {"action":"Klik op 'Templates'","check":""},
              {"action":"Klik op 'Nieuwe template'"},
              {"action":"Typ 'Test 123' in het veld 'Naam' en klik op 'Opslaan'","check":"'Test 123' staat in het overzicht"},
              {"action":"  ","check":"wordt overgeslagen"}
            ],"goal":"De template is weer weg"}
            ```
            """;
        var (steps, goal) = ProjectFlows.ParseGenerated(reply)!.Value;
        Assert.Equal(3, steps.Count);
        Assert.Equal("Klik op 'Nieuwe template'", steps[1].Action);
        Assert.Equal("", steps[1].Check);
        Assert.Equal("'Test 123' staat in het overzicht", steps[2].Check);
        Assert.Equal("De template is weer weg", goal);

        // Without the agreed block: a json block or a bare object still works; nothing usable gives null.
        Assert.Equal("a", ProjectFlows.ParseGenerated("```json\n{\"steps\":[{\"action\":\"a\"}]}\n```")!.Value.Steps[0].Action);
        Assert.Equal("b", ProjectFlows.ParseGenerated("Stappen: {\"steps\":[{\"action\":\"b\"}],\"goal\":\"\"}")!.Value.Steps[0].Action);
        Assert.Null(ProjectFlows.ParseGenerated("Ik kon de app niet starten."));
        Assert.Null(ProjectFlows.ParseGenerated("```vox-flow\n{\"steps\":[]}\n```"));
        Assert.Null(ProjectFlows.ParseGenerated("```vox-flow\n{kapot\n```"));
    }

    // ------------------------------------------------------------------ flows Claude keeps himself (§26)

    private static System.Text.Json.Nodes.JsonObject A(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();

    private const string NewFlow = """{"name":" Klant  verwijderen ","kind":"happy","goal":"De klant is weg","steps":[{"action":"Klik bij Jansen op 'Verwijderen'","check":"Jansen staat niet meer in de lijst"},{"action":" "}]}""";

    [Fact]
    public void Claude_saves_a_flow_and_its_outcome()
    {
        var folder = Path.Combine(_dir, "app");
        ProjectFlows.Save(folder, [Sample()]);
        var changed = new List<string>();
        void OnChanged(string f) => changed.Add(f);
        var notes = new List<string>();
        var tools = new FlowTools(() => folder);
        tools.Note += notes.Add;
        ProjectFlows.Changed += OnChanged;
        try
        {
            Assert.True(tools.SaveFlow(A(NewFlow)).Ok);
            var flow = ProjectFlows.Load(folder).Single(f => f.Name == "Klant verwijderen");
            Assert.Equal("Klik bij Jansen op 'Verwijderen'", Assert.Single(flow.Steps).Action);
            Assert.Contains("“Klant verwijderen” (1 stap)", Assert.Single(notes));

            Assert.True(tools.SetResult(A("""{"name":"klant verwijderen","outcome":"mislukt"}""")).Ok);
            Assert.Equal(FlowOutcome.Failed, ProjectFlows.Load(folder).Single(f => f.Id == flow.Id).LastOutcome);
            Assert.Contains("Klant verwijderen (happy, laatste uitslag: mislukt)", tools.ListFlows().Message);
            Assert.Equal([folder, folder], changed);
        }
        finally { ProjectFlows.Changed -= OnChanged; }
        Assert.Equal(2, ProjectFlows.Load(folder).Count);
    }

    [Fact]
    public void An_existing_flow_is_only_replaced_when_asked()
    {
        var folder = Path.Combine(_dir, "app");
        var mine = Sample();
        mine.Instruction = "voeg een klant toe";
        ProjectFlows.Save(folder, [mine]);
        var tools = new FlowTools(() => folder);
        var again = A(NewFlow);
        again["name"] = "klant toevoegen";
        Assert.False(tools.SaveFlow(again).Ok);
        Assert.Equal(2, ProjectFlows.Load(folder).Single().Steps.Count);

        again["replace"] = true;
        Assert.True(tools.SaveFlow(again).Ok);
        var after = ProjectFlows.Load(folder).Single();
        Assert.Equal((mine.Id, "voeg een klant toe", mine.Description, 1), (after.Id, after.Instruction, after.Description, after.Steps.Count));
    }

    [Fact]
    public void What_is_not_a_flow_is_refused_and_an_unreadable_file_is_kept()
    {
        var folder = Path.Combine(_dir, "app");
        var tools = new FlowTools(() => folder);
        Assert.False(tools.SaveFlow(A("""{"name":"x","kind":"happy","steps":[]}""")).Ok);
        Assert.False(tools.SaveFlow(A("""{"name":"x","kind":"raar","steps":[{"action":"y"}]}""")).Ok);
        Assert.False(tools.SetResult(A("""{"name":"bestaat niet","outcome":"geslaagd"}""")).Ok);
        Assert.False(tools.SetResult(A("""{"name":"x","outcome":"misschien"}""")).Ok);
        Assert.False(new FlowTools(() => null).SaveFlow(A(NewFlow)).Ok);

        var file = ProjectFlows.FileOf(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{kapot");
        Assert.False(tools.SaveFlow(A(NewFlow)).Ok);
        Assert.Equal("{kapot", File.ReadAllText(file));
    }

    [Fact]
    public void Only_claude_in_a_project_with_computer_control_gets_the_flow_functions()
    {
        var r = new ToolRegistry();
        new FlowTools(() => null).Register(r);
        Assert.All(r.All, t => Assert.True(FlowTools.IsFlowTool(t.Name) && !ScreenControl.Operates(t.Name)));
        bool Has(VoxSettings s) => r.All.All(t => VoxSession.ToolAllowed(s, t));
        bool None(VoxSettings s) => !r.All.Any(t => VoxSession.ToolAllowed(s, t));
        VoxSettings In(string folder) => new() { InputProvider = AiProvider.Claude, ControlProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.Subscription, EnableComputerControl = true, ProjectFolder = folder };
        Assert.True(Has(In(_dir)));
        Assert.True(None(In("")));
        var off = In(_dir);
        off.EnableComputerControl = false;
        Assert.True(None(off));

        // The nested steps reach the CLI as an ordinary JSON schema.
        var save = Vox.Core.ChatGpt.CodexAppServer.DynamicTools(r.Declarations(null)).Single(t => (string?)t!["name"] == FlowTools.Save)!;
        Assert.Equal("string", (string?)save["inputSchema"]!["properties"]!["steps"]!["items"]!["properties"]!["action"]!["type"]);
    }

    [Fact]
    public void Claude_offers_a_flow_for_something_a_user_does()
    {
        var guide = ClaudeProject.Guide(@"C:\proj");
        Assert.Contains("Ja, maak en test de flow", guide);
        Assert.Contains(FlowTools.Save, guide);
        Assert.Contains("Veranderde alleen het uiterlijk", guide);
        Assert.DoesNotContain(FlowTools.Save + ":", ClaudeProject.Guide(@"C:\proj", screen: false));
        // The question itself is one the chat window can read.
        var line = guide.Split('\n').Single(l => l.Contains("maak en test de flow", StringComparison.Ordinal)).Trim();
        Assert.Equal(3, NextStep.Split("```vox-next\n" + line + "\n```").Next!.Choices.Count);
    }
}

public class GlideTests
{
    [Theory]
    [InlineData(20, 120)]
    [InlineData(500, 170)]
    [InlineData(3000, 300)]
    public void Glide_is_short_and_grows_with_distance(double distance, int ms)
    {
        var (duration, steps) = Vox.Automation.MouseInput.GlidePlan(distance);
        Assert.Equal(ms, duration);
        Assert.InRange(steps, 6, 20);
    }
}

public class FlowNameTests
{
    [Fact]
    public void A_flow_without_a_name_gets_one_from_its_instruction()
    {
        Assert.Equal("Maak een template aan", ProjectFlows.NameFrom("  maak een template aan "));
        var name = ProjectFlows.NameFrom("maak een blanco template aan, bekijk of hij in het overzicht staat, verwijder de template en kijk of hij weg is");
        Assert.True(name.Length <= 51, name);
        Assert.EndsWith("…", name);
        Assert.StartsWith("Maak een blanco template aan", name);
        Assert.Equal("Nieuwe flow", ProjectFlows.NameFrom(" "));
    }
}
