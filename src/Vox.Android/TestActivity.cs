using Android.Content.PM;
using Android.Graphics;
using Android.Text;
using Android.Views;

namespace Vox.Android;

/// <summary>What happened on the test screen, for the tests that run inside the app (same process).</summary>
public static class TestScreen
{
    /// <summary>A button on the test screen was pressed: its name.</summary>
    public static event Action<string>? Clicked;

    public static bool IsOpen { get; internal set; }
    public static string Message { get; internal set; } = "";
    public static int ScrollY { get; internal set; }

    internal static void OnClicked(string name) => Clicked?.Invoke(name);

    /// <summary>The open test screen, to mark it secure (FLAG_SECURE, like a banking app) in a test.</summary>
    internal static TestActivity? Current { get; set; }

    /// <summary>Marks the test screen secure or not; false when it is not open.</summary>
    public static bool SetSecure(bool on)
    {
        if (Current is not { } a) return false;
        a.RunOnUiThread(() =>
        {
            if (on) a.Window!.AddFlags(WindowManagerFlags.Secure);
            else a.Window!.ClearFlags(WindowManagerFlags.Secure);
        });
        return true;
    }
}

/// <summary>
/// The Android version of the synthetic test windows on Windows: buttons, a text field, a "Verzenden" button and a
/// long list to scroll. Vox is tested here, so it never has to touch the user's own apps.
/// </summary>
[Activity(Name = "nl.vox.proef.TestActivity", Label = "Vox testscherm", Exported = false, LaunchMode = LaunchMode.SingleTop)]
public sealed class TestActivity : Activity
{
    private TextView _status = null!;
    private int _clicks;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        TestScreen.Current = this;

        var scroll = new ScrollView(this) { Id = View.GenerateViewId() };
        scroll.SetBackgroundColor(Color.Rgb(0x12, 0x2A, 0x3A));
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(48, 140, 48, 48);
        scroll.AddView(column);

        column.AddView(MakeLabel("Vox testscherm", 24));
        _status = MakeLabel("Nog niets aangeraakt", 16);
        column.AddView(_status);
        column.AddView(MakeButton("Knop A"));
        column.AddView(MakeButton("Knop B"));

        var field = new EditText(this) { Hint = "Bericht", ContentDescription = "Bericht" };
        field.SetSingleLine(true);
        field.ImeOptions = global::Android.Views.InputMethods.ImeAction.Send;
        field.SetTextColor(Color.White);
        field.SetHintTextColor(Color.LightGray);
        field.AfterTextChanged += (_, _) => TestScreen.Message = field.Text ?? "";
        field.EditorAction += (_, e) =>
        {
            Report($"Enter in het tekstveld ({e.ActionId})");
            TestScreen.OnClicked("Enter");
            e.Handled = true;
        };
        column.AddView(field);

        var password = new EditText(this) { Hint = "Wachtwoord", ContentDescription = "Wachtwoord", InputType = InputTypes.ClassText | InputTypes.TextVariationPassword };
        password.SetTextColor(Color.White);
        password.SetHintTextColor(Color.LightGray);
        column.AddView(password);

        column.AddView(MakeButton("Verzenden"));
        for (int i = 1; i <= 40; i++) column.AddView(MakeLabel($"Regel {i}", 18));

        scroll.ScrollChange += (_, e) => TestScreen.ScrollY = e.ScrollY;
        SetContentView(scroll);
    }

    protected override void OnResume() { base.OnResume(); TestScreen.IsOpen = true; }
    protected override void OnPause() { TestScreen.IsOpen = false; base.OnPause(); }

    private TextView MakeLabel(string text, float size)
    {
        var t = new TextView(this) { Text = text, TextSize = size };
        t.SetTextColor(Color.White);
        t.SetPadding(0, 16, 0, 16);
        return t;
    }

    private Button MakeButton(string name)
    {
        var b = new Button(this) { Text = name };
        b.Click += (_, _) =>
        {
            Report($"Laatste klik: {name}");
            TestScreen.OnClicked(name);
        };
        return b;
    }

    private void Report(string what) => _status.Text = $"{what} (#{++_clicks})";
}
