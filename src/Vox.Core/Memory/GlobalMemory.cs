using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vox.Core.Memory;

/// <summary>One thing Vox learned and keeps across sessions.</summary>
public sealed class MemoryNote
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>The program, website or subject it is about ("Photoshop", "Sentinel CMS"); empty = general.</summary>
    public string About { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>knop, locatie, werkwijze, voorkeur or overig.</summary>
    public string Kind { get; set; } = "overig";
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime LastUsed { get; set; } = DateTime.UtcNow;
    public int Uses { get; set; }

    public string Line => (About.Length > 0 ? $"[{Kind}] {About}: " : $"[{Kind}] ") + Text;
}

/// <summary>What Vox noticed about a program by itself: whether its buttons can be found by name.</summary>
public sealed class AppStat
{
    public int UiFound { get; set; }
    public int UiNotFound { get; set; }
}

/// <summary>
/// The memory that goes with every session: learned facts (where buttons are, where the user keeps things, how something
/// works) in a local file, %APPDATA%\Vox\memory.json. Nothing of it goes to a model unless asked for (recall) or relevant
/// to the program in front (a short hint).
/// </summary>
public sealed class GlobalMemory
{
    public const int MaxNotes = 1000;
    public const int MaxText = 400;
    public static readonly string[] Kinds = ["knop", "locatie", "werkwijze", "voorkeur", "overig"];

    private sealed class Data
    {
        public List<MemoryNote> Notes { get; set; } = [];
        public Dictionary<string, AppStat> Apps { get; set; } = [];
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private static readonly Lazy<GlobalMemory> SharedLazy = new(() => new GlobalMemory(Path.Combine(VoxSettings.AppDataDir, "memory.json")));

    public static GlobalMemory Shared => SharedLazy.Value;

    private readonly string _path;
    private readonly object _sync = new();
    private Data _data = new();

    public string FilePath => _path;

    public GlobalMemory(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path)) _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new Data();
        }
        catch (Exception ex)
        {
            VoxLog.Write("Geheugen lezen mislukt (begint leeg): " + ex.Message);
            try { File.Copy(path, path + ".kapot", overwrite: true); } catch { }
        }
    }

    public int Count { get { lock (_sync) return _data.Notes.Count; } }

    public IReadOnlyList<MemoryNote> All { get { lock (_sync) return _data.Notes.ToList(); } }

    /// <summary>Stores a fact; the same fact about the same subject said again replaces the old one. Null when refused.</summary>
    public (MemoryNote Note, bool Replaced)? Remember(string about, string text, string kind)
    {
        text = text.Trim();
        about = about.Trim();
        if (text.Length == 0 || MemoryText.LooksSecret(text) || MemoryText.LooksSecret(about)) return null;
        if (text.Length > MaxText) text = text[..MaxText];
        kind = Kinds.Contains(kind) ? kind : "overig";
        lock (_sync)
        {
            var aboutNorm = MemoryText.Norm(about);
            var same = _data.Notes
                .Where(n => MemoryText.Norm(n.About) == aboutNorm)
                .Select(n => (n, s: MemoryText.Similarity(n.Text, text)))
                .Where(x => x.s >= 0.5 || (x.n.Kind == kind && kind == "knop" && SameSubject(x.n.Text, text)))
                .OrderByDescending(x => x.s)
                .Select(x => x.n)
                .FirstOrDefault();
            if (same is not null)
            {
                same.Text = text;
                same.Kind = kind;
                same.LastUsed = DateTime.UtcNow;
                Save();
                return (same, true);
            }
            var note = new MemoryNote { About = about, Text = text, Kind = kind };
            _data.Notes.Add(note);
            if (_data.Notes.Count > MaxNotes)
                _data.Notes.Remove(_data.Notes.OrderBy(n => n.LastUsed).ThenBy(n => n.Uses).First());
            Save();
            return (note, false);
        }
    }

    /// <summary>Two notes about a button with the same name in quotes ('Exporteren'): the newer one says where it is now.</summary>
    private static bool SameSubject(string a, string b)
    {
        static string? Quoted(string s)
        {
            var m = System.Text.RegularExpressions.Regex.Match(s, "['\"“‘]([^'\"”’]{2,40})['\"”’]");
            return m.Success ? MemoryText.Norm(m.Groups[1].Value) : null;
        }
        return Quoted(a) is { } x && x == Quoted(b);
    }

    /// <summary>The best matching notes for a question (marked as used).</summary>
    public IReadOnlyList<(MemoryNote Note, double Score)> Search(string query, int max = 8, double min = 0.5)
    {
        var q = MemoryText.Tokens(query);
        if (q.Count == 0) return [];
        lock (_sync)
        {
            var hits = _data.Notes
                .Select(n => (n, s: Math.Max(MemoryText.Score(q, n.About + " " + n.Text), MemoryText.Score(q, n.About) * 0.9)))
                .Where(x => x.s >= min)
                .OrderByDescending(x => x.s).ThenByDescending(x => x.n.LastUsed)
                .Take(max).ToList();
            foreach (var (n, _) in hits) { n.Uses++; n.LastUsed = DateTime.UtcNow; }
            if (hits.Count > 0) Save();
            return hits;
        }
    }

    /// <summary>Notes about the program or website in front: their subject appears in its title or program name.</summary>
    public IReadOnlyList<MemoryNote> ForContext(string context, int max = 3)
    {
        var c = " " + string.Join(' ', MemoryText.Tokens(context)) + " ";
        if (c.Trim().Length == 0) return [];
        lock (_sync)
            return _data.Notes
                .Where(n => n.About.Length > 0 && MemoryText.Tokens(n.About) is { Count: > 0 } words && words.All(w => c.Contains(" " + w + " ", StringComparison.Ordinal)))
                .OrderByDescending(n => n.Uses).ThenByDescending(n => n.LastUsed)
                .Take(max).ToList();
    }

    /// <summary>The subjects Vox knows something about, with how many notes.</summary>
    public IReadOnlyList<(string About, int Count)> Subjects()
    {
        lock (_sync)
            return _data.Notes.GroupBy(n => n.About.Length == 0 ? "algemeen" : n.About, StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2).ToList();
    }

    /// <summary>Removes the notes that clearly match (at most five); returns them.</summary>
    public IReadOnlyList<MemoryNote> Forget(string query)
    {
        var q = MemoryText.Tokens(query);
        if (q.Count == 0) return [];
        lock (_sync)
        {
            var gone = _data.Notes
                .Select(n => (n, s: MemoryText.Score(q, n.About + " " + n.Text)))
                .Where(x => x.s >= 0.75).OrderByDescending(x => x.s).Take(5).Select(x => x.n).ToList();
            foreach (var n in gone) _data.Notes.Remove(n);
            if (gone.Count > 0) Save();
            return gone;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _data = new Data();
            Save();
        }
    }

    // ------------------------------------------------------------------ what Vox notices itself

    /// <summary>Counts whether a button could be found by name in a program (click_element / set_text).</summary>
    public void RecordUi(string program, bool found)
    {
        if (string.IsNullOrWhiteSpace(program)) return;
        lock (_sync)
        {
            var key = program.ToLowerInvariant();
            if (!_data.Apps.TryGetValue(key, out var stat)) _data.Apps[key] = stat = new AppStat();
            if (found) stat.UiFound++; else stat.UiNotFound++;
            Save();
        }
    }

    public AppStat? Stat(string program)
    {
        lock (_sync) return _data.Apps.TryGetValue(program.ToLowerInvariant(), out var s) ? new AppStat { UiFound = s.UiFound, UiNotFound = s.UiNotFound } : null;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data, Json));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) { VoxLog.Write("Geheugen opslaan mislukt: " + ex.Message); }
    }
}
