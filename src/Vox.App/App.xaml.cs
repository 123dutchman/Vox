using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Vox.Audio;
using Vox.Core;

namespace Vox.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstance;
    private VoxSettings _settings = new();
    private string _apiKey = "";
    private VoxSession? _session;
    private OverlayWindow? _overlay;
    private ConfirmWindow? _confirmWindow;
    private TrayIcon? _tray;
    private GlobalHotkeys? _hotkeys;
    private MouseWatcher? _mouseWatcher;
    private UiWatchdog? _uiWatchdog;
    private bool _settingsOpen;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Local\Vox.SingleInstance", out bool isNew);
        if (!isNew)
        {
            MessageBox.Show("Vox draait al. Je vindt het in het systeemvak (rechtsonder).", "Vox",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            VoxLog.Write("Onverwachte fout (UI): " + ex.Exception);
            MessageBox.Show("Er ging iets mis: " + ex.Exception.Message, "Vox", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => VoxLog.Write("Onverwachte fout: " + ex.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, ex) => { VoxLog.Write("Taakfout: " + ex.Exception.Message); ex.SetObserved(); };

        VoxLog.Write("Vox start");
        _settings = VoxSettings.Load();

        var key = VoxSettings.LoadApiKey();
        if (string.IsNullOrWhiteSpace(key) && _settings.NeedsGeminiKey)
        {
            var dlg = new SettingsWindow(_settings, firstRun: true);
            SetWindowIcon(dlg);
            if (dlg.ShowDialog() != true || (string.IsNullOrWhiteSpace(dlg.ApiKey) && dlg.Result.NeedsGeminiKey))
            {
                Shutdown();
                return;
            }
            _settings = dlg.Result;
            _settings.Save();
            key = dlg.ApiKey;
        }
        _apiKey = key ?? "";

        _session = new VoxSession(_settings, _apiKey);
        _overlay = new OverlayWindow(_session, _settings, SaveSettings, OpenSettings, Quit);
        _overlay.Show();
        _session.RestoreUserFocus = () => Dispatcher.InvokeAsync(() => _overlay.RestoreUserFocus()).Task;
        var confirmSession = _session;
        _confirmWindow = new ConfirmWindow(yes => confirmSession.AnswerConfirmation(yes));
        SetWindowIcon(_confirmWindow);
        _session.ConfirmationPrompt += p => Dispatcher.BeginInvoke(() => _confirmWindow?.ShowPrompt(p));
        Vox.Automation.WindowManager.OwnWindowsClickThrough = on => Dispatcher.Invoke(() => _overlay.SetClickThrough(on));

        _tray = new TrayIcon(
            toggleOverlay: () => Dispatcher.Invoke(() => _overlay.ToggleVisibility()),
            openSettings: () => Dispatcher.Invoke(OpenSettings),
            openLogs: () => Process.Start("explorer.exe", VoxLog.LogDir),
            quit: () => Dispatcher.Invoke(Quit));

        InstallHotkeys();
        var session = _session;
        _uiWatchdog = new UiWatchdog(Dispatcher);
        _mouseWatcher = new MouseWatcher(() => session.IsWorkingOnScreen, () => Dispatcher.BeginInvoke(session.StopForMouse));

        try
        {
            await _session.StartAsync();
        }
        catch (Exception ex)
        {
            VoxLog.Write("Starten mislukt: " + ex);
            MessageBox.Show("Vox kon de audio niet starten: " + ex.Message, "Vox", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void InstallHotkeys()
    {
        _hotkeys?.Dispose();
        _hotkeys = new GlobalHotkeys(Dispatcher);
        var h = _settings.Hotkeys;
        if (HotkeyChord.TryParse(h.FocusInput, out var focus))
            _hotkeys.Register(focus, () => _overlay?.BeginTextInput());
        if (HotkeyChord.TryParse(h.Listen, out var listen))
            _hotkeys.Register(listen, () => _ = _session?.ListenPressedAsync(), () => _session?.ListenReleased());
        if (HotkeyChord.TryParse(h.EmergencyStop, out var stop))
            _hotkeys.Register(stop, () => _session?.EmergencyStop());
        try
        {
            _hotkeys.Install();
        }
        catch (Exception ex)
        {
            VoxLog.Write(ex.Message);
            _tray?.ShowBalloon("Vox", "Sneltoetsen konden niet worden geactiveerd: " + ex.Message);
        }
    }

    private void SaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception ex) { VoxLog.Write("Instellingen opslaan mislukt: " + ex.Message); }
    }

    private async void OpenSettings()
    {
        if (_settingsOpen || _session is null) return;
        _settingsOpen = true;
        try
        {
            string devices = $"Microfoon: {_session.MicDeviceName ?? "(niet actief)"}" +
                             (_session.IsMicOpen ? (_session.IsEchoCancelling ? " — met echo-onderdrukking" : " — zonder echo-onderdrukking") : "") +
                             $"\nAfspelen via: {_session.OutputDeviceName ?? "-"}";
            try
            {
                devices += AudioDevices.LooksLikeHeadset(AudioDevices.DefaultRender()) ? " (lijkt een koptelefoon)" : " (lijkt speakers)";
            }
            catch { /* device info is optional */ }

            var dlg = new SettingsWindow(_settings, firstRun: false, devices);
            SetWindowIcon(dlg);
            if (dlg.ShowDialog() == true && (dlg.ApiKey is { Length: > 0 } || !dlg.Result.NeedsGeminiKey))
            {
                var hotkeysChanged = dlg.Result.Hotkeys.FocusInput != _settings.Hotkeys.FocusInput
                                     || dlg.Result.Hotkeys.Listen != _settings.Hotkeys.Listen
                                     || dlg.Result.Hotkeys.EmergencyStop != _settings.Hotkeys.EmergencyStop;
                CopySettings(dlg.Result, _settings);
                _apiKey = dlg.ApiKey ?? "";
                SaveSettings();
                await _session.ApplySettingsAsync(_settings, _apiKey);
                if (hotkeysChanged) InstallHotkeys();
                _overlay?.RefreshFromSettings();
            }
        }
        finally
        {
            _settingsOpen = false;
        }
    }

    /// <summary>Copies values into the shared settings instance (the overlay holds a reference to it).</summary>
    private static void CopySettings(VoxSettings from, VoxSettings to)
    {
        foreach (var p in typeof(VoxSettings).GetProperties().Where(p => p.CanWrite))
            p.SetValue(to, p.GetValue(from));
    }

    private static void SetWindowIcon(Window w)
    {
        try
        {
            using var icon = TrayIcon.CreateIcon();
            w.Icon = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        catch { /* cosmetic */ }
    }

    private async void Quit()
    {
        VoxLog.Write("Vox stopt");
        _uiWatchdog?.Dispose();
        _hotkeys?.Dispose();
        _mouseWatcher?.Dispose();
        _tray?.Dispose();
        _confirmWindow?.Close();
        _overlay?.Close();
        if (_session is not null)
        {
            var dispose = _session.DisposeAsync().AsTask();
            await Task.WhenAny(dispose, Task.Delay(2000));
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeys?.Dispose();
        _mouseWatcher?.Dispose();
        _tray?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
