using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>A folder of the server as the "Dateien" page shows it: the folders above it (from the top), the folder itself (null: the top of My Drive) and its items.</summary>
public sealed record FolderListing(DriveItem? Folder, IReadOnlyList<DriveCrumb> Path, IReadOnlyList<DriveItem> Items);

/// <summary>What a link should be like ("Freigeben" › Link): the password (empty: none / keep), the last day it works (null: always), upload (folders), download, a note.</summary>
public sealed record LinkOptions(string? Password = null, bool RemovePassword = false, DateTime? ExpiresOn = null, bool AllowUpload = false, bool AllowDownload = true, string? Note = null);

/// <summary>A file opened from the "Dateien" page: its full <see cref="Path"/>; <see cref="IsLocal"/> = the file of the synced folder, else a copy in the cache.</summary>
public sealed record OpenResult(string Path, bool IsLocal, bool IsOffline);

/// <summary>
/// The business layer of the "Dateien" page and of "Freigeben" / "Versionen" (in every mode, docs/DESIGN.md "Sharing and versions"): browsing My Drive (a folder with
/// the folders above it, search, Zuletzt, Mit Stern, Papierkorb), new folders, rename, move, star, trash, restore, delete for good, uploads (files and folders),
/// open (the local file in the folder modes when it is here, else <see cref="AppFiles.OpenAsync(DriveItem, CancellationToken)"/>), save as, the address in the
/// browser, "Link kopieren", the sharing of an item (links with password, expiry, upload, download, note; people with a role) and its versions (open a version as
/// a read-only copy, save it, restore it). Every check lives here; errors are <see cref="BusinessException"/>s with the field of the server (<c>password</c>,
/// <c>expiresAt</c>, <c>allowUpload</c>, <c>email</c>, <c>name</c>, <c>note</c>). The snapshots use the sample drive of <see cref="SampleView.Drive"/>.
/// </summary>
public static class FilesService
{
    /// <summary>The most items a search, Zuletzt, Mit Stern and the trash show.</summary>
    public const int ListLimit = 500;

    /// <summary>The longest note of a link (characters).</summary>
    public const int MaxNoteLength = 200;

    /// <summary>The shortest password of a link.</summary>
    public const int MinPasswordLength = 6;

    /// <summary>Signed in and set up: the page has something to show (or the sample of the snapshots).</summary>
    public static bool IsAvailable => SyncService.SampleForSnapshots?.Drive is not null
                                      || AccountService.Current is { IsSignedIn: true, IsExpired: false } account && !SetupService.IsRequired(account);

    /// <summary>The kind of server of the account (which address "Freigeben" asks for).</summary>
    public static ServerKind ServerKind => SyncService.SampleForSnapshots?.Drive is not null ? ServerKind.MatCloud : AccountService.Current.Kind;

    /// <summary>MatCloud finds people by their exact sign-in name (mostly the address), a standalone MatDrive by the exact e-mail address.</summary>
    public static string AddressLabel(ServerKind kind) => kind == ServerKind.MatCloud ? "E-Mail-Adresse oder Benutzername" : "E-Mail-Adresse";

    /// <summary>The hint under the field of the address.</summary>
    public static string AddressHint(ServerKind kind) => kind == ServerKind.MatCloud
        ? "Genau so, wie sich die Person an der MatCloud anmeldet – meist ihre E-Mail-Adresse. Sie braucht dort ein Konto."
        : "Die E-Mail-Adresse ihres Kontos auf diesem MatDrive (Groß- und Kleinschreibung egal). Sie braucht dort ein Konto.";

    // ---- browsing ----

    /// <summary>A folder of the server (null: the top of My Drive) with every item (all pages, folders first) and the folders above it.</summary>
    public static Task<FolderListing> ListAsync(long? folderId, CancellationToken ct = default) => Call(async client =>
    {
        var items = new List<DriveItem>();
        DriveItem? folder = null;
        for (var offset = 0; ;)
        {
            var listing = await client.ListFolderAsync(folderId, offset, DriveContract.MaxPageSize, ct).ConfigureAwait(false);
            folder ??= listing.Folder;
            items.AddRange(listing.Items.Where(i => !i.IsTrashed));
            offset += listing.Items.Count;
            if (listing.Items.Count == 0 || offset >= listing.Total)
            {
                break;
            }
        }

        IReadOnlyList<DriveCrumb> path = [];
        if (folderId is { } id)
        {
            var item = await client.GetItemAsync(id, ct).ConfigureAwait(false);
            folder = item;
            path = [.. item.Ancestors ?? [], new DriveCrumb(item.Id, item.Name)];
        }

        return new FolderListing(folder, path, Ordered(items));
    }, ct, notFound: "Diesen Ordner gibt es auf dem Server nicht mehr.");

    /// <summary>Items whose name contains <paramref name="text"/>, anywhere in My Drive.</summary>
    public static Task<IReadOnlyList<DriveItem>> SearchAsync(string text, CancellationToken ct = default)
    {
        var query = (text ?? "").Trim();
        if (query.Length == 0)
        {
            return Task.FromResult<IReadOnlyList<DriveItem>>([]);
        }

        return Call(async client => (IReadOnlyList<DriveItem>)Ordered((await client.SearchAsync(query, 0, ListLimit, ct).ConfigureAwait(false)).Items.Where(i => !i.IsTrashed)), ct);
    }

    /// <summary>"Zuletzt": the files opened or saved last (any device, the browser).</summary>
    public static Task<IReadOnlyList<DriveItem>> RecentAsync(CancellationToken ct = default) =>
        Call(async client => (IReadOnlyList<DriveItem>)(await client.RecentAsync(100, ct).ConfigureAwait(false)).Items.Where(i => !i.IsTrashed).ToList(), ct);

    /// <summary>"Mit Stern".</summary>
    public static Task<IReadOnlyList<DriveItem>> StarredAsync(CancellationToken ct = default) =>
        Call(async client => (IReadOnlyList<DriveItem>)Ordered((await client.StarredAsync(0, ListLimit, ct).ConfigureAwait(false)).Items.Where(i => !i.IsTrashed)), ct);

    /// <summary>"Papierkorb": what was put into the trash, the latest first.</summary>
    public static Task<IReadOnlyList<DriveItem>> TrashAsync(CancellationToken ct = default) =>
        Call(async client => (IReadOnlyList<DriveItem>)(await client.TrashListAsync(0, ListLimit, ct).ConfigureAwait(false)).Items
            .OrderByDescending(i => i.TrashedAt ?? i.ModifiedAt).ToList(), ct);

    /// <summary>One item as the server has it now (with <see cref="DriveItem.WebUrl"/> and the folders above it).</summary>
    public static Task<DriveItem> GetItemAsync(long id, CancellationToken ct = default) =>
        Call(client => client.GetItemAsync(id, ct), ct, notFound: "Dieses Element gibt es auf dem Server nicht mehr.");

    // ---- changes ----

    /// <summary>"Neuer Ordner" in <paramref name="parentId"/> (null: the top).</summary>
    public static async Task<DriveItem> CreateFolderAsync(long? parentId, string name, CancellationToken ct = default)
    {
        var checkedName = CheckName(name);
        var folder = await Call(client => client.CreateFolderAsync(parentId, checkedName, ct), ct, conflictField: "name").ConfigureAwait(false);
        Changed();
        return folder;
    }

    /// <summary>"Umbenennen" (the same name: nothing happens).</summary>
    public static async Task<DriveItem> RenameAsync(DriveItem item, string name, CancellationToken ct = default)
    {
        var checkedName = CheckName(name);
        if (string.Equals(checkedName, item.Name, StringComparison.Ordinal))
        {
            return item;
        }

        var renamed = await Call(client => client.RenameAsync(item.Id, checkedName, ct), ct, conflictField: "name").ConfigureAwait(false);
        Changed();
        return renamed;
    }

    /// <summary>"Verschieben …" into <paramref name="targetFolderId"/> (null: the top). Items already there stay; a folder never goes into itself. Answers how many moved.</summary>
    public static async Task<int> MoveAsync(IReadOnlyList<DriveItem> items, long? targetFolderId, IReadOnlyList<DriveCrumb>? targetPath = null, CancellationToken ct = default)
    {
        if (targetFolderId is { } target && (items.Any(i => i.Id == target) || targetPath?.Any(c => items.Any(i => i.Kind == DriveItemKind.Folder && i.Id == c.Id)) == true))
        {
            throw new BusinessException("Ein Ordner lässt sich nicht in sich selbst verschieben.");
        }

        var moved = 0;
        foreach (var item in items.Where(i => i.ParentId != targetFolderId))
        {
            await Call(client => client.MoveAsync(item.Id, targetFolderId, ct), ct, notFound: $"„{item.Name}“ gibt es nicht mehr – oder der Zielordner fehlt.").ConfigureAwait(false);
            moved++;
        }

        Changed();
        return moved;
    }

    /// <summary>"Stern" on or off.</summary>
    public static async Task SetStarAsync(IReadOnlyList<DriveItem> items, bool starred, CancellationToken ct = default)
    {
        foreach (var item in items.Where(i => i.IsStarred != starred))
        {
            await Call(async client =>
            {
                await client.SetStarAsync(item.Id, starred, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>"In den Papierkorb" (with everything below a folder; on the server, the browser can restore it for <see cref="DriveContract.TrashDays"/> days).</summary>
    public static async Task TrashItemsAsync(IReadOnlyList<DriveItem> items, CancellationToken ct = default)
    {
        foreach (var item in items)
        {
            await Call(client => client.TrashAsync(item.Id, ct), ct).ConfigureAwait(false);
        }

        Changed();
    }

    /// <summary>"Wiederherstellen" from the trash (back into its folder, or to the top when that is gone).</summary>
    public static async Task RestoreAsync(IReadOnlyList<DriveItem> items, CancellationToken ct = default)
    {
        foreach (var item in items)
        {
            await Call(client => client.RestoreAsync(item.Id, ct), ct).ConfigureAwait(false);
        }

        Changed();
    }

    /// <summary>"Endgültig löschen" – only items in the trash (the UI asked before: there is no way back).</summary>
    public static async Task DeleteForeverAsync(IReadOnlyList<DriveItem> items, CancellationToken ct = default)
    {
        if (items.Any(i => !i.IsTrashed))
        {
            throw new BusinessException("Endgültig gelöscht wird nur, was im Papierkorb liegt.");
        }

        foreach (var item in items)
        {
            await Call(async client =>
            {
                await client.DeleteForeverAsync(item.Id, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// "Hochladen" (the button and drag &amp; drop): files and folders of this computer into <paramref name="folderId"/> (null: the top); a taken file name gets a number,
    /// a folder that is there already takes the files. Answers how many files went up.
    /// </summary>
    public static async Task<int> UploadAsync(IReadOnlyList<string> paths, long? folderId, CancellationToken ct = default)
    {
        var files = SyncService.Files ?? throw new BusinessException("Hochladen geht, sobald MatDrive angemeldet und eingerichtet ist.");
        var count = 0;
        foreach (var path in paths)
        {
            count += await UploadOneAsync(files, path, folderId, ct).ConfigureAwait(false);
        }

        Changed();
        return count;
    }

    private static async Task<int> UploadOneAsync(AppFiles files, string path, long? folderId, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            await files.UploadNewAsync(path, folderId, ct).ConfigureAwait(false);
            return 1;
        }

        if (!Directory.Exists(path))
        {
            throw new BusinessException($"„{System.IO.Path.GetFileName(path)}“ gibt es nicht.");
        }

        var name = SyncPath.Normalize(System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)));
        if (IgnoreRules.IsIgnored(name))
        {
            return 0;
        }

        var existing = (await ListAsync(folderId, ct).ConfigureAwait(false)).Items
            .FirstOrDefault(i => i.Kind == DriveItemKind.Folder && string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
        var folder = existing ?? await Call(client => client.CreateFolderAsync(folderId, CheckName(name), ct), ct).ConfigureAwait(false);
        var count = 0;
        foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            if (IgnoreRules.IsIgnored(SyncPath.Normalize(System.IO.Path.GetFileName(child))))
            {
                continue;
            }

            count += await UploadOneAsync(files, child, folder.Id, ct).ConfigureAwait(false);
        }

        return count;
    }

    // ---- opening ----

    /// <summary>
    /// "Öffnen": the file of the synced folder when it is on this computer (Windows' files on demand bring a placeholder when it is opened), else a copy in the cache
    /// of the app (<see cref="AppFiles"/>: what is saved there goes up again).
    /// </summary>
    public static async Task<OpenResult> OpenAsync(DriveItem item, CancellationToken ct = default)
    {
        if (item.Kind != DriveItemKind.File)
        {
            throw new BusinessException("Ein Ordner wird auf der Seite geöffnet, nicht in einem Programm.");
        }

        if (item.IsTrashed)
        {
            throw new BusinessException("Was im Papierkorb liegt, lässt sich erst nach dem Wiederherstellen öffnen.");
        }

        if (LocalStateOf(item) is { Presence: LocalPresence.Here or LocalPresence.OnlineOnly, FullPath: { } local } && File.Exists(local))
        {
            return new OpenResult(local, IsLocal: true, IsOffline: false);
        }

        var files = SyncService.Files ?? throw new BusinessException("Öffnen geht, sobald MatDrive angemeldet und eingerichtet ist.");
        var opened = await files.OpenAsync(item, ct).ConfigureAwait(false);
        return new OpenResult(opened.Path, IsLocal: false, opened.IsOffline);
    }

    /// <summary>"Herunterladen …": the current version of a file into <paramref name="target"/> (through a part file, replaced at once).</summary>
    public static async Task DownloadAsync(DriveItem item, string target, CancellationToken ct = default)
    {
        if (item.Kind != DriveItemKind.File)
        {
            throw new BusinessException("Herunterladen geht für Dateien – einen Ordner holt „Auswahl“ (oder der Browser als ZIP).");
        }

        await SaveAsync(target, (client, stream) => client.DownloadAsync(item.Id, stream, 0, null, ct), ct).ConfigureAwait(false);
        Log.Info($"Saved {item.Name} ({item.Size} bytes) as {target}");
    }

    /// <summary>"Im Browser öffnen": the item's own address (an older server without it: the top of the drive).</summary>
    public static async Task<string> WebUrlAsync(long itemId, CancellationToken ct = default)
    {
        var item = await GetItemAsync(itemId, ct).ConfigureAwait(false);
        return item.WebUrl is { Length: > 0 } url ? url : AccountService.WebAddress(AccountService.Current);
    }

    /// <summary>"Link kopieren": the first link of the item, or a new plain one (no password, no expiry, download allowed) when it has none.</summary>
    public static async Task<string> LinkAsync(long itemId, CancellationToken ct = default)
    {
        var shares = await GetSharesAsync(itemId, ct).ConfigureAwait(false);
        if (shares.Links.Count > 0)
        {
            return shares.Links[0].Url;
        }

        var link = await Call(client => client.CreateLinkAsync(itemId, new DriveLinkRequest(), ct), ct, notFound: NotShareable).ConfigureAwait(false);
        Log.Info($"A link of item {itemId} was made");
        return link.Url;
    }

    // ---- sharing ----

    private const string NotShareable = "Freigeben lassen sich nur eigene Dateien und Ordner, die nicht im Papierkorb liegen.";

    /// <summary>The links and people of an item.</summary>
    public static Task<DriveShares> GetSharesAsync(long itemId, CancellationToken ct = default) =>
        Call(client => client.GetSharesAsync(itemId, ct), ct, notFound: NotShareable);

    /// <summary>
    /// The request of a link from what the dialog has, checked here: a password of at least <see cref="MinPasswordLength"/> characters (empty: none for a new link, the
    /// one there is for a change), the last day not before <paramref name="today"/> (it ends at 23:59:59 local time), upload only for a folder, a note of at most
    /// <see cref="MaxNoteLength"/> characters.
    /// </summary>
    public static DriveLinkRequest LinkRequest(LinkOptions options, bool isFolder, DateTime today)
    {
        var password = string.IsNullOrEmpty(options.Password) ? null : options.Password;
        if (password is not null && password.Length < MinPasswordLength)
        {
            throw new BusinessException($"Das Passwort braucht mindestens {MinPasswordLength} Zeichen.", "password");
        }

        DateTimeOffset? expires = null;
        if (options.ExpiresOn is { } day)
        {
            if (day.Date < today.Date)
            {
                throw new BusinessException("Der Tag liegt in der Vergangenheit.", "expiresAt");
            }

            var end = DateTime.SpecifyKind(day.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Local);
            expires = new DateTimeOffset(end).ToUniversalTime();
        }

        if (options.AllowUpload && !isFolder)
        {
            throw new BusinessException("Hochladen über den Link geht nur bei Ordnern.", "allowUpload");
        }

        var note = string.IsNullOrWhiteSpace(options.Note) ? null : options.Note.Trim();
        if (note is { Length: > MaxNoteLength })
        {
            throw new BusinessException($"Die Notiz darf höchstens {MaxNoteLength} Zeichen haben.", "note");
        }

        return new DriveLinkRequest(password, options.RemovePassword && password is null, expires, options.AllowUpload, options.AllowDownload, note);
    }

    public static Task<DriveLink> CreateLinkAsync(DriveItem item, LinkOptions options, CancellationToken ct = default)
    {
        var request = LinkRequest(options, item.Kind == DriveItemKind.Folder, AppClock.Today);
        return Call(client => client.CreateLinkAsync(item.Id, request, ct), ct, notFound: NotShareable);
    }

    /// <summary>A link changed: its whole state as the dialog has it (an empty password keeps the one there is, <see cref="LinkOptions.RemovePassword"/> takes it away).</summary>
    public static Task<DriveLink> ChangeLinkAsync(DriveItem item, DriveLink link, LinkOptions options, CancellationToken ct = default)
    {
        var request = LinkRequest(options, item.Kind == DriveItemKind.Folder, AppClock.Today);
        return Call(client => client.ChangeLinkAsync(item.Id, link.Id, request, ct), ct, notFound: "Diesen Link gibt es nicht mehr.");
    }

    /// <summary>The link goes – its address stops working at once.</summary>
    public static Task DeleteLinkAsync(DriveItem item, DriveLink link, CancellationToken ct = default) => Call(async client =>
    {
        await client.DeleteLinkAsync(item.Id, link.Id, ct).ConfigureAwait(false);
        Log.Info($"A link of item {item.Id} was deleted");
        return true;
    }, ct, notFound: "Diesen Link gibt es nicht mehr.");

    /// <summary>Shares the item with the account of exactly that address (MatCloud: sign-in name) – see <see cref="AddressLabel"/>.</summary>
    public static Task<DriveSharePerson> AddPersonAsync(DriveItem item, string address, DriveShareRole role, CancellationToken ct = default)
    {
        var email = (address ?? "").Trim();
        if (email.Length == 0)
        {
            throw new BusinessException(ServerKind == ServerKind.MatCloud ? "Bitte die E-Mail-Adresse oder den Benutzernamen eingeben." : "Bitte die E-Mail-Adresse eingeben.", "email");
        }

        if (!Enum.IsDefined(role))
        {
            throw new BusinessException("Diese Rolle gibt es nicht.", "role");
        }

        return Call(client => client.ShareWithAsync(item.Id, new DriveShareRequest(email, role), ct), ct, conflictField: "email", fieldOf400: "email");
    }

    public static Task<DriveSharePerson> ChangeRoleAsync(DriveItem item, DriveSharePerson person, DriveShareRole role, CancellationToken ct = default) =>
        Call(client => client.ChangeShareAsync(item.Id, person.Id, role, ct), ct, notFound: "Mit dieser Person ist das Element nicht mehr geteilt.");

    /// <summary>The sharing with the person ends (the item leaves "Geteilt mit mir" of that person).</summary>
    public static Task RemovePersonAsync(DriveItem item, DriveSharePerson person, CancellationToken ct = default) => Call(async client =>
    {
        await client.RemoveShareAsync(item.Id, person.Id, ct).ConfigureAwait(false);
        return true;
    }, ct, notFound: "Mit dieser Person ist das Element nicht mehr geteilt.");

    // ---- versions ----

    /// <summary>The versions of a file, newest first (never cached: the server thins old ones out).</summary>
    public static async Task<IReadOnlyList<DriveVersion>> VersionsAsync(long itemId, CancellationToken ct = default) =>
        (await Call(client => client.GetVersionsAsync(itemId, ct), ct, notFound: "Diese Datei gibt es auf dem Server nicht mehr.").ConfigureAwait(false)).Versions;

    /// <summary>"Name (Version 3).ext" – the name of the read-only copy of a version.</summary>
    public static string VersionFileName(string name, int number)
    {
        var extension = System.IO.Path.GetExtension(name);
        var stem = extension.Length > 0 && extension.Length < name.Length ? name[..^extension.Length] : name;
        if (stem.Length == name.Length)
        {
            extension = "";
        }

        return $"{stem} (Version {number.ToString(CultureInfo.InvariantCulture)}){extension}";
    }

    /// <summary>
    /// "Öffnen" of a version: its bytes as a read-only copy "Name (Version 3).ext" in the cache (<c>&lt;cache&gt;/versions/&lt;item&gt;/</c>; the same version again
    /// is not downloaded twice). Answers the full path to hand to its program. Saving it changes nothing on the server.
    /// </summary>
    public static async Task<string> OpenVersionAsync(DriveItem item, DriveVersion version, CancellationToken ct = default)
    {
        var folder = System.IO.Path.Combine(VersionsFolder(), item.Id.ToString(CultureInfo.InvariantCulture));
        var target = System.IO.Path.Combine(folder, LocalName(VersionFileName(item.Name, version.Number)));
        if (File.Exists(target) && new FileInfo(target).Length == version.Size && await Sha256Async(target, ct).ConfigureAwait(false) == version.Sha256)
        {
            return target;
        }

        Directory.CreateDirectory(folder);
        if (File.Exists(target))
        {
            File.SetAttributes(target, FileAttributes.Normal);
        }

        await SaveAsync(target, (client, stream) => client.DownloadVersionAsync(item.Id, version.Id, stream, null, ct), ct,
            notFound: "Diese Fassung lässt sich nicht laden – liegt die Datei im Papierkorb? Dann erst wiederherstellen.").ConfigureAwait(false);
        File.SetLastWriteTimeUtc(target, (version.ModifiedAt ?? version.CreatedAt).UtcDateTime);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        Log.Info($"Version {version.Number} of {item.Name} opened read-only ({version.Size} bytes)");
        return target;
    }

    /// <summary>"Speichern unter …" of a version.</summary>
    public static async Task SaveVersionAsAsync(DriveItem item, DriveVersion version, string target, CancellationToken ct = default) =>
        await SaveAsync(target, (client, stream) => client.DownloadVersionAsync(item.Id, version.Id, stream, null, ct), ct,
            notFound: "Diese Fassung lässt sich nicht laden – liegt die Datei im Papierkorb? Dann erst wiederherstellen.").ConfigureAwait(false);

    /// <summary>"Wiederherstellen": the version's bytes become a new version (the history stays whole); the current one changes nothing.</summary>
    public static async Task<DriveItem> RestoreVersionAsync(DriveItem item, DriveVersion version, CancellationToken ct = default)
    {
        if (version.IsCurrent)
        {
            throw new BusinessException("Das ist schon die aktuelle Fassung.");
        }

        var restored = await Call(client => client.RestoreVersionAsync(item.Id, version.Id, ct), ct, notFound: "Diese Fassung gibt es nicht mehr.").ConfigureAwait(false);
        Log.Info($"Version {version.Number} of {item.Name} restored as version {restored.Version}");
        Changed();
        return restored;
    }

    /// <summary>The folder of the read-only copies of versions (in the cache of the account).</summary>
    public static string VersionsFolder() => System.IO.Path.Combine(SyncService.CacheFolder(AccountService.Current), AppFiles.VersionsFolderName);

    // ---- this computer ----

    /// <summary>Where the items are on this computer (the folder modes with the engine; else <see cref="LocalPresence.NotHere"/> for all).</summary>
    public static IReadOnlyDictionary<long, LocalState> LocalStates(IReadOnlyList<DriveItem> items) => SyncService.LocalStates(items.Select(i => i.Id).ToList());

    public static LocalState LocalStateOf(DriveItem item) => LocalStates([item]).GetValueOrDefault(item.Id) ?? new LocalState(LocalPresence.NotHere);

    // ---- helpers ----

    /// <summary>Folders first, then by name (as the server lists a folder).</summary>
    private static List<DriveItem> Ordered(IEnumerable<DriveItem> items) =>
        items.OrderBy(i => i.Kind == DriveItemKind.Folder ? 0 : 1).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>A name the server and every computer take (else <see cref="BusinessException"/> at the field <c>name</c>).</summary>
    public static string CheckName(string name)
    {
        var trimmed = SyncPath.Normalize((name ?? "").Trim());
        if (trimmed.Length == 0)
        {
            throw new BusinessException("Bitte einen Namen eingeben.", "name");
        }

        if (NameRules.Problem(trimmed) is { } problem)
        {
            throw new BusinessException(problem, "name");
        }

        return trimmed;
    }

    /// <summary>Something changed on the server: the engine and the cache look at once (the feed brings it anyway).</summary>
    private static void Changed() => SyncService.Kick();

    /// <summary>The client of the account (or of the sample drive of the snapshots).</summary>
    private static DriveClient Client()
    {
        if (SyncService.SampleForSnapshots?.Drive is { } sample)
        {
            return new DriveClient(SampleData.Server, null, SampleData.DeviceName, sample);
        }

        var account = AccountService.Current;
        if (!account.IsSignedIn)
        {
            throw new BusinessException("Nicht angemeldet – bitte erst anmelden.");
        }

        return AccountService.CreateClient(account) ?? throw new BusinessException("Die Anmeldung ist nicht mehr da – bitte neu anmelden.");
    }

    /// <summary>
    /// One request: the answer of the server as a <see cref="BusinessException"/> with its message and field (409 → <paramref name="conflictField"/>, 400 without a field →
    /// <paramref name="fieldOf400"/>, 404 without a field → <paramref name="notFound"/>), no connection → "Keine Verbindung …".
    /// </summary>
    private static async Task<T> Call<T>(Func<DriveClient, Task<T>> request, CancellationToken ct, string? notFound = null, string? conflictField = null, string? fieldOf400 = null)
    {
        using var client = Client();
        try
        {
            return await request(client).ConfigureAwait(false);
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            throw new BusinessException("Die Anmeldung ist abgelaufen – bitte unter Einstellungen › Konto neu anmelden.");
        }
        catch (DriveApiException exception) when (exception.IsNotFound && exception.Field is null && notFound is not null)
        {
            throw new BusinessException(notFound);
        }
        catch (DriveApiException exception) when (exception.Status == HttpStatusCode.Forbidden)
        {
            throw new BusinessException($"Der Server erlaubt das nicht ({exception.Message}).");
        }
        catch (DriveApiException exception)
        {
            var field = exception.Field ?? exception.Status switch
            {
                HttpStatusCode.Conflict => conflictField,
                HttpStatusCode.BadRequest => fieldOf400,
                _ => null,
            };
            throw new BusinessException(exception.Message, field);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException || exception is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new BusinessException($"Keine Verbindung zum Server ({exception.Message}).");
        }
    }

    /// <summary>Bytes of the server into <paramref name="target"/> through <c>target.matdrive-part</c>, then replaced at once.</summary>
    private static Task SaveAsync(string target, Func<DriveClient, Stream, Task<DownloadResult>> download, CancellationToken ct, string? notFound = null) => Call(async client =>
    {
        var full = System.IO.Path.GetFullPath(target);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        var part = full + IgnoreRules.PartSuffix;
        try
        {
            await using (var stream = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await download(client, stream).ConfigureAwait(false);
            }

            if (File.Exists(full) && File.GetAttributes(full).HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(full, FileAttributes.Normal);
            }

            File.Move(part, full, overwrite: true);
        }
        catch (IOException exception) when (exception is not HttpIOException)
        {
            TryDelete(part);
            throw new BusinessException($"„{System.IO.Path.GetFileName(full)}“ ließ sich nicht schreiben: {exception.Message}");
        }
        catch (UnauthorizedAccessException exception)
        {
            TryDelete(part);
            throw new BusinessException($"„{System.IO.Path.GetFileName(full)}“ ließ sich nicht schreiben: {exception.Message}");
        }
        catch
        {
            TryDelete(part);
            throw;
        }

        return true;
    }, ct, notFound);

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    /// <summary>A name the computer can keep: the characters Windows refuses become "_".</summary>
    private static string LocalName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return safe.Length == 0 ? "Datei" : safe;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Info($"{path} could not be deleted: {exception.Message}");
        }
    }
}
