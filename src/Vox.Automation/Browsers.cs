using Microsoft.Win32;

namespace Vox.Automation;

/// <summary>Finds installed browsers, so a web address can open in the browser the user asked for (not only the default one).</summary>
public static class Browsers
{
    /// <summary>Browser key → executable name and its usual install folders (relative to Program Files / LocalAppData).</summary>
    private static readonly (string Key, string Exe, string[] Folders)[] Known =
    [
        ("chrome", "chrome.exe", [@"Google\Chrome\Application"]),
        ("edge", "msedge.exe", [@"Microsoft\Edge\Application"]),
        ("firefox", "firefox.exe", ["Mozilla Firefox"]),
        ("brave", "brave.exe", [@"BraveSoftware\Brave-Browser\Application"]),
        ("opera", "opera.exe", [@"Programs\Opera", "Opera"]),
        ("vivaldi", "vivaldi.exe", [@"Vivaldi\Application"]),
    ];

    /// <summary>"Google Chrome", "chrome", "Microsoft Edge", "firefox" … → "chrome", "edge", …; null when not a browser name.</summary>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = WindowManager.Normalize(name).Replace("google ", "").Replace("microsoft ", "").Replace("mozilla ", "").Trim();
        return n switch
        {
            "chrome" or "chromium" => "chrome",
            "edge" or "msedge" => "edge",
            "firefox" => "firefox",
            "brave" => "brave",
            "opera" or "opera gx" => "opera",
            "vivaldi" => "vivaldi",
            _ => null,
        };
    }

    /// <summary>The browser a process belongs to ("chrome" for chrome.exe), or null.</summary>
    public static string? FromProcess(string processName) => processName.ToLowerInvariant() switch
    {
        "chrome" => "chrome",
        "msedge" => "edge",
        "firefox" => "firefox",
        "brave" => "brave",
        "opera" => "opera",
        "vivaldi" => "vivaldi",
        _ => null,
    };

    /// <summary>Full path of the browser's executable, or null when it is not installed.</summary>
    public static string? Find(string key)
    {
        var entry = Known.FirstOrDefault(k => k.Key == key);
        if (entry.Exe is null) return null;
        // App Paths is where installers register their exe (machine-wide and per user).
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + entry.Exe);
                if (k?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
            }
            catch { /* no access: try the folders */ }
        }
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        foreach (var root in roots.Where(r => r.Length > 0))
            foreach (var folder in entry.Folders)
            {
                var p = Path.Combine(root, folder, entry.Exe);
                if (File.Exists(p)) return p;
            }
        return null;
    }

    public static string DisplayName(string key) => key switch
    {
        "chrome" => "Google Chrome", "edge" => "Microsoft Edge", "firefox" => "Firefox", "brave" => "Brave",
        "opera" => "Opera", "vivaldi" => "Vivaldi", _ => key,
    };
}
