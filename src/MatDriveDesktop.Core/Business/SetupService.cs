using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// What the setup chose: how MatDrive appears (<see cref="Integration"/>), the folder, what is synced (<see cref="SyncSelection"/>: everything, or the chosen
/// folders with or without "Neue Ordner automatisch synchronisieren") and – Windows in Explorer – "Dateien bei Bedarf" or "Alle Dateien herunterladen".
/// </summary>
public sealed record SetupPlan(string Folder, SyncSelection Selection, bool FilesOnDemand)
{
    public IntegrationMode Integration { get; init; } = IntegrationMode.Integrated;
}

/// <summary>How the files come to this computer, as the summary of the setup says it.</summary>
public enum DownloadMode
{
    /// <summary>Every file of the selection is downloaded (the full sync, "Alle Dateien herunterladen").</summary>
    Everything,

    /// <summary>Windows files on demand: only placeholders, a file comes when it is opened.</summary>
    Placeholders,

    /// <summary>macOS File Provider: Finder brings a file when it is opened.</summary>
    Finder,

    /// <summary>"Nur in der App": nothing is downloaded until a file is opened in the app (into the cache).</summary>
    None,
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
    public static string NotCompletedMessage => T("Einrichtung nicht abgeschlossen", "Setup not finished");

    /// <summary>The account is signed in but its setup is not done: the sync waits.</summary>
    public static bool IsRequired(AccountSettings account) => account.IsSignedIn && !account.IsExpired && account.SetupCompleted == false;

    public static bool IsRequiredNow => IsRequired(AccountService.Current);

    /// <summary>macOS: the signed app carries the File Provider – "Im Finder" leaves the files to it (else "Im Finder" is the plain folder).</summary>
    public static bool FileProviderAvailable => FileProviderMode.Control() is not null;

    /// <summary>The File Provider keeps the files with the settings as they are (macOS, "Im Finder", the signed app).</summary>
    public static bool UsesFileProvider => UsesFileProviderFor(SettingsService.Get().Integration);

    /// <summary>The File Provider keeps the files with this choice: Finder decides – the setup asks neither the folder nor the selection.</summary>
    public static bool UsesFileProviderFor(IntegrationMode integration) => integration == IntegrationMode.Integrated && FileProviderAvailable;

    /// <summary>Windows offers "Dateien bei Bedarf" (in Explorer only – not with a plain folder, not on macOS).</summary>
    public static bool OffersFilesOnDemand => OffersFilesOnDemandFor(SettingsService.Get().Integration);

    public static bool OffersFilesOnDemandFor(IntegrationMode integration) => FilesOnDemand.IsOffered && integration == IntegrationMode.Integrated;

    /// <summary>
    /// The plan the setup starts with: how MatDrive appears now, the account's folder (default ~/MatDrive), its selection (everything, or what was kept for this
    /// account), the setting of this computer.
    /// </summary>
    public static SetupPlan DefaultPlan()
    {
        var settings = SettingsService.Get();
        return new SetupPlan(AccountService.FolderOf(settings.Account), settings.Account.Selection, settings.FilesOnDemand) { Integration = settings.Integration };
    }

    /// <summary>
    /// How the files of a plan come: nothing (only in the app), Finder (File Provider), placeholders (Windows files on demand, when the folder's drive can) or every
    /// file.
    /// </summary>
    public static DownloadMode ModeOf(SetupPlan plan, FolderCheck? folder = null)
    {
        if (plan.Integration == IntegrationMode.AppOnly)
        {
            return DownloadMode.None;
        }

        if (UsesFileProviderFor(plan.Integration))
        {
            return DownloadMode.Finder;
        }

        if (!OffersFilesOnDemandFor(plan.Integration) || !plan.FilesOnDemand)
        {
            return DownloadMode.Everything;
        }

        folder ??= TryCheck(plan.Folder, plan.FilesOnDemand);
        return folder is { OffersOnDemand: true } ? DownloadMode.Placeholders : DownloadMode.Everything;
    }

    /// <summary>
    /// What the plan brings to this computer: the bytes of the selection from <paramref name="sizes"/> (null while they are being counted), downloaded at once
    /// unless files come on demand (or only in the app), against the free space of the folder's drive.
    /// </summary>
    public static SpaceEstimate Estimate(SetupPlan plan, FolderSizes? sizes, DownloadMode mode, long? freeBytes)
    {
        var selected = mode == DownloadMode.None ? sizes?.TotalBytes : sizes?.SelectedBytes(plan.Selection);
        long? download = mode == DownloadMode.Everything ? selected : 0;
        return new SpaceEstimate(mode, selected, download, freeBytes);
    }

    /// <summary>
    /// The setup is done: how MatDrive appears, the folder (checked again; one that is not empty is merged), the selection and the choice of files on demand are
    /// saved and the flag is set. "Nur in der App" needs no folder (the account's folder stays remembered for later). The caller starts the sync
    /// (<see cref="SyncService.RestartAsync"/>). Under a locked configuration only the flag is set (the folder and the rest stay as the organisation set them).
    /// </summary>
    public static AppSettings Complete(SetupPlan plan)
    {
        var account = AccountService.Current;
        if (!account.IsSignedIn)
        {
            throw new BusinessException(T("Bitte zuerst anmelden.", "Please sign in first."));
        }

        if (!Enum.IsDefined(plan.Integration))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice doesn’t exist."));
        }

        if (AccessPolicy.IsConfigurationLocked)
        {
            Log.Info("Setup done under a locked configuration");
            return SettingsService.UpdateAccount(a => a with { SetupCompleted = true });
        }

        if (plan.Integration == IntegrationMode.AppOnly || UsesFileProviderFor(plan.Integration))
        {
            Log.Info(plan.Integration == IntegrationMode.AppOnly ? "Setup done: only in the app (no folder)" : "Setup done (File Provider: Finder keeps the files)");
            return SettingsService.ApplySetup(plan.Integration, account.Folder, plan.Selection, plan.FilesOnDemand);
        }

        var folder = FolderRules.Check(plan.Folder, plan.FilesOnDemand);
        var saved = SettingsService.ApplySetup(plan.Integration, folder.FullPath, plan.Selection, plan.FilesOnDemand);
        Log.Info($"Setup done: {folder.FullPath} ({plan.Integration}, {Describe(plan.Selection)}, " +
                 $"{(plan.FilesOnDemand ? "files on demand" : "all files")}, {folder.EntryCount} entries there before)");
        return saved;
    }

    private static string Describe(SyncSelection selection) => selection.IsEverything
        ? "everything"
        : selection.Mode == FolderSelectionMode.Exclude ? $"{selection.FolderIds.Count} folders excluded" : $"only {selection.FolderIds.Count} folders, new ones not";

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
