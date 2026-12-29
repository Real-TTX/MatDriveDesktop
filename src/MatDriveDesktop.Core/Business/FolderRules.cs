using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the check of a folder found (it is usable – else <see cref="FolderRules.Check"/> threw).</summary>
/// <param name="FullPath">The folder as it is stored (full path, no trailing separator).</param>
/// <param name="EntryCount">How many files and folders lie in it now (0: empty or new).</param>
/// <param name="MergeNote">Not empty: what happens to its contents (merged with the drive, uploaded).</param>
/// <param name="OnDemandNote">Windows: why files on demand are not possible there (FAT/exFAT, network drive, old Windows) – every file is downloaded.</param>
public sealed record FolderCheck(string FullPath, int EntryCount, string? MergeNote, string? OnDemandNote)
{
    public bool IsEmpty => EntryCount == 0;

    /// <summary>Files on demand are possible in this folder (Windows, NTFS, no network drive).</summary>
    public bool OffersOnDemand => OnDemandNote is null && OperatingSystem.IsWindows();
}

/// <summary>
/// The rules of the MatDrive folder (the setup's step "Ordner" and Einstellungen › Einbindung): a full path; not the top of a drive; not MatDrive's data folder; not a
/// system folder (Windows, the programs, ProgramData, AppData, the user's home itself, macOS' /System, /Library, ~/Library …) and not around one; not inside or
/// around another cloud's folder (OneDrive, Dropbox, iCloud, Google Drive, every sync root another provider registered with Windows). A folder that is not empty is
/// allowed in the setup: its contents are merged with the drive (equal files are recognised by their SHA-256, the rest is uploaded).
/// </summary>
public static class FolderRules
{
    /// <summary>Tests: the folders of other clouds (never the real registry or home).</summary>
    internal static Func<IReadOnlyList<string>>? OtherCloudFoldersForTests { get; set; }

    /// <summary>Tests: the system's folders (the tests work in the temp folder, which lies in AppData / /var).</summary>
    internal static Func<IReadOnlyList<(string Folder, bool Exactly)>>? SystemFoldersForTests { get; set; }

    /// <summary>Tests and snapshots: the free bytes of a folder's drive (never the real volume).</summary>
    internal static Func<string, long?>? FreeBytesForTests { get; set; }

    /// <summary>Tests: what the platform offers for files on demand at a folder (never the real volume).</summary>
    internal static Func<string, OnDemandPlatform>? PlatformForTests { get; set; }

    /// <summary>
    /// Checks <paramref name="folder"/> and says what to know about it; throws a <see cref="BusinessException"/> at the field <c>Folder</c> when it cannot be the
    /// MatDrive folder. <paramref name="filesOnDemand"/>: whether "Dateien bei Bedarf" is wanted (the note says when the folder cannot).
    /// </summary>
    public static FolderCheck Check(string folder, bool filesOnDemand = true)
    {
        var full = Normalize(folder);
        if (Path.GetPathRoot(full) is { } root && Same(Path.TrimEndingDirectorySeparator(root), full))
        {
            throw Refused(T("Ein ganzes Laufwerk kann nicht der MatDrive-Ordner sein.", "A whole drive can’t be the MatDrive folder."));
        }

        var data = Normalize(AppPaths.DataDirectory);
        if (IsAtOrInside(full, data) || IsInside(data, full))
        {
            throw Refused(T("Der Ordner darf nicht im Datenordner von MatDrive liegen (oder ihn enthalten).", "The folder can’t be inside MatDrive’s data folder (or contain it)."));
        }

        foreach (var (system, exactly) in SystemFolders())
        {
            if (exactly ? Same(full, system) : IsAtOrInside(full, system) || IsInside(system, full))
            {
                throw Refused(F("{0} ist ein Ordner des Systems – bitte einen eigenen Ordner wählen, z. B. {1}.", "{0} is a system folder – please choose a folder of your own, e.g. {1}.", full, AccountService.DefaultFolder));
            }
        }

        foreach (var other in OtherCloudFolders())
        {
            if (IsAtOrInside(full, other) || IsInside(other, full))
            {
                throw Refused(F("Der Ordner liegt in einem anderen Cloud-Ordner ({0}) oder enthält ihn – zwei Programme würden dieselben Dateien abgleichen.",
                    "The folder is inside another cloud folder ({0}) or contains it – two programs would sync the same files.", other));
            }
        }

        var entries = CountEntries(full);
        var merge = entries == 0
            ? null
            : F("Der Ordner ist nicht leer ({0} {1}): sein Inhalt wird mit deinem MatDrive zusammengeführt – gleiche Dateien werden " +
                "erkannt, alles andere wird hochgeladen. Haben eine Datei hier und eine auf dem Server denselben Namen, aber verschiedenen Inhalt, bleiben beide (Konfliktkopie).",
                "The folder isn’t empty ({0} {1}): its content is merged with your MatDrive – equal files are recognized, everything else is uploaded. " +
                "If a file here and one on the server have the same name but different content, both stay (conflict copy).",
                entries, entries == 1 ? T("Element", "item") : T("Elemente", "items"));
        string? onDemand = null;
        if (OperatingSystem.IsWindows() || PlatformForTests is not null)
        {
            var platform = PlatformForTests?.Invoke(full) ?? FilesOnDemand.Probe(full);
            var decision = CloudFilesRules.Decide(platform, filesOnDemand);
            onDemand = platform.IsWindows && decision.Mode == LocalMode.FullSync ? decision.Note : null;
        }

        return new FolderCheck(full, entries, merge, onDemand);
    }

    /// <summary>The folder as it is stored (full, no trailing separator); a relative or empty path is an error at the field.</summary>
    public static string Normalize(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
        {
            throw Refused(T("Bitte einen vollständigen Pfad angeben.", "Please enter a full path."));
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
    }

    /// <summary>The free bytes of the drive the folder lies on (the folder may not exist yet: its nearest existing parent); null when the system does not say.</summary>
    public static long? FreeBytes(string folder)
    {
        if (FreeBytesForTests is { } forTests)
        {
            return forTests(folder);
        }

        try
        {
            var existing = Normalize(folder);
            while (!Directory.Exists(existing) && Path.GetDirectoryName(existing) is { } parent)
            {
                existing = parent;
            }

            var drive = new DriveInfo(existing);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or BusinessException)
        {
            Log.Info($"The free space at {folder} is not known: {exception.Message}");
            return null;
        }
    }

    /// <summary>"C:" / "/" – the drive of a folder, for the summary.</summary>
    public static string DriveName(string folder)
    {
        var root = Path.GetPathRoot(folder) ?? "";
        return OperatingSystem.IsWindows() ? root.TrimEnd('\\', '/') : root;
    }

    private static int CountEntries(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFileSystemEntries(folder).Take(10_000).Count() : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Refused(F("Der Ordner kann nicht gelesen werden: {0}", "The folder can’t be read: {0}", exception.Message));
        }
    }

    /// <summary>The system's folders: refused themselves, inside and around them; with <c>Exactly</c> only the folder itself (the home and the folder of all homes).</summary>
    internal static IEnumerable<(string Folder, bool Exactly)> SystemFolders()
    {
        if (SystemFoldersForTests is { } forTests)
        {
            return forTests();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<(string, bool)>();
        void Add(string? folder)
        {
            if (!string.IsNullOrEmpty(folder) && Path.IsPathFullyQualified(folder))
            {
                list.Add((Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), false));
            }
        }

        if (OperatingSystem.IsWindows())
        {
            Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }
        else if (OperatingSystem.IsLinux())
        {
            // not /media, /mnt and /run/media: that is where other drives are
            foreach (var system in new[] { "/usr", "/bin", "/sbin", "/lib", "/lib64", "/etc", "/var", "/opt", "/boot", "/dev", "/proc", "/sys", "/root", "/snap" }.Where(system => system != home))
            {
                Add(system);
            }

            Add(Path.Combine(home, ".local"));
            Add(Path.Combine(home, ".config"));
            Add(Path.Combine(home, ".cache"));
        }
        else
        {
            foreach (var system in new[] { "/System", "/Library", "/Applications", "/usr", "/bin", "/sbin", "/etc", "/private", "/var", "/opt", "/dev" })
            {
                Add(system);
            }

            Add(Path.Combine(home, "Library"));
        }

        // the home itself (and the folder of all homes) – but folders inside the home are the person's own
        var homes = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(home));
        return list.Concat(Only(home)).Concat(Only(homes));

        IEnumerable<(string, bool)> Only(string? folder) => string.IsNullOrEmpty(folder) ? [] : [(Path.TrimEndingDirectorySeparator(folder), true)];
    }

    /// <summary>Folders other cloud programs keep in sync: their known places (when they exist) and, on Windows, every sync root of another provider.</summary>
    private static IReadOnlyList<string> OtherCloudFolders()
    {
        if (OtherCloudFoldersForTests is { } forTests)
        {
            return forTests().Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).ToList();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("OneDrive"),
            Environment.GetEnvironmentVariable("OneDriveConsumer"),
            Environment.GetEnvironmentVariable("OneDriveCommercial"),
            Path.Combine(home, "Dropbox"),
            Path.Combine(home, "Google Drive"),
            Path.Combine(home, "iCloudDrive"),
            Path.Combine(home, "Library", "Mobile Documents"),
            Path.Combine(home, "Library", "CloudStorage"),
        };
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            candidates.AddRange(Platform.Windows.CloudFiles.CloudSyncRoot.ForeignRoots().Select(r => r.Path));
        }

        return candidates.Where(c => !string.IsNullOrEmpty(c) && Path.IsPathFullyQualified(c) && Directory.Exists(c))
            .Select(c => Path.TrimEndingDirectorySeparator(Path.GetFullPath(c!))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool Same(string a, string b) => string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static bool IsAtOrInside(string path, string folder) => Same(path, folder) || IsInside(path, folder);

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static BusinessException Refused(string message) => new(message, nameof(AccountSettings.Folder));
}
