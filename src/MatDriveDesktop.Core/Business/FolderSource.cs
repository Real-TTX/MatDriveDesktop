using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>Where the tree of selective sync gets its folders: the server (lazily, before the engine ever ran) or a fixed list (snapshots, UI tests).</summary>
public interface IFolderSource : IDisposable
{
    /// <summary>The folders directly in the top (null) or in a folder (only folders).</summary>
    Task<IReadOnlyList<FolderNode>> ChildrenAsync(long? parentId, CancellationToken ct);

    /// <summary>The folders above a folder, from the top down; null when the folder is gone (deleted, trashed).</summary>
    Task<IReadOnlyList<FolderNode>?> AncestorsAsync(long id, CancellationToken ct);
}

/// <summary>
/// The folders of the server through <c>GET /api/v1/drive/items?parentId=</c> (folders first, page by page: listing stops at the first file) and
/// <c>GET /items/{id}</c> (with its <c>ancestors</c>; a server without them is walked up parent by parent).
/// </summary>
public sealed class ServerFolderSource(DriveClient client, bool ownsClient = true) : IFolderSource
{
    public const int PageSize = DriveContract.MaxPageSize;

    public async Task<IReadOnlyList<FolderNode>> ChildrenAsync(long? parentId, CancellationToken ct)
    {
        var result = new List<FolderNode>();
        var offset = 0;
        while (true)
        {
            var listing = await client.ListFolderAsync(parentId, offset, PageSize, ct).ConfigureAwait(false);
            var sawFile = false;
            foreach (var item in listing.Items)
            {
                if (item.Kind != DriveItemKind.Folder)
                {
                    sawFile = true; // folders come first: the rest of the folder is files
                    continue;
                }

                if (!item.IsTrashed)
                {
                    result.Add(new FolderNode(item.Id, parentId, item.Name));
                }
            }

            offset += listing.Items.Count;
            if (sawFile || listing.Items.Count == 0 || offset >= listing.Total)
            {
                return result;
            }
        }
    }

    public async Task<IReadOnlyList<FolderNode>?> AncestorsAsync(long id, CancellationToken ct)
    {
        DriveItem item;
        try
        {
            item = await client.GetItemAsync(id, ct).ConfigureAwait(false);
        }
        catch (DriveApiException exception) when (exception.IsNotFound)
        {
            return null;
        }

        if (item.IsTrashed)
        {
            return null;
        }

        if (item.Ancestors is { } crumbs)
        {
            var nodes = new List<FolderNode>();
            long? parent = null;
            foreach (var crumb in crumbs)
            {
                nodes.Add(new FolderNode(crumb.Id, parent, crumb.Name));
                parent = crumb.Id;
            }

            return nodes;
        }

        // an older server without ancestors: up parent by parent
        var chain = new List<FolderNode>();
        var seen = new HashSet<long> { id };
        for (var parentId = item.ParentId; parentId is { } above && seen.Add(above);)
        {
            DriveItem parentItem;
            try
            {
                parentItem = await client.GetItemAsync(above, ct).ConfigureAwait(false);
            }
            catch (DriveApiException exception) when (exception.IsNotFound)
            {
                return null;
            }

            chain.Add(new FolderNode(parentItem.Id, parentItem.ParentId, parentItem.Name));
            parentId = parentItem.ParentId;
        }

        chain.Reverse();
        return chain;
    }

    public void Dispose()
    {
        if (ownsClient)
        {
            client.Dispose();
        }
    }
}

/// <summary>A fixed list of folders (the sample account of the snapshots and the UI tests).</summary>
public sealed class ListFolderSource(IEnumerable<RemoteFolder> folders) : IFolderSource
{
    private readonly List<RemoteFolder> _folders = [.. folders];

    public Task<IReadOnlyList<FolderNode>> ChildrenAsync(long? parentId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FolderNode>>(_folders.Where(f => f.ParentId == parentId).Select(f => new FolderNode(f.Id, f.ParentId, f.Name)).ToList());

    public Task<IReadOnlyList<FolderNode>?> AncestorsAsync(long id, CancellationToken ct)
    {
        var byId = _folders.ToDictionary(f => f.Id);
        if (!byId.TryGetValue(id, out var folder))
        {
            return Task.FromResult<IReadOnlyList<FolderNode>?>(null);
        }

        var chain = new List<FolderNode>();
        for (var parent = folder.ParentId; parent is { } above && byId.TryGetValue(above, out var node); parent = node.ParentId)
        {
            chain.Add(new FolderNode(node.Id, node.ParentId, node.Name));
        }

        chain.Reverse();
        return Task.FromResult<IReadOnlyList<FolderNode>?>(chain);
    }

    public void Dispose()
    {
    }
}
