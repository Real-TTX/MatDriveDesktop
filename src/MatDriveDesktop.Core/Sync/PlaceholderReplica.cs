using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Platform.Windows.CloudFiles;
using Microsoft.Win32.SafeHandles;
using static MatDriveDesktop.Core.Platform.Windows.CloudFiles.CldApi;

namespace MatDriveDesktop.Core.Sync;

/// <summary>What a <see cref="PlaceholderReplica"/> is told besides the folder.</summary>
public sealed record PlaceholderOptions
{
    /// <summary>"Alle Dateien herunterladen": the root is pinned, every file is downloaded (and kept up to date).</summary>
    public bool AlwaysLocal { get; init; }

    /// <summary>A read of this process never hydrates a placeholder by accident (a hash, a scan of another program in the process): only explicit hydration.</summary>
    public bool BlockSelfImplicitHydration { get; init; } = true;

    /// <summary>How many pinned files are downloaded at once by the scan.</summary>
    public int ParallelHydrations { get; init; } = 2;
}

/// <summary>
/// The local side of the Windows files on demand (docs/DESIGN.md "Windows: files on demand"): the sync folder is a cloud sync root (registered by
/// <see cref="CloudSyncRoot"/>), this connects to it (<c>CfConnectSyncRoot</c>) and keeps its placeholders.
/// <list type="bullet">
/// <item><see cref="PutFileAsync"/> makes a placeholder (<c>CfCreatePlaceholders</c>, marked in sync, identity = item id + ETag + SHA-256) or brings an existing
/// one to the server's new version (<c>CfUpdatePlaceholder</c> with the new size/time, dehydrated – <c>VERIFY_IN_SYNC</c>, so a local change is never thrown away:
/// it becomes a <see cref="LocalChangedException"/> → conflict copy). A pinned file (or a file below a pinned folder, or every file with
/// <see cref="PlaceholderOptions.AlwaysLocal"/>) is downloaded right away (<c>CfHydratePlaceholder</c>).</item>
/// <item>FETCH_DATA streams <c>/content</c> from the required offset (a range request) into TRANSFER_DATA in 4 KB-aligned pieces, reports the progress to Explorer and
/// stops on CANCEL_FETCH_DATA. NOTIFY_DELETE / NOTIFY_RENAME are acknowledged at once – the engine decides in its next pass (the rename is a hint for its move
/// detection).</item>
/// <item><see cref="Scan"/> reports a dehydrated file with <see cref="LocalEntry.IsPlaceholder"/> (never uploaded) and an item that is no placeholder yet with
/// <see cref="LocalEntry.NeedsCommit"/>; it also acts on Explorer's pins: "Immer auf diesem Gerät behalten" (pinned, not here) → downloaded in the background,
/// "Speicherplatz freigeben" (unpinned) → <c>CfDehydratePlaceholder</c>, then the unpin is forgotten (opening the file later keeps it here).</item>
/// <item><see cref="Commit"/> after an upload or an adoption: a plain file/folder becomes a placeholder (<c>CfConvertToPlaceholder</c>), a placeholder gets the new
/// identity – both marked in sync again (a local edit of a hydrated file cleared that until it was uploaded).</item>
/// <item>Removed on the server: a dehydrated file has nothing here and is deleted; a hydrated one becomes a plain file again (<c>CfRevertPlaceholder</c>) and goes
/// into the system's trash.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows10.0.17763")]
public sealed class PlaceholderReplica : ILocalReplica
{
    private const int ChunkSize = 1024 * 1024;
    private static int _exposed;

    private readonly IRecycleBin _recycleBin;
    private readonly Func<long, IRemoteContent> _contentOf;
    private readonly PlaceholderOptions _options;
    private readonly ConcurrentDictionary<long, Transfer> _transfers = new();
    private readonly ConcurrentDictionary<long, IProgress<long>> _progress = new();
    private readonly ConcurrentDictionary<string, byte> _hydrating = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _hydrationSlots;
    private readonly CancellationTokenSource _life = new();
    private readonly GCHandle _self;
    private readonly unsafe CallbackRegistration* _table;
    private readonly long _connectionKey;
    private FileSystemWatcher? _watcher;
    private Action<LocalChange>? _changed;
    private int _disposed;

    /// <summary>Connects to the sync root at <paramref name="root"/> (registered before); throws an <see cref="IOException"/> when Windows refuses.</summary>
    /// <param name="contentOf">The bytes of an item of the server (FETCH_DATA asks for them by the id in the placeholder's identity).</param>
    public unsafe PlaceholderReplica(string root, IRecycleBin recycleBin, Func<long, IRemoteContent> contentOf, PlaceholderOptions? options = null)
    {
        Root = Path.GetFullPath(root).TrimEnd('\\');
        _recycleBin = recycleBin;
        _contentOf = contentOf;
        _options = options ?? new PlaceholderOptions();
        _hydrationSlots = new SemaphoreSlim(Math.Max(1, _options.ParallelHydrations));
        ExposePlaceholders();
        Directory.CreateDirectory(Root);

        _self = GCHandle.Alloc(this);
        _table = (CallbackRegistration*)NativeMemory.AllocZeroed((nuint)(sizeof(CallbackRegistration) * 5));
        _table[0] = new CallbackRegistration { Type = CallbackFetchData, Callback = (nint)(delegate* unmanaged[Stdcall]<CallbackInfo*, CallbackParameters*, void>)&OnFetchData };
        _table[1] = new CallbackRegistration { Type = CallbackCancelFetchData, Callback = (nint)(delegate* unmanaged[Stdcall]<CallbackInfo*, CallbackParameters*, void>)&OnCancelFetchData };
        _table[2] = new CallbackRegistration { Type = CallbackNotifyDelete, Callback = (nint)(delegate* unmanaged[Stdcall]<CallbackInfo*, CallbackParameters*, void>)&OnNotifyDelete };
        _table[3] = new CallbackRegistration { Type = CallbackNotifyRename, Callback = (nint)(delegate* unmanaged[Stdcall]<CallbackInfo*, CallbackParameters*, void>)&OnNotifyRename };
        _table[4] = new CallbackRegistration { Type = CallbackNone, Callback = 0 };
        var flags = ConnectFlagRequireFullFilePath | (_options.BlockSelfImplicitHydration ? ConnectFlagBlockSelfImplicitHydration : 0);
        var result = CfConnectSyncRoot(Root, _table, GCHandle.ToIntPtr(_self), flags, out _connectionKey);
        if (result < 0)
        {
            NativeMemory.Free(_table);
            _self.Free();
            throw Failure(result, T("Der Cloud-Ordner lässt sich nicht verbinden (CfConnectSyncRoot)", "The cloud folder can’t be connected (CfConnectSyncRoot)"));
        }

        ApplyRootPin();
        Log.Info($"Files on demand connected in {Root}{(_options.AlwaysLocal ? " (every file kept here)" : "")}");
    }

    public string Root { get; }

    /// <summary>The files downloaded by FETCH_DATA since the start (tests, the log).</summary>
    public int Hydrations => _hydrationCount;

    private int _hydrationCount;

    // ---- the scan ----

    public IReadOnlyDictionary<string, LocalEntry> Scan(Func<string, EntryKind, bool> skip, Action<string, string> problems)
    {
        var result = new Dictionary<string, LocalEntry>(SyncPath.Comparer);
        var folders = new Stack<(string Full, string? Relative)>();
        folders.Push((Root, null));
        while (folders.Count > 0)
        {
            var (full, relative) = folders.Pop();
            if (List(full) is not { } children)
            {
                problems(relative ?? "", T("Der Ordner kann nicht gelesen werden.", "The folder can’t be read."));
                continue;
            }

            foreach (var child in children)
            {
                var name = SyncPath.Normalize(child.Name);
                if (IgnoreRules.IsIgnored(name) || (child.IsReparse && !child.IsCloud))
                {
                    continue; // ignored names and links (never followed)
                }

                var path = SyncPath.Combine(relative, name);
                var kind = child.IsDirectory ? EntryKind.Folder : EntryKind.File;
                if (skip(path, kind))
                {
                    continue;
                }

                if (NameRules.Problem(name) is { } problem)
                {
                    problems(path, problem);
                    continue;
                }

                var childFull = Path.Combine(full, child.Name);
                if (child.IsDirectory)
                {
                    result[path] = new LocalEntry(path, EntryKind.Folder, 0, 0, NeedsCommit: !child.IsCloud);
                    folders.Push((childFull, path));
                    continue;
                }

                result[path] = child.ToEntry(path);
                if (child.IsCloud)
                {
                    TendPin(childFull, child.Attributes);
                }
            }
        }

        return result;
    }

    public LocalEntry? Stat(string path)
    {
        if (path.Length == 0)
        {
            return Directory.Exists(Root) ? new LocalEntry("", EntryKind.Folder, 0, 0) : null;
        }

        return Find(SyncPath.Full(Root, path)) is { } found
            ? found.IsDirectory ? new LocalEntry(path, EntryKind.Folder, 0, 0, NeedsCommit: !found.IsCloud) : found.ToEntry(path)
            : null;
    }

    public Stream OpenRead(string path) =>
        new FileStream(SyncPath.Full(Root, path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>A placeholder in sync answers the SHA-256 of its identity (no download); anything else is read.</summary>
    public async Task<string> HashAsync(string path, CancellationToken ct)
    {
        var full = SyncPath.Full(Root, path);
        var found = Find(full);
        if (found is { IsCloud: true } && Info(full) is { InSync: true, Identity: { IsFolder: false, Sha256: { Length: 64 } sha } })
        {
            return sha.ToLowerInvariant();
        }

        if (found is { IsCloud: true } && CloudFilesRules.IsDehydrated(found.Value.Attributes))
        {
            throw new IOException(F("{0} ist nur online und nicht im Abgleich – keine Prüfsumme ohne Herunterladen.", "{0} is online only and not in sync – no checksum without downloading it.", path));
        }

        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    // ---- changes of the folder ----

    public void CreateFolder(string path) => Directory.CreateDirectory(SyncPath.Full(Root, path));

    public void Move(string from, string to)
    {
        var source = SyncPath.Full(Root, from);
        var target = SyncPath.Full(Root, to);
        var wasInSync = Info(source)?.InSync == true;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(source))
        {
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) && !string.Equals(source, target, StringComparison.Ordinal))
            {
                var between = source + ".matdrive-move";
                Directory.Move(source, between);
                Directory.Move(between, target);
            }
            else
            {
                Directory.Move(source, target);
            }
        }
        else
        {
            File.Move(source, target, overwrite: false);
        }

        if (wasInSync)
        {
            TrySetInSync(target);
        }
    }

    public void Recycle(string path)
    {
        var full = SyncPath.Full(Root, path);
        if (Directory.Exists(full))
        {
            Release(full);
            _recycleBin.Recycle(full);
            return;
        }

        if (Find(full) is not { } found)
        {
            return;
        }

        if (found.IsCloud && CloudFilesRules.IsDehydrated(found.Attributes))
        {
            File.Delete(full); // its bytes were never here: nothing of the person's is lost (the server keeps its trash)
            return;
        }

        if (found.IsCloud)
        {
            TryRevert(full, isDirectory: false);
        }

        _recycleBin.Recycle(full);
    }

    public void RemoveCopy(string path)
    {
        var full = SyncPath.Full(Root, path);
        if (File.Exists(full))
        {
            if ((File.GetAttributes(full) & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(full, File.GetAttributes(full) & ~FileAttributes.ReadOnly);
            }

            File.Delete(full);
        }
        else if (Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any())
        {
            Directory.Delete(full);
        }
    }

    /// <summary>A file of the server here: a placeholder (new or brought to the new version, without its bytes) – downloaded at once when it is to be kept here.</summary>
    public async Task<LocalEntry> PutFileAsync(string path, RemoteFile file, IRemoteContent content, LocalEntry? expected, IProgress<long>? progress, CancellationToken ct)
    {
        var full = SyncPath.Full(Root, path);
        var folder = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(folder);
        var now = Stat(path);
        if (!Same(now, expected))
        {
            throw new LocalChangedException(path);
        }

        var identity = PlaceholderIdentity.ForFile(file.Id, file.ETag, file.Sha256).ToBytes();
        var metadata = Metadata(file);
        bool keepHere;
        if (now is null)
        {
            CreatePlaceholder(folder, Path.GetFileName(full), metadata, identity);
            keepHere = _options.AlwaysLocal || IsPinnedBelow(folder);
            if (keepHere)
            {
                SetPin(full, PinStatePinned, recurse: false);
            }
        }
        else
        {
            if (now.Kind != EntryKind.File)
            {
                throw new LocalChangedException(path);
            }

            var info = Info(full);
            var attributes = Find(full)?.Attributes ?? 0;
            keepHere = CloudFilesRules.IsPinned(attributes) || (info?.PinState is null or PinStateUnspecified && (_options.AlwaysLocal || IsPinnedBelow(folder)));
            if (info is null)
            {
                // a plain file of the full sync (unchanged since the base): it becomes a placeholder of the new version
                ConvertToPlaceholder(full, identity, 0, isDirectory: false);
            }

            if (CloudFilesRules.IsPinned(attributes))
            {
                SetPin(full, PinStateUnspecified, recurse: false); // a pinned file refuses to lose its bytes
            }

            try
            {
                Update(full, metadata, identity, UpdateFlagDehydrate | UpdateFlagMarkInSync | (info is { InSync: true } ? UpdateFlagVerifyInSync : 0));
            }
            catch (IOException) when (info is not null && Info(full) is { InSync: false })
            {
                throw new LocalChangedException(path); // changed here meanwhile: the engine keeps it as a conflict copy
            }
            finally
            {
                if (CloudFilesRules.IsPinned(attributes) || keepHere)
                {
                    TrySetPin(full, PinStatePinned);
                }
            }
        }

        if (keepHere)
        {
            await HydrateAsync(full, file.Id, progress, ct);
        }

        return Stat(path) ?? throw new IOException(F("{0} fehlt nach dem Anlegen.", "{0} is missing after it was created.", path));
    }

    public void Commit(string path, BaseEntry entry)
    {
        var full = SyncPath.Full(Root, path);
        var isDirectory = entry.Kind == EntryKind.Folder;
        if (isDirectory ? !Directory.Exists(full) : !File.Exists(full))
        {
            return;
        }

        var wanted = isDirectory ? PlaceholderIdentity.ForFolder(entry.Id) : PlaceholderIdentity.ForFile(entry.Id, entry.ETag, entry.Sha256);
        var info = Info(full);
        if (info is null)
        {
            ConvertToPlaceholder(full, wanted.ToBytes(), ConvertFlagMarkInSync | (isDirectory ? ConvertFlagAlwaysFull : 0), isDirectory);
            return;
        }

        if (info.InSync && info.Identity == wanted)
        {
            return;
        }

        Update(full, null, wanted.ToBytes(), UpdateFlagMarkInSync | (isDirectory ? UpdateFlagDisableOnDemandPopulation : 0), isDirectory);
    }

    // ---- watching ----

    public void StartWatching(Action<LocalChange> changed)
    {
        StopWatching();
        _changed = changed;
        var watcher = new FileSystemWatcher(Root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
            InternalBufferSize = 64 * 1024,
        };
        watcher.Created += (_, e) => Report(e.FullPath, null);
        watcher.Changed += (_, e) => Report(e.FullPath, null);
        watcher.Deleted += (_, e) => Report(e.FullPath, null);
        watcher.Renamed += (_, e) => Report(e.FullPath, e.OldFullPath);
        watcher.Error += (_, e) =>
        {
            Log.Warning($"The watcher of the sync folder lost events ({e.GetException().Message}): a full scan follows");
            _changed?.Invoke(new LocalChange(""));
        };
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
    }

    public void StopWatching()
    {
        _changed = null;
        _watcher?.Dispose();
        _watcher = null;
    }

    public unsafe void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        StopWatching();
        _life.Cancel();
        foreach (var transfer in _transfers.Values)
        {
            transfer.Cancel.Cancel();
        }

        var result = CfDisconnectSyncRoot(_connectionKey);
        if (result < 0)
        {
            Log.Warning($"CfDisconnectSyncRoot: 0x{result:X8}");
        }

        NativeMemory.Free(_table);
        _self.Free();
    }

    /// <summary>
    /// The folder stops being a cloud folder (sign-out, uninstall): what is only online goes (it is on the server), what is here becomes a plain file again – then
    /// the folder keeps the person's files without MatDrive. Call <see cref="CloudSyncRoot.Unregister"/> afterwards.
    /// </summary>
    public static int Detach(string root)
    {
        ExposePlaceholders();
        root = Path.GetFullPath(root).TrimEnd('\\');
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var removed = 0;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                     .OrderByDescending(d => d.Length).Append(root))
        {
            if (List(directory) is not { } children)
            {
                continue;
            }

            foreach (var child in children.Where(c => c.IsCloud))
            {
                var full = Path.Combine(directory, child.Name);
                try
                {
                    if (!child.IsDirectory && CloudFilesRules.IsDehydrated(child.Attributes))
                    {
                        File.Delete(full);
                        removed++;
                    }
                    else
                    {
                        TryRevert(full, child.IsDirectory);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Log.Warning($"Detaching {full}: {exception.Message}");
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// The files whose bytes are not (all) here – what <see cref="Detach"/> would remove, and what the switch to a plain folder downloads first: their number and
    /// their size.
    /// </summary>
    public static (int Files, long Bytes) CountOnlineOnly(string root)
    {
        ExposePlaceholders();
        root = Path.GetFullPath(root).TrimEnd('\\');
        if (!Directory.Exists(root))
        {
            return (0, 0);
        }

        var files = 0;
        long bytes = 0;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Append(root))
        {
            foreach (var child in List(directory)?.Where(c => c.IsCloud && !c.IsDirectory && CloudFilesRules.IsDehydrated(c.Attributes)) ?? [])
            {
                if (IgnoreRules.IsIgnored(SyncPath.Normalize(child.Name)))
                {
                    continue;
                }

                files++;
                bytes += child.Size;
            }
        }

        return (files, bytes);
    }

    // ---- pins ----

    private void ApplyRootPin()
    {
        var pinned = CloudFilesRules.IsPinned((uint)File.GetAttributes(Root));
        if (_options.AlwaysLocal && !pinned)
        {
            TrySetPin(Root, PinStatePinned, recurse: true);
        }
        else if (!_options.AlwaysLocal && pinned)
        {
            TrySetPin(Root, PinStateUnspecified, recurse: true); // back from "Alle Dateien herunterladen": the files stay, Explorer may free them
        }
    }

    /// <summary>What Explorer's pin commands ask for (see <see cref="CloudFilesRules.PinActionFor"/>).</summary>
    private void TendPin(string full, uint attributes)
    {
        if (!CloudFilesRules.IsPinned(attributes) && !CloudFilesRules.IsUnpinned(attributes))
        {
            return;
        }

        var inSync = CloudFilesRules.IsUnpinned(attributes) && Info(full)?.InSync == true;
        switch (CloudFilesRules.PinActionFor(attributes, inSync))
        {
            case PinAction.Hydrate:
                QueueHydration(full);
                break;
            case PinAction.Dehydrate:
                try
                {
                    using (var handle = Open(full, WriteDac | FileReadAttributes, isDirectory: false))
                    {
                        Check(CfDehydratePlaceholder(handle, 0, -1, 0, 0), T("Speicherplatz freigeben", "Free up space"));
                    }

                    TrySetPin(full, PinStateUnspecified);
                    Log.Info($"Freed the space of {full}");
                }
                catch (IOException exception)
                {
                    Log.Info($"{full} keeps its bytes for now ({exception.Message})"); // open in a program: the next scan tries again
                }

                break;
            case PinAction.ClearUnpin:
                TrySetPin(full, PinStateUnspecified);
                break;
        }
    }

    private void QueueHydration(string full)
    {
        if (!_hydrating.TryAdd(full, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _hydrationSlots.WaitAsync(_life.Token);
                try
                {
                    await HydrateAsync(full, null, null, _life.Token);
                    Log.Info($"Downloaded the pinned {full}");
                }
                finally
                {
                    _hydrationSlots.Release();
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                Log.Info($"The pinned {full} is not downloaded yet ({exception.Message})");
            }
            finally
            {
                _hydrating.TryRemove(full, out _);
            }
        });
    }

    /// <summary>The bytes of a placeholder here, through this replica's own FETCH_DATA (<c>CfHydratePlaceholder</c>).</summary>
    private async Task HydrateAsync(string full, long? itemId, IProgress<long>? progress, CancellationToken ct)
    {
        if (itemId is { } id && progress is not null)
        {
            _progress[id] = progress;
        }

        try
        {
            await using var registration = ct.Register(() =>
            {
                foreach (var transfer in _transfers.Values.Where(t => string.Equals(t.FullPath, full, StringComparison.OrdinalIgnoreCase)))
                {
                    transfer.Cancel.Cancel();
                }
            });
            await Task.Run(() =>
            {
                using var handle = Open(full, FileReadAttributes | WriteDac, isDirectory: false);
                Check(CfHydratePlaceholder(handle, 0, -1, 0, 0), T("Herunterladen", "Download"));
            }, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            if (itemId is { } done)
            {
                _progress.TryRemove(done, out _);
            }
        }
    }

    private bool IsPinnedBelow(string folder)
    {
        for (var current = folder; current is not null && current.Length >= Root.Length; current = Path.GetDirectoryName(current))
        {
            uint attributes;
            try
            {
                attributes = (uint)File.GetAttributes(current);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            if (CloudFilesRules.IsPinned(attributes))
            {
                return true;
            }

            if (CloudFilesRules.IsUnpinned(attributes) || string.Equals(current, Root, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return false;
    }

    // ---- the callbacks ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnFetchData(CallbackInfo* info, CallbackParameters* parameters)
    {
        try
        {
            var request = new FetchRequest(info, parameters);
            if (From(info) is not { } replica || replica._disposed == 1)
            {
                request.Fail();
                return;
            }

            replica.StartTransfer(request);
        }
        catch (Exception exception)
        {
            Log.Error("FETCH_DATA failed", exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnCancelFetchData(CallbackInfo* info, CallbackParameters* parameters)
    {
        try
        {
            if (From(info) is { } replica && replica._transfers.TryGetValue(info->TransferKey, out var transfer))
            {
                transfer.Cancel.Cancel();
            }
        }
        catch (Exception exception)
        {
            Log.Error("CANCEL_FETCH_DATA failed", exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnNotifyDelete(CallbackInfo* info, CallbackParameters* parameters)
    {
        try
        {
            Acknowledge(info, OperationAckDelete);
            if (From(info) is { } replica && Text(info->NormalizedPath) is { } path)
            {
                var relative = CloudFilesRules.RelativeFromCallback(replica.Root, Text(info->VolumeDosName), path);
                if (relative is not null)
                {
                    replica._changed?.Invoke(new LocalChange(relative));
                }
            }
        }
        catch (Exception exception)
        {
            Log.Error("NOTIFY_DELETE failed", exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnNotifyRename(CallbackInfo* info, CallbackParameters* parameters)
    {
        try
        {
            Acknowledge(info, OperationAckRename);
            if (From(info) is { } replica)
            {
                var volume = Text(info->VolumeDosName);
                var from = CloudFilesRules.RelativeFromCallback(replica.Root, volume, Text(info->NormalizedPath));
                var to = CloudFilesRules.RelativeFromCallback(replica.Root, volume, Text(parameters->RenameTargetPath));
                if (to is not null)
                {
                    replica._changed?.Invoke(new LocalChange(to, from));
                }
                else if (from is not null)
                {
                    replica._changed?.Invoke(new LocalChange(from)); // moved out of the folder: gone here
                }
            }
        }
        catch (Exception exception)
        {
            Log.Error("NOTIFY_RENAME failed", exception);
        }
    }

    private static unsafe PlaceholderReplica? From(CallbackInfo* info) =>
        info->CallbackContext == 0 ? null : GCHandle.FromIntPtr(info->CallbackContext).Target as PlaceholderReplica;

    private static unsafe string? Text(char* value) => value is null ? null : new string(value);

    private static unsafe void Acknowledge(CallbackInfo* info, uint type)
    {
        var operation = OperationFor(info->ConnectionKey, info->TransferKey, RequestKeyOf(info), type);
        var parameters = new OperationParameters { ParamSize = OperationParameters.AckSize, CompletionStatus = StatusSuccess };
        var result = CfExecute(&operation, &parameters);
        if (result < 0)
        {
            Log.Warning($"Acknowledging a {(type == OperationAckDelete ? "delete" : "rename")} failed: 0x{result:X8}");
        }
    }

    private static unsafe long RequestKeyOf(CallbackInfo* info) => info->StructSize >= 152 ? info->RequestKey : 0;

    private static unsafe OperationInfo OperationFor(long connectionKey, long transferKey, long requestKey, uint type) => new()
    {
        // CF_OPERATION_INFO grew RequestKey in Windows 10 2004; an older Windows wants the shorter structure
        StructSize = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? (uint)sizeof(OperationInfo) : (uint)sizeof(OperationInfo) - 8,
        Type = type,
        ConnectionKey = connectionKey,
        TransferKey = transferKey,
        RequestKey = requestKey,
    };

    private void StartTransfer(FetchRequest request)
    {
        var transfer = new Transfer(request.FullPath, CancellationTokenSource.CreateLinkedTokenSource(_life.Token));
        _transfers[request.TransferKey] = transfer;
        _ = Task.Run(async () =>
        {
            try
            {
                await TransferAsync(request, transfer.Cancel.Token);
            }
            finally
            {
                _transfers.TryRemove(request.TransferKey, out _);
                transfer.Cancel.Dispose();
            }
        });
    }

    /// <summary>FETCH_DATA: <c>/content</c> from the required offset (rounded down to 4 KB) to the end of the file, into TRANSFER_DATA piece by piece.</summary>
    private async Task TransferAsync(FetchRequest request, CancellationToken ct)
    {
        if (PlaceholderIdentity.Parse(request.Identity) is not { IsFolder: false } identity)
        {
            Log.Warning($"FETCH_DATA for {request.FullPath} without an identity of MatDrive");
            request.Fail();
            return;
        }

        try
        {
            var start = CloudFilesRules.AlignDown(request.RequiredOffset);
            _progress.TryGetValue(identity.ItemId, out var progress);
            using var stream = new TransferStream(request, start, progress);
            var result = await _contentOf(identity.ItemId).CopyToAsync(stream, start, null, ct);
            stream.Complete(request.RequiredOffset + request.RequiredLength);
            Interlocked.Increment(ref _hydrationCount);
            if (identity.ETag is { Length: > 0 } wanted && result.ETag.Length > 0 && result.ETag != wanted)
            {
                // a newer version came: the next pass brings the placeholder to it (dehydrated again, with its identity)
                Log.Warning($"{request.FullPath} changed on the server while it was downloaded");
                _changed?.Invoke(new LocalChange(CloudFilesRules.RelativeFromCallback(Root, null, request.FullPath) ?? ""));
            }
        }
        catch (OperationCanceledException)
        {
            Log.Info($"The download of {request.FullPath} was cancelled");
            if (!_life.IsCancellationRequested)
            {
                request.Fail();
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or Drive.DriveApiException or UnauthorizedAccessException or TimeoutException)
        {
            Log.Warning($"The download of {request.FullPath} failed: {exception.Message}");
            request.Fail();
        }
    }

    /// <summary>What a FETCH_DATA callback asked for (copied: the callback's memory is gone when it returns).</summary>
    private sealed unsafe class FetchRequest
    {
        public FetchRequest(CallbackInfo* info, CallbackParameters* parameters)
        {
            ConnectionKey = info->ConnectionKey;
            TransferKey = info->TransferKey;
            RequestKey = RequestKeyOf(info);
            FileSize = info->FileSize;
            RequiredOffset = parameters->RequiredFileOffset;
            RequiredLength = parameters->RequiredLength;
            Identity = info->FileIdentity is null ? [] : new ReadOnlySpan<byte>(info->FileIdentity, (int)info->FileIdentityLength).ToArray();
            var path = Text(info->NormalizedPath) ?? "";
            FullPath = path.Length >= 2 && path[1] == ':' ? path : (Text(info->VolumeDosName) ?? "") + path;
        }

        public long ConnectionKey { get; }

        public long TransferKey { get; }

        public long RequestKey { get; }

        public long FileSize { get; }

        public long RequiredOffset { get; }

        public long RequiredLength { get; }

        public byte[] Identity { get; }

        public string FullPath { get; }

        public void Execute(byte* buffer, long offset, long length)
        {
            var operation = OperationFor(ConnectionKey, TransferKey, RequestKey, OperationTransferData);
            var parameters = new OperationParameters
            {
                ParamSize = OperationParameters.TransferDataSize,
                CompletionStatus = StatusSuccess,
                Buffer = (nint)buffer,
                Offset = offset,
                Length = length,
            };
            Check(CfExecute(&operation, &parameters), "TRANSFER_DATA");
            CfReportProviderProgress(ConnectionKey, TransferKey, FileSize, offset + length);
        }

        /// <summary>Tells the platform that the bytes do not come (the program that opened the file gets an error).</summary>
        public void Fail()
        {
            var operation = OperationFor(ConnectionKey, TransferKey, RequestKey, OperationTransferData);
            var parameters = new OperationParameters
            {
                ParamSize = OperationParameters.TransferDataSize,
                CompletionStatus = StatusUnsuccessful,
                Offset = RequiredOffset,
                Length = RequiredLength,
            };
            var result = CfExecute(&operation, &parameters);
            if (result < 0)
            {
                Log.Info($"Failing the transfer of {FullPath}: 0x{result:X8}");
            }
        }
    }

    private sealed record Transfer(string FullPath, CancellationTokenSource Cancel);

    /// <summary>The bytes of the download, collected into 4 KB-aligned pieces of 1 MB for TRANSFER_DATA (the last piece ends the file).</summary>
    private sealed unsafe class TransferStream : Stream
    {
        private readonly FetchRequest _request;
        private readonly IProgress<long>? _progress;
        private byte* _buffer;
        private long _offset;
        private int _filled;
        private bool _sent;

        public TransferStream(FetchRequest request, long start, IProgress<long>? progress)
        {
            _request = request;
            _progress = progress;
            _offset = start;
            _buffer = (byte*)NativeMemory.AlignedAlloc(ChunkSize, CloudFilesRules.TransferAlignment);
        }

        public override bool CanRead => false;

        public override bool CanSeek => true; // DriveClient starts again at 0 when a server answers a range with the whole file

        public override bool CanWrite => true;

        public override long Length => _request.FileSize;

        public override long Position
        {
            get => _offset + _filled;
            set
            {
                if (value != 0)
                {
                    throw new NotSupportedException();
                }

                Restart();
            }
        }

        public override void SetLength(long value)
        {
            if (value != 0)
            {
                throw new NotSupportedException();
            }

            Restart();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                if (_offset + _filled + data.Length > _request.FileSize)
                {
                    throw new IOException(T("Der Server liefert mehr Bytes, als der Platzhalter groß ist (eine neuere Fassung).", "The server sends more bytes than the placeholder holds (a newer version)."));
                }

                var take = Math.Min(data.Length, ChunkSize - _filled);
                data[..take].CopyTo(new Span<byte>(_buffer + _filled, take));
                _filled += take;
                data = data[take..];
                if (_filled == ChunkSize)
                {
                    Send();
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        /// <summary>The rest goes; the transfer must have reached <paramref name="requiredEnd"/> (or the end of the file).</summary>
        public void Complete(long requiredEnd)
        {
            if (_filled > 0)
            {
                if (!CloudFilesRules.IsValidPiece(_offset, _filled, _request.FileSize))
                {
                    throw new IOException(T("Der Server hat die Datei nicht ganz geliefert.", "The server didn’t send the whole file."));
                }

                Send();
            }

            if (_offset < Math.Min(requiredEnd, _request.FileSize))
            {
                throw new IOException(T("Der Server hat die Datei nicht ganz geliefert.", "The server didn’t send the whole file."));
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (_buffer is not null)
            {
                NativeMemory.AlignedFree(_buffer);
                _buffer = null;
            }

            base.Dispose(disposing);
        }

        private void Send()
        {
            _request.Execute(_buffer, _offset, _filled);
            _offset += _filled;
            _filled = 0;
            _sent = true;
            _progress?.Report(_offset);
        }

        private void Restart()
        {
            if (_sent && _offset != 0)
            {
                // pieces from the middle went already; the whole file follows from 0 – that is allowed (the bytes are the same)
                Log.Info("The server answered the range with the whole file: transferring from the start");
            }

            _offset = 0;
            _filled = 0;
        }
    }

    // ---- placeholders ----

    private static unsafe void CreatePlaceholder(string folder, string name, FsMetadata metadata, byte[] identity)
    {
        fixed (char* fileName = name)
        fixed (byte* identityBytes = identity)
        {
            var info = new PlaceholderCreateInfo
            {
                RelativeFileName = fileName,
                FsMetadata = metadata,
                FileIdentity = identityBytes,
                FileIdentityLength = (uint)identity.Length,
                Flags = PlaceholderCreateFlagMarkInSync,
            };
            Check(CfCreatePlaceholders(Long(folder), &info, 1, 0, out _), T("Platzhalter anlegen", "Create placeholder"));
            Check(info.Result, T("Platzhalter anlegen", "Create placeholder"));
        }
    }

    private static unsafe void Update(string full, FsMetadata? metadata, byte[] identity, uint flags, bool isDirectory = false)
    {
        using var handle = Open(full, WriteDac | FileReadAttributes, isDirectory);
        fixed (byte* identityBytes = identity)
        {
            var value = metadata.GetValueOrDefault();
            Check(CfUpdatePlaceholder(handle, metadata is null ? null : &value, identityBytes, (uint)identity.Length, 0, 0, flags, null, 0), T("Platzhalter aktualisieren", "Update placeholder"));
        }
    }

    private static unsafe void ConvertToPlaceholder(string full, byte[] identity, uint flags, bool isDirectory)
    {
        using var handle = Open(full, WriteDac | FileReadAttributes, isDirectory);
        fixed (byte* identityBytes = identity)
        {
            Check(CfConvertToPlaceholder(handle, identityBytes, (uint)identity.Length, flags, null, 0), T("In einen Platzhalter umwandeln", "Convert to placeholder"));
        }
    }

    private static void SetPin(string full, uint state, bool recurse)
    {
        using var handle = Open(full, WriteDac | FileReadAttributes, Directory.Exists(full));
        Check(CfSetPinState(handle, state, recurse ? SetPinFlagRecurse : 0, 0), T("Anheften", "Pin"));
    }

    private static void TrySetPin(string full, uint state, bool recurse = false)
    {
        try
        {
            SetPin(full, state, recurse);
        }
        catch (IOException exception)
        {
            Log.Info($"Pin state of {full}: {exception.Message}");
        }
    }

    private static unsafe void TrySetInSync(string full)
    {
        try
        {
            using var handle = Open(full, WriteDac | FileReadAttributes, Directory.Exists(full));
            CfSetInSyncState(handle, InSyncStateInSync, 0, null);
        }
        catch (IOException exception)
        {
            Log.Info($"In-sync state of {full}: {exception.Message}");
        }
    }

    private static void TryRevert(string full, bool isDirectory)
    {
        try
        {
            using var handle = Open(full, WriteDac | FileReadAttributes, isDirectory);
            Check(CfRevertPlaceholder(handle, 0, 0), T("Platzhalter zurückverwandeln", "Revert placeholder"));
        }
        catch (IOException exception)
        {
            Log.Info($"{full} stays a placeholder: {exception.Message}");
        }
    }

    /// <summary>Before a folder goes into the trash: what is only online goes, the rest becomes plain files (the trash cannot keep placeholders).</summary>
    private static void Release(string folder)
    {
        foreach (var directory in Directory.EnumerateDirectories(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                     .OrderByDescending(d => d.Length).Append(folder))
        {
            foreach (var child in List(directory)?.Where(c => c.IsCloud) ?? [])
            {
                var full = Path.Combine(directory, child.Name);
                if (!child.IsDirectory && CloudFilesRules.IsDehydrated(child.Attributes))
                {
                    File.Delete(full);
                }
                else
                {
                    TryRevert(full, child.IsDirectory);
                }
            }
        }

        TryRevert(folder, isDirectory: true);
    }

    internal sealed record PlaceholderState(uint PinState, bool InSync, PlaceholderIdentity? Identity);

    /// <summary>Tests and the log: the placeholder state of a file or folder (null: no placeholder).</summary>
    internal static PlaceholderState? Inspect(string full)
    {
        ExposePlaceholders();
        return Info(full);
    }

    /// <summary>Tests: the raw attributes and the reparse tag as a listing sees them.</summary>
    internal static (uint Attributes, uint Tag)? Attributes(string full)
    {
        ExposePlaceholders();
        return Find(full) is { } found ? (found.Attributes, found.Tag) : null;
    }

    /// <summary>The placeholder's pin state, in-sync state and identity; null when it is no placeholder.</summary>
    private static unsafe PlaceholderState? Info(string full)
    {
        SafeFileHandle handle;
        try
        {
            handle = Open(full, FileReadAttributes, Directory.Exists(full));
        }
        catch (IOException)
        {
            return null;
        }

        using (handle)
        {
            const int size = 4096 + 64;
            var buffer = stackalloc byte[size];
            var result = CfGetPlaceholderInfo(handle, PlaceholderInfoBasic, buffer, size, out var returned);
            if (result < 0 || returned < PlaceholderBasicInfo.IdentityOffset)
            {
                return null;
            }

            var basic = (PlaceholderBasicInfo*)buffer;
            var length = (int)Math.Min(basic->FileIdentityLength, (uint)(returned - PlaceholderBasicInfo.IdentityOffset));
            var identity = PlaceholderIdentity.Parse(new ReadOnlySpan<byte>(buffer + PlaceholderBasicInfo.IdentityOffset, length));
            return new PlaceholderState(basic->PinState, basic->InSyncState == InSyncStateInSync, identity);
        }
    }

    private static SafeFileHandle Open(string full, uint access, bool isDirectory)
    {
        // backup semantics: a folder opens too (and a file is opened without asking for its data – no hydration)
        _ = isDirectory;
        var handle = CreateFile(Long(full), access, FileShareAll, 0, OpenExisting, FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(F("{0} lässt sich nicht öffnen: {1}", "{0} can’t be opened: {1}", full, new System.ComponentModel.Win32Exception(error).Message), unchecked((int)0x80070000 | error));
        }

        return handle;
    }

    private static FsMetadata Metadata(RemoteFile file)
    {
        var modified = file.Modified.UtcDateTime;
        var time = modified.Year < 1602 ? DateTime.UtcNow.ToFileTimeUtc() : modified.ToFileTimeUtc();
        return new FsMetadata
        {
            BasicInfo = new FileBasicInfo { CreationTime = time, LastAccessTime = time, LastWriteTime = time, ChangeTime = time, FileAttributes = CloudFilesRules.AttributeNormal },
            FileSize = file.Size,
        };
    }

    private static bool Same(LocalEntry? now, LocalEntry? expected) =>
        (now, expected) switch
        {
            (null, null) => true,
            (null, _) => true,
            (_, null) => false,
            ({ Kind: EntryKind.File }, { Kind: EntryKind.File }) => now.Size == expected.Size && now.Mtime == expected.Mtime,
            _ => false,
        };

    private void Report(string fullPath, string? oldFullPath)
    {
        var path = CloudFilesRules.RelativeFromCallback(Root, null, fullPath);
        if (path is null || IgnoreRules.IsIgnored(SyncPath.Name(path)))
        {
            return;
        }

        _changed?.Invoke(new LocalChange(path, oldFullPath is null ? null : CloudFilesRules.RelativeFromCallback(Root, null, oldFullPath)));
    }

    // ---- listing with the reparse tags ----

    private static void ExposePlaceholders()
    {
        if (Interlocked.Exchange(ref _exposed, 1) == 0)
        {
            RtlSetProcessPlaceholderCompatibilityMode(PlaceholderCompatibilityExpose);
        }
    }

    private readonly record struct Found(string Name, uint Attributes, long Size, long Mtime, uint Tag)
    {
        public bool IsDirectory => (Attributes & CloudFilesRules.AttributeDirectory) != 0;

        public bool IsReparse => (Attributes & CloudFilesRules.AttributeReparsePoint) != 0;

        /// <summary>A placeholder: the cloud tag (or, should the tag be hidden, the attributes only placeholders have).</summary>
        public bool IsCloud => (IsReparse && CloudFilesRules.IsCloudReparseTag(Tag))
                               || (Attributes & (CloudFilesRules.AttributePinned | CloudFilesRules.AttributeUnpinned | CloudFilesRules.AttributeRecallOnDataAccess)) != 0;

        public LocalEntry ToEntry(string path) =>
            new(path, EntryKind.File, Size, Mtime, IsPlaceholder: IsCloud && CloudFilesRules.IsDehydrated(Attributes), NeedsCommit: !IsCloud);
    }

    private static unsafe Found Read(Win32FindData* data)
    {
        var name = new string(data->FileName);
        var size = ((long)data->FileSizeHigh << 32) | data->FileSizeLow;
        var time = DateTime.FromFileTimeUtc(((long)data->LastWriteTimeHigh << 32) | data->LastWriteTimeLow).Ticks;
        return new Found(name, data->FileAttributes, size, time, (data->FileAttributes & CloudFilesRules.AttributeReparsePoint) != 0 ? data->Reserved0 : 0);
    }

    private static unsafe List<Found>? List(string folder)
    {
        Win32FindData data;
        var handle = FindFirstFileEx(Long(Path.Combine(folder, "*")), FindExInfoBasic, &data, FindExSearchNameMatch, 0, FindFirstExLargeFetch);
        if (handle == -1)
        {
            return Directory.Exists(folder) && Marshal.GetLastPInvokeError() == 2 ? [] : null;
        }

        var result = new List<Found>();
        try
        {
            do
            {
                var found = Read(&data);
                if (found.Name is not ("." or ".."))
                {
                    result.Add(found);
                }
            }
            while (FindNextFile(handle, &data));
        }
        finally
        {
            FindClose(handle);
        }

        return result;
    }

    private static unsafe Found? Find(string full)
    {
        Win32FindData data;
        var handle = FindFirstFileEx(Long(full), FindExInfoBasic, &data, FindExSearchNameMatch, 0, 0);
        if (handle == -1)
        {
            return null;
        }

        FindClose(handle);
        return Read(&data);
    }

    private static string Long(string full) => full.Length >= 240 && !full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + full : full;
}
