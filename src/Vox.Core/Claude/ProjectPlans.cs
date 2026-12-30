using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vox.Core.Claude;

/// <summary>Skipped: Claude left it out, with a reason. Cancelled: the user took it out.</summary>
public enum PlanStatus { Todo, Doing, Done, Skipped, Cancelled }

public sealed class PlanStep
{
    /// <summary>"s3": stays the same when steps move, so Claude and the user always mean the same step.</summary>
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>What it takes, or how to see that it is done (optional).</summary>
    public string Detail { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PlanStatus Status { get; set; }
    /// <summary>Claude's result or reason, in a few words (optional).</summary>
    public string Note { get; set; } = "";

    [JsonIgnore] public bool IsOpen => Status is PlanStatus.Todo or PlanStatus.Doing;
}

/// <summary>A plan of a project: steps Claude works through and ticks off, and the user can change at any time.</summary>
public sealed class ProjectPlan
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Goal { get; set; } = "";
    public List<PlanStep> Steps { get; set; } = [];
    public int LastNumber { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore] public bool IsFinished => Steps.Count > 0 && !Steps.Any(s => s.IsOpen);
    [JsonIgnore] public int DoneCount => Steps.Count(s => s.Status == PlanStatus.Done);
    /// <summary>The steps that count: not those taken out.</summary>
    [JsonIgnore] public int TotalCount => Steps.Count(s => s.Status is not (PlanStatus.Cancelled or PlanStatus.Skipped));

    public PlanStep? Step(string id) => Steps.FirstOrDefault(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <param name="after">The id of the step it comes after; null: at the end.</param>
    public PlanStep Add(string title, string detail = "", string? after = null)
    {
        var step = new PlanStep { Id = "s" + ++LastNumber, Title = OneLine(title), Detail = detail.Trim() };
        int at = after is null || Step(after) is not { } before ? Steps.Count : Steps.IndexOf(before) + 1;
        Steps.Insert(at, step);
        return step;
    }

    public ProjectPlan Copy() => JsonSerializer.Deserialize<ProjectPlan>(JsonSerializer.Serialize(this))!;

    internal static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The plan as Claude reads it.</summary>
    internal string Describe(bool details = true)
    {
        var sb = new StringBuilder($"Plan: {Title}\n");
        if (details && Goal.Length > 0) sb.Append($"Doel: {Goal}\n");
        foreach (var s in Steps)
        {
            sb.Append($"- {s.Id} [{Word(s.Status)}] {s.Title}");
            if (details && s.Detail.Length > 0 && s.IsOpen) sb.Append(": " + s.Detail.ReplaceLineEndings(" "));
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    internal static string Word(PlanStatus s) => s switch
    {
        PlanStatus.Doing => "bezig", PlanStatus.Done => "klaar", PlanStatus.Skipped => "overgeslagen", PlanStatus.Cancelled => "geannuleerd door de gebruiker", _ => "open",
    };
}

/// <summary>The plans of one project: the one worked on now, and earlier ones.</summary>
public sealed class PlanBook
{
    public string? ActiveId { get; set; }
    public List<ProjectPlan> Plans { get; set; } = [];

    [JsonIgnore] public ProjectPlan? Active => Plans.FirstOrDefault(p => p.Id == ActiveId);

    /// <summary>A new plan becomes the current one; the one before it stays among the earlier ones.</summary>
    public void Start(ProjectPlan plan)
    {
        if (Active is { Steps.Count: 0 } empty) Plans.Remove(empty);
        Plans.Add(plan);
        ActiveId = plan.Id;
        foreach (var old in Plans.Where(p => p != plan).OrderByDescending(p => p.UpdatedUtc).Skip(ProjectPlans.MaxPlans - 1).ToList()) Plans.Remove(old);
    }
}

/// <summary>The plans of each project, kept by Vox outside the project folder, like the flows.</summary>
public static class ProjectPlans
{
    internal const int MaxPlans = 20;
    internal static string? StoreDirOverride { get; set; }
    private static string StoreDir => StoreDirOverride ?? Path.Combine(VoxPaths.AppDataDir, "plans");
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static string FileOf(string folder) => Path.Combine(StoreDir, ProjectFlows.StoreName(folder));

    /// <summary>The plans of this project (folder) changed; true: by the user, false: by Claude. Any thread.</summary>
    public static event Action<string, bool>? Changed;

    public static PlanBook Load(string folder)
    {
        lock (Sync)
        {
            try { return Read(FileOf(folder)); }
            catch (Exception ex) { VoxLog.Write("Plannen konden niet worden gelezen: " + ex.Message); return new(); }
        }
    }

    /// <summary>
    /// Changes the plans in one go: the user and Claude can both be at it, so each change starts from what is stored.
    /// Returns what went wrong, or null.
    /// </summary>
    /// <param name="change">False: leave everything as it is.</param>
    public static string? Change(string folder, bool byUser, Func<PlanBook, bool> change)
    {
        lock (Sync)
        {
            try
            {
                var file = FileOf(folder);
                var book = Read(file); // unreadable: stop here, saving would throw away the plans in it
                if (!change(book)) return null;
                if (book.Active is { } active) active.UpdatedUtc = DateTime.UtcNow;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(book, Json));
                File.Move(tmp, file, overwrite: true);
            }
            catch (Exception ex)
            {
                VoxLog.Write("Plan kon niet worden gewijzigd: " + ex.Message);
                return ex.Message;
            }
        }
        Changed?.Invoke(folder, byUser);
        return null;
    }

    private static PlanBook Read(string file) => File.Exists(file) ? JsonSerializer.Deserialize<PlanBook>(File.ReadAllText(file), Json) ?? new() : new();
}
