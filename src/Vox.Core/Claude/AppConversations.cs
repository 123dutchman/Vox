using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vox.Core.Claude;

/// <summary>A conversation of the user's own Claude Code (desktop app or terminal) in a project folder.</summary>
/// <param name="File">Claude's own file. Vox only reads it.</param>
public sealed record AppConversation(string Id, string Title, DateTime LastUsedUtc, string File, long Bytes);

/// <summary>
/// The conversations of the user's normal Claude Code, to read in Vox and to continue in a copy. They are in the
/// standard folder (~/.claude/projects/&lt;folder&gt;/&lt;id&gt;.jsonl), while Vox usually has its own account folder. These
/// files are never changed: continuing works on a copy, so the app and Vox never write in the same conversation.
/// </summary>
public static class AppConversations
{
    internal static string? ConfigDirOverride { get; set; }

    internal static string ConfigDir => ConfigDirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>The CLI's limit for a folder name; a longer one gets a hash Vox does not know.</summary>
    private const int MaxFolderName = 200;

    private sealed record Info(string? Title, string? Entrypoint, string? Cwd);
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, Info Info)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The name of a project folder in Claude's "projects" folder: every character but letters and digits is a dash.</summary>
    internal static string FolderName(string folder) => Regex.Replace(folder, "[^a-zA-Z0-9]", "-");

    /// <summary>
    /// The conversations in this folder (and its subfolders and worktrees), most recently used first. Not those of Vox
    /// or other programs, and not the ones in <paramref name="exclude"/>.
    /// </summary>
    public static IReadOnlyList<AppConversation> List(string folder, IReadOnlySet<string>? exclude = null)
    {
        var projects = Path.Combine(ConfigDir, "projects");
        var result = new List<AppConversation>();
        if (!Directory.Exists(projects)) return result;
        folder = ClaudeProject.Normalize(folder);
        var name = FolderName(folder);
        if (name.Length > MaxFolderName) name = name[..MaxFolderName];
        foreach (var dir in Directory.EnumerateDirectories(projects))
        {
            var dirName = Path.GetFileName(dir);
            bool same = string.Equals(dirName, name, StringComparison.OrdinalIgnoreCase);
            // "D--app-x" can be the subfolder D:\app\x or another folder D:\app-x: the file's own folder decides.
            if (!same && !dirName.StartsWith(name + "-", StringComparison.OrdinalIgnoreCase)) continue;
            IEnumerable<FileInfo> files;
            try { files = new DirectoryInfo(dir).GetFiles("*.jsonl"); } catch { continue; }
            foreach (var f in files)
            {
                var id = Path.GetFileNameWithoutExtension(f.Name);
                if (!Guid.TryParse(id, out _) || exclude?.Contains(id) == true) continue;
                var info = InfoOf(f);
                if (info.Title is null || info.Entrypoint?.StartsWith("sdk", StringComparison.Ordinal) == true) continue;
                if (!same && !IsIn(info.Cwd, folder)) continue;
                result.Add(new AppConversation(id, info.Title, f.LastWriteTimeUtc, f.FullName, f.Length));
            }
        }
        return result.OrderByDescending(c => c.LastUsedUtc).ToList();
    }

    private static bool IsIn(string? cwd, string folder)
    {
        if (cwd is null) return false;
        try { return ClaudePermissions.IsInside(Path.GetFullPath(cwd), folder); } catch { return false; }
    }

    private static Info InfoOf(FileInfo f)
    {
        if (Cache.TryGetValue(f.FullName, out var known) && known.Length == f.Length && known.Written == f.LastWriteTimeUtc) return known.Info;
        Info info;
        try { info = Read(f.FullName); }
        catch (Exception ex) { VoxLog.Write("Gesprek van Claude Code niet gelezen: " + ex.Message); info = new(null, null, null); }
        Cache[f.FullName] = (f.Length, f.LastWriteTimeUtc, info);
        return info;
    }

    /// <summary>Title, origin and folder: from the first lines, and the latest title from the end (it can be renamed).</summary>
    private static Info Read(string file)
    {
        const int HeadLines = 400, TailBytes = 256 * 1024;
        string? custom = null, ai = null, entry = null, cwd = null;
        void Titles(string line)
        {
            if (!line.StartsWith("{\"type\":\"custom-title\"", StringComparison.Ordinal) && !line.StartsWith("{\"type\":\"ai-title\"", StringComparison.Ordinal)) return;
            try
            {
                var o = JsonNode.Parse(line) as JsonObject;
                if (((string?)o?["customTitle"])?.Trim() is { Length: > 0 } c) custom = c;
                if (((string?)o?["aiTitle"])?.Trim() is { Length: > 0 } a) ai = a;
            }
            catch { }
        }
        using var stream = Open(file);
        using (var reader = new StreamReader(stream, Encoding.UTF8, true, 64 * 1024, leaveOpen: true))
            for (int n = 0; n < HeadLines && reader.ReadLine() is { } line; n++)
            {
                Titles(line);
                if (entry is null && Regex.Match(line, "\"entrypoint\":\"([^\"]*)\"") is { Success: true } e) entry = e.Groups[1].Value;
                if (cwd is null && Regex.Match(line, "\"cwd\":\"((?:[^\"\\\\]|\\\\.)*)\"") is { Success: true } w) cwd = Regex.Unescape(w.Groups[1].Value);
                if (entry is not null && cwd is not null && (custom ?? ai) is not null) break;
            }
        // A file without a request (only opened) has nothing to show.
        var first = ClaudeProject.TitleOf(file);
        if (first is null && (custom ?? ai) is null) return new(null, entry, cwd);
        stream.Seek(Math.Max(0, stream.Length - TailBytes), SeekOrigin.Begin);
        using (var reader = new StreamReader(stream, Encoding.UTF8, false, 64 * 1024, leaveOpen: true))
            while (reader.ReadLine() is { } line) Titles(line);
        var title = string.Join(' ', (custom ?? ai ?? first)!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return new(title.Length > 100 ? title[..100].TrimEnd() + "…" : title, entry, cwd);
    }

    // The app may be writing in it.
    private static FileStream Open(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Copies a conversation to where Vox's Claude account looks for conversations of this folder, under a new id. The
    /// CLI makes its own conversation of it at the first request (--fork-session); then this copy can go.
    /// </summary>
    public static (string Id, string File) Copy(AppConversation c, string folder, string? account, string? configDir = null)
    {
        var name = FolderName(ClaudeProject.Normalize(folder));
        if (name.Length > MaxFolderName) throw new InvalidOperationException("Het pad van deze projectmap is te lang om een gesprek over te nemen.");
        var dir = Path.Combine(configDir ?? ClaudeAccounts.ConfigDir(account) ?? ConfigDir, "projects", name);
        Directory.CreateDirectory(dir);
        var id = Guid.NewGuid().ToString();
        var target = Path.Combine(dir, id + ".jsonl");
        try
        {
            using var reader = new StreamReader(Open(c.File), Encoding.UTF8);
            using var writer = new StreamWriter(target, false, new UTF8Encoding(false)) { NewLine = "\n" };
            string? line = reader.ReadLine();
            while (line is not null)
            {
                var next = reader.ReadLine();
                // The last line can be half written while the app is still working.
                if (next is not null || IsJson(line)) writer.WriteLine(line.Replace("\"" + c.Id + "\"", "\"" + id + "\"", StringComparison.OrdinalIgnoreCase));
                line = next;
            }
        }
        catch { try { File.Delete(target); } catch { } throw; }
        return (id, target);
    }

    private static bool IsJson(string line) { try { return JsonNode.Parse(line) is JsonObject; } catch { return false; } }
}
