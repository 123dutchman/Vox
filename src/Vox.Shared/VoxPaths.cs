namespace Vox.Shared;

/// <summary>Where Vox keeps its files: %APPDATA%\Vox on Windows, the app's own files folder on Android.</summary>
public static class VoxPaths
{
    public static string AppDataDir
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Vox");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
