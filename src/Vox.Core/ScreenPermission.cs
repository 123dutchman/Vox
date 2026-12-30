namespace Vox.Core;

/// <summary>
/// In a project: may Vox take over the mouse and keyboard now, or must it ask first? While Claude works on code the
/// user does other things on the computer, so before the first screen step after that work Vox asks. One yes covers
/// the test that follows, with the short commands in between (starting the app, reading a log). It ends when Claude
/// edits a file, or has gone on with its own work for a while. A direct order ("klik op Opslaan") needs no question.
/// </summary>
internal sealed class ScreenPermission
{
    /// <summary>Claude's own work this short after the user's request needs no question: the user is still at it.</summary>
    internal static readonly TimeSpan AfterRequest = TimeSpan.FromSeconds(20);
    /// <summary>Own work this short after a screen step belongs to the same test.</summary>
    internal static readonly TimeSpan AfterStep = TimeSpan.FromSeconds(60);
    /// <summary>After the yes the user's hand is still on the mouse: that movement must not stop Vox.</summary>
    internal static readonly TimeSpan HandsOffTime = TimeSpan.FromSeconds(1.5);

    public const string Refused =
        "Niet uitgevoerd: de gebruiker wil nu niet dat Vox de computer bestuurt (of gaf geen antwoord op die vraag) en werkt zelf verder. "
        + "Bedien het scherm niet meer in deze opdracht, ook niet op een andere manier. Rond af wat zonder het scherm kan, zeg kort wat je niet op het scherm hebt getest, en bied aan dat later te doen.";

    private static readonly HashSet<string> EditTools = ["Edit", "Write", "MultiEdit", "NotebookEdit"];

    private readonly object _sync = new();
    private bool _inTurn;   // the model is working on a request
    private bool _edited;   // it changed files since the last screen step
    private bool _ownWork;  // it did something of its own since then
    private bool _refused;
    private DateTime _freeUntil, _handsOffUntil;

    /// <summary>These steps take the mouse and keyboard; a background task does so as a whole.</summary>
    public static bool Applies(string tool) => ScreenControl.Operates(tool) || tool == "computer_use_task";

    /// <summary>The user asked something. Said in the middle of the work, it does not mean that the user is waiting for a test.</summary>
    public void Request(DateTime utcNow)
    {
        lock (_sync)
        {
            _refused = false;
            if (!_inTurn) { _edited = _ownWork = false; _freeUntil = utcNow + AfterRequest; }
            _inTurn = true;
        }
    }

    public void TurnEnded() { lock (_sync) _inTurn = false; }

    /// <summary>Claude started a step with its own tools (a file, a command).</summary>
    public void OwnStep(string tool)
    {
        lock (_sync) { _inTurn = true; if (EditTools.Contains(tool)) _edited = true; else _ownWork = true; }
    }

    /// <summary>A screen step started or finished with permission.</summary>
    public void ScreenStep(DateTime utcNow)
    {
        lock (_sync)
        {
            if (Needed(utcNow)) return;
            _ownWork = false;
            _freeUntil = utcNow + AfterStep;
        }
    }

    /// <summary>A screen step may not run just like that: ask, or refuse when the user already said no.</summary>
    public bool Needed(DateTime utcNow)
    {
        lock (_sync) return _refused || _edited || (_ownWork && utcNow > _freeUntil);
    }

    public bool WasRefused { get { lock (_sync) return _refused; } }

    public void Answer(bool yes, DateTime utcNow)
    {
        lock (_sync)
        {
            _refused = !yes;
            if (!yes) return;
            _edited = _ownWork = false;
            _freeUntil = utcNow + AfterStep;
            _handsOffUntil = utcNow + HandsOffTime;
        }
    }

    /// <summary>The mouse is the user's: Vox still has to ask, or just got its yes. Cheap: asked for every mouse event.</summary>
    public bool MouseIsUsers(DateTime utcNow)
    {
        lock (_sync) return utcNow < _handsOffUntil || Needed(utcNow);
    }
}
