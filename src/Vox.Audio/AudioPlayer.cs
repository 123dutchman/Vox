using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Vox.Audio;

/// <summary>
/// Low-latency playback of the model's 24 kHz mono PCM. The output runs continuously
/// (silence when idle) so new audio starts without device start-up delay, and
/// <see cref="Clear"/> stops speech instantly on barge-in.
/// </summary>
public sealed class AudioPlayer : IDisposable
{
    private readonly BufferedWaveProvider _buffer;
    private readonly WasapiOut _out;
    private readonly MMDevice _device;

    public AudioPlayer(MMDevice? device = null, int latencyMs = 40)
    {
        _device = device ?? AudioDevices.DefaultRender();
        _buffer = new BufferedWaveProvider(new WaveFormat(AudioFormats.OutputRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromMinutes(2),
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
        _out = new WasapiOut(_device, AudioClientShareMode.Shared, useEventSync: true, latency: latencyMs);
        _out.Init(_buffer);
        _out.Play();
    }

    public string DeviceName => _device.FriendlyName;
    public MMDevice Device => _device;

    /// <summary>True while there is still model audio waiting to be played.</summary>
    public bool IsPlaying => _buffer.BufferedBytes > 0;

    public TimeSpan Buffered => _buffer.BufferedDuration;

    public void Enqueue(byte[] pcm24k) => _buffer.AddSamples(pcm24k, 0, pcm24k.Length);

    public void Clear() => _buffer.ClearBuffer();

    public void Dispose()
    {
        try { _out.Stop(); } catch { }
        _out.Dispose();
    }
}
