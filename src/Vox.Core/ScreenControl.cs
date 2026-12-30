namespace Vox.Core;

/// <summary>
/// Whether the model is operating the computer now, so that a clear mouse movement of the user means "stop, I take
/// over". Only steps that click, type, draw or switch windows count. Looking, waiting and remembering do not, and in
/// the projectmodus neither does Claude's own work (code, builds): then the mouse is the user's.
/// </summary>
internal sealed class ScreenControl
{
    /// <summary>
    /// In a project: how long after a screen step the model can still be thinking about its next one. Longer pauses
    /// are rare, and the mouse stops Vox again as soon as that next step runs.
    /// </summary>
    internal static readonly TimeSpan ProjectPause = TimeSpan.FromSeconds(15);

    /// <summary>Tools that leave the mouse and keyboard alone. (A computer_use task says itself when it works.)</summary>
    private static readonly HashSet<string> HandsOff =
        ["look_at_screen", "list_windows", "get_ui_elements", "wait", "wait_for", "recall", "remember", "forget",
         "list_flows", "save_flow", "flow_result", "make_plan", "plan_step", "change_plan", "show_plan", "save_screenshot",
         "computer_use_task", "computer_use_continue", "computer_use_stop"];

    private long _lastTicks; // last screen step (start or result); 0: none since the request or Claude's own last step

    public static bool Operates(string tool) => !HandsOff.Contains(tool);

    /// <summary>A Vox tool started or finished.</summary>
    public void Step(string tool, DateTime utcNow)
    {
        if (Operates(tool)) Interlocked.Exchange(ref _lastTicks, utcNow.Ticks);
    }

    /// <summary>The operating is over: a new request, the end of the turn, or Claude went on with its own tools.</summary>
    public void End() => Interlocked.Exchange(ref _lastTicks, 0);

    /// <summary>The model is between two of its steps on the screen. Cheap: asked for every mouse event.</summary>
    public bool BetweenSteps(bool inProject, DateTime utcNow)
    {
        long last = Interlocked.Read(ref _lastTicks);
        return last != 0 && (!inProject || utcNow.Ticks - last < ProjectPause.Ticks);
    }
}
