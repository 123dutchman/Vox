using System.Text;

namespace Vox.Core.Claude;

/// <summary>One change of a file as Claude Code reported it: enough to take it back.</summary>
/// <param name="Hunks">The structuredPatch: for each part the first line in the new file, and its lines with ' ', '+' or '-'.</param>
/// <param name="Created">A new file: taking it back removes the file.</param>
/// <param name="Content">The whole file as a Write made it.</param>
/// <param name="Original">The whole file before, when Claude Code gave it: a check on the result.</param>
/// <param name="Old">The text an Edit replaced: a check that the patch shows the file as it is.</param>
/// <param name="New">What an Edit put there.</param>
internal sealed record FileChange(IReadOnlyList<(int NewStart, IReadOnlyList<string> Lines)> Hunks, bool Created, string? Content, string? Original, string? Old, string? New = null);

/// <summary>What became of one file.</summary>
/// <param name="Problem">Why it was left alone; null: put back.</param>
public sealed record UndoResult(string Path, string? Problem);

/// <summary>
/// Takes back the changes of one turn, by applying Claude Code's own patches in reverse. Every line is compared with the
/// file first: when those lines changed since (by the user, a command or a later turn), the file is left alone.
/// </summary>
public static class FileUndo
{
    /// <summary>Puts back what one turn changed in these files.</summary>
    /// <param name="remove">Removes a file Claude created; the default moves it to the recycle bin.</param>
    public static IReadOnlyList<UndoResult> Undo(IEnumerable<TurnFile> files, Action<string>? remove = null)
    {
        var results = new List<UndoResult>();
        foreach (var file in files)
        {
            string? problem;
            try { problem = UndoFile(file, remove ?? Recycle); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { problem = ex.Message; }
            if (problem is not null) VoxLog.Write($"Ongedaan maken van {file.Path} niet gedaan: {problem}");
            results.Add(new UndoResult(file.Path, problem));
        }
        return results;
    }

    private const string Changed = "deze regels zijn daarna nog gewijzigd";
    private const string Unknown = "de oude inhoud is niet precies bekend";

    private static string? UndoFile(TurnFile file, Action<string> remove)
    {
        if (!File.Exists(file.Path)) return "het bestand bestaat niet meer";
        var changes = file.Steps.Select(s => s.Change).ToList();
        if (changes.Count == 0 || changes.Contains(null)) return Unknown;
        var bytes = File.ReadAllBytes(file.Path);
        if (Decode(bytes) is not var (text, encoding)) return "het is geen gewoon tekstbestand";

        bool created = false;
        for (int i = changes.Count - 1; i >= 0; i--)
        {
            var c = changes[i]!;
            if (c.Created)
            {
                if (i != 0) return Unknown; // made anew halfway: what was there before is not known
                if (c.Content is null) return Unknown;
                if (Lf(text) != Lf(c.Content)) return Changed;
                created = true;
                break;
            }
            var (before, problem) = Reverse(text, c);
            if (before is null) return problem;
            text = before;
        }
        if (created) { remove(file.Path); return null; }
        // Written next to it first: a failure halfway never leaves half a file.
        var temp = file.Path + ".vox-undo";
        try
        {
            File.WriteAllBytes(temp, [.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);
            File.Replace(temp, file.Path, null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return null;
    }

    /// <summary>The text before this change, or why that cannot be said.</summary>
    internal static (string? Text, string? Problem) Reverse(string text, FileChange change)
    {
        // A Write replaced the whole file, and says what was there.
        if (change is { Content: { } whole, Original: { } was } && Lf(text) == Lf(whole))
            return WithLineEnds(Lf(was), text) is { } old ? (old, null) : (null, Unknown);
        var result = ReversePatch(text, change);
        return result.Text is null && ReverseText(text, change) is { } replaced ? (replaced, null) : result;
    }

    /// <summary>
    /// An Edit in a file with tabs: Claude Code shows those in its patch as two spaces, so the lines cannot be taken from
    /// it. The replaced text itself is exact; the patch only says whether the change still stands where it was made.
    /// </summary>
    private static string? ReverseText(string text, FileChange change)
    {
        if (change is not { Old: { } old, New: { Length: > 0 } @new } || !text.Contains('\t') || change.Hunks.Count != 1) return null;
        var lf = Lf(text);
        var lines = lf.Split('\n');
        var (start, patch) = change.Hunks[0];
        int at = Math.Max(0, start - 1);
        foreach (var l in patch.Where(l => !l.StartsWith('-') && !l.StartsWith('\\')))
        {
            if (at >= lines.Length || lines[at].Replace("\t", "  ") != (l.Length > 0 ? l[1..].TrimEnd('\r') : "")) return null;
            at++;
        }
        (old, @new) = (Lf(old), Lf(@new));
        int from = lines.Take(Math.Max(0, start - 1)).Sum(l => l.Length + 1), to = Math.Min(lf.Length, lines.Take(at).Sum(l => l.Length + 1));
        int found = lf.IndexOf(@new, from, to - from, StringComparison.Ordinal);
        if (found < 0 || lf.IndexOf(@new, found + 1, to - found - 1, StringComparison.Ordinal) >= 0) return null; // not there, or not sure which one
        var before = lf[..found] + old + lf[(found + @new.Length)..];
        if (change.Original is { } original && Lf(original) != before) return null;
        return WithLineEnds(before, text);
    }

    /// <summary>Text with \n, given the line ends of the file; null when that file mixes them.</summary>
    private static string? WithLineEnds(string lf, string like)
    {
        int all = like.Count(c => c == '\n'), windows = like.Split("\r\n").Length - 1;
        return windows == 0 ? lf : windows == all ? lf.Replace("\n", "\r\n") : null;
    }

    private static (string? Text, string? Problem) ReversePatch(string text, FileChange change)
    {
        if (change.Hunks.Count == 0) return (null, Unknown);
        var lines = SplitLines(text);
        // Line ends stay as they are in the file; lines that come back get the one the file uses.
        string end = lines.Count(l => l.EndsWith("\r\n", StringComparison.Ordinal)) * 2 > lines.Count(l => l.EndsWith('\n')) ? "\r\n" : "\n";
        foreach (var (start, patch) in change.Hunks.OrderByDescending(h => h.NewStart))
        {
            int at = Math.Max(0, start - 1);
            var back = new List<string>();
            bool oldOpen = false, newOpen = false; // the last line had no line end, before and after the change
            char previous = ' ';
            foreach (var l in patch)
            {
                char kind = l.Length > 0 ? l[0] : ' ';
                if (kind == '\\') // "\ No newline at end of file", about the line above it
                {
                    oldOpen |= previous is '-' or ' ';
                    newOpen |= previous is '+' or ' ';
                    continue;
                }
                previous = kind;
                var body = l.Length > 0 ? l[1..].TrimEnd('\r') : "";
                if (kind == '-') { back.Add(body + end); continue; }
                if (at >= lines.Count || Bare(lines[at]) != body) return (null, Changed);
                if (kind == ' ') back.Add(lines[at]);
                at++;
            }
            int from = Math.Max(0, start - 1);
            bool toEnd = at == lines.Count;
            bool openEnd = toEnd && lines.Count > 0 && !lines[^1].EndsWith('\n');
            lines.RemoveRange(from, at - from);
            if (newOpen && !openEnd) return (null, Changed);
            // Without that remark the ending did not change: open stays open.
            if (back.Count > 0 && (oldOpen || newOpen || openEnd)) back[^1] = Bare(back[^1]) + (oldOpen || !newOpen ? "" : end);
            lines.InsertRange(from, back);
        }
        var before = string.Concat(lines);
        // Claude Code can show a patch slightly differently from the file (tabs as spaces): never write that back.
        if (change.Original is { } original && Lf(original) != Lf(before)) return (null, Unknown);
        if (change.Original is null && change.Old is { Length: > 0 } old && !Lf(before).Contains(Lf(old).TrimEnd('\n'), StringComparison.Ordinal)) return (null, Unknown);
        // Nothing to check a Write with: spaces in the patch could have been a tab.
        if (change is { Original: null, Old: null } && change.Hunks.Any(h => h.Lines.Any(l => l.StartsWith('-') && l.Contains("  ")))) return (null, Unknown);
        return (before, null);
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        for (int i = 0; i < text.Length;)
        {
            int n = text.IndexOf('\n', i);
            int stop = n < 0 ? text.Length : n + 1;
            lines.Add(text[i..stop]);
            i = stop;
        }
        return lines;
    }

    private static string Bare(string line) => line.EndsWith("\r\n", StringComparison.Ordinal) ? line[..^2] : line.EndsWith('\n') ? line[..^1] : line;
    private static string Lf(string text) => text.Replace("\r\n", "\n");

    /// <summary>UTF-8 (with or without BOM) or UTF-16 with BOM; anything else is left alone.</summary>
    private static (string Text, Encoding Encoding)? Decode(byte[] bytes)
    {
        Encoding e = bytes is [0xEF, 0xBB, 0xBF, ..] ? new UTF8Encoding(true, true)
            : bytes is [0xFF, 0xFE, ..] ? new UnicodeEncoding(false, true, true)
            : bytes is [0xFE, 0xFF, ..] ? new UnicodeEncoding(true, true, true)
            : new UTF8Encoding(false, true);
        try
        {
            var text = e.GetString(bytes.AsSpan(e.GetPreamble().Length));
            return text.Contains('\0') ? null : (text, e);
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static void Recycle(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
}
