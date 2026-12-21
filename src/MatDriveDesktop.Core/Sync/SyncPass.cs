using System.Security.Cryptography;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Sync;

public sealed partial class SyncEngine
{
    private readonly HashSet<long> _includedHere = [];
    private readonly HashSet<long> _pendingLocalDeletes = [];

    /// <summary>
    /// The selection of the options – in the inclusion model with the folders this engine included itself (made or moved here, <see cref="IncludeHere"/>), until the
    /// options name them too.
    /// </summary>
    internal SyncSelection EffectiveSelection()
    {
        var selection = _options.Selection();
        lock (_includedHere)
        {
            if (selection.Mode != FolderSelectionMode.Include)
            {
                _includedHere.Clear();
                return selection;
            }

            _includedHere.ExceptWith(selection.FolderIds);
            return _includedHere.Count == 0 ? selection : SyncSelection.Including(selection.FolderIds.Concat(_includedHere));
        }
    }

    /// <summary>A folder made or moved here at the top or into a partial folder (inclusion model): it stays selected.</summary>
    private void IncludeHere(long id, string path)
    {
        lock (_includedHere)
        {
            _includedHere.Add(id);
        }

        Log.Info($"{path} was made here: included in the selection");
        _options.IncludeFolder?.Invoke(id);
    }
    private readonly HashSet<long> _pendingRemoteRemovals = [];

    /// <summary>
    /// One pass: the server's changes into the mirror, the folder scanned, then per item the three-way comparison against the base –
    /// moves on the server applied here, moves here found (by the watcher's renames, a folder by its children, a file by size + SHA-256) and applied there,
    /// folders made, conflict copies, the transfers (4 at once, small first), the deletions last (behind the mass-delete guard). Errors of an item are noted and
    /// the item skipped; an error of the server as a whole (offline, 401) ends the pass.
    /// </summary>
    public async Task<PassResult> SyncOnceAsync(CancellationToken ct)
    {
        await _passGate.WaitAsync(ct);
        try
        {
            var pass = new Pass(this, ct);
            var result = await pass.RunAsync();
            return result;
        }
        finally
        {
            _passGate.Release();
        }
    }

    /// <summary>The server's changes into the mirror: the feed from its cursor (a reset lists from 0 again), or – a server without the feed – a listing every 5 minutes.</summary>
    private async Task<Dictionary<long, RemoteNode>> RefreshRemoteAsync(bool forceList, CancellationToken ct)
    {
        if (_feedSupported != false)
        {
            try
            {
                await PullFeedAsync(ct);
                if (_feedSupported != true)
                {
                    _feedSupported = true;
                    _db.SetMeta("FeedSupported", "true");
                }

                return _db.LoadRemote();
            }
            catch (DriveApiException exception) when (exception.IsNotFound)
            {
                _feedSupported = false;
                _db.SetMeta("FeedSupported", "false");
                Log.Info("The server has no change feed: listing the drive every few minutes");
                forceList = true;
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (forceList || now - _lastList >= _options.ListInterval || _db.GetMeta("Listed") is null)
        {
            var nodes = await ListAllAsync(ct);
            _db.ApplyRemote(nodes, [], replaceAll: true);
            _db.SetMeta("Listed", now.ToString("O"));
            _lastList = now;
        }

        return _db.LoadRemote();
    }

    private async Task PullFeedAsync(CancellationToken ct)
    {
        var cursor = _db.GetMeta("Cursor");
        var fresh = cursor is null;
        var resets = 0;
        while (true)
        {
            var page = await _client.GetChangesAsync(cursor, Math.Clamp(_options.PageSize, 1, DriveRoutes.MaxChangesPage), ct);
            if (page.Reset)
            {
                if (++resets > 2)
                {
                    throw new InvalidOperationException(T("Der Server setzt den Änderungsverlauf immer wieder zurück.", "The server keeps resetting its change history."));
                }

                Log.Info("The feed was reset: listing the drive from the start");
                _db.ForgetRemote();
                cursor = null;
                fresh = true;
                continue;
            }

            var upserts = page.Changes.Where(c => !c.Removed && c.Item is { IsTrashed: false }).Select(c => RemoteNode.From(c.Item!)).ToList();
            var removals = page.Changes.Where(c => c.Removed || c.Item is null || c.Item.IsTrashed).Select(c => c.Id).ToList();
            _db.ApplyRemote(upserts, removals, replaceAll: fresh, cursor: page.Cursor);
            fresh = false;
            cursor = page.Cursor;
            if (!page.HasMore)
            {
                return;
            }
        }
    }

    /// <summary>The whole tree of My Drive, folder by folder, page by page.</summary>
    private async Task<List<RemoteNode>> ListAllAsync(CancellationToken ct)
    {
        var result = new List<RemoteNode>();
        var folders = new Queue<long?>();
        folders.Enqueue(null);
        var limit = Math.Clamp(_options.PageSize, 1, DriveContract.MaxPageSize);
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            var offset = 0;
            while (true)
            {
                var listing = await _client.ListFolderAsync(folder, offset, limit, ct);
                foreach (var item in listing.Items.Where(i => !i.IsTrashed))
                {
                    result.Add(RemoteNode.From(item));
                    if (item.Kind == DriveItemKind.Folder)
                    {
                        folders.Enqueue(item.Id);
                    }
                }

                offset += listing.Items.Count;
                if (listing.Items.Count == 0 || offset >= listing.Total)
                {
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>The state of one pass: the three sides as maps, updated as the pass changes them.</summary>
    private sealed class Pass(SyncEngine engine, CancellationToken ct)
    {
        private readonly SyncOptions _options = engine._options;
        private readonly ILocalReplica _replica = engine._replica;
        private readonly DriveClient _client = engine._client;
        private readonly StateDb _db = engine._db;
        private readonly Dictionary<string, string> _problems = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _hashes = new(SyncPath.Comparer);
        private readonly HashSet<string> _consumed = new(SyncPath.Comparer);
        private readonly List<string> _skipBelow = [];
        private readonly List<string> _includedThisPass = [];
        private readonly object _gate = new();
        private Dictionary<long, RemoteNode> _remote = [];
        private RemoteTree _tree = new();
        private Dictionary<long, BaseEntry> _base = [];
        private Dictionary<string, long> _basePaths = new(SyncPath.Comparer);
        private Dictionary<string, LocalEntry> _local = new(SyncPath.Comparer);
        private int _downloaded, _uploaded, _deleted, _moved, _conflicts;
        private bool _deferred;
        private bool _refreshAgain;
        private int _pending;
        private readonly Dictionary<string, TransferProgress> _transfers = new(StringComparer.Ordinal);
        private long _lastProgress;

        // what the plan found
        private readonly List<(RemoteNode Node, string Path)> _localFolders = [];
        private readonly List<string> _remoteFolders = [];
        private readonly List<(string Path, LocalEntry Entry)> _conflictCopies = [];
        private readonly List<Download> _downloads = [];
        private readonly List<Upload> _uploads = [];
        private readonly List<BaseEntry> _remoteTrash = [];
        private readonly List<BaseEntry> _localRecycle = [];

        private sealed record Download(RemoteNode Node, string Path, LocalEntry? Expected);

        private sealed record Upload(string Path, LocalEntry Entry, BaseEntry? Base);

        public async Task<PassResult> RunAsync()
        {
            if (!Directory.Exists(_replica.Root))
            {
                if (_db.LoadBase().Count > 0)
                {
                    engine.SetStatus(new SyncStatus(SyncState.Error, T("Der MatDrive-Ordner fehlt – er wurde verschoben oder gelöscht.", "The MatDrive folder is missing – it was moved or deleted.")) { LastSync = engine._lastSync });
                    return new PassResult(0, 0, 0, 0, 0, 1, false, null);
                }

                Directory.CreateDirectory(_replica.Root);
            }

            if (engine._status.State == SyncState.Starting)
            {
                engine.SetStatus(engine._status with { Message = T("Erster Abgleich …", "First sync …") });
            }

            _remote = await engine.RefreshRemoteAsync(forceList: false, ct);
            await CheckQuotaAsync();
            Load();

            await ApplyRemoteMovesAsync();
            if (await ApplyLocalMovesAsync())
            {
                Load(keepLocal: true);
            }

            await PlanAsync();
            var prompt = GuardDeletions();
            _pending = _localFolders.Count + _remoteFolders.Count + _conflictCopies.Count + _downloads.Count + _uploads.Count + _remoteTrash.Count + _localRecycle.Count;
            if (_pending > 0)
            {
                engine.SetStatus(new SyncStatus(SyncState.Syncing, F("Synchronisiere {0} …", "Syncing {0} …", Texts(_pending))) { Pending = _pending, LastSync = engine._lastSync });
            }

            await MakeFoldersAsync();
            await MakeConflictCopiesAsync();
            await TransferAsync();
            await DeleteAsync();
            ct.ThrowIfCancellationRequested(); // paused at the very end: "Aktuell" never replaces "Pausiert"
            Finish(prompt);

            if (_refreshAgain)
            {
                engine._lastList = DateTimeOffset.MinValue;
            }

            return new PassResult(_downloaded, _uploaded, _deleted, _moved, _conflicts, _problems.Count, _deferred || _refreshAgain, prompt);
        }

        // ---- loading ----

        private void Load(bool keepLocal = false)
        {
            if (keepLocal)
            {
                _remote = _db.LoadRemote();
            }

            _tree = RemoteTree.Build(_remote, engine.EffectiveSelection(), Problem);
            _base = _db.LoadBase();
            _basePaths = new Dictionary<string, long>(SyncPath.Comparer);
            foreach (var entry in _base.Values)
            {
                _basePaths[entry.Path] = entry.Id;
            }

            var scanned = _replica.Scan((path, _) => _tree.IsExcludedPath(path), Problem);
            _local = new Dictionary<string, LocalEntry>(scanned, SyncPath.Comparer);
        }

        // ---- moves on the server, applied here ----

        private Task ApplyRemoteMovesAsync()
        {
            var moved = _base.Values
                .Where(e => _tree.PathOf.TryGetValue(e.Id, out var path) && !string.Equals(path, e.Path, StringComparison.Ordinal))
                .OrderBy(e => SyncPath.Depth(_tree.PathOf[e.Id])).ThenBy(e => e.Kind == EntryKind.Folder ? 0 : 1).Select(e => e.Id).ToList();
            foreach (var id in moved)
            {
                ct.ThrowIfCancellationRequested();
                var entry = _base[id];
                var target = _tree.PathOf[id];
                var node = _remote[id];
                if (string.Equals(target, entry.Path, StringComparison.Ordinal))
                {
                    continue; // moved along with its folder
                }

                if (!_local.TryGetValue(entry.Path, out var local) || local.Kind != entry.Kind)
                {
                    continue; // moved or deleted here too: the comparison decides
                }

                var caseOnly = SyncPath.Comparer.Equals(target, entry.Path);
                if (!caseOnly && _local.ContainsKey(target))
                {
                    Problem(target, T("Verschieben auf dem Server: hier liegt an dieser Stelle schon etwas – beide bleiben.", "Moved on the server: something is already in that place here – both are kept."));
                    DropSubtree(entry);
                    continue;
                }

                try
                {
                    _replica.Move(entry.Path, target);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Problem(entry.Path, F("Kann nicht verschoben werden: {0}", "Can’t be moved: {0}", exception.Message));
                    continue;
                }

                MoveLocalKeys(entry.Path, target);
                RebaseSubtree(entry.Path, target);
                SaveBase(_base[id] with { Name = node.Name, ParentId = node.ParentId, Path = target });
                _moved++;
                engine.AddActivity(ActivityKind.Moved, target, F("Verschoben (von {0})", "Moved (from {0})", entry.Path));
            }

            return Task.CompletedTask;
        }

        // ---- moves here, applied on the server ----

        private async Task<bool> ApplyLocalMovesAsync()
        {
            var hints = engine.TakeHints();
            var vanished = _base.Values
                .Where(e => !_local.ContainsKey(e.Path) && _tree.PathOf.TryGetValue(e.Id, out var path) && SyncPath.Comparer.Equals(path, e.Path)
                            && !_tree.IsExcludedPath(e.Path))
                .ToList();
            if (vanished.Count == 0)
            {
                return false;
            }

            var fresh = _local.Values.Where(l => !_basePaths.ContainsKey(l.Path) && !_tree.ByPath.ContainsKey(l.Path)).ToDictionary(l => l.Path, SyncPath.Comparer);
            if (fresh.Count == 0)
            {
                return false;
            }

            var matches = new List<(BaseEntry Entry, string Path)>();
            var taken = new HashSet<string>(SyncPath.Comparer);
            var matched = new HashSet<long>();

            // 1. the renames the watcher saw
            foreach (var hint in hints)
            {
                if (hint.OldPath is null || !_basePaths.TryGetValue(hint.OldPath, out var id) || !fresh.TryGetValue(hint.Path, out var now))
                {
                    continue;
                }

                var entry = vanished.FirstOrDefault(e => e.Id == id);
                if (entry is not null && entry.Kind == now.Kind && !matched.Contains(id) && taken.Add(hint.Path))
                {
                    matches.Add((entry, hint.Path));
                    matched.Add(id);
                }
            }

            // 2. folders by their children
            foreach (var entry in vanished.Where(e => e.Kind == EntryKind.Folder && !matched.Contains(e.Id)).OrderBy(e => SyncPath.Depth(e.Path)))
            {
                var names = _base.Values.Where(c => SyncPath.Comparer.Equals(SyncPath.Parent(c.Path) ?? "", entry.Path)).Select(c => c.Name).ToHashSet(SyncPath.Comparer);
                if (names.Count == 0)
                {
                    continue;
                }

                var candidate = fresh.Values.Where(f => f.Kind == EntryKind.Folder && !taken.Contains(f.Path)).FirstOrDefault(f =>
                {
                    var children = _local.Values.Where(c => SyncPath.Comparer.Equals(SyncPath.Parent(c.Path) ?? "", f.Path)).Select(c => SyncPath.Name(c.Path)).ToHashSet(SyncPath.Comparer);
                    return children.SetEquals(names);
                });
                if (candidate is not null)
                {
                    taken.Add(candidate.Path);
                    matches.Add((entry, candidate.Path));
                    matched.Add(entry.Id);
                }
            }

            // 3. files by size and SHA-256
            foreach (var entry in vanished.Where(e => e.Kind == EntryKind.File && !matched.Contains(e.Id) && e.Sha256 is not null))
            {
                foreach (var candidate in fresh.Values.Where(f => f.Kind == EntryKind.File && f.Size == entry.LocalSize && !taken.Contains(f.Path)))
                {
                    if (await HashOrNullAsync(candidate.Path) is { } sha && string.Equals(sha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        taken.Add(candidate.Path);
                        matches.Add((entry, candidate.Path));
                        matched.Add(entry.Id);
                        break;
                    }
                }
            }

            var changed = false;
            foreach (var (original, target) in matches.OrderBy(m => m.Entry.Kind == EntryKind.Folder ? 0 : 1).ThenBy(m => SyncPath.Depth(m.Entry.Path)))
            {
                ct.ThrowIfCancellationRequested();
                if (!_base.TryGetValue(original.Id, out var entry) || _local.ContainsKey(entry.Path))
                {
                    continue; // its folder moved and took it along
                }

                try
                {
                    var parentPath = SyncPath.Parent(target);
                    var parentId = parentPath is null ? null : await EnsureRemoteFolderAsync(parentPath);
                    if (parentPath is not null && parentId is null)
                    {
                        continue;
                    }

                    var name = SyncPath.Name(target);
                    DriveItem? item = null;
                    if (!string.Equals(name, entry.Name, StringComparison.Ordinal))
                    {
                        item = await _client.RenameAsync(entry.Id, name, ct);
                    }

                    if (parentId != entry.ParentId)
                    {
                        item = await _client.MoveAsync(entry.Id, parentId, ct);
                    }

                    if (item is not null)
                    {
                        _db.ApplyRemote([RemoteNode.From(item)], []);
                    }

                    RebaseSubtree(entry.Path, target);
                    SaveAndCommit(_base[entry.Id] with { Name = name, ParentId = parentId, Path = target });
                    if (entry.Kind == EntryKind.Folder && parentId != entry.ParentId && _tree.NeedsInclusion(parentPath, _includedThisPass))
                    {
                        _includedThisPass.Add(target);
                        engine.IncludeHere(entry.Id, target);
                    }

                    _consumed.Add(target);
                    _moved++;
                    changed = true;
                    engine.AddActivity(ActivityKind.Moved, target, F("Auf dem Server verschoben (von {0})", "Moved on the server (from {0})", entry.Path));
                }
                catch (DriveApiException exception) when (!exception.IsUnauthorized)
                {
                    Problem(target, F("Verschieben auf dem Server ging nicht: {0}", "Moving on the server failed: {0}", exception.Message));
                    _refreshAgain = true;
                }
            }

            return changed;
        }

        // ---- the comparison ----

        private async Task PlanAsync()
        {
            foreach (var entry in _base.Values.OrderBy(e => SyncPath.Depth(e.Path)).ThenBy(e => e.Path, StringComparer.Ordinal).ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (!_base.ContainsKey(entry.Id) || IsSkipped(entry.Path))
                {
                    continue;
                }

                if (_tree.ExcludedIds.Contains(entry.Id) || _tree.IsExcludedPath(entry.Path))
                {
                    Deselect(entry);
                    continue;
                }

                var hasRemote = _tree.PathOf.TryGetValue(entry.Id, out var remotePath);
                var node = hasRemote ? _remote[entry.Id] : null;
                _local.TryGetValue(entry.Path, out var local);

                if (hasRemote && !SyncPath.Comparer.Equals(remotePath, entry.Path))
                {
                    // moved on the server while it changed here too: the server's place counts, the rest is compared from scratch
                    DropSubtree(entry);
                    continue;
                }

                if (node is not null && local is not null)
                {
                    await CompareBothAsync(entry, node, local);
                }
                else if (node is not null)
                {
                    PlanDeletedHere(entry, node, remotePath!);
                }
                else if (local is not null)
                {
                    await PlanRemovedThereAsync(entry, local);
                }
                else
                {
                    DropBase(entry.Id);
                }
            }

            foreach (var (path, node) in _tree.ByPath.OrderBy(p => SyncPath.Depth(p.Key)).ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (_base.ContainsKey(node.Id) || IsSkipped(path))
                {
                    continue;
                }

                await PlanNewThereAsync(path, node);
            }

            foreach (var local in _local.Values.OrderBy(l => SyncPath.Depth(l.Path)).ToList())
            {
                if (_consumed.Contains(local.Path) || _basePaths.ContainsKey(local.Path) || _tree.ByPath.ContainsKey(local.Path) || IsSkipped(local.Path))
                {
                    continue;
                }

                if (local.Kind == EntryKind.Folder)
                {
                    _remoteFolders.Add(local.Path);
                }
                else if (!local.IsPlaceholder)
                {
                    if (IsUnstable(local))
                    {
                        _deferred = true;
                        continue;
                    }

                    _uploads.Add(new Upload(local.Path, local, null));
                }
            }
        }

        private async Task CompareBothAsync(BaseEntry entry, RemoteNode node, LocalEntry local)
        {
            _consumed.Add(entry.Path);
            if (local.Kind != entry.Kind || node.Kind != entry.Kind)
            {
                Problem(entry.Path, T("Hier ist eine Datei, dort ein Ordner (oder umgekehrt) – bitte eins umbenennen.", "A file here, a folder there (or the other way around) – please rename one."));
                return;
            }

            if (entry.Kind == EntryKind.Folder)
            {
                if (entry.Name != node.Name || entry.ParentId != node.ParentId)
                {
                    SaveBase(entry with { Name = node.Name, ParentId = node.ParentId });
                }

                if (local.NeedsCommit)
                {
                    Commit(_base[entry.Id]);
                }

                return;
            }

            var remoteChanged = node.ETag != entry.ETag;
            var localChanged = !local.IsPlaceholder && (local.Size != entry.LocalSize || local.Mtime != entry.LocalMtime);
            if (localChanged && local.Size == entry.Size && entry.Sha256 is not null && !IsUnstable(local)
                && await HashOrNullAsync(local.Path) is { } same && string.Equals(same, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // only touched (the same bytes)
                localChanged = false;
                if (!remoteChanged)
                {
                    SaveBase(entry with { LocalMtime = local.Mtime, LocalSize = local.Size });
                }
            }

            if (!localChanged && !remoteChanged)
            {
                if (local.NeedsCommit)
                {
                    Commit(_base[entry.Id]);
                }

                return;
            }

            if (!localChanged)
            {
                _downloads.Add(new Download(node, entry.Path, local));
                return;
            }

            if (IsUnstable(local))
            {
                _deferred = true;
                return;
            }

            if (!remoteChanged)
            {
                _uploads.Add(new Upload(entry.Path, local, entry));
                return;
            }

            if (await HashOrNullAsync(local.Path) is { } sha && string.Equals(sha, node.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                SaveAndCommit(FromNode(node, entry.Path, local));
                return;
            }

            _conflictCopies.Add((entry.Path, local));
            _downloads.Add(new Download(node, entry.Path, null));
        }

        /// <summary>The item is gone here but still on the server: deleted here → into the trash there, unless it changed there (then it comes back).</summary>
        private void PlanDeletedHere(BaseEntry entry, RemoteNode node, string remotePath)
        {
            var restore = engine._restoreIds.Remove(entry.Id);
            if (entry.Kind == EntryKind.File)
            {
                if (restore || node.ETag != entry.ETag)
                {
                    _downloads.Add(new Download(node, remotePath, null));
                    return;
                }

                _remoteTrash.Add(entry);
                return;
            }

            var changedBelow = _tree.ByPath.Where(p => SyncPath.IsAtOrBelow(p.Key, remotePath) && !SyncPath.Comparer.Equals(p.Key, remotePath))
                .Any(p => !_base.TryGetValue(p.Value.Id, out var below) || below.ETag != p.Value.ETag || _local.ContainsKey(p.Key) || engine._restoreIds.Contains(p.Value.Id));
            if (restore || changedBelow)
            {
                _localFolders.Add((node, remotePath));
                return;
            }

            _remoteTrash.Add(entry);
            _skipBelow.Add(entry.Path);
        }

        /// <summary>The item is gone on the server but still here: removed there → into the system's trash here, unless it changed here (then it is uploaded again).</summary>
        private async Task PlanRemovedThereAsync(BaseEntry entry, LocalEntry local)
        {
            _consumed.Add(entry.Path);
            if (engine._keepIds.Remove(entry.Id))
            {
                DropBase(entry.Id);
                _consumed.Remove(entry.Path);
                return;
            }

            if (entry.Kind == EntryKind.File)
            {
                if (await ChangedHereAsync(entry, local))
                {
                    DropBase(entry.Id);
                    _consumed.Remove(entry.Path);
                    return;
                }

                _localRecycle.Add(entry);
                return;
            }

            foreach (var below in _local.Values.Where(l => SyncPath.IsAtOrBelow(l.Path, entry.Path) && !SyncPath.Comparer.Equals(l.Path, entry.Path)))
            {
                if (!_basePaths.TryGetValue(below.Path, out var id) || await ChangedHereAsync(_base[id], below) || engine._keepIds.Contains(id))
                {
                    // something new or changed inside: the folder stays (and is made on the server again)
                    DropBase(entry.Id);
                    _consumed.Remove(entry.Path);
                    return;
                }
            }

            _localRecycle.Add(entry);
            _skipBelow.Add(entry.Path);
        }

        private async Task PlanNewThereAsync(string path, RemoteNode node)
        {
            if (!_local.TryGetValue(path, out var local))
            {
                if (node.Kind == EntryKind.Folder)
                {
                    _localFolders.Add((node, path));
                }
                else
                {
                    _downloads.Add(new Download(node, path, null));
                }

                return;
            }

            _consumed.Add(path);
            if (local.Kind != node.Kind)
            {
                Problem(path, T("Hier ist eine Datei, dort ein Ordner (oder umgekehrt) – bitte eins umbenennen.", "A file here, a folder there (or the other way around) – please rename one."));
                return;
            }

            if (node.Kind == EntryKind.Folder)
            {
                SaveAndCommit(FromNode(node, path, local));
                return;
            }

            if (IsUnstable(local))
            {
                _deferred = true;
                return;
            }

            if (local.Size == node.Size && await HashOrNullAsync(path) is { } sha && string.Equals(sha, node.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                SaveAndCommit(FromNode(node, path, local));
                return;
            }

            _conflictCopies.Add((path, local));
            _downloads.Add(new Download(node, path, null));
        }

        /// <summary>A folder no longer selected: unchanged copies go (they are on the server), a change stays here.</summary>
        private void Deselect(BaseEntry entry)
        {
            var below = _base.Values.Where(e => SyncPath.IsAtOrBelow(e.Path, entry.Path)).OrderByDescending(e => SyncPath.Depth(e.Path)).ToList();
            var kept = 0;
            foreach (var item in below)
            {
                var local = _replica.Stat(item.Path);
                try
                {
                    if (local is { Kind: EntryKind.File } && (local.Size != item.LocalSize || local.Mtime != item.LocalMtime))
                    {
                        kept++;
                    }
                    else if (local is not null)
                    {
                        _replica.RemoveCopy(item.Path);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    kept++;
                    Problem(item.Path, F("Kann nicht entfernt werden: {0}", "Can’t be removed: {0}", exception.Message));
                }

                DropBase(item.Id);
            }

            _skipBelow.Add(entry.Path);
            engine.AddActivity(ActivityKind.Info, entry.Path,
                kept == 0 ? T("Nicht mehr ausgewählt – nur noch auf dem Server.", "No longer selected – only on the server now.")
                : kept == 1 ? T("Nicht mehr ausgewählt – 1 geänderte Datei bleibt hier, wird aber nicht mehr abgeglichen.", "No longer selected – 1 changed file stays here but is no longer synced.")
                : F("Nicht mehr ausgewählt – {0} geänderte Dateien bleiben hier, werden aber nicht mehr abgeglichen.", "No longer selected – {0} changed files stay here but are no longer synced.", kept));
        }

        // ---- the mass-delete guard ----

        private MassDeletePrompt? GuardDeletions()
        {
            var local = _remoteTrash.Sum(Files);
            var remote = _localRecycle.Sum(Files);
            var total = local + remote;
            var files = Math.Max(1, _base.Values.Count(e => e.Kind == EntryKind.File));
            var tooMany = total > _options.MassDeleteLimit || (total >= _options.MassDeleteMinimum && total > _options.MassDeleteShare * files);
            lock (engine._gate)
            {
                if (!tooMany || engine._massDeleteApproved)
                {
                    engine._massDeleteApproved = false;
                    engine._massDelete = null;
                    engine._pendingLocalDeletes.Clear();
                    engine._pendingRemoteRemovals.Clear();
                    return null;
                }

                var examples = _remoteTrash.Concat(_localRecycle).Select(e => e.Path).Take(5).ToList();
                var prompt = new MassDeletePrompt(local, remote, examples);
                engine._massDelete = prompt;
                engine._pendingLocalDeletes.Clear();
                engine._pendingLocalDeletes.UnionWith(_remoteTrash.SelectMany(SubtreeIds));
                engine._pendingRemoteRemovals.Clear();
                engine._pendingRemoteRemovals.UnionWith(_localRecycle.SelectMany(SubtreeIds));
                _remoteTrash.Clear();
                _localRecycle.Clear();
                Log.Warning($"Mass-delete guard: {local} deleted here, {remote} removed on the server – waiting for the person");
                engine.AddActivity(ActivityKind.Info, "", F("{0} Dateien sollen gelöscht werden – MatDrive wartet auf deine Bestätigung.", "{0} files are about to be deleted – MatDrive is waiting for your confirmation.", total));
                return prompt;
            }
        }

        private int Files(BaseEntry entry) =>
            entry.Kind == EntryKind.File ? 1 : _base.Values.Count(e => e.Kind == EntryKind.File && SyncPath.IsAtOrBelow(e.Path, entry.Path));

        private IEnumerable<long> SubtreeIds(BaseEntry entry) => _base.Values.Where(e => SyncPath.IsAtOrBelow(e.Path, entry.Path)).Select(e => e.Id).ToList();

        // ---- doing it ----

        private async Task MakeFoldersAsync()
        {
            foreach (var (node, path) in _localFolders.OrderBy(f => SyncPath.Depth(f.Path)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    _replica.CreateFolder(path);
                    var local = _replica.Stat(path) ?? new LocalEntry(path, EntryKind.Folder, 0, 0);
                    _local[path] = local;
                    SaveAndCommit(FromNode(node, path, local));
                    Done();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Problem(path, F("Der Ordner kann nicht angelegt werden: {0}", "The folder can’t be created: {0}", exception.Message));
                }
            }

            foreach (var path in _remoteFolders.OrderBy(SyncPath.Depth))
            {
                ct.ThrowIfCancellationRequested();
                if (await EnsureRemoteFolderAsync(path) is not null)
                {
                    Done();
                }
            }
        }

        private Task MakeConflictCopiesAsync()
        {
            foreach (var (path, local) in _conflictCopies)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var copy = ConflictCopy(path);
                    _replica.Move(path, copy);
                    _local.Remove(path);
                    var entry = _replica.Stat(copy) ?? local with { Path = copy };
                    _local[copy] = entry;
                    _uploads.Add(new Upload(copy, entry, null));
                    _conflicts++;
                    engine.AddActivity(ActivityKind.Conflict, copy, F("Beide geändert – deine Fassung heißt jetzt „{0}“.", "Both changed – your version is now called “{0}”.", SyncPath.Name(copy)));
                    Done();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Problem(path, F("Konfliktkopie ging nicht: {0}", "Conflict copy failed: {0}", exception.Message));
                    _downloads.RemoveAll(d => SyncPath.Comparer.Equals(d.Path, path));
                }
            }

            return Task.CompletedTask;
        }

        private async Task TransferAsync()
        {
            var work = _downloads.Select(d => (Size: d.Node.Size, Run: (Func<Task>)(() => DownloadAsync(d))))
                .Concat(_uploads.Select(u => (Size: u.Entry.Size, Run: (Func<Task>)(() => UploadAsync(u)))))
                .OrderBy(w => w.Size).ToList();
            if (work.Count == 0)
            {
                return;
            }

            using var slots = new SemaphoreSlim(Math.Max(1, _options.MaxParallelTransfers));
            var tasks = work.Select(async w =>
            {
                await slots.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested(); // a slot a paused transfer gave back starts no other
                    await w.Run();
                }
                finally
                {
                    slots.Release();
                }
            }).ToList();
            await Task.WhenAll(tasks);
        }

        private async Task DownloadAsync(Download download)
        {
            var (node, path, expected) = download;
            try
            {
                var local = await PutAsync(node, path, expected);
                SaveBase(FromNode(node, path, local));
                Interlocked.Increment(ref _downloaded);
                engine.AddActivity(ActivityKind.Downloaded, path, local.IsPlaceholder
                    ? F("Nur online ({0}) – wird beim Öffnen geladen", "Online only ({0}) – downloaded when opened", Size(node.Size))
                    : node.Kind == EntryKind.File ? F("Heruntergeladen ({0})", "Downloaded ({0})", Size(node.Size)) : T("Angelegt", "Created"));
            }
            catch (LocalChangedException)
            {
                // changed here while it was on its way: the person's file becomes the conflict copy, the server's takes the name
                try
                {
                    var copy = ConflictCopy(path);
                    _replica.Move(path, copy);
                    var local = await PutAsync(node, path, null);
                    SaveBase(FromNode(node, path, local));
                    Interlocked.Increment(ref _conflicts);
                    engine.AddActivity(ActivityKind.Conflict, copy, F("Beide geändert – deine Fassung heißt jetzt „{0}“.", "Both changed – your version is now called “{0}”.", SyncPath.Name(copy)));
                    if (_replica.Stat(copy) is { } entry)
                    {
                        await UploadAsync(new Upload(copy, entry, null));
                    }
                }
                catch (Exception exception) when (IsItemError(exception))
                {
                    Problem(path, Message(exception));
                }
            }
            catch (DriveApiException exception) when (exception.IsNotFound)
            {
                _refreshAgain = true; // gone on the server meanwhile: the next pass knows
            }
            catch (Exception exception) when (IsItemError(exception))
            {
                Problem(path, F("Herunterladen ging nicht: {0}", "Download failed: {0}", Message(exception)));
            }
            finally
            {
                Done(path);
            }
        }

        private async Task<LocalEntry> PutAsync(RemoteNode node, string path, LocalEntry? expected)
        {
            var progress = new Progress(this, path, TransferDirection.Download, node.Size);
            return await _replica.PutFileAsync(path, new RemoteFile(node.Id, node.Name, node.Size, node.ETag, node.Sha256, node.Modified), new RemoteContent(_client, node.Id),
                expected, progress, ct);
        }

        private async Task UploadAsync(Upload upload)
        {
            var path = upload.Path;
            if (engine._quotaFull)
            {
                Problem(path, T("Der Speicherplatz ist voll – Hochladen pausiert.", "Your storage is full – uploads paused."));
                Done(path);
                return;
            }

            try
            {
                var before = _replica.Stat(path);
                if (before is null || before.Kind != EntryKind.File || before.Size != upload.Entry.Size || before.Mtime != upload.Entry.Mtime)
                {
                    _deferred = true; // changed since the scan
                    return;
                }

                DriveItem item;
                if (upload.Base is { } entry)
                {
                    item = await SendAsync(path, before, entry.Id, entry.ETag ?? DriveContract.AnyVersion, null, null);
                }
                else
                {
                    var parentPath = SyncPath.Parent(path);
                    long? parentId = null;
                    if (parentPath is not null)
                    {
                        if (!_basePaths.TryGetValue(parentPath, out var parent) || _base[parent].Kind != EntryKind.Folder)
                        {
                            _deferred = true;
                            return;
                        }

                        parentId = parent;
                    }

                    item = await SendAsync(path, before, null, null, parentId, SyncPath.Name(path));
                }

                _db.ApplyRemote([RemoteNode.From(item)], []);
                var node = RemoteNode.From(item);
                SaveAndCommit(FromNode(node, path, before));
                Interlocked.Increment(ref _uploaded);
                engine.AddActivity(upload.Base is null ? ActivityKind.Created : ActivityKind.Uploaded, path,
                    upload.Base is null ? F("Hochgeladen ({0})", "Uploaded ({0})", Size(item.Size)) : F("Neue Fassung hochgeladen ({0})", "New version uploaded ({0})", Size(item.Size)));
            }
            catch (DriveApiException exception) when (exception.IsChangedMeanwhile && upload.Base is not null)
            {
                await ResolveChangedMeanwhileAsync(upload, exception.Current);
            }
            catch (DriveApiException exception) when (exception.IsNotFound && upload.Base is not null)
            {
                DropBase(upload.Base.Id); // gone on the server meanwhile: uploaded again as a new file
                _refreshAgain = true;
            }
            catch (DriveApiException exception) when (exception.IsNameTaken)
            {
                if (exception.Current is { Kind: DriveItemKind.File } current && await HashOrNullAsync(path) is { } sha
                    && string.Equals(sha, current.Sha256, StringComparison.OrdinalIgnoreCase) && _replica.Stat(path) is { } now)
                {
                    _db.ApplyRemote([RemoteNode.From(current)], []);
                    SaveAndCommit(FromNode(RemoteNode.From(current), path, now));
                }
                else
                {
                    _refreshAgain = true;
                    _deferred = true;
                }
            }
            catch (DriveApiException exception) when (exception.IsQuotaFull)
            {
                engine._quotaFull = true;
                engine._quotaCheckedAt = DateTimeOffset.UtcNow;
                Problem(path, T("Der Speicherplatz ist voll – Hochladen pausiert, bis wieder Platz ist.", "Your storage is full – uploads paused until there is room again."));
            }
            catch (IOException exception) when (exception is not LocalChangedException && File.Exists(SyncPath.Full(_replica.Root, path)))
            {
                _deferred = true; // in use by another program: later
                Log.Info($"{path} is in use ({exception.Message}): later");
            }
            catch (Exception exception) when (IsItemError(exception))
            {
                Problem(path, F("Hochladen ging nicht: {0}", "Upload failed: {0}", Message(exception)));
            }
            finally
            {
                Done(path);
            }
        }

        /// <summary>412: the file changed on the server since its base – the local version becomes the conflict copy, the server's takes the name.</summary>
        private async Task ResolveChangedMeanwhileAsync(Upload upload, DriveItem? current)
        {
            var path = upload.Path;
            current ??= await _client.GetItemAsync(upload.Base!.Id, ct);
            var node = RemoteNode.From(current);
            if (await HashOrNullAsync(path) is { } sha && string.Equals(sha, node.Sha256, StringComparison.OrdinalIgnoreCase) && _replica.Stat(path) is { } same)
            {
                SaveAndCommit(FromNode(node, path, same));
                return;
            }

            var copy = ConflictCopy(path);
            _replica.Move(path, copy);
            var local = await PutAsync(node, path, null);
            _db.ApplyRemote([node], []);
            SaveBase(FromNode(node, path, local));
            Interlocked.Increment(ref _conflicts);
            engine.AddActivity(ActivityKind.Conflict, copy, F("Beide geändert – deine Fassung heißt jetzt „{0}“.", "Both changed – your version is now called “{0}”.", SyncPath.Name(copy)));
            if (_replica.Stat(copy) is { } entry)
            {
                await UploadAsync(new Upload(copy, entry, null));
            }
        }

        /// <summary>One request up to the limit, else in pieces – resumed from what the server has after a broken connection or a restart (the <c>Upload</c> table).</summary>
        private async Task<DriveItem> SendAsync(string path, LocalEntry local, long? itemId, string? ifMatch, long? parentId, string? name)
        {
            var progress = new Progress(this, path, TransferDirection.Upload, local.Size);
            await using var stream = _replica.OpenRead(path);
            if (local.Size <= _options.SimpleUploadLimit)
            {
                return itemId is { } id
                    ? await _client.SaveContentAsync(id, stream, local.Size, ifMatch!, progress, ct)
                    : await _client.CreateFileAsync(parentId, name!, stream, local.Size, DriveNameConflict.Fail, progress, ct);
            }

            DriveUploadState? state = null;
            if (_db.FindUpload(path) is { } pending && pending.Size == local.Size && pending.LocalMtime == local.Mtime && pending.ItemId == itemId
                && pending.IfMatch == ifMatch && pending.ParentId == parentId && pending.Name == name)
            {
                try
                {
                    state = await _client.GetUploadAsync(pending.UploadId, ct);
                    Log.Info($"Resuming the upload of {path} at {state.Received} of {state.Size} bytes");
                }
                catch (DriveApiException exception) when (exception.IsNotFound)
                {
                    state = null;
                }
            }

            if (state is null)
            {
                state = await _client.StartUploadAsync(new DriveUploadRequest(local.Size, parentId, name, itemId, ifMatch), ct);
                _db.SaveUpload(new StateDb.PendingUpload(path, state.Id, local.Size, local.Mtime, itemId, ifMatch, parentId, name));
            }

            var chunk = state.ChunkBytes > 0 ? Math.Min(state.ChunkBytes, DriveContract.MaxChunkBytes) : _options.ChunkSize;
            var received = state.Received;
            while (received < local.Size)
            {
                ct.ThrowIfCancellationRequested();
                stream.Position = received;
                var length = Math.Min(chunk, local.Size - received);
                var answer = await _client.SendChunkAsync(state.Id, received, stream, length, ct);
                received = answer.Received;
                progress.Report(received);
            }

            var item = await _client.FinishUploadAsync(state.Id, ct);
            _db.DeleteUpload(path);
            return item;
        }

        private async Task DeleteAsync()
        {
            foreach (var entry in _remoteTrash.OrderBy(e => SyncPath.Depth(e.Path)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    try
                    {
                        await _client.TrashAsync(entry.Id, ct);
                    }
                    catch (DriveApiException exception) when (exception.IsNotFound)
                    {
                        // gone already
                    }

                    var ids = SubtreeIds(entry).ToList();
                    _db.ApplyRemote([], ids);
                    foreach (var id in ids)
                    {
                        DropBase(id);
                    }

                    _deleted++;
                    engine.AddActivity(ActivityKind.DeletedHere, entry.Path, T("Hier gelöscht – auf dem Server im Papierkorb.", "Deleted here – in the trash on the server."));
                }
                catch (Exception exception) when (IsItemError(exception))
                {
                    Problem(entry.Path, F("Löschen auf dem Server ging nicht: {0}", "Deleting on the server failed: {0}", Message(exception)));
                }
                finally
                {
                    Done();
                }
            }

            foreach (var entry in _localRecycle.OrderByDescending(e => SyncPath.Depth(e.Path)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    _replica.Recycle(entry.Path);
                    foreach (var id in SubtreeIds(entry).ToList())
                    {
                        DropBase(id);
                    }

                    _deleted++;
                    engine.AddActivity(ActivityKind.DeletedThere, entry.Path, T("Auf dem Server entfernt – hier im Papierkorb.", "Removed on the server – in the trash here."));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Problem(entry.Path, F("Kann nicht in den Papierkorb: {0}", "Can’t move to the trash: {0}", exception.Message));
                }
                finally
                {
                    Done();
                }
            }
        }

        private void Finish(MassDeletePrompt? prompt)
        {
            var previous = engine._problems;
            foreach (var (path, message) in _problems)
            {
                if (!previous.TryGetValue(path, out var before) || before != message)
                {
                    engine.AddActivity(ActivityKind.Error, path, message);
                }
            }

            engine._problems = new Dictionary<string, string>(_problems, StringComparer.Ordinal);
            var errors = _problems.Count;
            if (_pending > 0 || _downloaded + _uploaded + _deleted + _moved + _conflicts > 0 || engine._lastSync is null)
            {
                engine._lastSync = DateTimeOffset.Now;
            }

            var quota = engine._quota;
            SyncStatus status;
            if (prompt is not null)
            {
                status = new SyncStatus(SyncState.Error, F("{0} Dateien sollen gelöscht werden – bitte bestätigen", "{0} files are about to be deleted – please confirm", prompt.Total)) { MassDelete = prompt };
            }
            else if (engine._quotaFull)
            {
                status = new SyncStatus(SyncState.Error, T("Der Speicherplatz ist voll – Hochladen pausiert", "Your storage is full – uploads paused")) { QuotaFull = true };
            }
            else if (errors > 0)
            {
                status = new SyncStatus(SyncState.Error, errors == 1 ? T("1 Element nicht synchronisiert", "1 item not synced") : F("{0} Elemente nicht synchronisiert", "{0} items not synced", errors));
            }
            else if (_deferred)
            {
                status = new SyncStatus(SyncState.Syncing, T("Warte auf Dateien, die gerade geschrieben werden …", "Waiting for files that are being written …"));
            }
            else
            {
                status = new SyncStatus(SyncState.UpToDate, T("Aktuell", "Up to date"));
            }

            engine.SetStatus(status with { LastSync = engine._lastSync, UsedBytes = quota?.UsedBytes, QuotaBytes = quota?.QuotaBytes, ErrorCount = errors });
        }

        // ---- helpers ----

        /// <summary>The id of a folder of the server for a local folder path; missing folders are made on the server (and noted in the base).</summary>
        private async Task<long?> EnsureRemoteFolderAsync(string path)
        {
            if (_basePaths.TryGetValue(path, out var known))
            {
                return _base[known].Kind == EntryKind.Folder ? known : null;
            }

            var parentPath = SyncPath.Parent(path);
            long? parentId = null;
            if (parentPath is not null)
            {
                parentId = await EnsureRemoteFolderAsync(parentPath);
                if (parentId is null)
                {
                    return null;
                }
            }

            var name = SyncPath.Name(path);
            DriveItem item;
            try
            {
                item = await _client.CreateFolderAsync(parentId, name, ct);
            }
            catch (DriveApiException exception) when (exception.IsNameTaken && exception.Current is { Kind: DriveItemKind.Folder } current)
            {
                item = current;
            }
            catch (DriveApiException exception) when (exception.IsQuotaFull || exception.Status is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
            {
                Problem(path, F("Der Ordner kann auf dem Server nicht angelegt werden: {0}", "The folder can’t be created on the server: {0}", exception.Message));
                _refreshAgain = true;
                return null;
            }

            var node = RemoteNode.From(item);
            _db.ApplyRemote([node], []);
            SaveAndCommit(FromNode(node, path, _replica.Stat(path) ?? new LocalEntry(path, EntryKind.Folder, 0, 0)));
            if (_tree.NeedsInclusion(parentPath, _includedThisPass))
            {
                _includedThisPass.Add(path);
                engine.IncludeHere(item.Id, path);
            }

            engine.AddActivity(ActivityKind.Created, path, T("Ordner auf dem Server angelegt", "Folder created on the server"));
            return item.Id;
        }

        private async Task CheckQuotaAsync()
        {
            var now = DateTimeOffset.UtcNow;
            if (engine._quota is not null && now - engine._quotaCheckedAt < (engine._quotaFull ? _options.QuotaRecheck : TimeSpan.FromMinutes(10)))
            {
                return;
            }

            try
            {
                engine._quota = await _client.GetQuotaAsync(ct);
                engine._quotaCheckedAt = now;
                if (engine._quotaFull && (engine._quota.QuotaBytes is null || engine._quota.UsedBytes < engine._quota.QuotaBytes))
                {
                    engine._quotaFull = false;
                    engine.AddActivity(ActivityKind.Info, "", T("Wieder Platz auf dem Server – Hochladen geht weiter.", "Room on the server again – uploads resume."));
                }
            }
            catch (DriveApiException exception) when (!exception.IsUnauthorized)
            {
                // a server without the quota route: no space shown
            }
        }

        private async Task<bool> ChangedHereAsync(BaseEntry entry, LocalEntry local)
        {
            if (entry.Kind == EntryKind.Folder || local.IsPlaceholder)
            {
                return false;
            }

            if (local.Size == entry.LocalSize && local.Mtime == entry.LocalMtime)
            {
                return false;
            }

            return local.Size != entry.Size || entry.Sha256 is null
                || await HashOrNullAsync(local.Path) is not { } sha || !string.Equals(sha, entry.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        private async Task<string?> HashOrNullAsync(string path)
        {
            lock (_gate)
            {
                if (_hashes.TryGetValue(path, out var known))
                {
                    return known;
                }
            }

            try
            {
                var sha = await _replica.HashAsync(path, ct);
                lock (_gate)
                {
                    _hashes[path] = sha;
                }

                return sha;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private bool IsUnstable(LocalEntry local) =>
            local.Kind == EntryKind.File && DateTime.UtcNow.Ticks - local.Mtime < _options.StableFor.Ticks && local.Mtime <= DateTime.UtcNow.Ticks;

        private string ConflictCopy(string path)
        {
            var parent = SyncPath.Parent(path);
            var name = SyncPath.Name(path);
            for (var attempt = 1; ; attempt++)
            {
                var copy = SyncPath.Combine(parent, NameRules.ConflictName(name, _options.DeviceName, DateTimeOffset.Now, attempt));
                if (_replica.Stat(copy) is null && !_basePaths.ContainsKey(copy) && !_tree.ByPath.ContainsKey(copy))
                {
                    return copy;
                }
            }
        }

        private bool IsSkipped(string path) => _skipBelow.Any(folder => SyncPath.IsAtOrBelow(path, folder) && !SyncPath.Comparer.Equals(path, folder));

        private static BaseEntry FromNode(RemoteNode node, string path, LocalEntry local) =>
            new(node.Id, node.ParentId, node.Kind, node.Name, path, node.ETag, node.Sha256, node.Modified, node.Size, local.Mtime, local.Size,
                local.IsPlaceholder ? ItemState.Placeholder : ItemState.Synced);

        private void SaveBase(BaseEntry entry)
        {
            lock (_gate)
            {
                if (_base.TryGetValue(entry.Id, out var old))
                {
                    _basePaths.Remove(old.Path);
                }

                _base[entry.Id] = entry;
                _basePaths[entry.Path] = entry.Id;
                _db.SaveBase(entry);
            }
        }

        private void SaveAndCommit(BaseEntry entry)
        {
            SaveBase(entry);
            Commit(entry);
        }

        /// <summary>Both sides agree on the item: the local side records it (files on demand: a placeholder in sync). A failure costs only the in-sync mark.</summary>
        private void Commit(BaseEntry entry)
        {
            try
            {
                _replica.Commit(entry.Path, entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Warning($"{entry.Path} is not marked in sync: {exception.Message}");
            }
        }

        private void DropBase(long id)
        {
            lock (_gate)
            {
                if (_base.Remove(id, out var old) && _basePaths.TryGetValue(old.Path, out var at) && at == id)
                {
                    _basePaths.Remove(old.Path);
                }

                _db.DeleteBase(id);
            }
        }

        private void DropSubtree(BaseEntry entry)
        {
            foreach (var below in _base.Values.Where(e => SyncPath.IsAtOrBelow(e.Path, entry.Path)).ToList())
            {
                DropBase(below.Id);
            }
        }

        private void RebaseSubtree(string from, string to)
        {
            foreach (var below in _base.Values.Where(e => SyncPath.IsAtOrBelow(e.Path, from) && !SyncPath.Comparer.Equals(e.Path, from)).ToList())
            {
                SaveBase(below with { Path = SyncPath.Rebase(below.Path, from, to) });
            }
        }

        private void MoveLocalKeys(string from, string to)
        {
            foreach (var key in _local.Keys.Where(k => SyncPath.IsAtOrBelow(k, from)).ToList())
            {
                var entry = _local[key];
                _local.Remove(key);
                var path = SyncPath.Rebase(key, from, to);
                _local[path] = entry with { Path = path };
            }
        }

        private void Problem(string path, string message)
        {
            lock (_gate)
            {
                _problems[path] = message;
            }
        }

        private void Done(string? transfer = null)
        {
            lock (_gate)
            {
                _pending = Math.Max(0, _pending - 1);
                if (transfer is not null)
                {
                    _transfers.Remove(transfer);
                }
            }

            ReportProgress(force: true);
        }

        private void ReportProgress(bool force)
        {
            var now = Environment.TickCount64;
            if (!force && now - Interlocked.Read(ref _lastProgress) < 250)
            {
                return;
            }

            Interlocked.Exchange(ref _lastProgress, now);
            List<TransferProgress> transfers;
            int pending;
            lock (_gate)
            {
                transfers = _transfers.Values.ToList();
                pending = _pending;
            }

            if (pending == 0 && transfers.Count == 0)
            {
                return;
            }

            engine.SetStatus(new SyncStatus(SyncState.Syncing, F("Synchronisiere {0} …", "Syncing {0} …", Texts(pending)))
            {
                Pending = pending,
                Transfers = transfers,
                LastSync = engine._lastSync,
                UsedBytes = engine._quota?.UsedBytes,
                QuotaBytes = engine._quota?.QuotaBytes,
            });
        }

        private static bool IsItemError(Exception exception) =>
            exception is IOException or UnauthorizedAccessException or CryptographicException
            || (exception is DriveApiException api && !api.IsUnauthorized);

        private static string Message(Exception exception) => exception.Message;

        private static string Texts(int count) => count == 1 ? T("1 Element", "1 item") : F("{0} Elemente", "{0} items", count);

        private static string Size(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
        };

        /// <summary>The progress of one transfer into the status (at most every 250 ms).</summary>
        private sealed class Progress(Pass pass, string path, TransferDirection direction, long size) : IProgress<long>
        {
            public void Report(long value)
            {
                lock (pass._gate)
                {
                    pass._transfers[path] = new TransferProgress(path, direction, size, value);
                }

                pass.ReportProgress(force: false);
            }
        }

    }
}
