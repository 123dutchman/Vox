using System.Net;
using System.Security.Cryptography;
using Vox.Core;

namespace Vox.Tests;

public sealed class VoxUpdatesTests : IDisposable
{
    private static readonly byte[] Setup = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31))];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vox-update-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, true); }

    private sealed class Web(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static string Json(string tag = "v9.8.7", string name = "Vox-9.8.7-setup.exe", string url = "https://github.com/123dutchman/Vox/releases/download/v9.8.7/Vox-9.8.7-setup.exe", string? digest = null, long? size = null) =>
        $$"""{"tag_name":"{{tag}}","published_at":"2026-12-30T13:03:20Z","body":"## Nieuw in 9.8.7\r\n\r\n### Chat\r\n- Iets nieuws\r\n\r\n## Installeren\r\nDownload hieronder.","assets":[{"name":"bron.zip"},{"name":"{{name}}","size":{{size ?? Setup.Length}},"digest":"{{digest ?? "sha256:" + Convert.ToHexString(SHA256.HashData(Setup))}}","browser_download_url":"{{url}}"}]}""";

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    [Fact]
    public async Task The_latest_release_is_read_and_nothing_personal_is_sent()
    {
        var web = new Web(_ => new(HttpStatusCode.OK) { Content = new StringContent(Json()) });
        using var updates = new VoxUpdates(web, _folder);
        var r = await updates.LatestAsync();
        Assert.Equal(new Version(9, 8, 7), r.Version);
        Assert.Equal("### Chat\n- Iets nieuws", r.Notes);
        Assert.True(r.Version > VoxUpdates.Current);
        var request = Assert.Single(web.Requests);
        Assert.Equal("https://api.github.com/repos/123dutchman/Vox/releases/latest", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Vox", request.Headers.UserAgent.ToString());
    }

    [Fact]
    public void Version_numbers_are_compared_as_numbers()
    {
        Assert.True(VoxUpdates.Parse(Json("v0.10.0", "Vox-0.10.0-setup.exe")).Version > new Version(0, 9, 0));
        Assert.Equal(new Version(1, 2, 0), VoxUpdates.Parse(Json("v1.2", "Vox-1.2.0-setup.exe")).Version); // equal to an assembly's 1.2.0
    }

    [Theory]
    [InlineData("https://example.com/123dutchman/Vox/releases/download/v9.8.7/Vox-9.8.7-setup.exe", null)]
    [InlineData("http://github.com/123dutchman/Vox/releases/download/v9.8.7/Vox-9.8.7-setup.exe", null)]
    [InlineData("https://github.com/iemand/anders/releases/download/v9.8.7/Vox-9.8.7-setup.exe", null)]
    [InlineData("https://github.com/123dutchman/Vox/releases/download/v9.8.7/Vox-9.8.7-setup.exe", "")]
    [InlineData("https://github.com/123dutchman/Vox/releases/download/v9.8.7/Vox-9.8.7-setup.exe", "sha256:1234")]
    public void An_installer_from_elsewhere_or_without_a_hash_is_refused(string url, string? digest) =>
        Assert.Throws<VoxUpdateException>(() => VoxUpdates.Parse(Json(url: url, digest: digest)));

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"tag_name\":\"v9.8.7\",\"assets\":[]}")]
    [InlineData("geen json")]
    public void An_answer_that_makes_no_sense_is_a_clear_message(string json) =>
        Assert.Throws<VoxUpdateException>(() => VoxUpdates.Parse(json));

    [Fact]
    public async Task The_installer_is_checked_and_downloaded_once()
    {
        var web = new Web(_ => Ok(Setup));
        using var updates = new VoxUpdates(web, _folder);
        var release = VoxUpdates.Parse(Json());
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "Vox-0.1.0-setup.exe"), "oud");
        var file = await updates.DownloadAsync(release, null);
        Assert.Equal(Setup, File.ReadAllBytes(file));
        Assert.Equal(file, await updates.DownloadAsync(release, null));
        Assert.Single(web.Requests);
        Assert.Equal([file], Directory.GetFiles(_folder));

        File.AppendAllText(file, "x"); // changed afterwards: downloaded again, and never started
        Assert.Throws<VoxUpdateException>(() => VoxUpdates.Install(file, release, quiet: true));
        await updates.DownloadAsync(release, null);
        Assert.Equal(2, web.Requests.Count);
    }

    [Theory]
    [InlineData(300_000)] // as long, but something else
    [InlineData(100)]
    [InlineData(400_000)]
    public async Task Another_file_than_the_published_one_is_thrown_away(int length)
    {
        using var updates = new VoxUpdates(new Web(_ => Ok(new byte[length])), _folder);
        await Assert.ThrowsAsync<VoxUpdateException>(() => updates.DownloadAsync(VoxUpdates.Parse(Json()), null));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "over een uur")]
    [InlineData(HttpStatusCode.NotFound, "404")]
    public async Task GitHub_saying_no_is_a_clear_message(HttpStatusCode code, string part)
    {
        using var updates = new VoxUpdates(new Web(_ => new(code)), _folder);
        Assert.Contains(part, (await Assert.ThrowsAsync<VoxUpdateException>(() => updates.LatestAsync())).Message);
        using var offline = new VoxUpdates(new Web(_ => throw new HttpRequestException("x")), _folder);
        Assert.Contains("Geen verbinding", (await Assert.ThrowsAsync<VoxUpdateException>(() => offline.LatestAsync())).Message);
    }

    [Fact]
    public void Only_an_installed_Vox_is_updated_without_questions()
    {
        Assert.Contains("/VOXUPDATE=1", VoxUpdates.Arguments(quiet: true));
        Assert.Contains("/SILENT", VoxUpdates.Arguments(quiet: true));
        Assert.Empty(VoxUpdates.Arguments(quiet: false));
    }
}
