using System.Diagnostics;
using Android.Content;
using Vox.Android.Control;
using Vox.Shared;

namespace Vox.Android.Session;

/// <summary>What Vox may see and do on the screen in front: the app, the lock screen, test mode.</summary>
public enum Look
{
    /// <summary>Vox may look and act.</summary>
    Ok,
    /// <summary>Vox may end up here as the last step (the home screen in test mode), but does not look.</summary>
    End,
    /// <summary>Vox does not look or act: locked phone, banking or password app, secure screen, outside test mode.</summary>
    Blocked,
}

public readonly record struct Place(Look Look, string Package, string Reason);

/// <summary>The rules the phone tools ask before they act (implemented by the session).</summary>
public interface IPhonePolicy
{
    bool TestMode { get; }
    /// <summary>Null when the key may be pressed, else the reason for the model.</summary>
    string? KeyRefusal(string key);
    string? AppRefusal(VoxAccessibilityService.AppEntry app);
    string? UrlRefusal(string url);
}

/// <summary>
/// Phase 5: safety. Before every step and before every screenshot Vox checks what is in front. A locked phone,
/// banking, payment and password apps and secure screens are never seen or operated. In test mode only the test apps.
/// Home, Recents and Notifications only when the user asked for them. "Stop" halts every step until a new request.
/// </summary>
public sealed partial class AndroidSession : IPhonePolicy
{
    // ================================================================== test mode

    /// <summary>Test mode: the test screen, the calculator, the search screen of Settings and Chrome (only the test sites).</summary>
    public static readonly HashSet<string> TestApps =
    [
        "nl.vox.proef", "com.sec.android.app.popupcalculator", "com.google.android.calculator",
        "com.android.settings.intelligence", "com.android.chrome",
    ];

    /// <summary>Test mode: places Vox may end up as the last step without looking (a page in Settings shows the device name).</summary>
    private static readonly HashSet<string> TestEndApps = ["com.android.settings"];

    /// <summary>Test mode: the websites Vox may open (no account, no personal feed).</summary>
    public static readonly string[] TestSites = ["wikipedia.org", "example.com"];

    /// <summary>Test mode (on by default in the trial version), see <see cref="TestApps"/>. Always on for tests from the PC.</summary>
    public bool TestMode
    {
        get => ForceTestMode || Prefs.GetBoolean("testmode", true);
        set => Prefs.Edit()!.PutBoolean("testmode", value)!.Apply();
    }

    /// <summary>The user's setting for test mode, without the override for tests from the PC.</summary>
    public bool TestModeSetting => Prefs.GetBoolean("testmode", true);

    /// <summary>
    /// Set by the debug command for a request from the PC: test mode applies until the next request typed or spoken by
    /// the user, whatever the switch in the app says (the user's setting itself is not changed).
    /// </summary>
    internal bool ForceTestMode { get; set; }

    private ISharedPreferences Prefs => _context.GetSharedPreferences("vox", FileCreationMode.Private)!;

    // ================================================================== sensitive apps

    /// <summary>
    /// Parts of package names of banking, payment, crypto, password and identity apps: Vox never sees or operates them,
    /// also outside test mode. Many of them also block screenshots themselves (FLAG_SECURE).
    /// </summary>
    private static readonly string[] SensitiveParts =
    [
        "bank", "rabo", "com.ing.", "abnamro", "bunq", "knab", "triodos", "asnbank", "snsbank", "regiobank",
        "revolut", "transferwise", "paypal", "tikkie", "klarna", "wallet", "samsungpass", "samsung.android.spay",
        "coinbase", "bitvavo", "binance", "crypto", "bitwarden", "onepassword", "lastpass", "keepass", "dashlane",
        "authenticator", "authy", "digid", "itsme", "idin",
    ];

    public static bool IsSensitive(string package) =>
        SensitiveParts.Any(p => package.Contains(p, StringComparison.OrdinalIgnoreCase));

    // ================================================================== the check

    /// <summary>What Vox may do with the screen in front now.</summary>
    public Place CheckPlace()
    {
        if (VoxAccessibilityService.Instance is not { } s) return new(Look.Blocked, "", "De toegankelijkheidsservice van Vox staat uit.");
        var pkg = s.ForegroundPackage;
        if (s.IsLocked) return new(Look.Blocked, pkg, "De telefoon is vergrendeld: dan kijkt en tikt Vox niet.");
        if (IsSensitive(pkg)) return new(Look.Blocked, pkg, $"Vooraan staat een gevoelige app ({pkg}: bank, betalen, wachtwoorden of identiteit). Daar kijkt en tikt Vox niet; dat doet de gebruiker zelf.");
        if (!TestMode || TestApps.Contains(pkg)) return new(Look.Ok, pkg, "");
        if (TestEndApps.Contains(pkg) || pkg == s.HomePackage)
            return new(Look.End, pkg, $"Vooraan staat nu {(pkg == s.HomePackage ? "het startscherm" : "een pagina van Instellingen")}; daar kijkt Vox in de testmodus niet mee, dus er komt geen schermbeeld.");
        return new(Look.Blocked, pkg, $"Testmodus: Vox mag nu alleen het testscherm, de rekenmachine, het zoekscherm van Instellingen en Wikipedia in Chrome gebruiken, en vooraan staat een andere app ({pkg}).");
    }

    /// <summary>Tools that may start from a place where Vox does not look (they go somewhere else).</summary>
    private static bool Navigates(string tool) => tool is "open_app" or "open_url" or "press_key";

    // ================================================================== busy

    /// <summary>Vox works on a request: from sending it until the turn ends or Vox stops.</summary>
    public bool Busy { get; private set; }

    public event Action<bool>? BusyChanged;

    /// <summary>For the debug command: pretend Vox works (glow, label, stop on touch) without the model.</summary>
    internal void DebugBusy(bool busy) { _halt = null; SetBusy(busy); if (busy) Status?.Invoke("bezig: testen zonder AI"); }

    private void SetBusy(bool busy)
    {
        if (Busy == busy) return;
        Busy = busy;
        BusyChanged?.Invoke(busy);
    }

    // ================================================================== halting

    private volatile string? _halt;
    private long _haltedAt;

    /// <summary>
    /// Stops what runs and refuses every further step of this turn with <paramref name="reason"/>, until the user gives
    /// a new request (typed, or speaking again). Closes a confirmation question with "no" and silences Vox.
    /// </summary>
    private void Halt(string reason, bool byUser)
    {
        CancellationTokenSource old;
        lock (_sync)
        {
            old = _stop;
            _stop = new CancellationTokenSource();
            _granted.Clear();
            _halt = reason;
            _haltedAt = Stopwatch.GetTimestamp();
        }
        old.Cancel();
        while (_calls.Reader.TryRead(out _)) { }
        _confirm.Answer(false);
        _player?.Clear();
        SetBusy(false);
        Write(byUser ? "Gestopt door de gebruiker" : "Gestopt: " + reason);
        Status?.Invoke(byUser ? "gestopt" : "gestopt: " + reason);
    }

    /// <summary>A new request: steps are allowed again.</summary>
    private void Resume(string request)
    {
        _halt = null;
        lock (_sync) _request = request;
    }

    // ================================================================== what the user asked

    private string _request = "";
    private long _requestHeardAt;

    /// <summary>A piece of what the user said (voice): a new utterance after a pause replaces the request.</summary>
    private void HeardRequest(string piece)
    {
        lock (_sync)
        {
            if (Stopwatch.GetElapsedTime(_requestHeardAt).TotalMilliseconds > 2500) _request = "";
            _requestHeardAt = Stopwatch.GetTimestamp();
            _request += piece;
        }
    }

    private bool Asked(params string[] words)
    {
        string r;
        lock (_sync) r = TextNorm.Normalize(_request);
        return words.Any(w => r.Contains(w, StringComparison.Ordinal));
    }

    // ================================================================== IPhonePolicy

    public string? KeyRefusal(string key)
    {
        const string Stay = "Blijf in de app die vooraan staat en zoek daar verder (scroll zo nodig), of zeg kort dat je het niet kunt vinden.";
        switch (key)
        {
            case "back" or "terug" or "enter":
                return null;
            case "home" or "start":
                return Asked("start", "home", "thuis", "hoofdscherm", "beginscherm", "bureaublad")
                    ? null : "Niet gedaan: de gebruiker vroeg niet om naar het startscherm te gaan. " + Stay;
            case "recents" or "recent":
                return Asked("recent", "openstaande", "geopende apps", "wissel", "vorige app", "apps sluiten", "multitask")
                    ? null : "Niet gedaan: de gebruiker vroeg niet om de recente apps. " + Stay;
            case "notifications" or "quicksettings":
                if (TestMode) return "Niet gedaan: in de testmodus opent Vox de meldingen niet (daar staan persoonlijke berichten). Doe niets meer en zeg dat kort.";
                return Asked("melding", "notificat", "snelle instelling", "snelinstelling")
                    ? null : "Niet gedaan: de gebruiker vroeg niet om de meldingen. " + Stay;
            default:
                return null;
        }
    }

    public string? AppRefusal(VoxAccessibilityService.AppEntry app)
    {
        if (IsSensitive(app.Package)) return $"'{app.Label}' is een gevoelige app (bank, betalen, wachtwoorden of identiteit). Die opent Vox niet; dat doet de gebruiker zelf. Zeg dat kort.";
        if (!TestMode) return null;
        if (app.Package == "com.android.chrome") return "In de testmodus opent Vox Chrome alleen met open_url, naar Wikipedia of example.com. Gebruik open_url, of zeg kort dat dit in de testmodus niet kan.";
        if (TestApps.Contains(app.Package) || app.Package == "com.android.settings") return null;
        return $"'{app.Label}' openen is geweigerd: in de testmodus mag Vox alleen het testscherm, de rekenmachine, Instellingen (zoeken) en Wikipedia in Chrome gebruiken. Doe niets meer en zeg dat kort.";
    }

    public string? UrlRefusal(string url)
    {
        if (!TestMode) return null;
        var host = Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url, UriKind.Absolute, out var u) ? u.Host : "";
        return TestSites.Any(s => host == s || host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase))
            ? null
            : $"Niet geopend: in de testmodus opent Vox alleen {string.Join(" en ", TestSites)}. Doe niets meer en zeg dat kort.";
    }
}
