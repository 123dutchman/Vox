using System.Diagnostics;
using System.Windows.Threading;
using Vox.Core;

namespace Vox.App;

/// <summary>
/// Logs when the UI thread stops responding for a while: then the overlay cannot be clicked (its buttons, the stop
/// button). A background thread asks the UI thread for a sign of life every second; nothing else is done.
/// </summary>
internal sealed class UiWatchdog : IDisposable
{
    private const int SlowMs = 700;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _stop = new();

    public UiWatchdog(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        new Thread(Run) { IsBackground = true, Name = "Vox UI watchdog" }.Start();
    }

    private void Run()
    {
        try { Watch(_stop.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { VoxLog.Write("UI-bewaking gestopt: " + ex.Message); } // never take Vox down
    }

    private void Watch(CancellationToken token)
    {
        while (!token.WaitHandle.WaitOne(1000))
        {
            var sw = Stopwatch.StartNew();
            using var answered = new ManualResetEventSlim();
            try { _dispatcher.BeginInvoke(DispatcherPriority.Input, () => answered.Set()); }
            catch { return; } // shutting down
            if (answered.Wait(SlowMs, token)) continue;
            // Wait for the answer to know how long the UI was blocked.
            while (!answered.Wait(1000, token) && !_dispatcher.HasShutdownStarted) { }
            if (!token.IsCancellationRequested)
                VoxLog.Write($"Overlay reageerde {sw.ElapsedMilliseconds} ms niet (UI-thread bezet)");
        }
    }

    public void Dispose() => _stop.Cancel();
}
