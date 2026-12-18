using Windows.Media.SpeechSynthesis;

namespace Vox.Audio;

/// <summary>Text to speech with the voices installed in Windows (for answers from models that only return text).</summary>
public sealed class WindowsSpeech : IDisposable
{
    private readonly SpeechSynthesizer _synth = new();

    public string? VoiceName { get; }

    /// <param name="language">Language prefix, e.g. "nl": only a voice of this language is used.</param>
    public WindowsSpeech(string language)
    {
        var voice = FindVoice(language);
        if (voice is null) return;
        _synth.Voice = voice;
        VoiceName = voice.DisplayName;
    }

    public bool Available => VoiceName is not null;

    public static VoiceInformation? FindVoice(string language)
    {
        try
        {
            return SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith(language, StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    /// <summary>Speech as 16-bit mono PCM at 24 kHz (the player's format).</summary>
    public async Task<byte[]> SynthesizeAsync(string text, CancellationToken ct = default)
    {
        if (!Available || string.IsNullOrWhiteSpace(text)) return [];
        using var stream = await _synth.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
        using var input = stream.AsStreamForRead();
        using var ms = new MemoryStream();
        await input.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ToPcm24k(ms.ToArray());
    }

    /// <summary>WAV (any rate, 16-bit, mono or stereo) to 24 kHz mono 16-bit PCM.</summary>
    public static byte[] ToPcm24k(byte[] wav)
    {
        int channels = 1, rate = 16000, bits = 16, dataOff = -1, dataLen = 0;
        for (int p = 12; p + 8 <= wav.Length;)
        {
            var id = System.Text.Encoding.ASCII.GetString(wav, p, 4);
            int size = BitConverter.ToInt32(wav, p + 4);
            if (id == "fmt ")
            {
                channels = BitConverter.ToInt16(wav, p + 10);
                rate = BitConverter.ToInt32(wav, p + 12);
                bits = BitConverter.ToInt16(wav, p + 22);
            }
            else if (id == "data") { dataOff = p + 8; dataLen = Math.Min(size, wav.Length - dataOff); break; }
            p += 8 + size + (size & 1);
        }
        if (dataOff < 0 || bits != 16 || channels < 1) return [];
        int frames = dataLen / (2 * channels);
        var mono = new short[frames];
        for (int i = 0; i < frames; i++)
        {
            int sum = 0;
            for (int c = 0; c < channels; c++) sum += BitConverter.ToInt16(wav, dataOff + (i * channels + c) * 2);
            mono[i] = (short)(sum / channels);
        }
        if (rate == 24000) { var same = new byte[frames * 2]; Buffer.BlockCopy(mono, 0, same, 0, same.Length); return same; }
        int outFrames = (int)((long)frames * 24000 / rate);
        var output = new byte[outFrames * 2];
        for (int i = 0; i < outFrames; i++)
        {
            double src = (double)i * rate / 24000;
            int a = (int)src;
            int b = Math.Min(a + 1, frames - 1);
            double t = src - a;
            short v = (short)(mono[Math.Min(a, frames - 1)] * (1 - t) + mono[b] * t);
            output[i * 2] = (byte)v;
            output[i * 2 + 1] = (byte)(v >> 8);
        }
        return output;
    }

    public void Dispose() => _synth.Dispose();
}
