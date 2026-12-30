using System.Text.RegularExpressions;

namespace Vox.Core.Claude;

/// <summary>
/// Pictures of what Claude built, shown in his answers. They are kept outside the project (nothing to commit or clean
/// up there); an answer refers to one as <c>![wat je ziet](vox-beeld:20261230-141530.png)</c>.
/// </summary>
public static class ProjectShots
{
    public const string Scheme = "vox-beeld:";

    /// <summary>Per project; the oldest go first.</summary>
    internal const int Keep = 300;

    private static readonly Regex Name = new(@"^\d{8}-\d{6}(-\d+)?\.png$");
    private static readonly HashSet<string> Shown = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };
    private static readonly object Sync = new();

    internal static string? StoreDirOverride { get; set; } // tests

    private static string DirOf(string folder) =>
        Path.Combine(StoreDirOverride ?? Path.Combine(VoxPaths.AppDataDir, "screenshots"), Path.GetFileNameWithoutExtension(ProjectFlows.StoreName(folder)));

    /// <summary>Keeps a picture; returns what an answer refers to it with.</summary>
    public static string Save(string folder, byte[] png, DateTime now)
    {
        lock (Sync)
        {
            var dir = Directory.CreateDirectory(DirOf(folder));
            var stem = now.ToString("yyyyMMdd-HHmmss");
            var name = stem + ".png";
            for (int i = 2; File.Exists(Path.Combine(dir.FullName, name)); i++) name = $"{stem}-{i}.png";
            File.WriteAllBytes(Path.Combine(dir.FullName, name), png);
            foreach (var old in dir.GetFiles("*.png").Where(f => Name.IsMatch(f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).Skip(Keep))
                try { old.Delete(); } catch (IOException) { }
            return Scheme + name;
        }
    }

    public static bool IsShot(string url) => url.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The file of an image in an answer: one of Vox's own pictures, or an image inside the project. Null for anything
    /// else: a picture on the web is not fetched, and one elsewhere on the computer is not shown.
    /// </summary>
    public static string? FileOf(string url, string? folder)
    {
        if (folder is null) return null;
        try
        {
            if (IsShot(url))
            {
                var name = url[Scheme.Length..];
                var shot = Path.Combine(DirOf(folder), name);
                return Name.IsMatch(name) && File.Exists(shot) ? shot : null;
            }
            var path = Uri.UnescapeDataString(url.Split('#', '?')[0]);
            if (path.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) path = path[8..];
            // Never a network path: only looking at it would sign in to that server.
            if (path.Length == 0 || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) || !Shown.Contains(Path.GetExtension(path))) return null;
            var full = Path.GetFullPath(path, folder);
            return ClaudePermissions.IsInside(full, folder) && File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }
}
