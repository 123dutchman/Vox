using NAudio.Dsp;
using NAudio.Wave;

namespace Vox.Audio;

/// <summary>Splits a byte stream into fixed-size frames (e.g. 20 ms of 16 kHz mono PCM = 640 bytes).</summary>
public sealed class FrameChunker(int frameBytes)
{
    private readonly byte[] _pending = new byte[frameBytes];
    private int _count;

    public int FrameBytes { get; } = frameBytes;

    public void Push(ReadOnlySpan<byte> data, Action<ReadOnlyMemory<byte>> onFrame)
    {
        while (!data.IsEmpty)
        {
            int take = Math.Min(FrameBytes - _count, data.Length);
            data[..take].CopyTo(_pending.AsSpan(_count));
            _count += take;
            data = data[take..];
            if (_count == FrameBytes)
            {
                onFrame(_pending.ToArray());
                _count = 0;
            }
        }
    }

    public void Reset() => _count = 0;
}

/// <summary>Converts arbitrary capture formats to mono float and resamples to 16 kHz 16-bit PCM.</summary>
public sealed class CaptureConverter
{
    private readonly WaveFormat _in;
    private readonly int _bytesPerSample;
    private readonly bool _isFloat;
    private readonly WdlResampler? _resampler;
    private float[] _mono = new float[4096];
    private float[] _out = new float[4096];

    public const int TargetRate = 16000;

    public CaptureConverter(WaveFormat input)
    {
        _in = input;
        _bytesPerSample = input.BitsPerSample / 8;
        _isFloat = input.Encoding == WaveFormatEncoding.IeeeFloat
                   || (input is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        if (input.Encoding == WaveFormatEncoding.Extensible && input is not WaveFormatExtensible)
            _isFloat = input.BitsPerSample == 32; // shared-mode mix formats are float32 in practice
        if (input.SampleRate != TargetRate)
        {
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(true);
            _resampler.SetRates(input.SampleRate, TargetRate);
        }
    }

    /// <summary>Converts a block of captured bytes; returns 16 kHz mono 16-bit PCM.</summary>
    public byte[] Convert(ReadOnlySpan<byte> data)
    {
        int frameBytes = _bytesPerSample * _in.Channels;
        int frames = data.Length / frameBytes;
        if (frames == 0) return [];
        if (_mono.Length < frames) _mono = new float[frames * 2];

        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            var frame = data.Slice(f * frameBytes, frameBytes);
            for (int ch = 0; ch < _in.Channels; ch++)
                sum += ReadSample(frame.Slice(ch * _bytesPerSample, _bytesPerSample));
            _mono[f] = sum / _in.Channels;
        }

        ReadOnlySpan<float> samples;
        if (_resampler is null)
        {
            samples = _mono.AsSpan(0, frames);
        }
        else
        {
            int maxOut = (int)((long)frames * TargetRate / _in.SampleRate) + 32;
            if (_out.Length < maxOut) _out = new float[maxOut * 2];
            _resampler.ResamplePrepare(frames, 1, out float[] inBuf, out int inOff);
            Array.Copy(_mono, 0, inBuf, inOff, frames);
            int produced = _resampler.ResampleOut(_out, 0, frames, maxOut, 1);
            samples = _out.AsSpan(0, produced);
        }

        var result = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            result[2 * i] = (byte)s;
            result[2 * i + 1] = (byte)(s >> 8);
        }
        return result;
    }

    private float ReadSample(ReadOnlySpan<byte> b)
    {
        if (_isFloat) return BitConverter.ToSingle(b);
        return _bytesPerSample switch
        {
            2 => BitConverter.ToInt16(b) / 32768f,
            3 => ((b[0] << 8) | (b[1] << 16) | (b[2] << 24)) / 2147483648f,
            4 => BitConverter.ToInt32(b) / 2147483648f,
            1 => (b[0] - 128) / 128f,
            _ => 0f,
        };
    }
}

/// <summary>Computes signal level and a simple local voice-activity estimate (for UI and latency measurement).</summary>
public sealed class LevelMeter
{
    private readonly float _threshold;
    private readonly TimeSpan _hangover;
    private DateTime _lastVoice = DateTime.MinValue;
    private bool _speaking;

    public LevelMeter(float threshold = 0.02f, int hangoverMs = 300)
    {
        _threshold = threshold;
        _hangover = TimeSpan.FromMilliseconds(hangoverMs);
    }

    /// <summary>RMS level of the last frame, 0..1.</summary>
    public float Level { get; private set; }
    public bool IsSpeaking => _speaking;
    /// <summary>Time of the last frame that contained voice (end of speech once <see cref="IsSpeaking"/> turns false).</summary>
    public DateTime LastVoiceUtc => _lastVoice;

    /// <summary>Feeds a 16-bit PCM frame. Returns true when speech just ended.</summary>
    public bool Process(ReadOnlySpan<byte> pcm16, DateTime nowUtc)
    {
        int n = pcm16.Length / 2;
        if (n == 0) return false;
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            float s = BitConverter.ToInt16(pcm16.Slice(i * 2, 2)) / 32768f;
            sum += s * s;
        }
        Level = (float)Math.Sqrt(sum / n);
        if (Level >= _threshold)
        {
            _lastVoice = nowUtc;
            _speaking = true;
            return false;
        }
        if (_speaking && nowUtc - _lastVoice > _hangover)
        {
            _speaking = false;
            return true;
        }
        return false;
    }
}
