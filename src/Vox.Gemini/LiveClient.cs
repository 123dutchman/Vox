using System.Text.Json.Nodes;
using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace Vox.Gemini;

public sealed record LiveCloseInfo(WebSocketCloseStatus? Status, string? Description, Exception? Error)
{
    /// <summary>1008: the server closed the session because the client sent nothing for a while.</summary>
    public bool IsInactivityTimeout => Status == WebSocketCloseStatus.PolicyViolation;
    /// <summary>1007: malformed JSON or an unsupported setup parameter (often: wrong model id).</summary>
    public bool IsConfigError => Status == WebSocketCloseStatus.InvalidPayloadData;
    public override string ToString() =>
        Error is not null ? Error.Message : $"{(int?)Status} {Status}: {Description}";
}

/// <summary>
/// One Gemini Live session over a raw WebSocket.
/// Messages sent before the setup is complete are queued and flushed right after
/// <c>setupComplete</c>, so callers can start streaming audio while the connection is still being made.
/// </summary>
public sealed class LiveClient : ILiveConnection
{
    private readonly ClientWebSocket _ws = new();
    private readonly Channel<Outgoing> _outgoing = Channel.CreateUnbounded<Outgoing>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _setupDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiveLoop;
    private Task? _sendLoop;
    private int _closedRaised;

    private readonly record struct Outgoing(byte[] Utf8, bool IsAudio);

    /// <summary>Raised on a background thread for every server event, in order.</summary>
    public event Action<LiveEvent>? EventReceived;
    /// <summary>Raised once when the session ends for any reason.</summary>
    public event Action<LiveCloseInfo>? Closed;
    /// <summary>Raw protocol log lines (for diagnostics; audio payloads are not logged).</summary>
    public event Action<string>? Log;

    public bool IsReady => _setupDone.Task.IsCompletedSuccessfully && _ws.State == WebSocketState.Open;
    public bool IsOpen => _ws.State is WebSocketState.Open or WebSocketState.Connecting;

    /// <summary>Connects, sends the setup and waits for <c>setupComplete</c>.</summary>
    public async Task ConnectAsync(string apiKey, LiveSessionConfig config, TimeSpan timeout, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        linked.CancelAfter(timeout);
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        await _ws.ConnectAsync(LiveProtocol.BuildUri(apiKey), linked.Token).ConfigureAwait(false);
        var setup = LiveProtocol.BuildSetup(config);
        Log?.Invoke("→ setup " + RedactSetup(setup));
        await _ws.SendAsync(Encoding.UTF8.GetBytes(setup), WebSocketMessageType.Text, true, linked.Token).ConfigureAwait(false);

        _receiveLoop = Task.Run(ReceiveLoopAsync);
        using (linked.Token.Register(() => _setupDone.TrySetCanceled()))
        {
            await _setupDone.Task.ConfigureAwait(false);
        }
        _sendLoop = Task.Run(SendLoopAsync);
    }

    private static string RedactSetup(string setup) => setup.Length > 600 ? setup[..600] + "…" : setup;

    public void SendAudio(ReadOnlySpan<byte> pcm16k) =>
        _outgoing.Writer.TryWrite(new Outgoing(LiveProtocol.BuildAudioMessage(pcm16k), true));

    public void SendAudioStreamEnd() => Enqueue(LiveProtocol.BuildAudioStreamEnd());

    public void SendText(string text, bool useClientContent = false) =>
        Enqueue(useClientContent ? LiveProtocol.BuildClientContentText(text) : LiveProtocol.BuildRealtimeText(text));

    public void SendImage(ReadOnlySpan<byte> jpeg) =>
        _outgoing.Writer.TryWrite(new Outgoing(Encoding.UTF8.GetBytes(LiveProtocol.BuildImageMessage(jpeg)), false));

    public void SendRaw(string json) => Enqueue(json);

    public void SendToolResponse(string id, string name, JsonObject response, string? scheduling, byte[]? image) =>
        Enqueue(LiveProtocol.BuildToolResponse(id, name, response, scheduling, image));

    private void Enqueue(string json)
    {
        Log?.Invoke("→ " + (json.Length > 300 ? json[..300] + "…" : json));
        _outgoing.Writer.TryWrite(new Outgoing(Encoding.UTF8.GetBytes(json), false));
    }

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var msg in _outgoing.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                if (_ws.State != WebSocketState.Open) break;
                await _ws.SendAsync(msg.Utf8, WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            RaiseClosed(new LiveCloseInfo(_ws.CloseStatus, _ws.CloseStatusDescription, ex));
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                buffer.Clear();
                ValueWebSocketReceiveResult result;
                do
                {
                    var mem = buffer.GetMemory(16 * 1024);
                    result = await _ws.ReceiveAsync(mem, _cts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        RaiseClosed(new LiveCloseInfo(_ws.CloseStatus, _ws.CloseStatusDescription, null));
                        return;
                    }
                    buffer.Advance(result.Count);
                } while (!result.EndOfMessage);

                List<LiveEvent> events;
                try
                {
                    events = LiveProtocol.Parse(buffer.WrittenSpan);
                }
                catch (Exception ex)
                {
                    Log?.Invoke("✗ parse error: " + ex.Message);
                    continue;
                }

                foreach (var ev in events)
                {
                    if (ev is SetupCompleteEvent) _setupDone.TrySetResult();
                    if (ev is not AudioChunkEvent) Log?.Invoke("← " + ev);
                    try { EventReceived?.Invoke(ev); }
                    catch (Exception ex) { Log?.Invoke("✗ handler error: " + ex); }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _setupDone.TrySetException(ex);
            RaiseClosed(new LiveCloseInfo(_ws.CloseStatus, _ws.CloseStatusDescription, ex));
        }
    }

    private void RaiseClosed(LiveCloseInfo info)
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) != 0) return;
        _setupDone.TrySetException(new InvalidOperationException("Verbinding gesloten: " + info));
        _outgoing.Writer.TryComplete();
        Log?.Invoke("× closed " + info);
        Closed?.Invoke(info);
    }

    public async ValueTask DisposeAsync()
    {
        _outgoing.Writer.TryComplete();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", t.Token).ConfigureAwait(false);
            }
        }
        catch { /* best effort */ }
        _cts.Cancel();
        RaiseClosed(new LiveCloseInfo(WebSocketCloseStatus.NormalClosure, "client closed", null));
        try { if (_receiveLoop is not null) await _receiveLoop.ConfigureAwait(false); } catch { }
        try { if (_sendLoop is not null) await _sendLoop.ConfigureAwait(false); } catch { }
        _ws.Dispose();
        _cts.Dispose();
    }
}
