using System.Drawing;
using System.Text;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Vision;
using static Vox.Shared.ToolRegistry;

namespace Vox.Core.Tools;

/// <summary>Clicking and filling in via UI Automation (layer 2), Set-of-Marks (layer 3) and coordinates (layer 4).</summary>
public static class UiTools
{
    public const string Guide = """
        ## Klikken en invullen
        - Klik met click_element(name="...") en vul in met set_text(name="...", text="..."), met de naam zoals je die op het scherm leest (de tekst op de knop, het label bij het veld). Begin niet met get_ui_elements als je de namen al kunt lezen: dat kost een extra beurt.
        - click_element en set_text op naam wachten zelf tot 3 seconden tot het element verschijnt, ook in een dialoogvenster of pagina die net opengaat. Stuur daarom alle stappen in één keer, bijvoorbeeld: click_element(name="Bijlage toevoegen"), set_text(name="Bestandsnaam", text="rapport.pdf"), click_element(name="OK"), click_element(name="Verzenden").
        - Maakt een actie een ander venster actief, dan staat de lijst met elementen van dat venster meteen in ui_elements in het resultaat. Gebruik die nummers met click_element(id=...) in plaats van get_ui_elements.
        - Gebruik get_ui_elements alleen als je niet weet hoe iets heet of als klikken op naam mislukt. Je krijgt een genummerde lijst en een schermbeeld met dezelfde nummers in roze labels. Nummers gelden tot de volgende get_ui_elements. Gebruik filter om de lijst kort te houden.
        - set_text vervangt de inhoud van het veld. type_text typt alleen waar de cursor al staat.
        - Laadt iets langer (een pagina, een zoekresultaat, een melding), gebruik dan wait_for met een tekst of knop die verschijnt als het klaar is. Meldt wait_for dat een venster er is en klaar is, ga dan meteen verder: extra wachten is niet nodig. Weet je niet waarop je wacht, gebruik dan wait; die stopt vanzelf zodra het scherm rustig is.
        - Lijkt er na een klik niets te gebeuren, klik dan niet meteen opnieuw: het kan nog aan het laden zijn. Gebruik wait_for of look_at_screen en kijk eerst.
        - Gebruik scroll om verder in een pagina of lijst te komen.
        - Gebruik click_at(x, y) alleen voor dingen zonder naam, zoals in games, kaarten of tekenprogramma's. x en y lopen van 0 tot 1000 op het laatste schermbeeld; 0,0 is linksboven. Het schermbeeld toont meestal alleen het actieve venster: 0–1000 loopt dan over dat venster, niet over het hele scherm.
        - Klik niet op Verzenden, Kopen, Betalen, Verwijderen of iets vergelijkbaars tenzij de gebruiker daar zelf om vraagt; vraag anders eerst bevestiging.
        """;

    public static void Register(ToolRegistry r, UiAutomation uia, ComputerTools.EnsureUserFocus ensureUserFocus,
        Func<bool> screenSharing, Func<IntPtr, IReadOnlyList<(int, Rectangle)>, CancellationToken, Task<ScreenFrame?>> captureMarked,
        Func<ScreenFrame?> lastFrame)
    {
        r.Add(new ToolDefinition
        {
            Name = "get_ui_elements",
            Description = "Geef de klikbare elementen en invoervelden van het actieve venster (inclusief open menu's), genummerd, met een schermbeeld waarop dezelfde nummers staan.",
            Parameters = Schema(("filter", "STRING", "Optioneel: alleen elementen waarvan de naam dit bevat, bijv. 'opslaan'.", false)),
            Display = a => Str(a, "filter") is { Length: > 0 } f ? $"elementen zoeken: “{f}”" : "elementen van het venster bekijken",
            RefreshScreen = false,
            Timeout = TimeSpan.FromSeconds(10),
            Handler = async (a, ct) =>
            {
                var (window, fail) = await TargetAsync(ensureUserFocus, ct).ConfigureAwait(false);
                if (window is null) return fail!;
                var filter = Str(a, "filter");
                var snap = await uia.SnapshotAsync(window.Handle, filter, 120, ct).ConfigureAwait(false);
                var sb = new StringBuilder();
                foreach (var e in snap.Elements) sb.AppendLine(e.Describe());
                string msg = snap.Elements.Count == 0
                    ? (string.IsNullOrWhiteSpace(filter)
                        ? $"Geen klikbare elementen gevonden in '{window.Title}'. Gebruik het schermbeeld en click_at, of het toetsenbord."
                        : $"Geen elementen met '{filter}' in '{window.Title}'. Probeer zonder filter of met een ander woord.")
                    : $"{snap.Elements.Count} elementen in '{window.Title}'" + (snap.TotalFound > snap.Elements.Count && string.IsNullOrWhiteSpace(filter) ? $" (van {snap.TotalFound}; gebruik filter voor de rest)." : ".");
                var data = new JsonObject { ["elements"] = sb.ToString().TrimEnd() };
                VoxLog.Write($"UIA: {snap.Elements.Count}/{snap.TotalFound} elementen in {snap.ElapsedMs:0} ms ({window.ProcessName})");
                byte[]? image = null;
                if (screenSharing() && snap.Elements.Count > 0)
                {
                    var frame = await captureMarked(window.Handle, snap.Elements.Select(e => (e.Id, e.Bounds)).ToList(), ct).ConfigureAwait(false);
                    image = frame?.Jpeg;
                    if (image is not null) msg += " Het schermbeeld met de nummers is bijgevoegd.";
                }
                return ToolResult.Success(msg, data) with { Image = image };
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "click_element",
            Description = "Klik op een element in het actieve venster, op naam (de tekst op de knop, link, tab of menu-item) of op nummer uit get_ui_elements.",
            Parameters = Schema(
                ("name", "STRING", "Naam van het element, bijv. 'Verzenden' of 'Nieuwe e-mail'.", false),
                ("id", "INTEGER", "Nummer uit de laatste get_ui_elements.", false),
                ("button", "STRING", "'left' (standaard) of 'right' voor het contextmenu.", false),
                ("double", "BOOLEAN", "Dubbelklikken, bijv. om een bestand te openen.", false)),
            Display = a => "klikken op " + Target(a),
            ScreenSettleMs = 250,
            WaitForChangeMs = 600,
            Timeout = TimeSpan.FromSeconds(10),
            Handler = async (a, ct) =>
            {
                var check = await ComputerTools.PrepareInputAsync(ensureUserFocus, ct).ConfigureAwait(false);
                if (check is not null) return check;
                var (e, alternatives, fail) = await ResolveAsync(uia, a, preferTextInput: false, ct).ConfigureAwait(false);
                if (e is null) return fail!;
                if (!e.IsEnabled) return ToolResult.Fail($"'{e.Name}' is uitgeschakeld en kan niet worden aangeklikt.");
                if (e.IsDocument && Int(a, "id", 0) == 0)
                    // A name that only matches the whole page (e.g. the app's title) would click its centre: never useful.
                    return ToolResult.Fail($"Geen knop of link '{Str(a, "name")}' gevonden; alleen het hele document '{e.Name}'. Deze app heeft geen klikbare elementen voor Vox (bijv. een canvas): gebruik click_at op het schermbeeld, of computer_use_task voor een taak met meerdere stappen.");
                var button = Str(a, "button").Equals("right", StringComparison.OrdinalIgnoreCase) ? MouseButton.Right : MouseButton.Left;
                // Sending, saving, deleting, buying: the user confirms in Vox' popup first.
                if (button == MouseButton.Left && await ConfirmGate.CheckElementAsync(e, ct).ConfigureAwait(false) is { } denied) return denied;
                var result = await uia.ClickAsync(e, button, Bool(a, "double") ? 2 : 1, ct).ConfigureAwait(false);
                return ToolResult.Success($"{Label(e)}: {result}", Alternatives(alternatives));
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "set_text",
            Description = "Vul een invoerveld in (vervangt de inhoud), op naam of nummer uit get_ui_elements. In een document wordt getypt waar de cursor staat.",
            Parameters = Schema(
                ("text", "STRING", "De tekst.", true),
                ("name", "STRING", "Naam of label van het veld, bijv. 'Aan', 'Onderwerp' of 'Zoeken'.", false),
                ("id", "INTEGER", "Nummer uit de laatste get_ui_elements.", false),
                ("press_enter", "BOOLEAN", "Daarna op Enter drukken (bijv. om te zoeken).", false)),
            Display = a => $"{Target(a)} invullen: “{Short(Str(a, "text"), 40)}”" + (Bool(a, "press_enter") ? " ⏎" : ""),
            Timeout = TimeSpan.FromSeconds(30),
            Handler = async (a, ct) =>
            {
                var text = Str(a, "text");
                if (text.Length > 5000) return ToolResult.Fail("Tekst is te lang (maximaal 5000 tekens).");
                var check = await ComputerTools.PrepareInputAsync(ensureUserFocus, ct).ConfigureAwait(false);
                if (check is not null) return check;
                var (e, _, fail) = await ResolveAsync(uia, a, preferTextInput: true, ct).ConfigureAwait(false);
                if (e is null) return fail!;
                if (!e.IsTextInput && !e.IsDocument) return ToolResult.Fail($"{Label(e)} is geen invoerveld. Kies een invoerveld uit get_ui_elements.");
                bool enter = Bool(a, "press_enter");
                // Enter that sends (a chat) or saves: fill in first, so the user sees what goes out, then ask.
                var important = enter ? ConfirmGate.EnterIn(e) : null;
                var result = await uia.SetTextAsync(e, text, enter && important is null, ct).ConfigureAwait(false);
                if (important is not null)
                {
                    if (await ConfirmGate.ConfirmAsync(important, ct).ConfigureAwait(false) is { } denied)
                        return ToolResult.Fail($"{Label(e)} is ingevuld, maar Enter is niet ingedrukt. " + denied.Message);
                    KeyboardInput.PressKey(KeyParser.VK_RETURN);
                    result = result.TrimEnd('.') + "; na bevestiging op Enter gedrukt.";
                }
                return ToolResult.Success($"{Label(e)}: {result}");
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "wait_for",
            Description = "Wacht tot een venster, knop, veld of tekst verschijnt in het actieve venster, bijv. tot een pagina geladen is of een melding verschijnt. Sneller en zekerder dan look_at_screen herhalen.",
            Parameters = Schema(
                ("text", "STRING", "Venstertitel, naam van een element of tekst op het scherm, bijv. 'Opgeslagen' of 'Inloggen'.", true),
                ("timeout", "INTEGER", "Maximaal aantal seconden wachten (1-30, standaard 15; 30 voor grote programma's die lang opstarten).", false)),
            Display = a => $"wachten op “{Str(a, "text")}”",
            Timeout = TimeSpan.FromSeconds(35),
            Handler = async (a, ct) =>
            {
                var text = Str(a, "text");
                if (string.IsNullOrWhiteSpace(text)) return ToolResult.Fail("Geef op waarop gewacht moet worden.");
                var q = WindowManager.Normalize(text);
                int timeout = Math.Clamp(Int(a, "timeout", 15), 1, 30);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string? splash = null;
                using var watcher = new ChangeWatcher();
                bool searchingText = false; // the program is there but the text is not readable (yet)
                bool? readable = null; // whether Vox can read text in this window at all
                var before = WindowManager.ListWindows().Select(w => w.Handle).ToHashSet();
                var tried = new HashSet<IntPtr>();
                while (sw.Elapsed.TotalSeconds < timeout)
                {
                    await InputPause.WaitAsync(ct).ConfigureAwait(false);
                    // A program that opens its window behind the others (Windows' foreground lock) is not seen by the
                    // user nor by Vox: bring a matching window to the front once.
                    if (ComputerTools.BehindWindow(q, before) is { } behind && tried.Add(behind.Handle))
                    {
                        if (WindowManager.Activate(behind.Handle))
                            VoxLog.Write($"wait_for: '{behind.Title}' stond achter andere vensters; naar voren gehaald");
                    }
                    var fg = WindowManager.Foreground();
                    // Start/search shows the typed name itself: that is not the program being there.
                    if (fg is not null && !WindowManager.IsOwnWindow(fg.Handle) && !WindowManager.IsShellSearch(fg))
                    {
                        if (WindowManager.Normalize(fg.Title).Contains(q, StringComparison.Ordinal))
                        {
                            if (WindowManager.IsSplash(fg.Handle)) splash = fg.Title; // still loading: wait for the real window
                            else
                            {
                                await WaitUntilIdleAsync(fg.ProcessId, ct).ConfigureAwait(false);
                                return ToolResult.Success($"Venster '{fg.Title}' is er en klaar (na {sw.ElapsedMilliseconds} ms).");
                            }
                        }
                        else if (!WindowManager.IsSplash(fg.Handle))
                        {
                            var main = UiAutomation.MainWindowOf(fg.Handle);
                            if (await uia.HasTextAsync(main, text, ct).ConfigureAwait(false))
                                return ToolResult.Success($"'{text}' staat in beeld (na {sw.ElapsedMilliseconds} ms).");
                            searchingText = true;
                        }
                    }
                    // Some programs (Photoshop, games, canvas web apps) do not expose their text to Vox: then waiting for
                    // the text only ends at the timeout. When the screen has shown nothing new for a while, stop.
                    watcher.Poll();
                    long calm = Math.Min(watcher.CalmMs, sw.ElapsedMilliseconds);
                    if (searchingText && splash is null && calm >= GiveUpUnreadableMs && !ComputerTools.ProgramStarting()
                        && (calm >= GiveUpWhenCalmMs || (!LoadingSigns.Busy(WindowManager.ForegroundHandle())
                            && !(readable ??= await uia.ShowsTextAsync(UiAutomation.MainWindowOf(WindowManager.ForegroundHandle()), ct).ConfigureAwait(false)))))
                        return ToolResult.Fail($"'{text}' is niet gevonden en het scherm verandert al {calm / 1000.0:0.#} s niet meer. Mogelijk staat het er wel, maar kan Vox de tekst in dit programma niet lezen: kijk op het schermbeeld en klik er zo nodig op met click_at.");
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                return ToolResult.Fail(splash is not null
                    ? $"'{splash}' is na {timeout} s nog aan het opstarten (opstartscherm). Wacht nog een keer met wait_for; start het programma niet opnieuw."
                    : $"'{text}' is na {timeout} s nog niet verschenen. Start een programma niet opnieuw als je het al gestart hebt: kijk eerst met list_windows of look_at_screen.");
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "scroll",
            Description = "Scroll in het actieve venster met het muiswiel, of boven een element uit get_ui_elements.",
            Parameters = Schema(
                ("direction", "STRING", "'down', 'up', 'left' of 'right'.", true),
                ("amount", "INTEGER", "Aantal wieltikken (1-30, standaard 5; 5 is ongeveer een halve pagina).", false),
                ("id", "INTEGER", "Optioneel: scroll boven dit element (bijv. een lijst).", false)),
            Display = a => $"scrollen {Str(a, "direction")}",
            ScreenSettleMs = 250,
            Handler = async (a, ct) =>
            {
                var check = await ComputerTools.PrepareInputAsync(ensureUserFocus, ct).ConfigureAwait(false);
                if (check is not null) return check;
                Point at;
                if (Int(a, "id", 0) is > 0 and var id)
                {
                    var e = uia.Get(id);
                    if (e is null) return ToolResult.Fail($"Element {id} bestaat niet (meer). Vraag get_ui_elements opnieuw op.");
                    var b = uia.CurrentBounds(e) ?? e.Bounds;
                    at = new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
                }
                else
                {
                    var b = WindowManager.Bounds(WindowManager.Foreground()!.Handle);
                    at = new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
                }
                UiAutomation.Scroll(at, Str(a, "direction"), Int(a, "amount", 5));
                return ToolResult.Success($"Gescrold ({Str(a, "direction")}).");
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "click_at",
            Description = "Klik op een plek op het laatste schermbeeld, alleen als het element niet via get_ui_elements te vinden is. x en y van 0 tot 1000 (0,0 = linksboven).",
            Parameters = Schema(
                ("x", "INTEGER", "Horizontaal, 0 (links) tot 1000 (rechts).", true),
                ("y", "INTEGER", "Verticaal, 0 (boven) tot 1000 (onder).", true),
                ("button", "STRING", "'left' (standaard) of 'right'.", false),
                ("double", "BOOLEAN", "Dubbelklikken.", false),
                ("other_window", "BOOLEAN", "Alleen true als je bewust buiten het actieve venster klikt, bijv. op een ander venster of de taakbalk. Anders weigert Vox klikken buiten het actieve venster.", false)),
            Display = a => $"klikken op positie {Int(a, "x", 0)},{Int(a, "y", 0)}",
            ScreenSettleMs = 250,
            WaitForChangeMs = 600,
            Handler = async (a, ct) =>
            {
                if (!screenSharing()) return ToolResult.Fail("Scherm delen staat uit, dus er is geen schermbeeld om op te klikken.");
                if (lastFrame() is not { } frame) return ToolResult.Fail("Er is nog geen schermbeeld. Gebruik eerst look_at_screen.");
                var check = await ComputerTools.PrepareInputAsync(ensureUserFocus, ct).ConfigureAwait(false);
                if (check is not null) return check;
                var p = MapPoint(frame.Region, Int(a, "x", -1), Int(a, "y", -1));
                if (p is null) return ToolResult.Fail("x en y moeten tussen 0 en 1000 liggen.");
                if (ScreenFreshness.Check() is { } unseen) return unseen;
                if (!Bool(a, "other_window") && PointerGuard.StaleFrame(frame) is { } stale) return stale;
                var button = Str(a, "button").Equals("right", StringComparison.OrdinalIgnoreCase) ? MouseButton.Right : MouseButton.Left;
                if (button == MouseButton.Left && await ConfirmGate.CheckPointAsync(p.Value, ct).ConfigureAwait(false) is { } denied) return denied;
                if (await PointerGuard.RunAsync([[p.Value]], frame, Bool(a, "other_window"), "geklikt",
                        () => MouseInput.ClickAsync(p.Value, button, Bool(a, "double") ? 2 : 1, ct)).ConfigureAwait(false) is { } outside) return outside;
                return ToolResult.Success($"Geklikt op {Int(a, "x", 0)},{Int(a, "y", 0)}.");
            },
        });
    }

    /// <summary>Waits (up to 3 s) until a freshly opened program handles input, so the next keys do not get lost while it loads.</summary>
    private static Task WaitUntilIdleAsync(int processId, CancellationToken ct) => Task.Run(() =>
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(processId); p.WaitForInputIdle(3000); }
        catch { /* no message loop or gone: nothing to wait for */ }
    }, ct);

    /// <summary>wait_for on text: give up once the screen has been calm this long without the text turning up.</summary>
    internal const int GiveUpWhenCalmMs = 5000;
    /// <summary>The same in a window whose text Vox cannot read (Photoshop, a drawing web app): it will not turn up.</summary>
    internal const int GiveUpUnreadableMs = 2500;

    internal const int ImplicitWaitMs = 3000, StableGiveUpMs = 1200, StrongMatch = 70;

    /// <summary>What the window does have, so the model can correct a misread name without an extra round.</summary>
    internal static string Suggestions(UiSnapshot? snap, bool textInputs)
    {
        if (snap is null || snap.Elements.Count == 0) return "Gebruik get_ui_elements om te zien wat er is.";
        var pick = snap.Elements.Where(e => e.Name.Length > 0 && (!textInputs || e.IsTextInput || e.IsDocument)).ToList();
        if (pick.Count == 0) pick = snap.Elements.Where(e => e.Name.Length > 0).ToList();
        // names only: these come from an unremembered search, so their numbers are not valid ids
        var lines = pick.Take(20).Select(e => $"{e.TypeName} \"{e.Name}\"");
        return "Wel aanwezig (gebruik een van deze namen): " + string.Join("; ", lines);
    }

    /// <summary>0–1000 normalised frame coordinates → physical screen pixels on that monitor.</summary>
    internal static Point? MapPoint(Rectangle monitor, int x, int y)
    {
        if (x is < 0 or > 1000 || y is < 0 or > 1000) return null;
        return new Point(
            monitor.X + (int)Math.Round(Math.Min(x, 999.5) / 1000.0 * monitor.Width),
            monitor.Y + (int)Math.Round(Math.Min(y, 999.5) / 1000.0 * monitor.Height));
    }

    private static async Task<(WindowInfo? Window, ToolResult? Fail)> TargetAsync(ComputerTools.EnsureUserFocus ensureUserFocus, CancellationToken ct)
    {
        if (WindowManager.IsInputBlockedByLockScreen()) return (null, ToolResult.Fail("Het scherm is vergrendeld."));
        var fg = WindowManager.Foreground();
        if (fg is null || WindowManager.IsOwnWindow(fg.Handle))
        {
            await ensureUserFocus().ConfigureAwait(false);
            await Task.Delay(60, ct).ConfigureAwait(false);
            fg = WindowManager.Foreground();
        }
        if (fg is null || WindowManager.IsOwnWindow(fg.Handle))
            return (null, ToolResult.Fail("Er is geen actief venster. Klik eerst op het juiste venster (of gebruik open_app of focus_window als die er zijn)."));
        // A focused popup (menu, translate bubble) belongs to its main window; the snapshot includes the popups anyway.
        return (WindowManager.Describe(UiAutomation.MainWindowOf(fg.Handle)) ?? fg, null);
    }

    private static async Task<(UiElement? Element, IReadOnlyList<UiElement> Alternatives, ToolResult? Fail)> ResolveAsync(
        UiAutomation uia, JsonObject a, bool preferTextInput, CancellationToken ct)
    {
        int id = Int(a, "id", 0);
        var name = Str(a, "name");
        if (id > 0)
        {
            var e = uia.Get(id);
            if (e is null) return (null, [], ToolResult.Fail($"Element {id} bestaat niet (meer). Vraag get_ui_elements opnieuw op."));
            var fg = Win32Foreground();
            if (fg != IntPtr.Zero && !UiAutomation.SameApp(uia.LatestWindow, fg))
                return (null, [], ToolResult.Fail("Er is intussen een ander programma actief; de nummers gelden niet meer. Vraag get_ui_elements opnieuw op."));
            return (e, [], null);
        }
        if (string.IsNullOrWhiteSpace(name)) return (null, [], ToolResult.Fail("Geef name of id op."));

        // Implicit wait: in a burst the element may belong to a dialog or page that is still opening.
        // A good match (exact, start of the name, or start of a word) is used at once; otherwise keep looking.
        // Gives up early when the window has shown the same elements for a while (nothing is opening).
        var q = WindowManager.Normalize(name);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        UiElement? best = null;
        IReadOnlyList<UiElement> alternatives = [];
        WindowInfo? window = null;
        UiSnapshot? lastSnap = null;
        string? signature = null;
        long stableSince = 0;
        while (true)
        {
            var fgInfo = WindowManager.Foreground();
            window = fgInfo is null || WindowManager.IsOwnWindow(fgInfo.Handle) ? null
                : WindowManager.Describe(UiAutomation.MainWindowOf(fgInfo.Handle)) ?? fgInfo;
            if (window is not null)
            {
                try
                {
                    var found = await uia.FindAsync(window.Handle, name, ct).ConfigureAwait(false);
                    (best, alternatives, lastSnap) = (found.Best, found.Alternatives, found.Snapshot);
                    if (found.Signature != signature) { signature = found.Signature; stableSince = waited.ElapsedMilliseconds; }
                }
                catch (InvalidOperationException) { best = null; signature = null; } // window closed while looking
                if (best is not null && preferTextInput && !best.IsTextInput && alternatives.FirstOrDefault(x => x.IsTextInput) is { } input)
                    (best, alternatives) = (input, alternatives.Where(x => x != input).Prepend(best).ToList());
                if (best is not null && UiAutomation.Matches(best, q) >= StrongMatch) break;
            }
            if (waited.ElapsedMilliseconds >= ImplicitWaitMs) break;
            if (signature is not null && waited.ElapsedMilliseconds - stableSince >= StableGiveUpMs) break;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
        if (window is null) return (null, [], ToolResult.Fail("Er is geen actief venster."));
        if (best is null)
            return (null, [], ToolResult.Fail($"Geen element '{name}' gevonden in '{window.Title}'. " + Suggestions(lastSnap, preferTextInput)));
        if (waited.ElapsedMilliseconds > 300) VoxLog.Write($"UIA: '{name}' gevonden na {waited.ElapsedMilliseconds} ms wachten");
        return (best, alternatives, null);
    }

    private static IntPtr Win32Foreground() => WindowManager.Foreground()?.Handle ?? IntPtr.Zero;

    private static JsonObject? Alternatives(IReadOnlyList<UiElement> alternatives) =>
        alternatives.Count == 0 ? null : new JsonObject
        {
            ["other_matches"] = string.Join("\n", alternatives.Select(x => x.Describe())),
        };

    private static string Label(UiElement e) => e.Name.Length > 0 ? $"{e.TypeName} '{e.Name}'" : $"{e.TypeName} [{e.Id}]";

    private static string Target(JsonObject a) =>
        Str(a, "name") is { Length: > 0 } n ? $"“{n}”" : Int(a, "id", 0) is > 0 and var id ? $"[{id}]" : "element";

    private static string Short(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
