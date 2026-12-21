using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Vox.Android.Audio;
using Vox.Shared;

namespace Vox.Android.Session;

/// <summary>
/// The Vox bar on the phone, an accessibility overlay (no "draw over other apps" permission needed). Collapsed it is
/// one line in the status bar: status or answer, and a stop button. A tap opens it: the whole answer and a text field.
/// A confirmation question opens it with Bevestigen/Annuleren. While closed it takes no keyboard focus, so the app
/// below stays the active window that Vox reads and operates.
/// </summary>
public sealed class OverlayBar
{
    private readonly Context _ctx;
    private readonly AndroidSession _session;
    private readonly IWindowManager _wm;
    private readonly Handler _ui = new(Looper.MainLooper!);
    private readonly int _barHeight;
    private WindowManagerLayoutParams _lp = null!;
    private LinearLayout _root = null!;
    private TextView _line = null!, _answer = null!, _confirmText = null!;
    private Button _mic = null!;
    private LinearLayout _panel = null!, _confirmRow = null!;
    private EditText _input = null!;
    private string _turnText = "";
    private bool _shown, _open;

    public OverlayBar(Context serviceContext, AndroidSession session)
    {
        _ctx = serviceContext;
        _session = session;
        _wm = serviceContext.GetSystemService(Context.WindowService)!.JavaCast<IWindowManager>()!;
        int id = serviceContext.Resources!.GetIdentifier("status_bar_height", "dimen", "android");
        _barHeight = id > 0 ? serviceContext.Resources.GetDimensionPixelSize(id) : 90;
        session.OverlayHeight = _barHeight;
    }

    public bool IsShown => _shown;

    public void Show() => _ui.Post(() =>
    {
        if (_shown) return;
        Build();
        _wm.AddView(_root, _lp);
        _shown = true;
        _session.Status += OnStatus;
        _session.AssistantText += OnAssistantText;
        _session.TurnComplete += OnTurnComplete;
        _session.ConfirmChanged += OnConfirm;
        _session.ListeningChanged += OnListening;
        _session.UserSpeech += OnUserSpeech;
        OnListening(_session.Listening, null);
        SetLine("Vox staat klaar. Tik hier om te typen.");
    });

    public void Hide() => _ui.Post(() =>
    {
        if (!_shown) return;
        _session.Status -= OnStatus;
        _session.AssistantText -= OnAssistantText;
        _session.TurnComplete -= OnTurnComplete;
        _session.ConfirmChanged -= OnConfirm;
        _session.ListeningChanged -= OnListening;
        _session.UserSpeech -= OnUserSpeech;
        _wm.RemoveView(_root);
        _shown = false;
        _open = false;
    });

    /// <summary>
    /// The ✕: stops what Vox is doing, stops listening and hides the bar. The accessibility service stays on;
    /// "Vox-balk tonen" in the app brings the bar back.
    /// </summary>
    public void Close()
    {
        _session.Stop();
        if (_session.Listening) VoxListenService.Stop(_ctx);
        Hide();
    }

    private void Build()
    {
        _lp = new WindowManagerLayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent,
            WindowManagerTypes.AccessibilityOverlay,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen,
            Format.Translucent)
        { Gravity = GravityFlags.Top | GravityFlags.Left };

        _root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
        _root.SetBackgroundColor(Color.Argb(235, 0x10, 0x18, 0x24));

        // The line in the status bar.
        var row = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, _barHeight);
        row.SetPadding(24, 0, 8, 0);
        _line = new TextView(_ctx) { TextSize = 12, Ellipsize = TextUtils.TruncateAt.End };
        _line.SetSingleLine(true);
        _line.SetTextColor(Color.White);
        row.AddView(_line, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        _mic = SmallButton("🎤 Uit", Color.Rgb(0x42, 0x42, 0x42));
        _mic.Click += (_, _) => ToggleListening();
        row.AddView(_mic, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, _barHeight - 8) { RightMargin = 8 });
        var stop = SmallButton("■ Stop", Color.Rgb(0xC6, 0x28, 0x28));
        stop.Click += (_, _) => _session.Stop();
        row.AddView(stop, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, _barHeight - 8) { RightMargin = 8 });
        var close = SmallButton("✕", Color.Rgb(0x42, 0x42, 0x42));
        close.Click += (_, _) => Close();
        row.AddView(close, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, _barHeight - 8));
        row.Click += (_, _) => SetOpen(!_open);
        _root.AddView(row);

        // The panel: whole answer, text field.
        _panel = new LinearLayout(_ctx) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        _panel.SetPadding(24, 8, 24, 16);
        _answer = new TextView(_ctx) { TextSize = 14 };
        _answer.SetTextColor(Color.White);
        _answer.SetMaxLines(8);
        _panel.AddView(_answer);
        var inputRow = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        _input = new EditText(_ctx) { Hint = "Typ een opdracht voor Vox", TextSize = 15, ImeOptions = ImeAction.Send };
        _input.SetSingleLine(true);
        _input.SetTextColor(Color.White);
        _input.SetHintTextColor(Color.Gray);
        _input.EditorAction += (_, e) => { Send(); e.Handled = true; };
        inputRow.AddView(_input, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        var send = SmallButton("Stuur", Color.Rgb(0x1E, 0x88, 0xE5));
        send.Click += (_, _) => Send();
        inputRow.AddView(send);
        _panel.AddView(inputRow);
        _root.AddView(_panel);

        // The confirmation question.
        _confirmRow = new LinearLayout(_ctx) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        _confirmRow.SetPadding(24, 8, 24, 16);
        _confirmText = new TextView(_ctx) { TextSize = 16 };
        _confirmText.SetTextColor(Color.White);
        _confirmRow.AddView(_confirmText);
        var buttons = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        var yes = SmallButton("Bevestigen", Color.Rgb(0x2E, 0x7D, 0x32));
        yes.Click += (_, _) => _session.AnswerConfirm(true);
        var no = SmallButton("Annuleren", Color.Rgb(0x61, 0x61, 0x61));
        no.Click += (_, _) => _session.AnswerConfirm(false);
        buttons.AddView(yes);
        buttons.AddView(no);
        _confirmRow.AddView(buttons);
        _root.AddView(_confirmRow);
    }

    private Button SmallButton(string text, Color color)
    {
        var b = new Button(_ctx) { Text = text, TextSize = 12, StateListAnimator = null };
        b.SetAllCaps(false);
        b.SetTextColor(Color.White);
        b.SetPadding(24, 0, 24, 0);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.Background = new ColorDrawable(color);
        return b;
    }

    /// <summary>Opens the panel with the text field (the bar then takes the keyboard focus) or closes it again.</summary>
    private void SetOpen(bool open)
    {
        _open = open;
        _panel.Visibility = open ? ViewStates.Visible : ViewStates.Gone;
        if (open) _lp.Flags &= ~WindowManagerFlags.NotFocusable;
        else _lp.Flags |= WindowManagerFlags.NotFocusable;
        _wm.UpdateViewLayout(_root, _lp);
        var imm = _ctx.GetSystemService(Context.InputMethodService)!.JavaCast<InputMethodManager>()!;
        if (open)
        {
            _input.RequestFocus();
            _input.PostDelayed(() => imm.ShowSoftInput(_input, ShowFlags.Implicit), 100);
        }
        else imm.HideSoftInputFromWindow(_input.WindowToken, HideSoftInputFlags.None);
    }

    private void Send()
    {
        var text = _input.Text?.Trim() ?? "";
        if (text.Length == 0) return;
        _input.Text = "";
        // Close first: the app below must be the active window again before Vox looks at the screen.
        SetOpen(false);
        _turnText = "";
        _answer.Text = "";
        SetLine("Jij: " + text);
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            await _session.SendTextAsync(text).ConfigureAwait(false);
        });
    }

    private void SetLine(string text) => _line.Text = text;

    private void ToggleListening()
    {
        if (_session.Listening) { VoxListenService.Stop(_ctx); return; }
        if (_ctx.CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) != global::Android.Content.PM.Permission.Granted)
        {
            SetLine("Geef Vox eerst toegang tot de microfoon: open de Vox-app en tik op Luisteren.");
            return;
        }
        try { VoxListenService.Start(_ctx); }
        catch (Exception ex) { SetLine("Luisteren kon niet starten: " + ex.Message); }
    }

    private void OnListening(bool on, string? problem) => _ui.Post(() =>
    {
        _mic.Text = on ? "🎤 Aan" : "🎤 Uit";
        _mic.Background = new ColorDrawable(on ? Color.Rgb(0x1E, 0x88, 0xE5) : Color.Rgb(0x42, 0x42, 0x42));
        if (problem is not null) SetLine(problem);
    });

    private string _heard = "";
    private long _heardAt;

    private void OnUserSpeech(string piece) => _ui.Post(() =>
    {
        // A new utterance after a pause starts a new line.
        if (System.Environment.TickCount64 - _heardAt > 2000) { _heard = ""; _turnText = ""; }
        _heardAt = System.Environment.TickCount64;
        _heard += piece;
        SetLine("Jij: " + _heard.Trim());
    });

    private void OnStatus(string status) => _ui.Post(() => { if (_turnText.Length == 0 || !status.StartsWith("klaar", StringComparison.Ordinal)) SetLine(status); });

    private void OnAssistantText(string piece) => _ui.Post(() =>
    {
        _turnText += piece;
        _answer.Text = _turnText.Trim();
        SetLine("Vox: " + _turnText.Trim());
    });

    private void OnTurnComplete(string summary) => _ui.Post(() =>
    {
        if (_turnText.Length > 0) _answer.Text = _turnText.Trim() + "\n(" + summary + ")";
        _turnText = "";
    });

    private void OnConfirm(ConfirmPrompt? prompt) => _ui.Post(() =>
    {
        _confirmRow.Visibility = prompt is null ? ViewStates.Gone : ViewStates.Visible;
        if (prompt is not null)
        {
            _confirmText.Text = $"{prompt.Title}\nVox wil {prompt.What}.";
            SetLine("Bevestigen? " + prompt.What);
        }
        _wm.UpdateViewLayout(_root, _lp);
    });
}
