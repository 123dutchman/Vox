using System.Text;
using System.Text.Json.Nodes;
using Vox.Core.Claude;

namespace Vox.Core.Tools;

/// <summary>
/// In a project with computer control: Claude keeps the test flows himself. After a change the user agreed to have
/// tested with a flow, he saves the flow, walks through it on the screen and stores the outcome.
/// </summary>
public sealed class FlowTools(Func<string?> folder)
{
    public const string List = "list_flows", Save = "save_flow", Result = "flow_result";
    private const string Passed = "geslaagd", Failed = "mislukt";

    public static bool IsFlowTool(string name) => name is List or Save or Result;

    /// <summary>Something the user should see in the chat (a flow was saved).</summary>
    public event Action<string>? Note;

    public void Register(ToolRegistry r)
    {
        r.Add(new ToolDefinition
        {
            Name = List,
            Description = "Toon de testflows van dit project: naam, soort, stappen, einddoel en laatste uitslag. Raakt het scherm niet aan.",
            Parameters = ToolRegistry.Schema(),
            Display = _ => "testflows bekijken",
            RefreshScreen = false,
            Timeout = TimeSpan.FromSeconds(5),
            Handler = (_, _) => Task.FromResult(ListFlows()),
        });
        var save = ToolRegistry.Schema(
            ("name", "STRING", "Korte naam die zegt wat er getest wordt, bijv. 'Klant toevoegen'.", true),
            ("kind", "STRING", "'happy' (alles hoort goed te gaan) of 'unhappy' (er gaat bewust iets mis en de app moet dat netjes afhandelen).", true),
            ("description", "STRING", "Optioneel: in één zin wat de flow controleert.", false),
            ("goal", "STRING", "Optioneel: het einddoel, wat aan het eind waar moet zijn.", false),
            ("replace", "BOOLEAN", "true om een bestaande flow met deze naam bij te werken.", false));
        ((JsonObject)save["properties"]!)["steps"] = new JsonObject
        {
            ["type"] = "ARRAY",
            ["description"] = "De stappen in volgorde: één klik of invoer per stap, in woorden die een tester begrijpt en die verwijzen naar wat zichtbaar is, nooit naar coördinaten.",
            ["items"] = ToolRegistry.Schema(
                ("action", "STRING", "Wat er gedaan wordt, bijv. \"Klik op de knop 'Opslaan'\".", true),
                ("check", "STRING", "Optioneel: wat daarna op het scherm moet staan.", false)),
        };
        ((JsonArray)save["required"]!).Add("steps");
        r.Add(new ToolDefinition
        {
            Name = Save,
            Description = "Bewaar een testflow bij dit project. De gebruiker ziet hem in Vox bij Flows en kan hem daar bewerken en opnieuw starten. Raakt het scherm niet aan.",
            Parameters = save,
            Display = a => $"testflow “{Str(a, "name")}” opslaan",
            RefreshScreen = false,
            Timeout = TimeSpan.FromSeconds(5),
            Handler = (a, _) => Task.FromResult(SaveFlow(a)),
        });
        r.Add(new ToolDefinition
        {
            Name = Result,
            Description = $"Leg de uitslag vast van een testflow die je net zelf op het scherm hebt doorlopen. Alleen '{Passed}' als je elke controle en het einddoel echt gezien hebt.",
            Parameters = ToolRegistry.Schema(
                ("name", "STRING", "De naam van de flow.", true),
                ("outcome", "STRING", $"'{Passed}' of '{Failed}'.", true)),
            Display = a => $"uitslag van testflow “{Str(a, "name")}”: {Str(a, "outcome")}",
            RefreshScreen = false,
            Timeout = TimeSpan.FromSeconds(5),
            Handler = (a, _) => Task.FromResult(SetResult(a)),
        });
    }

    private const string NoProject = "Er is geen project open.";

    internal ToolResult ListFlows()
    {
        if (folder() is not { } project) return ToolResult.Fail(NoProject);
        var flows = ProjectFlows.Load(project);
        if (flows.Count == 0) return ToolResult.Success("Dit project heeft nog geen testflows.");
        var sb = new StringBuilder();
        foreach (var f in flows)
        {
            sb.Append($"- {f.Name} ({(f.Kind == FlowKind.Happy ? "happy" : "unhappy")}, laatste uitslag: {Outcome(f.LastOutcome)})\n");
            for (int i = 0; i < f.Steps.Count; i++)
                sb.Append($"    {i + 1}. {f.Steps[i].Action}{(f.Steps[i].Check.Length > 0 ? " → " + f.Steps[i].Check : "")}\n");
            if (f.Goal.Length > 0) sb.Append($"    Einddoel: {f.Goal}\n");
        }
        return ToolResult.Success(sb.ToString().TrimEnd());
    }

    internal ToolResult SaveFlow(JsonObject a)
    {
        if (folder() is not { } project) return ToolResult.Fail(NoProject);
        FlowKind kind;
        switch (Str(a, "kind").ToLowerInvariant())
        {
            case "happy": kind = FlowKind.Happy; break;
            case "unhappy": kind = FlowKind.Unhappy; break;
            default: return ToolResult.Fail("Geef bij kind 'happy' of 'unhappy' op.");
        }
        var flow = ProjectFlows.Cleaned(new ProjectFlow
        {
            Name = string.Join(' ', Str(a, "name").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            Kind = kind, Description = Str(a, "description"), Goal = Str(a, "goal"),
            Steps = (a["steps"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new FlowStep { Action = Str(s, "action"), Check = Str(s, "check") }).ToList(),
        });
        if (ProjectFlows.Problem(flow) is { } problem) return ToolResult.Fail(problem);
        bool replace = a["replace"] is JsonValue v && v.TryGetValue<bool>(out var yes) && yes, updated = false, exists = false;
        var error = ProjectFlows.Change(project, flows =>
        {
            int at = Find(flows, flow.Name);
            if (at < 0) { flows.Add(flow); return true; }
            exists = true;
            if (!replace) return false;
            var old = flows[at];
            (flow.Id, flow.Instruction) = (old.Id, old.Instruction);
            if (flow.Description.Length == 0) flow.Description = old.Description;
            if (flow.Goal.Length == 0) flow.Goal = old.Goal;
            flows[at] = flow;
            return updated = true;
        });
        if (error is not null) return ToolResult.Fail("De flow kon niet worden opgeslagen: " + error);
        if (exists && !updated)
            return ToolResult.Fail($"Er is al een flow '{flow.Name}'. Kijk met {List} of die volstaat. Werk hem alleen bij met replace: true als de stappen door de wijziging niet meer kloppen, of kies een andere naam.");
        Note?.Invoke($"Flow {(updated ? "bijgewerkt" : "opgeslagen")}: “{flow.Name}” ({flow.Steps.Count} {(flow.Steps.Count == 1 ? "stap" : "stappen")}). Je vindt hem rechts bij Flows.");
        return ToolResult.Success($"Flow '{flow.Name}' {(updated ? "bijgewerkt" : "opgeslagen")} met {flow.Steps.Count} stappen. Doorloop hem nu op het scherm en leg daarna de uitslag vast met {Result}.");
    }

    internal ToolResult SetResult(JsonObject a)
    {
        if (folder() is not { } project) return ToolResult.Fail(NoProject);
        FlowOutcome outcome;
        switch (Str(a, "outcome").Trim().ToLowerInvariant())
        {
            case Passed: outcome = FlowOutcome.Passed; break;
            case Failed: outcome = FlowOutcome.Failed; break;
            default: return ToolResult.Fail($"Geef bij outcome '{Passed}' of '{Failed}' op.");
        }
        var name = Str(a, "name").Trim();
        bool found = false;
        var error = ProjectFlows.Change(project, flows =>
        {
            if (Find(flows, name) is not (>= 0 and var at)) return false;
            (flows[at].LastOutcome, flows[at].LastRunUtc) = (outcome, DateTime.UtcNow);
            return found = true;
        });
        if (error is not null) return ToolResult.Fail("De uitslag kon niet worden opgeslagen: " + error);
        return found ? ToolResult.Success($"Uitslag vastgelegd: {Outcome(outcome)}.") : ToolResult.Fail($"Er is geen flow '{name}'. Kijk met {List} welke er zijn.");
    }

    private static int Find(List<ProjectFlow> flows, string name) =>
        flows.FindIndex(f => string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase));

    private static string Outcome(FlowOutcome o) => o switch
    {
        FlowOutcome.Passed => Passed, FlowOutcome.Failed => Failed, FlowOutcome.Stopped => "onderbroken", FlowOutcome.Unclear => "onduidelijk", _ => "nog niet doorlopen",
    };

    private static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}
