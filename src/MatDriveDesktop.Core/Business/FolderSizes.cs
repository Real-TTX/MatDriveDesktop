using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// The sizes of the drive: per folder the bytes of every file below it, and the bytes a selection would bring to this computer (<see cref="SelectedBytes"/>). Made
/// from the engine's mirror of the server when there is one (<see cref="SyncService.FolderSizes"/>), else from one listing of the feed from the start
/// (<see cref="ScanAsync"/>; a server without the feed is listed folder by folder). Only what hangs from the top of My Drive counts.
/// </summary>
public sealed class FolderSizes
{
    private readonly Dictionary<long, long> _folderBytes = [];
    private readonly List<(long? ParentId, long Size)> _files = [];
    private readonly Dictionary<long, long?> _parentOf = [];

    private FolderSizes()
    {
    }

    /// <summary>The bytes of every file of the drive.</summary>
    public long TotalBytes { get; private set; }

    /// <summary>How many files the drive has.</summary>
    public int FileCount => _files.Count;

    /// <summary>The nodes of the server (files and folders); orphans (their parent unknown) are left out.</summary>
    public static FolderSizes From(IEnumerable<RemoteNode> nodes)
    {
        var sizes = new FolderSizes();
        var list = nodes.ToList();
        foreach (var folder in list.Where(n => n.Kind == EntryKind.Folder))
        {
            sizes._parentOf[folder.Id] = folder.ParentId;
            sizes._folderBytes[folder.Id] = 0;
        }

        foreach (var file in list.Where(n => n.Kind == EntryKind.File))
        {
            if (!sizes.Reaches(file.ParentId))
            {
                continue;
            }

            sizes._files.Add((file.ParentId, file.Size));
            sizes.TotalBytes += file.Size;
            foreach (var folder in sizes.Chain(file.ParentId))
            {
                sizes._folderBytes[folder] += file.Size;
            }
        }

        return sizes;
    }

    /// <summary>The bytes below a folder (null when the folder is not known).</summary>
    public long? BytesOf(long folderId) => _folderBytes.TryGetValue(folderId, out var bytes) && Reaches(folderId) ? bytes : null;

    /// <summary>The bytes that come to this computer when <paramref name="excluded"/> are not synced (every file not inside an excluded folder).</summary>
    public long SelectedBytes(IReadOnlyCollection<long> excluded)
    {
        if (excluded.Count == 0)
        {
            return TotalBytes;
        }

        var set = excluded as IReadOnlySet<long> ?? excluded.ToHashSet();
        var cache = new Dictionary<long, bool>();
        long total = 0;
        foreach (var (parent, size) in _files)
        {
            if (!IsBelowExcluded(parent, set, cache))
            {
                total += size;
            }
        }

        return total;
    }

    /// <summary>The bytes that come to this computer with <paramref name="selection"/> (either model of "Neue Ordner automatisch synchronisieren").</summary>
    public long SelectedBytes(Models.SyncSelection selection)
    {
        if (selection.Mode == Models.FolderSelectionMode.Exclude)
        {
            return SelectedBytes(selection.FolderIds);
        }

        var synced = selection.FolderFilter(id => _parentOf.GetValueOrDefault(id));
        var cache = new Dictionary<long, bool>();
        long total = 0;
        foreach (var (parent, size) in _files)
        {
            var key = parent ?? 0;
            if (!cache.TryGetValue(key, out var yes))
            {
                yes = cache[key] = synced(parent);
            }

            if (yes)
            {
                total += size;
            }
        }

        return total;
    }

    /// <summary>
    /// Lists the whole drive once to know its sizes: the feed from the start (<c>changes?cursor=0</c>, page by page, a reset starts again), or – on a server without
    /// the feed – every folder.
    /// </summary>
    public static async Task<FolderSizes> ScanAsync(DriveClient client, CancellationToken ct)
    {
        var nodes = new Dictionary<long, RemoteNode>();
        try
        {
            string? cursor = null;
            var resets = 0;
            while (true)
            {
                var page = await client.GetChangesAsync(cursor, DriveRoutes.MaxChangesPage, ct).ConfigureAwait(false);
                if (page.Reset)
                {
                    if (++resets > 2)
                    {
                        throw new InvalidOperationException("Der Server setzt den Änderungsverlauf immer wieder zurück.");
                    }

                    nodes.Clear();
                    cursor = null;
                    continue;
                }

                foreach (var change in page.Changes)
                {
                    if (change.Removed || change.Item is not { IsTrashed: false } item)
                    {
                        nodes.Remove(change.Id);
                    }
                    else
                    {
                        nodes[item.Id] = RemoteNode.From(item);
                    }
                }

                cursor = page.Cursor;
                if (!page.HasMore)
                {
                    return From(nodes.Values);
                }
            }
        }
        catch (DriveApiException exception) when (exception.IsNotFound)
        {
            Log.Info("The server has no feed: listing every folder for the sizes");
        }

        var folders = new Queue<long?>([null]);
        nodes.Clear();
        while (folders.Count > 0)
        {
            var folder = folders.Dequeue();
            for (var offset = 0; ;)
            {
                var listing = await client.ListFolderAsync(folder, offset, DriveContract.MaxPageSize, ct).ConfigureAwait(false);
                foreach (var item in listing.Items.Where(i => !i.IsTrashed))
                {
                    nodes[item.Id] = RemoteNode.From(item);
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

        return From(nodes.Values);
    }

    private bool IsBelowExcluded(long? folder, IReadOnlySet<long> excluded, Dictionary<long, bool> cache)
    {
        if (folder is not { } id)
        {
            return false;
        }

        if (cache.TryGetValue(id, out var known))
        {
            return known;
        }

        var result = excluded.Contains(id) || IsBelowExcluded(_parentOf.GetValueOrDefault(id), excluded, cache);
        cache[id] = result;
        return result;
    }

    /// <summary>The folder hangs from the top (every folder above it is known).</summary>
    private bool Reaches(long? folder)
    {
        var seen = new HashSet<long>();
        for (var current = folder; current is { } id; current = _parentOf[id])
        {
            if (!_parentOf.ContainsKey(id) || !seen.Add(id))
            {
                return false;
            }
        }

        return true;
    }

    private IEnumerable<long> Chain(long? folder)
    {
        for (var current = folder; current is { } id; current = _parentOf[id])
        {
            yield return id;
        }
    }
}
