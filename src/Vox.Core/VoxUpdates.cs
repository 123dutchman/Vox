using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Vox.Core;

/// <summary>A published version of Vox with its installer.</summary>
/// <param name="Sha256">What the installer must hash to (lower case hex), as GitHub computed it on upload.</param>
public sealed record VoxRelease(Version Version, string Notes, DateTime? PublishedUtc, Uri Installer, long Size, string Sha256)
{
    public string FileName => $"Vox-{Version}-setup.exe";
}

/// <summary>An update that did not work out, with a text for the user.</summary>
public sealed class VoxUpdateException(string message) : Exception(message);

/// <summary>
/// New versions of Vox: the latest release on GitHub, its installer, and the check that the download is exactly the
/// published file. Only asked for by the user (the Updates page); nothing about the user or this computer is sent.
/// </summary>
public sealed class VoxUpdates : IDisposable
{
    private const string Repo = "123dutchman/Vox";
    private const string DownloadPath = "/" + Repo + "/releases/download/";
    private const long MaxSize = 500L * 1024 * 1024;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20), StallTimeout = TimeSpan.FromSeconds(45);

    private readonly HttpClient _http;
    private readonly string _folder;

    public VoxUpdates() : this(new HttpClientHandler(), Path.Combine(Path.GetTempPath(), "Vox-update")) { }

    internal VoxUpdates(HttpMessageHandler handler, string folder)
    {
        _folder = folder;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Vox"); // GitHub refuses requests without one
    }

    public static Version Current { get; } = Three(typeof(VoxUpdates).Assembly.GetName().Version ?? new Version(0, 0, 0));

    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    public async Task<VoxRelease> LatestAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CheckTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new VoxUpdateException("GitHub laat even geen controles meer toe vanaf dit netwerk. Probeer het over een uur opnieuw.");
            if (!response.IsSuccessStatusCode) throw new VoxUpdateException($"GitHub gaf een fout ({(int)response.StatusCode}). Probeer het later opnieuw.");
            return Parse(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
        }
        catch (HttpRequestException) { throw new VoxUpdateException("Geen verbinding met GitHub. Controleer je internet en probeer het opnieuw."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new VoxUpdateException("GitHub antwoordt niet. Probeer het later opnieuw."); }
    }

    /// <summary>Reads GitHub's answer; refuses anything that is not an installer of this project with a known hash.</summary>
    internal static VoxRelease Parse(string json)
    {
        try
        {
            var release = JsonNode.Parse(json)!;
            if (!Version.TryParse(((string?)release["tag_name"] ?? "").TrimStart('v'), out var parsed)) throw new VoxUpdateException("De nieuwste release heeft geen leesbaar versienummer.");
            var version = Three(parsed);
            var asset = release["assets"]?.AsArray().FirstOrDefault(a => (string?)a?["name"] == $"Vox-{version}-setup.exe")
                ?? throw new VoxUpdateException($"Bij versie {version} staat nog geen installer. Probeer het later opnieuw.");
            var digest = (string?)asset["digest"] ?? "";
            long size = (long?)asset["size"] ?? 0;
            if (!Uri.TryCreate((string?)asset["browser_download_url"], UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com"
                || !url.AbsolutePath.StartsWith(DownloadPath, StringComparison.OrdinalIgnoreCase)
                || !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 || !digest[7..].All(char.IsAsciiHexDigit) || size is <= 0 or > MaxSize)
                throw new VoxUpdateException("De installer op GitHub kan niet gecontroleerd worden. Download hem zelf van de releasepagina.");
            return new VoxRelease(version, NewsOf((string?)release["body"] ?? ""), (DateTime?)release["published_at"], url, size, digest[7..].ToLowerInvariant());
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            throw new VoxUpdateException("Het antwoord van GitHub was niet te lezen. Probeer het later opnieuw.");
        }
    }

    /// <summary>What is new, without the part on how to install.</summary>
    internal static string NewsOf(string body)
    {
        var lines = body.ReplaceLineEndings("\n").Split('\n').TakeWhile(l => !l.StartsWith("## Install", StringComparison.OrdinalIgnoreCase))
            .Where(l => !l.StartsWith("## Nieuw in", StringComparison.OrdinalIgnoreCase));
        return string.Join("\n", lines).Trim();
    }

    /// <summary>Downloads the installer (or takes the one that is there already) and returns its path once it is checked.</summary>
    public async Task<string> DownloadAsync(VoxRelease release, IProgress<double>? progress, CancellationToken ct = default)
    {
        var file = Path.Combine(_folder, release.FileName);
        var part = file + ".part";
        try
        {
            Directory.CreateDirectory(_folder);
            foreach (var old in Directory.EnumerateFiles(_folder, "Vox-*-setup.exe*").Where(f => !f.Equals(file, StringComparison.OrdinalIgnoreCase)))
                TryDelete(old);
            if (File.Exists(file) && Matches(file, release)) return file;

            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallTimeout);
            try
            {
                using var response = await _http.GetAsync(release.Installer, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new VoxUpdateException($"Downloaden mislukt: GitHub gaf een fout ({(int)response.StatusCode}).");
                await using var from = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await using var to = File.Create(part);
                var buffer = new byte[128 * 1024];
                long done = 0;
                int n;
                while ((n = await from.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                {
                    done += n;
                    if (done > release.Size) break; // not the published file
                    await to.WriteAsync(buffer.AsMemory(0, n), stall.Token).ConfigureAwait(false);
                    progress?.Report((double)done / release.Size);
                    stall.CancelAfter(StallTimeout);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new VoxUpdateException("Het downloaden stokte. Probeer het opnieuw."); }
            catch (HttpRequestException) { throw new VoxUpdateException("Het downloaden is afgebroken. Controleer je internet en probeer het opnieuw."); }
            if (!Matches(part, release)) throw new VoxUpdateException("Het gedownloade bestand klopt niet met de release op GitHub en is weggegooid. Probeer het opnieuw.");
            File.Move(part, file, overwrite: true);
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VoxUpdateException("De installer kon niet worden opgeslagen: " + ex.Message);
        }
        finally { TryDelete(part); }
    }

    private static bool Matches(string file, VoxRelease release)
    {
        using var stream = File.OpenRead(file);
        return Matches(stream, release);
    }

    private static bool Matches(Stream stream, VoxRelease release) =>
        stream.Length == release.Size && Convert.ToHexStringLower(SHA256.HashData(stream)) == release.Sha256;

    /// <summary>
    /// Starts the installer. The file is checked once more and kept from being changed until it runs.
    /// </summary>
    /// <param name="quiet">Update the installed Vox in place and start it again; otherwise the installer asks its usual questions.</param>
    public static void Install(string file, VoxRelease release, bool quiet)
    {
        using var guard = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Matches(guard, release)) throw new VoxUpdateException("De installer is na het downloaden veranderd en wordt niet gestart. Probeer het opnieuw.");
        var start = new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file)! };
        foreach (var arg in Arguments(quiet)) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start);
    }

    /// <summary>The installer reads VOXUPDATE (installer\Vox.iss) and starts Vox when it is done.</summary>
    internal static string[] Arguments(bool quiet) => quiet ? ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/VOXUPDATE=1"] : [];

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still in use: next time */ }
    }

    public void Dispose() => _http.Dispose();
}
