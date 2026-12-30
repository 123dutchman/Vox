using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core.Claude;
using Vox.Vision;

namespace Vox.Core.Tools;

/// <summary>
/// In a project: Claude makes a picture of what he built, for his answer. It uses neither the mouse nor the keyboard
/// and brings nothing to the front, so it needs no permission: a window draws itself, a page is opened in an invisible
/// browser of its own.
/// </summary>
public sealed class ShotTools(Func<string?> folder, Func<int> cliPid, Func<bool> mayShow)
{
    public const string Save = "save_screenshot";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(45);

    public void Register(ToolRegistry r) => r.Add(new ToolDefinition
    {
        Name = Save,
        Description = "Maak een schermbeeld van wat je bouwde, om in je antwoord te zetten: van een venster van je app (mag achter andere vensters staan) of van een webpagina van het project. "
            + "Gebruikt de muis en het toetsenbord niet. Het antwoord is het beeld en de regel markdown waarmee je het toont.",
        Parameters = ToolRegistry.Schema(
            ("window", "STRING", "Voor een gewone app: (deel van) de titel van het venster. Leeg: het voorste venster van de app die je startte. Wacht zelf tot het venster er is.", false),
            ("url", "STRING", "Voor een webpagina: het adres op je lokale server, bijv. 'http://localhost:5173/klanten', of een html-bestand in het project.", false),
            ("width", "INTEGER", "Alleen bij url: breedte van de pagina in pixels (standaard 1280).", false),
            ("height", "INTEGER", "Alleen bij url: hoogte van de pagina in pixels (standaard 860).", false)),
        Display = a => "schermbeeld maken van " + (Str(a, "url") is { Length: > 0 } url ? Short(url) : Str(a, "window") is { Length: > 0 } w ? $"“{Short(w)}”" : "de app"),
        RefreshScreen = false,
        Timeout = Limit + TimeSpan.FromSeconds(10),
        Handler = RunAsync,
    });

    private static string Str(JsonObject a, string name) => ToolRegistry.Str(a, name).Trim();
    private static string Short(string s) => s.Length <= 60 ? s : s[..59] + "…";

    private async Task<ToolResult> RunAsync(JsonObject a, CancellationToken ct)
    {
        if (folder() is not { } project) return ToolResult.Fail("Er is geen project open.");
        var (picture, problem) = Str(a, "url") is { Length: > 0 } url
            ? await PageAsync(url, project, ToolRegistry.Int(a, "width", 1280), ToolRegistry.Int(a, "height", 860), ct).ConfigureAwait(false)
            : await WindowAsync(Str(a, "window"), project, ct).ConfigureAwait(false);
        if (picture is null) return ToolResult.Fail(problem!);
        using (picture)
        {
            var reference = ProjectShots.Save(project, WindowPicture.Png(picture), DateTime.Now);
            var use = $"Bewaard ({picture.Width}x{picture.Height}). Zet het in je antwoord met deze regel, op een eigen regel, met een korte omschrijving tussen de haken: ![omschrijving]({reference})";
            if (!mayShow()) return ToolResult.Success(use + ". Je ziet het beeld zelf niet, want scherm delen staat uit; de gebruiker ziet het wel.");
            return ToolResult.Success(use + ". Bekijk het eerst zelf: staat jouw wijziging er goed op?") with { Image = WindowPicture.Jpeg(picture) };
        }
    }

    // ------------------------------------------------------------------ a window

    private async Task<(Bitmap?, string?)> WindowAsync(string title, string project, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        string problem = "";
        while (true)
        {
            (var window, problem) = Find(title, project);
            if (window is not null)
            {
                await Task.Delay(500, ct).ConfigureAwait(false); // just opened: let it draw everything
                var picture = WindowPicture.Take(window.Handle);
                if (picture is not null && !WindowPicture.IsBlank(picture)) return (picture, null);
                picture?.Dispose();
                problem = $"Van '{window.Title}' is geen beeld te maken: het venster " + (window.IsMinimized ? "is geminimaliseerd." : "is nog leeg of laat zich niet vastleggen.")
                    + " Zeg kort dat er geen schermbeeld is als het niet anders kan.";
            }
            if (watch.Elapsed > TimeSpan.FromSeconds(20)) return (null, problem);
            await Task.Delay(400, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The front window that fits, of the program Claude is testing when he may only use that.</summary>
    private (WindowInfo?, string) Find(string title, string project)
    {
        int cli = cliPid();
        bool OfProject(WindowInfo w) => ProjectWindowGuard.IsOfProject(w.Handle, project, cli);
        var q = WindowManager.Normalize(title);
        var all = WindowManager.ListWindows();
        var named = all.Where(w => q.Length == 0 ? OfProject(w)
            : WindowManager.Normalize(w.Title).Contains(q, StringComparison.Ordinal) || WindowManager.Normalize(w.ProcessName) == q).ToList();
        if (named.Count == 0)
            return (null, q.Length == 0 ? "Er is geen venster van een programma uit dit project. Start de app eerst met Bash, op de achtergrond." : $"Er is geen venster '{title}'. Start de app eerst met Bash, op de achtergrond, of geef een deel van de titel op.");
        var allowed = named.Where(w => !ProjectWindowGuard.Active || OfProject(w)).ToList();
        if (allowed.Count == 0) return (null, $"'{named[0].Title}' is geen programma uit dit project. Een schermbeeld maak je hier alleen van de app die je zelf startte.");
        return (allowed.FirstOrDefault(w => !w.IsMinimized) ?? allowed[0], "");
    }

    // ------------------------------------------------------------------ a page

    /// <summary>The page to open: on this computer, or a file of the project. Null: not allowed.</summary>
    internal static Uri? PageOf(string url, string project)
    {
        if (!url.Contains("://", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(url, @"^(localhost|127\.0\.0\.1|\[::1\])(:\d+)?(/|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) url = "http://" + url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
        {
            bool here = u.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) || u.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(u.IdnHost.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
            return here && u.UserInfo.Length == 0 ? u : null;
        }
        try
        {
            var path = Uri.UnescapeDataString(url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) ? url[8..] : url);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;
            var full = Path.GetFullPath(path, project);
            return Path.GetExtension(full).ToLowerInvariant() is ".html" or ".htm" or ".svg" && ClaudePermissions.IsInside(full, project) && File.Exists(full) ? new Uri(full) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private static async Task<(Bitmap?, string?)> PageAsync(string url, string project, int width, int height, CancellationToken ct)
    {
        if (PageOf(url, project) is not { } page)
            return (null, "Dit adres kan niet: geef een pagina op je lokale server (http://localhost:...) of een bestaand html-bestand in het project.");
        if ((Browsers.Find("edge") ?? Browsers.Find("chrome")) is not { } browser) return (null, "Er is geen Edge of Chrome gevonden om de pagina mee te tekenen.");
        if (page.Scheme != "file" && await UnreachableAsync(page, ct).ConfigureAwait(false) is { } down) return (null, down);

        // Its own empty profile: not the user's browser, tabs or sign-ins.
        var temp = Directory.CreateTempSubdirectory("vox-beeld-");
        var file = Path.Combine(temp.FullName, "page.png");
        try
        {
            var start = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync", "--hide-scrollbars",
                "--user-data-dir=" + Path.Combine(temp.FullName, "profile"), $"--window-size={Math.Clamp(width, 320, 2560)},{Math.Clamp(height, 240, 4000)}",
                "--virtual-time-budget=8000", "--screenshot=" + file, page.AbsoluteUri }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return (null, "De browser startte niet.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit - TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
            }
            // The browser can hand over to another process of its own and end first.
            for (int i = 0; i < 20 && !File.Exists(file); i++) await Task.Delay(150, ct).ConfigureAwait(false);
            if (!File.Exists(file)) return (null, "De pagina liet zich niet tekenen: de browser gaf geen beeld.");
            using var stream = new MemoryStream(await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false));
            using var read = new Bitmap(stream);
            return (new Bitmap(read), null);
        }
        finally { _ = CleanAsync(temp); }
    }

    private static async Task<string?> UnreachableAsync(Uri page, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
            using var answer = await http.GetAsync(page, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return null; // an error page of the app is worth seeing too
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"{page.GetLeftPart(UriPartial.Authority)} antwoordt niet. Start de server eerst met Bash, op de achtergrond, en wacht tot hij draait.";
        }
    }

    private static async Task CleanAsync(DirectoryInfo temp)
    {
        for (int i = 0; i < 10; i++)
        {
            try { temp.Delete(recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(500).ConfigureAwait(false); } // the browser is still closing
        }
        VoxLog.Write("Tijdelijke map van een schermbeeld niet opgeruimd: " + temp.Name);
    }
}
