using System.Text;
using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

/// <summary>
/// Goes back in a conversation: a copy of the CLI's own file that stops just before a request. Claude continues in that
/// copy, so the conversation as it was stays whole and can be opened again from the list.
/// </summary>
internal static class ConversationRewind
{
    /// <summary>The id of the copy, in the same folder; null when nothing was asked before this request (then a new conversation will do).</summary>
    /// <param name="file">The CLI's file of conversation <paramref name="id"/>; it is only read.</param>
    /// <param name="request">The uuid of the request to go back to.</param>
    public static string? CopyBefore(string file, string id, string request)
    {
        var kept = new List<string>();
        bool found = false, asked = false;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains("\"type\":\"user\"", StringComparison.Ordinal) && Parse(line) is { } ev && (string?)ev["type"] == "user")
                {
                    if (string.Equals((string?)ev["uuid"], request, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                    asked = true;
                }
                kept.Add(line);
            }
        if (!found) throw new InvalidOperationException("Dit bericht staat niet als eigen vraag in het bewaarde gesprek, bijvoorbeeld omdat je het stuurde terwijl Claude bezig was. Kies een eerder bericht.");
        if (!asked) return null;
        var copy = Guid.NewGuid().ToString();
        var target = Path.Combine(Path.GetDirectoryName(file)!, copy + ".jsonl");
        try
        {
            using var writer = new StreamWriter(target, false, new UTF8Encoding(false)) { NewLine = "\n" };
            foreach (var line in kept) writer.WriteLine(line.Replace("\"" + id + "\"", "\"" + copy + "\"", StringComparison.OrdinalIgnoreCase));
        }
        catch { try { File.Delete(target); } catch { } throw; }
        return copy;
    }

    private static JsonObject? Parse(string line) { try { return JsonNode.Parse(line) as JsonObject; } catch { return null; } }
}
