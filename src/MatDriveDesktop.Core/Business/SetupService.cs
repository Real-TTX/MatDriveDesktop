using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the setup chose: the folder, the folders not synced (empty: everything) and – Windows – "Dateien bei Bedarf" or "Alle Dateien herunterladen".</summary>
public sealed record SetupPlan(string Folder, IReadOnlyList<long> ExcludedFolderIds, bool FilesOnDemand);

/// <summary>How the files come to this computer, as the summary of the setup says it.</summary>
public enum DownloadMode
{
    /// <summary>Every file of the selection is downloaded (the full sync, "Alle Dateien herunterladen").</summary>
    Everything,

    /// <summary>Windows files on demand: only placeholders, a file comes when it is opened.</summary>
    Placeholders,

    /// <summary>macOS File Provider: Finder brings a file when it is opened.</summary>
    Finder,
}

/// <summary>
/// What the selection brings to this computer and whether it fits: <see cref="SelectedBytes"/> of the drive (null while not known), <see cref="DownloadBytes"/>
/// that are downloaded at once (0 with placeholders), <see cref="FreeBytes"/> on the folder's drive (null: unknown), <see cref="Fits"/> false = warn.
/// </summary>
public sealed record SpaceEstimate(DownloadMode Mode, long? SelectedBytes, long? DownloadBytes, long? FreeBytes)
{
    /// <summary>Room kept free beyond the download (the system and other programs need some too).</summary>
    public const long Reserve = 1L << 30;

    public bool Fits => DownloadBytes is not { } download || FreeBytes is not { } free || download + Math.Min(Reserve, free / 10) <= free;
}

/// <summary>
/// The first-start setup ("Einrichtung", after the first sign-in and after signing in to another account) – nothing is synced before it is done
/// (<see cref="AccountSettings.SetupCompleted"/>): the folder (<see cref="FolderRules"/>), what is synced (everything or a selection of folders,
/// <see cref="FolderSelection"/>), Windows' "Dateien bei Bedarf" / "Alle Dateien herunterladen", and a summary with what is downloaded and the free space
/// (<see cref="Estimate"/>). <see cref="Complete"/> saves the choice; the app then starts the sync. Settings of release 0.1.4 and older (no flag) count as done.
/// Closing the setup leaves the account signed in, the state <see cref="SyncState.SetupRequired"/>.
/// </summary>
public static class SetupService
{
    /// <summary>The words of the state while the setup is not done.</summary>
    public const string NotCompletedMessage = "Einrichtung nicht abgeschlossen";

    /// <summary>The account is signed in but its setup is not done: the sync waits.</summary>
    public static bool IsRequired(AccountSettings account) => account.IsSignedIn && !account.IsExpired && account.SetupCompleted == false;

    public static bool IsRequiredNow => IsRequired(AccountService.Current);

    /// <summary>macOS with the signed File Provider: Finder keeps the files – the setup asks neither the folder nor the selection.</summary>
    public static bool UsesFileProvider => FileProviderMode.Control() is not null;

    /// <summary>Windows offers "Dateien bei Bedarf" (not with the File Provider, not on macOS).</summary>
    public static bool OffersFilesOnDemand => FilesOnDemand.IsOffered && !UsesFileProvider;

    /// <summary>The plan the setup starts with: the account's folder (default ~/MatDrive), everything (or what was kept for this account), the setting of this computer.</summary>
    public static SetupPlan DefaultPlan()
    {
        var settings = SettingsService.Get();
        return new SetupPlan(AccountService.FolderOf(settings.Account), settings.Account.ExcludedFolderIds, settings.FilesOnDemand);
    }

    /// <summary>How the files of a plan come: placeholders (Windows files on demand, when the folder's drive can), Finder (File Provider) or every file.</summary>
    public static DownloadMode ModeOf(SetupPlan plan, FolderCheck? folder = null)
    {
        if (UsesFileProvider)
        {
            return DownloadMode.Finder;
        }

        if (!OffersFilesOnDemand || !plan.FilesOnDemand)
        {
            return DownloadMode.Everything;
        }

        folder ??= TryCheck(plan.Folder, plan.FilesOnDemand);
        return folder is { OffersOnDemand: true } ? DownloadMode.Placeholders : DownloadMode.Everything;
    }

    /// <summary>
    /// What the plan brings to this computer: the bytes of the selection from <paramref name="sizes"/> (null while they are being counted), downloaded at once
    /// unless files come on demand, against the free space of the folder's drive.
    /// </summary>
    public static SpaceEstimate Estimate(SetupPlan plan, FolderSizes? sizes, DownloadMode mode, long? freeBytes)
    {
        var selected = sizes?.SelectedBytes(plan.ExcludedFolderIds);
        long? download = mode == DownloadMode.Everything ? selected : 0;
        return new SpaceEstimate(mode, selected, download, freeBytes);
    }

    /// <summary>
    /// The setup is done: the folder (checked again; one that is not empty is merged), the selection and the choice of files on demand are saved and the flag is set.
    /// The caller starts the sync (<see cref="SyncService.RestartAsync"/>). Under a locked configuration only the flag is set (the folder and the rest stay as the
    /// organisation set them).
    /// </summary>
    public static AppSettings Complete(SetupPlan plan)
    {
        var account = AccountService.Current;
        if (!account.IsSignedIn)
        {
            throw new BusinessException("Bitte zuerst anmelden.");
        }

        if (AccessPolicy.IsConfigurationLocked || UsesFileProvider)
        {
            Log.Info(UsesFileProvider ? "Setup done (File Provider: Finder keeps the files)" : "Setup done under a locked configuration");
            return SettingsService.UpdateAccount(a => a with { SetupCompleted = true });
        }

        var folder = FolderRules.Check(plan.Folder, plan.FilesOnDemand);
        var excluded = plan.ExcludedFolderIds.Distinct().Order().ToList();
        var saved = SettingsService.ApplySetup(folder.FullPath, excluded, plan.FilesOnDemand);
        Log.Info($"Setup done: {folder.FullPath} ({(excluded.Count == 0 ? "everything" : $"{excluded.Count} folders excluded")}, " +
                 $"{(plan.FilesOnDemand ? "files on demand" : "all files")}, {folder.EntryCount} entries there before)");
        return saved;
    }

    private static FolderCheck? TryCheck(string folder, bool filesOnDemand)
    {
        try
        {
            return FolderRules.Check(folder, filesOnDemand);
        }
        catch (BusinessException)
        {
            return null;
        }
    }
}
