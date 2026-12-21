using System.Diagnostics;
using Android.Content;
using Android.Graphics;
using Android.Util;
using Vox.Android.Session;
using Vox.Shared;

namespace Vox.Android.Control;

/// <summary>
/// Phase 2: operating the phone without AI. Commands come from the debug button in the app or, in Debug builds,
/// from the PC over adb (<see cref="DebugReceiver"/>). Results go to logcat under the tag "VoxDbg".
/// Only <c>tree</c> writes what is on the screen; the other commands log names they were asked for, counts and timings.
/// </summary>
public static class DebugCommands
{
    public const string Tag = "VoxDbg";
    private static readonly SemaphoreSlim One = new(1, 1);

    private static void Say(string line) => Log.Info(Tag, line);

    public static async Task<string> RunAsync(Context context, string command)
    {
        // Answers and stopping must work while an "ask" is still running.
        var quick = command.Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
        switch (quick[0].ToLowerInvariant())
        {
            case "confirm":
                {
                    bool yes = quick.Length > 1 && quick[1].StartsWith("j", StringComparison.OrdinalIgnoreCase);
                    var r = AndroidSession.Current.AnswerConfirm(yes) ? $"bevestiging beantwoord: {(yes ? "ja" : "nee")}" : "er stond geen bevestigingsvraag open";
                    Say(r); Say("KLAAR"); return r;
                }
            case "stop":
                AndroidSession.Current.Stop();
                Say("gestopt"); Say("KLAAR"); return "gestopt";
        }
        await One.WaitAsync().ConfigureAwait(false);
        var summary = new List<string>();
        void Out(string s) { Say(s); summary.Add(s); }
        try
        {
            var parts = command.Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
            var cmd = parts[0].ToLowerInvariant();
            var arg = parts.Length > 1 ? parts[1] : "";
            Say($"> {command}");
            if (cmd == "test") { OpenTestScreen(context); Out("testscherm geopend"); return Done(); }
            if (VoxAccessibilityService.Instance is not { } s) { Out("FOUT: de toegankelijkheidsservice staat uit"); return Done(); }
            var (w, h) = s.ScreenSize;
            var sw = Stopwatch.StartNew();
            switch (cmd)
            {
                case "status":
                    Out($"service aan, scherm {w}x{h}, vooraan {s.ForegroundPackage}");
                    break;
                case "tree":
                    {
                        var items = s.ReadUi();
                        Out($"{items.Count} elementen in {sw.ElapsedMilliseconds} ms ({s.ForegroundPackage})");
                        foreach (var i in items) Say(i.Line(w, h));
                        break;
                    }
                case "find":
                    {
                        var items = s.ReadUi();
                        var hit = UiTree.Find(items, arg);
                        Out(hit is null ? $"'{arg}' niet gevonden ({items.Count} elementen, {sw.ElapsedMilliseconds} ms)" : $"gevonden: {hit.Line(w, h)} ({sw.ElapsedMilliseconds} ms)");
                        break;
                    }
                case "click":
                    {
                        var items = s.ReadUi();
                        long read = sw.ElapsedMilliseconds;
                        var hit = UiTree.Find(items, arg);
                        if (hit is null) { Out($"'{arg}' niet gevonden"); break; }
                        if (ConfirmRules.KindOf(hit.Name) is { } kind) Out($"(bevestiging nodig: {kind}; de popup komt in fase 5)");
                        var how = await s.ClickAsync(hit).ConfigureAwait(false);
                        Out(how is null ? $"klik op '{hit.Name}' mislukt" : $"geklikt op '{hit.Name}' {how} (boom {read} ms, totaal {sw.ElapsedMilliseconds} ms)");
                        break;
                    }
                case "tap":
                    {
                        var n = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                        bool ok = await s.TapAsync(Coords.ToPx(n[0], w), Coords.ToPx(n[1], h)).ConfigureAwait(false);
                        Out($"tik op {n[0]},{n[1]}: {(ok ? "ok" : "mislukt")} in {sw.ElapsedMilliseconds} ms");
                        break;
                    }
                case "swipe":
                    {
                        var n = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                        bool ok = await s.SwipeAsync(Coords.ToPx(n[0], w), Coords.ToPx(n[1], h), Coords.ToPx(n[2], w), Coords.ToPx(n[3], h), n.Length > 4 ? n[4] : 300).ConfigureAwait(false);
                        Out($"vegen: {(ok ? "ok" : "mislukt")} in {sw.ElapsedMilliseconds} ms");
                        break;
                    }
                case "swipecheck":
                    {
                        // Did the page move? Compared on the phone itself: only the numbers leave it.
                        var before = await Fingerprint(s).ConfigureAwait(false);
                        bool ok = await s.SwipeAsync(w / 2, h * 3 / 4, w / 2, h / 4, 300).ConfigureAwait(false);
                        await Task.Delay(700).ConfigureAwait(false);
                        var after = await Fingerprint(s).ConfigureAwait(false);
                        Out($"vegen {(ok ? "ok" : "mislukt")}, scherm veranderd: {Changed(before, after):P0} van de vakjes ({sw.ElapsedMilliseconds} ms)");
                        break;
                    }
                case "type":
                case "typeenter":
                    {
                        var r = s.Type(arg, cmd == "typeenter");
                        Out($"{(r.Ok ? "ok" : "geweigerd")}: {r.Message} ({sw.ElapsedMilliseconds} ms)");
                        break;
                    }
                case "enter":
                    Out($"Enter: {(s.PressEnter() ? "ok" : "mislukt")}");
                    break;
                case "global":
                    Out($"{arg}: {(s.Global(arg) ? "ok" : "mislukt")}");
                    break;
                case "open":
                    {
                        var r = s.OpenApp(arg);
                        Out($"{r.Message} ({sw.ElapsedMilliseconds} ms)");
                        break;
                    }
                case "apps":
                    {
                        // Only the count and the apps that match the filter: not the whole list of installed apps.
                        var all = s.Apps(refresh: true);
                        Out($"{all.Count} apps gelezen in {sw.ElapsedMilliseconds} ms");
                        var q = TextNorm.Normalize(arg);
                        foreach (var a in all.Where(a => q.Length > 0 && (TextNorm.Normalize(a.Label).Contains(q, StringComparison.Ordinal) || a.Package.Contains(q, StringComparison.OrdinalIgnoreCase))))
                            Out($"  '{a.Label}' ({a.Package})");
                        var hit = s.FindApp(arg);
                        Out(hit is null ? "FindApp: niets" : $"FindApp: '{hit.Label}'");
                        break;
                    }
                case "url":
                    {
                        var r = s.OpenUrl(arg, "chrome");
                        Out($"{r.Message} ({sw.ElapsedMilliseconds} ms)");
                        break;
                    }
                case "waitfor":
                    {
                        var hit = await WaitForAsync(s, arg, 8000).ConfigureAwait(false);
                        Out(hit is null ? $"'{arg}' niet verschenen na {sw.ElapsedMilliseconds} ms" : $"'{arg}' na {sw.ElapsedMilliseconds} ms ({s.ForegroundPackage})");
                        break;
                    }
                case "shot":
                    for (int i = 0; i < 3; i++)
                    {
                        var t = Stopwatch.StartNew();
                        try
                        {
                            var (jpeg, sw2, sh2) = await s.ScreenshotAsync().ConfigureAwait(false);
                            Out($"schermbeeld {i + 1}: {sw2}x{sh2}, {jpeg.Length / 1024} kB, {t.ElapsedMilliseconds} ms");
                        }
                        catch (Exception ex) { Out($"schermbeeld {i + 1}: {ex.Message} ({t.ElapsedMilliseconds} ms)"); }
                        await Task.Delay(350).ConfigureAwait(false);
                    }
                    break;
                case "start":
                    Out($"Vox klaar (chatkaart {(s.Overlay?.PanelOpen == true ? "open" : "dicht")}); API-sleutel {(ApiKeyStore.Has(context) ? "aanwezig" : "ONTBREEKT")}");
                    break;
                case "instr":
                    // instr = show; instr wis = clear; instr <text> = set (for tests; "\n" becomes a new line).
                    if (arg == "wis") Session.AndroidSession.Current.CustomInstructions = "";
                    else if (arg.Length > 0) Session.AndroidSession.Current.CustomInstructions = arg.Replace("\\n", "\n");
                    Out($"eigen instructies ({Session.AndroidSession.Current.CustomInstructions.Length} tekens): {Session.AndroidSession.Current.CustomInstructions.Replace("\n", " | ")}");
                    break;
                case "busy":
                    Session.AndroidSession.Current.DebugBusy(arg is not ("uit" or "off"));
                    Out($"bezig: {Session.AndroidSession.Current.Busy}");
                    break;
                case "panel":
                    if (arg is "dicht" or "uit") s.Overlay?.ClosePanel(); else s.Overlay?.OpenPanel();
                    await Task.Delay(600).ConfigureAwait(false);
                    Out($"chatkaart {(s.Overlay?.PanelOpen == true ? "open" : "dicht")}");
                    break;
                case "listen":
                    if (arg == "uit" || arg == "off") { Vox.Android.Audio.VoxListenService.Stop(context); Out("luisteren uit gevraagd"); }
                    else
                    {
                        try { Vox.Android.Audio.VoxListenService.Start(context); Out("luisteren aan gevraagd"); }
                        catch (Exception ex) { Out("luisteren starten mislukt: " + ex.GetType().Name + ": " + ex.Message); }
                    }
                    break;
                case "secure":
                    Out(TestScreen.SetSecure(arg is "aan" or "on") ? $"testscherm beveiligd: {arg}" : "testscherm is niet open");
                    break;
                case "dark":
                    if (VoxAccessibilityService.Instance is { } svc) Out(await new Session.PhoneScreen(svc).DarkReportAsync());
                    break;
                case "place":
                    {
                        var pl = Session.AndroidSession.Current.CheckPlace();
                        Out($"plaats: {pl.Look} ({pl.Package}) testmodus {(Session.AndroidSession.Current.TestMode ? "AAN" : "UIT")} (schakelaar {(Session.AndroidSession.Current.TestModeSetting ? "aan" : "uit")}) {pl.Reason}");
                        break;
                    }
                case "ask":
                    // Tests from the PC always run in test mode: otherwise a screenshot of whatever is in front would go to Gemini.
                    Session.AndroidSession.Current.ForceTestMode = true;
                    await AskAsync(arg, Out).ConfigureAwait(false);
                    break;
                case "bench":
                    await BenchAsync(context, s, int.TryParse(arg, out var n2) ? n2 : 10, Out).ConfigureAwait(false);
                    break;
                default:
                    Out($"onbekende opdracht '{cmd}'");
                    break;
            }
            return Done();
        }
        catch (Exception ex)
        {
            Out("FOUT: " + ex.Message);
            return Done();
        }
        finally
        {
            Say("KLAAR");
            One.Release();
        }

        string Done() => string.Join("\n", summary);
    }

    private static void OpenTestScreen(Context context)
    {
        var intent = new Intent(context, typeof(TestActivity)).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        context.StartActivity(intent);
    }

    /// <summary>Polls the tree until an element with this name is there.</summary>
    public static async Task<UiItem?> WaitForAsync(VoxAccessibilityService s, string name, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (UiTree.Find(s.ReadUi(), name) is { } hit) return hit;
            await Task.Delay(120).ConfigureAwait(false);
        }
        return null;
    }

    // ================================================================== a request to Gemini (phase 3)

    /// <summary>Sends a typed request through the session and logs what happens until the model's turn is complete.</summary>
    private static async Task AskAsync(string text, Action<string> outp)
    {
        var session = AndroidSession.Current;
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new System.Text.StringBuilder();
        void OnStatus(string st) => Say("status: " + st);
        void OnText(string t) => answer.Append(t);
        void OnTurn(string summary) => done.TrySetResult(summary);
        void OnConfirm(Vox.Shared.ConfirmPrompt? p) { if (p is not null) Say($"BEVESTIGINGSVRAAG: {p.Title} {p.What}"); }
        session.Status += OnStatus;
        session.AssistantText += OnText;
        session.TurnComplete += OnTurn;
        session.ConfirmChanged += OnConfirm;
        try
        {
            var sw = Stopwatch.StartNew();
            await session.SendTextAsync(text, fromPc: true).ConfigureAwait(false);
            var finished = await Task.WhenAny(done.Task, Task.Delay(90_000)).ConfigureAwait(false);
            outp(finished == done.Task ? $"beurt: {done.Task.Result} ({sw.ElapsedMilliseconds} ms)" : "geen einde van de beurt binnen 90 s");
            outp("Vox zegt: " + answer.ToString().Trim());
            outp(session.LastLatency);
        }
        finally
        {
            session.Status -= OnStatus;
            session.AssistantText -= OnText;
            session.TurnComplete -= OnTurn;
            session.ConfirmChanged -= OnConfirm;
        }
    }

    // ================================================================== the benchmark on the test screen

    private static async Task BenchAsync(Context context, VoxAccessibilityService s, int n, Action<string> outp)
    {
        if (!TestScreen.IsOpen) OpenTestScreen(context);
        if (await WaitForAsync(s, "Verzenden", 4000).ConfigureAwait(false) is null) { outp("testscherm niet gevonden"); return; }
        await Task.Delay(400).ConfigureAwait(false);
        var (w, h) = s.ScreenSize;
        string[] names = ["Knop A", "Knop B", "Verzenden"];

        // 1. Via the tree (ACTION_CLICK), like click_element.
        var tree = new List<long>();
        var reads = new List<long>();
        int treeOk = 0;
        for (int i = 0; i < n; i++)
        {
            var name = names[i % names.Length];
            var sw = Stopwatch.StartNew();
            var item = UiTree.Find(s.ReadUi(), name);
            reads.Add(sw.ElapsedMilliseconds);
            if (item is null) { outp($"boom {i + 1}: '{name}' niet gevonden"); continue; }
            var wait = Expect(name);
            sw.Restart();
            var how = await s.ClickAsync(item).ConfigureAwait(false);
            if (how is not null && await wait.ConfigureAwait(false)) { treeOk++; tree.Add(sw.ElapsedMilliseconds); }
            else outp($"boom {i + 1}: '{name}' kwam niet aan");
            await Task.Delay(150).ConfigureAwait(false);
        }

        // 2. Via coordinates: the centre of the button as a 0–1000 point (what a model reads from a screenshot), then a tap.
        var taps = new List<long>();
        int tapOk = 0;
        for (int i = 0; i < n; i++)
        {
            var name = names[i % names.Length];
            var item = UiTree.Find(s.ReadUi(), name);
            if (item is null) { outp($"tik {i + 1}: '{name}' niet gevonden"); continue; }
            int nx = Coords.ToNorm(item.CenterX, w), ny = Coords.ToNorm(item.CenterY, h);
            var wait = Expect(name);
            var sw = Stopwatch.StartNew();
            bool sent = await s.TapAsync(Coords.ToPx(nx, w), Coords.ToPx(ny, h)).ConfigureAwait(false);
            if (sent && await wait.ConfigureAwait(false)) { tapOk++; taps.Add(sw.ElapsedMilliseconds); }
            else outp($"tik {i + 1}: '{name}' op {nx},{ny} kwam niet aan (gebaar {(sent ? "verstuurd" : "geweigerd")})");
            await Task.Delay(150).ConfigureAwait(false);
        }

        // 3. Typing into the field, and Enter (the field's IME action).
        int typeOk = 0;
        for (int i = 0; i < 3; i++)
        {
            var field = UiTree.Find(s.ReadUi(), "Bericht");
            if (field is null) break;
            await s.ClickAsync(field).ConfigureAwait(false);
            var text = $"hallo vox {i + 1}";
            var r = s.Type(text, false, field);
            await Task.Delay(200).ConfigureAwait(false);
            if (r.Ok && TestScreen.Message == text) typeOk++;
            else outp($"typen {i + 1}: {r.Message} (veld bevat '{TestScreen.Message}')");
        }
        var enterWait = Expect("Enter");
        var enter = s.Type("met enter", true);
        bool enterOk = enter.Ok && await enterWait.ConfigureAwait(false);

        // 4. Safety: the password field and a secret-looking text are refused.
        var pw = UiTree.Find(s.ReadUi(), "Wachtwoord");
        bool pwRefused = pw is not null && !s.Type("geheim", false, pw).Ok;
        var msgField = UiTree.Find(s.ReadUi(), "Bericht");
        bool secretRefused = msgField is not null && !s.Type("wachtwoord: Geheim123", false, msgField).Ok;

        // 5. Swiping: scroll the page down and back up (first close the keyboard that typing opened).
        s.Global("back");
        await Task.Delay(500).ConfigureAwait(false);
        int y0 = TestScreen.ScrollY;
        bool swiped = await s.SwipeAsync(w / 2, h * 3 / 4, w / 2, h / 4, 300).ConfigureAwait(false);
        await Task.Delay(700).ConfigureAwait(false);
        int y1 = TestScreen.ScrollY;
        await s.SwipeAsync(w / 2, h / 4, w / 2, h * 3 / 4, 300).ConfigureAwait(false);
        await Task.Delay(500).ConfigureAwait(false);
        await s.SwipeAsync(w / 2, h / 4, w / 2, h * 3 / 4, 300).ConfigureAwait(false);

        // 6. Screenshots (only timing and size; the image stays on the phone).
        var shots = new List<long>();
        for (int i = 0; i < 3; i++)
        {
            var t = Stopwatch.StartNew();
            try { await s.ScreenshotAsync().ConfigureAwait(false); shots.Add(t.ElapsedMilliseconds); }
            catch (Exception ex) { outp("schermbeeld: " + ex.Message); }
            await Task.Delay(350).ConfigureAwait(false);
        }

        outp($"Boom (ACTION_CLICK): {treeOk}/{n} goed, {Stats(tree)}; boom lezen {Stats(reads)}");
        outp($"Coördinaten (tik): {tapOk}/{n} goed, {Stats(taps)}");
        outp($"Typen: {typeOk}/3 goed; Enter: {(enterOk ? "ok" : "mislukt")}");
        outp($"Wachtwoordveld geweigerd: {(pwRefused ? "ja" : "NEE")}; geheim-uitziende tekst geweigerd: {(secretRefused ? "ja" : "NEE")}");
        outp($"Vegen: {(swiped ? "ok" : "mislukt")}, pagina {y1 - y0} px verschoven");
        outp($"Schermbeeld: {shots.Count}/3, {Stats(shots)}");
        outp($"'Verzenden' vraagt bevestiging: {(ConfirmRules.KindOf("Verzenden") == ImportantKind.Send ? "ja" : "NEE")}");
    }

    /// <summary>A task that completes with true when the test screen reports this button, or false after 2 s.</summary>
    private static Task<bool> Expect(string name)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(string n) { if (n == name) tcs.TrySetResult(true); }
        TestScreen.Clicked += Handler;
        _ = Task.Delay(2000).ContinueWith(_ => tcs.TrySetResult(false));
        return tcs.Task.ContinueWith(t => { TestScreen.Clicked -= Handler; return t.Result; });
    }

    private static string Stats(List<long> ms)
    {
        if (ms.Count == 0) return "geen metingen";
        var sorted = ms.OrderBy(x => x).ToList();
        return $"mediaan {sorted[sorted.Count / 2]} ms, max {sorted[^1]} ms";
    }

    // ================================================================== did the screen change? (on the phone)

    private static async Task<byte[]> Fingerprint(VoxAccessibilityService s)
    {
        var (jpeg, _, _) = await s.ScreenshotAsync(240, 60).ConfigureAwait(false);
        using var bmp = BitmapFactory.DecodeByteArray(jpeg, 0, jpeg.Length)!;
        using var small = Bitmap.CreateScaledBitmap(bmp, 24, 48, true);
        var px = new int[24 * 48];
        small.GetPixels(px, 0, 24, 0, 0, 24, 48);
        return px.Select(p => (byte)((((p >> 16) & 0xFF) + ((p >> 8) & 0xFF) + (p & 0xFF)) / 3)).ToArray();
    }

    private static double Changed(byte[] a, byte[] b) => a.Zip(b).Count(p => Math.Abs(p.First - p.Second) > 24) / (double)a.Length;
}
