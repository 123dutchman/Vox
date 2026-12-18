using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vox.Core.Claude;

/// <summary>Sign-in state of one Claude account (organisation and plan) of the Claude CLI.</summary>
public sealed record ClaudeAccountStatus(string Id, bool LoggedIn, string? Organization, string? Plan, string? Email, bool ApiKey)
{
    /// <summary>For the account list: "Voorbeeld BV · Team · naam@…", "Persoonlijk · Pro · naam@…" or "niet ingelogd".</summary>
    public string Label
    {
        get
        {
            var who = Id.Length == 0 ? "Standaard (login van de Claude-CLI)" : "Vox-account";
            if (!LoggedIn) return $"{who}: niet ingelogd";
            if (ApiKey) return $"{who}: API-sleutel, geen abonnement";
            var org = Organization is { Length: > 0 } o && !o.EndsWith("'s Organization", StringComparison.OrdinalIgnoreCase) ? o : "Persoonlijk";
            var parts = new List<string> { org };
            if (ClaudeAccounts.PlanName(Plan) is { } plan) parts.Add(plan);
            if (Email is { Length: > 0 } email) parts.Add(email);
            return string.Join(" · ", parts) + (Id.Length == 0 ? " (standaard)" : "");
        }
    }
}

/// <summary>
/// Several Claude sign-ins side by side, so the user can switch organisation or plan. Each account of Vox is its own
/// configuration folder of the Claude CLI (<c>CLAUDE_CONFIG_DIR</c>) under %LOCALAPPDATA%\Vox\claude-accounts, with its
/// own login. The empty id is the CLI's own sign-in (~/.claude), which Vox never changes.
/// </summary>
public static class ClaudeAccounts
{
    private static readonly Regex ValidId = new("^[a-z0-9-]{1,40}$", RegexOptions.Compiled);

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vox", "claude-accounts");

    /// <summary>The configuration folder of an account; null for the CLI's own sign-in.</summary>
    public static string? ConfigDir(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!ValidId.IsMatch(id)) throw new ArgumentException("Ongeldige naam voor een Claude-account.", nameof(id));
        return Path.Combine(Root, id);
    }

    public static bool Exists(string? id) => string.IsNullOrEmpty(id) || (ValidId.IsMatch(id) && Directory.Exists(Path.Combine(Root, id)));

    /// <summary>The CLI's own sign-in first, then Vox's accounts in the order they were added.</summary>
    public static IReadOnlyList<string> List()
    {
        var ids = new List<string> { "" };
        if (Directory.Exists(Root))
            ids.AddRange(new DirectoryInfo(Root).GetDirectories()
                .Where(d => ValidId.IsMatch(d.Name))
                .OrderBy(d => d.CreationTimeUtc)
                .Select(d => d.Name));
        return ids;
    }

    /// <summary>A new, empty account folder (not signed in yet).</summary>
    public static string Create()
    {
        Directory.CreateDirectory(Root);
        for (int n = 1; ; n++)
        {
            var id = $"account-{n}";
            var dir = Path.Combine(Root, id);
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                return id;
            }
        }
    }

    /// <summary>Signs a Vox account out and removes its folder. The CLI's own sign-in cannot be removed.</summary>
    public static async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        var dir = ConfigDir(id) ?? throw new InvalidOperationException("De standaardlogin van de Claude-CLI beheert Vox niet.");
        if (ClaudeCli.FindClaude() is { } exe && Directory.Exists(dir))
        {
            try
            {
                using var p = Process.Start(Hidden(exe, id, "auth", "logout"))!;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                await p.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch { }
        }
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>Sign-in state of an account, without spending anything ("claude auth status").</summary>
    public static async Task<ClaudeAccountStatus> StatusAsync(string? id, CancellationToken ct = default)
    {
        id ??= "";
        var exe = ClaudeCli.FindClaude();
        if (exe is null || !Exists(id)) return new ClaudeAccountStatus(id, false, null, null, null, false);
        using var p = Process.Start(Hidden(exe, id, "auth", "status"))!;
        var output = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return Parse(id, output);
    }

    internal static ClaudeAccountStatus Parse(string id, string output)
    {
        try
        {
            if (JsonNode.Parse(output) is JsonObject s && s["loggedIn"]?.GetValue<bool>() == true)
            {
                var method = (string?)s["authMethod"];
                return new ClaudeAccountStatus(id, true, (string?)s["orgName"], (string?)s["subscriptionType"] ?? (string?)s["planTier"],
                    (string?)s["email"], method is "api_key" or "apiKey");
            }
        }
        catch { }
        return new ClaudeAccountStatus(id, false, null, null, null, false);
    }

    public static string? PlanName(string? plan) => plan?.ToLowerInvariant() switch
    {
        null or "" => null,
        "pro" => "Pro",
        "max" => "Max",
        "team" => "Team",
        "enterprise" => "Enterprise",
        "free" => "Free",
        var other => char.ToUpperInvariant(other[0]) + other[1..],
    };

    /// <summary>
    /// Opens a console window with "claude auth login" for a Vox account. The browser opens; there the user signs in and
    /// picks the organisation. Completes when the window closes.
    /// </summary>
    public static async Task LoginAsync(string id, CancellationToken ct = default)
    {
        var exe = ClaudeCli.FindClaude() ?? throw new InvalidOperationException(
            "De Claude-CLI is niet gevonden. Installeer Claude Code (claude.com/claude-code).");
        var dir = ConfigDir(id) ?? throw new InvalidOperationException("De standaardlogin van de Claude-CLI beheert Vox niet: gebruik daarvoor claude auth login in een terminal.");
        Directory.CreateDirectory(dir);
        // A console program started from a window app gets its own console window, so the user can read and answer it.
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = ClaudeCli.Home };
        Directory.CreateDirectory(ClaudeCli.Home);
        psi.ArgumentList.Add("auth");
        psi.ArgumentList.Add("login");
        psi.ArgumentList.Add("--claudeai");
        Apply(psi.Environment, id);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("De Claude-CLI startte niet.");
        try { await p.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(entireProcessTree: true); } catch { } throw; }
    }

    /// <summary>The environment of a CLI process for an account: shielded, plus the account's folder.</summary>
    internal static void Apply(IDictionary<string, string?> env, string? id)
    {
        ClaudeCli.Shield(env);
        if (ConfigDir(id) is { } dir) env["CLAUDE_CONFIG_DIR"] = dir;
    }

    private static ProcessStartInfo Hidden(string exe, string id, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Apply(psi.Environment, id);
        return psi;
    }
}
