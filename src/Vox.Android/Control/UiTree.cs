using Android.Graphics;
using Android.Views.Accessibility;
using Vox.Shared;

namespace Vox.Android.Control;

/// <summary>One element of the screen as the accessibility tree shows it: the Android side of UI Automation on Windows.</summary>
public sealed record UiItem(int Index, string Role, string Name, string Value, Rect Bounds, bool Clickable, bool Editable, bool Password, bool Scrollable, bool Checked)
{
    internal AccessibilityNodeInfo Node { get; init; } = null!;

    public int CenterX => Bounds.CenterX();
    public int CenterY => Bounds.CenterY();

    /// <summary>One line for the model or the log: "[3] Button 'Verzenden' @ 512,640 klikbaar".</summary>
    public string Line(int screenW, int screenH)
    {
        var flags = new List<string>();
        if (Clickable) flags.Add("klikbaar");
        if (Editable) flags.Add(Password ? "wachtwoordveld" : "tekstveld");
        if (Scrollable) flags.Add("scrollbaar");
        if (Checked) flags.Add("aan");
        var at = $"{Coords.ToNorm(CenterX, screenW)},{Coords.ToNorm(CenterY, screenH)}";
        var value = Value.Length > 0 ? $" = '{Value}'" : "";
        return $"[{Index}] {Role} '{Name}'{value} @ {at}" + (flags.Count > 0 ? " " + string.Join(" ", flags) : "");
    }
}

/// <summary>Screen points as the model sees them: 0–1000 over the width and the height, like on Windows.</summary>
public static class Coords
{
    public static int ToNorm(int px, int size) => size <= 0 ? 0 : (int)Math.Round(px * 1000.0 / size);
    public static int ToPx(int norm, int size) => (int)Math.Round(Math.Clamp(norm, 0, 1000) * (size - 1) / 1000.0);
}

/// <summary>Reads the accessibility tree into a flat, numbered list and finds elements by name.</summary>
public static class UiTree
{
    public const int MaxItems = 250;

    public static List<UiItem> Read(AccessibilityNodeInfo? root)
    {
        var list = new List<UiItem>();
        if (root is null) return list;
        Walk(root, list, 0);
        return list;
    }

    private static void Walk(AccessibilityNodeInfo node, List<UiItem> list, int depth)
    {
        if (list.Count >= MaxItems || depth > 40) return;
        if (node.VisibleToUser)
        {
            var (name, fromId) = NameOf(node);
            bool acts = node.Clickable || node.LongClickable || node.Editable || node.Scrollable;
            // A name that is only the internal view id ("decor content parent") is noise on plain layout.
            bool interesting = acts || (name.Length > 0 && !fromId);
            if (interesting)
            {
                var r = new Rect();
                node.GetBoundsInScreen(r);
#pragma warning disable CA1422 // Checked: still works on Android 16+, CheckedState is the newer form
                if (r.Width() > 0 && r.Height() > 0)
                    list.Add(new UiItem(list.Count + 1, RoleOf(node), name, ValueOf(node), r, node.Clickable || node.LongClickable, node.Editable, node.Password, node.Scrollable, node.Checked) { Node = node });
#pragma warning restore CA1422
            }
        }
        for (int i = 0; i < node.ChildCount; i++)
            if (node.GetChild(i) is { } child) Walk(child, list, depth + 1);
    }

    /// <summary>
    /// What a person would call it. A button or text: its text, else its spoken description. A text field: its label
    /// (hint, description or the label next to it), never what is typed in it, so it keeps its name while you type.
    /// FromId: the name is only the internal view id.
    /// </summary>
    public static (string Name, bool FromId) NameOf(AccessibilityNodeInfo n)
    {
#pragma warning disable CA1422 // LabeledBy: still works on Android 16+
        string? s = n.Editable
            ? First(n.HintText, n.ContentDescription, n.LabeledBy?.Text)
            : First(n.Text, n.ContentDescription, n.HintText);
#pragma warning restore CA1422
        bool fromId = false;
        if (string.IsNullOrWhiteSpace(s) && n.ViewIdResourceName is { } id) { s = id[(id.LastIndexOf('/') + 1)..].Replace('_', ' '); fromId = true; }
        return (Clip(s), fromId);
    }

    /// <summary>What is typed in a text field (empty for a password field, or when it only shows its hint).</summary>
    public static string ValueOf(AccessibilityNodeInfo n)
    {
        if (!n.Editable || n.Password || n.ShowingHintText) return "";
        return Clip(n.Text);
    }

    private static string? First(params string?[] options) => options.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o));

    private static string Clip(string? s)
    {
        s = (s ?? "").Replace('\n', ' ').Trim();
        return s.Length <= 80 ? s : s[..79] + "…";
    }

    private static string RoleOf(AccessibilityNodeInfo n)
    {
        var c = n.ClassName ?? "";
        var role = c[(c.LastIndexOf('.') + 1)..];
        return role.Length > 0 ? role : "View";
    }

    /// <summary>
    /// The element with this name: an exact match first, then one that starts with it, then one that contains it.
    /// Among equals, something you can press or type in wins over plain text.
    /// </summary>
    public static UiItem? Find(IReadOnlyList<UiItem> items, string name)
    {
        var q = Symbols(TextNorm.Normalize(name));
        if (q.Length == 0) return null;
        UiItem? Best(Func<string, bool> match) => items
            .Where(i => match(Symbols(TextNorm.Normalize(i.Name))))
            .OrderByDescending(i => i.Clickable || i.Editable)
            .FirstOrDefault();
        // Short names ("7", "=") only match exactly: "7" must not find "Regel 7".
        if (q.Length <= 2) return Best(n => n == q);
        return Best(n => n == q) ?? Best(n => n.StartsWith(q, StringComparison.Ordinal)) ?? Best(n => n.Contains(q, StringComparison.Ordinal));
    }

    /// <summary>Calculator signs as a model types them: "x" or "*" for ×, "/" for ÷, "-" for −.</summary>
    private static string Symbols(string s) =>
        s.Replace('×', 'x').Replace('*', 'x').Replace('÷', '/').Replace('−', '-').Replace('–', '-');

    /// <summary>The node that reacts to a click: the element itself or the nearest clickable parent (a label inside a button).</summary>
    public static AccessibilityNodeInfo? ClickTarget(AccessibilityNodeInfo node)
    {
        for (var n = node; n is not null; n = n.Parent)
            if (n.Clickable) return n;
        return null;
    }
}
