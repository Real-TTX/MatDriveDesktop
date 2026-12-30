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

/// <summary>A file of an upload: its path on this computer, the folders it goes into below the target (from the folders dropped), its size.</summary>
public sealed record UploadEntry(string LocalPath, IReadOnlyList<string> Folders, long Size);

/// <summary>An upload before it starts (<see cref="FilesService.PlanUpload"/>): its files in order, the folders to make (parents first), the bytes.</summary>
public sealed record UploadPlan(IReadOnlyList<UploadEntry> Files, IReadOnlyList<IReadOnlyList<string>> Folders, long TotalBytes);

/// <summary>Where an upload is: file <see cref="FileNumber"/> of <see cref="FileCount"/> (<see cref="CurrentName"/>), bytes sent of all.</summary>
public sealed record UploadProgress(int FileNumber, int FileCount, long BytesDone, long BytesTotal, string CurrentName);

/// <summary>An item an upload made (a file, or a folder of the files dropped) in <see cref="FolderId"/>; <see cref="Renamed"/>: the name was taken, the server gave it a number.</summary>
public sealed record UploadedFile(DriveItem Item, long? FolderId, string LocalName, bool Renamed);

/// <summary>The end of an upload: how many files went up, how many of them got another name, whether it was cancelled.</summary>
public sealed record UploadResult(int Files, int Renamed, bool Cancelled);

/// <summary>What a drag out of the app hands to Explorer / Finder: full paths of files and folders on this computer; <see cref="DownloadedBytes"/> came from the server for it.</summary>
public sealed record ExportResult(IReadOnlyList<string> Paths, long DownloadedBytes);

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
    public static string AddressLabel(ServerKind kind) => kind == ServerKind.MatCloud ? T("E-Mail-Adresse oder Benutzername", "E-mail address or user name") : T("E-Mail-Adresse", "E-mail address");

    /// <summary>The hint under the field of the address.</summary>
    public static string AddressHint(ServerKind kind) => kind == ServerKind.MatCloud
        ? T("Genau so, wie sich die Person an der MatCloud anmeldet – meist ihre E-Mail-Adresse. Sie braucht dort ein Konto.",
            "Exactly as the person signs in to the MatCloud – mostly their e-mail address. They need an account there.")
        : T("Die E-Mail-Adresse ihres Kontos auf diesem MatDrive (Groß- und Kleinschreibung egal). Sie braucht dort ein Konto.",
            "The e-mail address of their account on this MatDrive (upper and lower case don’t matter). They need an account there.");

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
    }, ct, notFound: T("Diesen Ordner gibt es auf dem Server nicht mehr.", "This folder no longer exists on the server."));

    /// <summary>The folder as fetched last in this session (shown at once while it is fetched again), or null.</summary>
    public static FolderView? CachedFolder(long? folderId) => FolderCache.Get(folderId);

    /// <summary>
    /// A folder fetched from the server with where its items are on this computer – both off the UI thread, in one step – and kept in <see cref="FolderCache"/>.
    /// </summary>
    public static async Task<FolderView> LoadFolderAsync(long? folderId, CancellationToken ct = default)
    {
        var listing = await ListAsync(folderId, ct).ConfigureAwait(false);
        var states = await Task.Run(() => LocalStates(listing.Items), ct).ConfigureAwait(false);
        var view = new FolderView(listing, states, IsComplete: true, AppClock.UtcNow);
        FolderCache.Put(folderId, view);
        return view;
    }

    /// <summary>How many subfolders of the folder shown are prefetched.</summary>
    public const int PrefetchFolders = 40;

    /// <summary>
    /// Prefetches the first page of each subfolder of the folder shown (at most <see cref="PrefetchFolders"/>, one after another, skipping folders fetched in the last
    /// minute), so that opening one shows its items at once. Errors are ignored (it is only a head start); <paramref name="ct"/> stops it when the folder changes.
    /// </summary>
    public static async Task<int> PrefetchAsync(IReadOnlyList<DriveItem> items, IReadOnlyList<DriveCrumb> path, CancellationToken ct = default)
    {
        var fetched = 0;
        foreach (var folder in items.Where(i => i.Kind == DriveItemKind.Folder && !i.IsTrashed).Take(PrefetchFolders))
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (FolderCache.IsFresh(folder.Id, TimeSpan.FromMinutes(1)))
            {
                continue;
            }

            try
            {
                var page = await Call(client => client.ListFolderAsync(folder.Id, 0, DriveContract.MaxPageSize, ct), ct).ConfigureAwait(false);
                var children = FileListRules.FoldersFirst(page.Items.Where(i => !i.IsTrashed));
                var states = LocalStates(children);
                var listing = new FolderListing(folder, [.. path, new DriveCrumb(folder.Id, folder.Name)], children);
                FolderCache.Put(folder.Id, new FolderView(listing, states, IsComplete: page.Items.Count >= page.Total, AppClock.UtcNow));
                fetched++;
            }
            catch (Exception exception) when (exception is BusinessException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        return fetched;
    }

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
        Call(client => client.GetItemAsync(id, ct), ct, notFound: T("Dieses Element gibt es auf dem Server nicht mehr.", "This item no longer exists on the server."));

    // ---- changes ----

    /// <summary>"Neuer Ordner" in <paramref name="parentId"/> (null: the top).</summary>
    public static async Task<DriveItem> CreateFolderAsync(long? parentId, string name, CancellationToken ct = default)
    {
        var checkedName = CheckName(name);
        var folder = await Call(client => client.CreateFolderAsync(parentId, checkedName, ct), ct, conflictField: "name").ConfigureAwait(false);
        FolderCache.Upsert(parentId, folder);
        Changed(parentId);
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
        FolderCache.Upsert(item.ParentId, renamed);
        if (renamed.Kind == DriveItemKind.Folder)
        {
            FolderCache.Remove(renamed.Id); // the path above its list changed
        }

        Changed(item.ParentId);
        return renamed;
    }

    /// <summary>"Verschieben …" into <paramref name="targetFolderId"/> (null: the top). Items already there stay; a folder never goes into itself. Answers how many moved.</summary>
    public static async Task<int> MoveAsync(IReadOnlyList<DriveItem> items, long? targetFolderId, IReadOnlyList<DriveCrumb>? targetPath = null, CancellationToken ct = default)
    {
        if (targetFolderId is { } target && (items.Any(i => i.Id == target) || targetPath?.Any(c => items.Any(i => i.Kind == DriveItemKind.Folder && i.Id == c.Id)) == true))
        {
            throw new BusinessException(T("Ein Ordner lässt sich nicht in sich selbst verschieben.", "A folder can’t be moved into itself."));
        }

        var moved = 0;
        try
        {
            foreach (var item in items.Where(i => i.ParentId != targetFolderId))
            {
                await Call(client => client.MoveAsync(item.Id, targetFolderId, ct), ct, notFound: F("„{0}“ gibt es nicht mehr – oder der Zielordner fehlt.", "“{0}” no longer exists – or the target folder is missing.", item.Name))
                    .ConfigureAwait(false);
                moved++;
            }
        }
        finally
        {
            foreach (var folder in items.Where(i => i.Kind == DriveItemKind.Folder))
            {
                FolderCache.Remove(folder.Id); // the path above its list changed
            }

            Changed([.. items.Select(i => i.ParentId), targetFolderId]);
        }

        return moved;
    }

    /// <summary>
    /// "Rückgängig" of a move into <paramref name="movedTo"/>: every item back into the folder it came from (<see cref="DriveItem.ParentId"/> of <paramref name="before"/>,
    /// the items as they were before the move).
    /// </summary>
    public static async Task<int> MoveBackAsync(IReadOnlyList<DriveItem> before, long? movedTo, CancellationToken ct = default)
    {
        var moved = 0;
        foreach (var group in before.Where(i => i.ParentId != movedTo).GroupBy(i => i.ParentId))
        {
            var items = group.Select(i => i with { ParentId = movedTo }).ToList();
            moved += await MoveAsync(items, group.Key, null, ct).ConfigureAwait(false);
        }

        return moved;
    }

    /// <summary>
    /// A copy of each item in <paramref name="targetFolderId"/> (null: the top; Strg/⌥ while dragging): it keeps its name there, a taken name gets a number, a copy in
    /// its own folder is "Kopie von …"; a folder with everything in it, never into itself or below it. Answers the copies.
    /// </summary>
    public static async Task<IReadOnlyList<DriveItem>> CopyAsync(IReadOnlyList<DriveItem> items, long? targetFolderId, IReadOnlyList<DriveCrumb> targetPath, CancellationToken ct = default)
    {
        if (FileListRules.DropProblem(items, targetFolderId, targetPath) is { } problem)
        {
            throw new BusinessException(problem.Replace(T("verschieben", "moved"), T("kopieren", "copied"), StringComparison.Ordinal));
        }

        var copies = new List<DriveItem>();
        try
        {
            foreach (var item in items)
            {
                copies.Add(await Call(client => client.CopyAsync(item.Id, targetFolderId, null, ct), ct, notFound: F("„{0}“ gibt es nicht mehr – oder der Zielordner fehlt.", "“{0}” no longer exists – or the target folder is missing.", item.Name))
                    .ConfigureAwait(false));
            }
        }
        finally
        {
            Changed(targetFolderId);
        }

        return copies;
    }

    /// <summary>Why the dragged items cannot be dropped into that folder (null: they can) – see <see cref="FileListRules.DropProblem"/>.</summary>
    public static string? DropProblem(IReadOnlyList<DriveItem> items, long? targetFolderId, IReadOnlyList<DriveCrumb> targetPath) =>
        FileListRules.DropProblem(items, targetFolderId, targetPath);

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
        try
        {
            foreach (var item in items)
            {
                await Call(client => client.TrashAsync(item.Id, ct), ct).ConfigureAwait(false);
                if (item.Kind == DriveItemKind.Folder)
                {
                    FolderCache.Remove(item.Id);
                }
            }
        }
        finally
        {
            Changed([.. items.Select(i => i.ParentId)]);
        }
    }

    /// <summary>"Wiederherstellen" from the trash (back into its folder, or to the top when that is gone).</summary>
    public static async Task RestoreAsync(IReadOnlyList<DriveItem> items, CancellationToken ct = default)
    {
        try
        {
            foreach (var item in items)
            {
                await Call(client => client.RestoreAsync(item.Id, ct), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            FolderCache.InvalidateAll(); // back into its folder, or to the top when that is gone
            Changed();
        }
    }

    /// <summary>"Endgültig löschen" – only items in the trash (the UI asked before: there is no way back).</summary>
    public static async Task DeleteForeverAsync(IReadOnlyList<DriveItem> items, CancellationToken ct = default)
    {
        if (items.Any(i => !i.IsTrashed))
        {
            throw new BusinessException(T("Endgültig gelöscht wird nur, was im Papierkorb liegt.", "Only what is in the trash can be deleted permanently."));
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
    public static async Task<int> UploadAsync(IReadOnlyList<string> paths, long? folderId, CancellationToken ct = default) =>
        (await UploadAsync(PlanUpload(paths), folderId, null, null, ct).ConfigureAwait(false)).Files;

    /// <summary>
    /// What an upload of <paramref name="paths"/> (files and folders of this computer) means: every file with the folders it goes into (relative to the target), in
    /// order, ignored names left out (<see cref="IgnoreRules"/>), and the bytes – so the page can say "Datei 3 von 120" before the first byte.
    /// </summary>
    public static UploadPlan PlanUpload(IReadOnlyList<string> paths)
    {
        var files = new List<UploadEntry>();
        var folders = new List<IReadOnlyList<string>>();
        foreach (var path in paths)
        {
            Add(path, []);
        }

        return new UploadPlan(files, folders, files.Sum(f => f.Size));

        void Add(string path, IReadOnlyList<string> above)
        {
            if (File.Exists(path))
            {
                files.Add(new UploadEntry(path, above, new FileInfo(path).Length));
                return;
            }

            if (!Directory.Exists(path))
            {
                throw new BusinessException(F("„{0}“ gibt es nicht.", "“{0}” doesn’t exist.", System.IO.Path.GetFileName(path)));
            }

            var name = SyncPath.Normalize(System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)));
            if (IgnoreRules.IsIgnored(name))
            {
                return;
            }

            IReadOnlyList<string> folder = [.. above, name];
            folders.Add(folder);
            foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
            {
                if (!IgnoreRules.IsIgnored(SyncPath.Normalize(System.IO.Path.GetFileName(child))))
                {
                    Add(child, folder);
                }
            }
        }
    }

    /// <summary>
    /// Runs an upload plan into <paramref name="folderId"/> (null: the top): the folders first (a folder that is there takes the files), then file by file –
    /// <paramref name="progress"/> says which file and how many bytes, <paramref name="uploaded"/> gets each new item as it is there (the page shows it at once), a
    /// taken name gets a number (said in Aktivität). Cancelled (<paramref name="ct"/>): what is up stays, the rest is not sent – <see cref="UploadResult.Cancelled"/>.
    /// </summary>
    public static async Task<UploadResult> UploadAsync(UploadPlan plan, long? folderId, IProgress<UploadProgress>? progress, Action<UploadedFile>? uploaded, CancellationToken ct = default)
    {
        var files = SyncService.Files ?? throw new BusinessException(T("Hochladen geht, sobald MatDrive angemeldet und eingerichtet ist.", "Uploading works once MatDrive is signed in and set up."));
        var folderIds = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase) { [""] = folderId };
        var touched = new HashSet<long?> { folderId };
        var done = 0;
        var renamed = 0;
        long bytesBefore = 0;
        try
        {
            foreach (var folder in plan.Folders)
            {
                ct.ThrowIfCancellationRequested();
                var key = string.Join('/', folder);
                var parent = folderIds[string.Join('/', folder.Take(folder.Count - 1))];
                var name = folder[^1];
                var existing = (await ListAsync(parent, ct).ConfigureAwait(false)).Items
                    .FirstOrDefault(i => i.Kind == DriveItemKind.Folder && string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
                var made = existing ?? await Call(client => client.CreateFolderAsync(parent, CheckName(name), ct), ct).ConfigureAwait(false);
                folderIds[key] = made.Id;
                touched.Add(parent);
                if (existing is null)
                {
                    FolderCache.Upsert(parent, made);
                    uploaded?.Invoke(new UploadedFile(made, parent, name, Renamed: false));
                }
            }

            for (var index = 0; index < plan.Files.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = plan.Files[index];
                var target = folderIds[string.Join('/', entry.Folders)];
                var name = System.IO.Path.GetFileName(entry.LocalPath);
                var before = bytesBefore;
                var number = index + 1;
                progress?.Report(new UploadProgress(number, plan.Files.Count, before, plan.TotalBytes, name));
                var bytes = progress is null ? null : new InlineProgress<long>(sent => progress.Report(new UploadProgress(number, plan.Files.Count, before + Math.Min(sent, entry.Size), plan.TotalBytes, name)));
                var item = await files.UploadNewAsync(entry.LocalPath, target, ct, bytes).ConfigureAwait(false);
                bytesBefore += entry.Size;
                done++;
                var wasRenamed = !string.Equals(item.Name, SyncPath.Normalize(name), StringComparison.Ordinal);
                renamed += wasRenamed ? 1 : 0;
                FolderCache.Upsert(target, item);
                uploaded?.Invoke(new UploadedFile(item, target, name, wasRenamed));
            }

            progress?.Report(new UploadProgress(plan.Files.Count, plan.Files.Count, plan.TotalBytes, plan.TotalBytes, ""));
            return new UploadResult(done, renamed, Cancelled: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Log.Info($"Upload cancelled after {done} of {plan.Files.Count} files");
            return new UploadResult(done, renamed, Cancelled: true);
        }
        catch (BusinessException exception) when (ct.IsCancellationRequested && exception.Message.StartsWith(T("Keine Verbindung", "No connection"), StringComparison.Ordinal))
        {
            return new UploadResult(done, renamed, Cancelled: true);
        }
        finally
        {
            Changed([.. touched]);
        }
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
            throw new BusinessException(T("Ein Ordner wird auf der Seite geöffnet, nicht in einem Programm.", "A folder opens on the page, not in a program."));
        }

        if (item.IsTrashed)
        {
            throw new BusinessException(T("Was im Papierkorb liegt, lässt sich erst nach dem Wiederherstellen öffnen.", "What is in the trash can only be opened after restoring it."));
        }

        if (LocalStateOf(item) is { Presence: LocalPresence.Here or LocalPresence.OnlineOnly, FullPath: { } local } && File.Exists(local))
        {
            return new OpenResult(local, IsLocal: true, IsOffline: false);
        }

        var files = SyncService.Files ?? throw new BusinessException(T("Öffnen geht, sobald MatDrive angemeldet und eingerichtet ist.", "Opening works once MatDrive is signed in and set up."));
        var opened = await files.OpenAsync(item, ct).ConfigureAwait(false);
        return new OpenResult(opened.Path, IsLocal: false, opened.IsOffline);
    }

    /// <summary>"Herunterladen …": the current version of a file into <paramref name="target"/> (through a part file, replaced at once).</summary>
    public static async Task DownloadAsync(DriveItem item, string target, CancellationToken ct = default)
    {
        if (item.Kind != DriveItemKind.File)
        {
            throw new BusinessException(T("Herunterladen geht für Dateien – einen Ordner holt „Auswahl“ (oder der Browser als ZIP).",
                "Download works for files – a folder comes through “Selection” (or the browser as a ZIP)."));
        }

        await SaveAsync(target, (client, stream) => client.DownloadAsync(item.Id, stream, 0, null, ct), ct).ConfigureAwait(false);
        Log.Info($"Saved {item.Name} ({item.Size} bytes) as {target}");
    }

    /// <summary>The most bytes a drag out of the app downloads before the drag starts (more: "Herunterladen …").</summary>
    public const long ExportLimitBytes = 200L * 1024 * 1024;

    /// <summary>Tests: another limit of a drag out (null: <see cref="ExportLimitBytes"/>).</summary>
    internal static long? ExportLimitForTests { get; set; }

    private static long ExportLimit => ExportLimitForTests ?? ExportLimitBytes;

    /// <summary>The most folders a drag out lists and downloads (each one is a request before the drag can start).</summary>
    private const int ExportMaxFolders = 300;

    /// <summary>The folder of the copies handed to a drag out of the app (folders downloaded for it; beside the caches of the accounts, never watched).</summary>
    public static string ExportFolder() => System.IO.Path.Combine(AppPaths.CacheDirectory, "export");

    /// <summary>
    /// A drag of rows out of the app (to Explorer, Finder, the desktop): the items as files on this computer. In the folder modes an item that is here is its file
    /// or folder in the synced folder; else a file is the copy of the cache (<see cref="AppFiles.OpenAsync(DriveItem, CancellationToken)"/>, downloaded unless the
    /// cache has that version) and a folder is downloaded with everything in it into a fresh folder below <see cref="ExportFolder"/>. More than
    /// <see cref="ExportLimitBytes"/> to download → a <see cref="BusinessException"/> (nothing is downloaded); <paramref name="progress"/> counts the bytes downloaded.
    /// </summary>
    public static async Task<ExportResult> PrepareExportAsync(IReadOnlyList<DriveItem> items, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        if (items.Count == 0)
        {
            throw new BusinessException(T("Nichts ausgewählt.", "Nothing selected."));
        }

        if (items.Any(i => i.IsTrashed))
        {
            throw new BusinessException(T("Was im Papierkorb liegt, lässt sich erst nach dem Wiederherstellen herausziehen.", "What is in the trash can only be dragged out after restoring it."));
        }

        var cache = SyncService.SampleForSnapshots?.Drive is null ? SyncService.Files : null;
        var states = LocalStates(items);
        var paths = new string?[items.Count];
        var files = new List<(int Index, DriveItem File)>();          // top-level files through the cache
        var folders = new List<(int Index, DriveItem Folder, List<(DriveItem File, string Relative)> Files, List<string> Dirs)>();
        long needed = 0;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (states.GetValueOrDefault(item.Id) is { Presence: LocalPresence.Here, FullPath: { } local } && (File.Exists(local) || Directory.Exists(local)))
            {
                paths[index] = local;
                continue;
            }

            if (item.Kind == DriveItemKind.File)
            {
                files.Add((index, item));
                needed += cache?.IsCached(item) == true ? 0 : item.Size;
            }
            else
            {
                var content = new List<(DriveItem, string)>();
                var dirs = new List<string>();
                needed = await CollectAsync(item.Id, LocalName(item.Name), content, dirs, needed, ct).ConfigureAwait(false);
                folders.Add((index, item, content, dirs));
            }

            if (needed > ExportLimit)
            {
                throw TooLarge();
            }
        }

        long downloaded = 0;
        foreach (var (index, file) in files)
        {
            if (cache is not null)
            {
                var wasCached = cache.IsCached(file);
                paths[index] = (await cache.OpenAsync(file, ct).ConfigureAwait(false)).Path;
                downloaded += wasCached ? 0 : file.Size;
            }
            else
            {
                var target = System.IO.Path.Combine(NewExportFolder(), LocalName(file.Name));
                await DownloadAsync(file, target, ct).ConfigureAwait(false);
                paths[index] = target;
                downloaded += file.Size;
            }

            progress?.Report(downloaded);
        }

        foreach (var (index, folder, content, dirs) in folders)
        {
            var root = NewExportFolder();
            foreach (var dir in dirs)
            {
                Directory.CreateDirectory(System.IO.Path.Combine(root, dir));
            }

            foreach (var (file, relative) in content)
            {
                await DownloadAsync(file, System.IO.Path.Combine(root, relative), ct).ConfigureAwait(false);
                downloaded += file.Size;
                progress?.Report(downloaded);
            }

            paths[index] = System.IO.Path.Combine(root, LocalName(folder.Name));
        }

        Log.Info($"A drag out of the app: {items.Count} items, {downloaded} bytes downloaded for it");
        return new ExportResult(paths.OfType<string>().ToList(), downloaded);

        static BusinessException TooLarge() => new(F("Zum Herausziehen zu groß (mehr als {0} MB, die erst geladen werden müssten) – nutze „Herunterladen …“ oder „Auswahl“.",
            "Too large to drag out (more than {0} MB that would have to be downloaded first) – use “Download …” or “Selection”.", ExportLimit / 1024 / 1024));

        async Task<long> CollectAsync(long folderId, string relative, List<(DriveItem, string)> content, List<string> dirs, long total, CancellationToken token)
        {
            dirs.Add(relative);
            if (dirs.Count > ExportMaxFolders)
            {
                throw TooLarge(); // a deep tree: "Herunterladen" / "Auswahl" are the better way
            }

            foreach (var child in (await ListAsync(folderId, token).ConfigureAwait(false)).Items)
            {
                var path = System.IO.Path.Combine(relative, LocalName(child.Name));
                if (child.Kind == DriveItemKind.Folder)
                {
                    total = await CollectAsync(child.Id, path, content, dirs, total, token).ConfigureAwait(false);
                }
                else
                {
                    content.Add((child, path));
                    total += child.Size;
                }

                if (total > ExportLimit)
                {
                    throw TooLarge();
                }
            }

            return total;
        }
    }

    /// <summary>Reports where it happens (the upload's bytes keep their order; the page's own <see cref="Progress{T}"/> brings them to the UI thread).</summary>
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>A fresh folder below <see cref="ExportFolder"/>; folders of earlier drags older than a day go.</summary>
    private static string NewExportFolder()
    {
        var root = ExportFolder();
        if (Directory.Exists(root))
        {
            foreach (var old in Directory.EnumerateDirectories(root).Where(d => Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)))
            {
                try
                {
                    Directory.Delete(old, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Log.Info($"{old} could not be removed: {exception.Message}");
                }
            }
        }

        var folder = System.IO.Path.Combine(root, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(folder);
        return folder;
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

    private static string NotShareable => T("Freigeben lassen sich nur eigene Dateien und Ordner, die nicht im Papierkorb liegen.",
        "Only your own files and folders that aren’t in the trash can be shared.");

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
            throw new BusinessException(F("Das Passwort braucht mindestens {0} Zeichen.", "The password needs at least {0} characters.", MinPasswordLength), "password");
        }

        DateTimeOffset? expires = null;
        if (options.ExpiresOn is { } day)
        {
            if (day.Date < today.Date)
            {
                throw new BusinessException(T("Der Tag liegt in der Vergangenheit.", "The day is in the past."), "expiresAt");
            }

            var end = DateTime.SpecifyKind(day.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Local);
            expires = new DateTimeOffset(end).ToUniversalTime();
        }

        if (options.AllowUpload && !isFolder)
        {
            throw new BusinessException(T("Hochladen über den Link geht nur bei Ordnern.", "Uploads through the link only work for folders."), "allowUpload");
        }

        var note = string.IsNullOrWhiteSpace(options.Note) ? null : options.Note.Trim();
        if (note is { Length: > MaxNoteLength })
        {
            throw new BusinessException(F("Die Notiz darf höchstens {0} Zeichen haben.", "The note can have at most {0} characters.", MaxNoteLength), "note");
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
        return Call(client => client.ChangeLinkAsync(item.Id, link.Id, request, ct), ct, notFound: T("Diesen Link gibt es nicht mehr.", "This link no longer exists."));
    }

    /// <summary>The link goes – its address stops working at once.</summary>
    public static Task DeleteLinkAsync(DriveItem item, DriveLink link, CancellationToken ct = default) => Call(async client =>
    {
        await client.DeleteLinkAsync(item.Id, link.Id, ct).ConfigureAwait(false);
        Log.Info($"A link of item {item.Id} was deleted");
        return true;
    }, ct, notFound: T("Diesen Link gibt es nicht mehr.", "This link no longer exists."));

    /// <summary>Shares the item with the account of exactly that address (MatCloud: sign-in name) – see <see cref="AddressLabel"/>.</summary>
    public static Task<DriveSharePerson> AddPersonAsync(DriveItem item, string address, DriveShareRole role, CancellationToken ct = default)
    {
        var email = (address ?? "").Trim();
        if (email.Length == 0)
        {
            throw new BusinessException(ServerKind == ServerKind.MatCloud
                ? T("Bitte die E-Mail-Adresse oder den Benutzernamen eingeben.", "Please enter the e-mail address or user name.")
                : T("Bitte die E-Mail-Adresse eingeben.", "Please enter the e-mail address."), "email");
        }

        if (!Enum.IsDefined(role))
        {
            throw new BusinessException(T("Diese Rolle gibt es nicht.", "This role doesn’t exist."), "role");
        }

        return Call(client => client.ShareWithAsync(item.Id, new DriveShareRequest(email, role), ct), ct, conflictField: "email", fieldOf400: "email");
    }

    public static Task<DriveSharePerson> ChangeRoleAsync(DriveItem item, DriveSharePerson person, DriveShareRole role, CancellationToken ct = default) =>
        Call(client => client.ChangeShareAsync(item.Id, person.Id, role, ct), ct, notFound: T("Mit dieser Person ist das Element nicht mehr geteilt.", "The item is no longer shared with this person."));

    /// <summary>The sharing with the person ends (the item leaves "Geteilt mit mir" of that person).</summary>
    public static Task RemovePersonAsync(DriveItem item, DriveSharePerson person, CancellationToken ct = default) => Call(async client =>
    {
        await client.RemoveShareAsync(item.Id, person.Id, ct).ConfigureAwait(false);
        return true;
    }, ct, notFound: T("Mit dieser Person ist das Element nicht mehr geteilt.", "The item is no longer shared with this person."));

    // ---- versions ----

    /// <summary>The versions of a file, newest first (never cached: the server thins old ones out).</summary>
    public static async Task<IReadOnlyList<DriveVersion>> VersionsAsync(long itemId, CancellationToken ct = default) =>
        (await Call(client => client.GetVersionsAsync(itemId, ct), ct, notFound: T("Diese Datei gibt es auf dem Server nicht mehr.", "This file no longer exists on the server.")).ConfigureAwait(false)).Versions;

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
            notFound: T("Diese Fassung lässt sich nicht laden – liegt die Datei im Papierkorb? Dann erst wiederherstellen.",
                "This version can’t be loaded – is the file in the trash? Then restore it first.")).ConfigureAwait(false);
        File.SetLastWriteTimeUtc(target, (version.ModifiedAt ?? version.CreatedAt).UtcDateTime);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        Log.Info($"Version {version.Number} of {item.Name} opened read-only ({version.Size} bytes)");
        return target;
    }

    /// <summary>"Speichern unter …" of a version.</summary>
    public static async Task SaveVersionAsAsync(DriveItem item, DriveVersion version, string target, CancellationToken ct = default) =>
        await SaveAsync(target, (client, stream) => client.DownloadVersionAsync(item.Id, version.Id, stream, null, ct), ct,
            notFound: T("Diese Fassung lässt sich nicht laden – liegt die Datei im Papierkorb? Dann erst wiederherstellen.",
                "This version can’t be loaded – is the file in the trash? Then restore it first.")).ConfigureAwait(false);

    /// <summary>"Wiederherstellen": the version's bytes become a new version (the history stays whole); the current one changes nothing.</summary>
    public static async Task<DriveItem> RestoreVersionAsync(DriveItem item, DriveVersion version, CancellationToken ct = default)
    {
        if (version.IsCurrent)
        {
            throw new BusinessException(T("Das ist schon die aktuelle Fassung.", "This is already the current version."));
        }

        var restored = await Call(client => client.RestoreVersionAsync(item.Id, version.Id, ct), ct, notFound: T("Diese Fassung gibt es nicht mehr.", "This version no longer exists.")).ConfigureAwait(false);
        Log.Info($"Version {version.Number} of {item.Name} restored as version {restored.Version}");
        Changed(item.ParentId);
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
            throw new BusinessException(T("Bitte einen Namen eingeben.", "Please enter a name."), "name");
        }

        if (NameRules.Problem(trimmed) is { } problem)
        {
            throw new BusinessException(problem, "name");
        }

        return trimmed;
    }

    /// <summary>Something changed on the server: the listings of these folders are fetched again, the engine and the cache look at once (the feed brings it anyway).</summary>
    private static void Changed(params long?[] folders)
    {
        FolderCache.Invalidate(folders);
        SyncService.Kick();
    }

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
            throw new BusinessException(T("Nicht angemeldet – bitte erst anmelden.", "Not signed in – please sign in first."));
        }

        return AccountService.CreateClient(account) ?? throw new BusinessException(AccountService.IsLocked(account) ? AccountService.KeyringLocked : T("Die Anmeldung ist nicht mehr da – bitte neu anmelden.", "The sign-in is gone – please sign in again."));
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
            throw new BusinessException(CoreLanguage.T("Die Anmeldung ist abgelaufen – bitte unter Einstellungen › Konto neu anmelden.",
                "The sign-in has expired – please sign in again under Settings › Account."));
        }
        catch (DriveApiException exception) when (exception.IsNotFound && exception.Field is null && notFound is not null)
        {
            throw new BusinessException(notFound);
        }
        catch (DriveApiException exception) when (exception.Status == HttpStatusCode.Forbidden)
        {
            throw new BusinessException(CoreLanguage.F("Der Server erlaubt das nicht ({0}).", "The server doesn’t allow that ({0}).", exception.Message));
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
            throw new BusinessException(CoreLanguage.F("Keine Verbindung zum Server ({0}).", "No connection to the server ({0}).", exception.Message));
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
            throw new BusinessException(F("„{0}“ ließ sich nicht schreiben: {1}", "“{0}” couldn’t be written: {1}", System.IO.Path.GetFileName(full), exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            TryDelete(part);
            throw new BusinessException(F("„{0}“ ließ sich nicht schreiben: {1}", "“{0}” couldn’t be written: {1}", System.IO.Path.GetFileName(full), exception.Message));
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
