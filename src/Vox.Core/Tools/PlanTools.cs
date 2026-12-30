using System.Text.Json.Nodes;
using Vox.Core.Claude;

namespace Vox.Core.Tools;

/// <summary>In a project: Claude writes a plan, ticks off its steps and changes it. The user sees it beside the chat.</summary>
public sealed class PlanTools(Func<string?> folder, PlanSync sync)
{
    public const string Make = "make_plan", Step = "plan_step", Edit = "change_plan", Show = "show_plan";
    private const string Doing = "bezig", Done = "klaar", Skipped = "overgeslagen", Open = "open";
    private const int MaxSteps = 40;

    public static bool IsPlanTool(string name) => name is Make or Step or Edit or Show;

    /// <summary>Something the user should see in the chat (there is a new plan).</summary>
    public event Action<string>? Note;

    public void Register(ToolRegistry r)
    {
        static JsonObject With(JsonObject schema, string name, string description, JsonObject item, bool required = false)
        {
            ((JsonObject)schema["properties"]!)[name] = new JsonObject { ["type"] = "ARRAY", ["description"] = description, ["items"] = item };
            if (required) ((JsonArray)schema["required"]!).Add(name);
            return schema;
        }
        void Add(string name, string description, JsonObject parameters, Func<JsonObject, string> display, Func<JsonObject, ToolResult> run) => r.Add(new ToolDefinition
        {
            Name = name, Description = description, Parameters = parameters, Display = display, RefreshScreen = false, Timeout = TimeSpan.FromSeconds(5),
            Handler = (a, _) => Task.FromResult(run(a)),
        });

        Add(Make, "Maak een plan met stappen. De gebruiker ziet het in Vox bij Plan, volgt daar wat klaar is en kan stappen aanpassen of annuleren. Raakt het scherm niet aan.",
            With(ToolRegistry.Schema(
                    ("title", "STRING", "Korte naam van het plan.", true),
                    ("goal", "STRING", "Optioneel: wat er aan het eind bereikt is, in één zin.", false),
                    ("replace", "BOOLEAN", "true om een plan dat nog niet af is te vervangen; alleen als de gebruiker een ander of nieuw plan wil.", false)),
                "steps", "De stappen in volgorde van uitvoeren, elk een afgerond stuk werk.", ToolRegistry.Schema(
                    ("title", "STRING", "Wat er gebeurt, kort en in gewone taal, bijv. 'Exportknop toevoegen'.", true),
                    ("detail", "STRING", "Optioneel: hoe, in welke bestanden, of waaraan je ziet dat het klaar is.", false)), required: true),
            a => $"plan “{Str(a, "title")}” maken", MakePlan);
        Add(Step, "Werk de status van één stap van het plan bij. Het antwoord is het plan zoals het nu is, met wat de gebruiker intussen veranderde.",
            ToolRegistry.Schema(
                ("step", "STRING", "De code van de stap, bijv. 's3'.", true),
                ("status", "STRING", $"'{Doing}' (je begint eraan), '{Done}' (echt af en gecontroleerd), '{Skipped}' (niet nodig of kan niet; geef de reden in note) of '{Open}' (toch nog niet af).", true),
                ("note", "STRING", "Optioneel: resultaat of reden in een paar woorden, voor de gebruiker.", false)),
            a => $"plan: {NameOf(Str(a, "step"))} {Str(a, "status")}", SetStep);
        Add(Edit, "Pas het plan aan terwijl je bezig bent: stappen toevoegen of anders omschrijven als het werk anders blijkt. Stappen annuleren doet alleen de gebruiker.",
            With(With(ToolRegistry.Schema(), "add", "Nieuwe stappen.", ToolRegistry.Schema(
                    ("title", "STRING", "Wat er gebeurt.", true),
                    ("detail", "STRING", "Optionele toelichting.", false),
                    ("after", "STRING", "De code van de stap waar hij na komt; leeg: achteraan.", false))),
                "edit", "Stappen die anders worden.", ToolRegistry.Schema(
                    ("step", "STRING", "De code van de stap.", true),
                    ("title", "STRING", "Nieuwe omschrijving; leeg: blijft zo.", false),
                    ("detail", "STRING", "Nieuwe toelichting; leeg: blijft zo.", false))),
            _ => "plan aanpassen", ChangePlan);
        Add(Show, "Toon het plan van dit project zoals het nu is.", ToolRegistry.Schema(), _ => "plan bekijken", _ => ShowPlan());
    }

    /// <summary>The step as the user knows it: the numbers on screen are not the codes.</summary>
    private string NameOf(string step) =>
        folder() is { } project && ProjectPlans.Load(project).Active?.Step(step) is { } s ? $"“{s.Title}”" : "stap";

    private const string NoProject = "Er is geen project open.", NoPlan = $"Er is nog geen plan. Maak er een met {Make}.";

    internal ToolResult MakePlan(JsonObject a)
    {
        if (folder() is not { } project) return ToolResult.Fail(NoProject);
        var plan = new ProjectPlan { Title = ProjectPlan.OneLine(Str(a, "title")), Goal = Str(a, "goal").Trim() };
        foreach (var s in (a["steps"] as JsonArray ?? []).OfType<JsonObject>())
            if (Str(s, "title").Trim().Length > 0) plan.Add(Str(s, "title"), Str(s, "detail"));
        if (plan.Title.Length == 0) return ToolResult.Fail("Geef het plan een naam (title).");
        if (plan.Steps.Count == 0) return ToolResult.Fail("Geef minstens één stap met een title.");
        if (plan.Steps.Count > MaxSteps) return ToolResult.Fail($"Een plan heeft hoogstens {MaxSteps} stappen; neem kleine stappen samen.");
        bool replace = a["replace"] is JsonValue v && v.TryGetValue<bool>(out var yes) && yes;
        ProjectPlan? busy = null;
        var error = ProjectPlans.Change(project, byUser: false, book =>
        {
            if (!replace && book.Active is { IsFinished: false, Steps.Count: > 0 } open) { busy = open; return false; }
            book.Start(plan);
            return true;
        });
        if (error is not null) return Failed(error);
        if (busy is not null)
        {
            sync.Told(null, busy);
            return ToolResult.Fail($"Er loopt al een plan dat nog niet af is. Hoort dit werk daarbij, voeg dan stappen toe met {Edit}. Wil de gebruiker een ander plan, gebruik dan replace: true; het oude blijft bewaard.\n{busy.Describe()}");
        }
        sync.Told(null, plan);
        Note?.Invoke($"Plan gemaakt: “{plan.Title}” ({Count(plan.Steps.Count)}). Je vindt het rechtsboven bij Plan.");
        return ToolResult.Success($"Het plan staat klaar en de gebruiker ziet het. Vroeg de gebruiker alleen om een plan, voer dan nog niets uit en vraag of je mag beginnen. Vroeg de gebruiker om het werk zelf, begin dan met {plan.Steps[0].Id}.\n{plan.Describe(details: false)}");
    }

    internal ToolResult SetStep(JsonObject a)
    {
        PlanStatus status;
        switch (Str(a, "status").Trim().ToLowerInvariant())
        {
            case Doing: status = PlanStatus.Doing; break;
            case Done: status = PlanStatus.Done; break;
            case Skipped: status = PlanStatus.Skipped; break;
            case Open: status = PlanStatus.Todo; break;
            default: return ToolResult.Fail($"Geef bij status '{Doing}', '{Done}', '{Skipped}' of '{Open}' op.");
        }
        var note = ProjectPlan.OneLine(Str(a, "note"));
        if (status == PlanStatus.Skipped && note.Length == 0) return ToolResult.Fail("Geef in note de reden waarom je deze stap overslaat; de gebruiker ziet die.");
        return Change(plan =>
        {
            if (plan.Step(Str(a, "step")) is not { } step) return $"Er is geen stap '{Str(a, "step")}' in het plan. De gebruiker kan hem hebben verwijderd; voer hem dan niet uit.";
            if (step.Status == PlanStatus.Cancelled) return $"De gebruiker heeft stap {step.Id} geannuleerd. Voer hem niet uit en ga door met de volgende open stap.";
            // One at a time: what was started and never finished is open again.
            if (status == PlanStatus.Doing) foreach (var other in plan.Steps.Where(s => s != step && s.Status == PlanStatus.Doing)) other.Status = PlanStatus.Todo;
            step.Status = status;
            if (note.Length > 0 || status is PlanStatus.Doing or PlanStatus.Todo) step.Note = note;
            return null;
        }, plan =>
        {
            var step = plan.Step(Str(a, "step"))!;
            if (status == PlanStatus.Doing && step.Detail.Length > 0) return $"Stap {step.Id} is begonnen. Toelichting: {step.Detail}";
            if (plan.IsFinished) return "Alle stappen zijn afgehandeld. Rond af met een kort verslag.";
            return plan.Steps.FirstOrDefault(s => s.IsOpen) is { } next && status != PlanStatus.Doing ? $"Bijgewerkt. Volgende open stap: {next.Id}." : "Bijgewerkt.";
        });
    }

    internal ToolResult ChangePlan(JsonObject a)
    {
        var add = (a["add"] as JsonArray ?? []).OfType<JsonObject>().Where(s => Str(s, "title").Trim().Length > 0).ToList();
        var edit = (a["edit"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (add.Count + edit.Count == 0) return ToolResult.Fail("Geef bij add of edit op wat er verandert.");
        return Change(plan =>
        {
            foreach (var s in edit)
            {
                if (plan.Step(Str(s, "step")) is not { } step) return $"Er is geen stap '{Str(s, "step")}' in het plan.";
                if (step.Status == PlanStatus.Cancelled) return $"De gebruiker heeft stap {step.Id} geannuleerd; laat die zoals hij is.";
                if (Str(s, "title").Trim().Length > 0) step.Title = ProjectPlan.OneLine(Str(s, "title"));
                if (Str(s, "detail").Trim().Length > 0) step.Detail = Str(s, "detail").Trim();
            }
            if (plan.Steps.Count + add.Count > MaxSteps) return $"Een plan heeft hoogstens {MaxSteps} stappen.";
            var last = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // two after the same step: in the order given
            foreach (var s in add)
            {
                var after = Str(s, "after").Trim();
                if (after.Length > 0 && plan.Step(after) is null) return $"Er is geen stap '{after}' in het plan.";
                var step = plan.Add(Str(s, "title"), Str(s, "detail"), after.Length == 0 ? null : last.GetValueOrDefault(after, after));
                if (after.Length > 0) last[after] = step.Id;
            }
            return null;
        }, _ => "Het plan is aangepast.");
    }

    internal ToolResult ShowPlan()
    {
        if (folder() is not { } project) return ToolResult.Fail(NoProject);
        if (ProjectPlans.Load(project).Active is not { } plan) return ToolResult.Success(NoPlan);
        sync.Told(plan, plan);
        return ToolResult.Success(plan.Describe());
    }

    /// <param name="change">Changes the plan; returns why it cannot (then nothing is stored).</param>
    private ToolResult Change(Func<ProjectPlan, string?> change, Func<ProjectPlan, string> done)
    {
        if (folder() is not { } project) return ToolResult.Fail(NoProject);
        ProjectPlan? before = null, after = null;
        string? problem = NoPlan;
        var error = ProjectPlans.Change(project, byUser: false, book =>
        {
            if (book.Active is not { } plan) return false;
            before = plan.Copy();
            problem = change(plan);
            if (problem is null) after = plan.Copy();
            return problem is null;
        });
        if (error is not null) return Failed(error);
        if (before is null) return ToolResult.Fail(NoPlan);
        var changes = sync.Told(before, after ?? before);
        var user = changes is null ? "" : $"\nDe gebruiker heeft het plan intussen aangepast: {changes}";
        return problem is not null ? ToolResult.Fail($"{problem}{user}\n{before.Describe(details: false)}")
            : ToolResult.Success($"{done(after!)}{user}\n{after!.Describe(details: changes is not null)}");
    }

    private static ToolResult Failed(string error) => ToolResult.Fail("Het plan kon niet worden opgeslagen: " + error);

    internal static string Count(int steps) => $"{steps} {(steps == 1 ? "stap" : "stappen")}";

    private static string Str(JsonObject o, string key) => ToolRegistry.Str(o, key);
}
