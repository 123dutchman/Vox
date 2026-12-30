using System.Text;

namespace Vox.Core.Claude;

/// <summary>
/// A piece of the conversation the user quotes in a new request, written as a markdown quote ("> " before each line):
/// readable and changeable in the input box, and clear to Claude.
/// </summary>
public static class QuotedText
{
    /// <summary>The selected text as a quote: line ends made equal, empty lines around it dropped. "" when nothing is left.</summary>
    public static string Quote(string selected)
    {
        var lines = selected.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return string.Join("\n", lines.Select(l => l.Length == 0 ? ">" : "> " + l));
    }

    /// <summary>The input with the quote after what was typed already, and room under it to go on typing.</summary>
    public static string AddTo(string input, string selected)
    {
        var quote = Quote(selected);
        if (quote.Length == 0) return input;
        var before = input.ReplaceLineEndings("\n").TrimEnd();
        return (before.Length == 0 ? "" : before + "\n\n") + quote + "\n\n";
    }

    /// <summary>A request in its parts, quotes and own words by turns, to show the quotes as quotes.</summary>
    public static IReadOnlyList<(bool Quoted, string Text)> Parts(string text)
    {
        var parts = new List<(bool, string)>();
        var part = new StringBuilder();
        bool quoted = false;
        void Close()
        {
            var t = part.ToString().Trim('\n');
            if (t.Trim().Length > 0) parts.Add((quoted, t));
            part.Clear();
        }
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            bool q = line == ">" || line.StartsWith("> ", StringComparison.Ordinal);
            if (q != quoted) { Close(); quoted = q; }
            part.Append(q ? line.Length > 2 ? line[2..] : "" : line).Append('\n');
        }
        Close();
        return parts;
    }
}
