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
    /// <summary>When the status last changed; going back in the conversation needs it.</summary>
    public DateTime StatusUtc { get; set; }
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

/// <summary>The plans of one conversation: the one worked on now, and earlier ones.</summary>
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

/// <summary>Where a plan belongs: a conversation of a project. Null: a new conversation Claude has not started yet.</summary>
public sealed record PlanPlace(string Folder, string? Conversation)
{
    internal string Key => Conversation ?? "";
}

/// <summary>
/// The plans of each conversation, kept by Vox outside the project folder: one file per project, like the flows.
/// </summary>
public static class ProjectPlans
{
    internal const int MaxPlans = 20, MaxConversations = 200;
    internal static string? StoreDirOverride { get; set; }
    private static string StoreDir => StoreDirOverride ?? Path.Combine(VoxPaths.AppDataDir, "plans");
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed class Store
    {
        public Dictionary<string, PlanBook> Conversations { get; set; } = [];
        /// <summary>Plans without a conversation: made in a chat that never started, or by Vox 0.4.0, which kept them per project.</summary>
        public List<ProjectPlan> Loose { get; set; } = [];
        /// <summary>Only in a file of Vox 0.4.0.</summary>
        public List<ProjectPlan>? Plans { get; set; }

        public PlanBook Of(string key) => Conversations.TryGetValue(key, out var book) ? book : Conversations[key] = new();
    }

    internal static string FileOf(string folder) => Path.Combine(StoreDir, ProjectFlows.StoreName(folder));

    /// <summary>Plans of this project (folder) changed; true: by the user, false: by Claude or Vox. Any thread.</summary>
    public static event Action<string, bool>? Changed;

    public static PlanBook Load(PlanPlace place) => Get(place.Folder, s => s.Of(place.Key)) ?? new();

    /// <summary>Plans of the project that belong to no conversation.</summary>
    public static IReadOnlyList<ProjectPlan> Loose(string folder) => Get(folder, s => s.Loose) ?? [];

    private static T? Get<T>(string folder, Func<Store, T> get) where T : class
    {
        lock (Sync)
        {
            try { return get(Read(FileOf(folder))); }
            catch (Exception ex) { VoxLog.Write("Plannen konden niet worden gelezen: " + ex.Message); return null; }
        }
    }

    /// <summary>
    /// Changes the plans of a conversation in one go: the user and Claude can both be at it, so each change starts from
    /// what is stored. Returns what went wrong, or null.
    /// </summary>
    /// <param name="change">False: leave everything as it is.</param>
    public static string? Change(PlanPlace place, bool byUser, Func<PlanBook, bool> change) => Update(place.Folder, byUser, store =>
    {
        var book = store.Of(place.Key);
        var was = book.Active is { } before ? before.Steps.ToDictionary(s => s, s => s.Status) : [];
        if (!change(book)) return false;
        if (book.Active is not { } active) return true;
        active.UpdatedUtc = DateTime.UtcNow;
        foreach (var step in active.Steps)
            if (!was.TryGetValue(step, out var old) || old != step.Status) step.StatusUtc = active.UpdatedUtc;
        return true;
    });

    /// <summary>The user takes a plan without a conversation into this one.</summary>
    public static string? Adopt(PlanPlace place, string planId) => Update(place.Folder, byUser: true, store =>
    {
        if (store.Loose.FirstOrDefault(p => p.Id == planId) is not { } plan) return false;
        store.Loose.Remove(plan);
        store.Of(place.Key).Start(plan);
        return true;
    });

    /// <summary>The conversation goes on under another id: a new one got its first, or a copy its own.</summary>
    internal static void Rename(string folder, string? from, string to) => Update(folder, byUser: false, store =>
    {
        if ((from ?? "") == to || !store.Conversations.Remove(from ?? "", out var book) || book.Plans.Count == 0) return false;
        var target = store.Of(to);
        var active = book.ActiveId ?? target.ActiveId;
        target.Plans.AddRange(book.Plans);
        target.ActiveId = active;
        return true;
    });

    /// <summary>The user leaves a new conversation that never started: the next new one begins without its plan.</summary>
    internal static void LeaveNew(string folder) => Update(folder, byUser: false, store =>
    {
        if (!store.Conversations.Remove("", out var book)) return false;
        store.Loose.AddRange(book.Plans.Where(p => p.Steps.Count > 0));
        return book.Plans.Count > 0;
    });

    /// <summary>
    /// The user went back to just before a request. The conversation that goes on from there gets the plan it had then,
    /// if it was already there; the one gone back from keeps its own.
    /// </summary>
    /// <param name="undone">What Claude did in files since is taken back: the steps done since are open again.</param>
    internal static void Rewind(string folder, string from, string? to, DateTime requestUtc, bool undone) => Update(folder, byUser: false, store =>
    {
        if (store.Of(from).Active is not { } plan || plan.CreatedUtc >= requestUtc) return false;
        var copy = plan.Copy();
        copy.Id = Guid.NewGuid().ToString("N");
        foreach (var step in copy.Steps.Where(s => s.StatusUtc >= requestUtc && s.Status is PlanStatus.Doing or PlanStatus.Done))
            if (undone || step.Status == PlanStatus.Doing) (step.Status, step.Note) = (PlanStatus.Todo, "");
        store.Of(to ?? "").Start(copy);
        return true;
    });

    private static string? Update(string folder, bool byUser, Func<Store, bool> change)
    {
        lock (Sync)
        {
            try
            {
                var file = FileOf(folder);
                var store = Read(file); // unreadable: stop here, saving would throw away the plans in it
                if (!change(store)) return null;
                foreach (var key in store.Conversations.Where(b => b.Value.Plans.Count == 0).Select(b => b.Key).ToList()) store.Conversations.Remove(key);
                foreach (var old in store.Conversations.OrderByDescending(b => b.Value.Plans.Max(p => p.UpdatedUtc)).Skip(MaxConversations).Select(b => b.Key).ToList()) store.Conversations.Remove(old);
                store.Loose = [.. store.Loose.OrderByDescending(p => p.UpdatedUtc).Take(MaxPlans)];
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(store, Json));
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

    private static Store Read(string file)
    {
        var store = File.Exists(file) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(file), Json) ?? new() : new();
        if (store.Plans is { } old) store.Loose.AddRange(old);
        store.Plans = null;
        return store;
    }
}
