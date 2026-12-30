using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vox.Automation;

public enum AppKind { AppsFolder, Shortcut }

/// <summary>An installed app as listed in the Start menu.</summary>
public sealed record AppEntry(string Name, string Target, AppKind Kind);

public sealed record LaunchResult(bool Success, string Message, WindowInfo? Window, string? AppName);

/// <summary>Scores how well an app name matches what the user said.</summary>
public static class AppMatcher
{
    /// <summary>Dutch (and colloquial) names mapped to the English Start-menu name.</summary>
    public static readonly Dictionary<string, string> Aliases = new()
    {
        ["kladblok"] = "notepad",
        ["rekenmachine"] = "calculator",
        ["verkenner"] = "file explorer",
        ["bestandsverkenner"] = "file explorer",
        ["instellingen"] = "settings",
        ["taakbeheer"] = "task manager",
        ["knipprogramma"] = "snipping tool",
        ["schermopname"] = "snipping tool",
        ["opdrachtprompt"] = "command prompt",
        ["configuratiescherm"] = "control panel",
        ["fotos"] = "photos",
        ["foto's"] = "photos",
        ["klok"] = "clock",
        ["wekker"] = "clock",
        ["agenda"] = "calendar",
        ["kaarten"] = "maps",
        ["winkel"] = "microsoft store",
        ["store"] = "microsoft store",
        ["mediaspeler"] = "media player",
        ["edge"] = "microsoft edge",
        ["chrome"] = "google chrome",
        ["teams"] = "microsoft teams",
        ["vscode"] = "visual studio code",
        ["vs code"] = "visual studio code",
        ["code"] = "visual studio code",
        ["terminal"] = "terminal",
        ["word"] = "word",
        ["excel"] = "excel",
        ["powerpoint"] = "powerpoint",
    };

    private static readonly string[] Noise = ["uninstall", "verwijder", "help", "readme", "documentation", "release notes", "website", "license", "manual"];

    public static IEnumerable<string> Candidates(string normalizedQuery)
    {
        yield return normalizedQuery;
        if (Aliases.TryGetValue(normalizedQuery, out var alias)) yield return alias;
    }

    public static int Score(string q, string name)
    {
        if (q.Length == 0 || name.Length == 0) return 0;
        int score;
        var words = name.Split([' ', '-', '_', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        var qWords = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (name == q) score = 100;
        else if (name.StartsWith(q, StringComparison.Ordinal)) score = 85;
        else if (words.Any(w => w.StartsWith(q, StringComparison.Ordinal))) score = 72;
        else if (name.Contains(q, StringComparison.Ordinal)) score = 62;
        else if (qWords.Length > 1 && qWords.All(qw => words.Any(w => w.StartsWith(qw, StringComparison.Ordinal)))) score = 58;
        else if (q.Length >= 5 && (Levenshtein(q, name) <= 2 || words.Any(w => Levenshtein(q, w) <= 2))) score = 40;
        else return 0;

        if (Noise.Any(n => name.Contains(n, StringComparison.Ordinal) && !q.Contains(n, StringComparison.Ordinal))) score -= 50;
        score -= Math.Min(10, Math.Abs(name.Length - q.Length) / 4); // prefer the closest-length name
        return score;
    }

    public static (AppEntry? Best, List<AppEntry> Suggestions) Find(string query, IReadOnlyList<AppEntry> apps)
    {
        var q = WindowManager.Normalize(query);
        var scored = apps
            .Select(a => (App: a, Score: Candidates(q).Max(c => Score(c, WindowManager.Normalize(a.Name)))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.App.Kind) // AppsFolder entries first
            .ToList();
        var best = scored.Count > 0 && scored[0].Score >= 40 ? scored[0].App : null;
        return (best, scored.Take(3).Select(x => x.App).ToList());
    }

    internal static int Levenshtein(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2) return 99;
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}

/// <summary>Starts apps by name and waits until their window is in front and ready for input.</summary>
public sealed class AppLauncher
{
    /// <summary>Built-in Windows programs that are faster to start directly.</summary>
    private static readonly Dictionary<string, (string Command, string Display)> Direct = new()
    {
        ["kladblok"] = ("notepad.exe", "Kladblok"),
        ["notepad"] = ("notepad.exe", "Kladblok"),
        ["rekenmachine"] = ("calc.exe", "Rekenmachine"),
        ["calculator"] = ("calc.exe", "Rekenmachine"),
        ["verkenner"] = ("explorer.exe", "Verkenner"),
        ["bestandsverkenner"] = ("explorer.exe", "Verkenner"),
        ["file explorer"] = ("explorer.exe", "Verkenner"),
        ["explorer"] = ("explorer.exe", "Verkenner"),
        ["instellingen"] = ("ms-settings:", "Instellingen"),
        ["settings"] = ("ms-settings:", "Instellingen"),
        ["taakbeheer"] = ("taskmgr.exe", "Taakbeheer"),
        ["task manager"] = ("taskmgr.exe", "Taakbeheer"),
        ["opdrachtprompt"] = ("cmd.exe", "Opdrachtprompt"),
        ["cmd"] = ("cmd.exe", "Opdrachtprompt"),
        ["configuratiescherm"] = ("control.exe", "Configuratiescherm"),
        ["control panel"] = ("control.exe", "Configuratiescherm"),
        ["paint"] = ("mspaint.exe", "Paint"),
    };

    private List<AppEntry>? _index;
    private DateTime _indexedAt;
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    public int IndexedCount => _index?.Count ?? 0;

    public Task WarmUpAsync() => GetIndexAsync(forceRefresh: false);

    public async Task<IReadOnlyList<AppEntry>> GetIndexAsync(bool forceRefresh)
    {
        await _indexLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_index is null || forceRefresh)
            {
                _index = await Task.Run(BuildIndex).ConfigureAwait(false);
                _indexedAt = DateTime.UtcNow;
            }
            return _index;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task<LaunchResult> LaunchAsync(string query, CancellationToken ct)
    {
        var q = Clean(query);
        if (q.Length == 0) return new LaunchResult(false, "Geen programmanaam opgegeven.", null, null);

        string display;
        ProcessStartInfo psi;
        if (Direct.TryGetValue(q, out var direct))
        {
            display = direct.Display;
            psi = new ProcessStartInfo(direct.Command) { UseShellExecute = true };
        }
        else
        {
            var apps = await GetIndexAsync(false).ConfigureAwait(false);
            var (best, suggestions) = AppMatcher.Find(q, apps);
            if (best is null && DateTime.UtcNow - _indexedAt > TimeSpan.FromSeconds(30))
            {
                apps = await GetIndexAsync(true).ConfigureAwait(false); // maybe just installed
                (best, suggestions) = AppMatcher.Find(q, apps);
            }
            if (best is null)
            {
                var hint = suggestions.Count > 0 ? " Bedoel je: " + string.Join(", ", suggestions.Select(s => s.Name)) + "?" : "";
                return new LaunchResult(false, $"Geen programma gevonden dat lijkt op '{query}'.{hint}", null, null);
            }
            display = best.Name;
            psi = best.Kind == AppKind.AppsFolder
                ? new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + best.Target) { UseShellExecute = true }
                : new ProcessStartInfo(best.Target) { UseShellExecute = true };
        }

        var before = WindowManager.SnapshotHandles();
        var fgBefore = Win32.GetForegroundWindow();
        var fgTitleBefore = WindowManager.Describe(fgBefore)?.Title;
        try
        {
            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return new LaunchResult(false, $"Starten van {display} mislukt: {ex.Message}", null, display);
        }

        var window = await WaitForWindowAsync(before, fgBefore, fgTitleBefore, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        if (window is null)
            return new LaunchResult(true, $"{display} is gestart, maar er verscheen (nog) geen nieuw venster.", WindowManager.Foreground(), display);

        if (WindowManager.IsSplash(window.Handle))
            window = await WaitPastSplashAsync(window, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        if (WindowManager.IsSplash(window.Handle))
            return new LaunchResult(true, $"{display} is nog aan het opstarten (opstartscherm '{window.Title}'). Gebruik wait_for met de naam (timeout 30) en start het niet opnieuw; druk geen toetsen voordat het hoofdvenster er is.", window, display);
        WaitForInputIdle(window.ProcessId);
        await InputPause.WaitAsync(ct).ConfigureAwait(false);
        if (Win32.GetForegroundWindow() != window.Handle) WindowManager.Activate(window.Handle);
        // Apps such as Windows 11 Notepad restore previous tabs after the window appears; typing before
        // that lands in the wrong document. Wait until the title has settled.
        var final = await WaitForStableTitleAsync(window.Handle, ct).ConfigureAwait(false) ?? window;
        await InputPause.WaitAsync(ct).ConfigureAwait(false);
        if (Win32.GetForegroundWindow() != final.Handle) WindowManager.Activate(final.Handle);
        var msg = $"{display} is geopend en actief: '{final.Title}'.";
        if (LooksLikeExistingDocument(final.Title, display))
            msg += " Let op: dit venster toont een bestaand document of tabblad. Wil de gebruiker iets nieuws, open dan eerst een nieuw document (ctrl+n) of tabblad (ctrl+t) voordat je typt.";
        return new LaunchResult(true, msg, final, display);
    }

    private static async Task<WindowInfo?> WaitForWindowAsync(HashSet<IntPtr> before, IntPtr fgBefore, string? fgTitleBefore,
        TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            var fg = Win32.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != fgBefore && !WindowManager.IsOwnWindow(fg))
            {
                var info = WindowManager.Describe(fg);
                if (info is { Title.Length: > 0 }) return info;
            }
            if (fg == fgBefore && fg != IntPtr.Zero && sw.ElapsedMilliseconds > 300
                && WindowManager.Describe(fg)?.Title is { } t && t != fgTitleBefore)
                return WindowManager.Describe(fg); // e.g. a new tab in an app that was already in front

            if (sw.ElapsedMilliseconds > 150)
            {
                var fresh = WindowManager.ListWindows().FirstOrDefault(w => !before.Contains(w.Handle));
                if (fresh is not null) return fresh;
            }
        }
        return null;
    }

    /// <summary>Big programs (Photoshop, Office) show a start-up screen first: wait for their real main window.</summary>
    private static async Task<WindowInfo> WaitPastSplashAsync(WindowInfo splash, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var fg = WindowManager.Foreground();
            if (fg is not null && fg.ProcessId == splash.ProcessId && !WindowManager.IsSplash(fg.Handle) && fg.Title.Length > 0) return fg;
            var main = WindowManager.ListWindows().FirstOrDefault(w => w.ProcessId == splash.ProcessId && !WindowManager.IsSplash(w.Handle) && w.Title.Length > 0);
            if (main is not null && !Win32.IsWindow(splash.Handle)) return main;
            if (main is not null && sw.ElapsedMilliseconds > 1500) return main;
        }
        return splash;
    }

    private static void WaitForInputIdle(int processId)
    {
        try { using var p = Process.GetProcessById(processId); p.WaitForInputIdle(3000); }
        catch { /* no message loop or gone */ }
    }

    private static async Task<WindowInfo?> WaitForStableTitleAsync(IntPtr hwnd, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string? last = WindowManager.Describe(hwnd)?.Title;
        var lastChange = sw.ElapsedMilliseconds;
        while (sw.ElapsedMilliseconds < 3000)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            var title = WindowManager.Describe(hwnd)?.Title;
            if (title != last) { last = title; lastChange = sw.ElapsedMilliseconds; }
            else if (sw.ElapsedMilliseconds - lastChange >= 450) break;
        }
        await Task.Delay(150, ct).ConfigureAwait(false); // input focus settles just after the title
        return WindowManager.Describe(hwnd);
    }

    /// <summary>Heuristic: "report.docx - Word" shows a document; "Naamloos - Kladblok" or "Word" does not.</summary>
    internal static bool LooksLikeExistingDocument(string title, string appName)
    {
        var t = WindowManager.Normalize(title).TrimStart('*', ' ');
        int sep = t.LastIndexOf(" - ", StringComparison.Ordinal);
        if (sep <= 0) return false;
        var doc = t[..sep].Trim();
        string[] blank = ["naamloos", "untitled", "nieuw", "new", "document1", "boek1", "book1", "presentatie1", "presentation1", "nieuw tabblad", "new tab", "start"];
        if (blank.Any(b => doc.StartsWith(b, StringComparison.Ordinal))) return false;
        return doc != WindowManager.Normalize(appName);
    }

    private static string Clean(string query)
    {
        var q = WindowManager.Normalize(query);
        foreach (var prefix in new[] { "de ", "het ", "een ", "app ", "programma ", "the " })
            if (q.StartsWith(prefix, StringComparison.Ordinal)) q = q[prefix.Length..];
        foreach (var suffix in new[] { " app", " applicatie", " programma" })
            if (q.EndsWith(suffix, StringComparison.Ordinal)) q = q[..^suffix.Length];
        return q.Trim();
    }

    /// <summary>All Start-menu apps (desktop and Store) via shell:AppsFolder, plus Start-menu shortcuts as fallback.</summary>
    private static List<AppEntry> BuildIndex()
    {
        var list = new List<AppEntry>();
        Exception? error = null;
        var thread = new Thread(() =>
        {
            object? shell = null;
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
                shell = Activator.CreateInstance(type)!;
                dynamic folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
                dynamic items = folder.Items();
                int count = items.Count;
                for (int i = 0; i < count; i++)
                {
                    dynamic item = items.Item(i);
                    string? name = item.Name;
                    string? path = item.Path;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
                        list.Add(new AppEntry(name, path, AppKind.AppsFolder));
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                if (shell is not null) Marshal.FinalReleaseComObject(shell);
            }
        })
        { IsBackground = true, Name = "Vox app index" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(20));

        // Shortcuts as fallback (also covers the case where the shell enumeration failed).
        var known = new HashSet<string>(list.Select(a => WindowManager.Normalize(a.Name)));
        foreach (var dir in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                     Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                 })
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(lnk);
                    if (known.Add(WindowManager.Normalize(name))) list.Add(new AppEntry(name, lnk, AppKind.Shortcut));
                }
            }
            catch { /* inaccessible folder */ }
        }

        if (error is not null && list.Count == 0) throw new InvalidOperationException("App-lijst kon niet worden gelezen: " + error.Message, error);
        return list;
    }
}
