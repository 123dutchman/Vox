using Vox.Core.Claude;
using Xunit;

namespace Vox.Tests;

public class ProjectStepsTests
{
    private static int _id;

    private static ProjectEntry Tool(string name, string? file = null, bool? ok = true) =>
        new() { Id = "t" + Interlocked.Increment(ref _id), Kind = ProjectEntryKind.Tool, Tool = name, FilePath = file, Ok = ok };

    private static ProjectEntry Of(ProjectEntryKind kind, bool aboutStep = false) =>
        new() { Id = "e" + Interlocked.Increment(ref _id), Kind = kind, AboutStep = aboutStep };

    [Fact]
    public void Commands_and_actions_in_one_line()
    {
        Assert.Equal("2 opdrachten en 3 acties uitgevoerd", ProjectSteps.Summary(
            [Tool("Bash"), Tool("PowerShell"), Tool("mcp__vox__screenshot"), Tool("mcp__vox__click_at"), Tool("mcp__vox__type_text"), Of(ProjectEntryKind.Thinking)]));
        Assert.Equal("1 opdracht uitgevoerd", ProjectSteps.Summary([Tool("Bash")]));
        Assert.Equal("1 actie uitgevoerd", ProjectSteps.Summary([Tool("mcp__vox__click_at")]));
    }

    [Fact]
    public void A_file_counts_once_and_a_failed_edit_is_no_change()
    {
        ProjectEntry[] steps = [Tool("Read", @"C:\p\a.cs"), Tool("Read", @"C:\P\A.cs"), Tool("Read", @"C:\p\b.cs"),
            Tool("Edit", @"C:\p\a.cs"), Tool("Edit", @"C:\p\a.cs"), Tool("Write", @"C:\p\c.cs", ok: false), Tool("Grep"), Tool("WebFetch"), Tool("TodoWrite")];
        Assert.Equal("1 bestand gewijzigd, 2 bestanden gelezen, 1 webpagina gelezen, 1 keer gezocht, 1 andere stap", ProjectSteps.Summary(steps));
        Assert.Equal(1, ProjectSteps.Failed(steps));
    }

    [Fact]
    public void Always_says_something()
    {
        Assert.Equal("1 stap", ProjectSteps.Summary([Tool("Edit", "a", ok: false)]));
        Assert.Equal("2 stappen", ProjectSteps.Summary([Tool("Task"), Tool("mcp__crm__zoek")]));
    }

    [Fact]
    public void Only_steps_and_notes_about_them_fold()
    {
        Assert.True(ProjectSteps.IsStep(Tool("Bash")));
        Assert.True(ProjectSteps.IsStep(Of(ProjectEntryKind.Thinking)));
        Assert.True(ProjectSteps.IsStep(Of(ProjectEntryKind.Info, aboutStep: true)));
        foreach (var kind in new[] { ProjectEntryKind.User, ProjectEntryKind.Assistant, ProjectEntryKind.Info, ProjectEntryKind.Error, ProjectEntryKind.Files })
            Assert.False(ProjectSteps.IsStep(Of(kind)));
        Assert.False(ProjectSteps.CanFold([Of(ProjectEntryKind.Thinking)]));
        Assert.True(ProjectSteps.CanFold([Of(ProjectEntryKind.Thinking), Tool("Bash")]));
    }

    [Fact]
    public void A_long_conversation_is_not_split_between_steps()
    {
        ProjectEntry[] entries = [Of(ProjectEntryKind.User), Tool("Bash"), Tool("Bash"), Tool("Bash"), Of(ProjectEntryKind.Assistant), Tool("Bash")];
        Assert.Equal(1, ProjectSteps.SplitBefore(entries, 3));
        Assert.Equal(1, ProjectSteps.SplitBefore(entries, 1));
        Assert.Equal(4, ProjectSteps.SplitBefore(entries, 4));
        Assert.Equal(5, ProjectSteps.SplitBefore(entries, 5));
        Assert.Equal(0, ProjectSteps.SplitBefore(entries, 0));
    }

    [Fact]
    public void A_permission_note_belongs_to_the_step()
    {
        var t = new ProjectTranscript();
        t.Begin(@"C:\proj", null, null);
        t.Note("Opdracht uitvoeren? → toegestaan", aboutStep: true);
        t.Note("Onderbroken.");
        Assert.Equal([true, false], t.Snapshot().Select(ProjectSteps.IsStep));
    }
}
