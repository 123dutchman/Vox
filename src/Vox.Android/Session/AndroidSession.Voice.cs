using System.Diagnostics;
using Vox.Android.Audio;
using Vox.Android.Control;
using Vox.Gemini;
using Vox.Shared;

namespace Vox.Android.Session;

/// <summary>Phase 4: talking to Vox. The microphone streams to Gemini Live, which also answers with its voice.</summary>
public sealed partial class AndroidSession
{
    public const string VoiceGuide = """
        ## Alleen reageren op opdrachten
        De microfoon hoort ook gesprekken van de gebruiker met anderen en geluid uit de omgeving.
        - Reageer alleen op een opdracht of vraag die duidelijk aan jou gericht is: iets wat je op de telefoon kunt doen, of een vraag aan Vox. Wordt "Vox" genoemd, dan is het zeker voor jou.
        - Bij gesprekken tussen mensen, losse woorden of geluid zeg je niets en roep je geen tools aan. Twijfel je, zeg dan niets.
        - Zegt de gebruiker alleen "ja" of "nee" terwijl Vox om bevestiging vraagt, dan is dat het antwoord daarop en geen nieuwe opdracht.
        """;

    private SpeechPlayer? _player;
    private readonly SpokenStop _spokenStop = new();

    // Voice activity on the phone itself: for the screenshot at the start of speech and for the latency.
    private long _voiceStart, _lastVoice, _lastSpeechFrame;
    private bool _speaking;
    private double _noise = 300;

    /// <summary>The microphone is on.</summary>
    public bool Listening { get; private set; }

    /// <summary>Listening switched on or off; the text is a problem to show, if any.</summary>
    public event Action<bool, string?>? ListeningChanged;
    /// <summary>What the user said, as Gemini transcribed it (in pieces).</summary>
    public event Action<string>? UserSpeech;

    /// <summary>Called by the listening service.</summary>
    internal void ReportListening(bool on, string? problem)
    {
        Listening = on;
        if (on)
        {
            _player ??= new SpeechPlayer();
            _ = EnsureConnectedAsync().ContinueWith(t =>
            {
                if (t.IsFaulted) Status?.Invoke("Verbinden mislukt: " + t.Exception?.InnerException?.Message);
                else Status?.Invoke(VoxListenService.EchoCancel ? "Vox luistert" : "Vox luistert (zonder echo-onderdrukking: gebruik liefst een oortje)");
            }, TaskScheduler.Default);
        }
        else
        {
            _player?.Clear();
            Status?.Invoke(problem ?? "luisteren uit");
        }
        Write($"Luisteren {(on ? "aan" : "uit")}{(problem is null ? "" : ": " + problem)}");
        ListeningChanged?.Invoke(on, problem);
    }

    /// <summary>A 20 ms microphone frame (16 kHz, 16-bit mono).</summary>
    internal void OnMicFrame(byte[] buf, int count)
    {
        var client = _client;
        if (client is not { IsReady: true })
        {
            if (client is null && _connecting is not { IsCompleted: false }) _ = EnsureConnectedAsync().ContinueWith(_ => { }, TaskScheduler.Default);
            return;
        }
        DetectVoice(buf, count);
        client.SendAudio(buf.AsSpan(0, count));
    }

    private void DetectVoice(byte[] buf, int count)
    {
        double sum = 0;
        int samples = count / 2;
        for (int i = 0; i + 1 < count; i += 2)
        {
            short s = (short)(buf[i] | (buf[i + 1] << 8));
            sum += s * (double)s;
        }
        double rms = Math.Sqrt(sum / Math.Max(1, samples));
        long now = Stopwatch.GetTimestamp();
        // Vox' own voice: the echo cancellation removes most of it, but do not let it start a "user" utterance.
        bool selfTalking = _player is { } p && p.BusyUntilUtc > DateTime.UtcNow;
        double threshold = Math.Max(450, _noise * 3) * (selfTalking ? 2.5 : 1);
        if (rms > threshold)
        {
            if (!_speaking && Stopwatch.GetElapsedTime(_lastVoice).TotalMilliseconds > 700)
            {
                _speaking = true;
                _voiceStart = now;
                ForceTestMode = false;
                // A new utterance after a stop is a new request (not the "stop" itself, which halted a moment ago).
                if (_halt is not null && Stopwatch.GetElapsedTime(_haltedAt).TotalMilliseconds > 1500) _halt = null;
                if (Stopwatch.GetElapsedTime(_lastSpeechFrame).TotalMilliseconds > 1500)
                {
                    _lastSpeechFrame = now;
                    _ = Task.Run(SendSpeechFrameAsync);
                }
            }
            _lastVoice = now;
        }
        else
        {
            _noise = _noise * 0.995 + rms * 0.005;
            if (_speaking && Stopwatch.GetElapsedTime(_lastVoice).TotalMilliseconds > 500)
            {
                _speaking = false;
                // The user stopped talking: from here the reaction time counts.
                lock (_sync)
                {
                    _requestStart = _voiceStart;
                    _textSent = _lastVoice;
                    _firstSeen = false;
                    _toolCount = 0;
                }
            }
        }
    }

    /// <summary>The user starts talking: show the model the screen (only in the allowed apps in test mode).</summary>
    private async Task SendSpeechFrameAsync()
    {
        try
        {
            if (VoxAccessibilityService.Instance is not { } service || _client is not { IsReady: true } client) return;
            if (CheckPlace() is { Look: not Look.Ok } place) { Write($"Geen schermbeeld bij spraak: {place.Reason}"); return; }
            _screen ??= new PhoneScreen(service);
            var shot = await _screen.TakeAsync().ConfigureAwait(false);
            if (CheckPlace().Look != Look.Ok) return;
            client.SendImage(shot.Jpeg);
            _screen.MarkSent(shot);
            Write($"Schermbeeld bij spraak ({shot.Ms} ms, {shot.Jpeg.Length / 1024} kB)");
        }
        catch (SecureScreenException ex) { Write("Geen schermbeeld bij spraak: " + ex.Message); }
        catch (Exception ex) { Write("Schermbeeld bij spraak mislukt: " + ex.Message); }
    }

    /// <summary>What Gemini heard: the answer to a confirmation question, or "stop".</summary>
    private void OnUserSpeech(string text)
    {
        UserSpeech?.Invoke(text);
        HeardRequest(text);
        if (_confirm.IsPending)
        {
            if (_confirm.Heard(text) is { } yes) { Write($"Bevestiging gesproken: {(yes ? "ja" : "nee")} (\"{text.Trim()}\")"); Status?.Invoke(yes ? "bevestigd" : "geannuleerd"); }
            return;
        }
        if (_spokenStop.Heard(text))
        {
            Write($"Gesproken stop: \"{text.Trim()}\"");
            Stop();
        }
    }

    private void OnModelAudio(byte[] pcm)
    {
        if (Listening) _player?.Enqueue(pcm);
    }

    private void OnInterrupted() => _player?.Clear();
}
