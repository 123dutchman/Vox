using Vox.Automation;

namespace Vox.Core.Memory;

/// <summary>
/// The memory of this session (while Vox runs): which programs and browser tabs are open, what was closed, and notes the
/// model made for now. Kept up to date by comparing window lists (a few ms) after actions; tabs are read when a browser
/// is in front or when asked.
/// </summary>
public sealed class SessionMemory
{
    private sealed class Win
    {
        public required string Title;
        public required string Process;
        public DateTime Opened;
        public bool OpenAtStart;
        public List<string> Tabs = [];
        public DateTime TabsRead;
    }

    private sealed record Closed(string What, DateTime When);

    public const int MaxClosed = 40;
    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, Win> _open = [];
    private readonly List<Closed> _closed = [];
    private readonly List<(DateTime When, string Text)> _notes = [];
    private bool _first = true;

    /// <summary>Compares with the current windows: new ones are opened, missing ones closed.</summary>
    public void Update(IReadOnlyList<WindowInfo> windows, DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        lock (_sync)
        {
            var seen = new HashSet<IntPtr>();
            foreach (var w in windows)
            {
                if (string.IsNullOrWhiteSpace(w.Title)) continue;
                seen.Add(w.Handle);
                if (_open.TryGetValue(w.Handle, out var known)) known.Title = w.Title;
                else _open[w.Handle] = new Win { Title = w.Title, Process = w.ProcessName, Opened = t, OpenAtStart = _first };
            }
            foreach (var gone in _open.Keys.Where(h => !seen.Contains(h)).ToList())
            {
                var w = _open[gone];
                AddClosed($"venster '{w.Title}' ({FriendlyProcess(w.Process)})", t);
                _open.Remove(gone);
            }
            _first = false;
        }
    }

    /// <summary>The tabs just read from browser windows; tabs that disappeared count as closed.</summary>
    public void UpdateTabs(IReadOnlyList<BrowserTab> tabs, IEnumerable<IntPtr> windowsRead, DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        lock (_sync)
        {
            foreach (var h in windowsRead)
            {
                if (!_open.TryGetValue(h, out var w)) continue;
                var current = tabs.Where(x => x.Window.Handle == h).Select(x => x.Title).ToList();
                if (w.TabsRead != default)
                    foreach (var closed in w.Tabs.Except(current))
                        AddClosed($"tabblad '{closed}' in {FriendlyProcess(w.Process)}", t);
                w.Tabs = current;
                w.TabsRead = t;
            }
        }
    }

    public void Note(string text)
    {
        lock (_sync)
        {
            _notes.RemoveAll(n => MemoryText.Similarity(n.Text, text) >= 0.6);
            _notes.Add((DateTime.Now, text));
            if (_notes.Count > 50) _notes.RemoveAt(0);
        }
    }

    private void AddClosed(string what, DateTime t)
    {
        _closed.Add(new Closed(what, t));
        if (_closed.Count > MaxClosed) _closed.RemoveAt(0);
    }

    /// <summary>Everything open now, the most recently closed things and the notes, compact.</summary>
    public string Overview(int maxClosed = 10)
    {
        lock (_sync)
        {
            var lines = new List<string> { "Open:" };
            foreach (var w in _open.Values.OrderBy(w => w.Process))
            {
                lines.Add($"- {FriendlyProcess(w.Process)}: '{w.Title}'" + (w.OpenAtStart ? "" : $" (geopend {w.Opened:HH:mm})"));
                foreach (var tab in w.Tabs) lines.Add($"    tabblad '{tab}'");
            }
            if (_closed.Count > 0)
            {
                lines.Add("Gesloten in deze sessie:");
                foreach (var c in Enumerable.Reverse(_closed).Take(maxClosed)) lines.Add($"- {c.When:HH:mm} {c.What}");
            }
            if (_notes.Count > 0)
            {
                lines.Add("Notities van deze sessie:");
                foreach (var n in _notes) lines.Add($"- {n.Text}");
            }
            return string.Join("\n", lines);
        }
    }

    /// <summary>Lines from the session that match the query words, best first.</summary>
    public IReadOnlyList<(string Line, double Score)> Search(IReadOnlyList<string> query, double min = 0.5)
    {
        var hits = new List<(string, double)>();
        lock (_sync)
        {
            foreach (var w in _open.Values)
            {
                var app = FriendlyProcess(w.Process);
                double s = MemoryText.Score(query, w.Title + " " + app);
                if (s >= min) hits.Add(($"open: {app}-venster '{w.Title}'", s + 0.05));
                foreach (var tab in w.Tabs)
                {
                    double ts = MemoryText.Score(query, tab + " " + app);
                    if (ts >= min) hits.Add(($"open: tabblad '{tab}' in {app} (kies met select_tab)", ts + 0.05));
                }
            }
            foreach (var c in _closed)
            {
                double s = MemoryText.Score(query, c.What);
                if (s >= min) hits.Add(($"gesloten om {c.When:HH:mm}: {c.What}", s - 0.05));
            }
            foreach (var n in _notes)
            {
                double s = MemoryText.Score(query, n.Text);
                if (s >= min) hits.Add(($"notitie (sessie): {n.Text}", s));
            }
        }
        return hits.OrderByDescending(h => h.Item2).ToList();
    }

    /// <summary>When the tabs of a window were last read (to read them at most every few seconds).</summary>
    public DateTime TabsRead(IntPtr window)
    {
        lock (_sync) return _open.TryGetValue(window, out var w) ? w.TabsRead : default;
    }

    public static string FriendlyProcess(string process) => process.ToLowerInvariant() switch
    {
        "msedge" => "Edge",
        "chrome" => "Chrome",
        "firefox" => "Firefox",
        "brave" => "Brave",
        "explorer" => "Verkenner",
        "winword" => "Word",
        "excel" => "Excel",
        "powerpnt" => "PowerPoint",
        "olk" or "outlook" => "Outlook",
        "notepad" => "Kladblok",
        "mspaint" => "Paint",
        "ms-teams" or "teams" => "Teams",
        _ => process,
    };
}
