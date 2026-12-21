using Android.Content;
using Android.Provider;
using Android.Util;
using Android.Text;
using Vox.Android.Control;
using Vox.Android.Session;
using Vox.Gemini;
using Vox.Shared;

namespace Vox.Android;

/// <summary>Start screen of the trial version: is the accessibility service on, and buttons to test without AI.</summary>
[Activity(Name = "nl.vox.proef.MainActivity", Label = "@string/app_name", MainLauncher = true)]
public class MainActivity : Activity
{
    private TextView _service = null!;
    private TextView _result = null!;
    private TextView _keyState = null!;
    private EditText _key = null!;
    private EditText _instructions = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(48, 140, 48, 48);

        column.AddView(Text("Vox (proefversie)", 24));
        _service = Text("", 16);
        column.AddView(_service);
        column.AddView(Action("Toegankelijkheid openen", () => StartActivity(new Intent(Settings.ActionAccessibilitySettings))));

        _keyState = Text("", 16);
        column.AddView(_keyState);
        _key = new EditText(this) { Hint = "Gemini API-sleutel", InputType = InputTypes.ClassText | InputTypes.TextVariationPassword };
        column.AddView(_key);
        column.AddView(Action("Sleutel opslaan", SaveKey));
        column.AddView(Text("Open Vox met het toegankelijkheidsicoontje rechts in de navigatiebalk (of met twee vingers omhoog bij veeggebaren). Zet daarvoor één keer de snelkoppeling van Vox aan.", 14));
        column.AddView(Action("Snelkoppeling instellen", OpenShortcutSettings));
        column.AddView(Action("Vox openen", StartVox));
        column.AddView(Action("Luisteren aan/uit", ToggleListening));
        var test = new Switch(this) { Text = "Testmodus: Vox ziet en bedient alleen het testscherm, de rekenmachine, het zoeken in Instellingen en Wikipedia in Chrome", Checked = AndroidSession.Current.TestModeSetting, TextSize = 15 };
        test.SetPadding(0, 24, 0, 24);
        test.CheckedChange += (_, e) => AndroidSession.Current.TestMode = e.IsChecked;
        column.AddView(test);

        // Own instructions, as in the Windows app.
        column.AddView(Text("Eigen instructies", 20));
        column.AddView(Text("Vaste voorkeuren die Vox altijd volgt. Noem je in een opdracht zelf iets anders, dan geldt de opdracht. Eén per regel, bijvoorbeeld:\nOpen websites altijd in Chrome.\nAntwoord kort, in één zin.", 14));
        _instructions = new EditText(this)
        {
            Text = AndroidSession.Current.CustomInstructions,
            Hint = "Jouw instructies",
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences,
            Gravity = global::Android.Views.GravityFlags.Top | global::Android.Views.GravityFlags.Start,
            TextSize = 15,
        };
        _instructions.SetMinLines(4);
        _instructions.SetMaxLines(12);
        _instructions.SetFilters([new InputFilterLengthFilter(AndroidSession.MaxCustomInstructions)]);
        column.AddView(_instructions);
        column.AddView(Text("Hooguit 4.000 tekens. De veiligheidsregels (bevestigen, nooit wachtwoorden) blijven altijd gelden.", 13));
        column.AddView(Action("Instructies opslaan", SaveInstructions));

        column.AddView(Action("Testscherm openen", () => StartActivity(new Intent(this, typeof(TestActivity)))));
        column.AddView(Action("Debugtest zonder AI", RunDebugTest));
        _result = Text(SelfCheck(), 14);
        column.AddView(_result);

        var scroll = new ScrollView(this);
        scroll.AddView(column);
        SetContentView(scroll);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _service.Text = VoxAccessibilityService.Instance is null
            ? "Toegankelijkheidsservice: UIT. Zet Vox aan via Instellingen → Toegankelijkheid → Geïnstalleerde apps → Vox."
            : "Toegankelijkheidsservice: aan";
        _keyState.Text = ApiKeyStore.Has(this) ? "Gemini API-sleutel: opgeslagen (versleuteld)" : "Gemini API-sleutel: nog niet ingevoerd";
    }

    private void SaveInstructions()
    {
        AndroidSession.Current.CustomInstructions = _instructions.Text ?? "";
        _instructions.Text = AndroidSession.Current.CustomInstructions;
        Toast.MakeText(this, AndroidSession.Current.CustomInstructions.Length == 0 ? "Eigen instructies gewist." : "Eigen instructies opgeslagen. Ze gelden vanaf je volgende opdracht.", ToastLength.Short)!.Show();
    }

    private void SaveKey()
    {
        var key = _key.Text?.Trim() ?? "";
        if (key.Length < 20) { Toast.MakeText(this, "Dat lijkt geen geldige sleutel.", ToastLength.Short)!.Show(); return; }
        ApiKeyStore.Save(this, key);
        _key.Text = "";
        _keyState.Text = "Gemini API-sleutel: opgeslagen (versleuteld)";
        Toast.MakeText(this, "Sleutel opgeslagen.", ToastLength.Short)!.Show();
    }

    private void ToggleListening()
    {
        if (AndroidSession.Current.Listening) { Vox.Android.Audio.VoxListenService.Stop(this); _result.Text = "Luisteren staat uit."; return; }
        var needed = new List<string> { global::Android.Manifest.Permission.RecordAudio };
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) needed.Add(global::Android.Manifest.Permission.PostNotifications);
        var missing = needed.Where(p => CheckSelfPermission(p) != global::Android.Content.PM.Permission.Granted).ToArray();
        if (missing.Length > 0) { RequestPermissions(missing, 1); return; }
        Vox.Android.Audio.VoxListenService.Start(this);
        _result.Text = "Vox luistert. Zeg bijvoorbeeld: tik op knop A.";
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, global::Android.Content.PM.Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) == global::Android.Content.PM.Permission.Granted) ToggleListening();
        else _result.Text = "Zonder microfoon kan Vox niet luisteren; typen kan wel.";
    }

    private void StartVox()
    {
        if (VoxAccessibilityService.Instance is not { } s) { _result.Text = "Zet eerst de toegankelijkheidsservice aan."; return; }
        if (!ApiKeyStore.Has(this)) { _result.Text = "Voer eerst je Gemini API-sleutel in."; return; }
        s.Overlay?.OpenPanel();
    }

    /// <summary>The page of the Vox service in Settings, where the user picks the gesture as its shortcut.</summary>
    private void OpenShortcutSettings()
    {
        var component = new ComponentName(this, "nl.vox.proef.VoxAccessibilityService").FlattenToString();
        try
        {
            StartActivity(new Intent("android.settings.ACCESSIBILITY_DETAILS_SETTINGS").PutExtra(Intent.ExtraComponentName, component));
        }
        catch (ActivityNotFoundException)
        {
            StartActivity(new Intent(Settings.ActionAccessibilitySettings));
        }
        _result.Text = "Zet bij Vox de snelkoppeling aan en kies de toegankelijkheidsknop. Het icoontje verschijnt rechts in de navigatiebalk.";
    }

    /// <summary>The debug button: opens the test screen, taps its buttons via the tree and via coordinates, and shows the result here.</summary>
    private async void RunDebugTest()
    {
        if (VoxAccessibilityService.Instance is null) { _result.Text = "Zet eerst de toegankelijkheidsservice aan."; return; }
        _result.Text = "Bezig…";
        var report = await Task.Run(() => DebugCommands.RunAsync(ApplicationContext!, "bench 6"));
        StartActivity(new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.ReorderToFront));
        _result.Text = report;
    }

    private TextView Text(string text, float size)
    {
        var t = new TextView(this) { Text = text, TextSize = size };
        t.SetPadding(0, 16, 0, 16);
        return t;
    }

    private Button Action(string text, System.Action onClick)
    {
        var b = new Button(this) { Text = text };
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Phase 1: runs the shared code (Vox.Shared, Vox.Gemini) on the phone itself, without network.</summary>
    private static string SelfCheck()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var checks = new List<(string Name, bool Ok)>
        {
            ("Verzenden = versturen", ConfirmRules.KindOf("Verzenden") == ImportantKind.Send),
            ("'ja, doe maar' = ja", ConfirmRules.ParseSpoken("ja, doe maar") == true),
            ("'Vox, hou op' = stop", SpokenStop.IsStop("Vox, hou op")),
            ("wachtwoord wordt geweigerd", MemoryText.LooksSecret("wachtwoord: Geheim123")),
            ("Gemini-bericht lezen", LiveProtocol.Parse("{\"setupComplete\":{}}"u8).Count == 1),
        };
        sw.Stop();
        int ok = checks.Count(c => c.Ok);
        var line = $"Gedeelde code: {ok}/{checks.Count} goed in {sw.Elapsed.TotalMilliseconds:F0} ms";
        Log.Info("Vox", line);
        return line;
    }
}
