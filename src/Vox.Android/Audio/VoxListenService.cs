using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Media.Audiofx;
using Android.OS;
using Android.Util;
using Vox.Android.Session;

namespace Vox.Android.Audio;

/// <summary>
/// Listening: the microphone at 16 kHz mono with the phone's echo cancellation and noise suppression, in a foreground
/// service of type microphone (required since Android 14). Every 20 ms frame goes to the session. A notification shows
/// that Vox is listening; stopping it ends the recording.
/// </summary>
[Service(Name = "nl.vox.proef.VoxListenService", Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class VoxListenService : Service
{
    public const int SampleRate = 16000;
    private const int FrameBytes = SampleRate / 50 * 2; // 20 ms
    private const string Channel = "vox-listen";
    private const string Tag = "Vox";

    public static VoxListenService? Instance { get; private set; }
    public static bool IsListening => Instance?._running == true;

    /// <summary>Whether the phone has echo cancellation for this recording (else Gemini may hear its own voice).</summary>
    public static bool EchoCancel { get; private set; }

    private AudioRecord? _rec;
    private AcousticEchoCanceler? _aec;
    private NoiseSuppressor? _ns;
    private Thread? _thread;
    private volatile bool _running;

    public static void Start(Context c) => c.StartForegroundService(new Intent(c, typeof(VoxListenService)));
    public static void Stop(Context c) => c.StopService(new Intent(c, typeof(VoxListenService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(Channel, "Vox luistert", NotificationImportance.Low));
        var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(VoxListenService)).SetAction("stop"), PendingIntentFlags.Immutable);
        if (intent?.Action == "stop") { StopSelf(); return StartCommandResult.NotSticky; }
        var n = new Notification.Builder(this, Channel)
            .SetContentTitle("Vox luistert")
            .SetContentText("Zeg wat Vox moet doen. Tik op Stoppen om het luisteren uit te zetten.")
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetOngoing(true)
            .AddAction(new Notification.Action.Builder(null, "Stoppen", stop).Build())
            .Build();
        try
        {
            StartForeground(1, n, ForegroundService.TypeMicrophone);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Luisteren kon niet starten: " + ex.Message);
            AndroidSession.Current.ReportListening(false, "Luisteren kon niet starten: " + ex.Message);
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        Instance = this;
        if (!_running) StartMic();
        return StartCommandResult.NotSticky;
    }

    private void StartMic()
    {
        int min = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        _rec = new AudioRecord(AudioSource.VoiceCommunication, SampleRate, ChannelIn.Mono, Encoding.Pcm16bit, Math.Max(min, FrameBytes * 10));
        if (_rec.State != State.Initialized)
        {
            AndroidSession.Current.ReportListening(false, "De microfoon kon niet worden geopend (toestemming?).");
            StopSelf();
            return;
        }
        if (AcousticEchoCanceler.IsAvailable) { _aec = AcousticEchoCanceler.Create(_rec.AudioSessionId); _aec?.SetEnabled(true); }
        if (NoiseSuppressor.IsAvailable) { _ns = NoiseSuppressor.Create(_rec.AudioSessionId); _ns?.SetEnabled(true); }
        EchoCancel = _aec?.Enabled == true;
        _rec.StartRecording();
        _running = true;
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "Vox microfoon", Priority = System.Threading.ThreadPriority.AboveNormal };
        _thread.Start();
        Log.Info(Tag, $"Luisteren gestart (echo-onderdrukking {(EchoCancel ? "aan" : "niet beschikbaar")}, ruisonderdrukking {(_ns?.Enabled == true ? "aan" : "uit")})");
        AndroidSession.Current.ReportListening(true, null);
    }

    private void ReadLoop()
    {
        var buf = new byte[FrameBytes];
        var session = AndroidSession.Current;
        while (_running && _rec is { } rec)
        {
            int n = rec.Read(buf, 0, buf.Length);
            if (n <= 0) { Thread.Sleep(5); continue; }
            try { session.OnMicFrame(buf, n); }
            catch (Exception ex) { Log.Warn(Tag, "Microfoonframe: " + ex.Message); }
        }
    }

    public override void OnDestroy()
    {
        _running = false;
        try { _rec?.Stop(); } catch { }
        _thread?.Join(500);
        _rec?.Release();
        _aec?.Release();
        _ns?.Release();
        _rec = null;
        Instance = null;
        AndroidSession.Current.ReportListening(false, null);
        Log.Info(Tag, "Luisteren gestopt");
        base.OnDestroy();
    }
}
