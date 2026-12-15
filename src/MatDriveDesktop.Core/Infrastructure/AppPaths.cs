namespace MatDriveDesktop.Core.Infrastructure;

/// <summary>
/// Where MatDrive keeps its files. Program files and user data are separate: updates and uninstalling never touch the
/// user data unless the user decides so. The state of the sync lives in sync-<account>.db; the synced folder itself is elsewhere (%USERPROFILE%\MatDrive).
///   Windows: %LocalAppData%\MatDrive (database, settings, updates, logs, temporary files)
///   macOS:   ~/Library/Application Support/MatDrive
/// </summary>
public static class AppPaths
{
    /// <summary>Developers can point MatDrive to a separate folder (sample data, screenshots) with this variable.</summary>
    public const string DataDirectoryVariable = "MATDRIVE_DATA_DIR";

    private static string? _dataDirectoryOverride = NullIfEmpty(Environment.GetEnvironmentVariable(DataDirectoryVariable));

    public static string DataDirectory => _dataDirectoryOverride ?? Path.Combine(UserFolder(), AppInfo.ProductName);

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string UpdateDirectory => Path.Combine(DataDirectory, "updates");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>The caches of files opened in the app (<c>cache/&lt;account key&gt;</c>, Business.AppFiles).</summary>
    public static string CacheDirectory => Path.Combine(DataDirectory, "cache");

    /// <summary>Temporary files of the jobs (a split install.wim); emptied after every job.</summary>
    public static string TempDirectory => Path.Combine(DataDirectory, "temp");

    /// <summary>True when a developer or a test pointed MatDrive to its own folder: it is then its own instance.</summary>
    public static bool HasOverride => _dataDirectoryOverride is not null;

    /// <summary>Tests use a temporary folder.</summary>
    internal static void UseDirectoryForTests(string? directory) => _dataDirectoryOverride = directory;

    private static string UserFolder() => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
