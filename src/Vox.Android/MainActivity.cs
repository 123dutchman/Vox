using System.Text.Json.Nodes;
using Android.Util;
using Vox.Gemini;
using Vox.Shared;

namespace Vox.Android;

[Activity(Label = "@string/app_name", MainLauncher = true)]
public class MainActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var text = new TextView(this) { TextSize = 16 };
        text.SetPadding(48, 160, 48, 48);
        text.Text = SelfCheck();
        SetContentView(text);
    }

    /// <summary>Fase 1: draait de gedeelde code (Vox.Shared, Vox.Gemini) op de telefoon zelf, zonder netwerk.</summary>
    private static string SelfCheck()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var checks = new List<(string Name, bool Ok)>
        {
            ("Verzenden = versturen", ConfirmRules.KindOf("Verzenden") == ImportantKind.Send),
            ("Bestelling plaatsen = kopen", ConfirmRules.KindOf("Bestelling plaatsen") == ImportantKind.Buy),
            ("'ja, doe maar' = ja", ConfirmRules.ParseSpoken("ja, doe maar") == true),
            ("'ja, nee wacht' = nee", ConfirmRules.ParseSpoken("ja, nee wacht") == false),
            ("'Vox, hou op' = stop", SpokenStop.IsStop("Vox, hou op")),
            ("'stop het in de map' ≠ stop", !SpokenStop.IsStop("stop het in de map")),
            ("wachtwoord wordt geweigerd", MemoryText.LooksSecret("wachtwoord: Geheim123")),
            ("Gemini-bericht lezen", LiveProtocol.Parse("{\"setupComplete\":{}}"u8).Count == 1),
        };
        var tools = new ToolRegistry();
        tools.Add(new ToolDefinition
        {
            Name = "tap", Description = "Tik op een punt",
            Parameters = ToolRegistry.Schema(("x", "INTEGER", "0-1000", true), ("y", "INTEGER", "0-1000", true)),
            Handler = (_, _) => Task.FromResult(ToolResult.Success("ok")),
        });
        checks.Add(("tool-declaratie", tools.Declarations("BLOCKING")[0]["behavior"]?.GetValue<string>() == "BLOCKING"));
        sw.Stop();

        int ok = checks.Count(c => c.Ok);
        var lines = checks.Select(c => (c.Ok ? "✓ " : "✗ ") + c.Name).ToList();
        lines.Insert(0, $"Vox-proefversie: gedeelde code {ok}/{checks.Count} goed in {sw.Elapsed.TotalMilliseconds:F0} ms");
        lines.Add("Opslag: " + VoxPaths.AppDataDir);
        foreach (var l in lines) Log.Info("Vox", l);
        return string.Join("\n", lines);
    }
}
