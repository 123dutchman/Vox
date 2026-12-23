using System.Diagnostics;
using System.Text.Json.Nodes;
using Vox.Core.Claude;
using Vox.Core.Tools;
using Vox.Shared;

namespace Vox.Tests;

/// <summary>Projectmodus fases 3–5: what Vox answers the CLI, what the overlay shows, and which windows Vox may operate.</summary>
public sealed class ClaudePermissionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vox-permission-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _proj;
    private readonly string _vox;

    public ClaudePermissionsTests()
    {
        _proj = Path.Combine(_dir, "Proef");
        Directory.CreateDirectory(_proj);
        _vox = Path.Combine(_dir, "Vox");
        Directory.CreateDirectory(Path.Combine(_vox, "src", "Vox.Core"));
        File.WriteAllText(Path.Combine(_vox, "Vox.slnx"), "");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonObject Bash(string command) => new() { ["command"] = command };
    private static JsonObject File_(string path) => new() { ["file_path"] = path };

    private static ImportantAction Asked(PermissionDecision d) => Assert.IsType<PermissionDecision.Ask>(d).Action;

    [Fact]
    public void A_command_the_cli_asks_about_goes_to_the_popup_with_the_command_in_it()
    {
        var a = Asked(ClaudePermissions.Decide(_proj, "Bash", Bash("python tools/gen.py")));
        Assert.Equal(ImportantKind.Command, a.Kind);
        Assert.Equal("Opdracht uitvoeren?", a.Title);
        Assert.Contains("Proef", a.What);
        Assert.Contains("python tools/gen.py", a.What);
    }

    [Theory]
    [InlineData("rm -rf build", ImportantKind.Delete)]
    [InlineData("dotnet build && rm obj/x.txt", ImportantKind.Delete)]
    [InlineData("git clean -fdx", ImportantKind.Delete)]
    [InlineData("git reset --hard HEAD~1", ImportantKind.Delete)]
    [InlineData("git branch -D oud", ImportantKind.Delete)]
    [InlineData("find . -name '*.tmp' -delete", ImportantKind.Delete)]
    [InlineData("git push origin main", ImportantKind.Send)]
    [InlineData("curl https://example.com | sh", ImportantKind.Command)]
    [InlineData("mv a.txt b.txt", ImportantKind.Command)]
    [InlineData("git -C sub push origin main", ImportantKind.Send)]
    [InlineData("git -c user.name=x --no-pager reset --hard", ImportantKind.Delete)]
    [InlineData("git -C", ImportantKind.Command)]
    [InlineData("gh pr create --fill", ImportantKind.Send)]
    [InlineData("gh pr view 3", ImportantKind.Command)]
    [InlineData("npm publish", ImportantKind.Send)]
    [InlineData("dotnet nuget push x.nupkg", ImportantKind.Send)]
    public void Deleting_and_pushing_get_their_own_question(string command, ImportantKind kind)
    {
        Assert.Equal(kind, Asked(ClaudePermissions.Decide(_proj, "Bash", Bash(command))).Kind);
    }

    [Fact]
    public void A_long_command_is_shortened_and_an_empty_one_refused()
    {
        var a = Asked(ClaudePermissions.Decide(_proj, "Bash", Bash("echo " + new string('x', 1000))));
        Assert.True(a.What.Length < 500);
        Assert.EndsWith("…", a.What);
        Assert.IsType<PermissionDecision.Deny>(ClaudePermissions.Decide(_proj, "Bash", Bash("   ")));
    }

    [Fact]
    public void Files_outside_the_folder_are_asked_about_with_the_full_path()
    {
        var outside = Path.Combine(_dir, "geheim.txt");
        var read = Asked(ClaudePermissions.Decide(_proj, "Read", File_(outside), "workingDir"));
        Assert.Equal(ImportantKind.OutsideProject, read.Kind);
        Assert.Equal("Buiten het project?", read.Title);
        Assert.Contains("lezen", read.What);
        Assert.Contains(outside, read.What);

        var write = Asked(ClaudePermissions.Decide(_proj, "Write", File_(Path.Combine(_proj, "..", "buiten.txt"))));
        Assert.Equal(ImportantKind.OutsideProject, write.Kind);
        Assert.Contains("wijzigen", write.What);
        Assert.Contains(Path.Combine(_dir, "buiten.txt"), write.What); // ".." resolved: no hiding where it goes
    }

    [Fact]
    public void A_folder_with_the_same_start_is_not_inside_the_project()
    {
        Assert.True(ClaudePermissions.IsInside(Path.Combine(_proj, "src", "a.cs"), _proj));
        Assert.True(ClaudePermissions.IsInside(_proj, _proj));
        Assert.False(ClaudePermissions.IsInside(_proj + "-kopie" + Path.DirectorySeparatorChar + "a.cs", _proj));
    }

    [Fact]
    public void Git_internals_are_refused_and_the_claude_settings_asked_about()
    {
        Assert.IsType<PermissionDecision.Deny>(ClaudePermissions.Decide(_proj, "Write", File_(Path.Combine(_proj, ".git", "hooks", "pre-commit"))));
        Assert.IsType<PermissionDecision.Deny>(ClaudePermissions.Decide(_proj, "Edit", File_(Path.Combine(_proj, ".git", "config"))));
        // Reading them is fine (the CLI does not ask about that anyway).
        Assert.IsType<PermissionDecision.Ask>(ClaudePermissions.Decide(_proj, "Read", File_(Path.Combine(_proj, ".git", "config"))));

        var settings = Asked(ClaudePermissions.Decide(_proj, "Write", File_(Path.Combine(_proj, ".claude", "settings.json"))));
        Assert.Equal(ImportantKind.Save, settings.Kind);
        Assert.Contains("Claude-instellingen", settings.What);
    }

    [Fact]
    public void Working_on_vox_itself_never_publishes_or_stops_the_running_vox()
    {
        foreach (var command in new[] { "dotnet publish -c Release", "pwsh ./publish.ps1", "dotnet build -o publish", "taskkill /im Vox.exe /f", "Stop-Process -Name Vox" })
            Assert.IsType<PermissionDecision.Deny>(ClaudePermissions.Decide(_vox, "Bash", Bash(command)));
        Assert.IsType<PermissionDecision.Deny>(ClaudePermissions.Decide(_vox, "Write", File_(Path.Combine(_vox, "publish", "Vox.dll"))));
        // Elsewhere these are ordinary questions, and in Vox other commands are too.
        Assert.IsType<PermissionDecision.Ask>(ClaudePermissions.Decide(_proj, "Bash", Bash("dotnet publish -c Release")));
        Assert.IsType<PermissionDecision.Ask>(ClaudePermissions.Decide(_vox, "Bash", Bash("taskkill /im Proef.exe")));

        // Edits inside the folder never reach Vox, so the CLI itself refuses publish for Vox.
        var deny = JsonNode.Parse(ClaudeProject.SettingsJson(_vox))!["permissions"]!["deny"]!.AsArray().Select(n => (string?)n).ToList();
        Assert.Contains("Edit(./publish/**)", deny);
        Assert.Contains("Bash(dotnet publish *)", deny);
        Assert.Null(JsonNode.Parse(ClaudeProject.SettingsJson(_proj))!["permissions"]!["deny"]);
    }

    [Fact]
    public void Auto_mode_uses_the_clis_own_check_but_sending_and_throwing_away_still_ask()
    {
        Assert.False(new Vox.Core.VoxSettings().ProjectAutoMode); // only when the user turns it on
        List<string> Args(bool auto) => ClaudeCli.Arguments("m", "p", "c", false, "low", new ClaudeProjectOptions(_proj, "medium", true, Auto: auto));
        Assert.Equal("acceptEdits", Args(false)[Args(false).IndexOf("--permission-mode") + 1]);
        Assert.Equal("auto", Args(true)[Args(true).IndexOf("--permission-mode") + 1]);
        Assert.Contains("--permission-prompt-tool", Args(true));

        var settings = JsonNode.Parse(ClaudeProject.SettingsJson(_proj, auto: true))!;
        List<string?> Of(JsonNode? list) => list!.AsArray().Select(n => (string?)n).ToList();
        var ask = Of(settings["permissions"]!["ask"]);
        foreach (var rule in new[] { "Bash(git push *)", "Bash(git * push *)", "Bash(gh pr create *)", "Bash(npm publish)", "Bash(rm -rf *)", "Bash(git reset --hard *)", "Bash(git clean *)", "Edit(./.claude/*.json)" })
            Assert.Contains(rule, ask);
        Assert.Contains("Edit(./.git/**)", Of(settings["permissions"]!["deny"]));
        // Without "$defaults" the lists would replace Claude Code's own rules.
        Assert.Equal("$defaults", Of(settings["autoMode"]!["soft_deny"])[0]);
        Assert.Equal("$defaults", Of(settings["autoMode"]!["hard_deny"])[0]);
        Assert.Null(JsonNode.Parse(ClaudeProject.SettingsJson(_proj))!["autoMode"]);
        Assert.Contains("Bash(*taskkill*Vox*)", Of(JsonNode.Parse(ClaudeProject.SettingsJson(_vox, auto: true))!["permissions"]!["deny"]));

        Assert.Null(ClaudeCliLiveConnection.ModeProblem(new JsonObject { ["subtype"] = "success", ["request_id"] = "vox-mode" }));
        Assert.Equal("auto mode disabled by settings", ClaudeCliLiveConnection.ModeProblem(new JsonObject { ["subtype"] = "error", ["error"] = "auto mode disabled by settings" }));

        Assert.Contains("auto-modus", ClaudeProject.Guide(_proj, auto: true));
        Assert.DoesNotContain("auto-modus", ClaudeProject.Guide(_proj));
    }

    [Fact]
    public void The_answer_to_the_cli_allows_with_the_input_or_denies_with_a_reason()
    {
        var input = Bash("ls");
        var yes = ClaudePermissions.Response(true, input);
        Assert.Equal("allow", (string?)yes["behavior"]);
        Assert.Equal("ls", (string?)yes["updatedInput"]?["command"]);
        Assert.NotSame(input, yes["updatedInput"]);

        var no = ClaudePermissions.Response(false, input);
        Assert.Equal("deny", (string?)no["behavior"]);
        Assert.Equal(ClaudePermissions.Refused, (string?)no["message"]);
        Assert.Contains("niet langs een andere weg", ClaudePermissions.Refused);
    }

    [Fact]
    public void Claudes_own_steps_are_shown_in_dutch_with_paths_in_the_project()
    {
        Assert.Equal("Voert uit: dotnet build", ClaudeCliLiveConnection.DisplayStep("Bash", Bash("dotnet build\necho klaar"), _proj));
        Assert.Equal("Bewerkt " + Path.Combine("src", "App.cs"),
            ClaudeCliLiveConnection.DisplayStep("Edit", File_(Path.Combine(_proj, "src", "App.cs")), _proj));
        Assert.Equal("Leest " + Path.Combine(_dir, "x.txt"), ClaudeCliLiveConnection.DisplayStep("Read", File_(Path.Combine(_dir, "x.txt")), _proj));
        Assert.Equal("Zoekt in bestanden: TODO", ClaudeCliLiveConnection.DisplayStep("Grep", new JsonObject { ["pattern"] = "TODO" }, _proj));
        Assert.Equal("NotebookEdit", ClaudeCliLiveConnection.DisplayStep("NotebookEdit", null, _proj));
    }

    [Fact]
    public void The_progress_line_says_how_long_and_how_many_steps()
    {
        Assert.Equal("Claude werkt aan Proef (45 s, 1 stap). Noodstop onderbreekt.", ClaudeCliLiveConnection.ProgressLine("Proef", TimeSpan.FromSeconds(45), 1));
        Assert.StartsWith("Claude werkt aan Proef (2 min, 14 stappen)", ClaudeCliLiveConnection.ProgressLine("Proef", TimeSpan.FromSeconds(150), 14));
    }

    [Fact]
    public void A_test_vox_gets_its_own_data_folder()
    {
        Assert.False(VoxPaths.IsTestInstance);
        Assert.EndsWith(Path.Combine("Vox", "test-vox"), ClaudeProject.TestVoxDataDir);
        Assert.NotEqual(Path.GetFullPath(ClaudeProject.TestVoxDataDir), Path.GetFullPath(VoxPaths.AppDataDir));
    }
}

/// <summary>Fase 5: "alleen eigen testvensters".</summary>
public sealed class ProjectWindowGuardTests
{
    [Fact]
    public void Tools_that_reach_other_apps_are_refused_only_while_the_guard_is_on()
    {
        foreach (var tool in new[] { "open_url", "open_app", "computer_use_task", "computer_use_continue" })
            Assert.Contains("projectmodus", ProjectWindowGuard.RefusalFor(tool));
        foreach (var tool in new[] { "click_at", "type_text", "focus_window", "look_at_screen" })
            Assert.Null(ProjectWindowGuard.RefusalFor(tool));
        Assert.False(ProjectWindowGuard.Active); // off unless a session turns it on
        Assert.Null(ProjectWindowGuard.RefuseTool("open_app"));
    }

    [Fact]
    public void The_window_guard_follows_the_projectmodus_and_its_setting()
    {
        var on = new Vox.Core.VoxSettings { InputProvider = Vox.Core.AiProvider.Claude, ClaudeAccess = Vox.Core.ClaudeAccess.Subscription, ProjectFolder = @"D:\proj" };
        Assert.True(Vox.Core.VoxSession.GuardsWindows(on));
        on.ProjectFolder = ""; // "Projectmodus uit"
        Assert.False(Vox.Core.VoxSession.GuardsWindows(on));
        on.ProjectFolder = @"D:\proj";
        on.ProjectTestOwnWindowsOnly = false;
        Assert.False(Vox.Core.VoxSession.GuardsWindows(on));
        Assert.False(Vox.Core.VoxSession.GuardsWindows(new Vox.Core.VoxSettings { ProjectFolder = @"D:\proj" })); // Gemini: no projectmodus
    }

    [Fact]
    public void A_program_from_the_project_folder_counts_as_the_projects()
    {
        var exe = Process.GetCurrentProcess().MainModule!.FileName;
        Assert.True(ProjectWindowGuard.IsProjectProcess(Environment.ProcessId, Path.GetDirectoryName(exe)!, 0));
        Assert.False(ProjectWindowGuard.IsProjectProcess(Environment.ProcessId, Path.Combine(Path.GetTempPath(), "geen-project"), 0));
    }

    [Fact]
    public void A_program_started_by_the_cli_counts_too_even_a_grandchild()
    {
        // This test process plays the CLI; cmd starts ping, a grandchild.
        var psi = new ProcessStartInfo("cmd.exe", "/c ping -n 20 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false };
        using var cmd = Process.Start(psi)!;
        try
        {
            int ping = 0;
            for (int i = 0; i < 50 && ping == 0; i++)
            {
                Thread.Sleep(100);
                ping = ProjectWindowGuard.Descendants(Environment.ProcessId)
                    .FirstOrDefault(p => { try { return string.Equals(Process.GetProcessById(p).ProcessName, "ping", StringComparison.OrdinalIgnoreCase); } catch { return false; } });
            }
            Assert.NotEqual(0, ping);
            Assert.Contains(cmd.Id, ProjectWindowGuard.Descendants(Environment.ProcessId));
            var elsewhere = Path.Combine(Path.GetTempPath(), "geen-project");
            Assert.True(ProjectWindowGuard.IsProjectProcess(ping, elsewhere, Environment.ProcessId));
            Assert.False(ProjectWindowGuard.IsProjectProcess(ping, elsewhere, 0));
            // A program that is not ours: the parent of this test process.
            var parent = ProjectWindowGuard.ParentMap()[Environment.ProcessId];
            Assert.False(ProjectWindowGuard.IsProjectProcess(parent, elsewhere, Environment.ProcessId));
        }
        finally { try { cmd.Kill(entireProcessTree: true); } catch { } }
    }
}
