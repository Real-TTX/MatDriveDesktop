using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Sync;

/// <summary>
/// The mirror of the server as a tree of paths: every node reachable from the top of My Drive gets its path; a node whose parent is unknown (trashed, moved out of the
/// drive) is not in the tree – for the engine it is removed. Ignored names, names the rules refuse and a second name that differs only in case (Windows and macOS
/// cannot keep both) are left out with their folders; a folder not selected (<see cref="SyncSelection"/>: excluded, or – without "Neue Ordner automatisch
/// synchronisieren" – neither included nor above an included folder) is left out too and named in <see cref="ExcludedPaths"/>.
/// </summary>
internal sealed class RemoteTree
{
    /// <summary>How a synced folder holds what lies in it.</summary>
    private enum Hold
    {
        /// <summary>Every folder inside is decided by the selection again (the top, a folder of the exclusion model, a partial folder of the inclusion model).</summary>
        Decide,

        /// <summary>A fully included folder (inclusion model): everything inside is synced, also folders that appear later.</summary>
        Everything,

        /// <summary>Not selected: nothing inside is on this computer.</summary>
        Nothing,
    }

    private readonly Dictionary<string, Hold> _folderHold = new(SyncPath.Comparer);
    private FolderSelectionMode _mode;

    public Dictionary<long, string> PathOf { get; } = [];

    public Dictionary<string, RemoteNode> ByPath { get; } = new(SyncPath.Comparer);

    /// <summary>The paths of the folders that are not selected (their content is not on this computer).</summary>
    public List<string> ExcludedPaths { get; } = [];

    /// <summary>The ids of the folders of <see cref="ExcludedPaths"/> (the top-most folders not selected).</summary>
    public List<long> ExcludedRoots { get; } = [];

    /// <summary>The ids of everything below a folder not selected (with the folder).</summary>
    public HashSet<long> ExcludedIds { get; } = [];

    public static RemoteTree Build(IReadOnlyDictionary<long, RemoteNode> remote, SyncSelection selection, Action<string, string>? problems)
    {
        var tree = new RemoteTree { _mode = selection.Mode };
        var ids = selection.FolderIds.ToHashSet();
        var partial = new HashSet<long>(); // inclusion model: the folders above an included one
        if (selection.Mode == FolderSelectionMode.Include)
        {
            foreach (var included in ids)
            {
                var seen = new HashSet<long> { included };
                for (var parent = remote.GetValueOrDefault(included)?.ParentId; parent is { } p && seen.Add(p); parent = remote.GetValueOrDefault(p)?.ParentId)
                {
                    partial.Add(p);
                }
            }
        }

        var children = remote.Values.GroupBy(n => n.ParentId ?? 0).ToDictionary(g => g.Key, g => g.OrderBy(n => n.Id).ToList());
        var queue = new Queue<(long ParentKey, string? Path, Hold Hold)>();
        queue.Enqueue((0, null, Hold.Decide));
        while (queue.Count > 0)
        {
            var (parentKey, parentPath, parentHold) = queue.Dequeue();
            if (!children.TryGetValue(parentKey, out var list))
            {
                continue;
            }

            foreach (var node in list)
            {
                if (node.Id == 0)
                {
                    continue;
                }

                var name = SyncPath.Normalize(node.Name);
                var path = SyncPath.Combine(parentPath, name);
                if (parentHold == Hold.Nothing)
                {
                    tree.ExcludedIds.Add(node.Id);
                    if (node.Kind == EntryKind.Folder)
                    {
                        queue.Enqueue((node.Id, path, Hold.Nothing));
                    }

                    continue;
                }

                if (IgnoreRules.IsIgnored(name))
                {
                    continue;
                }

                if (NameRules.Problem(name) is { } problem)
                {
                    problems?.Invoke(path, problem);
                    continue;
                }

                if (tree.ByPath.ContainsKey(path))
                {
                    problems?.Invoke(path, T("Ein anderes Element heißt fast gleich (nur Groß- und Kleinschreibung anders) – dieses wird hier nicht abgelegt.", "Another item has almost the same name (only upper and lower case differ) – this one isn’t stored here."));
                    continue;
                }

                var hold = node.Kind != EntryKind.Folder ? parentHold : (selection.Mode, parentHold) switch
                {
                    (_, Hold.Everything) => Hold.Everything,
                    (FolderSelectionMode.Exclude, _) => ids.Contains(node.Id) ? Hold.Nothing : Hold.Decide,
                    _ => ids.Contains(node.Id) ? Hold.Everything : partial.Contains(node.Id) ? Hold.Decide : Hold.Nothing,
                };
                if (hold == Hold.Nothing)
                {
                    tree.ExcludedPaths.Add(path);
                    tree.ExcludedRoots.Add(node.Id);
                    tree.ExcludedIds.Add(node.Id);
                    queue.Enqueue((node.Id, path, Hold.Nothing));
                    continue;
                }

                tree.PathOf[node.Id] = path;
                tree.ByPath[path] = node with { Name = name };
                if (node.Kind == EntryKind.Folder)
                {
                    tree._folderHold[path] = hold;
                    queue.Enqueue((node.Id, path, hold));
                }
            }
        }

        return tree;
    }

    public bool IsExcludedPath(string path) => ExcludedPaths.Any(folder => SyncPath.IsAtOrBelow(path, folder));

    /// <summary>
    /// Without "Neue Ordner automatisch synchronisieren": a folder made or moved here into <paramref name="parentPath"/> (null: the top) would not be selected by the
    /// next pass – the top and partial folders take only what is included – so the engine includes it. False in the exclusion model, inside a fully included folder,
    /// and inside a folder that was itself included in this pass (<paramref name="includedThisPass"/>).
    /// </summary>
    public bool NeedsInclusion(string? parentPath, IEnumerable<string> includedThisPass)
    {
        if (_mode != FolderSelectionMode.Include)
        {
            return false;
        }

        if (parentPath is not null && includedThisPass.Any(folder => SyncPath.IsAtOrBelow(parentPath, folder)))
        {
            return false;
        }

        return parentPath is null || !_folderHold.TryGetValue(parentPath, out var hold) || hold != Hold.Everything;
    }
}
