using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.Animations;
using Android.Views.InputMethods;
using Vox.Android.Audio;
using Vox.Android.Control;
using Vox.Shared;

namespace Vox.Android.Session;

/// <summary>
/// What the user sees of Vox, as accessibility overlays (no "draw over other apps" permission needed):
/// <list type="bullet">
/// <item>the chat card at the bottom, opened with the accessibility gesture (two fingers up from the bottom edge):
/// the last request and answer, a text field, the microphone and send buttons. A tap beside it or Back closes it;</item>
/// <item>while Vox works: a glow along the screen edge and a small status label top left. Any touch of the user then
/// stops Vox;</item>
/// <item>the confirmation card for risky steps.</item>
/// </list>
/// Nothing is visible while Vox is idle, so the app below stays the screen Vox reads and operates.
/// </summary>
public sealed class VoxOverlay
{
    // Colours: dark glass and a violet-blue-cyan accent.
    private static readonly Color Surface = Color.Rgb(0x15, 0x17, 0x1E);
    private static readonly Color Bubble = Color.Rgb(0x1E, 0x21, 0x2B);
    private static readonly Color Line = Color.Argb(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Color Secondary = Color.Argb(0xB3, 0xFF, 0xFF, 0xFF);
    private static readonly Color Hint = Color.Argb(0x80, 0xFF, 0xFF, 0xFF);
    private static readonly int[] Accent = [Color.Rgb(0x8B, 0x5C, 0xF6), Color.Rgb(0x3B, 0x82, 0xF6), Color.Rgb(0x06, 0xB6, 0xD4)];

    private readonly Context _ctx;
    private readonly AndroidSession _session;
    private readonly IWindowManager _wm;
    private readonly Handler _ui = new(Looper.MainLooper!);
    private readonly float _density;
    private readonly int _statusBar;

    // The chat card.
    private PanelRoot? _panel;
    private View _card = null!, _bubble = null!;
    private TextView _you = null!, _answer = null!;
    private EditText _input = null!;
    private ImageView _mic = null!, _send = null!;

    // While Vox works.
    private View? _glow;
    private LinearLayout? _pill;
    private TextView _pillText = null!;
    private bool _busy;

    // The confirmation card.
    private View? _confirm;

    private string _request = "", _turnText = "", _lastAnswer = "";
    private long _heardAt;

    public VoxOverlay(Context serviceContext, AndroidSession session)
    {
        _ctx = serviceContext;
        _session = session;
        _wm = serviceContext.GetSystemService(Context.WindowService)!.JavaCast<IWindowManager>()!;
        _density = serviceContext.Resources!.DisplayMetrics!.Density;
        int id = serviceContext.Resources.GetIdentifier("status_bar_height", "dimen", "android");
        _statusBar = id > 0 ? serviceContext.Resources.GetDimensionPixelSize(id) : Dp(28);
        session.OverlayHeight = _statusBar;

        session.Status += s => _ui.Post(() => OnStatus(s));
        session.AssistantText += t => _ui.Post(() => OnAssistantText(t));
        session.TurnComplete += s => _ui.Post(() => OnTurnComplete(s));
        session.ConfirmChanged += p => _ui.Post(() => OnConfirm(p));
        session.ListeningChanged += (on, problem) => _ui.Post(() => OnListening(on, problem));
        session.UserSpeech += t => _ui.Post(() => OnUserSpeech(t));
        session.BusyChanged += b => _ui.Post(() => OnBusy(b));
    }

    public bool PanelOpen => _panel is not null;

    /// <summary>The service goes away: remove every window.</summary>
    public void RemoveAll() => _ui.Post(() =>
    {
        foreach (var v in new View?[] { _panel, _glow, _pill, _confirm })
            if (v is not null) try { _wm.RemoveView(v); } catch (Java.Lang.IllegalArgumentException) { }
        _panel = null; _glow = null; _pill = null; _confirm = null;
    });

    private int Dp(float v) => (int)(v * _density + 0.5f);

    // ================================================================== the chat card

    /// <summary>The accessibility gesture: open the card, or close it when it is open.</summary>
    public void TogglePanel() => _ui.Post(() => { if (_panel is null) Open(); else Close(); });

    public void OpenPanel() => _ui.Post(() => { if (_panel is null) Open(); });

    public void ClosePanel() => _ui.Post(Close);

    private void Open()
    {
        // The card covers the screen: Vox cannot work below it. Opening it is like touching the screen.
        if (_session.Busy) _session.Stop();

        var root = new PanelRoot(_ctx, Close);
        root.SetBackgroundColor(Color.Argb(0x66, 0, 0, 0));
        root.Click += (_, _) => Close();

        var column = new LinearLayout(_ctx) { Orientation = Orientation.Vertical, Clickable = true };
        column.SetPadding(Dp(12), 0, Dp(12), Dp(12));

        // The last request and answer.
        var bubble = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
        bubble.Background = Rounded(Bubble, Dp(24), Line);
        bubble.SetPadding(Dp(18), Dp(14), Dp(18), Dp(14));
        _you = new TextView(_ctx) { TextSize = 13 };
        _you.SetTextColor(Secondary);
        _you.SetMaxLines(2);
        _you.Ellipsize = TextUtils.TruncateAt.End;
        _answer = new TextView(_ctx) { TextSize = 15 };
        _answer.SetTextColor(Color.White);
        _answer.SetLineSpacing(Dp(2), 1f);
        _answer.SetMaxLines(10);
        _answer.VerticalScrollBarEnabled = true;
        _answer.MovementMethod = new global::Android.Text.Method.ScrollingMovementMethod();
        bubble.AddView(_you);
        bubble.AddView(_answer);
        _bubble = bubble;
        column.AddView(bubble, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(10) });

        // The input card: text, microphone, send.
        var card = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        card.SetGravity(GravityFlags.CenterVertical);
        card.Background = Rounded(Surface, Dp(28), Line);
        card.Elevation = Dp(8);
        card.SetPadding(Dp(20), Dp(6), Dp(6), Dp(6));
        _input = new EditText(_ctx) { Hint = "Vraag Vox iets…", TextSize = 16, ImeOptions = ImeAction.Send, Background = null };
        _input.InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences | InputTypes.TextFlagAutoCorrect;
        _input.SetMaxLines(4);
        _input.SetTextColor(Color.White);
        _input.SetHintTextColor(Hint);
        _input.SetPadding(0, Dp(10), 0, Dp(10));
        _input.EditorAction += (_, e) => { Send(); e.Handled = true; };
        _input.TextChanged += (_, _) => UpdateSend();
        card.AddView(_input, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        _mic = RoundIcon(Resource.Drawable.vox_mic);
        _mic.Click += (_, _) => ToggleListening();
        card.AddView(_mic, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { LeftMargin = Dp(6) });
        _send = RoundIcon(Resource.Drawable.vox_send);
        _send.Background = Gradient(Dp(22));
        _send.Click += (_, _) => Send();
        card.AddView(_send, new LinearLayout.LayoutParams(Dp(44), Dp(44)) { LeftMargin = Dp(6) });
        _card = card;
        column.AddView(card, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(column, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom));
        // Above the keyboard and the navigation bar.
        root.SetOnApplyWindowInsetsListener(new Insets((v, insets) =>
        {
            int bottom = Math.Max(insets.GetInsets(WindowInsets.Type.Ime()).Bottom, insets.GetInsets(WindowInsets.Type.NavigationBars()).Bottom);
            column.SetPadding(Dp(12), 0, Dp(12), bottom + Dp(12));
            return WindowInsets.Consumed;
        }));

        var lp = FullScreen(WindowManagerFlags.LayoutInScreen);
        lp.SoftInputMode = SoftInput.AdjustResize | SoftInput.StateAlwaysVisible;
        _wm.AddView(root, lp);
        _panel = root;
        ShowBubble();
        OnListening(_session.Listening, null);
        UpdateSend();

        // Slide in (only the card; the window itself stays fully opaque).
        column.TranslationY = Dp(48);
        column.Animate()!.TranslationY(0f).SetDuration(260).SetInterpolator(new DecelerateInterpolator(2f)).Start();

        _input.RequestFocus();
        _input.PostDelayed(() => Imm.ShowSoftInput(_input, ShowFlags.Implicit), 120);
    }

    private void Close()
    {
        if (_panel is not { } root) return;
        _panel = null;
        Imm.HideSoftInputFromWindow(_input.WindowToken, HideSoftInputFlags.None);
        root.Animate()!.Alpha(0f).SetDuration(140).WithEndAction(new Java.Lang.Runnable(() =>
        {
            try { _wm.RemoveView(root); } catch (Java.Lang.IllegalArgumentException) { }
        })).Start();
    }

    private InputMethodManager Imm => _ctx.GetSystemService(Context.InputMethodService)!.JavaCast<InputMethodManager>()!;

    private void Send()
    {
        var text = _input.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        _request = text;
        _turnText = "";
        _lastAnswer = "";
        // Close first: the app below must be the screen in front again before Vox looks at it.
        if (_panel is { } root)
        {
            _panel = null;
            Imm.HideSoftInputFromWindow(_input.WindowToken, HideSoftInputFlags.None);
            try { _wm.RemoveView(root); } catch (Java.Lang.IllegalArgumentException) { }
        }
        ShowPill("Vox kijkt…");
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            await _session.SendTextAsync(text).ConfigureAwait(false);
        });
    }

    private void UpdateSend()
    {
        if (_panel is null) return;
        bool any = (_input.Text?.Trim().Length ?? 0) > 0;
        _send.Alpha = any ? 1f : 0.35f;
        _send.Enabled = any;
    }

    private void ShowBubble()
    {
        if (_panel is null) return;
        _you.Text = _request.Length > 0 ? _request : "";
        _you.Visibility = _request.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        var answer = _turnText.Length > 0 ? _turnText.Trim() : _lastAnswer;
        _answer.Text = answer.Length > 0 ? answer : "Typ een opdracht of tik op de microfoon. Tijdens het werk stopt Vox zodra je het scherm aanraakt.";
        _answer.SetTextColor(answer.Length > 0 ? Color.White : Secondary);
    }

    private void ToggleListening()
    {
        if (_session.Listening) { VoxListenService.Stop(_ctx); return; }
        if (_ctx.CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) != global::Android.Content.PM.Permission.Granted)
        {
            _lastAnswer = "Vox mag de microfoon nog niet gebruiken. Open de Vox-app en tik op Luisteren om dat toe te staan.";
            _turnText = "";
            ShowBubble();
            return;
        }
        try { VoxListenService.Start(_ctx); }
        catch (Exception ex) { _lastAnswer = "Luisteren kon niet starten: " + ex.Message; ShowBubble(); }
    }

    private void OnListening(bool on, string? problem)
    {
        if (problem is not null) { _lastAnswer = problem; _turnText = ""; ShowBubble(); }
        if (_panel is null) return;
        _mic.SetImageResource(on ? Resource.Drawable.vox_mic : Resource.Drawable.vox_mic_off);
        _mic.Background = on ? Gradient(Dp(22)) : Circle(Color.Argb(0x1F, 0xFF, 0xFF, 0xFF));
        _input.Hint = on ? "Vox luistert… of typ hier" : "Vraag Vox iets…";
    }

    // ================================================================== while Vox works

    private void OnBusy(bool busy)
    {
        _busy = busy;
        if (busy)
        {
            ShowGlow();
            ShowPill(_pill is null ? "Vox werkt…" : _pillText.Text ?? "Vox werkt…");
        }
        else
        {
            HideGlow();
            // The answer stays a moment in the label, then everything is gone.
            if (_pill is not null) _ui.PostDelayed(() => { if (!_busy) HidePill(); }, 6000);
        }
    }

    private void ShowGlow()
    {
        if (_glow is not null) return;
        var glow = new GlowView(_ctx, Accent, Dp(3), Dp(14), CornerRadius());
        _wm.AddView(glow, FullScreen(WindowManagerFlags.NotTouchable | WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen | WindowManagerFlags.LayoutNoLimits));
        glow.Alpha = 0f;
        glow.Animate()!.Alpha(1f).SetDuration(250).Start();
        _glow = glow;
    }

    private void HideGlow()
    {
        if (_glow is not { } glow) return;
        _glow = null;
        glow.Animate()!.Alpha(0f).SetDuration(300).WithEndAction(new Java.Lang.Runnable(() =>
        {
            try { _wm.RemoveView(glow); } catch (Java.Lang.IllegalArgumentException) { }
        })).Start();
    }

    /// <summary>
    /// The status label, top left in the status bar (the centre has the camera). It also watches the touches outside
    /// it: a touch of the user while Vox works stops Vox. Vox' own taps and swipes are not counted.
    /// </summary>
    private void ShowPill(string text)
    {
        if (_pill is null)
        {
            var pill = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            pill.SetGravity(GravityFlags.CenterVertical);
            int h = _statusBar - Dp(4);
            pill.Background = Rounded(Surface, h / 2f, Line);
            pill.SetPadding(Dp(10), 0, Dp(14), 0);
            var dot = new View(_ctx) { Background = Gradient(Dp(4)) };
            pill.AddView(dot, new LinearLayout.LayoutParams(Dp(8), Dp(8)) { RightMargin = Dp(8) });
            _pillText = new TextView(_ctx) { TextSize = 12 };
            _pillText.SetTextColor(Color.White);
            _pillText.SetSingleLine(true);
            _pillText.Ellipsize = TextUtils.TruncateAt.End;
            _pillText.SetMaxWidth(_ctx.Resources!.DisplayMetrics!.WidthPixels / 2 - Dp(40));
            pill.AddView(_pillText);
            pill.Click += (_, _) => Open();
            pill.Touch += (_, e) =>
            {
                if (e.Event!.Action == MotionEventActions.Outside) OnOutsideTouch();
                e.Handled = false;
            };
            var lp = new WindowManagerLayoutParams(ViewGroup.LayoutParams.WrapContent, h,
                WindowManagerTypes.AccessibilityOverlay,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.NotTouchModal | WindowManagerFlags.WatchOutsideTouch | WindowManagerFlags.LayoutInScreen,
                Format.Translucent)
            { Gravity = GravityFlags.Top | GravityFlags.Left, X = Dp(10), Y = (_statusBar - h) / 2 };
            lp.FitInsetsTypes = 0;
            lp.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
            _wm.AddView(pill, lp);
            pill.Alpha = 0f;
            pill.Animate()!.Alpha(1f).SetDuration(200).Start();
            _pill = pill;
        }
        _pillText.Text = text;
    }

    private void HidePill()
    {
        if (_pill is not { } pill) return;
        _pill = null;
        pill.Animate()!.Alpha(0f).SetDuration(250).WithEndAction(new Java.Lang.Runnable(() =>
        {
            try { _wm.RemoveView(pill); } catch (Java.Lang.IllegalArgumentException) { }
        })).Start();
    }

    private void OnOutsideTouch()
    {
        if (!_busy || _panel is not null || _confirm is not null) return;
        if (VoxAccessibilityService.OwnGestureActive) return;
        Log("Aanraking van de gebruiker: Vox stopt");
        _session.Stop();
        _pillText.Text = "Gestopt";
    }

    private static void Log(string line) => global::Android.Util.Log.Info("Vox", line);

    private void OnStatus(string status)
    {
        if (_busy || status.StartsWith("gestopt", StringComparison.Ordinal)) ShowPill(Short(status));
        else if (status.StartsWith("Testmodus", StringComparison.Ordinal) || status.Contains("beveiligd", StringComparison.Ordinal) || status.Contains("vergrendeld", StringComparison.Ordinal) || status.Contains("gevoelige", StringComparison.Ordinal))
        {
            // A request that was not sent: say why, in the card.
            _lastAnswer = status;
            _turnText = "";
            ShowPill("Niet gedaan");
            _ui.PostDelayed(() => { if (!_busy) HidePill(); }, 4000);
            ShowBubble();
        }
    }

    private static string Short(string s)
    {
        s = s.Replace("bezig: ", "", StringComparison.Ordinal);
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    }

    private void OnAssistantText(string piece)
    {
        _turnText += piece;
        if (_pill is not null) _pillText.Text = _turnText.Trim();
        ShowBubble();
    }

    private void OnTurnComplete(string summary)
    {
        if (_turnText.Length > 0) _lastAnswer = _turnText.Trim();
        _turnText = "";
        if (_pill is not null && _lastAnswer.Length > 0) _pillText.Text = _lastAnswer;
        ShowBubble();
    }

    private void OnUserSpeech(string piece)
    {
        if (System.Environment.TickCount64 - _heardAt > 2000) { _request = ""; _turnText = ""; }
        _heardAt = System.Environment.TickCount64;
        _request += piece;
        ShowBubble();
    }

    // ================================================================== confirmation

    private void OnConfirm(ConfirmPrompt? prompt)
    {
        if (_confirm is { } old)
        {
            _confirm = null;
            try { _wm.RemoveView(old); } catch (Java.Lang.IllegalArgumentException) { }
        }
        if (prompt is null) return;

        var card = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
        card.Background = Rounded(Surface, Dp(28), Line);
        card.Elevation = Dp(10);
        card.SetPadding(Dp(22), Dp(18), Dp(22), Dp(16));
        var title = new TextView(_ctx) { Text = prompt.Title, TextSize = 18 };
        title.SetTextColor(Color.White);
        title.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal), TypefaceStyle.Normal);
        card.AddView(title);
        var what = new TextView(_ctx) { Text = $"Vox wil {prompt.What}." + (_session.Listening ? "\nJe kunt ook \"ja\" of \"nee\" zeggen." : ""), TextSize = 14 };
        what.SetTextColor(Secondary);
        what.SetPadding(0, Dp(4), 0, Dp(14));
        card.AddView(what);
        var row = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.End);
        var no = PillButton("Annuleren", Circle(Color.Argb(0x1F, 0xFF, 0xFF, 0xFF)));
        no.Click += (_, _) => _session.AnswerConfirm(false);
        var yes = PillButton("Bevestigen", Gradient(Dp(22)));
        yes.Click += (_, _) => _session.AnswerConfirm(true);
        row.AddView(no, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(44)) { RightMargin = Dp(10) });
        row.AddView(yes, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(44)));
        card.AddView(row);

        var frame = new FrameLayout(_ctx);
        frame.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));
        frame.AddView(card);
        var lp = new WindowManagerLayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent,
            WindowManagerTypes.AccessibilityOverlay, WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen, Format.Translucent)
        { Gravity = GravityFlags.Bottom };
        _wm.AddView(frame, lp);
        card.TranslationY = Dp(60);
        card.Alpha = 0f;
        card.Animate()!.TranslationY(0f).Alpha(1f).SetDuration(240).SetInterpolator(new DecelerateInterpolator(2f)).Start();
        _confirm = frame;
        if (_busy) ShowPill("Wacht op jouw bevestiging");
    }

    // ================================================================== building blocks

    private WindowManagerLayoutParams FullScreen(WindowManagerFlags flags)
    {
        var lp = new WindowManagerLayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent,
            WindowManagerTypes.AccessibilityOverlay, flags, Format.Translucent);
        lp.FitInsetsTypes = 0;
        lp.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
        return lp;
    }

    private float CornerRadius()
    {
        try
        {
            var display = _ctx.GetSystemService(Context.DisplayService)!.JavaCast<global::Android.Hardware.Display.DisplayManager>()!.GetDisplay(0);
            if (OperatingSystem.IsAndroidVersionAtLeast(31) && display?.GetRoundedCorner((int)RoundedCornerPosition.TopLeft) is { } c) return c.Radius;
        }
        catch (Exception) { }
        return Dp(40);
    }

    private static GradientDrawable Rounded(Color fill, float radius, Color? stroke = null)
    {
        var d = new GradientDrawable();
        d.SetColor(fill);
        d.SetCornerRadius(radius);
        if (stroke is { } s) d.SetStroke(1, s);
        return d;
    }

    private static GradientDrawable Circle(Color fill)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Oval);
        d.SetColor(fill);
        return d;
    }

    private static GradientDrawable Gradient(float radius)
    {
        var d = new GradientDrawable(GradientDrawable.Orientation.TlBr!, Accent);
        d.SetCornerRadius(radius);
        return d;
    }

    private ImageView RoundIcon(int icon)
    {
        var v = new ImageView(_ctx) { Clickable = true, Focusable = false };
        v.SetImageResource(icon);
        v.SetScaleType(ImageView.ScaleType.Center);
        v.Background = Circle(Color.Argb(0x1F, 0xFF, 0xFF, 0xFF));
        return v;
    }

    private TextView PillButton(string text, Drawable background)
    {
        var b = new TextView(_ctx) { Text = text, TextSize = 15, Gravity = GravityFlags.Center, Clickable = true, Background = background };
        b.SetTextColor(Color.White);
        b.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal), TypefaceStyle.Normal);
        b.SetPadding(Dp(20), 0, Dp(20), 0);
        return b;
    }

    /// <summary>The root of the chat card: Back closes it.</summary>
    private sealed class PanelRoot(Context context, Action onBack) : FrameLayout(context)
    {
        public override bool DispatchKeyEvent(KeyEvent? e)
        {
            if (e?.KeyCode == Keycode.Back)
            {
                if (e.Action == KeyEventActions.Up) onBack();
                return true;
            }
            return base.DispatchKeyEvent(e);
        }
    }

    private sealed class Insets(Func<View, WindowInsets, WindowInsets> apply) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets) => apply(v, insets);
    }

    /// <summary>A soft glow along the rounded screen edge, in the accent colours. Static, so screenshots stay comparable.</summary>
    private sealed class GlowView : View
    {
        private readonly int[] _colors;
        private readonly float _line, _blur, _radius;
        private readonly Paint _soft = new(PaintFlags.AntiAlias) { StrokeWidth = 0 };
        private readonly Paint _sharp = new(PaintFlags.AntiAlias);

        public GlowView(Context context, int[] colors, float line, float blur, float radius) : base(context)
        {
            _colors = [.. colors, colors[0]];
            _line = line;
            _blur = blur;
            _radius = radius;
            SetLayerType(LayerType.Software, null);
            _soft.SetStyle(Paint.Style.Stroke);
            _soft.StrokeWidth = blur;
            _soft.SetMaskFilter(new BlurMaskFilter(blur, BlurMaskFilter.Blur.Normal!));
            _soft.Alpha = 170;
            _sharp.SetStyle(Paint.Style.Stroke);
            _sharp.StrokeWidth = line;
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            int w = Width, h = Height;
            using var shader = new SweepGradient(w / 2f, h / 2f, _colors, null);
            _soft.SetShader(shader);
            _sharp.SetShader(shader);
            float i = _line / 2f;
            using var rect = new RectF(i, i, w - i, h - i);
            canvas.DrawRoundRect(rect, _radius, _radius, _soft);
            canvas.DrawRoundRect(rect, _radius, _radius, _sharp);
        }
    }
}
