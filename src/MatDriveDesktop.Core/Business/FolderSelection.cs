namespace MatDriveDesktop.Core.Business;

/// <summary>The tick of a folder in the tree of selective sync.</summary>
public enum CheckState
{
    /// <summary>The folder and everything in it is on this computer.</summary>
    Checked,

    /// <summary>The folder is only on the server (it, or a folder above it, is excluded).</summary>
    Unchecked,

    /// <summary>The folder is on this computer (its own files too), but some folders inside it are not.</summary>
    Partial,
}

/// <summary>A folder of the server as the tree knows it (its parent: null = the top of My Drive).</summary>
public sealed record FolderNode(long Id, long? ParentId, string Name);

/// <summary>
/// The tri-state selection of folders for selective sync, kept as the model the engine reads: the <b>minimal set of excluded folder ids</b>
/// (<see cref="Models.AccountSettings.ExcludedFolderIds"/>, honoured at any depth by the engine's RemoteTree). The tree is loaded lazily, so this knows only the
/// folders loaded so far (<see cref="AddChildren"/>) and the folders above each excluded one (<see cref="AddAncestry"/>, asked from the server when the tree opens).
/// <list type="bullet">
/// <item>A folder is <see cref="CheckState.Unchecked"/> when it or a folder above it is excluded, <see cref="CheckState.Partial"/> when an excluded folder lies
/// somewhere below it, else <see cref="CheckState.Checked"/>.</item>
/// <item>Unticking a folder excludes it and forgets the exclusions below it (they are inside it now).</item>
/// <item>Ticking a folder includes its whole subtree; when it was unticked because of a folder above, that folder becomes partial: it is no longer excluded, and
/// every sibling on the way down from it is excluded instead (so "only <c>Projekte/A</c>" or "<c>Projekte/A</c> and <c>Projekte/B</c>" can be said).</item>
/// <item>A partial folder is itself included: the files directly in it are synced; so are folders that appear later inside an included or partial folder
/// (like Dropbox) – only the excluded ids stay away.</item>
/// <item>Clicking a partial folder ticks it fully (the usual cycle of a tri-state box).</item>
/// </list>
/// </summary>
public sealed class FolderSelection
{
    private const long Top = 0; // the key of the top of My Drive (ids of the server are > 0)

    private readonly Dictionary<long, long?> _parentOf = [];
    private readonly Dictionary<long, string> _names = [];
    private readonly Dictionary<long, List<long>> _children = [];
    private readonly HashSet<long> _excluded;

    public FolderSelection(IEnumerable<long> excluded) => _excluded = [.. excluded];

    /// <summary>Raised after every change of the selection.</summary>
    public event EventHandler? Changed;

    /// <summary>The minimal set of excluded folders: the excluded ones that are not inside another excluded folder, in ascending order.</summary>
    public IReadOnlyList<long> Excluded => _excluded.Where(id => !Ancestors(id).Any(_excluded.Contains)).Order().ToList();

    /// <summary>Everything is synced (no folder excluded).</summary>
    public bool IsEverything => _excluded.Count == 0;

    /// <summary>The children of the top (or of a folder) are loaded.</summary>
    public bool IsLoaded(long? parentId) => _children.ContainsKey(parentId ?? Top);

    /// <summary>The loaded children of the top (null) or of a folder, by name.</summary>
    public IReadOnlyList<FolderNode> ChildrenOf(long? parentId) =>
        _children.TryGetValue(parentId ?? Top, out var list)
            ? list.Select(id => new FolderNode(id, NullIfTop(parentId), _names.GetValueOrDefault(id, ""))).ToList()
            : [];

    /// <summary>The name of a known folder ("" when only its id is known).</summary>
    public string NameOf(long id) => _names.GetValueOrDefault(id, "");

    /// <summary>The parent of a known folder (null: the top or unknown).</summary>
    public long? ParentOf(long id) => _parentOf.GetValueOrDefault(id);

    /// <summary>"Projekte/A" from the names known (the folders above loaded or named by their ancestry).</summary>
    public string PathOf(long id)
    {
        var names = new List<string> { NameOf(id) };
        names.AddRange(Ancestors(id).Select(NameOf));
        names.Reverse();
        return string.Join('/', names);
    }

    /// <summary>The folders of the top or of a folder, as the server listed them (all of them: the list replaces what was known).</summary>
    public void AddChildren(long? parentId, IEnumerable<FolderNode> children)
    {
        var key = parentId ?? Top;
        var list = new List<long>();
        foreach (var child in children.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            _parentOf[child.Id] = NullIfTop(parentId);
            _names[child.Id] = child.Name;
            list.Add(child.Id);
        }

        _children[key] = list;
    }

    /// <summary>The folders above <paramref name="id"/>, from the top down (the answer of <c>GET /items/{id}</c>), so that its state reaches the folders above it.</summary>
    public void AddAncestry(long id, IReadOnlyList<FolderNode> ancestorsFromTop)
    {
        long? parent = null;
        foreach (var node in ancestorsFromTop)
        {
            _parentOf[node.Id] = parent;
            if (node.Name.Length > 0)
            {
                _names.TryAdd(node.Id, node.Name);
            }

            parent = node.Id;
        }

        _parentOf[id] = parent;
    }

    /// <summary>An excluded folder that is gone on the server (deleted, trashed): nothing to keep away any more.</summary>
    public void Forget(long id) => _excluded.Remove(id);

    public CheckState StateOf(long id)
    {
        if (_excluded.Contains(id) || Ancestors(id).Any(_excluded.Contains))
        {
            return CheckState.Unchecked;
        }

        return _excluded.Any(excluded => Ancestors(excluded).Contains(id)) ? CheckState.Partial : CheckState.Checked;
    }

    /// <summary>The state after a click: checked and partial → unchecked / checked; unchecked → checked.</summary>
    public void Toggle(long id) => Set(id, StateOf(id) != CheckState.Checked);

    /// <summary>Ticks (the folder with everything in it) or unticks (the folder with everything in it) a folder.</summary>
    public void Set(long id, bool include)
    {
        // the exclusions below go either way: unticked, they are inside the folder now; ticked, the whole subtree is wanted
        _excluded.RemoveWhere(excluded => Ancestors(excluded).Contains(id));
        if (!include)
        {
            if (!Ancestors(id).Any(_excluded.Contains))
            {
                _excluded.Add(id);
            }

            OnChanged();
            return;
        }

        if (!_excluded.Remove(id))
        {
            // unticked because of a folder above: that one becomes partial, the siblings on the way down are excluded instead
            var path = Ancestors(id).Reverse().Append(id).ToList(); // from the top down to the folder
            var from = path.FindIndex(_excluded.Contains);
            if (from >= 0)
            {
                _excluded.Remove(path[from]);
                for (var i = from; i < path.Count - 1; i++)
                {
                    if (!_children.TryGetValue(path[i], out var siblings))
                    {
                        throw new InvalidOperationException($"The folders inside {PathOf(path[i])} are not loaded.");
                    }

                    foreach (var sibling in siblings.Where(s => s != path[i + 1]))
                    {
                        _excluded.Add(sibling);
                    }
                }
            }
        }

        OnChanged();
    }

    /// <summary>"Alle auswählen": nothing excluded.</summary>
    public void SelectAll()
    {
        _excluded.Clear();
        OnChanged();
    }

    /// <summary>"Keine": every folder at the top excluded (the files directly in MatDrive stay synced). Needs the top loaded.</summary>
    public void SelectNone()
    {
        if (!_children.TryGetValue(Top, out var top))
        {
            throw new InvalidOperationException("The folders at the top are not loaded.");
        }

        _excluded.Clear();
        _excluded.UnionWith(top);
        OnChanged();
    }

    /// <summary>
    /// The folders that are on this computer as a whole, top-most first (a ticked folder whose parent is partial or the top): what the summary names ("2 Ordner:
    /// Projekte/A, Projekte/B"). Only folders known to the tree count.
    /// </summary>
    public IReadOnlyList<long> SelectedRoots()
    {
        var roots = new List<long>();
        var queue = new Queue<long>([Top]);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            if (!_children.TryGetValue(parent, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                switch (StateOf(child))
                {
                    case CheckState.Checked:
                        roots.Add(child);
                        break;
                    case CheckState.Partial:
                        queue.Enqueue(child);
                        break;
                }
            }
        }

        return roots;
    }

    /// <summary>The known folders above <paramref name="id"/>, the nearest first (stops where the parent is unknown).</summary>
    public IEnumerable<long> Ancestors(long id)
    {
        var seen = new HashSet<long> { id };
        for (var parent = _parentOf.GetValueOrDefault(id); parent is { } above && seen.Add(above); parent = _parentOf.GetValueOrDefault(above))
        {
            yield return above;
        }
    }

    private static long? NullIfTop(long? parentId) => parentId is null or Top ? null : parentId;

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
