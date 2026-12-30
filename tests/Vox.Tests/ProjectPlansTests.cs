using System.Text.Json.Nodes;
using Vox.Core;
using Vox.Core.Claude;
using Vox.Core.Tools;
using Vox.Shared;
using Xunit;

namespace Vox.Tests;

/// <summary>The plan of a project: Claude's functions, the user's changes, and how Claude hears of those.</summary>
public sealed class ProjectPlansTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vox-plan-" + Guid.NewGuid().ToString("N"));
    private readonly string _folder;
    private string? _chat = "c1";
    private PlanPlace Here => new(_folder, _chat);
    private readonly PlanSync _sync;
    private readonly PlanTools _tools;

    public ProjectPlansTests()
    {
        _folder = Path.Combine(_dir, "project");
        Directory.CreateDirectory(_folder);
        ProjectPlans.StoreDirOverride = Path.Combine(_dir, "store");
        _sync = new(() => Here);
        _tools = new(() => Here, _sync);
    }

    public void Dispose()
    {
        ProjectPlans.StoreDirOverride = null;
        Directory.Delete(_dir, true);
    }

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
    private ProjectPlan Plan => ProjectPlans.Load(Here).Active!;
    private ToolResult Make(string extra = "") => _tools.MakePlan(J("""{"title":"Export","goal":"Klanten als CSV","steps":[{"title":"Knop"},{"title":"Bestand maken","detail":"UTF-8"},{"title":"Testen"}]""" + extra + "}"));
    private ToolResult Set(string step, string status, string note = "") => _tools.SetStep(new JsonObject { ["step"] = step, ["status"] = status, ["note"] = note });
    private void User(Action<ProjectPlan> change) => Assert.Null(ProjectPlans.Change(Here, true, b => { change(b.Active!); return true; }));

    [Fact]
    public void Makes_a_plan_and_ticks_it_off()
    {
        var notes = new List<string>();
        _tools.Note += notes.Add;
        var made = Make();
        Assert.True(made.Ok);
        Assert.Contains("s1 [open] Knop", made.Message);
        Assert.Contains("3 stappen", Assert.Single(notes));

        Assert.Contains("UTF-8", Set("s2", "bezig").Message);
        Set("s1", "bezig"); // one at a time
        Assert.Equal([PlanStatus.Doing, PlanStatus.Todo, PlanStatus.Todo], Plan.Steps.Select(s => s.Status));
        Assert.Contains("Volgende open stap: s2", Set("s1", "klaar", "knop staat er").Message);
        Assert.Equal("knop staat er", Plan.Steps[0].Note);
        Set("s2", "klaar");
        Assert.False(Set("s3", "overgeslagen").Ok); // a reason is needed
        Assert.Contains("Alle stappen", Set("s3", "overgeslagen", "geen tests in dit project").Message);
        Assert.True(Plan.IsFinished);
        Assert.Equal((2, 2), (Plan.DoneCount, Plan.TotalCount));
    }

    [Fact]
    public void Claude_cannot_do_or_bring_back_a_cancelled_step()
    {
        Make();
        User(p => p.Step("s2")!.Status = PlanStatus.Cancelled);
        foreach (var status in new[] { "bezig", "klaar", "open" }) Assert.False(Set("s2", status).Ok);
        Assert.False(_tools.ChangePlan(J("""{"edit":[{"step":"s2","title":"Toch"}]}""")).Ok);
        Assert.Equal(PlanStatus.Cancelled, Plan.Step("s2")!.Status);
        Assert.Equal("Bestand maken", Plan.Step("s2")!.Title);
        User(p => p.Steps.RemoveAt(1));
        Assert.Contains("Er is geen stap", Set("s2", "bezig").Message);
    }

    [Fact]
    public void The_answer_to_a_step_says_what_the_user_changed()
    {
        Make();
        User(p => { p.Step("s2")!.Status = PlanStatus.Cancelled; p.Step("s3")!.Title = "Handmatig testen"; p.Add("Uitleg schrijven"); });
        var message = Set("s1", "klaar").Message;
        Assert.Contains("stap “Bestand maken” geannuleerd", message);
        Assert.Contains("stap “Testen” is nu “Handmatig testen”", message);
        Assert.Contains("stap “Uitleg schrijven” toegevoegd", message);
        Assert.DoesNotContain("aangepast", Set("s3", "bezig").Message); // told once
        // A step Claude asked for that the user just cancelled: refused, with the news.
        User(p => p.Step("s4")!.Status = PlanStatus.Cancelled);
        var refused = Set("s4", "bezig");
        Assert.False(refused.Ok);
        Assert.Contains("geannuleerd", refused.Message);
    }

    [Fact]
    public void Changes_go_with_the_next_request_or_at_once()
    {
        Assert.Null(_sync.ForRequest(fresh: true));
        Make();
        Assert.Null(_sync.ForRequest(false));
        Assert.Null(_sync.WhileBusy()); // Claude's own steps are no news
        Set("s1", "klaar");
        Assert.Null(_sync.WhileBusy());

        User(p => p.Step("s2")!.Status = PlanStatus.Cancelled);
        User(p => p.Step("s2")!.Status = PlanStatus.Todo);
        Assert.Null(_sync.WhileBusy()); // back as it was
        User(p => p.Step("s2")!.Status = PlanStatus.Cancelled);
        var busy = _sync.WhileBusy()!;
        Assert.StartsWith("stap “Bestand maken” geannuleerd.", busy);
        Assert.Equal("Je hebt het plan aangepast: stap “Bestand maken” geannuleerd.", VoxMessages.Line(VoxMessages.PlanPrefix + busy));
        Assert.True(VoxMessages.IsOurs(VoxMessages.PlanPrefix + busy));
        Assert.Null(_sync.ForRequest(false));

        User(p => p.Steps.Reverse());
        Assert.Contains("de volgorde is veranderd", _sync.ForRequest(false));
        Assert.Contains("loopt dit plan", _sync.ForRequest(fresh: true)); // a new conversation gets the whole plan
        ProjectPlans.Change(Here, true, b => { b.Plans.Clear(); b.ActiveId = null; return true; });
        Assert.Contains("weggehaald", _sync.ForRequest(false));
        Assert.Null(_sync.ForRequest(false));
    }

    [Fact]
    public void A_finished_plan_is_not_brought_up_again()
    {
        Make();
        foreach (var s in new[] { "s1", "s2", "s3" }) Set(s, "klaar");
        Assert.Null(_sync.ForRequest(fresh: true));
        Assert.True(Make().Ok); // and a new one may follow
        Assert.Equal(2, ProjectPlans.Load(Here).Plans.Count);
    }

    [Fact]
    public void An_unfinished_plan_is_only_replaced_on_purpose()
    {
        Make();
        var first = Plan.Id;
        var refused = Make();
        Assert.False(refused.Ok);
        Assert.Contains("replace", refused.Message);
        Assert.Equal(first, Plan.Id);
        Assert.True(Make(""","replace":true""").Ok);
        Assert.NotEqual(first, Plan.Id);
        Assert.Contains(ProjectPlans.Load(Here).Plans, p => p.Id == first);
    }

    [Fact]
    public void Adds_steps_in_the_order_given()
    {
        Make();
        Assert.True(_tools.ChangePlan(J("""{"add":[{"title":"A","after":"s1"},{"title":"B","after":"s1"},{"title":"C"}],"edit":[{"step":"s3","detail":"ook met lege lijst"}]}""")).Ok);
        Assert.Equal(["Knop", "A", "B", "Bestand maken", "Testen", "C"], Plan.Steps.Select(s => s.Title));
        Assert.Equal("ook met lege lijst", Plan.Step("s3")!.Detail);
        Assert.False(_tools.ChangePlan(J("""{"add":[{"title":"D"},{"title":"E","after":"s99"}]}""")).Ok);
        Assert.Equal(6, Plan.Steps.Count); // all or nothing
        Assert.Equal(6, Plan.Steps.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public void An_unreadable_file_is_never_overwritten()
    {
        Make();
        var file = ProjectPlans.FileOf(_folder);
        File.WriteAllText(file, "{ kapot");
        Assert.NotNull(ProjectPlans.Change(Here, true, b => { b.Start(new ProjectPlan()); return true; }));
        Assert.False(Make().Ok);
        Assert.Equal("{ kapot", File.ReadAllText(file));
    }

    [Fact]
    public void Both_can_change_the_plan_at_the_same_time()
    {
        Make();
        Parallel.For(0, 40, i =>
        {
            if (i % 2 == 0) User(p => p.Add("van mij"));
            else Assert.True(_tools.ChangePlan(J("""{"edit":[{"step":"s1","detail":"x"}]}""")).Ok);
        });
        Assert.Equal(23, Plan.Steps.Count);
    }

    [Fact]
    public void Works_in_a_project_without_computer_control()
    {
        var r = new ToolRegistry();
        _tools.Register(r);
        var project = new VoxSettings { InputProvider = AiProvider.Claude, ClaudeAccess = ClaudeAccess.Subscription, ProjectFolder = _folder, ProjectChatVisible = true, EnableComputerControl = false };
        Assert.True(project.ProjectModeActive);
        foreach (var name in new[] { PlanTools.Make, PlanTools.Step, PlanTools.Edit, PlanTools.Show })
        {
            var tool = r.All.First(t => t.Name == name);
            Assert.True(VoxSession.ToolAllowed(project, tool));
            Assert.False(VoxSession.ToolAllowed(new VoxSettings { EnableComputerControl = true }, tool));
            Assert.False(ScreenControl.Operates(name)); // the mouse stays the user's
            Assert.False(ScreenFreshness.Invalidates(name, []));
        }
    }

    [Fact]
    public void Each_conversation_has_its_own_plan()
    {
        Make();
        var first = Plan.Id;
        _chat = "c2";
        Assert.Null(ProjectPlans.Load(Here).Active);
        Assert.Contains("nog geen plan", _tools.ShowPlan().Message);
        Assert.False(Set("s1", "klaar").Ok);
        Assert.Null(_sync.ForRequest(fresh: true));
        Assert.True(Make().Ok); // the unfinished plan of the other one is not in the way
        Set("s1", "klaar");
        _chat = "c1";
        Assert.Equal(first, Plan.Id);
        Assert.Equal(0, Plan.DoneCount);
        Assert.Contains("loopt dit plan", _sync.ForRequest(fresh: true));
    }

    [Fact]
    public void A_plan_moves_along_when_a_new_conversation_starts()
    {
        _chat = null;
        Make();
        var id = Plan.Id;
        ProjectPlans.Rename(_folder, null, "c9");
        Assert.Null(ProjectPlans.Load(Here).Active);
        _chat = "c9";
        Assert.Equal(id, Plan.Id);
        ProjectPlans.Rename(_folder, "c9", "c10"); // a copy got its own id
        _chat = "c10";
        Assert.Equal(id, Plan.Id);
        ProjectPlans.Rename(_folder, null, "c10"); // nothing there: nothing lost
        Assert.Equal(id, Plan.Id);
    }

    [Fact]
    public void A_new_conversation_never_shows_the_plan_of_one_that_was_left()
    {
        _chat = null;
        Make();
        var id = Plan.Id;
        ProjectPlans.LeaveNew(_folder);
        Assert.Null(ProjectPlans.Load(Here).Active);
        Assert.Equal(id, Assert.Single(ProjectPlans.Loose(_folder)).Id);
        _chat = "c3";
        Assert.Null(ProjectPlans.Adopt(Here, id));
        Assert.Equal(id, Plan.Id);
        Assert.Empty(ProjectPlans.Loose(_folder));
    }

    [Fact]
    public void Plans_of_the_first_version_are_kept_without_a_conversation()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProjectPlans.FileOf(_folder))!);
        File.WriteAllText(ProjectPlans.FileOf(_folder), """{"ActiveId":"a","Plans":[{"Id":"a","Title":"Oud","Steps":[{"Id":"s1","Title":"Een","Status":"Done"}],"LastNumber":1}]}""");
        Assert.Null(ProjectPlans.Load(Here).Active);
        Make(); // rewrites the file
        var old = Assert.Single(ProjectPlans.Loose(_folder));
        Assert.Equal(("Oud", PlanStatus.Done), (old.Title, old.Steps[0].Status));
        Assert.Equal("Export", Plan.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Going_back_takes_the_plan_of_then_along(bool undone)
    {
        var start = DateTime.UtcNow;
        Thread.Sleep(20);
        Make();
        Set("s1", "klaar", "eerste");
        Thread.Sleep(20);
        var request = DateTime.UtcNow;
        Thread.Sleep(20);
        Set("s2", "klaar", "tweede");
        Set("s3", "bezig");
        ProjectPlans.Rewind(_folder, "c1", "c2", request, undone);
        Assert.Equal(PlanStatus.Doing, Plan.Steps[2].Status); // the old conversation stays as it was
        var old = Plan.Id;
        _chat = "c2";
        Assert.NotEqual(old, Plan.Id);
        Assert.Equal([PlanStatus.Done, undone ? PlanStatus.Todo : PlanStatus.Done, PlanStatus.Todo], Plan.Steps.Select(s => s.Status));
        ProjectPlans.Rewind(_folder, "c1", "c4", start, undone); // before the plan was made
        _chat = "c4";
        Assert.Null(ProjectPlans.Load(Here).Active);
    }
}
