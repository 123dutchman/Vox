using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vox.Shared;

namespace Vox.Core.Claude;

public enum FlowKind { Happy, Unhappy }

public enum FlowOutcome { None, Passed, Failed, Stopped, Unclear }

public sealed class FlowStep
{
    /// <summary>"Wat moet ik doen?"</summary>
    public string Action { get; set; } = "";
    /// <summary>"Moet ik na deze stap iets controleren?" (optional).</summary>
    public string Check { get; set; } = "";
}

/// <summary>A test flow of a project: steps Claude walks through in the running app, with checks and an end goal.</summary>
public sealed class ProjectFlow
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FlowKind Kind { get; set; } = FlowKind.Happy;
    public List<FlowStep> Steps { get; set; } = [];
    /// <summary>"Einddoel" (optional): what must be true when the flow is done.</summary>
    public string Goal { get; set; } = "";
    /// <summary>The instruction Claude last worked the steps out from ("Stappen genereren"), to do it again.</summary>
    public string Instruction { get; set; } = "";
    public DateTime? LastRunUtc { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FlowOutcome LastOutcome { get; set; } = FlowOutcome.None;

    public ProjectFlow Copy() => JsonSerializer.Deserialize<ProjectFlow>(JsonSerializer.Serialize(this))!;
}

/// <summary>
/// The test flows of each project ("happy" and "unhappy" flows), kept by Vox outside the project folder (nothing is
/// added to the user's repository), and the request that lets Claude walk through one.
/// </summary>
public static class ProjectFlows
{
    internal static string? StoreDirOverride { get; set; }
    private static string StoreDir => StoreDirOverride ?? Path.Combine(VoxPaths.AppDataDir, "flows");
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The file of one project: its name plus a hash of the full path, so two folders "app" stay apart.</summary>
    internal static string FileOf(string folder) => Path.Combine(StoreDir, StoreName(folder));

    internal static string StoreName(string folder)
    {
        folder = ClaudeProject.Normalize(folder);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..10].ToLowerInvariant();
        var name = new string(ClaudeProject.Name(folder).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
        return $"{name}-{hash}.json";
    }

    public static List<ProjectFlow> Load(string folder)
    {
        var file = FileOf(folder);
        lock (Sync)
        {
            try { return File.Exists(file) ? JsonSerializer.Deserialize<List<ProjectFlow>>(File.ReadAllText(file), Json) ?? [] : []; }
            catch (Exception ex) { VoxLog.Write("Flows konden niet worden gelezen: " + ex.Message); return []; }
        }
    }

    public static void Save(string folder, IReadOnlyList<ProjectFlow> flows)
    {
        var file = FileOf(folder);
        lock (Sync)
        {
            try { Write(file, flows); }
            catch (Exception ex) { VoxLog.Write("Flows konden niet worden opgeslagen: " + ex.Message); }
        }
    }

    /// <summary>The flows of a project (its folder) were changed by Claude, not in the flows panel. Any thread.</summary>
    public static event Action<string>? Changed;

    /// <summary>Changes the stored flows in one go. Returns what went wrong, or null.</summary>
    /// <param name="change">False: leave everything as it is.</param>
    internal static string? Change(string folder, Func<List<ProjectFlow>, bool> change)
    {
        var file = FileOf(folder);
        lock (Sync)
        {
            try
            {
                // Unreadable: stop here, saving would throw away the flows in it.
                var flows = File.Exists(file) ? JsonSerializer.Deserialize<List<ProjectFlow>>(File.ReadAllText(file), Json) ?? [] : [];
                if (!change(flows)) return null;
                Write(file, flows);
            }
            catch (Exception ex)
            {
                VoxLog.Write("Flows konden niet worden gewijzigd: " + ex.Message);
                return ex.Message;
            }
        }
        Changed?.Invoke(folder);
        return null;
    }

    private static void Write(string file, IReadOnlyList<ProjectFlow> flows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(flows, Json));
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>Why this flow cannot be saved yet (null: it can).</summary>
    public static string? Problem(ProjectFlow f)
    {
        if (string.IsNullOrWhiteSpace(f.Name)) return "Geef de flow een naam.";
        if (!f.Steps.Any(s => !string.IsNullOrWhiteSpace(s.Action))) return "Voeg minstens één stap toe met wat Claude moet doen.";
        return null;
    }

    /// <summary>Steps without an action are left out; text is trimmed.</summary>
    public static ProjectFlow Cleaned(ProjectFlow f)
    {
        var c = f.Copy();
        c.Name = c.Name.Trim();
        c.Description = c.Description.Trim();
        c.Goal = c.Goal.Trim();
        c.Instruction = c.Instruction.Trim();
        c.Steps = c.Steps.Where(s => !string.IsNullOrWhiteSpace(s.Action))
            .Select(s => new FlowStep { Action = s.Action.Trim(), Check = s.Check.Trim() }).ToList();
        return c;
    }

    /// <summary>How a flow request starts (not with "[": Vox's own messages do, and those are not the user's).</summary>
    public const string RequestStart = "Testflow (gestart vanuit Vox):";

    /// <summary>A flow request as the chat shows it: one line instead of the whole instruction.</summary>
    public static string? ShortForm(string request)
    {
        var lines = request.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var name = lines.FirstOrDefault(l => l.StartsWith("Naam: ", StringComparison.Ordinal))?[6..] ?? "?";
        if (request.StartsWith(GenerateStart, StringComparison.Ordinal))
        {
            var what = lines.FirstOrDefault(l => l.StartsWith("Instructie: ", StringComparison.Ordinal))?[12..] ?? "";
            if (what.Length > 80) what = what[..80] + "…";
            return $"▶ Flowstappen uitzoeken voor “{name}”" + (what.Length > 0 ? $": {what}" : "");
        }
        if (!request.StartsWith(RequestStart, StringComparison.Ordinal)) return null;
        var kind = request.Contains(" unhappy flow ", StringComparison.Ordinal) ? "unhappy" : "happy";
        int steps = lines.Count(l => l.Length > 2 && char.IsDigit(l[0]) && l.Contains(". Doe: ", StringComparison.Ordinal));
        return $"▶ Testflow “{name}” ({kind} flow, {steps} {(steps == 1 ? "stap" : "stappen")})";
    }


    /// <summary>A name for a flow from its instruction: the first words, at most about 50 characters.</summary>
    public static string NameFrom(string instruction)
    {
        var text = string.Join(' ', instruction.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return "Nieuwe flow";
        if (text.Length > 50)
        {
            var cut = text.LastIndexOf(' ', 50);
            text = (cut > 20 ? text[..cut] : text[..50]).TrimEnd(',', ';', '.', ' ') + "…";
        }
        return char.ToUpper(text[0]) + text[1..];
    }
    /// <summary>How a request to work out the steps of a flow starts.</summary>
    public const string GenerateStart = "Flowstappen uitzoeken (gestart vanuit Vox):";

    /// <summary>The code block in which Claude hands back the steps it worked out.</summary>
    public const string StepsBlock = "vox-flow";

    /// <summary>
    /// The request to Claude: carry out the user's instruction in the running app, looking at the screen, and write one
    /// step per click or input (in words a tester understands), with checks where something must be seen; hand them
    /// back as JSON in a <see cref="StepsBlock"/> block.
    /// </summary>
    public static string GenerateRequest(ProjectFlow f, string instruction, bool wholeComputer)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{GenerateStart} zoek uit hoe deze flow in de app gaat door hem zelf in de draaiende app uit te voeren, en schrijf daarbij per handeling een teststap.");
        sb.AppendLine($"Naam: {(f.Name.Trim().Length > 0 ? f.Name.Trim() : "(nog zonder naam)")}");
        sb.AppendLine($"Soort: {(f.Kind == FlowKind.Happy ? "happy flow (alles hoort goed te gaan)" : "unhappy flow (er gaat bewust iets mis; de app moet dat netjes afhandelen)")}");
        if (f.Description.Trim().Length > 0) sb.AppendLine($"Beschrijving: {f.Description.Trim()}");
        sb.AppendLine($"Instructie: {instruction.Trim().ReplaceLineEndings(" ")}");
        sb.AppendLine();
        sb.AppendLine("Werkwijze:");
        sb.AppendLine("- Zorg dat de app draait (start hem zo nodig zelf, zoals dat in dit project gaat) en bedien hem met de schermfuncties van Vox: schermbeeld, klikken, typen. Kijk zelf hoe de schermen eruitzien; ga niet uit van de code.");
        if (!wholeComputer)
            sb.AppendLine("- Je mag alleen vensters bedienen van programma's uit de projectmap of die je zelf startte. Lukt het daardoor niet (bijv. omdat de app in een browser draait), zeg dat dan en stop.");
        sb.AppendLine("- Voer de instructie echt uit, handeling voor handeling. Maak voor elke klik of invoer precies één stap, in woorden die een tester begrijpt en die verwijzen naar wat zichtbaar is, nooit naar coördinaten. Bijvoorbeeld: \"Klik op de knop 'Nieuwe template'\" of \"Typ 'Test 123' in het veld 'Naam'\".");
        sb.AppendLine("- Zet bij een stap een controle als de instructie daar iets wil laten nagaan, of als er na die stap iets belangrijks zichtbaar moet zijn. Beschrijf dan wat er op het scherm moet staan. Laat de controle anders leeg.");
        sb.AppendLine("- Gebruik in invoer testwaarden die je later herkent. Verander niets aan de code.");
        sb.AppendLine("- Lukt iets niet, zeg dat dan en geef de stappen tot dat punt.");
        sb.AppendLine($"- Sluit af met precies één codeblok ```{StepsBlock} met JSON in deze vorm: {{\"steps\":[{{\"action\":\"...\",\"check\":\"...\"}}],\"goal\":\"...\"}}. Laat \"check\" leeg als er niets te controleren is. \"goal\" is het einddoel van de hele flow (wat aan het eind waar moet zijn), of leeg.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>The steps (and end goal) Claude worked out, from its reply; null when the reply holds none.</summary>
    public static (List<FlowStep> Steps, string Goal)? ParseGenerated(string reply)
    {
        // The last vox-flow block; otherwise the last json block or bare object that has "steps".
        var blocks = System.Text.RegularExpressions.Regex.Matches(reply, @"```(?<lang>[\w-]*)[ \t]*\r?\n(?<body>.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => (Lang: m.Groups["lang"].Value, Body: m.Groups["body"].Value)).ToList();
        var candidates = blocks.Where(b => b.Lang == StepsBlock).Reverse()
            .Concat(blocks.Where(b => b.Lang is "json" or "").Reverse())
            .Select(b => b.Body).ToList();
        int brace = reply.LastIndexOf("{\"steps\"", StringComparison.Ordinal);
        if (brace >= 0) candidates.Add(reply[brace..]);
        foreach (var text in candidates)
        {
            try
            {
                var start = text.IndexOf('{');
                var end = text.LastIndexOf('}');
                if (start < 0 || end <= start) continue;
                if (System.Text.Json.Nodes.JsonNode.Parse(text[start..(end + 1)]) is not System.Text.Json.Nodes.JsonObject o
                    || o["steps"] is not System.Text.Json.Nodes.JsonArray arr) continue;
                var steps = arr.OfType<System.Text.Json.Nodes.JsonObject>()
                    .Select(s => new FlowStep { Action = Str(s["action"]).Trim(), Check = Str(s["check"]).Trim() })
                    .Where(s => s.Action.Length > 0).ToList();
                if (steps.Count == 0) continue;
                return (steps, Str(o["goal"]).Trim());
            }
            catch (JsonException) { }
        }
        return null;

        static string Str(System.Text.Json.Nodes.JsonNode? n) =>
            n is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    }

    public const string PassedWord = "GESLAAGD";
    public const string FailedWord = "MISLUKT";

    /// <summary>The request to Claude: walk through the flow in the running app and report per step.</summary>
    public static string Request(ProjectFlow f, bool wholeComputer)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{RequestStart} doorloop deze {(f.Kind == FlowKind.Happy ? "happy" : "unhappy")} flow als test van de app in dit project.");
        sb.AppendLine($"Naam: {f.Name}");
        if (f.Description.Length > 0) sb.AppendLine($"Beschrijving: {f.Description}");
        sb.AppendLine(f.Kind == FlowKind.Happy
            ? "Soort: happy flow. Alles hoort goed te gaan: controleer dat de app doet wat hij moet doen."
            : "Soort: unhappy flow. Hier gaat bewust iets mis (bijv. foute of ontbrekende invoer, iets wat niet mag): controleer dat de app dat netjes afhandelt, met een duidelijke melding, zonder crash en zonder dat er iets verkeerds wordt opgeslagen. Dat de fout optreedt is hier dus de bedoeling; mislukt is de flow als de app het níét netjes afhandelt.");
        sb.AppendLine();
        sb.AppendLine("Stappen:");
        for (int i = 0; i < f.Steps.Count; i++)
        {
            sb.AppendLine($"{i + 1}. Doe: {f.Steps[i].Action}");
            if (f.Steps[i].Check.Length > 0) sb.AppendLine($"   Controleer daarna: {f.Steps[i].Check}");
        }
        if (f.Goal.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Einddoel: {f.Goal}");
        }
        sb.AppendLine();
        sb.AppendLine("Werkwijze:");
        sb.AppendLine("- Zorg dat de app draait (start hem zo nodig zelf, zoals dat in dit project gaat) en bedien hem met de schermfuncties van Vox: schermbeeld, klikken, typen. Doe de stappen zoals een gebruiker ze zou doen, via het scherm.");
        if (!wholeComputer)
            sb.AppendLine("- Je mag alleen vensters bedienen van programma's uit de projectmap of die je zelf startte. Lukt een stap daardoor niet (bijv. omdat de app in een browser draait), zeg dat dan en stop.");
        sb.AppendLine("- Volg de stappen in volgorde. Kijk na elke stap met een controle naar het scherm en beoordeel die controle eerlijk; neem niets aan wat je niet ziet.");
        sb.AppendLine("- Verander tijdens de flow niets aan de code: je test alleen. Vind je een fout, ga dan door met de volgende stap als dat kan, of stop als het niet verder kan.");
        sb.AppendLine($"- Sluit af met een kort verslag: per stap ✓ of ✗ met wat je zag, of het einddoel is gehaald, en als laatste regel precies \"Uitslag: {PassedWord}\" of \"Uitslag: {FailedWord}\".");
        return sb.ToString().TrimEnd();
    }

    /// <summary>The outcome in Claude's report (the last "Uitslag" wins).</summary>
    public static FlowOutcome OutcomeOf(string report)
    {
        int passed = report.LastIndexOf(PassedWord, StringComparison.OrdinalIgnoreCase);
        int failed = report.LastIndexOf(FailedWord, StringComparison.OrdinalIgnoreCase);
        if (passed < 0 && failed < 0) return FlowOutcome.Unclear;
        return passed > failed ? FlowOutcome.Passed : FlowOutcome.Failed;
    }
}
