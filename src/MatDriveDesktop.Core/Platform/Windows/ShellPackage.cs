using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;

namespace MatDriveDesktop.Core.Platform.Windows;

/// <summary>What MatDrive.exe carries for Windows 11's context menu (src/MatDriveShell, put in by CI): the DLL, the signed sparse package, the certificate and the version.</summary>
public sealed record ShellPayload(byte[] Library, byte[] Package, byte[] Certificate, string Version, string Publisher)
{
    private const string Prefix = "ShellPayload.";

    /// <summary>The payload of this program, or null for a build without it (a developer's build, a pull request: the classic menu only).</summary>
    public static ShellPayload? FromAssembly()
    {
        var assembly = typeof(ShellPayload).Assembly;
        byte[]? Read(string name)
        {
            using var stream = assembly.GetManifestResourceStream(Prefix + name);
            if (stream is null)
            {
                return null;
            }

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        if (Read("MatDriveShell.dll") is not { } library || Read("MatDriveShell.msix") is not { } package || Read("MatDrive.cer") is not { } certificate
            || Read("version.txt") is not { } version)
        {
            return null;
        }

        using var parsed = X509CertificateLoader.LoadCertificate(certificate);
        return new ShellPayload(library, package, certificate, System.Text.Encoding.UTF8.GetString(version).Trim(), parsed.Subject);
    }
}

/// <summary>Where MatDrive stands in Windows 11's new context menu.</summary>
public enum ShellPackageState
{
    /// <summary>Not here: Windows 10, a build without the payload, not installed (a development run), or another mode than "Im Explorer".</summary>
    NotAvailable,

    /// <summary>Windows does not trust MatDrive's certificate yet: once with administrator rights (<see cref="ShellPackage.RequestTrustAsync"/>).</summary>
    NeedsTrust,

    /// <summary>Trusted; the package is not registered (or an older version is): <see cref="ShellPackage.EnsureRegisteredAsync"/> does it.</summary>
    Ready,

    /// <summary>The package of this version is registered: MatDrive is in the new menu.</summary>
    Registered,
}

/// <summary>The system side of the package (tests: a fake – never the real certificate store or package manager).</summary>
public interface IShellPackageSystem
{
    /// <summary>Whether the computer trusts the certificate for packages (LocalMachine\TrustedPeople).</summary>
    bool IsTrusted(byte[] certificate);

    /// <summary>The version of MatDrive's package registered for this user ("0.1.42.0"), or null.</summary>
    string? RegisteredVersion(string publisher);

    /// <summary>Registers the package with its files in <paramref name="externalFolder"/> (an older version is replaced).</summary>
    Task RegisterAsync(string packageFile, string externalFolder);

    /// <summary>Removes MatDrive's package of this user (nothing when there is none).</summary>
    Task RemoveAsync(string publisher);

    /// <summary>Adds the certificate to LocalMachine\TrustedPeople (needs administrator rights).</summary>
    void Trust(byte[] certificate);
}

/// <summary>
/// MatDrive in Windows 11's NEW context menu (docs/DESIGN.md "Windows 11's context menu"): that menu takes only commands of a program with a package identity,
/// so MatDrive registers a sparse package (src/MatDriveShell: an IExplorerCommand in MatDriveShell.dll, the files stay in the program folder). The package is
/// signed with MatDrive's own certificate, which Windows has to trust once (<see cref="RequestTrustAsync"/>: an elevated MatDrive adds exactly the certificate it
/// carries to LocalMachine\TrustedPeople – nothing of the command line goes in). The DLL reads the folder and the program from HKCU\Software\MatDrive\Shell
/// (<see cref="ShellIntegration"/>). Without the package the classic verbs stay ("Weitere Optionen anzeigen").
/// </summary>
public static class ShellPackage
{
    /// <summary>The package's name (package/AppxManifest.xml).</summary>
    public const string PackageName = "MatDrive.Desktop";

    /// <summary>The argument of the elevated start that trusts the certificate.</summary>
    public const string TrustArgument = "--trust-certificate";

    /// <summary>The DLL in the program folder (the manifest's com:Class Path).</summary>
    public const string LibraryName = "MatDriveShell.dll";

    /// <summary>Tests: the system and the payload (null: the real ones).</summary>
    internal static IShellPackageSystem? SystemForTests { get; set; }

    internal static ShellPayload? PayloadForTests { get; set; }

    /// <summary>Tests: the program folder (the package's external location).</summary>
    internal static string? ProgramFolderForTests { get; set; }

    private static ShellPayload? _payload;
    private static bool _payloadRead;

    private static ShellPayload? Payload
    {
        get
        {
            if (PayloadForTests is { } fake)
            {
                return fake;
            }

            if (!_payloadRead)
            {
                _payloadRead = true;
                try
                {
                    _payload = ShellPayload.FromAssembly();
                }
                catch (Exception exception) when (exception is CryptographicException or IOException)
                {
                    Log.Warning($"The payload of the Explorer menu could not be read: {exception.Message}");
                }
            }

            return _payload;
        }
    }

    private static IShellPackageSystem? System()
    {
        if (SystemForTests is { } fake)
        {
            return fake;
        }

#if WINDOWS
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && !AppPaths.HasOverride)
        {
            return new WindowsShellPackageSystem();
        }
#endif
        return null;
    }

    private static string? ProgramFolder()
    {
        if (ProgramFolderForTests is { } folder)
        {
            return folder;
        }

        return OperatingSystem.IsWindows() && InstallService.IsInstalled ? InstallService.ProgramFolder : null;
    }

    /// <summary>Where MatDrive stands in the new menu (not the mode: <see cref="ShellIntegration"/> asks this only for "Im Explorer").</summary>
    public static ShellPackageState State()
    {
        if (System() is not { } system || Payload is not { } payload || ProgramFolder() is null)
        {
            return ShellPackageState.NotAvailable;
        }

        try
        {
            if (system.RegisteredVersion(payload.Publisher) == payload.Version)
            {
                return ShellPackageState.Registered;
            }

            return system.IsTrusted(payload.Certificate) ? ShellPackageState.Ready : ShellPackageState.NeedsTrust;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warning($"The state of the Explorer package could not be read: {exception.Message}");
            return ShellPackageState.NotAvailable;
        }
    }

    /// <summary>
    /// Puts the DLL into the program folder and registers the package of this version (when trusted and not registered yet). True when it is registered
    /// afterwards. A DLL Explorer still holds stays as it is (the next start writes it).
    /// </summary>
    public static async Task<bool> EnsureRegisteredAsync()
    {
        if (System() is not { } system || Payload is not { } payload || ProgramFolder() is not { } folder)
        {
            return false;
        }

        var state = State();
        if (state == ShellPackageState.Registered)
        {
            return true;
        }

        if (state != ShellPackageState.Ready)
        {
            return false;
        }

        try
        {
            WriteIfChanged(Path.Combine(folder, LibraryName), payload.Library);
            var packageFolder = Path.Combine(AppPaths.DataDirectory, "shell");
            Directory.CreateDirectory(packageFolder);
            var packageFile = Path.Combine(packageFolder, "MatDriveShell.msix");
            File.WriteAllBytes(packageFile, payload.Package);
            await system.RegisterAsync(packageFile, folder).ConfigureAwait(false);
            Log.Info($"Explorer package {payload.Version} registered");
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warning($"The Explorer package could not be registered: {exception.Message}");
            return false;
        }
    }

    /// <summary>Removes the package (the uninstall). The trust of the certificate stays: taking it away needs administrator rights again.</summary>
    public static async Task RemoveAsync()
    {
        if (System() is not { } system || Payload is not { } payload)
        {
            return;
        }

        try
        {
            await system.RemoveAsync(payload.Publisher).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warning($"The Explorer package could not be removed: {exception.Message}");
        }
    }

    /// <summary>
    /// Asks Windows (UAC) to start MatDrive elevated with <see cref="TrustArgument"/> and waits for it. True when the certificate is trusted afterwards;
    /// false when the person said no or it failed.
    /// </summary>
    public static async Task<bool> RequestTrustAsync()
    {
        if (System() is not { } system || Payload is not { } payload)
        {
            return false;
        }

        if (SystemForTests is null && OperatingSystem.IsWindows())
        {
            try
            {
                using var process = global::System.Diagnostics.Process.Start(new global::System.Diagnostics.ProcessStartInfo(Environment.ProcessPath ?? InstallService.InstalledExecutable, TrustArgument)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                });
                if (process is not null)
                {
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            catch (global::System.ComponentModel.Win32Exception exception)
            {
                // 1223: the person said no in the UAC dialog
                Log.Info(exception.NativeErrorCode == 1223 ? "Trusting the certificate was cancelled" : $"Trusting the certificate failed: {exception.Message}");
                return false;
            }
        }
        else
        {
            system.Trust(payload.Certificate);
        }

        return system.IsTrusted(payload.Certificate);
    }

    /// <summary>The elevated start (<see cref="TrustArgument"/>): adds the certificate this program carries – and nothing else – to LocalMachine\TrustedPeople.</summary>
    public static int TrustElevated()
    {
        if (System() is not { } system || Payload is not { } payload)
        {
            return 2;
        }

        try
        {
            system.Trust(payload.Certificate);
            return system.IsTrusted(payload.Certificate) ? 0 : 1;
        }
        catch (Exception exception) when (exception is CryptographicException or UnauthorizedAccessException)
        {
            Log.Warning($"The certificate could not be trusted: {exception.Message}");
            return 1;
        }
    }

    private static void WriteIfChanged(string path, byte[] bytes)
    {
        try
        {
            if (File.Exists(path) && SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
            {
                return;
            }

            var temporary = path + ".new";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(path))
            {
                throw;
            }

            Log.Info($"{LibraryName} is in use (Explorer): the next start writes the new one");
        }
    }
}

#if WINDOWS
/// <summary>The real certificate store and package manager.</summary>
[SupportedOSPlatform("windows10.0.19041.0")]
internal sealed class WindowsShellPackageSystem : IShellPackageSystem
{
    public bool IsTrusted(byte[] certificate)
    {
        using var parsed = X509CertificateLoader.LoadCertificate(certificate);
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, parsed.Thumbprint, validOnly: false).Count > 0;
    }

    public string? RegisteredVersion(string publisher)
    {
        var manager = new global::Windows.Management.Deployment.PackageManager();
        foreach (var package in manager.FindPackagesForUser(string.Empty, ShellPackage.PackageName, publisher))
        {
            var version = package.Id.Version;
            return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
        }

        return null;
    }

    public async Task RegisterAsync(string packageFile, string externalFolder)
    {
        var manager = new global::Windows.Management.Deployment.PackageManager();
        var options = new global::Windows.Management.Deployment.AddPackageOptions
        {
            ExternalLocationUri = new Uri(externalFolder.TrimEnd('\\') + "\\"),
            ForceUpdateFromAnyVersion = true,
            ForceTargetAppShutdown = true,
        };
        var result = await manager.AddPackageByUriAsync(new Uri(packageFile), options);
        if (result.ExtendedErrorCode is { } error)
        {
            throw new IOException($"{result.ErrorText} (0x{error.HResult:X8})", error);
        }
    }

    public async Task RemoveAsync(string publisher)
    {
        var manager = new global::Windows.Management.Deployment.PackageManager();
        foreach (var package in manager.FindPackagesForUser(string.Empty, ShellPackage.PackageName, publisher).ToList())
        {
            var result = await manager.RemovePackageAsync(package.Id.FullName);
            if (result.ExtendedErrorCode is { } error)
            {
                throw new IOException($"{result.ErrorText} (0x{error.HResult:X8})", error);
            }
        }
    }

    public void Trust(byte[] certificate)
    {
        using var parsed = X509CertificateLoader.LoadCertificate(certificate);
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        store.Add(parsed);
    }
}
#endif
