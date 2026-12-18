using System.Data.OleDb;

namespace Vox.Core.Memory;

/// <summary>Something on this PC that can be opened: a program, a shortcut, a file on the desktop, a recently used file.</summary>
public sealed record IndexEntry(string Name, string Kind, string Path, DateTime When);

/// <summary>
/// Where things are on this PC, found by Vox itself instead of by clicking around: the Start menu, the desktop, recently
/// opened files (built in the background, refreshed every 10 minutes), and files through the Windows Search index or a
/// short scan of the usual folders. Stays on this PC; only search results that the model asks for go to it.
/// </summary>
public sealed class SystemIndex
{
    private readonly object _sync = new();
    private List<IndexEntry> _entries = [];
    private DateTime _built;
    private Task? _building;

    public static SystemIndex Shared { get; } = new();

    /// <summary>Starts (re)building in the background when the index is older than 10 minutes.</summary>
    public Task WarmAsync()
    {
        lock (_sync)
        {
            if (_building is { IsCompleted: false }) return _building;
            if (DateTime.UtcNow - _built < TimeSpan.FromMinutes(10)) return Task.CompletedTask;
            return _building = Task.Run(Build);
        }
    }

    private void Build()
    {
        var list = new List<IndexEntry>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var dir in new[] { Path.Combine(programData, @"Microsoft\Windows\Start Menu\Programs"), Path.Combine(appData, @"Microsoft\Windows\Start Menu\Programs") })
            foreach (var f in Files(dir, recursive: true, "*.lnk", "*.url", "*.appref-ms"))
                list.Add(new IndexEntry(System.IO.Path.GetFileNameWithoutExtension(f), "programma (Start)", f, File.GetLastWriteTime(f)));
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
        {
            foreach (var f in Files(dir, recursive: false, "*"))
                list.Add(new IndexEntry(System.IO.Path.GetFileNameWithoutExtension(f), f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? "snelkoppeling (bureaublad)" : "bestand (bureaublad)", f, File.GetLastWriteTime(f)));
            try
            {
                foreach (var d in Directory.EnumerateDirectories(dir))
                    list.Add(new IndexEntry(System.IO.Path.GetFileName(d), "map (bureaublad)", d, Directory.GetLastWriteTime(d)));
            }
            catch { }
        }
        var recent = Path.Combine(appData, @"Microsoft\Windows\Recent");
        foreach (var f in Files(recent, recursive: false, "*.lnk").Select(f => (f, t: File.GetLastWriteTime(f))).OrderByDescending(x => x.t).Take(300))
            list.Add(new IndexEntry(System.IO.Path.GetFileNameWithoutExtension(f.f), "recent geopend", f.f, f.t));
        lock (_sync)
        {
            _entries = list;
            _built = DateTime.UtcNow;
        }
        VoxLog.Write($"Index van programma's, bureaublad en recente bestanden: {list.Count} items");
    }

    private static IEnumerable<string> Files(string dir, bool recursive, params string[] patterns)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var pattern in patterns)
        {
            IEnumerable<string> found;
            try { found = Directory.EnumerateFiles(dir, pattern, new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true }).ToList(); }
            catch { continue; }
            foreach (var f in found)
                if (!System.IO.Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) yield return f;
        }
    }

    /// <summary>Entries whose name matches the query, best first.</summary>
    public async Task<IReadOnlyList<(IndexEntry Entry, double Score)>> SearchAsync(IReadOnlyList<string> query, int max = 6)
    {
        if (query.Count == 0) return [];
        var warm = WarmAsync();
        bool empty;
        lock (_sync) empty = _entries.Count == 0;
        if (empty) await warm.ConfigureAwait(false); // the very first search waits for the index (well under a second)
        List<IndexEntry> entries;
        lock (_sync) entries = _entries;
        return entries
            .Select(e => (e, s: MemoryText.Score(query, e.Name)))
            .Where(x => x.s >= 0.6)
            .OrderByDescending(x => x.s).ThenByDescending(x => x.e.When)
            .DistinctBy(x => (x.e.Name.ToLowerInvariant(), x.e.Kind))
            .Take(max).ToList();
    }

    /// <summary>The file a shortcut points to ("" when unknown): for recently opened files, so the model knows where they are.</summary>
    public static string Target(string lnk)
    {
        if (!lnk.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return lnk;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return "";
            dynamic shell = Activator.CreateInstance(type)!;
            try
            {
                dynamic link = shell.CreateShortcut(lnk);
                return (string)link.TargetPath ?? "";
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
        catch { return ""; }
    }

    /// <summary>Opens the Windows Search connection once in the background: the very first query takes seconds.</summary>
    public static void WarmFiles() => _ = SearchFilesAsync(["voxwarm"], 1);

    /// <summary>
    /// Files and folders whose name contains all query words, in the usual places (desktop, documents, downloads,
    /// pictures, OneDrive and the root folders of the other drives, a few levels deep), for what Windows Search has not
    /// indexed (e.g. a second drive). Stops after about a second.
    /// </summary>
    public static Task<IReadOnlyList<(string Path, DateTime Modified)>> ScanFilesAsync(IReadOnlyList<string> query, int max = 6, CancellationToken ct = default) => Task.Run(() =>
    {
        var words = query.Where(w => w.Length >= 2).ToList();
        var found = new List<(string, DateTime)>();
        if (words.Count == 0) return (IReadOnlyList<(string, DateTime)>)found;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var roots = new List<(string Dir, int Depth)>();
        foreach (var f in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic })
            roots.Add((Environment.GetFolderPath(f), 5));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        roots.Add((Path.Combine(home, "Downloads"), 3));
        foreach (var od in new[] { Environment.GetEnvironmentVariable("OneDrive"), Environment.GetEnvironmentVariable("OneDriveCommercial") })
            if (!string.IsNullOrEmpty(od)) roots.Add((od, 4));
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        foreach (var d in DriveInfo.GetDrives())
            if (d.DriveType == DriveType.Fixed && d.IsReady && !string.Equals(d.RootDirectory.FullName, system, StringComparison.OrdinalIgnoreCase))
                roots.Add((d.RootDirectory.FullName, 4));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Dir, int Depth)>(roots.Where(r => Directory.Exists(r.Dir)));
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        while (queue.Count > 0 && sw.ElapsedMilliseconds < 1200 && found.Count < max * 3 && !ct.IsCancellationRequested)
        {
            var (dir, depth) = queue.Dequeue();
            if (!seen.Add(dir)) continue;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", options))
                {
                    var name = MemoryText.Norm(Path.GetFileName(entry));
                    if (words.All(w => name.Contains(w, StringComparison.Ordinal)))
                        found.Add((entry, File.GetLastWriteTime(entry)));
                    if (depth > 1 && Directory.Exists(entry) && !Skip(Path.GetFileName(entry))) queue.Enqueue((entry, depth - 1));
                }
            }
            catch { }
        }
        return (IReadOnlyList<(string, DateTime)>)found.OrderByDescending(f => f.Item2).Take(max).ToList();
    }, ct);

    /// <summary>Folders full of program files: never where the user keeps something.</summary>
    private static bool Skip(string folder) => folder.StartsWith('.') || folder.StartsWith('$')
        || folder is "node_modules" or "bin" or "obj" or "Windows" or "Program Files" or "Program Files (x86)" or "ProgramData" or "AppData" or "packages" or "System Volume Information";

    /// <summary>
    /// Files and folders whose name contains all query words, through the Windows Search index (fast, also deep in
    /// folders). Empty when Windows Search is off or does not answer within a few seconds.
    /// </summary>
    public static async Task<IReadOnlyList<(string Path, DateTime Modified)>> SearchFilesAsync(IReadOnlyList<string> query, int max = 6, CancellationToken ct = default)
    {
        var words = query.Where(w => w.Length >= 2).Take(4).Select(w => w.Replace("'", "''").Replace("%", "").Replace("_", "")).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return [];
        var where = string.Join(" AND ", words.Select(w => $"System.FileName LIKE '%{w}%'"));
        var sql = $"SELECT TOP {max} System.ItemPathDisplay, System.DateModified FROM SystemIndex WHERE SCOPE='file:' AND {where} ORDER BY System.DateModified DESC";
        try
        {
            return await Task.Run(() =>
            {
                var list = new List<(string, DateTime)>();
                using var conn = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
                conn.Open();
                using var cmd = new OleDbCommand(sql, conn) { CommandTimeout = 4 };
                using var reader = cmd.ExecuteReader();
                while (reader.Read() && list.Count < max)
                {
                    if (reader.GetValue(0) is not string path) continue;
                    var modified = reader.GetValue(1) is DateTime d ? d.ToLocalTime() : default;
                    list.Add((path, modified));
                }
                return (IReadOnlyList<(string, DateTime)>)list;
            }, ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            VoxLog.Write("Windows Zoeken mislukt: " + ex.Message);
            return [];
        }
    }
}
