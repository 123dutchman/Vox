using System.Drawing;
using System.Globalization;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Vision;
using static Vox.Core.Tools.ToolRegistry;

namespace Vox.Core.Tools;

/// <summary>Dragging and drawing with the mouse, in 0–1000 coordinates on the last screenshot.</summary>
public static class DrawTools
{
    public const string Guide = """
        ## Tekenen en slepen
        - Kies gereedschap en kleur met click_element op naam (in Paint bijv. "Potlood", "Penselen", "Rood"; kleuren hebben Nederlandse namen). Geeft get_ui_elements geen namen, gebruik dan de sneltoets van het programma (zoek die op als je hem niet zeker weet).
        - draw_shape en draw_path slepen met ingedrukte muis: dat tekent alleen met een penseel of potlood. Met een vormgereedschap wordt elke streep een eigen vorm; teken daarmee alleen een rechthoek of ellips met drag van hoek naar hoek (in Paint daarna enter). Rechte lijnen en rechthoeken met draw_shape, schuine of eigen vormen met draw_path.
        - Zet het tekenvlak eerst passend in het venster en bepaal op het schermbeeld de randen van het witte vlak (0-1000). Plan alles daarbinnen met minstens 5% marge; losse dingen naast elkaar zonder overlap (huis links, boom rechts).
        - Controleer bij een penseel dikte, dekking en hardheid: een duidelijke lijn is ongeveer 0,3% van de documentbreedte, volle dekking, harde rand.
        - Plan een figuur vanuit het hoofddeel en zijn randen (links = x − width/2, boven = y − height/2, enz.), zodat de delen precies aansluiten. Voorbeeld huisje met het midden van het vlak op 500,560: muur rectangle x=500 y=600 width=300 height=240 (x 350–650, y 480–720); dak draw_path "350,480; 500,340; 650,480"; deur rectangle x=500 y=660 width=60 height=120; raam square x=420 y=560 width=50. Schaal dit naar het echte vlak.
        - Kijk voordat je tekent: opent er eerst een programma, document of dialoogvenster, stuur dat in de ene beurt en teken pas na het nieuwe schermbeeld. Handel dialoogvensters en popups eerst af.
        - Na elke vorm zie je het resultaat. Klopt iets niet, ctrl+z en opnieuw: ctrl+z draait alleen de laatste tekenstap terug (het kiezen van kleur of gereedschap telt niet als stap).
        """;

    public static readonly string[] Shapes = ["line", "rectangle", "square", "circle", "ellipse", "triangle", "star", "heart", "arrow"];

    public static void Register(ToolRegistry r, ComputerTools.EnsureUserFocus ensureUserFocus, Func<bool> screenSharing, Func<ScreenFrame?> lastFrame)
    {
        r.Add(new ToolDefinition
        {
            Name = "draw_shape",
            Description = "Teken een vorm met de muis (ingedrukt slepen), bijv. in Paint. Midden en maat op het laatste schermbeeld, 0 tot 1000.",
            Parameters = Schema(
                ("shape", "STRING", "Een van: " + string.Join(", ", Shapes) + ".", true),
                ("x", "INTEGER", "Midden horizontaal, 0-1000.", true),
                ("y", "INTEGER", "Midden verticaal, 0-1000.", true),
                ("width", "INTEGER", "Breedte op de 0-1000-schaal van de schermbreedte.", true),
                ("height", "INTEGER", "Hoogte op de 0-1000-schaal van de schermhoogte. Weglaten bij cirkel en vierkant: die worden echt rond en vierkant.", false),
                ("rotation", "INTEGER", "Optioneel: draaien in graden met de klok mee (bij lijn en pijl: de richting, 0 = naar rechts).", false)),
            Display = a => $"{ShapeName(Str(a, "shape"))} tekenen",
            ScreenSettleMs = 200,
            AlwaysSendScreen = true,
            Timeout = TimeSpan.FromSeconds(30),
            Handler = async (a, ct) =>
            {
                var (frame, fail) = await PrepareAsync(ensureUserFocus, screenSharing, lastFrame, ct).ConfigureAwait(false);
                if (frame is null) return fail!;
                var shape = Str(a, "shape").ToLowerInvariant();
                if (!Shapes.Contains(shape)) return ToolResult.Fail("Onbekende vorm. Kies uit: " + string.Join(", ", Shapes) + ".");
                var m = frame.Region;
                var center = UiTools.MapPoint(m, Int(a, "x", -1), Int(a, "y", -1));
                if (center is null) return ToolResult.Fail("x en y moeten tussen 0 en 1000 liggen.");
                int wNorm = Int(a, "width", 0);
                if (wNorm is < 2 or > 1000) return ToolResult.Fail("width moet tussen 2 en 1000 liggen.");
                double w = wNorm / 1000.0 * m.Width;
                int hNorm = Int(a, "height", 0);
                double h = hNorm > 0 ? hNorm / 1000.0 * m.Height : (shape is "line" or "arrow" ? 0 : w);
                if (shape is "circle" or "square") h = hNorm > 0 ? Math.Min(w, h) : w;
                if (shape is "circle" or "square") w = Math.Min(w, h);
                var strokes = ShapeStrokes(shape, center.Value, w, h, Int(a, "rotation", 0)).Select(s => Clip(s, m)).ToList();
                if (await PointerGuard.RunAsync(strokes.Cast<IReadOnlyList<Point>>().ToList(), frame, false, "getekend", async () =>
                    {
                        foreach (var stroke in strokes)
                            await MouseInput.DragAsync(stroke, MouseButton.Left, ct, holdMs: 60, pace: MouseInput.DrawPace.Drawing).ConfigureAwait(false);
                    }).ConfigureAwait(false) is { } outside) return outside;
                return ToolResult.Success($"{ShapeName(shape)} getekend, {Extent(strokes, m)}. Kijk op het schermbeeld of de vorm helemaal binnen het tekenvlak staat.");
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "draw_path",
            Description = "Teken een lijn met de muis door een reeks punten (ingedrukt slepen), bijv. in Paint. Punten op het laatste schermbeeld, 0 tot 1000.",
            Parameters = Schema(
                ("points", "STRING", "Punten als 'x,y; x,y; ...', bijv. '400,300; 500,250; 600,300'. Minimaal 2, maximaal 200.", true),
                ("closed", "BOOLEAN", "Terug naar het eerste punt om de vorm te sluiten.", false)),
            Display = a => "lijn tekenen",
            ScreenSettleMs = 200,
            AlwaysSendScreen = true,
            Timeout = TimeSpan.FromSeconds(30),
            Handler = async (a, ct) =>
            {
                var (frame, fail) = await PrepareAsync(ensureUserFocus, screenSharing, lastFrame, ct).ConfigureAwait(false);
                if (frame is null) return fail!;
                var pts = ParsePoints(Str(a, "points"));
                if (pts is null || pts.Count is < 2 or > 200) return ToolResult.Fail("Geef 2 tot 200 punten als 'x,y; x,y', met waarden van 0 tot 1000.");
                var path = pts.Select(p => UiTools.MapPoint(frame.Region, p.X, p.Y)!.Value).ToList();
                if (Bool(a, "closed")) path.Add(path[0]);
                if (await PointerGuard.RunAsync([path], frame, false, "getekend",
                        () => MouseInput.DragAsync(path, MouseButton.Left, ct, holdMs: 60, pace: MouseInput.DrawPace.Drawing)).ConfigureAwait(false) is { } outside) return outside;
                return ToolResult.Success($"Lijn door {pts.Count} punten getekend, {Extent([path], frame.Region)}.");
            },
        });

        r.Add(new ToolDefinition
        {
            Name = "drag",
            Description = "Sleep met de muis van het ene punt naar het andere (knop ingedrukt houden), bijv. een bestand naar een map, een schuifregelaar, of in Paint een vorm van hoek tot hoek. Punten op het laatste schermbeeld, 0 tot 1000.",
            Parameters = Schema(
                ("from_x", "INTEGER", "Start horizontaal, 0-1000.", true),
                ("from_y", "INTEGER", "Start verticaal, 0-1000.", true),
                ("to_x", "INTEGER", "Eind horizontaal, 0-1000.", true),
                ("to_y", "INTEGER", "Eind verticaal, 0-1000.", true),
                ("button", "STRING", "'left' (standaard) of 'right'.", false)),
            Display = a => $"slepen van {Int(a, "from_x", 0)},{Int(a, "from_y", 0)} naar {Int(a, "to_x", 0)},{Int(a, "to_y", 0)}",
            ScreenSettleMs = 250,
            AlwaysSendScreen = true,
            Timeout = TimeSpan.FromSeconds(10),
            Handler = async (a, ct) =>
            {
                var (frame, fail) = await PrepareAsync(ensureUserFocus, screenSharing, lastFrame, ct).ConfigureAwait(false);
                if (frame is null) return fail!;
                var m = frame.Region;
                var from = UiTools.MapPoint(m, Int(a, "from_x", -1), Int(a, "from_y", -1));
                var to = UiTools.MapPoint(m, Int(a, "to_x", -1), Int(a, "to_y", -1));
                if (from is null || to is null) return ToolResult.Fail("Alle coördinaten moeten tussen 0 en 1000 liggen.");
                var button = Str(a, "button").Equals("right", StringComparison.OrdinalIgnoreCase) ? MouseButton.Right : MouseButton.Left;
                // a small first step starts the drag in apps with a drag threshold, then the real move
                var start = new Point(from.Value.X + Math.Sign(to.Value.X - from.Value.X) * 6, from.Value.Y + Math.Sign(to.Value.Y - from.Value.Y) * 6);
                if (await PointerGuard.RunAsync([[from.Value, to.Value]], frame, false, "gesleept",
                        () => MouseInput.DragAsync([from.Value, start, to.Value], button, ct, holdMs: 150)).ConfigureAwait(false) is { } outside) return outside;
                return ToolResult.Success("Gesleept.");
            },
        });
    }

    private static async Task<(ScreenFrame? Frame, ToolResult? Fail)> PrepareAsync(ComputerTools.EnsureUserFocus ensureUserFocus,
        Func<bool> screenSharing, Func<ScreenFrame?> lastFrame, CancellationToken ct)
    {
        if (!screenSharing()) return (null, ToolResult.Fail("Scherm delen staat uit, dus Vox weet niet waar het moet tekenen of slepen. Zet scherm delen aan (het oog in de balk)."));
        if (lastFrame() is not { } frame) return (null, ToolResult.Fail("Er is nog geen schermbeeld. Gebruik eerst look_at_screen."));
        var check = await ComputerTools.PrepareInputAsync(ensureUserFocus, ct).ConfigureAwait(false);
        if (check is not null) return (null, check);
        if (ScreenFreshness.Check() is { } unseen) return (null, unseen);
        return PointerGuard.StaleFrame(frame) is { } stale ? (null, stale) : (frame, null);
    }

    /// <summary>"x,y; x,y" (also "x y, x y" or "(x,y) (x,y)") → points, or null when malformed or out of range.</summary>
    internal static List<Point>? ParsePoints(string s)
    {
        var nums = System.Text.RegularExpressions.Regex.Matches(s, @"-?\d+(\.\d+)?")
            .Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        if (nums.Count < 4 || nums.Count % 2 != 0) return null;
        var pts = new List<Point>();
        for (int i = 0; i < nums.Count; i += 2)
        {
            if (nums[i] is < 0 or > 1000 || nums[i + 1] is < 0 or > 1000) return null;
            pts.Add(new Point((int)Math.Round(nums[i]), (int)Math.Round(nums[i + 1])));
        }
        return pts;
    }

    /// <summary>The strokes (each one press–move–release) for a shape around <paramref name="c"/>, in screen pixels.</summary>
    internal static List<List<Point>> ShapeStrokes(string shape, Point c, double w, double h, int rotationDeg = 0)
    {
        double rx = w / 2, ry = h / 2;
        List<(double X, double Y)> P(params (double, double)[] p) => [.. p];
        var strokes = new List<List<(double X, double Y)>>();
        switch (shape)
        {
            case "line":
                strokes.Add(P((-rx, 0), (rx, 0)));
                break;
            case "arrow":
                double head = Math.Max(8, Math.Min(w * 0.25, 60));
                strokes.Add(P((-rx, 0), (rx, 0)));
                strokes.Add(P((rx - head, -head * 0.6), (rx, 0), (rx - head, head * 0.6)));
                break;
            case "rectangle" or "square":
                strokes.Add(P((-rx, -ry), (rx, -ry), (rx, ry), (-rx, ry), (-rx, -ry)));
                break;
            case "triangle":
                strokes.Add(P((0, -ry), (rx, ry), (-rx, ry), (0, -ry)));
                break;
            case "star":
            {
                var s = new List<(double, double)>();
                for (int i = 0; i <= 10; i++)
                {
                    double ang = -Math.PI / 2 + i * Math.PI / 5, k = i % 2 == 0 ? 1 : 0.4;
                    s.Add((Math.Cos(ang) * rx * k, Math.Sin(ang) * ry * k));
                }
                strokes.Add(s);
                break;
            }
            case "heart":
            {
                var s = new List<(double, double)>();
                for (int i = 0; i <= 72; i++)
                {
                    double t = i * 2 * Math.PI / 72;
                    double x = 16 * Math.Pow(Math.Sin(t), 3);
                    double y = -(13 * Math.Cos(t) - 5 * Math.Cos(2 * t) - 2 * Math.Cos(3 * t) - Math.Cos(4 * t));
                    s.Add((x / 16 * rx, (y - 2.5) / 14.5 * ry)); // y spans about -12..17 → centred
                }
                strokes.Add(s);
                break;
            }
            default: // circle, ellipse
            {
                int n = Math.Clamp((int)(Math.PI * (rx + ry) / 6), 24, 180);
                var s = new List<(double, double)>();
                for (int i = 0; i <= n; i++)
                {
                    double ang = i * 2 * Math.PI / n;
                    s.Add((Math.Cos(ang) * rx, Math.Sin(ang) * ry));
                }
                strokes.Add(s);
                break;
            }
        }
        double rad = rotationDeg * Math.PI / 180, cos = Math.Cos(rad), sin = Math.Sin(rad);
        return strokes.Select(st => st.Select(p => new Point(
            (int)Math.Round(c.X + p.X * cos - p.Y * sin),
            (int)Math.Round(c.Y + p.X * sin + p.Y * cos))).ToList()).ToList();
    }

    /// <summary>"van x1,y1 tot x2,y2" in 0–1000 coordinates, so the model can compare it with what it sees.</summary>
    internal static string Extent(IEnumerable<List<Point>> strokes, Rectangle m)
    {
        var all = strokes.SelectMany(s => s).ToList();
        int N(int v, int origin, int size) => (int)Math.Round((v - origin) * 1000.0 / size);
        return $"van {N(all.Min(p => p.X), m.X, m.Width)},{N(all.Min(p => p.Y), m.Y, m.Height)} tot {N(all.Max(p => p.X), m.X, m.Width)},{N(all.Max(p => p.Y), m.Y, m.Height)}";
    }

    private static List<Point> Clip(List<Point> stroke, Rectangle m) =>
        stroke.Select(p => new Point(Math.Clamp(p.X, m.Left, m.Right - 1), Math.Clamp(p.Y, m.Top, m.Bottom - 1))).ToList();

    private static string ShapeName(string shape) => shape.ToLowerInvariant() switch
    {
        "line" => "lijn", "rectangle" => "rechthoek", "square" => "vierkant", "circle" => "cirkel", "ellipse" => "ellips",
        "triangle" => "driehoek", "star" => "ster", "heart" => "hart", "arrow" => "pijl", var s => s,
    };
}
