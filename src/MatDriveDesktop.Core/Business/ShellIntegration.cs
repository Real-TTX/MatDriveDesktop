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

    /// <summary>The key (below <c>HKCU\Software</c>) with what the DLL of Windows 11's new menu reads: <c>Root</c> and <c>Executable</c> (src/MatDriveShell).</summary>
    public const string ValuesKey = @"MatDrive\Shell";

    private static readonly object Gate = new();
    private static string? _root;

    /// <summary>Tests: the registration of the package started in the background by the last <see cref="Apply"/> (null: none).</summary>
    internal static Task? PendingRegistration { get; set; }

    /// <summary>
    /// The menu for the folder <paramref name="root"/> (null: taken away). Windows 11 with MatDrive's package registered (<see cref="ShellPackage"/>): the new menu
    /// only – the classic verbs would stand twice under "Weitere Optionen anzeigen". Otherwise the classic verbs, and when Windows trusts the certificate already,
    /// the package is registered in the background (then the classic verbs go).
    /// </summary>
    public static void Apply(string? root)
    {
        if (Registry() is not { } registry)
        {
            return;
        }

        lock (Gate)
        {
            _root = root;
        }

        try
        {
            if (root is null)
            {
                ShellMenu.Unregister(registry);
                Values()?.DeleteTree(ValuesKey);
                return;
            }

            if (Values() is { } values)
            {
                WriteValues(values, root);
            }

            var state = ShellPackage.State();
            if (state == ShellPackageState.Registered)
            {
                ShellMenu.Unregister(registry);
                return;
            }

            if (!ShellMenu.IsRegistered(registry, root, Executable))
            {
                ShellMenu.Register(registry, root, Executable);
                Log.Info($"Explorer context menu registered for {root}");
            }

            if (state == ShellPackageState.Ready)
            {
                RegisterPackageInBackground();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warning($"The Explorer context menu could not be {(root is null ? "removed" : "registered")}: {exception.Message}");
        }
    }

    /// <summary>The menu goes (sign-out, another mode). The package stays registered: without the values it shows nothing.</summary>
    public static void Unregister() => Apply(null);

    /// <summary>The uninstall: the menu, its values and the package go.</summary>
    public static void RemoveAll()
    {
        Apply(null);
        Task.Run(ShellPackage.RemoveAsync).GetAwaiter().GetResult();
    }

    /// <summary>
    /// "Einrichten …" in Einstellungen › Einbindung: Windows is asked to trust MatDrive's certificate (UAC) when it does not yet, then the package is registered
    /// and the menu applied again for the folder of the last <see cref="Apply"/>. True when MatDrive is in the new menu afterwards.
    /// </summary>
    public static async Task<bool> EnableNewMenuAsync()
    {
        var state = ShellPackage.State();
        if (state == ShellPackageState.NotAvailable)
        {
            return false;
        }

        if (state == ShellPackageState.NeedsTrust && !await ShellPackage.RequestTrustAsync().ConfigureAwait(false))
        {
            return false;
        }

        if (!await ShellPackage.EnsureRegisteredAsync().ConfigureAwait(false))
        {
            return false;
        }

        string? root;
        lock (Gate)
        {
            root = _root;
        }

        if (root is not null)
        {
            Apply(root);
        }

        return ShellPackage.State() == ShellPackageState.Registered;
    }

    private static void RegisterPackageInBackground()
    {
        lock (Gate)
        {
            if (PendingRegistration is { IsCompleted: false })
            {
                return;
            }

            PendingRegistration = Task.Run(async () =>
            {
                if (!await ShellPackage.EnsureRegisteredAsync().ConfigureAwait(false))
                {
                    return;
                }

                string? root;
                lock (Gate)
                {
                    root = _root;
                }

                if (root is not null)
                {
                    Apply(root);
                }
            });
        }
    }

    private static void WriteValues(IClassesRegistry registry, string root)
    {
        const string key = ValuesKey;
        var folder = root.TrimEnd('\\', '/');
        if (registry.GetValue(key, "Root") != folder)
        {
            registry.SetValue(key, "Root", folder);
        }

        if (registry.GetValue(key, "Executable") != Executable)
        {
            registry.SetValue(key, "Executable", Executable);
        }
    }

    // HKCU\Software\MatDrive\Shell (tests: the same dictionary as the verbs, the key does not meet theirs)
    private static IClassesRegistry? Values()
    {
        if (RegistryForTests is { } fake)
        {
            return fake;
        }

        return OperatingSystem.IsWindows() && !AppPaths.HasOverride ? new CurrentUserClasses(@"Software") : null;
    }

    private static IClassesRegistry? Registry()
    {
        if (RegistryForTests is { } fake)
        {
            return fake;
        }

        return OperatingSystem.IsWindows() && !AppPaths.HasOverride ? new CurrentUserClasses() : null;
    }
}
