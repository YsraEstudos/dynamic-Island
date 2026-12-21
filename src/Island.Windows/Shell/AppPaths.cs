namespace Island.Windows.Shell;

/// <summary>Canonical local data and log locations shared by the app and its adapters.</summary>
public static class AppPaths
{
    public const string AppName = "DynamicIsland";
    public const string LogsFolderName = "logs";

    /// <summary>%LocalAppData%\DynamicIsland</summary>
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);

    /// <summary>%LocalAppData%\DynamicIsland\logs</summary>
    public static string LogsDirectory => Path.Combine(DataDirectory, LogsFolderName);

    public static string DataFile(string fileName) => Path.Combine(DataDirectory, fileName);

    public static string LogFile(string fileName) => Path.Combine(LogsDirectory, fileName);
}
