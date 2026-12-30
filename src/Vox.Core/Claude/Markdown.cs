using System.Text;
using System.Text.RegularExpressions;

namespace Vox.Core.Claude;

public enum MdInlineKind { Text, Bold, Italic, BoldItalic, Code, Link, Strike, Image }

/// <summary>A piece of a line; for a link <paramref name="Url"/> says where it goes, for an image where it is.</summary>
public sealed record MdInline(MdInlineKind Kind, string Text, string? Url = null);

public abstract record MdBlock;
public sealed record MdHeading(int Level, IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdParagraph(IReadOnlyList<MdInline> Inlines) : MdBlock;
/// <param name="Marker">"•" or "1.".</param>
/// <param name="Indent">0 for the outer list.</param>
public sealed record MdItem(string Marker, int Indent, IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdCode(string Language, string Text) : MdBlock;
public sealed record MdQuote(IReadOnlyList<MdInline> Inlines) : MdBlock;
public sealed record MdTable(IReadOnlyList<IReadOnlyList<IReadOnlyList<MdInline>>> Rows) : MdBlock;
public sealed record MdRule : MdBlock;

/// <summary>
/// The markdown Claude writes in its answers (headings, lists, code, tables, links), as blocks for the project chat, or
/// as plain text for the overlay and the voice. Anything it does not know stays readable as text.
/// </summary>
public static class Markdown
{
    private static readonly Regex Fence = new(@"^(?<in>\s*)(?<f>`{3,}|~{3,})\s*(?<lang>[^`]*)$");
    private static readonly Regex HeadingLine = new(@"^\s{0,3}(#{1,6})\s+(.+?)\s*#*\s*$");
    private static readonly Regex ItemLine = new(@"^(\s*)([-*+]|\d{1,3}[.)])\s+(.*)$");
    private static readonly Regex RuleLine = new(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$");
    private static readonly Regex TableSeparator = new(@"^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$");
    private static readonly Regex Task = new(@"^\[([ xX])\]\s+");

    public static IReadOnlyList<MdBlock> Parse(string text)
    {
        var blocks = new List<MdBlock>();
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var paragraph = new List<string>();
        void Flush()
        {
            if (paragraph.Count > 0) blocks.Add(new MdParagraph(Inlines(string.Join("\n", paragraph))));
            paragraph.Clear();
        }

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Fence.Match(line) is { Success: true } fence)
            {
                Flush();
                var close = fence.Groups["f"].Value;
                int indent = fence.Groups["in"].Length;
                var code = new List<string>();
                for (i++; i < lines.Length; i++)
                {
                    var t = lines[i].Trim();
                    if (t.Length >= close.Length && t.All(c => c == close[0])) break;
                    int strip = Math.Min(indent, lines[i].Length - lines[i].TrimStart().Length);
                    code.Add(lines[i][strip..]);
                }
                blocks.Add(new MdCode(fence.Groups["lang"].Value.Trim(), string.Join("\n", code)));
            }
            else if (string.IsNullOrWhiteSpace(line)) Flush();
            else if (HeadingLine.Match(line) is { Success: true } h)
            {
                Flush();
                blocks.Add(new MdHeading(h.Groups[1].Length, Inlines(h.Groups[2].Value)));
            }
            else if (RuleLine.IsMatch(line)) { Flush(); blocks.Add(new MdRule()); }
            else if (line.Contains('|') && i + 1 < lines.Length && lines[i + 1].Contains('-') && lines[i + 1].Contains('|') && TableSeparator.IsMatch(lines[i + 1]))
            {
                Flush();
                var rows = new List<IReadOnlyList<IReadOnlyList<MdInline>>> { Cells(line) };
                for (i += 2; i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]); i++) rows.Add(Cells(lines[i]));
                i--;
                blocks.Add(new MdTable(rows));
            }
            else if (ItemLine.Match(line) is { Success: true } item)
            {
                Flush();
                var body = new List<string> { item.Groups[3].Value };
                // Lines that go on with this item: indented, and not an item, a fence or a new paragraph.
                while (i + 1 < lines.Length && lines[i + 1].StartsWith(' ') && !string.IsNullOrWhiteSpace(lines[i + 1]) && !ItemLine.IsMatch(lines[i + 1]) && !Fence.IsMatch(lines[i + 1]))
                    body.Add(lines[++i].Trim());
                var words = string.Join(" ", body);
                var marker = char.IsDigit(item.Groups[2].Value[0]) ? item.Groups[2].Value : "•";
                if (Task.Match(words) is { Success: true } task) { marker = task.Groups[1].Value == " " ? "☐" : "☑"; words = words[task.Length..]; }
                blocks.Add(new MdItem(marker, Math.Min(4, item.Groups[1].Value.Replace("\t", "    ").Length / 2), Inlines(words)));
            }
            else if (line.TrimStart().StartsWith('>'))
            {
                Flush();
                var quote = new List<string>();
                for (; i < lines.Length && lines[i].TrimStart().StartsWith('>'); i++) quote.Add(lines[i].TrimStart()[1..].Trim());
                i--;
                blocks.Add(new MdQuote(Inlines(string.Join("\n", quote))));
            }
            else paragraph.Add(line.Trim());
        }
        Flush();
        return blocks;
    }

    private static List<IReadOnlyList<MdInline>> Cells(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|') && !t.EndsWith("\\|", StringComparison.Ordinal)) t = t[..^1];
        // A | inside `code` or written as \| belongs to the cell.
        var cells = new List<IReadOnlyList<MdInline>>();
        var cell = new StringBuilder();
        bool code = false;
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] == '\\' && i + 1 < t.Length && t[i + 1] == '|') { cell.Append('|'); i++; continue; }
            if (t[i] == '`') code = !code;
            if (t[i] == '|' && !code) { cells.Add(Inlines(cell.ToString().Trim())); cell.Clear(); }
            else cell.Append(t[i]);
        }
        cells.Add(Inlines(cell.ToString().Trim()));
        return cells;
    }

    // Order matters: code first (nothing inside it is markup), then links, then the emphasis, longest marker first.
    private static readonly Regex Inline = new(
        @"(?<!`)(?<c>`+)(?!`)(?<code>.+?)(?<!`)\k<c>(?!`)" +
        @"|!?\[(?<label>[^\]\n]*)\]\((?<url><[^>\n]+>|(?:[^()\s]|\([^()\s]*\))+)(?:\s+""[^""\n]*"")?\)" +
        @"|(?<auto>https?://[^\s<>""')\]]+[^\s<>""')\].,;:!?])" +
        @"|\*\*\*(?<bi>\S(?:.*?\S)?)\*\*\*" +
        @"|\*\*(?<b>\S(?:.*?\S)?)\*\*(?!\*)" +
        @"|(?<!\w)__(?<b2>\S(?:.*?\S)?)__(?!\w)" +
        @"|~~(?<s>\S(?:.*?\S)?)~~" +
        @"|(?<![\*\w])\*(?<i>[^\s\*](?:[^\*\n]*[^\s\*])?)\*(?![\*\w])" +
        @"|(?<![\w_])_(?<i2>[^\s_](?:[^_\n]*[^\s_])?)_(?![\w_])" +
        @"|\\(?<esc>[\\`*_{}\[\]()#+\-.!|~>])", RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    internal static IReadOnlyList<MdInline> Inlines(string text)
    {
        var parts = new List<MdInline>();
        try { Add(parts, text, MdInlineKind.Text, 0); }
        catch (RegexMatchTimeoutException) { parts.Clear(); parts.Add(new MdInline(MdInlineKind.Text, text)); }
        return parts;
    }

    private static void Add(List<MdInline> parts, string text, MdInlineKind around, int depth)
    {
        void Plain(string t)
        {
            if (t.Length == 0) return;
            if (parts.Count > 0 && parts[^1].Kind == around && parts[^1].Url is null) parts[^1] = parts[^1] with { Text = parts[^1].Text + t };
            else parts.Add(new MdInline(around, t));
        }
        int at = 0;
        foreach (Match m in Inline.Matches(text))
        {
            Plain(text[at..m.Index]);
            at = m.Index + m.Length;
            if (m.Groups["code"].Success)
            {
                var code = m.Groups["code"].Value;
                if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0) code = code[1..^1];
                parts.Add(new MdInline(MdInlineKind.Code, code));
            }
            else if (m.Groups["url"].Success)
            {
                var url = m.Groups["url"].Value.Trim('<', '>');
                var label = m.Groups["label"].Value;
                if (m.Value[0] == '!') { parts.Add(new MdInline(MdInlineKind.Image, label.Trim(), url)); continue; }
                parts.Add(new MdInline(MdInlineKind.Link, label.Length > 0 ? label.Replace("`", "").Replace("**", "") : url, url));
            }
            else if (m.Groups["auto"].Success) parts.Add(new MdInline(MdInlineKind.Link, m.Value, m.Value));
            else if (m.Groups["esc"].Success) Plain(m.Groups["esc"].Value);
            else
            {
                var (inner, kind) = m.Groups["bi"].Success ? (m.Groups["bi"].Value, MdInlineKind.BoldItalic)
                    : m.Groups["b"].Success ? (m.Groups["b"].Value, MdInlineKind.Bold)
                    : m.Groups["b2"].Success ? (m.Groups["b2"].Value, MdInlineKind.Bold)
                    : m.Groups["s"].Success ? (m.Groups["s"].Value, MdInlineKind.Strike)
                    : m.Groups["i"].Success ? (m.Groups["i"].Value, MdInlineKind.Italic)
                    : (m.Groups["i2"].Value, MdInlineKind.Italic);
                if ((around, kind) is (MdInlineKind.Bold, MdInlineKind.Italic) or (MdInlineKind.Italic, MdInlineKind.Bold)) kind = MdInlineKind.BoldItalic;
                if (depth >= 3) Plain(inner);
                else Add(parts, inner, kind, depth + 1);
            }
        }
        Plain(text[at..]);
    }

    /// <summary>The text without its markup.</summary>
    /// <param name="spoken">For the voice: without code blocks and tables, which nobody wants to hear.</param>
    public static string Plain(string text, bool spoken = false)
    {
        string T(IReadOnlyList<MdInline> parts) => string.Concat(parts.Select(p =>
            p.Kind != MdInlineKind.Image ? p.Text : spoken ? "" : p.Text.Length > 0 ? $"[beeld: {p.Text}]" : "[beeld]"));
        var sb = new StringBuilder();
        MdBlock? previous = null;
        foreach (var block in Parse(text))
        {
            string? line = block switch
            {
                MdHeading h => T(h.Inlines),
                MdParagraph p => T(p.Inlines),
                MdItem i when spoken => T(i.Inlines),
                MdItem i => new string(' ', i.Indent * 2) + i.Marker + " " + T(i.Inlines),
                MdQuote q => T(q.Inlines),
                MdCode c when !spoken => c.Text,
                MdTable t when !spoken => string.Join("\n", t.Rows.Select(r => string.Join(" | ", r.Select(T)))),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(line)) continue;
            // The voice pauses at the end of a sentence: headings and list items often have none.
            if (spoken && line.TrimEnd()[^1] is not ('.' or '!' or '?' or ':' or ';')) line = line.TrimEnd() + ".";
            if (sb.Length > 0) sb.Append(previous is MdItem or MdHeading && block is MdItem || previous is MdHeading ? "\n" : "\n\n");
            sb.Append(line);
            previous = block;
        }
        return sb.ToString();
    }

    /// <summary>Longer than this is not read aloud in full; the project chat has the rest.</summary>
    internal const int SpokenChars = 450;

    /// <summary>What the voice says of an answer: the beginning, up to a whole paragraph or sentence, and the question.</summary>
    public static string Spoken(string text, string? question = null)
    {
        var plain = Plain(text, spoken: true);
        if (plain.Length > SpokenChars)
        {
            int cut = plain.LastIndexOf('\n', SpokenChars);
            if (cut < SpokenChars / 3) cut = plain.LastIndexOf(". ", SpokenChars, StringComparison.Ordinal) + 1;
            if (cut < SpokenChars / 3) cut = plain.LastIndexOf(' ', SpokenChars);
            if (cut <= 0) cut = SpokenChars;
            plain = plain[..cut].TrimEnd() + "\nDe rest staat in het projectvenster.";
        }
        return string.IsNullOrWhiteSpace(question) ? plain : (plain + "\n" + question).Trim();
    }
}
