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
    /// The synced folder: an absolute path that is not the data folder of MatDrive or inside it, not the top of a drive, and empty or the folder used so far. The sync
    /// starts again in the new folder (files of the old one stay where they are).
    /// </summary>
    public static AppSettings SetFolder(string folder)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
        {
            throw new BusinessException("Bitte einen vollständigen Pfad angeben.", nameof(AccountSettings.Folder));
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetPathRoot(full) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException("Ein ganzes Laufwerk kann nicht der MatDrive-Ordner sein.", nameof(AccountSettings.Folder));
        }

        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.DataDirectory));
        if (full.StartsWith(data, StringComparison.OrdinalIgnoreCase) || data.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException("Der Ordner darf nicht im Datenordner von MatDrive liegen (oder ihn enthalten).", nameof(AccountSettings.Folder));
        }

        var current = AccountService.FolderOf(Get().Account);
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(current)), full, StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any())
        {
            throw new BusinessException("Der Ordner ist nicht leer – bitte einen leeren oder neuen Ordner wählen.", nameof(AccountSettings.Folder));
        }

        return UpdateAccount(account => account with { Folder = full });
    }

    /// <summary>Selective sync: the remote folders that are not on this computer.</summary>
    public static AppSettings SetExcludedFolders(IEnumerable<long> folderIds)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var ids = folderIds.Distinct().Order().ToList();
        return UpdateAccount(account => account with { ExcludedFolderIds = ids });
    }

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
            throw new BusinessException("Diese Auswahl gibt es nicht.");
        }

        if (settings.UploadLimitKilobytes is < 0 or > MaxLimitKilobytes)
        {
            throw new BusinessException($"Die Grenze liegt zwischen 0 (keine) und {MaxLimitKilobytes} KB/s.", nameof(AppSettings.UploadLimitKilobytes));
        }

        if (settings.DownloadLimitKilobytes is < 0 or > MaxLimitKilobytes)
        {
            throw new BusinessException($"Die Grenze liegt zwischen 0 (keine) und {MaxLimitKilobytes} KB/s.", nameof(AppSettings.DownloadLimitKilobytes));
        }
    }
}
