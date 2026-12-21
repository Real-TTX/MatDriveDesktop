using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Sync;

/// <summary>What the engine needs to know besides the server and the folder. The defaults are those of docs/DESIGN.md; tests make the limits small.</summary>
public sealed record SyncOptions
{
    /// <summary>The state database (<c>&lt;data&gt;/sync-&lt;account&gt;.db</c>).</summary>
    public required string StateDbFile { get; init; }

    /// <summary>The name of this computer (in the names of conflict copies).</summary>
    public required string DeviceName { get; init; }

    /// <summary>Selective sync: what of the drive is on this computer (asked at every pass).</summary>
    public Func<SyncSelection> Selection { get; init; } = () => SyncSelection.Everything;

    /// <summary>
    /// Without "Neue Ordner automatisch synchronisieren": a folder made (or moved) here at the top or inside a partial folder is added to the included folders, so
    /// the next pass keeps it (else it would be deselected right after its upload). The app saves it in the settings; null = nobody to tell (tests keep it in memory).
    /// </summary>
    public Action<long>? IncludeFolder { get; init; }

    /// <summary>Files up to this size go in one request; larger ones in pieces.</summary>
    public long SimpleUploadLimit { get; init; } = DriveContract.MaxSimpleUploadBytes;

    /// <summary>The size of a piece when the server names none.</summary>
    public int ChunkSize { get; init; } = DriveContract.ChunkBytes;

    public int MaxParallelTransfers { get; init; } = 4;

    /// <summary>More deletions than this in one pass wait for the person.</summary>
    public int MassDeleteLimit { get; init; } = 50;

    /// <summary>… or more than this share of the files (from <see cref="MassDeleteMinimum"/> deletions on).</summary>
    public double MassDeleteShare { get; init; } = 0.25;

    public int MassDeleteMinimum { get; init; } = 10;

    /// <summary>How long the watcher waits after the last change before a pass.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>A file written less than this ago waits (it may still be written).</summary>
    public TimeSpan StableFor { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>A full pass without a reason (watchers miss events).</summary>
    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Without the feed (an older server): the whole tree is listed this often.</summary>
    public TimeSpan ListInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The wait for changes (seconds, at most <see cref="DriveRoutes.MaxWaitSeconds"/>).</summary>
    public int WaitSeconds { get; init; } = DriveRoutes.WaitSeconds;

    /// <summary>After a full drive (507): how often the space is asked again.</summary>
    public TimeSpan QuotaRecheck { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The page of the feed and of a listing.</summary>
    public int PageSize { get; init; } = 500;
}

/// <summary>What one pass did.</summary>
public sealed record PassResult(int Downloaded, int Uploaded, int Deleted, int Moved, int Conflicts, int Errors, bool Deferred, MassDeletePrompt? MassDelete)
{
    public int Changes => Downloaded + Uploaded + Deleted + Moved + Conflicts;
}

/// <summary>
/// The sync engine of one account and one folder (docs/DESIGN.md "Sync engine"): the server's side through <see cref="DriveClient"/> (the feed from its cursor, the
/// wait for changes as the push, a listing every 5 minutes on a server without the feed), the local side through an <see cref="ILocalReplica"/> (a watcher and a
/// scan every 30 minutes) and the base of both in the <see cref="StateDb"/>. Every pass compares the three per item (<see cref="SyncOnceAsync"/>, SyncPass.cs).
/// The engine is an object (two of them – two computers – meet one server in the tests); the app holds one through <see cref="Business.SyncService"/>.
/// </summary>
public sealed partial class SyncEngine : IAsyncDisposable
{
    private const int ActivityKept = 500;

    private readonly DriveClient _client;
    private readonly ILocalReplica _replica;
    private readonly SyncOptions _options;
    private readonly StateDb _db;
    private readonly object _gate = new();
    private readonly List<ActivityEntry> _activity = [];
    private readonly List<LocalChange> _hints = [];
    private readonly SemaphoreSlim _passGate = new(1, 1);
    private readonly Timer _debounce;
    private SemaphoreSlim _trigger = new(0, 1);
    private CancellationTokenSource? _stop;
    private CancellationTokenSource? _passCancel;
    private Task? _loop;
    private Task? _waiter;
    private SyncStatus _status = new(SyncState.Starting, T("Startet …", "Starting …"));
    private bool _paused;
    private bool? _feedSupported;
    private DateTimeOffset _lastList = DateTimeOffset.MinValue;
    private bool _quotaFull;
    private DateTimeOffset _quotaCheckedAt = DateTimeOffset.MinValue;
    private MassDeletePrompt? _massDelete;
    private bool _massDeleteApproved;
    private readonly HashSet<long> _restoreIds = [];
    private readonly HashSet<long> _keepIds = [];
    private Dictionary<string, string> _problems = new(StringComparer.Ordinal);
    private DriveQuota? _quota;
    private DateTimeOffset? _lastSync;

    public SyncEngine(DriveClient client, ILocalReplica replica, SyncOptions options)
    {
        _client = client;
        _replica = replica;
        _options = options;
        _db = new StateDb(options.StateDbFile);
        _feedSupported = _db.GetMeta("FeedSupported") switch { "true" => true, "false" => false, _ => null };
        _debounce = new Timer(_ => Kick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Raised when <see cref="Status"/> changes (any thread).</summary>
    public event EventHandler<SyncStatus>? StatusChanged;

    /// <summary>A new line of "Aktivität" (any thread).</summary>
    public event EventHandler<ActivityEntry>? ActivityAdded;

    /// <summary>A fresh request confirmed the 401: the sign-in expired. The engine stopped.</summary>
    public event EventHandler? SignedOut;

    public SyncStatus Status => _status;

    public string Root => _replica.Root;

    public ILocalReplica Replica => _replica;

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

    /// <summary>The problems of the last pass (path → message).</summary>
    public IReadOnlyDictionary<string, string> Problems => _problems;

    /// <summary>The server has the change feed (null: not known yet).</summary>
    public bool? HasFeed => _feedSupported;

    public bool IsPaused => _paused;

    /// <summary>Starts the loop: the watcher, the wait for changes and a pass at once.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _replica.StartWatching(OnLocalChange);
            _loop = Task.Run(() => RunLoopAsync(token), token);
            _waiter = Task.Run(() => RunWaiterAsync(token), token);
        }

        Kick();
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? stop;
        lock (_gate)
        {
            stop = _stop;
            _stop = null;
        }

        _replica.StopWatching();
        if (stop is null)
        {
            return;
        }

        // without the caller's thread: the app's exit blocks the UI thread waiting for this
        await stop.CancelAsync().ConfigureAwait(false);
        CancelPass();
        foreach (var task in new[] { _loop, _waiter })
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
            }
        }

        stop.Dispose();
    }

    /// <summary>A pass soon (a change here or there, the network is back, a setting changed).</summary>
    public void Kick()
    {
        try
        {
            _trigger.Release();
        }
        catch (SemaphoreFullException)
        {
            // a pass is asked for already
        }
    }

    /// <summary>
    /// Pauses or resumes. A pass that is running – also one that is just starting – ends: its transfers are broken off (a download goes on from its part file, an
    /// upload in pieces from its last piece) and no other begins.
    /// </summary>
    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
        }

        if (paused)
        {
            CancelPass();
            SetStatus(new SyncStatus(SyncState.Paused, T("Pausiert", "Paused")) { LastSync = _lastSync, UsedBytes = _quota?.UsedBytes, QuotaBytes = _quota?.QuotaBytes });
        }
        else
        {
            Kick();
        }
    }

    /// <summary>
    /// The answer to the mass-delete guard: <paramref name="delete"/> = go on (the next pass deletes); false = restore: what was deleted here comes back from the server,
    /// what was removed there is uploaded again from here.
    /// </summary>
    public void AnswerMassDelete(bool delete)
    {
        lock (_gate)
        {
            if (_massDelete is null)
            {
                return;
            }

            _massDeleteApproved = delete;
            if (!delete)
            {
                _restoreIds.UnionWith(_pendingLocalDeletes);
                _keepIds.UnionWith(_pendingRemoteRemovals);
            }

            _massDelete = null;
        }

        AddActivity(ActivityKind.Info, "", delete ? T("Löschen bestätigt.", "Deletion confirmed.") : T("Gelöschte Dateien werden wiederhergestellt.", "Deleted files are being restored."));
        Kick();
    }

    /// <summary>The folders of the server (for "Auswahl"): id, parent, name, path – from the mirror of the last pass.</summary>
    public IReadOnlyList<RemoteFolder> RemoteFolders()
    {
        var remote = _db.LoadRemote();
        var tree = RemoteTree.Build(remote, SyncSelection.Everything, null);
        return tree.ByPath.Values.Where(n => n.Kind == EntryKind.Folder)
            .Select(n => new RemoteFolder(n.Id, n.ParentId, n.Name, tree.PathOf[n.Id]))
            .OrderBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>The mirror of the server from the last pass (files and folders), e.g. for the sizes of the folders.</summary>
    public IReadOnlyCollection<RemoteNode> RemoteMirror() => _db.LoadRemote().Values;

    /// <summary>
    /// Where these items of the server are in the folder ("Dateien"): on this computer (with the full path), only online (a placeholder of Windows' files on demand), in a
    /// folder that is not selected, or not synced yet.
    /// </summary>
    public IReadOnlyDictionary<long, LocalState> LocalStates(IReadOnlyCollection<long> ids)
    {
        var result = new Dictionary<long, LocalState>();
        var bases = _db.FindBase(ids);
        HashSet<long>? excluded = null;
        foreach (var id in ids)
        {
            if (bases.TryGetValue(id, out var entry))
            {
                var full = SyncPath.Full(Root, entry.Path);
                var stat = entry.Kind == EntryKind.Folder ? null : _replica.Stat(entry.Path);
                var presence = entry.Kind == EntryKind.Folder
                    ? Directory.Exists(full) ? LocalPresence.Here : LocalPresence.Pending
                    : stat is null ? LocalPresence.Pending : stat.IsPlaceholder ? LocalPresence.OnlineOnly : LocalPresence.Here;
                result[id] = new LocalState(presence, full);
                continue;
            }

            excluded ??= RemoteTree.Build(_db.LoadRemote(), _options.Selection(), null).ExcludedIds;
            result[id] = new LocalState(excluded.Contains(id) ? LocalPresence.NotSelected : LocalPresence.Pending);
        }

        return result;
    }

    /// <summary>The item at <paramref name="fullPath"/> in the folder (the base of the sync), or null (outside the folder, the folder itself, not synced yet).</summary>
    public LocalItem? ItemAt(string fullPath)
    {
        var root = Path.GetFullPath(Root);
        var full = Path.GetFullPath(fullPath.Trim().Trim('"'));
        var relative = Path.GetRelativePath(root, full);
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return null;
        }

        var path = SyncPath.Normalize(relative.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/'));
        return _db.FindBaseByPath(path) is { } entry ? new LocalItem(entry.Id, entry.Name, entry.Kind == EntryKind.Folder, SyncPath.Full(Root, entry.Path)) : null;
    }

    /// <summary>
    /// The files in the given folders (and below) that changed here or are new here and are not on the server yet. Deselecting such a folder keeps them on this
    /// computer (the pass removes only unchanged copies), but they are no longer synced: the Auswahl page asks first. Paths relative to the folder, '/'.
    /// </summary>
    public IReadOnlyList<string> UnsyncedLocalFiles(IEnumerable<long> folderIds) => UnsyncedLocalFilesIn(folderIds);

    /// <summary>
    /// The files that changed or are new here and lie in folders that <paramref name="next"/> no longer selects (the question before a new selection is saved – in
    /// either model of the switch "Neue Ordner automatisch synchronisieren").
    /// </summary>
    public IReadOnlyList<string> UnsyncedLocalFiles(SyncSelection next) => UnsyncedLocalFilesIn(RemoteTree.Build(_db.LoadRemote(), next, null).ExcludedRoots);

    /// <summary>Every file of the folder that changed or is new here and is not on the server yet (before the folder is given up: another mode of the app).</summary>
    public IReadOnlyList<string> UnsyncedLocalFiles() => UnsyncedLocalFilesIn(null);

    private IReadOnlyList<string> UnsyncedLocalFilesIn(IEnumerable<long>? folderIds)
    {
        var ids = folderIds?.ToHashSet();
        if (ids is { Count: 0 })
        {
            return [];
        }

        var items = _db.LoadBase();
        var byPath = items.Values.DistinctBy(e => e.Path, SyncPath.Comparer).ToDictionary(e => e.Path, SyncPath.Comparer);
        var result = new List<string>();
        List<string> folders = ids is null ? [""] : items.Values.Where(e => e.Kind == EntryKind.Folder && ids.Contains(e.Id)).Select(e => e.Path).ToList();
        var excludedTree = ids is null ? RemoteTree.Build(_db.LoadRemote(), EffectiveSelection(), null) : null; // the whole folder: not what is deselected (not synced anyway)
        foreach (var folderPath in folders)
        {
            var full = folderPath.Length == 0 ? _replica.Root : SyncPath.Full(_replica.Root, folderPath);
            if (!Directory.Exists(full))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Info($"{full} cannot be listed: {exception.Message}");
                continue;
            }

            foreach (var file in files)
            {
                var path = SyncPath.Normalize(Path.GetRelativePath(_replica.Root, file).Replace('\\', '/'));
                if (IgnoreRules.IsIgnored(SyncPath.Name(path)) || excludedTree?.IsExcludedPath(path) == true)
                {
                    continue;
                }

                if (!byPath.TryGetValue(path, out var known))
                {
                    result.Add(path); // new here
                    continue;
                }

                var local = _replica.Stat(path);
                if (local is { Kind: EntryKind.File, IsPlaceholder: false } && (local.Size != known.LocalSize || local.Mtime != known.LocalMtime))
                {
                    result.Add(path); // changed here
                }
            }
        }

        return result.Distinct(SyncPath.Comparer).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The space of the account (the last answer of the server).</summary>
    public DriveQuota? Quota => _quota;

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _debounce.DisposeAsync().ConfigureAwait(false);
        _db.Dispose();
        _replica.Dispose();
    }

    // ---- the loop ----

    private async Task RunLoopAsync(CancellationToken stop)
    {
        var backoff = TimeSpan.FromSeconds(5);
        while (!stop.IsCancellationRequested)
        {
            var interval = _feedSupported == false ? Min(_options.ScanInterval, _options.ListInterval) : _options.ScanInterval;
            try
            {
                await _trigger.WaitAsync(interval, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            using var passCancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (!BeginPass(passCancel))
            {
                continue;
            }

            try
            {
                var result = await SyncOnceAsync(passCancel.Token);
                backoff = TimeSpan.FromSeconds(5);
                if (result.Deferred)
                {
                    _debounce.Change(_options.StableFor + TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
                }
            }
            catch (OperationCanceledException) when (passCancel.IsCancellationRequested)
            {
                // stopped, or paused (and maybe resumed already: that asked for the next pass)
                if (stop.IsCancellationRequested)
                {
                    return;
                }
            }
            catch (DriveApiException exception) when (exception.IsUnauthorized)
            {
                if (await ConfirmSignedOutAsync(stop))
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or TimeoutException)
            {
                SetStatus(new SyncStatus(SyncState.Offline, T("Offline – der Server ist nicht erreichbar", "Offline – the server can’t be reached")) { LastSync = _lastSync });
                Log.Warning($"Sync pass failed: {exception.Message}; again in {backoff.TotalSeconds:0} s");
                _debounce.Change(backoff, Timeout.InfiniteTimeSpan);
                backoff = Min(backoff * 2, TimeSpan.FromSeconds(60));
            }
            catch (Exception exception) when (exception is DriveApiException or IOException or UnauthorizedAccessException or InvalidOperationException
                                                  or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
            {
                Log.Error("Sync pass failed", exception);
                SetStatus(new SyncStatus(SyncState.Error, F("Fehler: {0}", "Error: {0}", exception.Message)) { LastSync = _lastSync });
                AddActivity(ActivityKind.Error, "", exception.Message);
                _debounce.Change(backoff, Timeout.InfiniteTimeSpan);
                backoff = Min(backoff * 2, TimeSpan.FromSeconds(60));
            }
            finally
            {
                lock (_gate)
                {
                    _passCancel = null;
                }
            }
        }
    }

    /// <summary>A pass begins unless the engine is paused – in one step with <see cref="SetPaused"/>, so a pause meets every pass either before it began or while it can be cancelled.</summary>
    private bool BeginPass(CancellationTokenSource passCancel)
    {
        lock (_gate)
        {
            if (_paused)
            {
                return false;
            }

            _passCancel = passCancel;
            return true;
        }
    }

    private void CancelPass()
    {
        CancellationTokenSource? pass;
        lock (_gate)
        {
            pass = _passCancel;
        }

        try
        {
            pass?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // it ended by itself meanwhile
        }
    }

    /// <summary>The push: one wait for changes open all the time; a change asks for a pass. A server without the feed ends the waiter.</summary>
    private async Task RunWaiterAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (_feedSupported != true || _paused)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_feedSupported == false ? 60 : 2), stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                var cursor = _db.GetMeta("Cursor");
                var answer = await _client.WaitForChangesAsync(cursor, Math.Clamp(_options.WaitSeconds, 1, DriveRoutes.MaxWaitSeconds), stop);
                if (answer.Changed)
                {
                    Kick();

                    // changes younger than a few seconds are announced again until they settled: no tight loop
                    await Delay(TimeSpan.FromSeconds(1), stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (DriveApiException exception) when (exception.IsNotFound)
            {
                // a feed without its wait: the scan interval only
                await Delay(TimeSpan.FromMinutes(1), stop);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or DriveApiException or System.Text.Json.JsonException)
            {
                await Delay(TimeSpan.FromSeconds(15), stop);
            }
        }
    }

    private async Task<bool> ConfirmSignedOutAsync(CancellationToken stop)
    {
        try
        {
            await _client.GetQuotaAsync(stop);
            return false; // the 401 was not confirmed: go on
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            SetStatus(new SyncStatus(SyncState.SignedOut, T("Anmeldung abgelaufen – bitte neu anmelden", "Sign-in expired – please sign in again")));
            AddActivity(ActivityKind.Error, "", T("Die Anmeldung ist abgelaufen.", "Your sign-in has expired."));
            SignedOut?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or DriveApiException)
        {
            return false;
        }
    }

    private void OnLocalChange(LocalChange change)
    {
        if (change.OldPath is not null)
        {
            lock (_gate)
            {
                _hints.Add(change);
                if (_hints.Count > 10_000)
                {
                    _hints.RemoveRange(0, 5_000);
                }
            }
        }

        _debounce.Change(_options.Debounce, Timeout.InfiniteTimeSpan);
    }

    private List<LocalChange> TakeHints()
    {
        lock (_gate)
        {
            var hints = _hints.ToList();
            _hints.Clear();
            return hints;
        }
    }

    // ---- status and activity ----

    private void SetStatus(SyncStatus status)
    {
        _status = status with { HasNoFeed = _feedSupported == false, MassDelete = status.MassDelete ?? _massDelete };
        StatusChanged?.Invoke(this, _status);
    }

    private void AddActivity(ActivityKind kind, string path, string message)
    {
        var entry = new ActivityEntry(DateTimeOffset.Now, kind, path, message);
        lock (_gate)
        {
            _activity.Add(entry);
            if (_activity.Count > ActivityKept)
            {
                _activity.RemoveRange(0, _activity.Count - ActivityKept);
            }
        }

        if (kind == ActivityKind.Error)
        {
            Log.Warning($"Sync: {path}: {message}");
        }

        ActivityAdded?.Invoke(this, entry);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static async Task Delay(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>A folder of the server (selective sync).</summary>
public sealed record RemoteFolder(long Id, long? ParentId, string Name, string Path);
