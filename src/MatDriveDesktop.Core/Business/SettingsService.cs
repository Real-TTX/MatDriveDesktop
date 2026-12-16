using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// Reading and changing the settings of this computer. Every change is checked here (values, policy) before it is saved; the UI only offers. <see cref="Changed"/>
/// tells the app (theme, tray, the sync) what is new.
/// </summary>
public static class SettingsService
{
    /// <summary>The highest bandwidth limit that can be set (KB/s): 1 GB/s.</summary>
    public const int MaxLimitKilobytes = 1_048_576;

    /// <summary>The smallest and the largest cache of files opened in the app (MB).</summary>
    public const int MinCacheMegabytes = 256;

    public const int MaxCacheMegabytes = 1_048_576;

    /// <summary>Raised after every saved change (any thread).</summary>
    public static event EventHandler<AppSettings>? Changed;

    public static AppSettings Get() => SettingsStore.Read();

    /// <summary>Changes general settings (not the account: <see cref="AccountService"/>; not the secrets: <see cref="SecretService"/>; not the pause).</summary>
    public static AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var current = SettingsStore.Read();
        var changed = change(current);
        var next = changed with
        {
            Account = current.Account,
            ProtectedSecrets = current.ProtectedSecrets,
            PausedUntil = current.PausedUntil,
            WindowShownOnce = current.WindowShownOnce,
            Integration = current.Integration,
        };
        Validate(next);
        return Save(_ => next);
    }

    /// <summary>Pausing works under the configuration lock (it changes nothing that is kept).</summary>
    public static AppSettings SetPausedUntil(DateTimeOffset? until) => Save(settings => settings with { PausedUntil = until });

    /// <summary>Things the app remembers by itself (window, menu): no configuration lock.</summary>
    public static AppSettings Remember(Func<AppSettings, AppSettings> change)
    {
        var current = SettingsStore.Read();
        var next = change(current);
        return Save(_ => current with
        {
            WindowWidth = Math.Clamp(next.WindowWidth, 720, 4000),
            WindowHeight = Math.Clamp(next.WindowHeight, 480, 3000),
            IsSidebarCollapsed = next.IsSidebarCollapsed,
            WindowShownOnce = next.WindowShownOnce,
        });
    }

    /// <summary>
    /// The synced folder (Einstellungen › Einbindung, while the sync runs): a folder <see cref="FolderRules"/> allows, and empty or the folder used so far (the setup
    /// may merge a folder that is not empty: <see cref="SetupService.Complete"/>). The sync starts again in the new folder (files of the old one stay where they are).
    /// </summary>
    public static AppSettings SetFolder(string folder)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var check = FolderRules.Check(folder, Get().FilesOnDemand);
        var current = AccountService.FolderOf(Get().Account);
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(current)), check.FullPath, StringComparison.OrdinalIgnoreCase) && !check.IsEmpty)
        {
            throw new BusinessException(T("Der Ordner ist nicht leer – bitte einen leeren oder neuen Ordner wählen.", "The folder isn’t empty – please choose an empty or new folder."), nameof(AccountSettings.Folder));
        }

        return UpdateAccount(account => account with { Folder = check.FullPath });
    }

    /// <summary>The setup's choice in one step (checked by <see cref="SetupService.Complete"/>): integration, folder, selection, files on demand, and the setup is done.</summary>
    internal static AppSettings ApplySetup(IntegrationMode integration, string folder, SyncSelection selection, bool filesOnDemand) =>
        Save(settings => settings with
        {
            FilesOnDemand = filesOnDemand,
            Integration = integration,
            Account = WithSelection(settings.Account, selection) with { Folder = folder, SetupCompleted = true },
        });

    /// <summary>Selective sync in the exclusion model (the switch "Neue Ordner automatisch synchronisieren" on): the remote folders that are not on this computer.</summary>
    public static AppSettings SetExcludedFolders(IEnumerable<long> folderIds) => SetSelection(SyncSelection.Excluding(folderIds));

    /// <summary>Selective sync (Auswahl): the model of the switch "Neue Ordner automatisch synchronisieren" and its folders.</summary>
    public static AppSettings SetSelection(SyncSelection selection)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (!Enum.IsDefined(selection.Mode))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice doesn’t exist."));
        }

        return UpdateAccount(account => WithSelection(account, selection));
    }

    /// <summary>
    /// The engine made (or moved) a folder here at the top or into a partial folder while the switch is off: it is included, so it stays on this computer. Works
    /// under the configuration lock (it only keeps what is there).
    /// </summary>
    internal static void IncludeFolder(long folderId) => UpdateAccount(account => account.SelectionMode == FolderSelectionMode.Include && !account.IncludedFolderIds.Contains(folderId)
        ? account with { IncludedFolderIds = [.. account.IncludedFolderIds.Append(folderId).Order()] }
        : account);

    /// <summary>How MatDrive appears on this computer (only <see cref="IntegrationService"/> and the setup, which make the switch safe).</summary>
    internal static AppSettings SetIntegration(IntegrationMode integration) => Save(settings => settings with { Integration = integration });

    private static AccountSettings WithSelection(AccountSettings account, SyncSelection selection) => account with
    {
        SelectionMode = selection.Mode,
        ExcludedFolderIds = selection.ExcludedFolderIds,
        IncludedFolderIds = selection.IncludedFolderIds,
    };

    /// <summary>The account part (only <see cref="AccountService"/> and the selection above).</summary>
    internal static AppSettings UpdateAccount(Func<AccountSettings, AccountSettings> change) =>
        Save(settings => settings with { Account = change(settings.Account) });

    /// <summary>The protected secrets (only <see cref="SecretService"/>).</summary>
    internal static AppSettings UpdateSecrets(Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> change) =>
        Save(settings => settings with { ProtectedSecrets = change(settings.ProtectedSecrets) });

    private static AppSettings Save(Func<AppSettings, AppSettings> change)
    {
        var saved = SettingsStore.Update(change);
        Changed?.Invoke(null, saved);
        return saved;
    }

    private static void Validate(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Theme))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice doesn’t exist."));
        }

        if (settings.UploadLimitKilobytes is < 0 or > MaxLimitKilobytes)
        {
            throw new BusinessException(F("Die Grenze liegt zwischen 0 (keine) und {0} KB/s.", "The limit is between 0 (none) and {0} KB/s.", MaxLimitKilobytes), nameof(AppSettings.UploadLimitKilobytes));
        }

        if (settings.DownloadLimitKilobytes is < 0 or > MaxLimitKilobytes)
        {
            throw new BusinessException(F("Die Grenze liegt zwischen 0 (keine) und {0} KB/s.", "The limit is between 0 (none) and {0} KB/s.", MaxLimitKilobytes), nameof(AppSettings.DownloadLimitKilobytes));
        }

        if (settings.AppCacheLimitMegabytes is < MinCacheMegabytes or > MaxCacheMegabytes)
        {
            throw new BusinessException(F("Der Zwischenspeicher darf zwischen {0} MB und {1} GB groß sein.", "The cache can be between {0} MB and {1} GB.", MinCacheMegabytes, MaxCacheMegabytes / 1024), nameof(AppSettings.AppCacheLimitMegabytes));
        }
    }
}
