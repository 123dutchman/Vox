using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

/// <summary>
/// Claude through the official Claude CLI (Claude Code) with the user's own Claude subscription: one
/// "claude -p" process per conversation, with stream-json in and out. The process is shielded from the user's own
/// Claude Code setup: no settings, plugins, hooks, skills or MCP servers of theirs, no built-in tools (only web search
/// when allowed), Vox's own system prompt and an empty working folder. Vox's functions come in through
/// <see cref="VoxMcpServer"/>.
/// </summary>
/// <remarks>Personal use only: Anthropic does not allow third-party apps to offer claude.ai sign-in to others.</remarks>
public sealed class ClaudeCli : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _promptFile;
    private readonly string _mcpFile;
    private readonly object _write = new();
    private volatile bool _disposed;

    /// <summary>Every JSON line the CLI writes (system, assistant, user, result).</summary>
    public event Action<JsonObject>? Event;
    /// <summary>The process stopped (with its last error output).</summary>
    public event Action<string>? Exited;

    public bool HasExited => _disposed || _process.HasExited;

    /// <summary>Vox's working folder for the CLI: empty, so no CLAUDE.md or project settings are found.</summary>
    public static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vox", "claude");

    /// <summary>The Claude CLI: the native installer's exe, or claude.exe on PATH.</summary>
    public static string? FindClaude()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string> { Path.Combine(home, ".local", "bin", "claude.exe") };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>The arguments that shield the CLI and connect it to Vox's tools; with a project, those of the projectmodus.</summary>
    internal static List<string> Arguments(string model, string promptFile, string mcpFile, bool webSearch, string effort, ClaudeProjectOptions? project = null) =>
        project is null ? Shielded(model, promptFile, mcpFile, webSearch, effort) : InProject(model, promptFile, mcpFile, webSearch, project);

    private static List<string> Shielded(string model, string promptFile, string mcpFile, bool webSearch, string effort) =>
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
        "--model", model, "--effort", effort,
        // No built-in tools (files, shell, agents...): only Vox's functions, plus web search when allowed.
        "--tools", webSearch ? "WebSearch" : "",
        "--permission-mode", "dontAsk", "--allowedTools", webSearch ? $"mcp__{VoxMcpServer.Name} WebSearch" : $"mcp__{VoxMcpServer.Name}",
        // None of the user's own settings, hooks, plugins, skills or MCP servers.
        "--setting-sources", "", "--strict-mcp-config", "--mcp-config", mcpFile, "--disable-slash-commands",
        "--no-session-persistence", "--system-prompt-file", promptFile,
    ];

    /// <summary>
    /// Projectmodus: Claude Code in the project folder with its own file and terminal tools, the project's CLAUDE.md and
    /// settings, and the conversation kept for next time. Still none of the user's own settings, plugins, hooks or MCP
    /// servers, and no MCP servers of the project: only Vox's. Edits inside the folder and the safe commands go without
    /// asking; whatever the CLI would ask the user comes to Vox (<see cref="ClaudePermissions"/>).
    /// </summary>
    private static List<string> InProject(string model, string promptFile, string mcpFile, bool webSearch, ClaudeProjectOptions p)
    {
        var args = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--model", model, "--effort", p.Effort,
            "--tools", webSearch ? "Read,Edit,Write,Glob,Grep,Bash,WebSearch" : "Read,Edit,Write,Glob,Grep,Bash",
            // What the CLI would ask comes to Vox as a control_request (can_use_tool) and goes to the popup.
            "--permission-mode", p.Auto ? "auto" : "acceptEdits", "--permission-prompt-tool", "stdio",
            "--allowedTools", $"mcp__{VoxMcpServer.Name}",
        };
        if (webSearch) args.Add("WebSearch");
        if (p.AllowSafeCommands) args.AddRange(ClaudeProject.SafeCommandRules);
        args.AddRange(
        [
            "--setting-sources", "project",
            // Deleting and git commands that throw work away: always a question, also inside the folder.
            "--settings", ClaudeProject.SettingsJson(p.Folder, p.Auto),
            "--strict-mcp-config", "--mcp-config", mcpFile, "--disable-slash-commands",
            // Vox's instructions after those of Claude Code, also when a kept conversation continues.
            "--append-system-prompt-file", promptFile, "--system-prompt-snapshot", "off",
        ]);
        if (p.ResumeId is { Length: > 0 } id) args.AddRange(["--resume", id]);
        // The CLI refuses a conversation of another account or organisation unless it goes on in a copy. Vox asks the user first.
        if (p.Fork && p.ResumeId is { Length: > 0 }) args.Add("--fork-session");
        return args;
    }

    private ClaudeCli(Process process, string promptFile, string mcpFile)
    {
        _process = process;
        _promptFile = promptFile;
        _mcpFile = mcpFile;
    }

    /// <param name="account">The Claude account (<see cref="ClaudeAccounts"/>); empty = the CLI's own sign-in.</param>
    /// <param name="project">Projectmodus: work in this folder (null: shielded, in Vox's empty folder).</param>
    public static ClaudeCli Start(string model, string systemPrompt, VoxMcpServer mcp, bool webSearch, string? account = null, string effort = "low", ClaudeProjectOptions? project = null)
    {
        var exe = FindClaude() ?? throw new InvalidOperationException(
            "De Claude-CLI is niet gevonden. Installeer Claude Code (claude.com/claude-code) en log in met: claude auth login");
        Directory.CreateDirectory(Home);
        var id = Guid.NewGuid().ToString("N");
        var promptFile = Path.Combine(Home, $"prompt-{id}.txt");
        var mcpFile = Path.Combine(Home, $"mcp-{id}.json");
        File.WriteAllText(promptFile, systemPrompt, new UTF8Encoding(false));
        File.WriteAllText(mcpFile, mcp.ConfigJson(), new UTF8Encoding(false));
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = project?.Folder ?? Home,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in Arguments(model, promptFile, mcpFile, webSearch, effort, project)) psi.ArgumentList.Add(a);
        ClaudeAccounts.Apply(psi.Environment, account);
        // Working on Vox itself: a Vox that Claude starts to test gets its own settings, logs and memory.
        if (project is not null && ClaudeProject.IsVoxItself(project.Folder)) psi.Environment[VoxPaths.DataDirVariable] = ClaudeProject.TestVoxDataDir;
        // Projectmodus: the CLI compacts the conversation at this size instead of near the full million tokens.
        if (project is not null) psi.Environment["CLAUDE_CODE_AUTO_COMPACT_WINDOW"] = ClaudeProject.CompactWindowTokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var process = Process.Start(psi) ?? throw new InvalidOperationException("De Claude-CLI startte niet.");
        var cli = new ClaudeCli(process, promptFile, mcpFile);
        _ = Task.Run(cli.ReadAsync);
        return cli;
    }

    /// <summary>
    /// The environment of the CLI: the subscription sign-in, never an API key (that would bill the API instead), and
    /// none of the variables of a Claude Code session Vox may have been started from.
    /// </summary>
    internal static void Shield(IDictionary<string, string?> env)
    {
        foreach (var key in env.Keys.ToList())
            if (key.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || key.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase))
                env.Remove(key);
    }

    /// <summary>Checks the sign-in of the CLI without spending anything; null when signed in, otherwise what to do.</summary>
    public static async Task<string?> SignInProblemAsync(string? account, CancellationToken ct)
    {
        if (FindClaude() is null) return "De Claude-CLI is niet gevonden. Installeer Claude Code (claude.com/claude-code) en log in met: claude auth login";
        if (!ClaudeAccounts.Exists(account)) return "Het gekozen Claude-account bestaat niet meer. Kies een ander account in de instellingen (tabblad AI-modellen).";
        var status = await ClaudeAccounts.StatusAsync(account, ct).ConfigureAwait(false);
        if (status.LoggedIn)
            return status.ApiKey ? "De Claude-CLI is ingelogd met een API-sleutel, niet met een abonnement." : null;
        return string.IsNullOrEmpty(account)
            ? "De Claude-CLI is nog niet ingelogd. Open een terminal en voer uit: claude auth login"
            : "Het gekozen Claude-account is niet (meer) ingelogd. Log opnieuw in via de instellingen (tabblad AI-modellen, knop Opnieuw inloggen).";
    }

    /// <summary>For the log: which account and plan a conversation uses.</summary>
    public static async Task<string> DescribeAccountAsync(string? account, CancellationToken ct)
    {
        try { return (await ClaudeAccounts.StatusAsync(account, ct).ConfigureAwait(false)).Label; }
        catch { return string.IsNullOrEmpty(account) ? "standaard" : account; }
    }

    /// <summary>Sends a user message: text and images (content blocks of the Messages API).</summary>
    /// <param name="uuid">The id the message gets in the conversation (null: the CLI picks one).</param>
    public void Send(JsonArray content, string? uuid = null)
    {
        var message = new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = content } };
        if (uuid is not null) message["uuid"] = uuid;
        Write(message);
    }

    /// <summary>The process id of the CLI (its children are the programs Claude started).</summary>
    public int ProcessId { get { try { return _process.Id; } catch { return 0; } } }

    /// <summary>Answers a control_request of the CLI (e.g. can_use_tool).</summary>
    public void Respond(string requestId, JsonObject response) => Write(new JsonObject
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = response },
    });

    private int _controlNumber;

    /// <summary>Stops the current turn (a running command too); the conversation stays.</summary>
    public void Interrupt() => Write(new JsonObject
    {
        ["type"] = "control_request",
        ["request_id"] = "vox-" + Interlocked.Increment(ref _controlNumber),
        ["request"] = new JsonObject { ["subtype"] = "interrupt" },
    });

    public const string ModeRequest = "vox-mode";

    /// <summary>Asks the running CLI for a permission mode; a control_response with <see cref="ModeRequest"/> says whether it has it.</summary>
    public void SetPermissionMode(string mode) => Write(new JsonObject
    {
        ["type"] = "control_request",
        ["request_id"] = ModeRequest,
        ["request"] = new JsonObject { ["subtype"] = "set_permission_mode", ["mode"] = mode },
    });

    private void Write(JsonObject message)
    {
        var line = message.ToJsonString();
        lock (_write)
        {
            if (HasExited) throw new InvalidOperationException("De Claude-CLI is gestopt.");
            _process.StandardInput.WriteLine(line);
            _process.StandardInput.Flush();
        }
    }

    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    public static JsonObject Image(byte[] jpeg) => new()
    {
        ["type"] = "image",
        ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(jpeg) },
    };

    private async Task ReadAsync()
    {
        var errors = new StringBuilder();
        _ = Task.Run(async () =>
        {
            try
            {
                string? e;
                while ((e = await _process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                    lock (errors) { if (errors.Length < 4000) errors.AppendLine(e); }
            }
            catch { }
        });
        try
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                JsonObject? ev;
                try { ev = JsonNode.Parse(line) as JsonObject; } catch { continue; }
                if (ev is null) continue;
                try { Event?.Invoke(ev); }
                catch (Exception ex) { VoxLog.Write("Claude-CLI-bericht verwerken mislukt: " + ex.Message); }
            }
        }
        catch { }
        if (!_disposed)
        {
            string err;
            lock (errors) err = errors.ToString().Trim();
            Exited?.Invoke(err);
        }
    }

    /// <summary>Text of an assistant message (its text blocks).</summary>
    public static string AssistantText(JsonObject ev) =>
        string.Concat((ev["message"]?["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"] ?? ""));

    /// <summary>Context size of one model step: all input tokens, cached or not.</summary>
    public static long ContextTokens(JsonObject ev)
    {
        static long N(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
        var u = ev["message"]?["usage"];
        return N(u?["input_tokens"]) + N(u?["cache_read_input_tokens"]) + N(u?["cache_creation_input_tokens"]);
    }

    /// <summary>For the log: tokens of a finished turn.</summary>
    public static string DescribeResult(JsonObject ev)
    {
        static long N(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
        var u = ev["usage"];
        return $"tokens beurt: invoer {N(u?["input_tokens"])} (cache gelezen {N(u?["cache_read_input_tokens"])}, cache geschreven {N(u?["cache_creation_input_tokens"])}), "
            + $"uitvoer {N(u?["output_tokens"])}, {N(ev["num_turns"])} stappen, {N(ev["duration_ms"])} ms";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        // Programs Claude started (a test app, a dev server) would outlive a CLI that exits by itself: note them first.
        var started = new List<int>();
        DateTime cliStart = DateTime.MinValue;
        try
        {
            if (!_process.HasExited)
            {
                cliStart = _process.StartTime;
                started = Tools.ProjectWindowGuard.Descendants(_process.Id);
            }
        }
        catch { }
        try { _process.StandardInput.Close(); } catch { }
        try
        {
            if (!_process.HasExited)
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { _process.Kill(entireProcessTree: true); }
            }
        }
        catch { }
        StopLeftovers(started, cliStart);
        _process.Dispose();
        try { File.Delete(_promptFile); } catch { }
        try { File.Delete(_mcpFile); } catch { }
    }

    /// <summary>Stops the programs the CLI started that still run (only those younger than the CLI: no reused ids).</summary>
    private static void StopLeftovers(List<int> pids, DateTime cliStart)
    {
        foreach (var pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited || p.StartTime < cliStart) continue;
                VoxLog.Write($"Programma dat Claude startte opgeruimd: {p.ProcessName} ({pid})");
                p.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }
}
