namespace Vox.Core.Claude;

/// <summary>
/// Keeps Claude's idea of the plan equal to the user's: remembers the plan as Claude last saw it, and says what the
/// user changed since. It compares, so a step cancelled and put back again is no news.
/// </summary>
public sealed class PlanSync(Func<string?> folder)
{
    private readonly object _sync = new();
    private ProjectPlan? _known;

    private ProjectPlan? Active() => folder() is { } project ? ProjectPlans.Load(project).Active : null;

    /// <summary>The next request tells Claude the whole plan again.</summary>
    public void Forget() { lock (_sync) _known = null; }

    /// <summary>What goes with a request of the user; null: Claude knows it all.</summary>
    /// <param name="fresh">Claude may not know the plan: just started, or his conversation was summarised.</param>
    internal string? ForRequest(bool fresh)
    {
        lock (_sync)
        {
            if (fresh) _known = null;
            var plan = Active();
            if (plan is null)
            {
                bool had = _known is { IsFinished: false };
                _known = null;
                return had ? "De gebruiker heeft het plan weggehaald. Werk er niet meer aan." : null;
            }
            if (_known?.Id != plan.Id)
            {
                _known = plan;
                return plan.IsFinished || plan.Steps.Count == 0 ? null
                    : "In dit project loopt dit plan. De gebruiker ziet het in Vox en kan het aanpassen; dit is de stand van nu. Ga er alleen mee verder als de vraag van de gebruiker daarover gaat.\n" + plan.Describe();
            }
            return Changes(plan) is { } changes ? $"De gebruiker heeft het plan aangepast: {changes}\nHoud je aan de stand van nu:\n{plan.Describe()}" : null;
        }
    }

    /// <summary>What the user changed while Claude is working, to tell him right away; null: nothing.</summary>
    internal string? WhileBusy()
    {
        lock (_sync)
        {
            // A plan he does not know yet comes with the next request.
            if (_known is null || Active() is not { } plan || plan.Id != _known.Id || Changes(plan) is not { } changes) return null;
            return $"{changes}\nHoud je bij de rest van je werk aan de stand van nu. Ben je bezig met een stap die geannuleerd of verwijderd is, stop daar dan mee, laat staan wat er al is, en ga door met de volgende open stap. Antwoord niet apart op dit bericht.\n{plan.Describe()}";
        }
    }

    /// <summary>Claude gets the plan as the answer to a function: what the user changed before that, or null.</summary>
    /// <param name="before">The plan just before Claude's own change.</param>
    internal string? Told(ProjectPlan? before, ProjectPlan after)
    {
        lock (_sync)
        {
            var changes = before is not null && _known?.Id == before.Id ? Changes(before) : null;
            _known = after.Copy();
            return changes;
        }
    }

    /// <summary>What is different from what Claude knows; from now on he knows it.</summary>
    private string? Changes(ProjectPlan now)
    {
        var parts = Differences(_known!, now);
        _known = now.Copy();
        return parts.Count == 0 ? null : string.Join("; ", parts) + ".";
    }

    internal static List<string> Differences(ProjectPlan was, ProjectPlan now)
    {
        var parts = new List<string>();
        if (was.Title != now.Title) parts.Add($"het plan heet nu “{now.Title}”");
        if (was.Goal != now.Goal) parts.Add("het doel is aangepast");
        foreach (var s in now.Steps)
        {
            if (was.Step(s.Id) is not { } old)
            {
                if (s.Status != PlanStatus.Cancelled) parts.Add($"stap “{s.Title}” toegevoegd");
                continue;
            }
            if (s.Status != old.Status)
                parts.Add($"stap “{old.Title}” " + s.Status switch
                {
                    PlanStatus.Cancelled => "geannuleerd", PlanStatus.Done => "afgevinkt", PlanStatus.Skipped => "overgeslagen", PlanStatus.Doing => "begonnen", _ => "weer opengezet",
                });
            if (s.Title != old.Title) parts.Add($"stap “{old.Title}” is nu “{s.Title}”");
            else if (s.Detail != old.Detail) parts.Add($"toelichting van stap “{s.Title}” aangepast");
        }
        parts.AddRange(was.Steps.Where(s => now.Step(s.Id) is null).Select(s => $"stap “{s.Title}” verwijderd"));
        var both = was.Steps.Select(s => s.Id).Where(id => now.Step(id) is not null);
        if (!both.SequenceEqual(now.Steps.Select(s => s.Id).Where(id => was.Step(id) is not null))) parts.Add("de volgorde is veranderd");
        return parts;
    }
}
