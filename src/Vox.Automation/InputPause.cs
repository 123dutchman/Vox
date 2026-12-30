namespace Vox.Automation;

/// <summary>A step met the user's question "wil je onderbreken?" halfway and may not simply go on: the model must look first.</summary>
public sealed class InputInterruptedException(string message) : InvalidOperationException(message);

/// <summary>
/// Holds all input of Vox (mouse, keys, clicks through Windows) while the user decides whether to interrupt it. A step
/// that wants to do something waits here until the answer. Goes on: as if nothing happened, unless the user used the
/// computer meanwhile. Stops: the waiting step is cancelled.
/// </summary>
public static class InputPause
{
    public const string Moved =
        "Niet (verder) uitgevoerd: de gebruiker onderbrak Vox even, deed intussen zelf iets op het scherm, en wil dat je verder gaat. "
        + "Deze stap kan half gedaan zijn. Bekijk het actuele schermbeeld en ga vandaar verder.";

    public const string DragBroken =
        "Niet afgemaakt: de gebruiker bewoog de muis midden in dit slepen of tekenen, en wil dat je verder gaat. De knop is losgelaten op de plek waar het toen was. "
        + "Bekijk het actuele schermbeeld, herstel zo nodig wat half gedaan is en doe deze stap opnieuw.";

    private enum Outcome { Continue, Moved, Stopped }

    private static readonly object Sync = new();
    private static TaskCompletionSource<Outcome>? _open;
    private static bool _released; // a key or button that a step held down was let go: that step cannot go on
    private static DateTime _since;
    private static TimeSpan _total;

    /// <summary>The question is open (true) or answered (false): time limits stand still meanwhile.</summary>
    public static event Action<bool>? Changed;

    public static bool Active { get { lock (Sync) return _open is not null; } }

    /// <summary>All the time Vox has stood still so far, for limits on the duration of a task.</summary>
    public static TimeSpan Total { get { lock (Sync) return _open is null ? _total : _total + (DateTime.UtcNow - _since); } }

    /// <summary>From here on nothing reaches the screen any more.</summary>
    public static void Begin()
    {
        lock (Sync)
        {
            if (_open is not null) return;
            _open = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _since = DateTime.UtcNow;
            _released = false;
        }
        // Not only for Vox: with Shift or a mouse button still down the user could not click or type normally.
        bool held = KeyboardInput.ReleaseHeld() | MouseInput.ReleaseHeld();
        if (held) lock (Sync) _released = true;
        Changed?.Invoke(true);
    }

    /// <param name="moved">The user did something on the screen: a waiting step fails, so the model looks again.</param>
    public static void Continue(bool moved) => End(moved ? Outcome.Moved : Outcome.Continue);

    /// <summary>Waiting steps are cancelled.</summary>
    public static void Stop() => End(Outcome.Stopped);

    private static void End(Outcome outcome)
    {
        TaskCompletionSource<Outcome>? open;
        lock (Sync)
        {
            if ((open = _open) is null) return;
            if (outcome == Outcome.Continue && _released) outcome = Outcome.Moved;
            _open = null;
            _total += DateTime.UtcNow - _since;
        }
        Changed?.Invoke(false);
        open.TrySetResult(outcome);
    }

    /// <summary>Waits while the question is open; throws when this step may not go on.</summary>
    public static async Task WaitAsync(CancellationToken ct = default)
    {
        Task<Outcome>? open;
        lock (Sync) open = _open?.Task;
        if (open is not null) Check(await open.WaitAsync(ct).ConfigureAwait(false));
    }

    private static void Wait()
    {
        Task<Outcome>? open;
        lock (Sync) open = _open?.Task;
        if (open is not null) Check(open.GetAwaiter().GetResult());
    }

    private static void Check(Outcome outcome)
    {
        if (outcome == Outcome.Stopped) throw new OperationCanceledException("De gebruiker heeft Vox onderbroken.");
        if (outcome == Outcome.Moved) throw new InputInterruptedException(Moved);
    }

    /// <summary>Runs one piece of input, after the question if that is open. No input starts once <see cref="Begin"/> returned.</summary>
    internal static void Run(Action input)
    {
        while (true)
        {
            lock (Sync)
                if (_open is null) { input(); return; }
            Wait();
        }
    }

    /// <summary>In the middle of dragging or drawing, after the button was let go: that movement cannot be picked up again.</summary>
    internal static InputInterruptedException BrokenDrag()
    {
        try { Wait(); }
        catch (InputInterruptedException) { }
        return new InputInterruptedException(DragBroken);
    }
}
