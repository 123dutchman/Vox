using Microsoft.Win32;

namespace Vox.App;

/// <summary>Starting Vox when the user signs in to Windows: a value under HKCU\...\Run, so no administrator rights.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Vox";

    private static string Command => "\"" + Environment.ProcessPath + "\"";

    /// <summary>Windows starts this Vox (not a copy in another folder).</summary>
    public static bool IsOn
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return string.Equals(key?.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    /// <summary>Switches it on or off; returns what went wrong, or null. A test Vox never touches it.</summary>
    public static string? Set(bool on)
    {
        if (VoxPaths.IsTestInstance || on == IsOn) return null;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue(ValueName, Command);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
            VoxLog.Write("Starten met Windows: " + (on ? "aan" : "uit"));
            return null;
        }
        catch (Exception ex)
        {
            VoxLog.Write("Starten met Windows instellen mislukt: " + ex.Message);
            return "Starten met Windows kon niet worden ingesteld: " + ex.Message;
        }
    }
}
