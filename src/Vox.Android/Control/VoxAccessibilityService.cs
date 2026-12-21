using System.Diagnostics;
using Android.AccessibilityServices;
using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Android.Views.Accessibility;
using Vox.Shared;
using NodeAction = Android.Views.Accessibility.Action;

namespace Vox.Android.Control;

/// <summary>
/// How Vox operates the phone: reads the accessibility tree, taps, swipes and types, takes screenshots and presses
/// Back/Home. The Android counterpart of Vox.Automation and Vox.Vision on Windows. The user switches it on in
/// Instellingen → Toegankelijkheid; nothing here runs before that.
/// </summary>
[Service(Name = "nl.vox.proef.VoxAccessibilityService", Label = "Vox", Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE", Exported = true)]
[IntentFilter(["android.accessibilityservice.AccessibilityService"])]
[MetaData("android.accessibilityservice", Resource = "@xml/accessibility_service_config")]
public sealed class VoxAccessibilityService : AccessibilityService
{
    public const string Tag = "Vox";

    /// <summary>The running service, or null when the user has not switched it on.</summary>
    public static VoxAccessibilityService? Instance { get; private set; }

    private long _lastChangeTicks = Stopwatch.GetTimestamp();
    private string _foreground = "";

    /// <summary>The app in front, as the last window event said.</summary>
    public string ForegroundPackage => RootInActiveWindow?.PackageName ?? _foreground;

    /// <summary>The phone is locked (the lock screen is showing).</summary>
    public bool IsLocked => ((global::Android.App.KeyguardManager)GetSystemService(KeyguardService)!).IsKeyguardLocked;

    private string? _home;

    /// <summary>The package of the home screen (launcher).</summary>
    public string HomePackage => _home ??= ResolveHome();

    private string ResolveHome()
    {
        var home = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryHome);
        var info = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? PackageManager!.ResolveActivity(home, global::Android.Content.PM.PackageManager.ResolveInfoFlags.Of(0))
#pragma warning disable CA1422 // the old overload for Android 11 and 12
            : PackageManager!.ResolveActivity(home, 0);
#pragma warning restore CA1422
        return info?.ActivityInfo?.PackageName ?? "";
    }

    /// <summary>Time since the screen last changed (a window opened or its content changed).</summary>
    public TimeSpan SinceLastChange => Stopwatch.GetElapsedTime(_lastChangeTicks);

    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();
        Instance = this;
        Overlay = new Session.VoxOverlay(this, Session.AndroidSession.Current);
        // The accessibility gesture (two fingers up from the bottom edge) or button opens the chat card.
        _button = new ButtonCallback(() => Overlay?.TogglePanel());
        AccessibilityButtonController.RegisterAccessibilityButtonCallback(_button);
        Log.Info(Tag, "Toegankelijkheidsservice verbonden");
        _ = Task.Run(() => { try { Apps(); } catch (Exception ex) { Log.Warn(Tag, "Apps lezen mislukt: " + ex.Message); } });
    }

    /// <summary>What the user sees of Vox: the chat card, the glow while it works, the confirmation card.</summary>
    public Session.VoxOverlay? Overlay { get; private set; }

    private ButtonCallback? _button;

    private sealed class ButtonCallback(System.Action clicked) : AccessibilityButtonController.AccessibilityButtonCallback
    {
        public override void OnClicked(AccessibilityButtonController? controller) => clicked();
    }

    private static int _ownActions;
    private static long _ownActionUntil;

    /// <summary>
    /// Vox itself is acting right now, or did so a moment ago (so a touch is not the user's). Not only taps and swipes:
    /// on Samsung a click through the accessibility tree is also reported to other windows as a touch.
    /// </summary>
    public static bool OwnGestureActive => Volatile.Read(ref _ownActions) > 0 || System.Environment.TickCount64 < Interlocked.Read(ref _ownActionUntil);

    /// <summary>A step of Vox starts: touches until <see cref="EndOwnAction"/> (plus 300 ms) are Vox' own.</summary>
    public static void BeginOwnAction() => Interlocked.Increment(ref _ownActions);

    public static void EndOwnAction()
    {
        Interlocked.Exchange(ref _ownActionUntil, System.Environment.TickCount64 + 300);
        Interlocked.Decrement(ref _ownActions);
    }

    public override bool OnUnbind(Intent? intent)
    {
        if (_button is not null) AccessibilityButtonController.UnregisterAccessibilityButtonCallback(_button);
        Overlay?.RemoveAll();
        Instance = null;
        Log.Info(Tag, "Toegankelijkheidsservice losgekoppeld");
        return base.OnUnbind(intent);
    }

    public override void OnDestroy()
    {
        Instance = null;
        base.OnDestroy();
    }

    public override void OnAccessibilityEvent(AccessibilityEvent? e)
    {
        if (e is null) return;
        _lastChangeTicks = Stopwatch.GetTimestamp();
        if (e.EventType == EventTypes.WindowStateChanged && e.PackageName is { Length: > 0 } p) _foreground = p;
    }

    public override void OnInterrupt() { }

    // ================================================================== screen

    /// <summary>The full display size in pixels: the space of the gestures and of the screenshots.</summary>
    public (int W, int H) ScreenSize
    {
        get
        {
            var wm = GetSystemService(WindowService)!.JavaCast<IWindowManager>()!;
            var b = wm.MaximumWindowMetrics.Bounds;
            return (b.Width(), b.Height());
        }
    }

    /// <summary>The elements of the app in front.</summary>
    public List<UiItem> ReadUi() => UiTree.Read(RootInActiveWindow);

    /// <summary>A screenshot as JPEG, the longest side at most <paramref name="maxSide"/> pixels. Black for secure screens (FLAG_SECURE).</summary>
    public async Task<(byte[] Jpeg, int W, int H)> ScreenshotAsync(int maxSide = 1024, int quality = 70)
    {
        var cb = new ShotCallback();
        TakeScreenshot(Display.DefaultDisplay, MainExecutor!, cb);
        var done = await Task.WhenAny(cb.Done.Task, Task.Delay(3000)).ConfigureAwait(false);
        if (done != cb.Done.Task) throw new TimeoutException("Schermbeeld duurde langer dan 3 s");
        var result = await cb.Done.Task.ConfigureAwait(false);

        using var buffer = result.HardwareBuffer;
        using var hw = Bitmap.WrapHardwareBuffer(buffer, result.ColorSpace) ?? throw new InvalidOperationException("Schermbeeld onleesbaar");
        using var soft = hw.Copy(Bitmap.Config.Argb8888!, false)!;
        float scale = Math.Min(1f, maxSide / (float)Math.Max(soft.Width, soft.Height));
        using var scaled = scale < 1f ? Bitmap.CreateScaledBitmap(soft, (int)(soft.Width * scale), (int)(soft.Height * scale), true) : soft.Copy(Bitmap.Config.Argb8888!, false)!;
        using var ms = new MemoryStream();
        scaled.Compress(Bitmap.CompressFormat.Jpeg!, quality, ms);
        return (ms.ToArray(), scaled.Width, scaled.Height);
    }

    private sealed class ShotCallback : Java.Lang.Object, ITakeScreenshotCallback
    {
        public readonly TaskCompletionSource<ScreenshotResult> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnSuccess(ScreenshotResult screenshot) => Done.TrySetResult(screenshot);
        public void OnFailure(int errorCode) => Done.TrySetException(new InvalidOperationException(errorCode switch
        {
            3 => "Schermbeeld te snel na het vorige (Android staat er ongeveer 3 per seconde toe)",
            4 => "Dit scherm mag niet worden vastgelegd (beveiligd scherm)",
            _ => $"Schermbeeld mislukt (code {errorCode})",
        }));
    }

    // ================================================================== acting

    /// <summary>
    /// Presses an element: ACTION_CLICK on it or its clickable parent (works even when something covers it),
    /// otherwise a tap on its centre. Returns how it was done, or null when neither worked.
    /// </summary>
    public async Task<string?> ClickAsync(UiItem item)
    {
        if (UiTree.ClickTarget(item.Node) is { } target && target.PerformAction(NodeAction.Click))
            return "via de toegankelijkheidsboom";
        return await TapAsync(item.CenterX, item.CenterY).ConfigureAwait(false) ? "met een tik op het midden" : null;
    }

    /// <summary>A tap (or a long press) at a screen point in pixels.</summary>
    public Task<bool> TapAsync(int x, int y, long durationMs = 40)
    {
        using var path = new global::Android.Graphics.Path();
        path.MoveTo(x, y);
        return GestureAsync(path, durationMs);
    }

    /// <summary>A swipe from one point to another in pixels. Swiping up scrolls a page down.</summary>
    public Task<bool> SwipeAsync(int x1, int y1, int x2, int y2, long durationMs = 300)
    {
        using var path = new global::Android.Graphics.Path();
        path.MoveTo(x1, y1);
        path.LineTo(x2, y2);
        return GestureAsync(path, durationMs);
    }

    private async Task<bool> GestureAsync(global::Android.Graphics.Path path, long durationMs)
    {
        var stroke = new GestureDescription.StrokeDescription(path, 0, Math.Max(1, durationMs));
        var gesture = new GestureDescription.Builder().AddStroke(stroke)!.Build()!;
        var cb = new GestureDone();
        // Touches during Vox' own gesture are not the user's (they do not stop Vox).
        BeginOwnAction();
        try
        {
            if (!DispatchGesture(gesture, cb, null)) return false;
            var done = await Task.WhenAny(cb.Done.Task, Task.Delay((int)durationMs + 2000)).ConfigureAwait(false);
            return done == cb.Done.Task && cb.Done.Task.Result;
        }
        finally { EndOwnAction(); }
    }

    private sealed class GestureDone : GestureResultCallback
    {
        public readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void OnCompleted(GestureDescription? gestureDescription) => Done.TrySetResult(true);
        public override void OnCancelled(GestureDescription? gestureDescription) => Done.TrySetResult(false);
    }

    /// <summary>
    /// Types into the field that has the focus (or the given field): its text becomes <paramref name="text"/>.
    /// Refuses password fields and anything that looks like a password, key or card number.
    /// </summary>
    public ToolResult Type(string text, bool pressEnter, UiItem? field = null)
    {
        var node = field?.Node ?? FindFocus(NodeFocus.Input);
        if (node is null || !node.Editable) return ToolResult.Fail("Er is geen tekstveld met de focus. Tik eerst op het veld.");
        if (node.Password) return ToolResult.Fail("Dit is een wachtwoordveld. Vox typt nooit wachtwoorden; laat de gebruiker dat zelf doen.");
        if (MemoryText.LooksSecret(text)) return ToolResult.Fail("Dit lijkt op een wachtwoord, sleutel of betaalgegevens. Vox typt dat nooit; laat de gebruiker dat zelf doen.");
        var args = new Bundle();
        args.PutCharSequence(AccessibilityNodeInfo.ActionArgumentSetTextCharsequence, new Java.Lang.String(text));
        if (!node.PerformAction(NodeAction.SetText, args)) return ToolResult.Fail("Het veld nam de tekst niet aan.");
        if (pressEnter && !PressEnter(node)) return ToolResult.Fail("Tekst getypt, maar Enter werkte niet in dit veld.");
        return ToolResult.Success(pressEnter ? "Getypt en Enter gedrukt." : "Getypt.");
    }

    /// <summary>The Enter/Search/Go key of the keyboard in a field (its IME action).</summary>
    public bool PressEnter(AccessibilityNodeInfo? field = null)
    {
        var node = field ?? FindFocus(NodeFocus.Input);
        if (node is null) return false;
        node.Refresh();
        return node.PerformAction((NodeAction)AccessibilityNodeInfo.AccessibilityAction.ActionImeEnter!.Id);
    }

    /// <summary>Back, Home, Recent apps, Notifications, Quick settings.</summary>
    public bool Global(string key) => key.ToLowerInvariant() switch
    {
        "back" or "terug" => PerformGlobalAction(GlobalAction.Back),
        "home" or "start" or "startscherm" => PerformGlobalAction(GlobalAction.Home),
        "recents" or "recent" or "apps" => PerformGlobalAction(GlobalAction.Recents),
        "notifications" or "meldingen" => PerformGlobalAction(GlobalAction.Notifications),
        "quicksettings" or "snelinstellingen" => PerformGlobalAction(GlobalAction.QuickSettings),
        _ => false,
    };

    // ================================================================== apps

    public sealed record AppEntry(string Label, string Package);

    private List<AppEntry>? _apps;
    private DateTime _appsRead;

    /// <summary>The apps with a home-screen icon. Reading their names takes seconds, so the list is kept for 10 minutes.</summary>
    public List<AppEntry> Apps(bool refresh = false)
    {
        lock (_appsSync) return ReadApps(refresh);
    }

    private readonly object _appsSync = new();

    private List<AppEntry> ReadApps(bool refresh)
    {
        if (!refresh && _apps is not null && DateTime.UtcNow - _appsRead < TimeSpan.FromMinutes(10)) return _apps;
        var pm = PackageManager!;
        var main = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryLauncher);
        var found = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? pm.QueryIntentActivities(main, global::Android.Content.PM.PackageManager.ResolveInfoFlags.Of(0))
#pragma warning disable CA1422 // the old overload for Android 11 and 12
            : pm.QueryIntentActivities(main, 0);
#pragma warning restore CA1422
        _apps = found
            .Select(r => new AppEntry(r.LoadLabel(pm) ?? "", r.ActivityInfo?.PackageName ?? ""))
            .Where(a => a.Package.Length > 0)
            .ToList();
        _appsRead = DateTime.UtcNow;
        return _apps;
    }

    /// <summary>The app with this name: exact, then the start of its name, then a word in it, then its package name.</summary>
    public AppEntry? FindApp(string name, bool refresh = false)
    {
        var q = TextNorm.Normalize(name);
        if (q.Length == 0) return null;
        var apps = Apps(refresh);
        var hit = apps.FirstOrDefault(a => TextNorm.Normalize(a.Label) == q)
            ?? apps.FirstOrDefault(a => TextNorm.Normalize(a.Label).StartsWith(q, StringComparison.Ordinal))
            ?? (q.Length >= 3 ? apps.FirstOrDefault(a => TextNorm.Normalize(a.Label).Contains(q, StringComparison.Ordinal)) : null)
            ?? (q.Length >= 4 ? apps.FirstOrDefault(a => a.Package.Contains(q.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)) : null);
        if (hit is null && Synonyms.TryGetValue(q, out var other)) return FindApp(other, refresh);
        return hit ?? (refresh ? null : FindApp(name, refresh: true));
    }

    /// <summary>Dutch names for apps that some phones (Samsung) still call by their English name.</summary>
    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["rekenmachine"] = "calculator", ["klok"] = "clock", ["agenda"] = "calendar", ["kalender"] = "calendar",
        ["galerij"] = "gallery", ["fotos"] = "gallery", ["berichten"] = "messages", ["contacten"] = "contacts",
        ["telefoon"] = "phone", ["bellen"] = "phone", ["mijn bestanden"] = "my files", ["bestanden"] = "my files",
        ["notities"] = "notes", ["spraakrecorder"] = "voice recorder", ["winkel"] = "play store", ["weer"] = "weather",
    };

    /// <summary>Starts the app whose name on the home screen matches best.</summary>
    public ToolResult OpenApp(string name)
    {
        var pm = PackageManager!;
        if (FindApp(name) is not { } hit) return ToolResult.Fail($"Geen app gevonden die '{name}' heet.");
        var launch = pm.GetLaunchIntentForPackage(hit.Package);
        if (launch is null) return ToolResult.Fail($"'{hit.Label}' kan niet gestart worden.");
        launch.AddFlags(ActivityFlags.NewTask | ActivityFlags.ResetTaskIfNeeded);
        StartActivity(launch);
        return ToolResult.Success($"'{hit.Label}' geopend.");
    }

    /// <summary>Settings on its search screen, without the main page (which shows the account name).</summary>
    public ToolResult OpenSettingsSearch()
    {
        try
        {
            StartActivity(new Intent("android.settings.APP_SEARCH_SETTINGS").AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTask));
            return ToolResult.Success("Instellingen geopend op het zoekscherm (in de testmodus opent Vox de hoofdpagina niet).");
        }
        catch (ActivityNotFoundException) { return ToolResult.Fail("Het zoekscherm van Instellingen kon niet worden geopend."); }
    }

    /// <summary>Opens a web address, in Chrome when asked and installed, else in the default browser.</summary>
    public ToolResult OpenUrl(string url, string? browser = null)
    {
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url)).AddFlags(ActivityFlags.NewTask);
        if (browser is not null && TextNorm.Normalize(browser).Contains("chrome", StringComparison.Ordinal)) intent.SetPackage("com.android.chrome");
        try { StartActivity(intent); }
        catch (ActivityNotFoundException) { intent.SetPackage(null); StartActivity(intent); }
        return ToolResult.Success($"{url} geopend.");
    }
}
