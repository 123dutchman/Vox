using Vox.Core.Tools;

namespace Vox.Tests;

public class MediaTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc123", 300, "https://www.youtube.com/watch?v=abc123&t=300s")]
    [InlineData("https://www.youtube.com/watch?v=abc123&t=42s&list=PL1", 90, "https://www.youtube.com/watch?v=abc123&list=PL1&t=90s")]
    [InlineData("https://m.youtube.com/watch?v=abc123", 0, "https://m.youtube.com/watch?v=abc123&t=0s")]
    [InlineData("https://youtu.be/abc123", 60, "https://youtu.be/abc123?t=60s")]
    [InlineData("https://vimeo.com/76979871", 300, "https://vimeo.com/76979871#t=300s")]
    [InlineData("http://localhost:8080/films/clip.mp4", 300, "http://localhost:8080/films/clip.mp4#t=300")]
    public void Seek_addresses_are_built(string url, int seconds, string expected) =>
        Assert.Equal(expected, MediaTools.SeekUrl(url, seconds));

    [Theory]
    [InlineData("https://www.youtube.com/")]
    [InlineData("https://www.youtube.com/results?search_query=gta")]
    [InlineData("https://www.youtube.com/shorts/abc123")]
    [InlineData("https://www.nu.nl/artikel")]
    [InlineData("file:///C:/film.mp4")]
    [InlineData("geen adres")]
    public void Pages_that_are_not_a_seekable_video_give_null(string url) =>
        Assert.Null(MediaTools.SeekUrl(url, 300));

    [Theory]
    [InlineData(300, "5:00")]
    [InlineData(90, "1:30")]
    [InlineData(3725, "1:02:05")]
    public void Times_are_shown_readably(int seconds, string expected) =>
        Assert.Equal(expected, MediaTools.FormatTime(seconds));
}
