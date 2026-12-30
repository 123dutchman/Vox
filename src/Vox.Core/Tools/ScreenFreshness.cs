using System.Text.Json.Nodes;
using Vox.Automation;

namespace Vox.Core.Tools;

/// <summary>
/// "Look before you touch": coordinates (click_at, drawing, dragging) are only used when the model has seen the screen
/// after the last step that may have changed it. Mid-burst the model sees nothing, so after e.g. ctrl+n, enter or
/// wait_for a drawing step is refused and the response carries the current screen instead.
/// </summary>
internal static class ScreenFreshness
{
    private static long _changedTicks;
    private static string? _changedBy;

    /// <summary>When the model last got the screen (a frame, or the news that it had not changed); set by the session.</summary>
    public static Func<DateTime>? LastLook { get; set; }

    /// <summary>The window in front when the model last got the screen (zero when unknown); set by the session.</summary>
    public static Func<IntPtr>? LastLookWindow { get; set; }

    /// <summary>
    /// Keys and clicks go to whatever is in front. When that is no longer the window the model last saw (a program
    /// started, a dialog or popup opened, another window came forward), it must look first. Typing into the Start menu
    /// is the exception: that is how programs are opened.
    /// </summary>
    public static ToolResult? CheckWindow()
    {
        if (LastLookWindow is not { } seenFn) return null;
        var seen = seenFn();
        var fg = WindowManager.Foreground();
        if (seen == IntPtr.Zero || fg is null || WindowManager.IsOwnWindow(fg.Handle) || WindowManager.IsShellSearch(fg) || WindowManager.IsShell(fg.Handle)) return null;
        var now = WindowManager.Root(fg.Handle);
        if (now == seen) return null;
        if (WindowManager.Describe(seen) is { } before && WindowManager.IsShellSearch(before)) return null; // just launched from Start: wait_for checked it
        var title = string.IsNullOrEmpty(fg.Title) ? fg.ProcessName : fg.Title;
        var kind = WindowManager.IsSplash(now) ? "een opstartscherm: het programma is nog niet klaar"
            : WindowManager.IsDialog(now) ? "een dialoogvenster" : "een ander venster";
        return ToolResult.Fail($"Niet uitgevoerd: nu staat '{title}' vooraan ({kind}), en dat heb je nog niet gezien. Het actuele schermbeeld zit bij dit antwoord: kijk eerst wat er staat en stuur dan pas toetsen of klikken.");
    }

    public static void Changed(string by)
    {
        _changedBy = by;
        Interlocked.Exchange(ref _changedTicks, DateTime.UtcNow.Ticks);
    }

    public static void Reset() => Interlocked.Exchange(ref _changedTicks, 0);

    public static bool IsFresh => LastLook is not { } look || look().Ticks >= Interlocked.Read(ref _changedTicks);

    public static ToolResult? Check() => IsFresh ? null : ToolResult.Fail(
        $"Eerst kijken: na de vorige stap ({_changedBy}) is het scherm veranderd en dat heb je nog niet gezien. Het actuele schermbeeld zit bij dit antwoord. " +
        "Controleer of het venster, het tekenvlak of de knop er echt is (programma's en nieuwe documenten hebben tijd nodig; staat er een popup, handel die eerst af) en stuur pas daarna de klik- of tekenstappen.");

    /// <summary>Tools that use coordinates from the last screen and pass the freshness check first.</summary>
    public static readonly HashSet<string> UsesCoordinates = ["click_at", "draw_shape", "draw_path", "drag"];

    /// <summary>Whether a finished step may have changed what is on screen in a way the model must see before using coordinates.</summary>
    public static bool Invalidates(string tool, JsonObject args)
    {
        switch (tool)
        {
            // strokes on the same canvas, name-based steps and looking: the canvas the model planned on stays the same
            case "draw_shape" or "draw_path" or "drag" or "click_element" or "set_text" or "get_ui_elements" or "look_at_screen" or "list_windows"
                or "recall" or "remember" or "forget" or "list_flows" or "save_flow" or "flow_result"
                or "make_plan" or "plan_step" or "change_plan" or "show_plan" or "save_screenshot":
                return false;
            case "press_key":
                // a single letter or digit picks a tool in drawing programs (b = brush); enter, escape, delete... change the screen
                var key = (string?)args["key"] ?? "";
                return !(key.Length == 1 && (char.IsLetterOrDigit(key[0]) || key is "[" or "]"));
            case "hotkey":
                var keys = ((string?)args["keys"] ?? "").Trim();
                return !(keys.EndsWith('[') || keys.EndsWith(']')); // brush size
            default:
                return true; // typing, clicking at a spot, scrolling, waiting, opening programs...
        }
    }
}
