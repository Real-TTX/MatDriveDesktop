using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform.Windows;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// When MatDrive is in the Explorer's context menu (<see cref="ShellMenu"/>): only on Windows, only "Im Explorer" (<see cref="IntegrationMode.Integrated"/>) and only
/// while the engine syncs a folder – registered by <see cref="SyncService.Start"/> for the folder it syncs (again after another folder), taken away when MatDrive starts
/// in another mode, at the sign-out and by the uninstall. A development run with its own data folder (<c>MATDRIVE_DATA_DIR</c>) never touches the registry;
/// tests use <see cref="RegistryForTests"/>.
/// </summary>
public static class ShellIntegration
{
    /// <summary>Tests: the registry as a dictionary (null: the real one, or none for a run with its own data folder).</summary>
    internal static IClassesRegistry? RegistryForTests { get; set; }

    /// <summary>Tests: the program the menu starts.</summary>
    internal static string? ExecutableForTests { get; set; }

    /// <summary>Whether the menu belongs into the Explorer: Windows, "Im Explorer", the engine syncs a folder.</summary>
    public static bool ShouldRegister(bool isWindows, IntegrationMode mode, bool engineRuns) => isWindows && mode == IntegrationMode.Integrated && engineRuns;

    /// <summary>The program the menu starts: the installed MatDrive.exe, else this one (a development build).</summary>
    public static string Executable => ExecutableForTests
                                       ?? (OperatingSystem.IsWindows() && File.Exists(InstallService.InstalledExecutable) ? InstallService.InstalledExecutable : Environment.ProcessPath ?? "MatDrive.exe");

    /// <summary>The menu for the folder <paramref name="root"/> (null: taken away).</summary>
    public static void Apply(string? root)
    {
        if (Registry() is not { } registry)
        {
            return;
        }

        try
        {
            if (root is null)
            {
                ShellMenu.Unregister(registry);
                return;
            }

            if (!ShellMenu.IsRegistered(registry, root, Executable))
            {
                ShellMenu.Register(registry, root, Executable);
                Log.Info($"Explorer context menu registered for {root}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warning($"The Explorer context menu could not be {(root is null ? "removed" : "registered")}: {exception.Message}");
        }
    }

    /// <summary>The menu goes (sign-out, another mode, the uninstall).</summary>
    public static void Unregister() => Apply(null);

    private static IClassesRegistry? Registry()
    {
        if (RegistryForTests is { } fake)
        {
            return fake;
        }

        return OperatingSystem.IsWindows() && !AppPaths.HasOverride ? new CurrentUserClasses() : null;
    }
}
