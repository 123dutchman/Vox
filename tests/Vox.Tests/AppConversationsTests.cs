using System.Text.Json.Nodes;
using Vox.Core.Claude;

namespace Vox.Tests;

[Collection("ClaudeProjectStore")]
public sealed class AppConversationsTests : IDisposable
{
    private readonly string _dir = ClaudeProject.LongPath(Path.Combine(Path.GetTempPath(), "vox-app-conv-" + Guid.NewGuid().ToString("N")));
    private readonly string _config;

    public AppConversationsTests()
    {
        _config = Path.Combine(_dir, "claude");
        Directory.CreateDirectory(_config);
        AppConversations.ConfigDirOverride = _config;
    }

    public void Dispose()
    {
        AppConversations.ConfigDirOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Folder(string name) { var p = Path.Combine(_dir, name); Directory.CreateDirectory(p); return ClaudeProject.Normalize(p); }

    private string Write(string cwd, string? title, string request, string entry = "claude-desktop", int minutesAgo = 0, string tail = "")
    {
        var id = Guid.NewGuid().ToString();
        var dir = Path.Combine(_config, "projects", AppConversations.FolderName(cwd));
        Directory.CreateDirectory(dir);
        var lines = new List<string>();
        if (title is not null) lines.Add(new JsonObject { ["type"] = "custom-title", ["customTitle"] = title, ["sessionId"] = id }.ToJsonString());
        lines.Add(new JsonObject
        {
            ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = request }, ["entrypoint"] = entry, ["cwd"] = cwd, ["sessionId"] = id,
        }.ToJsonString());
        lines.Add("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Zie projects/" + id + "/uitvoer.txt\"}]},\"sessionId\":\"" + id + "\"}");
        var file = Path.Combine(dir, id + ".jsonl");
        File.WriteAllText(file, string.Join("\n", lines) + "\n" + tail);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-minutesAgo));
        return id;
    }

    [Fact]
    public void Lists_the_apps_conversations_of_the_folder_with_their_title()
    {
        Assert.Equal("D--Thomas-AI-projects-Vox", AppConversations.FolderName(@"D:\Thomas\AI projects\Vox"));
        var app = Folder("app");
        var titled = Write(app, "Knop blauw maken", "maak de knop blauw", minutesAgo: 30);
        var untitled = Write(app, null, "Schrijf tests voor de login", minutesAgo: 10);
        var sub = Write(Folder(@"app\portal"), "In een submap", "x", minutesAgo: 20);
        Write(Folder("app-anders"), "Andere map met bijna dezelfde naam", "x");
        Write(app, "Van Vox zelf", "x", entry: "sdk-cli");
        var kept = Write(app, "Al in Vox", "x");

        var list = AppConversations.List(app, new HashSet<string> { kept });
        Assert.Equal([untitled, sub, titled], list.Select(c => c.Id));
        Assert.Equal(["Schrijf tests voor de login", "In een submap", "Knop blauw maken"], list.Select(c => c.Title));
    }

    [Fact]
    public void A_renamed_conversation_shows_its_latest_title()
    {
        var app = Folder("app");
        Write(app, "Oude naam", "x", tail: "{\"type\":\"custom-title\",\"customTitle\":\"Nieuwe naam\"}\n{\"type\":\"ai-title\",\"aiTitle\":\"Bedacht\"}\n");
        Assert.Equal("Nieuwe naam", AppConversations.List(app).Single().Title);
    }

    [Fact]
    public void Continuing_makes_a_copy_and_leaves_the_original_alone()
    {
        var app = Folder("app");
        Write(app, "Knop blauw maken", "maak de knop blauw", tail: "{\"type\":\"user\",\"mess"); // the app is still writing
        var c = AppConversations.List(app).Single();
        var before = File.ReadAllText(c.File);
        var target = Path.Combine(_dir, "account");
        var (id, file) = AppConversations.Copy(c, app, null, target);

        Assert.Equal(before, File.ReadAllText(c.File));
        Assert.NotEqual(c.Id, id);
        Assert.Equal(Path.Combine(target, "projects", AppConversations.FolderName(app), id + ".jsonl"), file);
        var lines = File.ReadAllLines(file);
        Assert.Equal(3, lines.Length); // without the half-written line
        Assert.All(lines, l => Assert.Equal(id, (string?)JsonNode.Parse(l)!["sessionId"]));
        Assert.Contains(c.Id + "/uitvoer.txt", lines[2]); // paths in the text stay as they were

        var view = new ProjectTranscript();
        view.Begin(app, c.Id, c.File);
        Assert.Equal([ProjectEntryKind.User, ProjectEntryKind.Assistant], view.Snapshot().Select(e => e.Kind));
    }

    [Fact]
    public void Reminders_and_claudes_own_summary_are_not_requests()
    {
        Assert.Equal("Maak een knop", ProjectTranscript.UserText("<system-reminder>\nlet op\n</system-reminder>\nMaak een knop"));
        Assert.Null(ProjectTranscript.UserText("<system-reminder>let op</system-reminder>"));
    }
}
