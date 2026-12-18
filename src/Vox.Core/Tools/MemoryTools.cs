using System.Text;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core.Memory;
using static Vox.Core.Tools.ToolRegistry;

namespace Vox.Core.Tools;

/// <summary>
/// Browser tabs and Vox's memory. The memory is never sent along by default: the model asks for it (recall) when it needs
/// it, and Vox adds one short "geheugen" line to a tool result when the user enters a program Vox knows something about.
/// </summary>
public sealed class MemoryTools
{
    public const string Recall = "recall", Remember = "remember", Forget = "forget", SelectTab = "select_tab";

    /// <summary>The tools that only read or write the memory (no input on the PC).</summary>
    public static bool IsMemoryTool(string name) => name is Recall or Remember or Forget;

    public const string Guide = """
        ## Geheugen en tabbladen
        Vox onthoudt dingen, maar stuurt ze niet standaard mee: vraag ze op als je ze nodig hebt.
        - recall: zoek eerst in het geheugen voordat je gaat zoeken of rondklikken. Het vindt wat er nu open staat (vensters en browsertabbladen) en wat er in deze sessie gesloten is, programma's en snelkoppelingen, recent geopende bestanden, bestanden en mappen via Windows Zoeken, en wat eerder geleerd is over een programma of website (waar knoppen zitten, hoe iets werkt, waar de gebruiker iets bewaart). Zonder zoekvraag geeft het een overzicht van wat er open staat.
        - Staat iets al open in een browsertabblad, kies dat tabblad met select_tab in plaats van het opnieuw te openen of via Start te zoeken. De venstertitel van een browser toont alleen het actieve tabblad.
        - remember: leg vast wat je met moeite hebt uitgezocht en later weer nodig hebt, vooral in programma's en websites die je niet kent en waar online niets over te vinden is. Bijvoorbeeld waar een knop of menu zit en wat hij doet ("knop 'Publiceren' rechtsboven in de groene balk; zet de pagina live"), waar de gebruiker een bestand of map bewaart, of een voorkeur die de gebruiker noemt. Kort en feitelijk, één ding per keer, met about = de naam van het programma of de website zoals in de venstertitel. Een plek beschrijf je in woorden (eventueel met de 0-1000-coördinaten in het venster). Gebruik scope "sessie" voor iets dat alleen nu geldt.
        - Klopt iets uit het geheugen niet meer, leg dan het juiste vast met remember: dat vervangt het oude. Vraagt de gebruiker iets te vergeten, gebruik forget.
        - Leg nooit wachtwoorden, codes, betaalgegevens of andere geheimen vast, en niet de inhoud van mails, documenten of pagina's.
        - Kom je in een programma waarover Vox iets weet, dan staat er een korte regel "geheugen" in het tool-resultaat.
        """;

    private readonly SessionMemory _session;
    private readonly GlobalMemory _global;
    private readonly SystemIndex _index;
    private readonly UiAutomation _uia;
    private readonly Dictionary<string, DateTime> _hinted = [];
    private readonly object _sync = new();
    private DateTime _lastUpdate;

    public static readonly TimeSpan HintAgain = TimeSpan.FromMinutes(15);

    public MemoryTools(SessionMemory session, GlobalMemory global, SystemIndex index, UiAutomation uia)
    {
        _session = session;
        _global = global;
        _index = index;
        _uia = uia;
    }

    public SessionMemory Session => _session;
    public GlobalMemory Global => _global;

    public void Register(ToolRegistry r)
    {
        r.Add(new ToolDefinition
        {
            Name = SelectTab,
            Description = "Kies een tabblad dat al open is in een browser (Edge, Chrome, Firefox, Brave): Vox haalt het juiste browservenster naar voren en klikt op het tabblad. Zonder passende titel krijg je de lijst met open tabbladen.",
            Parameters = Schema(
                ("title", "STRING", "(Een deel van) de titel van het tabblad, bijv. 'Sentinel' of 'YouTube'.", true),
                ("browser", "STRING", "Optioneel: edge, chrome, firefox of brave.", false)),
            Display = a => $"tabblad “{Str(a, "title")}” kiezen",
            ScreenSettleMs = 250,
            Handler = SelectTabAsync,
        });
        r.Add(new ToolDefinition
        {
            Name = Recall,
            Description = "Zoek in het geheugen van Vox: wat er open staat (vensters, browsertabbladen) en wat er gesloten is, programma's, snelkoppelingen, recente bestanden, bestanden via Windows Zoeken, en wat eerder geleerd is over een programma of website (waar knoppen zitten, hoe iets werkt). Zonder query: overzicht van wat er open staat.",
            Parameters = Schema(("query", "STRING", "Waar je naar zoekt, bijv. 'offerte Jansen', 'Photoshop exporteren', 'Sentinel' (leeg = overzicht).", false)),
            Display = a => Str(a, "query") is { Length: > 0 } q ? $"in het geheugen zoeken: “{q}”" : "overzicht van wat er open staat",
            RefreshScreen = false,
            Timeout = TimeSpan.FromSeconds(10),
            Handler = RecallAsync,
        });
        r.Add(new ToolDefinition
        {
            Name = Remember,
            Description = "Onthoud iets voor later: waar een knop of menu zit en wat hij doet, waar de gebruiker iets bewaart, een werkwijze of voorkeur. Nooit wachtwoorden of andere geheimen.",
            Parameters = Schema(
                ("text", "STRING", "Het feit, kort, bijv. \"knop 'Publiceren' zit rechtsboven in de groene balk; zet de pagina live\".", true),
                ("about", "STRING", "Programma of website waar het over gaat, zoals in de venstertitel, bijv. 'Photoshop' of 'Sentinel Content Management'. Leeg = het programma dat nu vooraan staat.", false),
                ("kind", "STRING", "knop, locatie, werkwijze, voorkeur of overig.", false),
                ("scope", "STRING", "'altijd' (standaard, blijft bewaard) of 'sessie' (alleen zolang Vox draait).", false)),
            Display = a => "onthouden: " + Str(a, "text"),
            RefreshScreen = false,
            Timeout = TimeSpan.FromSeconds(5),
            Handler = (a, _) => Task.FromResult(RememberNote(a)),
        });
        r.Add(new ToolDefinition
        {
            Name = Forget,
            Description = "Vergeet wat Vox onthouden heeft over iets (als de gebruiker daarom vraagt of als het niet meer klopt).",
            Parameters = Schema(("query", "STRING", "Waarover, bijv. 'Photoshop exporteren'.", true)),
            Display = a => "vergeten: " + Str(a, "query"),
            RefreshScreen = false,
            Handler = (a, _) =>
            {
                var gone = _global.Forget(Str(a, "query"));
                return Task.FromResult(gone.Count == 0
                    ? ToolResult.Fail("Niets gevonden dat hier duidelijk bij past. Zoek eerst met recall wat er onthouden is.")
                    : ToolResult.Success("Vergeten:\n" + string.Join("\n", gone.Select(n => "- " + n.Line))));
            },
        });
    }

    // ================================================================== select_tab

    private async Task<ToolResult> SelectTabAsync(JsonObject a, CancellationToken ct)
    {
        var title = Str(a, "title");
        if (title.Length == 0) return ToolResult.Fail("Geef (een deel van) de titel van het tabblad op.");
        if (WindowManager.IsInputBlockedByLockScreen()) return ToolResult.Fail("Het scherm is vergrendeld.");
        var browser = Browsers.Normalize(Str(a, "browser"));
        var tabs = await ReadTabsAsync(ct).ConfigureAwait(false);
        if (tabs.Count == 0) return ToolResult.Fail("Er is geen browservenster met tabbladen open.");
        var q = MemoryText.Tokens(title);
        var best = tabs
            .Where(t => browser is null || Browsers.FromProcess(t.Window.ProcessName) == browser)
            .Select(t => (t, s: Math.Max(MemoryText.Score(q, t.Title), MemoryText.Norm(t.Title).Contains(MemoryText.Norm(title), StringComparison.Ordinal) ? 1 : 0)))
            .Where(x => x.s >= 0.6)
            .OrderByDescending(x => x.s).ThenByDescending(x => x.t.Active)
            .Select(x => x.t).FirstOrDefault();
        if (best is null)
            return ToolResult.Fail($"Geen tabblad gevonden dat past bij '{title}'. Open tabbladen:\n" + ListTabs(tabs));
        var how = await _uia.SelectTabAsync(best, ct).ConfigureAwait(false);
        await Task.Delay(150, ct).ConfigureAwait(false);
        var after = await _uia.BrowserTabsAsync(best.Window.Handle, ct).ConfigureAwait(false);
        var active = after.FirstOrDefault(t => t.Active);
        bool front = WindowManager.Foreground()?.Handle == best.Window.Handle;
        var app = SessionMemory.FriendlyProcess(best.Window.ProcessName);
        if (front && active is not null && active.Title == best.Title)
            return ToolResult.Success($"Tabblad '{best.Title}' in {app} staat nu vooraan ({how}).");
        return ToolResult.Fail($"Het tabblad '{best.Title}' in {app} is niet zeker gekozen ({how}; " +
            (front ? $"actief tabblad: '{active?.Title}'" : "het browservenster staat niet vooraan") + "). Kijk met look_at_screen en klik zo nodig zelf op het tabblad.");
    }

    private static string ListTabs(IReadOnlyList<BrowserTab> tabs)
    {
        var sb = new StringBuilder();
        foreach (var g in tabs.GroupBy(t => t.Window.Handle))
        {
            sb.Append("- ").Append(SessionMemory.FriendlyProcess(g.First().Window.ProcessName)).Append("-venster:\n");
            foreach (var t in g.Take(30)) sb.Append("    '").Append(t.Title).Append('\'').Append(t.Active ? " (actief)" : "").Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<IReadOnlyList<BrowserTab>> ReadTabsAsync(CancellationToken ct)
    {
        _session.Update(WindowManager.ListWindows());
        var tabs = await _uia.BrowserTabsAsync(default, ct).ConfigureAwait(false);
        _session.UpdateTabs(tabs, WindowManager.ListWindows().Where(w => Browsers.FromProcess(w.ProcessName) is not null).Select(w => w.Handle));
        return tabs;
    }

    // ================================================================== recall / remember

    private async Task<ToolResult> RecallAsync(JsonObject a, CancellationToken ct)
    {
        var query = Str(a, "query");
        try { await ReadTabsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { VoxLog.Write("Tabbladen lezen mislukt: " + ex.Message); }
        var q = MemoryText.Tokens(query);
        if (q.Count == 0)
        {
            var subjects = _global.Subjects();
            return ToolResult.Success(_session.Overview()
                + (subjects.Count > 0 ? "\nVox weet iets over: " + string.Join(", ", subjects.Take(20).Select(s => $"{s.About} ({s.Count})")) : ""));
        }
        var files = SystemIndex.SearchFilesAsync(q, 6, ct);
        var scan = SystemIndex.ScanFilesAsync(q, 6, ct);
        var index = _index.SearchAsync(q, 6);
        var lines = new List<string>();
        var session = _session.Search(q);
        if (session.Count > 0) { lines.Add("Deze sessie:"); lines.AddRange(session.Take(8).Select(s => "- " + s.Line)); }
        var notes = _global.Search(query);
        if (notes.Count > 0) { lines.Add("Onthouden:"); lines.AddRange(notes.Select(n => "- " + n.Note.Line)); }
        var found = await index.ConfigureAwait(false);
        if (found.Count > 0)
        {
            lines.Add("Op deze pc:");
            foreach (var (e, _) in found)
            {
                var where = e.Kind == "recent geopend" ? SystemIndex.Target(e.Path) : e.Path;
                lines.Add($"- {e.Kind}: {e.Name}" + (string.IsNullOrEmpty(where) ? "" : $" ({where})") + (e.Kind == "recent geopend" ? $", {e.When:d-M HH:mm}" : ""));
            }
        }
        // Windows Search (indexed folders) and a short scan of the usual folders and other drives, together.
        var fileHits = (await files.ConfigureAwait(false)).Concat(await scan.ConfigureAwait(false))
            .DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Modified).Take(8).ToList();
        var shown = found.Select(f => f.Entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extra = fileHits.Where(f => !shown.Contains(f.Path)).ToList();
        if (extra.Count > 0)
        {
            lines.Add("Bestanden en mappen (nieuwste eerst):");
            lines.AddRange(extra.Select(f => $"- {f.Path}" + (f.Modified != default ? $" (gewijzigd {f.Modified:d-M-yyyy})" : "")));
        }
        if (lines.Count == 0)
            return ToolResult.Success($"Niets gevonden voor '{query}' in het geheugen, de open vensters, de programma's of via Windows Zoeken. Zoek op het scherm verder en leg het met remember vast als je het gevonden hebt.");
        if (extra.Count > 0 || found.Count > 0)
            lines.Add("Een bestand of map openen: Windows-toets, typ het volledige pad en druk op Enter.");
        return ToolResult.Success(string.Join("\n", lines));
    }

    private ToolResult RememberNote(JsonObject a)
    {
        var text = Str(a, "text").Trim();
        if (text.Length == 0) return ToolResult.Fail("Geef op wat Vox moet onthouden.");
        if (MemoryText.LooksSecret(text)) return ToolResult.Fail("Dit lijkt een wachtwoord, code of ander geheim. Dat onthoudt Vox nooit.");
        var about = Str(a, "about").Trim();
        if (about.Length == 0 && WindowManager.Foreground() is { } fg && !WindowManager.IsShell(fg.Handle))
            about = Browsers.FromProcess(fg.ProcessName) is not null ? SiteName(fg.Title) : SessionMemory.FriendlyProcess(fg.ProcessName);
        if (Str(a, "scope").Trim().ToLowerInvariant() is "sessie" or "session")
        {
            _session.Note(about.Length > 0 ? $"{about}: {text}" : text);
            return ToolResult.Success("Onthouden voor deze sessie.");
        }
        var kind = Str(a, "kind").Trim().ToLowerInvariant();
        var stored = _global.Remember(about, text, kind);
        if (stored is not { } s) return ToolResult.Fail("Niet onthouden: leeg of het lijkt een geheim.");
        VoxLog.Write($"Geheugen {(s.Replaced ? "bijgewerkt" : "nieuw")}: {s.Note.Line}");
        return ToolResult.Success((s.Replaced ? "Bijgewerkt in het geheugen: " : "Onthouden: ") + s.Note.Line);
    }

    /// <summary>"Sentinel Content Management - Work - Microsoft Edge" → "Sentinel Content Management".</summary>
    internal static string SiteName(string title)
    {
        var parts = title.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0] : title;
    }

    // ================================================================== automatic: session tracking and hints

    /// <summary>
    /// After an action (at most every 2 s): updates the session memory and returns a one-line hint when the program in
    /// front is one Vox knows something about and has not mentioned in the last 15 minutes.
    /// </summary>
    public string? AfterAction()
    {
        var fg = WindowManager.Foreground();
        lock (_sync)
        {
            if (DateTime.UtcNow - _lastUpdate > TimeSpan.FromSeconds(2))
            {
                _lastUpdate = DateTime.UtcNow;
                try { _session.Update(WindowManager.ListWindows()); } catch { }
                if (fg is not null && Browsers.FromProcess(fg.ProcessName) is not null && DateTime.Now - _session.TabsRead(fg.Handle) > TimeSpan.FromSeconds(5))
                {
                    var handle = fg.Handle;
                    _ = Task.Run(async () =>
                    {
                        try { _session.UpdateTabs(await _uia.BrowserTabsAsync(handle).ConfigureAwait(false), [handle]); }
                        catch { }
                    });
                }
            }
        }
        if (fg is null || WindowManager.IsOwnWindow(fg.Handle) || WindowManager.IsShell(fg.Handle)) return null;
        return Hint(fg.Title, fg.ProcessName, DateTime.UtcNow);
    }

    internal string? Hint(string title, string process, DateTime now)
    {
        var parts = new List<string>();
        var context = title + " " + process + " " + SessionMemory.FriendlyProcess(process);
        foreach (var note in _global.ForContext(context))
            if (Fresh("n:" + note.Id, now)) parts.Add(note.Line);
        if (Browsers.FromProcess(process) is null && _global.Stat(process) is { UiNotFound: >= 3, UiFound: 0 } stat && Fresh("ui:" + process, now))
            parts.Add($"in {SessionMemory.FriendlyProcess(process)} vond click_element de knoppen {stat.UiNotFound} keer niet: klik hier direct met click_at op het schermbeeld");
        if (parts.Count == 0) return null;
        var more = _global.ForContext(context, 50).Count > parts.Count ? " (meer met recall)" : "";
        return string.Join(" | ", parts) + more;
    }

    private bool Fresh(string key, DateTime now)
    {
        lock (_sync)
        {
            if (_hinted.TryGetValue(key, out var at) && now - at < HintAgain) return false;
            _hinted[key] = now;
            return true;
        }
    }

    /// <summary>Learns by itself whether buttons can be found by name in a program.</summary>
    public void Observe(ToolActivity a)
    {
        if (a.Name is not ("click_element" or "set_text") || a.Ok is null) return;
        if (WindowManager.Foreground() is not { } fg || WindowManager.IsOwnWindow(fg.Handle) || WindowManager.IsShell(fg.Handle)) return;
        if (a.Ok == true) _global.RecordUi(fg.ProcessName, true);
        else if (a.Message is { } m && (m.StartsWith("Geen element", StringComparison.Ordinal) || m.StartsWith("Geen knop", StringComparison.Ordinal)))
            _global.RecordUi(fg.ProcessName, false);
    }
}
