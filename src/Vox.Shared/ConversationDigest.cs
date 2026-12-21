using System.Text;
using System.Text.Json.Nodes;

namespace Vox.Shared;

/// <summary>
/// A compact record of the conversation, for when Vox starts a fresh conversation with the model (the old one grew too
/// big through its screenshots, or went cold). Instead of losing everything, the new conversation opens with what was
/// asked, done and answered: the latest requests in full, older ones as one line each. Built locally, without an extra
/// model call, so starting over costs no time.
/// </summary>
public sealed class ConversationDigest
{
    private sealed class Turn
    {
        public DateTime When = DateTime.Now;
        public string? User;
        public readonly List<(string Id, string Text, bool? Ok)> Actions = [];
        public readonly StringBuilder Reply = new();
    }

    public const int MaxTurns = 300;
    /// <summary>Roughly 4 000 tokens: a fraction of one screenshot-heavy conversation.</summary>
    public const int DefaultBudget = 14_000;
    public const int DetailedTurns = 8;

    private static readonly HashSet<string> Quiet =
        ["look_at_screen", "list_windows", "get_ui_elements", "recall", "wait", "computer_use_stop"];

    private readonly object _sync = new();
    private readonly List<Turn> _turns = [];

    public int TurnCount { get { lock (_sync) return _turns.Count; } }

    /// <summary>A new request of the user (starts a new turn).</summary>
    public void User(string text)
    {
        text = Clean(text);
        if (text.Length == 0) return;
        lock (_sync)
        {
            if (_turns.Count > 0 && _turns[^1] is { User: null } open) open.User = text; // actions came before the transcript
            else _turns.Add(new Turn { User = text });
            while (_turns.Count > MaxTurns) _turns.RemoveAt(0);
        }
    }

    /// <summary>A function call of the model.</summary>
    public void Call(string id, string name, JsonObject? args)
    {
        if (Quiet.Contains(name)) return;
        lock (_sync) Current().Actions.Add((id, Describe(name, args), null));
    }

    /// <summary>The result of a call: failed calls are marked.</summary>
    public void Result(string id, JsonObject? response)
    {
        bool ok = response?["ok"] is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;
        lock (_sync)
            for (int t = _turns.Count - 1; t >= 0 && t >= _turns.Count - 3; t--)
            {
                var actions = _turns[t].Actions;
                int i = actions.FindIndex(a => a.Id == id);
                if (i < 0) continue;
                actions[i] = actions[i] with { Ok = ok };
                return;
            }
    }

    /// <summary>What the model answered (appended when a turn has several answers).</summary>
    public void Reply(string text)
    {
        text = Clean(text);
        if (text.Length == 0) return;
        lock (_sync)
        {
            var r = Current().Reply;
            if (r.Length > 0) r.Append(' ');
            r.Append(text);
        }
    }

    private Turn Current()
    {
        if (_turns.Count == 0) _turns.Add(new Turn());
        return _turns[^1];
    }

    /// <summary>
    /// The text that opens the fresh conversation, or null when nothing happened yet. The newest turns come in full
    /// (request, actions, answer); older ones shortened to one line; the oldest are left out when over budget.
    /// </summary>
    public string? Render(int budget = DefaultBudget)
    {
        List<Turn> turns;
        lock (_sync) turns = _turns.Where(t => t.User is not null || t.Reply.Length > 0 || t.Actions.Count > 0).ToList();
        if (turns.Count == 0) return null;
        var blocks = new List<string>();
        int used = 0, left = 0;
        for (int i = turns.Count - 1; i >= 0; i--)
        {
            bool detailed = turns.Count - i <= DetailedTurns;
            var block = detailed ? Detailed(turns[i]) : Short(turns[i]);
            if (used + block.Length > budget && blocks.Count > 0)
            {
                left = i + 1;
                break;
            }
            blocks.Add(block);
            used += block.Length;
        }
        blocks.Reverse();
        var sb = new StringBuilder();
        sb.AppendLine("[Vox] Dit is een vervolg van hetzelfde gesprek. Vox begon een nieuw gesprek omdat het vorige te groot werd (door de schermbeelden) of een tijd stil was; de schermbeelden van toen zijn weg, de rest staat hieronder. Wat er eerder gebeurde, oudste eerst:");
        if (left > 0) sb.AppendLine($"(nog {left} eerdere opdrachten weggelaten)");
        foreach (var b in blocks) sb.AppendLine(b);
        sb.Append("Je krijgt het actuele scherm bij de nieuwe opdracht. Verwijst de gebruiker naar iets van eerder (\"dat\", \"die pagina\", \"nog een keer\", \"terug\"), ga dan uit van het gesprek hierboven. Wat er open staat en wat Vox onthouden heeft, vind je met recall. Voer de nieuwe opdracht hieronder uit.");
        return sb.ToString();
    }

    private static string Detailed(Turn t)
    {
        var sb = new StringBuilder();
        sb.Append("- ").Append(t.When.ToString("HH:mm")).Append(' ');
        sb.Append(t.User is null ? "(vervolg)" : "Gebruiker: " + Cut(t.User, 400));
        if (t.Actions.Count > 0)
        {
            sb.Append("\n  Vox deed: ");
            var shown = t.Actions.Take(12).Select(a => a.Text + (a.Ok == false ? " ✗ mislukt" : ""));
            sb.Append(string.Join("; ", shown));
            if (t.Actions.Count > 12) sb.Append($"; … (+{t.Actions.Count - 12} stappen)");
        }
        if (t.Reply.Length > 0) sb.Append("\n  Vox: ").Append(Cut(t.Reply.ToString(), 500));
        return sb.ToString();
    }

    private static string Short(Turn t)
    {
        var sb = new StringBuilder("- ").Append(t.When.ToString("HH:mm")).Append(' ');
        sb.Append(t.User is null ? "(vervolg)" : "Gebruiker: " + Cut(t.User, 140));
        int failed = t.Actions.Count(a => a.Ok == false);
        if (t.Actions.Count > 0) sb.Append($" [{t.Actions.Count} stappen{(failed > 0 ? $", {failed} mislukt" : "")}]");
        if (t.Reply.Length > 0) sb.Append(" → Vox: ").Append(Cut(t.Reply.ToString(), 160));
        return sb.ToString();
    }

    /// <summary>One short line per call: the tool and its most telling argument.</summary>
    internal static string Describe(string name, JsonObject? args)
    {
        string? Arg(params string[] keys)
        {
            foreach (var k in keys)
                if (args?[k] is JsonValue v && v.ToString() is { Length: > 0 } s) return s;
            return null;
        }
        if (args?["x"] is not null && args["y"] is not null && Arg("name", "text", "title") is null)
            return $"{name} ({args["x"]},{args["y"]})";
        var main = Arg("name", "title", "text", "key", "keys", "query", "goal", "url", "app", "id", "direction", "shape");
        return main is null ? name : $"{name} \"{Cut(main, 80)}\"";
    }

    private static string Clean(string text) => text.Trim().Replace("\r", "").Replace("\n\n", "\n");

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
