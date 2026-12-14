namespace MatDriveDesktop.Core.Sync;

/// <summary>
/// The mirror of the server as a tree of paths: every node reachable from the top of My Drive gets its path; a node whose parent is unknown (trashed, moved out of the
/// drive) is not in the tree – for the engine it is removed. Ignored names, names the rules refuse and a second name that differs only in case (Windows and macOS
/// cannot keep both) are left out with their folders; a folder not selected is left out too and named in <see cref="ExcludedPaths"/>.
/// </summary>
internal sealed class RemoteTree
{
    public Dictionary<long, string> PathOf { get; } = [];

    public Dictionary<string, RemoteNode> ByPath { get; } = new(SyncPath.Comparer);

    /// <summary>The paths of the folders that are not selected (their content is not on this computer).</summary>
    public List<string> ExcludedPaths { get; } = [];

    /// <summary>The ids of everything below a folder not selected (with the folder).</summary>
    public HashSet<long> ExcludedIds { get; } = [];

    public static RemoteTree Build(IReadOnlyDictionary<long, RemoteNode> remote, IReadOnlySet<long> excluded, Action<string, string>? problems)
    {
        var tree = new RemoteTree();
        var children = remote.Values.GroupBy(n => n.ParentId ?? 0).ToDictionary(g => g.Key, g => g.OrderBy(n => n.Id).ToList());
        var queue = new Queue<(long ParentKey, string? Path, bool Excluded)>();
        queue.Enqueue((0, null, false));
        while (queue.Count > 0)
        {
            var (parentKey, parentPath, parentExcluded) = queue.Dequeue();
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
                if (parentExcluded)
                {
                    tree.ExcludedIds.Add(node.Id);
                    if (node.Kind == EntryKind.Folder)
                    {
                        queue.Enqueue((node.Id, path, true));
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
                    problems?.Invoke(path, "Ein anderes Element heißt fast gleich (nur Groß- und Kleinschreibung anders) – dieses wird hier nicht abgelegt.");
                    continue;
                }

                if (excluded.Contains(node.Id))
                {
                    tree.ExcludedPaths.Add(path);
                    tree.ExcludedIds.Add(node.Id);
                    if (node.Kind == EntryKind.Folder)
                    {
                        queue.Enqueue((node.Id, path, true));
                    }

                    continue;
                }

                tree.PathOf[node.Id] = path;
                tree.ByPath[path] = node with { Name = name };
                if (node.Kind == EntryKind.Folder)
                {
                    queue.Enqueue((node.Id, path, false));
                }
            }
        }

        return tree;
    }

    public bool IsExcludedPath(string path) => ExcludedPaths.Any(folder => SyncPath.IsAtOrBelow(path, folder));
}
