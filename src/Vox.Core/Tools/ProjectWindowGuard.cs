using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Vox.Automation;

namespace Vox.Core.Tools;

/// <summary>
/// Projectmodus, "alleen eigen testvensters": Claude operates only windows of the programs it is testing. A window
/// counts as one when its program runs from the project folder (e.g. bin\Debug\App.exe) or was started by the Claude
/// CLI (a child, grandchild… of it, e.g. via dotnet run). Everything else — the user's browser, mail, editor, the
/// desktop — is refused before a key or click reaches it. Vox's own windows stay allowed (the click-through overlay).
/// </summary>
public static class ProjectWindowGuard
{
    private static volatile Rules? _rules;

    private sealed record Rules(string Folder, Func<int> CliProcessId);

    /// <summary>Tools that reach outside the tested program by design; refused while the guard is on.</summary>
    internal static readonly HashSet<string> OutsideTools = ["open_url", "open_app", "computer_use_task", "computer_use_continue", "seek_video"];

    public static bool Active => _rules is not null;

    /// <summary>Turns the guard on for this folder; <paramref name="cliProcessId"/> gives the running CLI (0: none).</summary>
    public static void Enable(string folder, Func<int> cliProcessId) => _rules = new Rules(Path.GetFullPath(folder), cliProcessId);

    public static void Disable() => _rules = null;

    /// <summary>Why this tool may not run now (null: it may).</summary>
    public static string? RefuseTool(string name) => Active ? RefusalFor(name) : null;

    internal static string? RefusalFor(string name) =>
        OutsideTools.Contains(name)
            ? $"Niet uitgevoerd: in de projectmodus bedient Vox alleen de vensters van het programma dat je test ('{name}' kan daarbuiten komen). Start het programma met Bash vanuit de projectmap (bijv. dotnet run, op de achtergrond) en bedien het venster daarvan."
            : null;

    /// <summary>Why input may not go to the foreground window now (null: it may).</summary>
    public static string? ForegroundProblem() => WindowProblem(WindowManager.ForegroundHandle(), "het actieve venster");

    /// <summary>Why a click or stroke at this screen point may not happen (null: it may).</summary>
    public static string? PointProblem(Point p) => WindowProblem(WindowManager.WindowAt(p), $"het venster op {p.X},{p.Y}");

    /// <summary>A window of the program under test; also asked when Claude may use the whole computer.</summary>
    internal static bool IsOfProject(IntPtr window, string folder, int cliPid)
    {
        int pid = WindowManager.ProcessOf(window);
        return pid != 0 && !WindowManager.IsOwnWindow(window) && IsProjectProcess(pid, folder, cliPid);
    }

    private static string? WindowProblem(IntPtr window, string which)
    {
        var rules = _rules;
        if (rules is null || window == IntPtr.Zero || WindowManager.IsOwnWindow(window)) return null;
        int pid = WindowManager.ProcessOf(window);
        if (pid != 0 && IsProjectProcess(pid, rules.Folder, rules.CliProcessId())) return null;
        var w = WindowManager.Describe(window);
        var name = w is null ? "een ander programma" : $"'{(string.IsNullOrEmpty(w.Title) ? w.ProcessName : w.Title)}' ({w.ProcessName})";
        return $"Niet uitgevoerd: {which} is {name}, geen programma uit het project. In de projectmodus bedient Vox alleen vensters van programma's die uit de projectmap draaien of die je zelf met Bash startte. " +
            "Breng het venster van je testprogramma naar voren (focus_window) of start het eerst.";
    }

    /// <summary>The program runs from the project folder, or descends from the CLI process.</summary>
    internal static bool IsProjectProcess(int pid, string folder, int cliPid)
    {
        if (ExePath(pid) is { } exe && Claude.ClaudePermissions.IsInside(exe, folder)) return true;
        if (cliPid <= 0) return false;
        var parents = ParentMap();
        DateTime? cliStart = StartTime(cliPid);
        int current = pid;
        for (int depth = 0; depth < 32 && parents.TryGetValue(current, out var parent) && parent > 0; depth++)
        {
            if (parent == cliPid)
                // A reused process id would be younger than the program: then it is not the CLI.
                return cliStart is null || StartTime(pid) is not { } start || start >= cliStart;
            if (parent == current) break;
            current = parent;
        }
        return false;
    }

    private static string? ExePath(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            int size = buffer.Length;
            return QueryFullProcessImageName(h, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    private static DateTime? StartTime(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.StartTime; }
        catch { return null; }
    }

    /// <summary>Process id → parent process id, for all running processes.</summary>
    internal static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return map;
        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry)) return map;
            do map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
            while (Process32Next(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
        return map;
    }

    /// <summary>The processes that descend from <paramref name="root"/> (not the root itself), deepest last.</summary>
    internal static List<int> Descendants(int root)
    {
        var children = ParentMap().GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());
        var found = new List<int>();
        var queue = new Queue<int>([root]);
        while (queue.Count > 0 && found.Count < 512)
        {
            var p = queue.Dequeue();
            if (!children.TryGetValue(p, out var kids)) continue;
            foreach (var k in kids.Where(k => k != p && k != root && !found.Contains(k))) { found.Add(k); queue.Enqueue(k); }
        }
        return found;
    }

    private const uint SnapProcess = 0x2;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

