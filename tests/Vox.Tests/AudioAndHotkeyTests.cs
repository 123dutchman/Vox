using NAudio.Wave;
using Vox.Audio;
using Vox.Core;

namespace Vox.Tests;

public class AudioTests
{
    [Fact]
    public void Chunker_emits_fixed_frames_and_keeps_remainder()
    {
        var chunker = new FrameChunker(640);
        var frames = new List<byte[]>();
        chunker.Push(new byte[1000], f => frames.Add(f.ToArray()));
        Assert.Single(frames);
        chunker.Push(new byte[280], f => frames.Add(f.ToArray()));
        Assert.Equal(2, frames.Count);
        Assert.All(frames, f => Assert.Equal(640, f.Length));
    }

    [Fact]
    public void Converter_downmixes_and_resamples_48k_stereo_float_to_16k_mono()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var conv = new CaptureConverter(format);
        // 1 second of a 440 Hz tone, in 10 ms blocks like WASAPI delivers.
        int total = 0;
        for (int block = 0; block < 100; block++)
        {
            var data = new byte[480 * 2 * 4];
            for (int i = 0; i < 480; i++)
            {
                float s = 0.5f * MathF.Sin(2 * MathF.PI * 440 * (block * 480 + i) / 48000f);
                BitConverter.TryWriteBytes(data.AsSpan((i * 2) * 4), s);
                BitConverter.TryWriteBytes(data.AsSpan((i * 2 + 1) * 4), s);
            }
            total += conv.Convert(data).Length;
        }
        int samples = total / 2;
        Assert.InRange(samples, 15800, 16000); // ~1 s at 16 kHz (resampler latency eats a few samples)
    }

    [Fact]
    public void Converter_passes_through_16k_pcm16_mono()
    {
        var conv = new CaptureConverter(new WaveFormat(16000, 16, 1));
        var input = new byte[640];
        BitConverter.TryWriteBytes(input.AsSpan(0), (short)1000);
        var output = conv.Convert(input);
        Assert.Equal(640, output.Length);
        Assert.InRange(BitConverter.ToInt16(output, 0), 998, 1002);
    }

    [Fact]
    public void Level_meter_detects_end_of_speech_after_hangover()
    {
        var meter = new LevelMeter(threshold: 0.02f, hangoverMs: 300);
        var loud = new byte[640];
        for (int i = 0; i < 320; i++) BitConverter.TryWriteBytes(loud.AsSpan(i * 2), (short)(i % 2 == 0 ? 8000 : -8000));
        var quiet = new byte[640];
        var t = DateTime.UtcNow;

        Assert.False(meter.Process(loud, t));
        Assert.True(meter.IsSpeaking);
        Assert.False(meter.Process(quiet, t.AddMilliseconds(200)));
        Assert.True(meter.Process(quiet, t.AddMilliseconds(400)));
        Assert.False(meter.IsSpeaking);
        Assert.Equal(t, meter.LastVoiceUtc);
    }
}

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Space", KeyModifiers.Ctrl, 0x20)]
    [InlineData("Ctrl+Alt+Space", KeyModifiers.Ctrl | KeyModifiers.Alt, 0x20)]
    [InlineData("ctrl + alt + escape", KeyModifiers.Ctrl | KeyModifiers.Alt, 0x1B)]
    [InlineData("Ctrl+Shift+F9", KeyModifiers.Ctrl | KeyModifiers.Shift, 0x78)]
    [InlineData("Win+V", KeyModifiers.Win, 'V')]
    [InlineData("Pause", KeyModifiers.None, 0x13)]
    public void Parses_chords(string text, KeyModifiers mods, int key)
    {
        Assert.True(HotkeyChord.TryParse(text, out var chord));
        Assert.Equal(mods, chord.Modifiers);
        Assert.Equal(key, chord.Key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Bogus")]
    public void Rejects_invalid(string text) => Assert.False(HotkeyChord.TryParse(text, out _));

    [Fact]
    public void Round_trips_to_string() =>
        Assert.Equal("Ctrl+Alt+Space", HotkeyChord.TryParse("alt+ctrl+space", out var c) ? c.ToString() : "");
}

public class SettingsTests
{
    [Theory]
    [InlineData(0, 255)]
    [InlineData(5, 242)]
    [InlineData(80, 51)]
    [InlineData(100, 51)] // never fully see-through: clicks would fall through the window
    [InlineData(-20, 255)]
    public void Chat_transparency_stays_in_range(int percent, int alpha) =>
        Assert.Equal(alpha, new VoxSettings { ProjectChatTransparency = percent }.ProjectChatAlpha);

    [Fact]
    public void Clone_is_deep_and_preserves_enums()
    {
        var s = new VoxSettings { ListeningMode = ListeningMode.PushToTalk, ResponseMode = ResponseMode.TextOnly };
        var c = s.Clone();
        c.Hotkeys.Listen = "F8";
        Assert.Equal(ListeningMode.PushToTalk, c.ListeningMode);
        Assert.Equal(ResponseMode.TextOnly, c.ResponseMode);
        Assert.Equal("Ctrl+Alt+Space", s.Hotkeys.Listen);
    }
}
