using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Vox.Audio;

/// <summary>Microphone source producing 20 ms frames of 16 kHz mono 16-bit PCM.</summary>
public interface IMicCapture : IDisposable
{
    /// <summary>Raised on a background thread with one 20 ms frame (640 bytes).</summary>
    event Action<ReadOnlyMemory<byte>>? FrameAvailable;
    event Action<Exception>? Failed;
    bool IsEchoCancelling { get; }
    bool IsRunning { get; }
    string DeviceName { get; }
    void Start();
    void Stop();
}

public static class AudioFormats
{
    public const int InputRate = 16000;
    public const int OutputRate = 24000;
    /// <summary>20 ms of 16 kHz mono 16-bit PCM.</summary>
    public const int FrameBytes = InputRate / 50 * 2;
}

/// <summary>Plain WASAPI shared-mode capture with low buffer latency (no echo cancellation).</summary>
public sealed class WasapiMicCapture : IMicCapture
{
    private readonly MMDevice _device;
    private WasapiCapture? _capture;
    private CaptureConverter? _converter;
    private readonly FrameChunker _chunker = new(AudioFormats.FrameBytes);

    public event Action<ReadOnlyMemory<byte>>? FrameAvailable;
    public event Action<Exception>? Failed;
    public bool IsEchoCancelling => false;
    public bool IsRunning { get; private set; }
    public string DeviceName => _device.FriendlyName;

    public WasapiMicCapture(MMDevice? device = null)
    {
        _device = device ?? AudioDevices.DefaultCapture();
    }

    public void Start()
    {
        if (IsRunning) return;
        _capture = new WasapiCapture(_device, useEventSync: true, audioBufferMillisecondsLength: 20);
        _converter = new CaptureConverter(_capture.WaveFormat);
        _chunker.Reset();
        _capture.DataAvailable += (_, e) =>
        {
            var pcm = _converter.Convert(e.Buffer.AsSpan(0, e.BytesRecorded));
            _chunker.Push(pcm, f => FrameAvailable?.Invoke(f));
        };
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null) Failed?.Invoke(e.Exception);
        };
        _capture.StartRecording();
        IsRunning = true;
    }

    public void Stop()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try { _capture?.StopRecording(); } catch { }
        _capture?.Dispose();
        _capture = null;
    }

    public void Dispose() => Stop();
}
