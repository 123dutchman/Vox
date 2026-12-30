using System.Drawing;
using System.Text;
using Interop.UIAutomationClient;

namespace Vox.Automation;

/// <summary>One interactive element from a UI Automation snapshot.</summary>
public sealed class UiElement
{
    public required int Id { get; init; }
    public required int ControlType { get; init; }
    public required string Name { get; init; }
    public string? Value { get; init; }
    public required Rectangle Bounds { get; init; }
    public bool IsEnabled { get; init; } = true;
    public bool HasFocus { get; init; }
    public bool IsPassword { get; init; }
    public bool IsReadOnly { get; init; }
    public string? AutomationId { get; init; }
    /// <summary>"aan"/"uit" for toggles, "uitgeklapt"/"ingeklapt", "geselecteerd".</summary>
    public string? State { get; init; }
    public bool CanInvoke { get; init; }
    public bool CanToggle { get; init; }
    public bool CanSelect { get; init; }
    public bool CanExpand { get; init; }
    public bool CanSetValue { get; init; }
    internal IUIAutomationElement? Element { get; init; }

    public string TypeName => UiAutomation.TypeName(ControlType);
    public bool IsTextInput => ControlType is UiAutomation.Edit or UiAutomation.ComboBox;
    public bool IsDocument => ControlType == UiAutomation.Document;
    public Point Center => new(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);

    /// <summary>Compact line for the model: <c>[12] knop "Verzenden" (uitgeschakeld)</c>.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(Id).Append("] ").Append(TypeName);
        if (Name.Length > 0) sb.Append(" \"").Append(Name).Append('"');
        if (Value is { Length: > 0 } v && v != Name) sb.Append(" = \"").Append(v).Append('"');
        var flags = new List<string>(3);
        if (State is not null) flags.Add(State);
        if (!IsEnabled) flags.Add("uitgeschakeld");
        if (HasFocus) flags.Add("focus");
        if (IsPassword) flags.Add("wachtwoord");
        if (flags.Count > 0) sb.Append(" (").Append(string.Join(", ", flags)).Append(')');
        return sb.ToString();
    }
}

/// <summary>What a click or a key would act on: the control type and name of an element.</summary>
public readonly record struct UiTarget(int ControlType, string Name);

/// <summary>A tab in a browser window's tab strip.</summary>
public sealed record BrowserTab(WindowInfo Window, string Title, int Index, bool Active, UiElement Element);

public sealed record UiSnapshot(WindowInfo Window, Rectangle WindowBounds, IReadOnlyList<UiElement> Elements, int TotalFound, double ElapsedMs);

public sealed record UiFindResult(UiElement? Best, IReadOnlyList<UiElement> Alternatives, UiSnapshot Snapshot)
{
    public void Deconstruct(out UiElement? best, out IReadOnlyList<UiElement> alternatives) => (best, alternatives) = (Best, Alternatives);

    /// <summary>A short signature of what the window shows: equal signatures mean nothing changed.</summary>
    public string Signature => Snapshot.Window.Handle + "|" + Snapshot.TotalFound + "|" + string.Join("|", Snapshot.Elements.Take(60).Select(e => e.Name));
}

/// <summary>
/// Reads the accessibility tree (UI Automation, UIA3 COM) of the active window and acts on elements:
/// invoke/toggle/select without moving the mouse where possible, otherwise a real mouse click.
/// One cross-process call per snapshot thanks to a cache request.
/// </summary>
public sealed class UiAutomation
{
    public const int Button = 50000, CheckBox = 50002, ComboBox = 50003, Edit = 50004, Hyperlink = 50005, ListItem = 50007,
        MenuItem = 50011, RadioButton = 50013, Slider = 50015, Spinner = 50016, TabItem = 50019, TreeItem = 50024,
        DataItem = 50029, Document = 50030, SplitButton = 50031, HeaderItem = 50035;

    private static readonly int[] Interactive =
        [Button, CheckBox, ComboBox, Edit, Hyperlink, ListItem, MenuItem, RadioButton, Slider, Spinner, TabItem, TreeItem, DataItem, Document, SplitButton, HeaderItem];

    private const int InvokePattern = 10000, ValuePattern = 10002, ExpandCollapsePattern = 10005, SelectionItemPattern = 10010,
        TogglePattern = 10015, ScrollItemPattern = 10017;

    private CUIAutomation8 _uia = null!;
    private IUIAutomationCacheRequest _cache = null!;
    private IUIAutomationCondition _condition = null!;
    private IUIAutomationCondition _onScreen = null!;
    private IUIAutomationCacheRequest _nameCache = null!;
    private readonly object _sync = new();
    private Dictionary<int, UiElement> _latest = [];
    private IntPtr _latestWindow;

    /// <summary>Creating two UIA clients at the same moment can fail with an unexpected HRESULT: one at a time.</summary>
    private static readonly object CreateLock = new();

    public UiAutomation()
    {
        Monitor.Enter(CreateLock);
        try { Init(); }
        finally { Monitor.Exit(CreateLock); }
    }

    private void Init()
    {
        _uia = new CUIAutomation8();
        // Never hang on an unresponsive app.
        _uia.ConnectionTimeout = 2000;
        _uia.TransactionTimeout = 3000;

        _cache = _uia.CreateCacheRequest();
        foreach (var p in new[]
                 {
                     UIA_PropertyIds.UIA_NamePropertyId, UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_PropertyIds.UIA_BoundingRectanglePropertyId,
                     UIA_PropertyIds.UIA_IsEnabledPropertyId, UIA_PropertyIds.UIA_HasKeyboardFocusPropertyId, UIA_PropertyIds.UIA_IsPasswordPropertyId,
                     UIA_PropertyIds.UIA_AutomationIdPropertyId, UIA_PropertyIds.UIA_ValueValuePropertyId, UIA_PropertyIds.UIA_ValueIsReadOnlyPropertyId,
                     UIA_PropertyIds.UIA_ToggleToggleStatePropertyId, UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId,
                     UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId, UIA_PropertyIds.UIA_IsInvokePatternAvailablePropertyId,
                     UIA_PropertyIds.UIA_IsValuePatternAvailablePropertyId, UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId,
                     UIA_PropertyIds.UIA_IsSelectionItemPatternAvailablePropertyId, UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId,
                 })
            _cache.AddProperty(p);
        _cache.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;

        IUIAutomationCondition types = _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, Interactive[0]);
        foreach (var t in Interactive.Skip(1))
            types = _uia.CreateOrCondition(types, _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, t));
        _condition = _uia.CreateAndCondition(
            _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_IsOffscreenPropertyId, false),
            types);
        _onScreen = _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_IsOffscreenPropertyId, false);
        _nameCache = _uia.CreateCacheRequest();
        _nameCache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
    }

    public static string TypeName(int controlType) => controlType switch
    {
        Button => "knop",
        SplitButton => "knop met menu",
        CheckBox => "selectievakje",
        ComboBox => "keuzelijst",
        Edit => "invoerveld",
        Hyperlink => "link",
        ListItem => "lijstitem",
        MenuItem => "menu-item",
        RadioButton => "keuzerondje",
        Slider => "schuifregelaar",
        Spinner => "draaivak",
        TabItem => "tabblad",
        TreeItem => "boomitem",
        DataItem => "rij",
        Document => "document",
        HeaderItem => "kolomkop",
        _ => "element",
    };

    // ------------------------------------------------------------------ snapshot

    /// <summary>
    /// Lists the visible interactive elements of <paramref name="hwnd"/> plus its open popups (menus, dropdowns),
    /// in reading order. Ids stay valid until the next snapshot.
    /// </summary>
    /// <param name="remember">Keep the numbering for <see cref="Get"/>: only for lists the model gets to see.</param>
    public Task<UiSnapshot> SnapshotAsync(IntPtr hwnd, string? filter = null, int max = 120, CancellationToken ct = default, bool remember = true) =>
        Task.Run(() => Snapshot(hwnd, filter, max, remember, System.Diagnostics.Stopwatch.StartNew()), ct);

    /// <summary>
    /// Asks a window for its accessibility tree once without keeping the result. Chromium-based apps (Edge, Chrome,
    /// Teams, VS Code) build that tree only when someone asks, which takes a few hundred milliseconds: doing it at the
    /// start of a turn means it is ready by the time the model wants to click.
    /// </summary>
    public void Warm(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        _ = Task.Run(() =>
        {
            try { Snapshot(hwnd, null, 40, remember: false, System.Diagnostics.Stopwatch.StartNew()); }
            catch { /* best effort */ }
        });
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte> _webReady = new();

    /// <summary>
    /// Whether the window shows text that Vox can read. Programs that draw everything themselves only have a few named
    /// buttons; in a browser only the page counts, not the bars around it.
    /// </summary>
    public Task<bool> ShowsTextAsync(IntPtr hwnd, CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            var window = _uia.ElementFromHandle(hwnd);
            var pages = window.FindAll(TreeScope.TreeScope_Descendants, _uia.CreateAndCondition(_onScreen,
                _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, Document)));
            if (pages.Length == 0) return Named(window) >= 25;
            for (int i = 0; i < pages.Length; i++) if (Named(pages.GetElement(i)) >= 4) return true;
            return false;
        }
        catch { return true; } // not now: keep looking for the text

        int Named(IUIAutomationElement root)
        {
            var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, _onScreen, _nameCache);
            int n = 0;
            for (int i = 0; i < found.Length && n < 25; i++) if (!string.IsNullOrWhiteSpace(found.GetElement(i).CachedName)) n++;
            return n;
        }
    }, ct);

    /// <summary>True when any visible element of the window (also plain text) has a name containing <paramref name="text"/>.</summary>
    public Task<bool> HasTextAsync(IntPtr hwnd, string text, CancellationToken ct = default) => Task.Run(() =>
    {
        var q = WindowManager.Normalize(text);
        if (q.Length == 0) return false;
        foreach (var root in new List<IntPtr>(PopupsOf(hwnd)) { hwnd })
        {
            try
            {
                var el = _uia.ElementFromHandle(root);
                var found = el.FindAllBuildCache(TreeScope.TreeScope_Descendants, _onScreen, _nameCache);
                for (int i = 0; found is not null && i < found.Length; i++)
                    if (found.GetElement(i).CachedName is { Length: > 0 } n && WindowManager.Normalize(n).Contains(q, StringComparison.Ordinal))
                        return true;
            }
            catch { /* window closing */ }
        }
        return false;
    }, ct);

    /// <summary>
    /// The address of the web page in a browser window: the page's document exposes it as its value (Chrome, Edge, Firefox);
    /// otherwise the address bar. Null when neither is found.
    /// </summary>
    public Task<string?> PageUrlAsync(IntPtr hwnd, CancellationToken ct = default) => Task.Run(() =>
    {
        var cache = _uia.CreateCacheRequest();
        cache.AddProperty(UIA_PropertyIds.UIA_ValueValuePropertyId);
        cache.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
        foreach (var type in new[] { Document, Edit })
        {
            try
            {
                var found = _uia.ElementFromHandle(hwnd).FindAllBuildCache(TreeScope.TreeScope_Descendants,
                    _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, type), cache);
                for (int i = 0; found is not null && i < found.Length; i++)
                {
                    var v = (found.GetElement(i).GetCachedPropertyValue(UIA_PropertyIds.UIA_ValueValuePropertyId) as string)?.Trim();
                    if (string.IsNullOrEmpty(v) || v.Contains(' ')) continue;
                    if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || v.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return v;
                    if (type == Edit && v.Contains('.') && v.Contains('/')) return "https://" + v; // address bar without scheme
                }
            }
            catch { /* window closing or no access */ }
        }
        return (string?)null;
    }, ct);

    /// <summary>
    /// The tabs of all open browser windows (Edge, Chrome, Brave, Opera, Vivaldi, Firefox): the browser's own tab strip,
    /// not tabs inside web pages. The window title only shows the active tab, so this is how Vox finds the others.
    /// </summary>
    public Task<IReadOnlyList<BrowserTab>> BrowserTabsAsync(IntPtr onlyWindow = default, CancellationToken ct = default) => Task.Run(() =>
    {
        var tabs = new List<BrowserTab>();
        var windows = WindowManager.ListWindows().Where(w => Browsers.FromProcess(w.ProcessName) is not null
            && (onlyWindow == IntPtr.Zero || w.Handle == onlyWindow)).ToList();
        var tabType = _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, TabItem);
        var docType = _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, Document);
        foreach (var w in windows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var root = _uia.ElementFromHandle(w.Handle);
                // The page itself can contain tabs too (role=tab): only the ones outside the page area count.
                var docs = new List<Rectangle>();
                var docArr = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, docType, _cache);
                for (int i = 0; docArr is not null && i < docArr.Length; i++) docs.Add(ToRect(docArr.GetElement(i).CachedBoundingRectangle));
                var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, tabType, _cache);
                int index = 0;
                for (int i = 0; found is not null && i < found.Length; i++)
                {
                    if (Read(found.GetElement(i)) is not { } e) continue;
                    if (e.Bounds.Width > 0 && docs.Any(d => d.Width > 0 && d.Contains(e.Bounds))) continue;
                    if (e.Name.Length == 0) continue;
                    tabs.Add(new BrowserTab(w, TabTitle(e.Name), index++, e.State?.Contains("geselecteerd") == true, e));
                }
            }
            catch { /* window closing or not accessible */ }
        }
        return (IReadOnlyList<BrowserTab>)tabs;
    }, ct);

    private static readonly System.Text.RegularExpressions.Regex TabState = new(
        @"(\s+-\s+(memory usage|geheugengebruik|audio playing|geluid wordt afgespeeld|tab muted|tabblad gedempt|pinned|vastgezet|network error|netwerkfout|crashed|vastgelopen|sleeping|slaapstand|not responding|reageert niet)\b.*)+$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The page title of a tab without what the browser adds to its name ("- Memory usage - 19.5 MB", "- Audio playing").</summary>
    public static string TabTitle(string name) => TabState.Replace(name, "").Trim();

    /// <summary>Brings the tab's window to the front and selects the tab (a real click on it, or Select when it is scrolled out of view).</summary>
    public async Task<string> SelectTabAsync(BrowserTab tab, CancellationToken ct = default)
    {
        await InputPause.WaitAsync(ct).ConfigureAwait(false);
        if (!WindowManager.Activate(tab.Window.Handle))
            return "kon het browservenster niet naar voren halen";
        await Task.Delay(120, ct).ConfigureAwait(false);
        var bounds = CurrentBounds(tab.Element) ?? tab.Element.Bounds;
        var screen = MouseInput.VirtualScreen;
        if (bounds.Width > 4 && bounds.Height > 4 && screen.Contains(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2))
            && WindowManager.Bounds(tab.Window.Handle).Contains(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2)))
        {
            await MouseInput.ClickAsync(new Point(bounds.X + Math.Min(bounds.Width / 2, 60), bounds.Y + bounds.Height / 2), MouseButton.Left, 1, ct).ConfigureAwait(false);
            return "geklikt";
        }
        try
        {
            if (tab.Element.Element?.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern select)
            {
                select.Select();
                return "geselecteerd";
            }
        }
        catch { }
        return "het tabblad is niet zichtbaar en kon niet geselecteerd worden";
    }

    /// <summary>Always click with the real mouse instead of Invoke/Toggle/Select (when Vox should only click and type, like a person).</summary>
    public bool PreferMouse { get; set; }

    public static bool IsChromium(string processName) =>
        processName is "chrome" or "msedge" or "brave" or "opera" or "vivaldi" or "Code" or "Teams" or "ms-teams" or "msedgewebview2" or "Spotify" or "Discord" or "slack";

    /// <summary>True when a web page's content is in the list: an element inside a document area.</summary>
    internal static bool HasWebContent(IReadOnlyList<UiElement> elements)
    {
        var docs = elements.Where(e => e.ControlType == Document).Select(e => e.Bounds).ToList();
        return docs.Count > 0 && elements.Any(e => e.ControlType != Document && docs.Any(d => d.Contains(e.Bounds)));
    }

    private UiSnapshot Snapshot(IntPtr hwnd, string? filter, int max, bool remember, System.Diagnostics.Stopwatch sw)
    {
        var window = WindowManager.Describe(hwnd) ?? throw new InvalidOperationException("Het venster bestaat niet meer.");
        var roots = new List<IntPtr>(PopupsOf(hwnd)) { hwnd };

        var raw = new List<UiElement>();
        Rectangle windowBounds = Rectangle.Empty;
        foreach (var root in roots)
        {
            IUIAutomationElement el;
            try { el = _uia.ElementFromHandle(root); }
            catch { continue; }
            if (root == hwnd) windowBounds = ToRect(el.CurrentBoundingRectangle);
            IUIAutomationElementArray? found;
            try { found = el.FindAllBuildCache(TreeScope.TreeScope_Descendants, _condition, _cache); }
            catch { continue; }
            if (found is null) continue;
            for (int i = 0; i < found.Length; i++)
                if (Read(found.GetElement(i)) is { } e) raw.Add(e);
        }

        // Chromium builds its accessibility tree on first use: until then only the window's own buttons (tabs,
        // back, close) show up and the page itself is missing. Ask again for up to ~1.2 s.
        if (IsChromium(window.ProcessName) && !_webReady.ContainsKey(hwnd))
        {
            if (sw.ElapsedMilliseconds < 1200 && (raw.Count < 3 || !HasWebContent(raw)))
            {
                Thread.Sleep(250);
                return Snapshot(hwnd, filter, max, remember, sw);
            }
            _webReady[hwnd] = 0; // the tree is built now (or the page has nothing to click): no more waiting
        }

        var screen = MouseInput.VirtualScreen;
        var visible = raw
            .Where(e => e.Bounds.Width > 1 && e.Bounds.Height > 1 && e.Bounds.IntersectsWith(screen))
            .DistinctBy(e => (e.ControlType, e.Name, e.Bounds))
            .ToList();
        int total = visible.Count;

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var f = WindowManager.Normalize(filter);
            visible = visible.Where(e => Matches(e, f) > 0).ToList();
        }
        if (visible.Count > max)
            visible = visible.OrderByDescending(e => e.Name.Length > 0 || e.IsTextInput).Take(max).ToList();
        visible = visible.OrderBy(e => e.Bounds.Top / 12).ThenBy(e => e.Bounds.Left).ToList();

        var numbered = new List<UiElement>(visible.Count);
        var map = new Dictionary<int, UiElement>();
        int id = 1;
        foreach (var e in visible)
        {
            var n = Renumber(e, id++);
            numbered.Add(n);
            map[n.Id] = n;
        }
        if (remember) lock (_sync) { _latest = map; _latestWindow = hwnd; }
        return new UiSnapshot(window, windowBounds, numbered, total, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>An element from the latest snapshot, or null when the id is unknown or the window changed.</summary>
    public UiElement? Get(int id)
    {
        lock (_sync) return _latest.GetValueOrDefault(id);
    }

    public IntPtr LatestWindow { get { lock (_sync) return _latestWindow; } }

    /// <summary>Finds the element whose name best matches <paramref name="name"/> (fresh snapshot of the window).</summary>
    public async Task<UiFindResult> FindAsync(IntPtr hwnd, string name, CancellationToken ct = default)
    {
        // Not remembered: a click by name must not renumber the list the model got from get_ui_elements.
        var snap = await SnapshotAsync(hwnd, null, 400, ct, remember: false).ConfigureAwait(false);
        var q = WindowManager.Normalize(name);
        var ranked = snap.Elements
            .Select(e => (e, score: Matches(e, q) + (e.IsEnabled ? 3 : 0) + TypeBonus(e.ControlType)))
            .Where(x => x.score > 10)
            .OrderByDescending(x => x.score).ThenBy(x => x.e.Id)
            .ToList();
        if (ranked.Count == 0) return new UiFindResult(null, [], snap);
        return new UiFindResult(ranked[0].e, ranked.Skip(1).Take(4).Select(x => x.e).ToList(), snap);
    }

    public static int Matches(UiElement e, string normalizedQuery)
    {
        if (normalizedQuery.Length == 0) return 0;
        int best = 0;
        foreach (var field in new[] { e.Name, e.AutomationId, e.Value })
        {
            if (string.IsNullOrEmpty(field)) continue;
            var f = WindowManager.Normalize(field);
            int s = f == normalizedQuery ? 100
                : f.StartsWith(normalizedQuery, StringComparison.Ordinal) ? 80
                : f.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => w.StartsWith(normalizedQuery, StringComparison.Ordinal)) ? 70
                : f.Contains(normalizedQuery, StringComparison.Ordinal) ? 60
                : 0;
            if (field != e.Name) s -= 15; // name beats automation id / value
            best = Math.Max(best, s);
        }
        return best;
    }

    private static int TypeBonus(int type) => type switch
    {
        Button or SplitButton or MenuItem or Hyperlink or TabItem or CheckBox or RadioButton => 5,
        ListItem or TreeItem or DataItem => 3,
        _ => 0,
    };

    // ------------------------------------------------------------------ actions

    /// <summary>
    /// Clicks an element. A plain left click uses Invoke / Toggle / Select / ExpandCollapse (no mouse movement);
    /// otherwise, or when that fails, a real mouse click on the element's centre.
    /// </summary>
    public async Task<string> ClickAsync(UiElement e, MouseButton button = MouseButton.Left, int clicks = 1, CancellationToken ct = default)
    {
        var el = e.Element ?? throw new InvalidOperationException("Element zonder referentie.");
        if (button == MouseButton.Left && clicks == 1 && !PreferMouse)
        {
            // No mouse is needed here, but the pointer still goes there, so the user sees what Vox clicks.
            if (MouseInput.ShowMovement && await Task.Run(() => CurrentRect(el), ct).ConfigureAwait(false) is { Width: > 0, Height: > 0 } r)
                await MouseInput.GlideAsync(new Point(r.X + r.Width / 2, r.Y + r.Height / 2), ct).ConfigureAwait(false);
            await InputPause.WaitAsync(ct).ConfigureAwait(false);
            var viaPattern = await Task.Run(() => TryPatternClick(el, e), ct).ConfigureAwait(false);
            if (viaPattern is not null) return viaPattern;
        }

        var rect = await Task.Run(() => CurrentRect(el), ct).ConfigureAwait(false) ?? e.Bounds;
        if (rect.Width <= 0 || rect.Height <= 0) throw new InvalidOperationException("Het element is niet meer zichtbaar.");
        await InputPause.WaitAsync(ct).ConfigureAwait(false);
        var target = WindowRootAt(rect);
        if (target != IntPtr.Zero && Win32.GetForegroundWindow() != target) WindowManager.Activate(target);
        var p = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        await MouseInput.ClickAsync(p, button, clicks, ct).ConfigureAwait(false);
        return button switch
        {
            MouseButton.Right => "Met rechts geklikt (muis).",
            _ when clicks == 2 => "Dubbelgeklikt (muis).",
            _ => "Geklikt (muis).",
        };
    }

    private static string? TryPatternClick(IUIAutomationElement el, UiElement e)
    {
        try
        {
            if (e.CanInvoke && el.GetCurrentPattern(InvokePattern) is IUIAutomationInvokePattern inv)
            {
                // Invoke can block until a modal dialog it opened is closed: don't wait for that.
                var t = Task.Run(inv.Invoke);
                return t.Wait(1500) ? "Aangeklikt." : "Aangeklikt (er is waarschijnlijk een dialoogvenster geopend).";
            }
            if (e.CanToggle && el.GetCurrentPattern(TogglePattern) is IUIAutomationTogglePattern tog)
            {
                var before = tog.CurrentToggleState;
                tog.Toggle();
                var after = before;
                for (int i = 0; i < 8 && after == before; i++) { Thread.Sleep(30); after = tog.CurrentToggleState; }
                return after == before ? "Omgezet." : $"Omgezet; nu {(after == ToggleState.ToggleState_On ? "aan" : "uit")}.";
            }
            if (e.CanSelect && el.GetCurrentPattern(SelectionItemPattern) is IUIAutomationSelectionItemPattern sel)
            {
                sel.Select();
                return "Geselecteerd.";
            }
            if (e.CanExpand && el.GetCurrentPattern(ExpandCollapsePattern) is IUIAutomationExpandCollapsePattern exp)
            {
                if (exp.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed) { exp.Expand(); return "Uitgeklapt."; }
                exp.Collapse();
                return "Ingeklapt.";
            }
        }
        catch { /* fall back to the mouse */ }
        return null;
    }

    /// <summary>
    /// Puts text in a field: focus it, replace its content (Ctrl+A) unless it is a document, then type.
    /// Typing (rather than ValuePattern.SetValue) triggers the same events as a person typing, which web forms need.
    /// </summary>
    public async Task<string> SetTextAsync(UiElement e, string text, bool pressEnter, CancellationToken ct = default)
    {
        if (e.IsPassword) throw new InvalidOperationException("Dit is een wachtwoordveld; Vox typt geen wachtwoorden.");
        if (e.IsReadOnly) throw new InvalidOperationException("Dit veld is alleen-lezen.");
        var el = e.Element ?? throw new InvalidOperationException("Element zonder referentie.");

        var rect = await Task.Run(() => CurrentRect(el), ct).ConfigureAwait(false) ?? e.Bounds;
        await InputPause.WaitAsync(ct).ConfigureAwait(false);
        var target = WindowRootAt(rect);
        if (target != IntPtr.Zero && Win32.GetForegroundWindow() != target) WindowManager.Activate(target);

        bool focused = await Task.Run(() =>
        {
            try { el.SetFocus(); return el.CurrentHasKeyboardFocus != 0; } catch { return false; }
        }, ct).ConfigureAwait(false);
        if (!focused)
        {
            await MouseInput.ClickAsync(new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), ct: ct).ConfigureAwait(false);
            await Task.Delay(60, ct).ConfigureAwait(false);
        }
        await Task.Delay(40, ct).ConfigureAwait(false);
        if (WindowManager.FocusIsPasswordField()) throw new InvalidOperationException("De focus staat in een wachtwoordveld; Vox typt geen wachtwoorden.");

        if (!e.IsDocument)
        {
            KeyboardInput.PressCombo(KeyParser.ParseCombo("ctrl+a", out _)!);
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
        await KeyboardInput.TypeTextAsync(text, ct).ConfigureAwait(false);
        if (pressEnter) KeyboardInput.PressKey(0x0D);

        // The target app processes the typed keys asynchronously: wait until the field shows them.
        string? now = null;
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(40, ct).ConfigureAwait(false);
            now = await Task.Run(() =>
            {
                try { return el.GetCurrentPropertyValue(UIA_PropertyIds.UIA_ValueValuePropertyId) as string; } catch { return null; }
            }, ct).ConfigureAwait(false);
            if (now is null || now.Contains(text.TrimEnd('\n'), StringComparison.Ordinal)) break;
        }
        var desc = e.IsDocument ? "Tekst getypt op de cursorpositie" : "Veld ingevuld";
        return now is null || pressEnter ? desc + (pressEnter ? " en op Enter gedrukt." : ".") : $"{desc}; het bevat nu \"{Trim(now, 80)}\".";
    }

    /// <summary>Scrolls with the mouse wheel over the element (or the given point).</summary>
    public static void Scroll(Point at, string direction, int notches)
    {
        notches = Math.Clamp(notches, 1, 30);
        switch (direction.Trim().ToLowerInvariant())
        {
            case "up" or "omhoog": MouseInput.Scroll(at, notches); break;
            case "down" or "omlaag": MouseInput.Scroll(at, -notches); break;
            case "left" or "links": MouseInput.Scroll(at, -notches, horizontal: true); break;
            case "right" or "rechts": MouseInput.Scroll(at, notches, horizontal: true); break;
            default: throw new ArgumentException("Richting moet up, down, left of right zijn.");
        }
    }

    public Rectangle? CurrentBounds(UiElement e) => e.Element is { } el ? CurrentRect(el) : null;

    // ------------------------------------------------------------------ what is under a point / has the focus

    /// <summary>
    /// The element under a screen point, as far as a click is concerned: the nearest button, link or menu item it
    /// belongs to (the label of a button, not its icon). Null when nothing is known (canvas, game, timeout).
    /// </summary>
    public Task<UiTarget?> ElementAtAsync(Point p, CancellationToken ct = default) => Task.Run(() =>
    {
        try { return Clickable(_uia.ElementFromPoint(new tagPOINT { x = p.X, y = p.Y })); }
        catch { return null; }
    }, ct);

    /// <summary>The element with the keyboard focus (type and name), or null.</summary>
    public Task<UiTarget?> FocusedAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            var el = _uia.GetFocusedElement();
            return el is null ? null : (UiTarget?)new UiTarget(el.CurrentControlType, Trim(Clean(el.CurrentName), 70));
        }
        catch { return null; }
    }, ct);

    private const int WindowType = 50032, PaneType = 50033;

    private UiTarget? Clickable(IUIAutomationElement? el)
    {
        UiTarget? first = null;
        var walker = _uia.ControlViewWalker;
        for (int depth = 0; el is not null && depth < 5; depth++)
        {
            int type = el.CurrentControlType;
            string name = Trim(Clean(el.CurrentName), 70);
            first ??= new UiTarget(type, name);
            if (type is Button or SplitButton or MenuItem or Hyperlink or ListItem or TreeItem or DataItem or TabItem or CheckBox or RadioButton)
                return new UiTarget(type, name.Length > 0 ? name : first.Value.Name);
            if (type is Document or WindowType or PaneType) break; // left the control: the page or window itself
            el = walker.GetParentElement(el);
        }
        return first;
    }

    // ------------------------------------------------------------------ helpers

    private static UiElement? Read(IUIAutomationElement el)
    {
        try
        {
            var rect = ToRect(el.CachedBoundingRectangle);
            int type = el.CachedControlType;
            bool Avail(int prop) => el.GetCachedPropertyValue(prop) is true;
            string? value = el.GetCachedPropertyValue(UIA_PropertyIds.UIA_ValueValuePropertyId) as string;
            bool isPassword = el.CachedIsPassword != 0;
            string? state = null;
            if (Avail(UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId) && el.GetCachedPropertyValue(UIA_PropertyIds.UIA_ToggleToggleStatePropertyId) is int ts)
                state = ts switch { 1 => "aan", 0 => "uit", _ => "deels" };
            else if (Avail(UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId) && el.GetCachedPropertyValue(UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId) is int ec && type != Document)
                state = ec switch { 0 => "ingeklapt", 1 => "uitgeklapt", 2 => "deels uitgeklapt", _ => null };
            if (Avail(UIA_PropertyIds.UIA_IsSelectionItemPatternAvailablePropertyId) && el.GetCachedPropertyValue(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId) is true)
                state = state is null ? "geselecteerd" : state + ", geselecteerd";
            return new UiElement
            {
                Id = 0,
                ControlType = type,
                Name = Trim(Clean(el.CachedName), 70),
                Value = isPassword || type == Document ? null : value is null ? null : Trim(Clean(value), 60),
                Bounds = rect,
                IsEnabled = el.CachedIsEnabled != 0,
                HasFocus = el.CachedHasKeyboardFocus != 0,
                IsPassword = isPassword,
                IsReadOnly = el.GetCachedPropertyValue(UIA_PropertyIds.UIA_ValueIsReadOnlyPropertyId) is true && type is Edit,
                AutomationId = Clean(el.CachedAutomationId),
                State = state,
                CanInvoke = Avail(UIA_PropertyIds.UIA_IsInvokePatternAvailablePropertyId),
                CanToggle = Avail(UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId),
                CanSelect = Avail(UIA_PropertyIds.UIA_IsSelectionItemPatternAvailablePropertyId),
                CanExpand = Avail(UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId),
                CanSetValue = Avail(UIA_PropertyIds.UIA_IsValuePatternAvailablePropertyId),
                Element = el,
            };
        }
        catch { return null; }
    }

    private static UiElement Renumber(UiElement e, int id) => new()
    {
        Id = id, ControlType = e.ControlType, Name = e.Name, Value = e.Value, Bounds = e.Bounds, IsEnabled = e.IsEnabled,
        HasFocus = e.HasFocus, IsPassword = e.IsPassword, IsReadOnly = e.IsReadOnly, AutomationId = e.AutomationId, State = e.State,
        CanInvoke = e.CanInvoke, CanToggle = e.CanToggle, CanSelect = e.CanSelect, CanExpand = e.CanExpand, CanSetValue = e.CanSetValue,
        Element = e.Element,
    };

    private static Rectangle? CurrentRect(IUIAutomationElement el)
    {
        try { return ToRect(el.CurrentBoundingRectangle); } catch { return null; }
    }

    private static Rectangle ToRect(tagRECT r) => Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom);

    private static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool space = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '​' || c == '‎' || c == '‏') { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>Visible popup windows (menus, dropdowns) of the same process as <paramref name="hwnd"/>.</summary>
    private static List<IntPtr> PopupsOf(IntPtr hwnd)
    {
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        var list = new List<IntPtr>();
        Win32.EnumWindows((h, _) =>
        {
            if (h == hwnd || !Win32.IsWindowVisible(h)) return true;
            Win32.GetWindowThreadProcessId(h, out var p);
            if (p != pid) return true;
            long style = (long)Win32.GetWindowLongPtr(h, Win32.GWL_STYLE);
            if ((style & 0x80000000L) == 0) return true; // WS_POPUP
            if (Win32.DwmGetWindowAttribute(h, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            var cls = new StringBuilder(64);
            Win32.GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() is "tooltips_class32" or "IME" or "MSCTFIME UI") return true;
            list.Add(h);
            return list.Count < 6;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>The main window a popup belongs to (a menu or bubble that has the foreground maps to its owner).</summary>
    public static IntPtr MainWindowOf(IntPtr hwnd)
    {
        var root = GetAncestor(hwnd, 3 /* GA_ROOTOWNER */);
        return root == IntPtr.Zero ? hwnd : root;
    }

    /// <summary>True when both windows belong to the same process (a popup and its main window count as one).</summary>
    public static bool SameApp(IntPtr a, IntPtr b)
    {
        Win32.GetWindowThreadProcessId(a, out var pa);
        Win32.GetWindowThreadProcessId(b, out var pb);
        return pa != 0 && pa == pb;
    }

    private static IntPtr WindowRootAt(Rectangle r)
    {
        var h = NativeWindowFromPoint(new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
        return h == IntPtr.Zero ? IntPtr.Zero : GetAncestor(h, 2 /* GA_ROOT */);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern IntPtr NativeWindowFromPoint(Point p);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
}
