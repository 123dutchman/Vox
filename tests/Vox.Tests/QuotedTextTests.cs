using Vox.Core.Claude;
using Xunit;

namespace Vox.Tests;

public class QuotedTextTests
{
    [Fact]
    public void Each_line_gets_a_quote_mark_and_empty_lines_around_it_go()
    {
        Assert.Equal("> de vorige commit", QuotedText.Quote("de vorige commit"));
        Assert.Equal("> een\n>\n>   twee", QuotedText.Quote("\r\n\r\neen  \r\n\r\n  twee\r\n\r\n"));
        Assert.Equal("", QuotedText.Quote(" \r\n  "));
    }

    [Fact]
    public void The_quote_comes_after_what_was_typed_with_room_to_go_on()
    {
        Assert.Equal("> a\n\n", QuotedText.AddTo("", "a"));
        Assert.Equal("Wat bedoel je met:\n\n> a\n\n", QuotedText.AddTo("Wat bedoel je met:\r\n", "a"));
        Assert.Equal("> a\n\n> b\n\n", QuotedText.AddTo(QuotedText.AddTo("", "a"), "b"));
        Assert.Equal("blijft", QuotedText.AddTo("blijft", "  "));
    }

    [Fact]
    public void A_request_is_shown_in_quotes_and_own_words()
    {
        Assert.Equal([(true, "een\n\ntwee"), (false, "Waarom?")], QuotedText.Parts("> een\n>\n> twee\n\nWaarom?"));
        Assert.Equal([(false, "Dit:"), (true, "a"), (false, "en"), (true, "b")], QuotedText.Parts("Dit:\r\n\r\n> a\r\n\r\nen\r\n> b"));
        Assert.Equal([(false, "x >y\n>5 stuks")], QuotedText.Parts("x >y\n>5 stuks")); // not a quote
        Assert.Equal([(true, "a"), (true, "b")], QuotedText.Parts("> a\n\n> b"));
    }
}
