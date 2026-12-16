using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform.Windows.CloudFiles;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// The Windows files on demand of the app (docs/DESIGN.md): which local side the sync gets (<see cref="CreateReplica"/>: "Dateien bei Bedarf" = placeholders,
/// "Alle Dateien herunterladen" = the cloud folder with the root pinned, or the plain full sync when the platform cannot – old Windows, FAT/exFAT, a network drive –
/// or refuses the registration), the registration of the sync root (<see cref="CloudSyncRoot"/>) and its end at sign-out (<see cref="Release"/>) and uninstall
/// (<see cref="ReleaseAll"/>): what is only online goes, the rest becomes plain files, the folder stays.
/// </summary>
public static class FilesOnDemand
{
    /// <summary>Tests: no registration ever (the full sync), unless a test asks for it.</summary>
    internal static bool DisabledForTests { get; set; }

    /// <summary>What the last start chose (Einstellungen › Einbindung shows it with its note).</summary>
    public static LocalModeDecision Current { get; private set; } = new(LocalMode.FullSync, null);

    /// <summary>How the sync root was registered ("WinRT" / "CfRegisterSyncRoot"), null without one.</summary>
    public static string? RegistrationMethod { get; private set; }

    /// <summary>Whether this system offers the choice at all (Windows).</summary>
    public static bool IsOffered => OperatingSystem.IsWindows();

    /// <summary>What the computer offers for the folder: Windows version, file system of its volume, network drive.</summary>
    public static OnDemandPlatform Probe(string folder)
    {
        string? fileSystem = null;
        var network = folder.StartsWith(@"\\", StringComparison.Ordinal);
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root && !network)
            {
                var drive = new DriveInfo(root);
                network = drive.DriveType == DriveType.Network;
                fileSystem = drive.IsReady ? drive.DriveFormat : null;
            }
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Info($"The volume of {folder} cannot be asked: {exception.Message}");
        }

        return new OnDemandPlatform(OperatingSystem.IsWindows(), Environment.OSVersion.Version, fileSystem, network);
    }

    /// <summary>
    /// "Normaler Ordner" was chosen while the folder is still a cloud folder with files only online: the sync root stays (every file pinned and downloaded) until
    /// nothing is only online, then <see cref="SyncService"/> starts again and the folder is released (<see cref="Business.IntegrationService"/>).
    /// </summary>
    public static bool ReleasePending { get; private set; }

    /// <summary>The words while the files that were only online come down before the folder becomes a plain folder.</summary>
    public static string ReleasePendingNote => T(
        "Wird ein normaler Ordner: MatDrive lädt zuerst alle Dateien herunter, die bisher nur online waren. Danach verschwindet der Cloud-Ordner aus dem Explorer.",
        "Becoming a plain folder: MatDrive first downloads every file that was online only. Then the cloud folder disappears from Explorer.");

    /// <summary>The local side and whether the state database must start from scratch (a release removed files that were only online: they are not "deleted here").</summary>
    internal sealed record ReplicaChoice(ILocalReplica Replica, bool ResetState);

    /// <summary>
    /// The local side for the account's folder: a <see cref="PlaceholderReplica"/> on a registered sync root when the setting, the integration ("Im Explorer") and the
    /// platform allow it, else a <see cref="FullSyncReplica"/> (with the reason in <see cref="Current"/>). A cloud folder left from before (another folder, the full
    /// sync, "Normaler Ordner") is released – with "Normaler Ordner" only after every file that was only online is here (<see cref="ReleasePending"/>).
    /// </summary>
    internal static ReplicaChoice CreateReplica(AccountSettings account, AppSettings settings, DriveClient client, IRecycleBin recycleBin)
    {
        var folder = AccountService.FolderOf(account);
        var plain = settings.Integration == IntegrationMode.PlainFolder;
        var decision = OperatingSystem.IsWindows() && !DisabledForTests && !plain
            ? CloudFilesRules.Decide(Probe(folder), settings.FilesOnDemand)
            : new LocalModeDecision(LocalMode.FullSync, null);
        RegistrationMethod = null;
        ReleasePending = false;
        var reset = false;

        if (plain && account.SyncRootPath.Length > 0 && SamePath(account.SyncRootPath, folder) && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
            && PlaceholderReplica.CountOnlineOnly(folder).Files > 0)
        {
            // to a plain folder: first every file here (the root pinned), released when nothing is only online any more
            decision = new LocalModeDecision(LocalMode.AllLocal, ReleasePendingNote);
            ReleasePending = true;
        }

        if (account.SyncRootPath.Length > 0 && (!decision.IsCloudSyncRoot || !SamePath(account.SyncRootPath, folder)))
        {
            reset |= Release(account) > 0;
        }

        if (decision.IsCloudSyncRoot && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            try
            {
                var registration = CloudSyncRoot.Register(new SyncRootSpec(folder, CloudSyncRoot.IdFor(account.Key), "MatDrive", IconResource(), AppInfo.Version,
                    account.ServerUrl.Length > 0 ? CloudFilesRules.RecycleBinUrl(account) : null));
                SettingsService.UpdateAccount(a => a with { SyncRootPath = folder });
                var replica = new PlaceholderReplica(folder, recycleBin, id => new RemoteContent(client, id),
                    new PlaceholderOptions { AlwaysLocal = decision.Mode == LocalMode.AllLocal });
                Current = decision;
                RegistrationMethod = registration.Method;
                return new ReplicaChoice(replica, reset);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
                                                  or ArgumentException or DllNotFoundException or EntryPointNotFoundException)
            {
                Log.Warning($"Files on demand are not possible in {folder}: {exception.Message}");
                decision = CloudFilesRules.Refused(exception.Message);
                ReleasePending = false;
                reset |= Release(SettingsService.Get().Account) > 0;
            }
        }

        Current = decision;
        return new ReplicaChoice(new FullSyncReplica(folder, recycleBin), reset);
    }

    /// <summary>
    /// The account's folder stops being a cloud folder (sign-out, another folder, the full sync, another integration): files only online go (they are on the server),
    /// the rest stays as plain files; the sync root is unregistered. The engine must be stopped before. Answers how many files that were only online went.
    /// </summary>
    public static int Release(AccountSettings account)
    {
        if (account.SyncRootPath.Length == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return 0;
        }

        var removed = ReleaseFolder(account.SyncRootPath, CloudSyncRoot.IdFor(account.Key), Log.Info);
        if (SettingsService.Get().Account.Key == account.Key)
        {
            SettingsService.UpdateAccount(a => a with { SyncRootPath = "" });
        }

        return removed;
    }

    /// <summary>What a switch away from the cloud folder would download first (Windows, the account's sync root): files only online and their bytes.</summary>
    public static (int Files, long Bytes) OnlineOnly(AccountSettings account) =>
        account.SyncRootPath.Length > 0 && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && !DisabledForTests
            ? PlaceholderReplica.CountOnlineOnly(account.SyncRootPath)
            : (0, 0);

    /// <summary>The uninstall: every MatDrive sync root of this user (the account's and what the shell lists) released.</summary>
    public static void ReleaseAll(Action<string> log)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || DisabledForTests)
        {
            return;
        }

        try
        {
            var account = SettingsService.Get().Account;
            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (account.SyncRootPath.Length > 0)
            {
                ReleaseFolder(account.SyncRootPath, CloudSyncRoot.IdFor(account.Key), log);
                done.Add(account.SyncRootPath);
            }

            foreach (var (id, path) in CloudSyncRoot.RegisteredRoots())
            {
                if (path.Length > 0 && done.Add(path))
                {
                    ReleaseFolder(path, id, log);
                }
                else if (path.Length == 0)
                {
                    CloudSyncRoot.Unregister("", id);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            log(F("Cloud-Ordner konnte nicht vollständig gelöst werden: {0}", "The cloud folder couldn’t be fully released: {0}", exception.Message));
        }
    }

    private static int ReleaseFolder(string folder, string id, Action<string> log)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return 0;
        }

        var removed = PlaceholderReplica.Detach(folder);
        CloudSyncRoot.Unregister(folder, id);
        log(removed == 1
            ? F("Cloud-Ordner {0} gelöst (1 Datei, die nur online war, entfernt; der Rest bleibt)", "Cloud folder {0} released (1 file that was online only removed; the rest stays)", folder)
            : F("Cloud-Ordner {0} gelöst ({1} Dateien, die nur online waren, entfernt; der Rest bleibt)", "Cloud folder {0} released ({1} files that were online only removed; the rest stays)", folder, removed));
        return removed;
    }

    private static string IconResource() => (Environment.ProcessPath ?? "MatDrive.exe") + ",0";

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
}
