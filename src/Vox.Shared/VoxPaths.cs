namespace Vox.Shared;

/// <summary>Where Vox keeps its files: %APPDATA%\Vox on Windows, the app's own files folder on Android.</summary>
public static class VoxPaths
{
    /// <summary>
    /// Set for a test Vox (one Claude starts while working on Vox itself): its own settings, logs and memory, so it
    /// never touches those of the Vox the user is running.
    /// </summary>
    public const string DataDirVariable = "VOX_DATA_DIR";

    /// <summary>This Vox is a test copy with its own data folder.</summary>
    public static bool IsTestInstance => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DataDirVariable));

    public static string AppDataDir
    {
        get
        {
            var own = Environment.GetEnvironmentVariable(DataDirVariable);
            var dir = string.IsNullOrWhiteSpace(own)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vox")
                : Path.GetFullPath(own);
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
