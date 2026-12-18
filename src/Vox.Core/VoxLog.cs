using System.Collections.Concurrent;

namespace Vox.Core;

/// <summary>Small asynchronous file logger: %APPDATA%\Vox\logs\vox-yyyyMMdd.log.</summary>
public static class VoxLog
{
    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 10_000);
    private static readonly Thread Writer;

    public static string LogDir { get; } = Path.Combine(VoxSettings.AppDataDir, "logs");

    static VoxLog()
    {
        Directory.CreateDirectory(LogDir);
        Writer = new Thread(WriteLoop) { IsBackground = true, Name = "Vox log writer" };
        Writer.Start();
    }

    public static void Write(string message)
    {
        Queue.TryAdd($"{DateTime.Now:HH:mm:ss.fff} {message}");
    }

    private static void WriteLoop()
    {
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                File.AppendAllText(Path.Combine(LogDir, $"vox-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
            }
            catch { /* logging must never crash the app */ }
        }
    }
}
