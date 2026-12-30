using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Vox.Core;

namespace Vox.App;

/// <summary>
/// The confirmation popup before an important step (sending, saving, deleting, buying). It never takes the focus away
/// from the user's program; Enter and Esc reach it anyway through a keyboard hook that is only installed while it is
/// open, and swallowed so the program underneath does not get them. Keys sent by software (Vox itself) never count.
/// A question that comes while the user is busy elsewhere (<see cref="ConfirmPrompt.Keys"/> off) only takes the buttons.
/// </summary>
public partial class ConfirmWindow : Window
{
    private readonly Action<bool> _answer;
    private readonly Action _typed;
    private bool _watchKeys; // the user interrupted Vox: typing elsewhere meanwhile matters for going on
    private readonly Native.LowLevelKeyboardProc _proc;
    private readonly DispatcherTimer _countdown;
    private IntPtr _hook;
    private IntPtr _hwnd;
    private DateTime _expiresUtc;
    private string _noAnswer = "";
    private bool _open;
    private bool _keys = true; // this question can be answered with Enter and Esc
    private int _swallowUp; // the key-up of the Enter/Esc that answered is swallowed too

    /// <param name="typed">The user typed in another program while Vox asked whether it must stop.</param>
    public ConfirmWindow(Action<bool> answer, Action typed)
    {
        InitializeComponent();
        _typed = typed;
        _answer = answer;
        _proc = HookProc; // keep the delegate alive
        YesButton.Click += (_, _) => Answer(true);
        NoButton.Click += (_, _) => Answer(false);
        _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdown.Tick += (_, _) => UpdateCountdown();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.SetExStyle(_hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE, 0);
            // Like the overlay: not on screenshots, so the models never see (or click) it.
            if (Environment.GetEnvironmentVariable("VOX_ALLOW_CAPTURE") != "1")
                Native.SetWindowDisplayAffinity(_hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        };
        SizeChanged += (_, _) => Reposition();
    }

    /// <summary>Shows the question, or closes the popup when <paramref name="prompt"/> is null.</summary>
    public void ShowPrompt(ConfirmPrompt? prompt)
    {
        if (prompt is null) { ClosePopup(); return; }
        TitleText.Text = prompt.Title;
        WhatText.Text = prompt.Sentence;
        VoiceText.Visibility = prompt.Voice ? Visibility.Visible : Visibility.Collapsed;
        YesText.Text = prompt.Yes;
        NoText.Text = prompt.No;
        YesKey.Visibility = NoKey.Visibility = prompt.Keys ? Visibility.Visible : Visibility.Collapsed;
        _keys = prompt.Keys;
        _watchKeys = prompt.IsInterrupt;
        _noAnswer = prompt.NoAnswer;
        _expiresUtc = prompt.ExpiresUtc;
        UpdateCountdown();
        _open = true;
        if (!IsVisible) Show();
        Reposition();
        if (_keys || _watchKeys) InstallHook();
        _countdown.Start();
        System.Media.SystemSounds.Asterisk.Play();
    }

    private void ClosePopup()
    {
        _open = false;
        _countdown.Stop();
        if (_swallowUp == 0) RemoveHook();
        else
        {
            // Wait for the release of the key that answered, so the program underneath does not get half a keystroke.
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            t.Tick += (_, _) => { t.Stop(); _swallowUp = 0; RemoveHookIfClosed(); };
            t.Start();
        }
        if (IsVisible) Hide();
    }

    private void RemoveHookIfClosed()
    {
        if (!_open) RemoveHook();
    }

    private void Answer(bool yes)
    {
        if (!_open) return;
        ClosePopup();
        _answer(yes);
    }

    private void UpdateCountdown()
    {
        var left = _expiresUtc - DateTime.UtcNow;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        CountdownText.Text = $"Geen antwoord binnen {(int)left.TotalMinutes}:{left.Seconds:00}, {_noAnswer}.";
    }

    /// <summary>Centred a little above the middle of the screen the user works on.</summary>
    private void Reposition()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = wa.Top + Math.Max(60, (wa.Height - ActualHeight) * 0.38);
    }

    // ------------------------------------------------------------------ Enter / Esc anywhere

    private void InstallHook()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            VoxLog.Write("Bevestigingspopup: toetsenbordhook mislukt (fout " + Marshal.GetLastWin32Error() + "); alleen de knoppen werken.");
    }

    private void RemoveHook()
    {
        if (_hook == IntPtr.Zero) return;
        Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private const int VK_RETURN = 0x0D, VK_ESCAPE = 0x1B;

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
            bool up = msg is Native.WM_KEYUP or Native.WM_SYSKEYUP;
            if (_open && _watchKeys && down && (k.flags & Native.LLKHF_INJECTED) == 0) _typed();
            if ((k.flags & Native.LLKHF_INJECTED) == 0 && k.vkCode is VK_RETURN or VK_ESCAPE)
            {
                if (up && _swallowUp == k.vkCode)
                {
                    _swallowUp = 0;
                    Dispatcher.BeginInvoke(RemoveHookIfClosed);
                    return 1;
                }
                // Ctrl+Alt+Esc is the emergency stop, Ctrl+Enter or Alt+Enter mean something else: leave those alone.
                bool modifier = Native.IsDown(Native.VK_CONTROL) || Native.IsDown(Native.VK_MENU)
                                || Native.IsDown(Native.VK_LWIN) || Native.IsDown(Native.VK_RWIN);
                if (down && _open && _keys && !modifier)
                {
                    _swallowUp = k.vkCode;
                    bool yes = k.vkCode == VK_RETURN;
                    Dispatcher.BeginInvoke(() => Answer(yes));
                    return 1;
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    protected override void OnClosed(EventArgs e)
    {
        RemoveHook();
        _countdown.Stop();
        base.OnClosed(e);
    }
}
