using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What <see cref="AppFiles"/> needs besides the server. The defaults are those of the app; tests make the waits short.</summary>
public sealed record AppFilesOptions
{
    /// <summary>The cache of the account: <c>&lt;data&gt;/cache/&lt;account key&gt;</c>.</summary>
    public required string CacheFolder { get; init; }

    /// <summary>The name of this computer (in the names of conflict copies).</summary>
    public required string DeviceName { get; init; }

    /// <summary>The most the cache may hold (asked at every clean-up); files with changes not uploaded yet never go.</summary>
    public Func<long> MaxCacheBytes { get; init; } = () => 5L << 30;

    /// <summary>A file written less than this ago waits (the editor may still be writing it).</summary>
    public TimeSpan StableFor { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the watcher waits after the last change before it looks.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>A look at every opened file without a reason (watchers miss events).</summary>
    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the space of the account is asked.</summary>
    public TimeSpan QuotaInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A file opened less than this ago is never removed by the clean-up (it may still be open in its program).</summary>
    public TimeSpan KeepRecentlyOpened { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Files up to this size go up in one request; larger ones in pieces.</summary>
    public long SimpleUploadLimit { get; init; } = DriveContract.MaxSimpleUploadBytes;

    /// <summary>The size of a piece when the server names none.</summary>
    public int ChunkSize { get; init; } = DriveContract.ChunkBytes;
}

/// <summary>Where a file of the cache stands.</summary>
public enum CachedFileState
{
    /// <summary>The same bytes as the version on the server it came from (or went up as).</summary>
    InSync,

    /// <summary>Saved here; going up as soon as the file is stable and the server can be reached.</summary>
    Changed,

    /// <summary>The upload failed (no space, refused): it is tried again, the file stays.</summary>
    Error,
}

/// <summary>
/// A file of the cache: <see cref="Path"/> (relative to the cache folder, '/'), the item on the server it belongs to (<see cref="ItemId"/> – after a conflict the
/// copy with the person's version), the version it came from (<see cref="ETag"/>, <see cref="Sha256"/>; null for a file found without its version) and what the file
/// looked like then (<see cref="Size"/>, <see cref="LocalTicks"/> = the last write time in UTC ticks).
/// </summary>
public sealed record CachedFile(
    string Path,
    long ItemId,
    long? ParentId,
    string Name,
    string? ETag,
    string? Sha256,
    long Size,
    long LocalTicks,
    DateTimeOffset LastOpened,
    CachedFileState State = CachedFileState.InSync,
    string? Message = null);

/// <summary>A file opened from the app: the full <see cref="Path"/> to hand to its program; <see cref="IsOffline"/> = the server was not reachable, the copy is the last one.</summary>
public sealed record OpenedFile(string Path, long ItemId, bool FromCache, bool IsOffline);

/// <summary>
/// The files of the drive used without a sync folder ("Nur in der App", and the "Dateien" page in every mode): <see cref="ListAsync"/> a folder of the server,
/// <see cref="OpenAsync(long, CancellationToken)"/> a file = download it (a range resumes a broken download of the same version; the SHA-256 is checked) into the
/// cache <c>&lt;data&gt;/cache/&lt;account&gt;/&lt;item id&gt;/&lt;name&gt;</c> and hand back its path (the copy there is used again when the server still has that version;
/// offline the last copy); a watcher on the cache uploads what a program saved there with <c>If-Match</c> of the version it came from – the server changed
/// meanwhile (412) → the person's version goes up as a conflict copy next to the original (<c>Name (Konflikt von PC 2026-12-15 1030).ext</c>) and the file
/// follows the copy from then on; the original is gone (404) → it goes up again under its name. Never loses an edit: a changed file is never removed, an upload that
/// fails waits and is tried again. The cache keeps at most <see cref="AppFilesOptions.MaxCacheBytes"/> (<see cref="Cleanup"/>: the files opened longest ago first,
/// never one with a change, never one opened just now). <see cref="UploadNewAsync"/> puts a file of the computer into a folder of the server. One object per
/// account (the app holds it through <see cref="SyncService.Files"/>); <see cref="SyncOnceAsync"/> is the look the loop makes, tests call it directly.
/// </summary>
public sealed class AppFiles : IAsyncDisposable
{
    private const string IndexName = "index.json";
    private const int ActivityKept = 200;

    private static readonly JsonSerializerOptions IndexJson = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private readonly DriveClient _client;
    private readonly AppFilesOptions _options;
    private readonly object _gate = new();
    private readonly object _indexGate = new();
    private readonly Dictionary<string, CachedFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ActivityEntry> _activity = [];
    private readonly SemaphoreSlim _trigger = new(0);
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Timer _debounce;
    private readonly Dictionary<string, TransferProgress> _transfers = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private Task? _loop;
    private SyncStatus _status = new(SyncState.UpToDate, IdleMessage);
    private DriveQuota? _quota;
    private DateTimeOffset _quotaAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastContact;
    private bool _offline;

    /// <summary>The state while nothing waits: there is no folder that is synced.</summary>
    public static string IdleMessage => T("Nur in der App – nichts wird abgeglichen", "Only in the app – nothing is synced");

    public AppFiles(DriveClient client, AppFilesOptions options)
    {
        _client = client;
        _options = options;
        CacheFolder = Path.GetFullPath(options.CacheFolder);
        Directory.CreateDirectory(CacheFolder);
        _debounce = new Timer(_ => Kick(), null, Timeout.Infinite, Timeout.Infinite);
        LoadIndex();
    }

    /// <summary>Raised when <see cref="Status"/> changes (any thread).</summary>
    public event EventHandler<SyncStatus>? StatusChanged;

    /// <summary>A new line of "Aktivität" (any thread).</summary>
    public event EventHandler<ActivityEntry>? ActivityAdded;

    /// <summary>A fresh request confirmed the 401: the sign-in expired.</summary>
    public event EventHandler? SignedOut;

    /// <summary>The cache of the account (full path).</summary>
    public string CacheFolder { get; }

    /// <summary>The state of the cache: <see cref="IdleMessage"/>, uploads on their way, offline with changes waiting, an error – with the space of the account.</summary>
    public SyncStatus Status => _status;

    /// <summary>The newest lines first.</summary>
    public IReadOnlyList<ActivityEntry> Activity
    {
        get
        {
            lock (_gate)
            {
                return _activity.AsEnumerable().Reverse().ToList();
            }
        }
    }

    /// <summary>The files in the cache, the most recently opened first.</summary>
    public IReadOnlyList<CachedFile> Files
    {
        get
        {
            lock (_gate)
            {
                return _files.Values.OrderByDescending(f => f.LastOpened).ToList();
            }
        }
    }

    /// <summary>The bytes the cache holds (the files known to it).</summary>
    public long CacheBytes
    {
        get
        {
            lock (_gate)
            {
                return _files.Values.Sum(f => f.Size);
            }
        }
    }

    /// <summary>Files saved here that are not on the server yet.</summary>
    public int PendingChanges
    {
        get
        {
            lock (_gate)
            {
                return _files.Values.Count(f => f.State != CachedFileState.InSync);
            }
        }
    }

    /// <summary>The full path of a file of the cache.</summary>
    public string FullPath(CachedFile file) => Path.Combine(CacheFolder, file.Path.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Starts the watcher on the cache and the loop (a look after every change, every <see cref="AppFilesOptions.ScanInterval"/> anyway).</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        try
        {
            _watcher = new FileSystemWatcher(CacheFolder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Changed += OnChanged;
            _watcher.Created += OnChanged;
            _watcher.Renamed += OnChanged;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or PlatformNotSupportedException)
        {
            Log.Warning($"The cache cannot be watched ({exception.Message}): it is looked at every {_options.ScanInterval.TotalSeconds:0} s");
        }

        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>A look now (a file saved, the network is back, "Jetzt abgleichen").</summary>
    public void Kick()
    {
        if (_trigger.CurrentCount == 0)
        {
            _trigger.Release();
        }
    }

    // ---- the server's folders ----

    /// <summary>Every item of a folder of the server (null: the top of My Drive), folders first – all pages.</summary>
    public async Task<IReadOnlyList<DriveItem>> ListAsync(long? folderId, CancellationToken ct)
    {
        var items = new List<DriveItem>();
        for (var offset = 0; ;)
        {
            var listing = await Call(() => _client.ListFolderAsync(folderId, offset, DriveContract.MaxPageSize, ct), ct).ConfigureAwait(false);
            items.AddRange(listing.Items.Where(i => !i.IsTrashed));
            offset += listing.Items.Count;
            if (listing.Items.Count == 0 || offset >= listing.Total)
            {
                return items;
            }
        }
    }

    // ---- opening ----

    /// <summary>
    /// The file <paramref name="itemId"/> of the server as a file on this computer, to hand to its program: the copy in the cache when the server still has its version
    /// (or it was changed here and waits to go up), else downloaded (resumed when a part of the same version is there). Offline: the copy in the cache with
    /// <see cref="OpenedFile.IsOffline"/>, or a <see cref="BusinessException"/> when there is none.
    /// </summary>
    public async Task<OpenedFile> OpenAsync(long itemId, CancellationToken ct)
    {
        var cached = FindByItem(itemId);
        DriveItem item;
        try
        {
            item = await Call(() => _client.GetItemAsync(itemId, ct), ct).ConfigureAwait(false);
        }
        catch (BusinessException) when (_offline && cached is not null && File.Exists(FullPath(cached)))
        {
            Touch(cached);
            return new OpenedFile(FullPath(cached), itemId, FromCache: true, IsOffline: true);
        }
        catch (BusinessException) when (_offline)
        {
            throw new BusinessException(T("Keine Verbindung zum Server – diese Datei liegt noch nicht auf diesem Computer.", "No connection to the server – this file isn’t on this computer yet."));
        }
        catch (DriveApiException exception) when (exception.IsNotFound)
        {
            if (cached is not null && File.Exists(FullPath(cached)) && IsChangedHere(cached))
            {
                Touch(cached);
                Kick();
                return new OpenedFile(FullPath(cached), itemId, FromCache: true, IsOffline: false);
            }

            throw new BusinessException(T("Diese Datei gibt es auf dem Server nicht mehr.", "This file no longer exists on the server."));
        }

        return await OpenAsync(item, ct).ConfigureAwait(false);
    }

    /// <summary>The same with the item already known (e.g. from <see cref="ListAsync"/>): its version decides whether the copy in the cache is still good.</summary>
    public async Task<OpenedFile> OpenAsync(DriveItem item, CancellationToken ct)
    {
        if (item.Kind != DriveItemKind.File)
        {
            throw new BusinessException(T("Ein Ordner lässt sich nicht als Datei öffnen.", "A folder can’t be opened as a file."));
        }

        var cached = FindByItem(item.Id);
        if (cached is not null && File.Exists(FullPath(cached)))
        {
            if (IsChangedHere(cached) || cached.State != CachedFileState.InSync)
            {
                // saved here and not up yet: the person's version is the one to open (the upload decides about a conflict)
                Touch(cached);
                Kick();
                return new OpenedFile(FullPath(cached), item.Id, FromCache: true, IsOffline: false);
            }

            if (cached.Sha256 is not null && string.Equals(cached.Sha256, item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Touch(cached);
                return new OpenedFile(FullPath(cached), item.Id, FromCache: true, IsOffline: false);
            }
        }

        var path = cached?.Path ?? $"{item.Id.ToString(CultureInfo.InvariantCulture)}/{LocalName(item.Name)}";
        var full = Path.Combine(CacheFolder, path.Replace('/', Path.DirectorySeparatorChar));
        var downloaded = await DownloadAsync(item, full, ct).ConfigureAwait(false);
        var info = new FileInfo(full);
        var entry = new CachedFile(path, item.Id, item.ParentId, item.Name, downloaded.ETag, downloaded.Sha256, info.Length, info.LastWriteTimeUtc.Ticks, AppClock.UtcNow);
        lock (_gate)
        {
            _files[path] = entry;
        }

        SaveIndex();
        Log.Info($"Opened from the app: {item.Name} ({info.Length} bytes) into the cache");
        Cleanup();
        return new OpenedFile(full, item.Id, FromCache: false, IsOffline: false);
    }

    /// <summary>
    /// A file of this computer into a folder of the server (null: the top) under its name; a name that is taken gets a number ("Bericht (2).pdf"). Answers the new
    /// item.
    /// </summary>
    public async Task<DriveItem> UploadNewAsync(string localFile, long? folderId, CancellationToken ct, IProgress<long>? progress = null)
    {
        if (!File.Exists(localFile))
        {
            throw new BusinessException(T("Die Datei gibt es nicht.", "The file doesn’t exist."));
        }

        var name = Path.GetFileName(localFile);
        if (NameRules.Problem(SyncPath.Normalize(name)) is { } problem)
        {
            throw new BusinessException(problem);
        }

        var item = await Call(() => SendAsync(localFile, null, null, folderId, name, DriveNameConflict.Rename, ct, progress), ct).ConfigureAwait(false);
        var renamed = !string.Equals(item.Name, SyncPath.Normalize(name), StringComparison.Ordinal);
        AddActivity(ActivityKind.Uploaded, item.Name, renamed
            ? F("Hochgeladen – „{0}“ gab es dort schon, darum heißt sie „{1}“", "Uploaded – “{0}” was already there, so it is called “{1}”", name, item.Name)
            : T("Hochgeladen", "Uploaded"));
        return item;
    }

    // ---- the cache ----

    /// <summary>
    /// Keeps the cache within <see cref="AppFilesOptions.MaxCacheBytes"/>: files in sync go, opened longest ago first – never a file with a change, never one opened
    /// in the last minutes, never one its program still holds. Answers how many went.
    /// </summary>
    public int Cleanup()
    {
        var max = _options.MaxCacheBytes();
        var removed = 0;
        foreach (var file in Files.Reverse())
        {
            if (CacheBytes <= max)
            {
                break;
            }

            if (file.State == CachedFileState.InSync && !IsChangedHere(file) && AppClock.UtcNow - file.LastOpened >= _options.KeepRecentlyOpened && TryRemove(file))
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            SaveIndex();
            Log.Info($"Cache cleaned up: {removed} files removed, {CacheBytes} bytes kept");
        }

        return removed;
    }

    /// <summary>"Zwischenspeicher leeren": every file in sync goes (not those with a change, not those still open), and the read-only copies of versions. Answers (removed, kept).</summary>
    public (int Removed, int Kept) Clear()
    {
        RemoveVersionCopies(CacheFolder);
        var removed = 0;
        var kept = 0;
        foreach (var file in Files)
        {
            if (file.State == CachedFileState.InSync && !IsChangedHere(file) && TryRemove(file))
            {
                removed++;
            }
            else
            {
                kept++;
            }
        }

        SaveIndex();
        return (removed, kept);
    }

    /// <summary>
    /// The account goes (sign-out): the cache folder is removed – files with a change not uploaded go into the system's trash first (never lost). Answers how many went
    /// to the trash.
    /// </summary>
    public static int Discard(string cacheFolder, IRecycleBin recycleBin)
    {
        if (!Directory.Exists(cacheFolder))
        {
            return 0;
        }

        var trashed = 0;
        foreach (var file in ReadIndex(cacheFolder))
        {
            var full = Path.Combine(cacheFolder, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && (file.State != CachedFileState.InSync || IsChanged(full, file)))
            {
                try
                {
                    recycleBin.Recycle(full);
                    trashed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Log.Warning($"{full} could not go into the trash: {exception.Message} – the cache stays");
                    return trashed;
                }
            }
        }

        try
        {
            RemoveVersionCopies(cacheFolder);
            Directory.Delete(cacheFolder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The cache {cacheFolder} could not be removed: {exception.Message}");
        }

        return trashed;
    }

    // ---- the look: what a program saved goes up ----

    /// <summary>
    /// One look at the cache: every file that changed here (and stands still for <see cref="AppFilesOptions.StableFor"/>) goes up with If-Match of its version; a
    /// file in a folder of an item that the index does not know (left by a program after a clean-up) goes up as a conflict copy. Also asks the space now and then.
    /// </summary>
    public async Task SyncOnceAsync(CancellationToken ct)
    {
        await _passGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            FindStrays();
            var waiting = 0;
            foreach (var file in Files)
            {
                ct.ThrowIfCancellationRequested();
                var full = FullPath(file);
                if (!File.Exists(full))
                {
                    Forget(file); // removed from the cache by hand: nothing to keep
                    continue;
                }

                if (!IsChangedHere(file) && file.State == CachedFileState.InSync)
                {
                    continue;
                }

                if (AppClock.UtcNow.UtcDateTime - File.GetLastWriteTimeUtc(full) < _options.StableFor)
                {
                    waiting++;
                    Kick(); // still being written: again in a moment
                    continue;
                }

                await UploadChangeAsync(file, ct).ConfigureAwait(false);
            }

            await CheckQuotaAsync(ct).ConfigureAwait(false);
            if (!_offline)
            {
                _lastContact = AppClock.UtcNow;
            }

            SetStatus(waiting);
        }
        finally
        {
            _passGate.Release();
        }
    }

    private async Task UploadChangeAsync(CachedFile file, CancellationToken ct)
    {
        var full = FullPath(file);
        string sha;
        long size;
        long ticks;
        try
        {
            var info = new FileInfo(full);
            size = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
            await using var stream = OpenShared(full);
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        catch (IOException exception)
        {
            Log.Info($"{file.Path} is still held by its program: {exception.Message}");
            return;
        }

        if (file.Sha256 is not null && string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            Replace(file, file with { Size = size, LocalTicks = ticks, State = CachedFileState.InSync, Message = null }); // touched, the same bytes
            return;
        }

        var progress = new UploadProgress(this, file.Path, size);
        try
        {
            DriveItem item;
            ActivityKind kind;
            string message;
            try
            {
                if (file.ETag is null)
                {
                    throw new DriveApiException(System.Net.HttpStatusCode.PreconditionFailed, "Die Fassung, aus der die Datei stammt, ist nicht bekannt.");
                }

                item = await Call(() => SendAsync(full, file.ItemId, file.ETag, null, null, DriveNameConflict.Fail, ct, progress), ct).ConfigureAwait(false);
                kind = ActivityKind.Uploaded;
                message = T("In der App geändert – hochgeladen", "Changed in the app – uploaded");
            }
            catch (DriveApiException exception) when (exception.IsChangedMeanwhile)
            {
                // changed on the server since it was opened: the person's version goes up as a copy next to it, the file follows the copy from now on
                var copy = NameRules.ConflictName(file.Name, _options.DeviceName, AppClock.Now);
                item = await Call(() => SendAsync(full, null, null, file.ParentId, copy, DriveNameConflict.Rename, ct, progress), ct).ConfigureAwait(false);
                kind = ActivityKind.Conflict;
                message = F("Auf dem Server inzwischen geändert – deine Fassung heißt „{0}“", "Changed on the server meanwhile – your version is called “{0}”", item.Name);
            }
            catch (DriveApiException exception) when (exception.IsNotFound)
            {
                // gone on the server (deleted, its folder too): up again under its name, into its folder or – when that is gone too – at the top
                try
                {
                    item = await Call(() => SendAsync(full, null, null, file.ParentId, file.Name, DriveNameConflict.Rename, ct, progress), ct).ConfigureAwait(false);
                }
                catch (DriveApiException again) when (again.IsNotFound || again.Status == System.Net.HttpStatusCode.BadRequest)
                {
                    item = await Call(() => SendAsync(full, null, null, null, file.Name, DriveNameConflict.Rename, ct, progress), ct).ConfigureAwait(false);
                }

                kind = ActivityKind.Uploaded;
                message = T("Auf dem Server gelöscht – deine Fassung ist wieder hochgeladen", "Deleted on the server – your version is uploaded again");
            }

            Replace(file, file with
            {
                ItemId = item.Id,
                ParentId = item.ParentId,
                Name = item.Name,
                ETag = item.ETag,
                Sha256 = item.Sha256 ?? sha,
                Size = size,
                LocalTicks = ticks,
                State = CachedFileState.InSync,
                Message = null,
            });
            AddActivity(kind, item.Name, message);
            Log.Info($"Cache: {file.Path} uploaded ({size} bytes, {kind})");
        }
        catch (BusinessException exception) when (_offline)
        {
            Replace(file, file with { State = CachedFileState.Changed, Message = exception.Message });
        }
        catch (DriveApiException exception) when (exception.IsQuotaFull)
        {
            Fail(file, T("Kein Platz mehr auf dem Server – die Änderung wartet, bis wieder Platz ist.", "No space left on the server – the change waits until there is room again."));
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            Replace(file, file with { State = CachedFileState.Changed, Message = exception.Message });
            await ConfirmSignedOutAsync(ct).ConfigureAwait(false);
        }
        catch (DriveApiException exception)
        {
            Fail(file, F("Hochladen ging nicht: {0}", "Upload failed: {0}", exception.Message));
        }
        catch (IOException exception)
        {
            Log.Info($"{file.Path} could not be read for the upload: {exception.Message}");
        }
        finally
        {
            progress.Done();
        }
    }

    /// <summary>One request up to the limit, else in pieces. <paramref name="itemId"/> + <paramref name="ifMatch"/>: a new version; else a new file.</summary>
    private async Task<DriveItem> SendAsync(string full, long? itemId, string? ifMatch, long? parentId, string? name, DriveNameConflict onConflict, CancellationToken ct,
        IProgress<long>? progress = null)
    {
        await using var stream = OpenShared(full);
        var length = stream.Length;
        if (length <= _options.SimpleUploadLimit)
        {
            return itemId is { } id
                ? await _client.SaveContentAsync(id, stream, length, ifMatch!, progress, ct).ConfigureAwait(false)
                : await _client.CreateFileAsync(parentId, name!, stream, length, onConflict, progress, ct).ConfigureAwait(false);
        }

        var state = await _client.StartUploadAsync(new DriveUploadRequest(length, parentId, name, itemId, ifMatch, onConflict), ct).ConfigureAwait(false);
        var chunk = state.ChunkBytes > 0 ? Math.Min(state.ChunkBytes, DriveContract.MaxChunkBytes) : _options.ChunkSize;
        var received = state.Received;
        while (received < length)
        {
            ct.ThrowIfCancellationRequested();
            stream.Position = received;
            var answer = await _client.SendChunkAsync(state.Id, received, stream, Math.Min(chunk, length - received), ct).ConfigureAwait(false);
            received = answer.Received;
            progress?.Report(received);
        }

        return await _client.FinishUploadAsync(state.Id, ct).ConfigureAwait(false);
    }

    // ---- downloading ----

    private sealed record Downloaded(string? ETag, string? Sha256);

    /// <summary>
    /// The bytes of the item's current version into <c>&lt;file&gt;.&lt;version&gt;.matdrive-part</c> (resumed with a range when one is there), checked against the SHA-256,
    /// then the target replaced at once (its time = the server's). A newer version in between: once more from the start with the fresh item.
    /// </summary>
    private async Task<Downloaded> DownloadAsync(DriveItem item, string full, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        for (var attempt = 1; ; attempt++)
        {
            var part = $"{full}.{PartKey(item.ETag)}.matdrive-part";
            foreach (var stale in Directory.EnumerateFiles(Path.GetDirectoryName(full)!, Path.GetFileName(full) + ".*.matdrive-part").Where(p => p != part))
            {
                TryDelete(stale);
            }

            var progress = new DownloadProgress(this, item.Name, item.Size);
            string sha;
            string etag;
            try
            {
                await using (var stream = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var offset = stream.Length < item.Size ? stream.Length : 0;
                    stream.SetLength(offset);
                    stream.Position = offset;
                    if (offset > 0)
                    {
                        Log.Info($"Resuming the download of {item.Name} at {offset} of {item.Size} bytes");
                    }

                    var result = await Call(() => _client.DownloadAsync(item.Id, stream, offset, progress, ct), ct).ConfigureAwait(false);
                    etag = result.ETag;
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Position = 0;
                    sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
                }
            }
            finally
            {
                progress.Done();
            }

            if (item.Sha256 is null || string.Equals(sha, item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Move(part, full, overwrite: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw new BusinessException(F("„{0}“ ist noch in einem Programm geöffnet – bitte dort schließen und noch einmal öffnen.",
                        "“{0}” is still open in a program – please close it there and open it again.", item.Name));
                }

                File.SetLastWriteTimeUtc(full, item.ModifiedAt.UtcDateTime);
                return new Downloaded(etag.Length > 0 ? etag : item.ETag, sha);
            }

            TryDelete(part);
            if (attempt >= 2)
            {
                throw new BusinessException(F("„{0}“ kam nicht vollständig an (die Prüfsumme stimmt nicht) – bitte noch einmal versuchen.",
                    "“{0}” didn’t arrive completely (the checksum doesn’t match) – please try again.", item.Name));
            }

            item = await Call(() => _client.GetItemAsync(item.Id, ct), ct).ConfigureAwait(false); // a newer version arrived in between
        }
    }

    // ---- the loop ----

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SyncOnceAsync(ct).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(5);
                await _trigger.WaitAsync(_offline ? backoff : _options.ScanInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BusinessException or DriveApiException or HttpRequestException or TaskCanceledException)
            {
                Log.Warning($"The cache look failed: {exception.Message}");
                try
                {
                    await Task.Delay(backoff, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
            }
        }
    }

    private async Task CheckQuotaAsync(CancellationToken ct)
    {
        if (AppClock.UtcNow - _quotaAt < _options.QuotaInterval && !_offline)
        {
            return;
        }

        try
        {
            _quota = await Call(() => _client.GetQuotaAsync(ct), ct).ConfigureAwait(false);
            _quotaAt = AppClock.UtcNow;
        }
        catch (BusinessException)
        {
            // offline: said by the status
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            await ConfirmSignedOutAsync(ct).ConfigureAwait(false);
        }
        catch (DriveApiException exception)
        {
            Log.Info($"The space of the account is not known: {exception.Message}");
        }
    }

    private async Task ConfirmSignedOutAsync(CancellationToken ct)
    {
        try
        {
            await _client.GetQuotaAsync(ct).ConfigureAwait(false);
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            Log.Warning("The server refused the sign-in (401, confirmed): signed out");
            SignedOut?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or DriveApiException)
        {
        }
    }

    /// <summary>
    /// A request to the server; no connection → <see cref="BusinessException"/> "Keine Verbindung …" (and the state offline), any answer → online again. Errors of
    /// the server (<see cref="DriveApiException"/>) and cancellation pass through.
    /// </summary>
    private async Task<T> Call<T>(Func<Task<T>> request, CancellationToken ct)
    {
        try
        {
            var result = await request().ConfigureAwait(false);
            SetOffline(false);
            return result;
        }
        catch (DriveApiException)
        {
            SetOffline(false);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException || exception is TaskCanceledException && !ct.IsCancellationRequested)
        {
            SetOffline(true);
            throw new BusinessException(CoreLanguage.F("Keine Verbindung zum Server ({0}).", "No connection to the server ({0}).", exception.Message));
        }
    }

    // ---- the index and its files ----

    private void LoadIndex()
    {
        foreach (var file in ReadIndex(CacheFolder))
        {
            _files[file.Path] = file;
        }
    }

    private static List<CachedFile> ReadIndex(string cacheFolder)
    {
        var path = Path.Combine(cacheFolder, IndexName);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CachedFile>>(File.ReadAllText(path), IndexJson) ?? [];
        }
        catch (JsonException exception)
        {
            Log.Warning($"The index of the cache could not be read ({exception.Message}): its files are taken as strays");
            return [];
        }
    }

    private void SaveIndex()
    {
        List<CachedFile> files;
        lock (_gate)
        {
            files = [.. _files.Values.OrderBy(f => f.Path, StringComparer.Ordinal)];
        }

        var path = Path.Combine(CacheFolder, IndexName);
        lock (_indexGate)
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(files, IndexJson));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    /// <summary>A file in the folder of an item that the index does not know (its program wrote it back after a clean-up): it goes up as a conflict copy.</summary>
    private void FindStrays()
    {
        var found = false;
        foreach (var folder in Directory.EnumerateDirectories(CacheFolder))
        {
            if (!long.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var itemId))
            {
                continue;
            }

            foreach (var full in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileName(full);
                if (name.EndsWith(".matdrive-part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || IgnoreRules.IsIgnored(SyncPath.Normalize(name)))
                {
                    continue;
                }

                var path = $"{Path.GetFileName(folder)}/{name}";
                lock (_gate)
                {
                    if (_files.ContainsKey(path) || _files.Values.Any(f => f.ItemId == itemId && f.Path.StartsWith(Path.GetFileName(folder) + "/", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    _files[path] = new CachedFile(path, itemId, null, name, null, null, 0, 0, AppClock.UtcNow, CachedFileState.Changed);
                    found = true;
                }
            }
        }

        if (found)
        {
            SaveIndex();
        }
    }

    /// <summary>Whether <see cref="OpenAsync(DriveItem, CancellationToken)"/> of this version needs no download (its copy is in the cache, the same bytes or changed here).</summary>
    public bool IsCached(DriveItem item)
    {
        var cached = FindByItem(item.Id);
        return cached is not null && File.Exists(FullPath(cached))
               && (IsChangedHere(cached) || cached.State != CachedFileState.InSync || string.Equals(cached.Sha256, item.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private CachedFile? FindByItem(long itemId)
    {
        lock (_gate)
        {
            return _files.Values.Where(f => f.ItemId == itemId).OrderByDescending(f => f.LastOpened).FirstOrDefault();
        }
    }

    private bool IsChangedHere(CachedFile file) => IsChanged(FullPath(file), file);

    private static bool IsChanged(string full, CachedFile file)
    {
        try
        {
            var info = new FileInfo(full);
            return info.Exists && (info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.LocalTicks);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void Touch(CachedFile file)
    {
        Replace(file, file with { LastOpened = AppClock.UtcNow });
    }

    private void Replace(CachedFile old, CachedFile next)
    {
        lock (_gate)
        {
            if (_files.ContainsKey(old.Path))
            {
                _files[old.Path] = next;
            }
        }

        SaveIndex();
    }

    private void Fail(CachedFile file, string message)
    {
        Replace(file, file with { State = CachedFileState.Error, Message = message });
        AddActivity(ActivityKind.Error, file.Name, message);
    }

    private void Forget(CachedFile file)
    {
        lock (_gate)
        {
            _files.Remove(file.Path);
        }

        SaveIndex();
    }

    private bool TryRemove(CachedFile file)
    {
        var full = FullPath(file);
        try
        {
            if (File.Exists(full))
            {
                File.Delete(full);
            }

            if (Path.GetDirectoryName(full) is { } folder && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Info($"{file.Path} stays in the cache (still open?): {exception.Message}");
            return false;
        }

        lock (_gate)
        {
            _files.Remove(file.Path);
        }

        return true;
    }

    /// <summary>The folder of the read-only copies of versions ("Versionen …" › Öffnen, <see cref="FilesService.OpenVersionAsync"/>) – they are never changes.</summary>
    public const string VersionsFolderName = "versions";

    /// <summary>Removes the read-only copies of versions (their attribute first: Windows refuses to delete a read-only file).</summary>
    private static void RemoveVersionCopies(string cacheFolder)
    {
        var folder = Path.Combine(cacheFolder, VersionsFolderName);
        if (!Directory.Exists(folder))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Info($"The copies of versions stay (still open?): {exception.Message}");
        }
    }

    private static FileStream OpenShared(string full) => new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>A name the computer can keep: the characters Windows refuses become "_" (the server's name stays the one shown).</summary>
    private static string LocalName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return safe.Length == 0 ? "Datei" : safe;
    }

    private static string PartKey(string? etag) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(etag ?? "")))[..12];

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

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        var name = Path.GetFileName(e.FullPath);
        if (name.Equals(IndexName, StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".matdrive-part", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _debounce.Change(_options.Debounce, Timeout.InfiniteTimeSpan);
    }

    // ---- status and activity ----

    private void SetOffline(bool offline)
    {
        if (_offline == offline)
        {
            return;
        }

        _offline = offline;
        SetStatus(0);
    }

    private void SetStatus(int waiting)
    {
        SyncStatus status;
        lock (_gate)
        {
            var pending = _files.Values.Count(f => f.State != CachedFileState.InSync || IsChangedHere(f));
            var error = _files.Values.FirstOrDefault(f => f.State == CachedFileState.Error);
            var transfers = _transfers.Values.ToList();
            status = (_offline, transfers.Count, error) switch
            {
                (true, _, _) => new SyncStatus(SyncState.Offline, pending > 0
                    ? pending == 1 ? T("Offline – 1 Änderung wartet", "Offline – 1 change waiting") : F("Offline – {0} Änderungen warten", "Offline – {0} changes waiting", pending)
                    : T("Offline – der Server ist nicht erreichbar", "Offline – the server can’t be reached")),
                (_, > 0, _) => new SyncStatus(SyncState.Syncing, transfers.Any(t => t.Direction == TransferDirection.Upload)
                    ? F("Lade {0} hoch …", "Uploading {0} …", Count(Math.Max(pending, 1)))
                    : T("Lädt eine Datei …", "Downloading a file …")),
                (_, _, { } failed) => new SyncStatus(SyncState.Error, failed.Message ?? T("Eine Änderung ging nicht hoch", "A change couldn’t be uploaded")),
                _ when pending > 0 || waiting > 0 => new SyncStatus(SyncState.Syncing, F("{0} gleich hoch …", "Uploading {0} shortly …", Count(Math.Max(pending, waiting)))),
                _ => new SyncStatus(SyncState.UpToDate, IdleMessage),
            };
            status = status with
            {
                Pending = pending,
                Transfers = transfers,
                LastSync = _lastContact,
                UsedBytes = _quota?.UsedBytes,
                QuotaBytes = _quota?.QuotaBytes,
                ErrorCount = _files.Values.Count(f => f.State == CachedFileState.Error),
            };
        }

        if (status == _status)
        {
            return;
        }

        _status = status;
        StatusChanged?.Invoke(this, status);
    }

    private static string Count(int files) => files == 1 ? T("1 Änderung", "1 change") : F("{0} Änderungen", "{0} changes", files);

    private void AddActivity(ActivityKind kind, string path, string message)
    {
        var entry = new ActivityEntry(AppClock.Now, kind, path, message);
        lock (_gate)
        {
            _activity.Add(entry);
            if (_activity.Count > ActivityKept)
            {
                _activity.RemoveRange(0, _activity.Count - ActivityKept);
            }
        }

        ActivityAdded?.Invoke(this, entry);
    }

    private void Report(string path, TransferDirection direction, long size, long done, bool finished)
    {
        lock (_gate)
        {
            if (finished)
            {
                _transfers.Remove(path);
            }
            else
            {
                _transfers[path] = new TransferProgress(path, direction, size, done);
            }
        }

        SetStatus(0);
    }

    private sealed class UploadProgress(AppFiles owner, string path, long size) : IProgress<long>
    {
        public void Report(long value) => owner.Report(path, TransferDirection.Upload, size, value, finished: false);

        public void Done() => owner.Report(path, TransferDirection.Upload, size, size, finished: true);
    }

    private sealed class DownloadProgress(AppFiles owner, string path, long size) : IProgress<long>
    {
        public void Report(long value) => owner.Report(path, TransferDirection.Download, size, value, finished: false);

        public void Done() => owner.Report(path, TransferDirection.Download, size, size, finished: true);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await _debounce.DisposeAsync().ConfigureAwait(false);
        _client.Dispose();
        _stop.Dispose();
    }
}
