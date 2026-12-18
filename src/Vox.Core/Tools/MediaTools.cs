using System.Diagnostics;
using System.Text.RegularExpressions;
using Vox.Automation;
using static Vox.Core.Tools.ToolRegistry;

namespace Vox.Core.Tools;

/// <summary>Video in the browser: jump to a time (YouTube, Vimeo, plain video files) via the page address.</summary>
public static partial class MediaTools
{
    public const string Guide = """
        ## Video's
        - Naar een tijdstip springen in een video ("spoel door naar 5 minuten", "ga naar 1:30"): gebruik seek_video met het tijdstip in seconden. Dat werkt voor YouTube, Vimeo en losse videobestanden in de browser.
        - Een stukje vooruit of terug ("30 seconden vooruit") op YouTube: press_key met "l" (10 s vooruit) of "j" (10 s terug), met times voor het aantal keer. Pauzeren/afspelen: press_key "k". Volledig scherm: "f". Klik daarvoor niet in een zoekveld.
        - Andere videospelers: druk op pijl-rechts of pijl-links (meestal 5 of 10 s), of klik op de voortgangsbalk op het schermbeeld.
        """;

    /// <summary>Video advice when "Snelle commando's" is off: there is no seek_video.</summary>
    public const string ClickTypeOnlyGuide = """
        ## Video's
        - Een stukje vooruit of terug op YouTube: press_key "l" (10 s vooruit) of "j" (10 s terug) met times voor het aantal keer. Pauzeren/afspelen: "k". Volledig scherm: "f".
        - Andere videospelers: pijl-rechts of pijl-links (meestal 5 of 10 s), of klik op de voortgangsbalk op het schermbeeld.
        """;

    public static void Register(ToolRegistry r, UiAutomation uia, ComputerTools.EnsureUserFocus ensureUserFocus)
    {
        r.Add(new ToolDefinition
        {
            Name = "seek_video",
            IsCommand = true,
            Description = "Spring in de video die in de actieve browser openstaat naar een tijdstip (YouTube, Vimeo of een videobestand). De pagina laadt daarbij opnieuw en speelt vanaf dat tijdstip.",
            Parameters = Schema(("seconds", "INTEGER", "Tijdstip vanaf het begin in seconden, bijv. 300 voor 5 minuten of 90 voor 1:30.", true)),
            Display = a => $"video naar {FormatTime(Int(a, "seconds", 0))}",
            Timeout = TimeSpan.FromSeconds(15),
            Handler = async (a, ct) =>
            {
                int seconds = Int(a, "seconds", -1);
                if (seconds < 0) return ToolResult.Fail("Geef het tijdstip in seconden (0 of meer).");
                if (await ComputerTools.PrepareInputAsync(ensureUserFocus, ct).ConfigureAwait(false) is { } blocked) return blocked;
                var fg = WindowManager.Foreground();
                if (fg is null || Browsers.FromProcess(fg.ProcessName) is null)
                    return ToolResult.Fail("Het actieve venster is geen browser. Maak eerst het browservenster met de video actief (focus_window).");
                var url = await uia.PageUrlAsync(fg.Handle, ct).ConfigureAwait(false);
                if (url is null) return ToolResult.Fail("Het adres van de pagina is niet te lezen. Klik op de voortgangsbalk van de video op het schermbeeld.");
                var target = SeekUrl(url, seconds);
                if (target is null)
                    return ToolResult.Fail($"Deze pagina ({Shorten(url)}) is geen YouTube-, Vimeo- of videobestand-adres. Gebruik de pijltjestoetsen of klik op de voortgangsbalk op het schermbeeld.");

                // Navigate in the same tab: address bar, new address, Enter.
                KeyboardInput.PressCombo(KeyParser.ParseCombo("ctrl+l", out _)!);
                await Task.Delay(120, ct).ConfigureAwait(false);
                await KeyboardInput.TypeTextAsync(target, ct).ConfigureAwait(false);
                await Task.Delay(60, ct).ConfigureAwait(false);
                KeyboardInput.PressKey(0x0D); // Enter
                await Task.Delay(1200, ct).ConfigureAwait(false);
                return ToolResult.Success($"Video gaat verder vanaf {FormatTime(seconds)}.");
            },
        });
    }

    /// <summary>The page address with a start time, or null when the page is not a video we know how to seek.</summary>
    public static string? SeekUrl(string url, int seconds)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        if (host.StartsWith("m.")) host = host[2..];

        if (host is "youtube.com" or "music.youtube.com" && uri.AbsolutePath == "/watch" && QueryValue(uri.Query, "v") is not null)
            return WithQuery(uri, "t", seconds + "s");
        if (host is "youtube.com" && uri.AbsolutePath.StartsWith("/live/", StringComparison.Ordinal))
            return WithQuery(uri, "t", seconds + "s");
        if (host == "youtu.be" && uri.AbsolutePath.Length > 1)
            return WithQuery(uri, "t", seconds + "s");
        if (host is "vimeo.com" && VimeoPath().IsMatch(uri.AbsolutePath))
            return new UriBuilder(uri) { Fragment = $"t={seconds}s" }.Uri.AbsoluteUri;
        if (VideoFile().IsMatch(uri.AbsolutePath))
            return new UriBuilder(uri) { Fragment = $"t={seconds}" }.Uri.AbsoluteUri; // media fragment, works in every browser
        return null;
    }

    private static string? QueryValue(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv[0] == key) return kv.Length > 1 ? kv[1] : "";
        }
        return null;
    }

    /// <summary>Sets (replaces) one query parameter, keeping the others in order.</summary>
    private static string WithQuery(Uri uri, string key, string value)
    {
        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.Split('=', 2)[0] != key).Append($"{key}={value}");
        return new UriBuilder(uri) { Query = string.Join("&", parts), Fragment = "" }.Uri.AbsoluteUri;
    }

    public static string FormatTime(int seconds) =>
        seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60}:{seconds % 60:00}";

    private static string Shorten(string s) => s.Length <= 60 ? s : s[..59] + "…";

    [GeneratedRegex(@"^/(\d+)(/[0-9a-f]+)?/?$")]
    private static partial Regex VimeoPath();

    [GeneratedRegex(@"\.(mp4|webm|ogv|mov|m4v)$", RegexOptions.IgnoreCase)]
    private static partial Regex VideoFile();
}
