namespace Vox.Shared;

/// <summary>What the confirmation popup shows.</summary>
/// <param name="Voice">The user can also answer by voice ("ja"/"nee"): Gemini Live hears and transcribes them.</param>
/// <param name="Keys">Enter and Esc answer too, wherever the user is typing.</param>
public sealed record ConfirmPrompt(string Title, string What, bool Voice, DateTime ExpiresUtc, bool Keys = true, string Yes = "Bevestigen", string No = "Annuleren");

/// <summary>
/// One confirmation question at a time between the tools and the popup: the tools wait for <see cref="AskAsync"/>,
/// the popup (Enter/Esc/buttons) or the user's voice answers with <see cref="Answer"/>.
/// </summary>
public sealed class ConfirmBroker
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _sync = new();
    private TaskCompletionSource<bool>? _pending;
    private string _heard = "";
    private DateTime _openedUtc;

    /// <summary>Speech this soon after the popup opened is the end of what the user said before (e.g. "…ja, verstuur maar"), not an answer.</summary>
    internal static readonly TimeSpan IgnoreSpeechAfterOpen = TimeSpan.FromMilliseconds(500);

    /// <summary>The popup should show this question, or close (null).</summary>
    public event Action<ConfirmPrompt?>? Changed;

    public bool IsPending { get { lock (_sync) return _pending is not null; } }

    public async Task<bool> AskAsync(ImportantAction action, bool voice, TimeSpan timeout, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            lock (_sync) { _pending = tcs; _heard = ""; _openedUtc = DateTime.UtcNow; }
            Changed?.Invoke(new ConfirmPrompt(action.Title, action.What, voice, DateTime.UtcNow + timeout, action.KeysAnswer, action.YesText, action.NoText));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            using (limit.Token.Register(() => tcs.TrySetResult(false)))
                return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync) if (_pending == tcs) _pending = null;
            Changed?.Invoke(null);
            _one.Release();
        }
    }

    /// <summary>The user answered (Enter/Esc, a button, or by voice). False when no question was open.</summary>
    public bool Answer(bool yes)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_sync) tcs = _pending;
        return tcs is not null && tcs.TrySetResult(yes);
    }

    /// <summary>
    /// A piece of transcribed speech while the popup is open: once it reads as "ja" or "nee", that is the answer.
    /// Speech comes in pieces (" Ja", ", doe", " maar."), so the pieces since the popup opened are read together.
    /// </summary>
    public bool? Heard(string text)
    {
        string all;
        lock (_sync)
        {
            if (_pending is null || DateTime.UtcNow - _openedUtc < IgnoreSpeechAfterOpen) return null;
            _heard += text;
            all = _heard;
        }
        var answer = ConfirmRules.ParseSpoken(all);
        if (answer is { } yes && Answer(yes)) return yes;
        return null;
    }
}
