using System.Runtime.Versioning;
using System.Text;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Platform.Windows.CloudFiles;

/// <summary>What a sync root is registered with.</summary>
public sealed record SyncRootSpec(string Path, string Id, string DisplayName, string IconResource, string Version, string? RecycleBinUrl);

/// <summary>How the registration went: <see cref="Method"/> = "WinRT" (StorageProviderSyncRootManager, with Explorer's integration) or "CfRegisterSyncRoot".</summary>
public sealed record SyncRootRegistration(string Method, string? WinRtError);

/// <summary>
/// The registration of a folder as a cloud sync root and its end. First <c>StorageProviderSyncRootManager.Register</c> (the shell's registration: navigation pane,
/// recycle-bin link, the "MatDrive" name and icon, pin commands); when that refuses (e.g. an unpackaged app on a Windows that wants a package identity) the Win32
/// <c>CfRegisterSyncRoot</c>, which the filter needs and which works for every process (but without the shell's extras). Hydration Full, population AlwaysFull (the
/// engine makes the placeholders), in-sync tracking of files (a change of a file clears its in-sync state; folders are not tracked), no hard links.
/// </summary>
[SupportedOSPlatform("windows10.0.17763")]
public static unsafe class CloudSyncRoot
{
    /// <summary>MatDrive's provider id (CF_SYNC_REGISTRATION.ProviderId).</summary>
    public static readonly Guid ProviderId = new("6b1f3c4e-8e24-4aa1-9d6f-4d61747244a1");

    /// <summary>Tests: skip the WinRT registration and go straight to CfRegisterSyncRoot.</summary>
    internal static bool SkipWinRtForTests { get; set; }

    /// <summary>The id of this user's sync root of an account (<c>MatDrive!&lt;SID&gt;!&lt;account&gt;</c>).</summary>
    public static string IdFor(string accountKey) =>
        CloudFilesRules.SyncRootId(System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "S-1-0-0", accountKey);

    /// <summary>Registers (or updates) the folder; throws an <see cref="IOException"/> when Windows refuses both ways.</summary>
    public static SyncRootRegistration Register(SyncRootSpec spec)
    {
        Directory.CreateDirectory(spec.Path);
        string? winRtError = null;
        if (!SkipWinRtForTests)
        {
            try
            {
                RegisterWinRt(spec);
                Log.Info($"Sync root registered with StorageProviderSyncRootManager: {spec.Path} ({spec.Id})");
                return new SyncRootRegistration("WinRT", null);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                winRtError = $"{exception.GetType().Name} 0x{exception.HResult:X8}: {exception.Message}";
                Log.Warning($"StorageProviderSyncRootManager.Register refused ({winRtError}); falling back to CfRegisterSyncRoot");
            }
        }

        RegisterCf(spec);
        Log.Info($"Sync root registered with CfRegisterSyncRoot: {spec.Path}");
        return new SyncRootRegistration("CfRegisterSyncRoot", winRtError);
    }

    /// <summary>Ends the registration of the folder (both ways; what is not registered is fine).</summary>
    public static void Unregister(string path, string id)
    {
        if (!SkipWinRtForTests)
        {
            try
            {
                UnregisterWinRt(id);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Log.Info($"StorageProviderSyncRootManager.Unregister({id}): {exception.Message}");
            }
        }

        var result = CldApi.CfUnregisterSyncRoot(path);
        if (result < 0)
        {
            Log.Info($"CfUnregisterSyncRoot({path}): 0x{result:X8}");
        }
    }

    /// <summary>
    /// This user's MatDrive sync roots that the shell knows (for the uninstall), read from the shell's registry
    /// (<c>HKLM\…\Explorer\SyncRootManager\MatDrive!&lt;SID&gt;!…\UserSyncRoots\&lt;SID&gt;</c> = the folder): <c>GetCurrentSyncRoots</c> lists only the roots of the
    /// calling package, i.e. none for the unpackaged MatDrive.
    /// </summary>
    public static IReadOnlyList<(string Id, string Path)> RegisteredRoots()
    {
        var result = new List<(string, string)>();
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
        try
        {
            using var manager = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SyncRootManagerKey);
            foreach (var id in manager?.GetSubKeyNames().Where(n => n.StartsWith($"MatDrive!{sid}!", StringComparison.OrdinalIgnoreCase)) ?? [])
            {
                using var roots = manager!.OpenSubKey(id + @"\UserSyncRoots");
                result.Add((id, roots?.GetValue(sid) as string ?? ""));
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Info($"The shell's sync roots cannot be read: {exception.Message}");
        }

        return result;
    }

    /// <summary>
    /// The folders other cloud providers (OneDrive, Dropbox, Google Drive …) registered as sync roots for this user – the setup refuses a MatDrive folder inside or
    /// around one of them. Provider name (the part before the first '!') and folder.
    /// </summary>
    public static IReadOnlyList<(string Provider, string Path)> ForeignRoots()
    {
        var result = new List<(string, string)>();
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
        try
        {
            using var manager = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(SyncRootManagerKey);
            foreach (var id in manager?.GetSubKeyNames().Where(n => n.Contains($"!{sid}!", StringComparison.OrdinalIgnoreCase)
                                                                     && !n.StartsWith("MatDrive!", StringComparison.OrdinalIgnoreCase)) ?? [])
            {
                using var roots = manager!.OpenSubKey(id + @"\UserSyncRoots");
                if (roots?.GetValue(sid) is string { Length: > 0 } path)
                {
                    result.Add((id[..id.IndexOf('!', StringComparison.Ordinal)], path));
                }
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Info($"The shell's sync roots cannot be read: {exception.Message}");
        }

        return result;
    }

    private const string SyncRootManagerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    /// <summary>The self test of the published (trimmed) program: the projection of StorageProviderSyncRootInfo is there and usable.</summary>
    internal static bool ProjectionWorks()
    {
#if WINDOWS
        var info = new global::Windows.Storage.Provider.StorageProviderSyncRootInfo
        {
            Id = "MatDrive!self-test",
            HydrationPolicy = global::Windows.Storage.Provider.StorageProviderHydrationPolicy.Full,
            PopulationPolicy = global::Windows.Storage.Provider.StorageProviderPopulationPolicy.AlwaysFull,
        };
        return info.Id == "MatDrive!self-test" && info.HydrationPolicy == global::Windows.Storage.Provider.StorageProviderHydrationPolicy.Full;
#else
        return false;
#endif
    }

    private static void RegisterWinRt(SyncRootSpec spec)
    {
#if WINDOWS
        var folder = global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(spec.Path).AsTask().GetAwaiter().GetResult();
        var info = new global::Windows.Storage.Provider.StorageProviderSyncRootInfo
        {
            Id = spec.Id,
            Path = folder,
            DisplayNameResource = spec.DisplayName,
            IconResource = spec.IconResource,
            HydrationPolicy = global::Windows.Storage.Provider.StorageProviderHydrationPolicy.Full,
            HydrationPolicyModifier = global::Windows.Storage.Provider.StorageProviderHydrationPolicyModifier.None,
            PopulationPolicy = global::Windows.Storage.Provider.StorageProviderPopulationPolicy.AlwaysFull,
            InSyncPolicy = global::Windows.Storage.Provider.StorageProviderInSyncPolicy.FileCreationTime
                           | global::Windows.Storage.Provider.StorageProviderInSyncPolicy.FileLastWriteTime
                           | global::Windows.Storage.Provider.StorageProviderInSyncPolicy.FileReadOnlyAttribute
                           | global::Windows.Storage.Provider.StorageProviderInSyncPolicy.FileHiddenAttribute
                           | global::Windows.Storage.Provider.StorageProviderInSyncPolicy.FileSystemAttribute,
            HardlinkPolicy = global::Windows.Storage.Provider.StorageProviderHardlinkPolicy.None,
            ShowSiblingsAsGroup = false,
            Version = spec.Version,
            ProtectionMode = global::Windows.Storage.Provider.StorageProviderProtectionMode.Unknown,
            Context = global::Windows.Security.Cryptography.CryptographicBuffer.ConvertStringToBinary(spec.Id,
                global::Windows.Security.Cryptography.BinaryStringEncoding.Utf8),
        };
        if (spec.RecycleBinUrl is { } recycleBin)
        {
            info.RecycleBinUri = new Uri(recycleBin);
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
        {
            info.AllowPinning = true;
        }

        global::Windows.Storage.Provider.StorageProviderSyncRootManager.Register(info);
#else
        throw new PlatformNotSupportedException("The Windows SDK projection is not part of this build.");
#endif
    }

    private static void UnregisterWinRt(string id)
    {
#if WINDOWS
        global::Windows.Storage.Provider.StorageProviderSyncRootManager.Unregister(id);
#endif
    }

    private static void RegisterCf(SyncRootSpec spec)
    {
        var identity = Encoding.UTF8.GetBytes(spec.Id);
        fixed (char* name = spec.DisplayName)
        fixed (char* version = spec.Version)
        fixed (byte* identityBytes = identity)
        {
            var registration = new CldApi.SyncRegistration
            {
                StructSize = (uint)sizeof(CldApi.SyncRegistration),
                ProviderName = name,
                ProviderVersion = version,
                SyncRootIdentity = identityBytes,
                SyncRootIdentityLength = (uint)identity.Length,
                ProviderId = ProviderId,
            };
            var policies = new CldApi.SyncPolicies
            {
                StructSize = (uint)sizeof(CldApi.SyncPolicies),
                HydrationPrimary = CldApi.HydrationPolicyFull,
                HydrationModifier = CldApi.HydrationModifierNone,
                PopulationPrimary = CldApi.PopulationPolicyAlwaysFull,
                InSync = CldApi.InSyncPolicyTrackFileAll,
                HardLink = CldApi.HardlinkPolicyNone,
                PlaceholderManagement = CldApi.PlaceholderManagementDefault,
            };
            CldApi.Check(CldApi.CfRegisterSyncRoot(spec.Path, &registration, &policies,
                CldApi.RegisterFlagUpdate | CldApi.RegisterFlagDisableOnDemandPopulationOnRoot | CldApi.RegisterFlagMarkInSyncOnRoot), "CfRegisterSyncRoot");
        }
    }
}
