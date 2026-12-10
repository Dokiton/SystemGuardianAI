namespace SystemGuardian.Core.Services;

public static class AppPaths
{
    public static string DataDirectory
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SystemGuardian");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
