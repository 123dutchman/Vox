using System.Text.Json.Nodes;

namespace Vox.Gemini;

/// <summary>
/// A live conversation as the session uses it: audio, text and screenshots in; text, speech and tool calls out.
/// Gemini Live implements it natively; ChatGPT (through Codex) implements it on top of turns.
/// </summary>
public interface ILiveConnection : IAsyncDisposable
{
    event Action<LiveEvent>? EventReceived;
    event Action<LiveCloseInfo>? Closed;
    event Action<string>? Log;

    bool IsReady { get; }
    bool IsOpen { get; }

    Task ConnectAsync(string apiKey, LiveSessionConfig config, TimeSpan timeout, CancellationToken ct = default);
    void SendAudio(ReadOnlySpan<byte> pcm16k);
    void SendAudioStreamEnd();
    void SendText(string text, bool useClientContent = false);
    void SendImage(ReadOnlySpan<byte> jpeg);
    void SendToolResponse(string id, string name, JsonObject response, string? scheduling, byte[]? image);
}
