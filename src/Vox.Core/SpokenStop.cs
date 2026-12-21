using Vox.Automation;
using Vox.Core.Tools;

namespace Vox.Core;

/// <summary>
/// Hears "stop" in the user's transcribed speech. With "Uitvoeren terwijl ik praat" talking no longer cuts Gemini off,
/// so Vox stops the work itself when the user says only "stop" (or "hou op", "laat maar", ...).
/// </summary>
public sealed class SpokenStop
{
    /// <summary>A longer gap between transcript pieces starts a new utterance.</summary>
    internal static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(1500);

    private static readonly string[] Fillers =
        ["vox", "nu", "even", "alsjeblieft", "alstublieft", "ajb", "direct", "meteen", "nee", "hee", "hey", "he", "oke", "ok", "oh"];

    private static readonly HashSet<string> Phrases =
    [
        "stop", "stop stop", "stoppen", "stop maar", "stop ermee", "stop daarmee", "stop alles", "stop met alles",
        "hou op", "houd op", "hou ermee op", "houd ermee op", "ophouden", "laat maar", "annuleer", "annuleren", "cancel",
        "stop it", "stop that",
    ];

    private readonly object _sync = new();
    private string _heard = "";
    private DateTime _lastUtc = DateTime.MinValue;
    private bool _fired;

    /// <summary>True when the user says only "stop": the whole utterance so far, or this piece on its own. Once per utterance.</summary>
    public bool Heard(string piece, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        string all;
        lock (_sync)
        {
            if (now - _lastUtc > Gap) { _heard = ""; _fired = false; }
            _lastUtc = now;
            _heard += piece;
            if (_fired) return false;
            all = _heard;
            if (!IsStop(all) && !IsStop(piece)) return false;
            _fired = true;
            return true;
        }
    }

    /// <summary>The text is only a stop command, e.g. "Stop!", "Vox, hou op", "laat maar". Not "stop het in de map".</summary>
    public static bool IsStop(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var words = ConfirmGate.Words(WindowManager.Normalize(text));
        if (words.Count == 0 || words.Count > 6) return false;
        var core = words.Where(w => !Fillers.Contains(w)).ToList();
        return core.Count > 0 && Phrases.Contains(string.Join(" ", core));
    }
}
