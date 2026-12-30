using System.Diagnostics;
using Vox.Automation;

namespace Vox.Core.ComputerUse;

/// <summary>How long a background task has worked: the time Vox stood still for the user's answer (<see cref="InputPause"/>) does not count.</summary>
internal sealed class TaskClock
{
    private readonly Stopwatch _watch = new();
    private TimeSpan _pausedBefore;

    public void Restart() { _pausedBefore = InputPause.Total; _watch.Restart(); }
    public void Start() => _watch.Start();
    public void Stop() => _watch.Stop();

    public TimeSpan Elapsed => _watch.Elapsed - (InputPause.Total - _pausedBefore);
    public long ElapsedMilliseconds => (long)Elapsed.TotalMilliseconds;

    /// <summary>At least a second, so a task that just ran out can still say how far it got.</summary>
    private TimeSpan Left(TimeSpan limit) => limit - Elapsed is var left && left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1);

    /// <summary>Waits for <paramref name="task"/>, at most until the work took <paramref name="limit"/> (then a TimeoutException).</summary>
    public async Task<T> WaitAsync<T>(Task<T> task, TimeSpan limit, CancellationToken ct)
    {
        while (true)
        {
            try { return await task.WaitAsync(Left(limit), ct).ConfigureAwait(false); }
            catch (TimeoutException) when (!task.IsCompleted && Elapsed < limit) { } // Vox stood still for a while
        }
    }

    /// <summary>Cancels <paramref name="source"/> when the work took <paramref name="limit"/>.</summary>
    public async Task CancelAfterAsync(CancellationTokenSource source, TimeSpan limit)
    {
        try
        {
            do await Task.Delay(Left(limit), source.Token).ConfigureAwait(false);
            while (Elapsed < limit);
            source.Cancel();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }
}
