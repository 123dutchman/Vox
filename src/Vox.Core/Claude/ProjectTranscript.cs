using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

public enum ProjectEntryKind { User, Assistant, Thinking, Tool, Info, Error, Files }

/// <summary>One line of a diff: '+' added, '-' removed, ' ' unchanged (context).</summary>
public sealed record DiffLine(char Kind, string Text);

/// <summary>A file Claude changed in this conversation, with the lines added and removed in total.</summary>
public sealed record ChangedFile(string Path, int Added, int Removed, bool Created, DateTime LastUtc);

/// <summary>A file Claude changed in one turn, with the steps that did it (their diffs show what).</summary>
public sealed record TurnFile(string Path, int Added, int Removed, bool Created, IReadOnlyList<ProjectEntry> Steps);

/// <summary>
/// One entry of the project chat: a request, an answer, a thinking summary, a step with its result, or a note.
/// Tool entries are completed later (Ok, Output, Diff); <see cref="ProjectTranscript.Updated"/> says when.
/// </summary>
public sealed class ProjectEntry
{
    public required string Id { get; init; }
    public required ProjectEntryKind Kind { get; init; }
    public string Text { get; set; } = "";
    /// <summary>For a request: the images the user added.</summary>
    public IReadOnlyList<AttachedImage> Images { get; init; } = [];
    /// <summary>A request in one line, also when it is only an image.</summary>
    public string Title => Text.Length == 0 && Images.Count > 0 ? AttachedImage.Label(Images.Count) : Text;
    /// <summary>Tool name as Claude called it (Bash, Edit, mcp__vox__click_at...).</summary>
    public string? Tool { get; init; }
    /// <summary>What the step does, in one line ("Voert uit: dotnet build").</summary>
    public string? Display { get; init; }
    /// <summary>The full input worth showing: the whole command, the search pattern, the arguments of a Vox function.</summary>
    public string? Detail { get; init; }
    /// <summary>Null while running; true or false once the result is in.</summary>
    public bool? Ok { get; set; }
    /// <summary>The result (command output, error), shortened.</summary>
    public string? Output { get; set; }
    /// <summary>For Edit and Write: the change as diff lines.</summary>
    public IReadOnlyList<DiffLine>? Diff { get; set; }
    public string? FilePath { get; init; }
    public int LinesAdded { get; internal set; }
    public int LinesRemoved { get; internal set; }
    /// <summary>For Edit and Write: what is needed to take the change back (null: not known).</summary>
    internal FileChange? Change { get; set; }
    /// <summary>For the card at the end of a turn: the files that turn changed.</summary>
    public IReadOnlyList<TurnFile>? Files { get; init; }
    /// <summary>For that card: the files that were put back (<see cref="ProjectTranscript.UndoFiles"/>).</summary>
    public IReadOnlyCollection<string> Undone { get; internal set; } = [];
    public DateTime TimeUtc { get; internal set; } = DateTime.UtcNow;
    /// <summary>For a request: its id in Claude's own file, to go back to it (null: not known).</summary>
    public string? Uuid { get; init; }
    /// <summary>For the note above a request that answers a question: that question.</summary>
    internal NextStep? Asked { get; init; }
    /// <summary>For a request: how big the conversation was before it.</summary>
    internal long TokensBefore { get; init; }
    /// <summary>For Edit and Write: this step made the file.</summary>
    internal bool Created { get; set; }
    /// <summary>From the saved conversation (before Vox started this CLI), not live.</summary>
    public bool History { get; init; }
    /// <summary>A note that belongs to a step (the answer to a permission question): it folds away with the steps.</summary>
    public bool AboutStep { get; init; }
}

/// <summary>
/// The whole project conversation for the project chat window, like Claude Code shows it: requests, answers, thinking
/// summaries, every step with its result, diffs of the changed files and compaction notes. Fed with the CLI's
/// stream-json events while it runs, and with the CLI's own conversation file (same message shape) for what came
/// before, so the window shows the full conversation after a restart too. Events come from the CLI's reader thread.
/// </summary>
public sealed class ProjectTranscript
{
    public const int MaxEntries = 3000;
    internal const int MaxOutputChars = 4000;
    internal const int MaxDiffLines = 400;

    private static readonly System.Text.RegularExpressions.Regex Reminder = new("<system-reminder>.*?</system-reminder>", System.Text.RegularExpressions.RegexOptions.Singleline);
    private static readonly System.Text.Json.JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object _sync = new();
    private readonly List<ProjectEntry> _entries = [];
    private readonly Dictionary<string, ProjectEntry> _tools = [];
    private readonly Dictionary<string, ChangedFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _created = [];
    private readonly List<ProjectEntry> _turn = []; // the steps of this turn that changed a file
    // Vox asked Claude to look at the screen once more: the line for it, until Claude does or says more than "klopt".
    private ProjectEntry? _check;
    private readonly List<string> _checkThoughts = [];
    private NextStep? _next;
    private bool _nextHidden;
    private string? _undoNote;
    // What the user went back over, and is still there: files Claude changed, and that commands ran.
    private readonly HashSet<string> _leftBehind = new(StringComparer.OrdinalIgnoreCase);
    private bool _commandsBehind, _tellBehind;
    private DateTime? _at; // when the message now read from the file was written
    private int _number;

    /// <param name="describeVoxTool">Vox's own description of one of its functions (name without prefix, arguments), or null.</param>
    public ProjectTranscript(Func<string, JsonObject, string?>? describeVoxTool = null) => DescribeVoxTool = describeVoxTool;

    public Func<string, JsonObject, string?>? DescribeVoxTool { get; set; }

    /// <summary>The project folder: paths inside it are shown relative to it.</summary>
    public string? Folder { get; private set; }
    /// <summary>The CLI conversation this transcript shows (null: a new one not started yet).</summary>
    public string? ConversationId { get; private set; }
    public long ContextTokens { get; private set; }
    public bool Busy { get; private set; }

    /// <summary>Keep what is needed to take changes back. Off for a conversation that is only read: it can be huge.</summary>
    public bool KeepChanges { get; init; } = true;

    /// <summary>The question Claude ended with, for the buttons; null while he works, after an answer and after <see cref="HideNext"/>.</summary>
    public NextStep? Next { get { lock (_sync) return Busy || _nextHidden ? null : _next; } }

    /// <summary>The user closed the question without an answer.</summary>
    public void HideNext()
    {
        lock (_sync) _nextHidden = true;
        StateChanged?.Invoke();
    }

    public event Action<ProjectEntry>? Added;
    public event Action<ProjectEntry>? Updated;
    /// <summary>Everything changed: another conversation (or project) was loaded; read <see cref="Snapshot"/> again.</summary>
    public event Action? Reset;
    /// <summary>Context size, busy state or the changed files changed.</summary>
    public event Action? StateChanged;

    public IReadOnlyList<ProjectEntry> Snapshot() { lock (_sync) return _entries.ToList(); }

    public IReadOnlyList<ChangedFile> ChangedFiles() { lock (_sync) return _files.Values.OrderByDescending(f => f.LastUtc).ToList(); }

    /// <summary>
    /// Starts showing a conversation: when it is another one than shown now, the transcript empties and fills with what
    /// the conversation file holds. The same conversation again (a restart with --resume) keeps what is shown.
    /// </summary>
    public void Begin(string folder, string? conversationId, string? conversationFile)
    {
        lock (_sync)
        {
            // The same conversation again (a restart with --resume, or a new one that was already shown empty): keep what is shown.
            if (string.Equals(Folder, folder, StringComparison.OrdinalIgnoreCase) && conversationId == ConversationId) return;
            Clear(folder, conversationId);
            if (conversationFile is not null) LoadHistory(conversationFile);
        }
        Reset?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>A new conversation (no history), e.g. after "Nieuw gesprek".</summary>
    public void Restart(string folder)
    {
        lock (_sync) Clear(folder, null);
        Reset?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>The CLI told which conversation this is (system/init of a new one).</summary>
    public void SetConversation(string id) { lock (_sync) ConversationId = id; }

    private void Clear(string folder, string? conversationId)
    {
        _entries.Clear();
        _tools.Clear();
        _files.Clear();
        _turn.Clear();
        _created.Clear();
        EndCheck();
        (_next, _nextHidden, _undoNote) = (null, false, null);
        _leftBehind.Clear();
        _commandsBehind = _tellBehind = false;
        Folder = folder;
        ConversationId = conversationId;
        ContextTokens = 0;
        Busy = false;
    }

    private void LoadHistory(string file)
    {
        try
        {
            // The file grows while the CLI writes: read it shared.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!line.StartsWith('{') || !(line.Contains("\"type\":\"user\"") || line.Contains("\"type\":\"assistant\"") || line.Contains("compact_boundary") || line.Contains("\"queued_command\""))) continue;
                JsonObject? ev;
                try { ev = JsonNode.Parse(line) as JsonObject; } catch { continue; }
                if (ev is null) continue;
                _at = DateTime.TryParse((string?)ev["timestamp"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : _at;
                ApplyCore(ev, history: true, out _);
            }
            CloseTurn(history: true);
            // Only the last part of a very long conversation.
            if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }
        catch (Exception ex) { VoxLog.Write("Projectgesprek kon niet worden gelezen: " + ex.Message); }
        finally { _at = null; }
    }

    /// <summary>A request the user typed or said (shown at once, before the CLI echoes anything).</summary>
    /// <param name="uuid">The id the CLI keeps it under.</param>
    public void UserSaid(string text, string? uuid = null, IReadOnlyList<AttachedImage>? images = null)
    {
        List<(ProjectEntry Entry, bool New)> added = [];
        lock (_sync) AddRequest(added, text.Trim(), history: false, uuid, images ?? []);
        foreach (var (e, _) in added) Added?.Invoke(e);
        SetBusy(true);
    }

    /// <summary>Something Vox itself told Claude (<see cref="VoxMessages"/>): one line, and Claude's open question stays.</summary>
    public void VoxSaid(string text)
    {
        ProjectEntry e;
        lock (_sync) e = AddVoxLine(text, history: false);
        Added?.Invoke(e);
    }

    private ProjectEntry AddVoxLine(string text, bool history)
    {
        EndCheck();
        var line = AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Info, Text = VoxMessages.Line(text), AboutStep = true, History = history });
        if (VoxMessages.IsCheck(text)) _check = line;
        return line;
    }

    private void EndCheck()
    {
        _check = null;
        _checkThoughts.Clear();
    }

    /// <summary>The check became real work or a real answer: what Claude thought before it is shown after all.</summary>
    private void CheckGoesOn(List<(ProjectEntry, bool)> changes, bool history)
    {
        if (_check is null) return;
        foreach (var thought in _checkThoughts)
            changes.Add((AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Thinking, Text = thought, History = history }), true));
        EndCheck();
    }

    /// <summary>A note from Vox itself (e.g. "Onderbroken.").</summary>
    /// <param name="aboutStep">It belongs to the step Claude is taking (<see cref="ProjectEntry.AboutStep"/>).</param>
    public void Note(string text, bool error = false, bool aboutStep = false)
    {
        ProjectEntry e;
        lock (_sync) e = AddCore(new ProjectEntry { Id = NextId(), Kind = error ? ProjectEntryKind.Error : ProjectEntryKind.Info, Text = text, AboutStep = aboutStep });
        Added?.Invoke(e);
    }

    public void SetBusy(bool busy)
    {
        ProjectEntry? card = null;
        lock (_sync)
        {
            if (Busy == busy) return;
            Busy = busy;
            if (!busy) card = CloseTurn(history: false); // stopped without a result
        }
        if (card is not null) Added?.Invoke(card);
        StateChanged?.Invoke();
    }

    /// <summary>A request; the question it answers stays readable above it (the buttons go).</summary>
    private void AddRequest(List<(ProjectEntry, bool)> changes, string text, bool history, string? uuid, IReadOnlyList<AttachedImage> images)
    {
        EndCheck();
        if (_next is { } asked)
            changes.Add((AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Info, Text = "Claude vroeg: " + asked.Question, Asked = asked, History = history }), true));
        (_next, _nextHidden) = (null, false);
        changes.Add((AddCore(UserEntry(text, history, uuid, images)), true));
    }

    /// <summary>The end of a turn: a card with the files it changed, when there are any.</summary>
    private ProjectEntry? CloseTurn(bool history)
    {
        if (_turn.Count == 0) return null;
        var files = _turn.GroupBy(s => s.FilePath!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new TurnFile(g.First().FilePath!, g.Sum(s => s.LinesAdded), g.Sum(s => s.LinesRemoved), _created.Contains(g.First().Id), g.ToList())).ToList();
        _turn.Clear();
        _created.Clear();
        return AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Files, Files = files, History = history });
    }

    /// <summary>
    /// Puts back what a turn changed in its files. A file that changed since is left alone (the result says so), and
    /// Claude hears with the next request what was put back.
    /// </summary>
    /// <param name="remove">For tests: how a file Claude created is removed (default: to the recycle bin).</param>
    public IReadOnlyList<UndoResult> UndoFiles(ProjectEntry card, Action<string>? remove = null)
    {
        var open = (card.Files ?? []).Where(f => !card.Undone.Contains(f.Path)).ToList();
        var results = FileUndo.Undo(open, remove);
        var done = results.Where(r => r.Problem is null).Select(r => r.Path).ToList();
        if (done.Count == 0) return results;
        ProjectEntry note;
        lock (_sync)
        {
            card.Undone = [.. card.Undone, .. done];
            foreach (var f in open.Where(f => done.Contains(f.Path)))
                if (_files.TryGetValue(f.Path, out var total))
                {
                    var left = total with { Added = Math.Max(0, total.Added - f.Added), Removed = Math.Max(0, total.Removed - f.Removed) };
                    if (left is { Added: 0, Removed: 0 }) _files.Remove(f.Path); else _files[f.Path] = left;
                }
            var names = string.Join(", ", done.Select(RelativePath));
            _undoNote = (_undoNote is null ? "" : _undoNote + ", ") + names;
            note = AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Info, Text = "Wijzigingen ongedaan gemaakt in: " + names });
        }
        Updated?.Invoke(card);
        Added?.Invoke(note);
        StateChanged?.Invoke();
        return results;
    }

    // ------------------------------------------------------------------ going back to an earlier request

    /// <summary>The files changed since a request that can still be put back.</summary>
    public IReadOnlyList<TurnFile> ChangedSince(ProjectEntry request)
    {
        lock (_sync)
            return CardsSince(request).SelectMany(c => c.Files!.Where(f => !c.Undone.Contains(f.Path)))
                .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => new TurnFile(g.Key, g.Sum(f => f.Added), g.Sum(f => f.Removed), g.Any(f => f.Created), g.SelectMany(f => f.Steps).ToList())).ToList();
    }

    private List<ProjectEntry> CardsSince(ProjectEntry request)
    {
        int at = _entries.IndexOf(request);
        return at < 0 ? [] : _entries.Skip(at).Where(e => e.Files is not null).ToList();
    }

    /// <summary>
    /// Puts back every file as it was before a request, the last turn first. A file that cannot be put back in one turn
    /// is left alone in the turns before it too. Only <see cref="RewindTo"/> after this tells Claude.
    /// </summary>
    internal IReadOnlyList<UndoResult> UndoSince(ProjectEntry request, Action<string>? remove = null)
    {
        List<ProjectEntry> cards;
        lock (_sync) cards = CardsSince(request);
        var results = new Dictionary<string, UndoResult>(StringComparer.OrdinalIgnoreCase);
        for (int i = cards.Count - 1; i >= 0; i--)
        {
            var card = cards[i];
            var open = card.Files!.Where(f => !card.Undone.Contains(f.Path) && !(results.TryGetValue(f.Path, out var r) && r.Problem is not null)).ToList();
            foreach (var r in FileUndo.Undo(open, remove)) results[r.Path] = r;
            lock (_sync) card.Undone = [.. card.Undone, .. open.Select(f => f.Path).Where(p => results[p].Problem is null)];
        }
        return results.Values.ToList();
    }

    /// <summary>
    /// The conversation is again as it was before a request: that request and all after it go, a question it answered is
    /// open again. Claude hears with the next request which files are not as this conversation left them.
    /// </summary>
    /// <param name="conversationId">The shortened conversation (<see cref="ConversationRewind"/>); null: a new one.</param>
    internal void RewindTo(ProjectEntry request, string? conversationId)
    {
        lock (_sync)
        {
            int at = _entries.IndexOf(request);
            if (at < 0) return;
            var gone = _entries.Skip(at).ToList();
            var asked = at > 0 ? _entries[at - 1].Asked : null;
            if (asked is not null) at--;
            _entries.RemoveRange(at, _entries.Count - at);
            _tools.Clear();
            _turn.Clear();
            _created.Clear();
            EndCheck();
            (_next, _nextHidden) = (asked, false);
            ConversationId = conversationId;
            ContextTokens = request.TokensBefore;
            Busy = false;

            _files.Clear();
            var undone = Undone(_entries);
            foreach (var step in _entries.Where(e => IsFileChange(e) && !undone.Contains(e))) CountChange(step);
            // Put back by the user, and not changed again after that. Claude may have heard it only in what is gone now.
            var back = new List<string>();
            for (int i = 0; i < _entries.Count; i++)
                foreach (var path in _entries[i].Undone)
                    if (!_entries.Skip(i + 1).Any(e => IsFileChange(e) && string.Equals(e.FilePath, path, StringComparison.OrdinalIgnoreCase))) back.Add(RelativePath(path));
            _undoNote = back.Count == 0 ? null : string.Join(", ", back.Distinct(StringComparer.OrdinalIgnoreCase));

            var goneUndone = Undone(gone);
            _leftBehind.UnionWith(gone.Where(e => IsFileChange(e) && !goneUndone.Contains(e)).Select(e => RelativePath(e.FilePath!)));
            _commandsBehind |= gone.Any(e => e.Tool is "Bash" or "PowerShell");
            // Going back again can also take away the request that told Claude: tell it again.
            _tellBehind = _leftBehind.Count > 0 || _commandsBehind;
        }
        Reset?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>The steps whose change was taken back.</summary>
    private static HashSet<ProjectEntry> Undone(IEnumerable<ProjectEntry> entries) =>
        entries.Where(e => e.Files is not null).SelectMany(c => c.Files!.Where(f => c.Undone.Contains(f.Path)).SelectMany(f => f.Steps)).ToHashSet();

    /// <summary>What Claude must know with the next request: files the user put back. Given once.</summary>
    internal string? TakeUndoNote()
    {
        lock (_sync)
        {
            var rewound = !_tellBehind ? null : "<system-reminder>De gebruiker heeft dit gesprek in Vox teruggespoeld. Wat daarna kwam zie je niet meer."
                + (_leftBehind.Count > 0 ? $" Deze bestanden zijn daarin gewijzigd en staan nog zo: {string.Join(", ", _leftBehind)}. Lees ze opnieuw als je ze nodig hebt." : "")
                + (_commandsBehind ? " Er zijn ook opdrachten uitgevoerd die iets veranderd kunnen hebben." : "") + "</system-reminder>";
            _tellBehind = false;
            if (_undoNote is not { } files) return rewound;
            _undoNote = null;
            return rewound + $"<system-reminder>De gebruiker heeft in Vox je eerdere wijzigingen ongedaan gemaakt in: {files}. Die bestanden zijn weer zoals daarvoor (een nieuw bestand is weg). Lees ze opnieuw als je ze nodig hebt en zet de wijzigingen niet uit jezelf terug.</system-reminder>";
        }
    }

    /// <summary>A stream-json event of the CLI.</summary>
    public void Apply(JsonObject ev)
    {
        List<(ProjectEntry Entry, bool New)> changes;
        bool state;
        lock (_sync)
        {
            changes = ApplyCore(ev, history: false, out state);
            if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
        }
        foreach (var (entry, isNew) in changes) (isNew ? Added : Updated)?.Invoke(entry);
        if (state) StateChanged?.Invoke();
    }

    private List<(ProjectEntry, bool)> ApplyCore(JsonObject ev, bool history, out bool state)
    {
        state = false;
        var changes = new List<(ProjectEntry, bool)>();
        if (ev["isSidechain"] is JsonValue side && side.TryGetValue<bool>(out var s) && s) return changes;
        switch ((string?)ev["type"])
        {
            case "assistant":
                if ((string?)ev["message"]?["model"] == "<synthetic>") break;
                if (ClaudeCli.ContextTokens(ev) is > 0 and var tokens) { ContextTokens = tokens; state = true; }
                foreach (var block in (ev["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>())
                    switch ((string?)block["type"])
                    {
                        case "text" when ((string?)block["text"])?.Trim() is { Length: > 0 } raw:
                            var (text, asked) = NextStep.Split(raw);
                            if (asked is not null) { (_next, _nextHidden) = (asked, false); state = true; }
                            if (text.Length == 0) break;
                            if (_check is { } check && VoxMessages.Agrees(text))
                            {
                                check.Text = VoxMessages.CheckedLine;
                                changes.Add((check, false));
                                break;
                            }
                            CheckGoesOn(changes, history);
                            changes.Add((AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Assistant, Text = text, History = history }), true));
                            break;
                        case "thinking" when ((string?)block["thinking"])?.Trim() is { Length: > 0 } thought:
                            if (_check is not null) { _checkThoughts.Add(thought); break; }
                            changes.Add((AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Thinking, Text = thought, History = history }), true));
                            break;
                        case "tool_use" when (string?)block["name"] is "mcp__ccd_turn__wrap_up":
                            // The Claude Code app's own question box: shown the same way here.
                            if (NextStep.FromWrapUp(block["input"] as JsonObject) is { } boxed) { (_next, _nextHidden) = (boxed, false); state = true; }
                            break;
                        case "tool_use" when (string?)block["name"] is "mcp__ccd_turn__update_plan":
                            break; // that app's task list: no step
                        case "tool_use":
                            CheckGoesOn(changes, history);
                            if (ToolEntry(block, history) is { } tool) changes.Add((tool, true));
                            break;
                    }
                break;

            case "user":
                if (ev["isMeta"] is JsonValue meta && meta.TryGetValue<bool>(out var m) && m) break;
                if (ev["isCompactSummary"] is JsonValue sum && sum.TryGetValue<bool>(out var cs) && cs) break; // Claude's own summary, not a request
                var content = ev["message"]?["content"];
                if (content is JsonValue v && v.TryGetValue<string>(out var plain))
                {
                    // Live requests are added by UserSaid already; the CLI repeats them only in its file.
                    if (history && UserText(plain) is { } said)
                        EndOfTurnThenRequest(said);
                    break;
                }
                var blocks = (content as JsonArray ?? []).OfType<JsonObject>().ToList();
                var result = ev["tool_use_result"] ?? ev["toolUseResult"];
                foreach (var block in blocks.Where(b => (string?)b["type"] == "tool_result"))
                    if (ResultOf(block, result) is { } done) { changes.Add((done, false)); state = true; }
                if (history && !blocks.Any(b => (string?)b["type"] == "tool_result"))
                {
                    var typed = UserText(TextOf(content));
                    var images = AttachedImage.In(ev);
                    if (typed is not null || images.Count > 0) EndOfTurnThenRequest(typed ?? "", images);
                }
                break;

                void EndOfTurnThenRequest(string request, IReadOnlyList<AttachedImage>? images = null)
                {
                    if (CloseTurn(history: true) is { } before) changes.Add((before, true));
                    Request(request, images, (string?)ev["uuid"]);
                }

                void Request(string request, IReadOnlyList<AttachedImage>? images, string? uuid)
                {
                    if (VoxMessages.IsOurs(request)) changes.Add((AddVoxLine(request, history: true), true));
                    else AddRequest(changes, request, history: true, uuid, images ?? []);
                }

            case "attachment" when history && ev["attachment"] is JsonObject sent && IsQueuedRequest(sent):
                // It joined the running turn. No uuid: going back to the middle of a turn is not possible.
                var words = UserText(sent["prompt"] is JsonValue pv && pv.TryGetValue<string>(out var whole) ? whole : TextOf(sent["prompt"]));
                var added = AttachedImage.In(ev);
                if (words is not null || added.Count > 0) Request(words ?? "", added, uuid: null);
                break;

            case "system" when (string?)ev["subtype"] == "compact_boundary":
                long before = ev["compact_metadata"]?["pre_tokens"] is JsonValue pre && pre.TryGetValue<long>(out var p) ? p
                    : ev["compactMetadata"]?["preTokens"] is JsonValue pre2 && pre2.TryGetValue<long>(out var p2) ? p2 : 0;
                changes.Add((AddCore(new ProjectEntry
                {
                    Id = NextId(), Kind = ProjectEntryKind.Info, History = history,
                    Text = "Gesprek samengevat om ruimte te maken" + (before > 0 ? $" (was {before / 1000}k tokens)" : "") + ". Wat eerder gebeurde staat nog hierboven; Claude werkt verder met een samenvatting.",
                }), true));
                break;

            case "result" when !history:
                if (ev["is_error"] is JsonValue err && err.TryGetValue<bool>(out var e) && e && (string?)ev["subtype"] != "error_during_execution")
                    changes.Add((AddCore(new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.Error, Text = "Fout: " + ((string?)ev["result"] ?? (string?)ev["subtype"] ?? "onbekend") }), true));
                if (CloseTurn(history: false) is { } card) changes.Add((card, true));
                EndCheck();
                Busy = false;
                state = true;
                break;
        }
        return changes;
    }

    /// <summary>
    /// A request the user sent while Claude worked: the CLI keeps it in its own way. Reports of background tasks and of
    /// other agents are kept like this too.
    /// </summary>
    private static bool IsQueuedRequest(JsonObject sent)
    {
        if ((string?)sent["type"] != "queued_command" || (string?)sent["commandMode"] != "prompt") return false;
        if (sent["isMeta"] is JsonValue meta && meta.TryGetValue<bool>(out var m) && m) return false;
        var from = (string?)sent["origin"]?["kind"];
        return from is null or "human";
    }

    private static string TextOf(JsonNode? blocks) =>
        string.Concat((blocks as JsonArray ?? []).OfType<JsonObject>().Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"] ?? ""));

    /// <summary>What the user wrote, without what the CLI or Vox adds itself (system reminders, interrupt markers).</summary>
    internal static string? UserText(string text)
    {
        var t = Reminder.Replace(text, "").Trim();
        if (t.Length == 0 || t.StartsWith("<", StringComparison.Ordinal)) return null;
        if (t.StartsWith("[Request interrupted", StringComparison.Ordinal)) return null;
        return t;
    }

    private ProjectEntry? ToolEntry(JsonObject use, bool history)
    {
        var id = (string?)use["id"];
        var name = (string?)use["name"] ?? "";
        var input = use["input"] as JsonObject ?? new JsonObject();
        if (id is null) return null;
        string display, detail;
        string? file = null;
        IReadOnlyList<DiffLine>? diff = null;
        const string VoxPrefix = "mcp__" + VoxMcpServer.Name + "__";
        if (name.StartsWith(VoxPrefix, StringComparison.Ordinal))
        {
            var fn = name[VoxPrefix.Length..];
            string? described = null;
            try { described = DescribeVoxTool?.Invoke(fn, input); } catch { }
            display = "Vox: " + (string.IsNullOrWhiteSpace(described) || described == fn ? fn : described);
            detail = input.Count == 0 ? "" : input.ToJsonString();
        }
        else
        {
            display = ClaudeCliLiveConnection.DisplayStep(name, input, Folder ?? "");
            detail = name switch
            {
                "Bash" or "PowerShell" => (string?)input["command"] ?? "",
                "Grep" => $"{(string?)input["pattern"]}{((string?)input["path"] is { } gp ? "  in " + gp : "")}{((string?)input["glob"] is { } gg ? "  (" + gg + ")" : "")}",
                "Glob" => (string?)input["pattern"] ?? "",
                "WebSearch" => (string?)input["query"] ?? "",
                "Read" or "Edit" or "Write" or "NotebookEdit" => "",
                _ => input.Count == 0 ? "" : Shorten(input.ToJsonString(Readable)), // tools of the user's own Claude Code
            };
            if (name is "Edit" or "Write" or "Read" or "NotebookEdit") file = (string?)input["file_path"] ?? (string?)input["notebook_path"];
            // The change as Claude asked for it; replaced by the real patch once the result is in.
            if (name == "Edit") diff = Lines('-', (string?)input["old_string"]).Concat(Lines('+', (string?)input["new_string"])).Take(MaxDiffLines).ToList();
            else if (name == "Write") diff = Lines('+', (string?)input["content"] is { } whole && whole.EndsWith('\n') ? whole[..^1] : (string?)input["content"]).Take(MaxDiffLines).ToList();
        }
        var entry = new ProjectEntry
        {
            Id = id, Kind = ProjectEntryKind.Tool, Tool = name, Display = display, Detail = detail,
            FilePath = file, Diff = diff, History = history,
        };
        _tools[id] = entry;
        return AddCore(entry);
    }

    private ProjectEntry? ResultOf(JsonObject block, JsonNode? structured)
    {
        if ((string?)block["tool_use_id"] is not { } id || !_tools.Remove(id, out var entry)) return null;
        bool failed = block["is_error"] is JsonValue v && v.TryGetValue<bool>(out var e) && e;
        entry.Ok = !failed;
        var text = block["content"] is JsonValue s && s.TryGetValue<string>(out var str) ? str
            : string.Join("\n", (block["content"] as JsonArray ?? []).OfType<JsonObject>().Select(c => (string?)c["type"] == "image" ? "[schermbeeld]" : (string?)c["text"] ?? ""));
        entry.Output = Shorten(text.Trim());
        if (!failed && entry.Tool is "Edit" or "Write" or "NotebookEdit" && entry.FilePath is { } path)
        {
            var patch = (structured?["structuredPatch"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            bool created = (string?)structured?["type"] == "create";
            if (patch.Count > 0)
                entry.Diff = patch.SelectMany(h => (h["lines"] as JsonArray ?? []).Select(l => (string?)l ?? ""))
                    .Where(l => l.Length > 0).Select(l => new DiffLine(l[0] is '+' or '-' ? l[0] : ' ', l.Length > 1 ? l[1..] : "")).Take(MaxDiffLines).ToList();
            // Counted in the whole patch: the diff shown is cut off when it is long.
            var hunks = patch.Select(h => (Start: h["newStart"] is JsonValue n && n.TryGetValue<int>(out var start) ? start : 0,
                Lines: (IReadOnlyList<string>)(h["lines"] as JsonArray ?? []).Select(l => (string?)l ?? "").ToList())).ToList();
            int Count(char kind) => hunks.Count > 0 ? hunks.Sum(h => h.Lines.Count(l => l.StartsWith(kind))) : entry.Diff?.Count(d => d.Kind == kind) ?? 0;
            int added = Count('+'), removed = Count('-');
            if (created && (string?)structured?["content"] is { } c) added = Lines('+', c.EndsWith('\n') ? c[..^1] : c).Count();
            (entry.LinesAdded, entry.LinesRemoved) = (added, removed);
            if (KeepChanges && hunks.All(h => h.Start > 0 || h.Lines.All(l => l.StartsWith('-'))))
                entry.Change = new FileChange(hunks, created, (string?)structured?["content"], (string?)structured?["originalFile"], (string?)structured?["oldString"], (string?)structured?["newString"]);
            _turn.Add(entry);
            if (created) _created.Add(entry.Id);
            entry.Created = created;
            entry.Output = $"+{added} −{removed}" + (created ? " (nieuw bestand)" : "");
            CountChange(entry);
        }
        return entry;
    }

    private void CountChange(ProjectEntry step)
    {
        var path = step.FilePath!;
        _files[path] = _files.TryGetValue(path, out var known)
            ? known with { Added = known.Added + step.LinesAdded, Removed = known.Removed + step.LinesRemoved, LastUtc = step.TimeUtc }
            : new ChangedFile(path, step.LinesAdded, step.LinesRemoved, step.Created, step.TimeUtc);
    }

    private static bool IsFileChange(ProjectEntry e) => e is { Ok: true, FilePath: not null, Tool: "Edit" or "Write" or "NotebookEdit" };

    /// <summary>A path as the chat shows it: relative inside the project folder, full outside it.</summary>
    public string RelativePath(string path)
    {
        var folder = Folder;
        try
        {
            if (folder is not null && ClaudePermissions.IsInside(Path.GetFullPath(path), folder))
                return Path.GetRelativePath(ClaudeProject.LongPath(Path.GetFullPath(folder)), ClaudeProject.LongPath(Path.GetFullPath(path)));
        }
        catch { }
        return path;
    }

    private static IEnumerable<DiffLine> Lines(char kind, string? text) =>
        string.IsNullOrEmpty(text) ? [] : text.Replace("\r\n", "\n").Split('\n').Select(l => new DiffLine(kind, l));

    internal static string Shorten(string text) => text.Length <= MaxOutputChars ? text : text[..MaxOutputChars] + $"\n… ({text.Length - MaxOutputChars} tekens meer)";


    /// <summary>A request of the user; a test flow shows as one line, with the whole request as detail.</summary>
    private ProjectEntry UserEntry(string text, bool history, string? uuid, IReadOnlyList<AttachedImage> images) => ProjectFlows.ShortForm(text) is { } flow
        ? new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.User, Text = flow, Detail = text, History = history, Uuid = uuid, TokensBefore = ContextTokens }
        : new ProjectEntry { Id = NextId(), Kind = ProjectEntryKind.User, Text = text, Images = images, History = history, Uuid = uuid, TokensBefore = ContextTokens };
    private ProjectEntry AddCore(ProjectEntry e)
    {
        if (e.History && _at is { } at) e.TimeUtc = at;
        _entries.Add(e);
        return e;
    }

    private string NextId() => "e" + Interlocked.Increment(ref _number);
}
