using System.Collections.Concurrent;
using Android.Media;

namespace Vox.Android.Audio;

/// <summary>
/// Plays Gemini's voice: 16-bit mono PCM at 24 kHz, streamed as it arrives. Played as voice communication, so the
/// phone's echo cancellation knows this sound and keeps it out of the microphone. <see cref="Clear"/> stops at once
/// (the user interrupted, or stop).
/// </summary>
public sealed class SpeechPlayer : IDisposable
{
    public const int SampleRate = 24000;

    private readonly AudioTrack _track;
    private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
    private readonly Thread _thread;
    private readonly object _sync = new();
    private int _generation;
    private volatile bool _disposed;

    public SpeechPlayer()
    {
        int min = AudioTrack.GetMinBufferSize(SampleRate, ChannelOut.Mono, Encoding.Pcm16bit);
        _track = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build()!)
            .SetAudioFormat(new AudioFormat.Builder()
                .SetEncoding(Encoding.Pcm16bit)!
                .SetSampleRate(SampleRate)!
                .SetChannelMask(ChannelOut.Mono)!
                .Build()!)
            .SetBufferSizeInBytes(Math.Max(min, SampleRate / 5))
            .SetTransferMode(AudioTrackMode.Stream)
            .Build()!;
        _track.Play();
        _thread = new Thread(WriteLoop) { IsBackground = true, Name = "Vox spraak" };
        _thread.Start();
    }

    /// <summary>The time the last chunk will have finished playing (to keep Vox' own voice out of its VAD).</summary>
    public DateTime BusyUntilUtc { get; private set; }

    public void Enqueue(byte[] pcm)
    {
        if (_disposed || pcm.Length == 0) return;
        lock (_sync)
        {
            var start = BusyUntilUtc > DateTime.UtcNow ? BusyUntilUtc : DateTime.UtcNow;
            BusyUntilUtc = start + TimeSpan.FromSeconds(pcm.Length / 2.0 / SampleRate);
        }
        _queue.Add(pcm);
    }

    /// <summary>Stops speaking now: drops what is queued and what the track still holds.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _generation++;
            while (_queue.TryTake(out _)) { }
            BusyUntilUtc = DateTime.UtcNow;
        }
        try { _track.Pause(); _track.Flush(); _track.Play(); } catch { }
    }

    private void WriteLoop()
    {
        foreach (var pcm in _queue.GetConsumingEnumerable())
        {
            if (_disposed) break;
            int gen;
            lock (_sync) gen = _generation;
            int offset = 0;
            while (offset < pcm.Length && !_disposed)
            {
                lock (_sync) if (gen != _generation) break;
                int n = _track.Write(pcm, offset, Math.Min(4800, pcm.Length - offset));
                if (n <= 0) break;
                offset += n;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _queue.CompleteAdding();
        try { _track.Stop(); } catch { }
        _track.Release();
    }
}
