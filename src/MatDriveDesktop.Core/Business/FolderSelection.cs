using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Business;

/// <summary>The tick of a folder in the tree of selective sync.</summary>
public enum CheckState
{
    /// <summary>The folder and everything in it is on this computer.</summary>
    Checked,

    /// <summary>The folder is only on the server (it, or a folder above it, is not selected).</summary>
    Unchecked,

    /// <summary>The folder is on this computer (its own files too), but some folders inside it are not.</summary>
    Partial,
}

/// <summary>A folder of the server as the tree knows it (its parent: null = the top of My Drive).</summary>
public sealed record FolderNode(long Id, long? ParentId, string Name);

/// <summary>
/// The tri-state selection of folders for selective sync, kept as the model the engine reads (<see cref="SyncSelection"/>) – in one of the two models of the switch
/// "Neue Ordner automatisch synchronisieren" (<see cref="Mode"/>), always the <b>minimal set</b> of ids:
/// <list type="bullet">
/// <item><see cref="FolderSelectionMode.Exclude"/> (switch on): the top-most unticked folders. A folder is <see cref="CheckState.Unchecked"/> when it or a folder
/// above it is excluded, <see cref="CheckState.Partial"/> when an excluded folder lies below it, else <see cref="CheckState.Checked"/>. A folder that appears later
/// anywhere outside an excluded folder is synced.</item>
/// <item><see cref="FolderSelectionMode.Include"/> (switch off): the top-most fully ticked folders. A folder is <see cref="CheckState.Checked"/> when it or a folder
/// above it is included, <see cref="CheckState.Partial"/> when an included folder lies below it, else <see cref="CheckState.Unchecked"/>. A folder that appears later
/// inside a ticked folder is synced, one next to them (at the top, in a partial folder) is not.</item>
/// </list>
/// The rules of the ticks are the same in both: ticking a folder takes its whole subtree; unticking a folder that is ticked because of a folder above makes that
/// folder partial and keeps the siblings on the way down ("only <c>Projekte/A</c>" in the exclusion model = <c>[other top folders, Projekte/B, Projekte/C]</c>, in
/// the inclusion model = <c>[Projekte/A]</c>); a click on a partial folder ticks it fully. A partial folder is itself synced (its loose files too). The tree is
/// loaded lazily, so this knows only the folders loaded so far (<see cref="AddChildren"/>) and the folders above each stored id (<see cref="AddAncestry"/>, asked
/// from the server when the tree opens). <see cref="SetMode"/> turns one model into the other with the same ticks (it needs the folders inside every partial folder:
/// <see cref="FoldersToLoadForModeChange"/>).
/// </summary>
public sealed class FolderSelection
{
    private const long Top = 0; // the key of the top of My Drive (ids of the server are > 0)

    private readonly Dictionary<long, long?> _parentOf = [];
    private readonly Dictionary<long, string> _names = [];
    private readonly Dictionary<long, List<long>> _children = [];
    private readonly HashSet<long> _ids;

    /// <summary>A selection of the exclusion model (the switch on).</summary>
    public FolderSelection(IEnumerable<long> excluded) : this(SyncSelection.Excluding(excluded))
    {
    }

    public FolderSelection(SyncSelection selection)
    {
        Mode = selection.Mode;
        _ids = [.. selection.FolderIds];
    }

    /// <summary>Raised after every change of the selection.</summary>
    public event EventHandler? Changed;

    /// <summary>The model: excluded (the switch "Neue Ordner automatisch synchronisieren" on) or included folders (off).</summary>
    public FolderSelectionMode Mode { get; private set; }

    /// <summary>The minimal set of the model's ids: those not inside another of the set, ascending.</summary>
    public IReadOnlyList<long> Ids => _ids.Where(id => !Ancestors(id).Any(_ids.Contains)).Order().ToList();

    /// <summary>The minimal set of excluded folders (empty in the inclusion model).</summary>
    public IReadOnlyList<long> Excluded => Mode == FolderSelectionMode.Exclude ? Ids : [];

    /// <summary>The minimal set of included folders (empty in the exclusion model).</summary>
    public IReadOnlyList<long> Included => Mode == FolderSelectionMode.Include ? Ids : [];

    /// <summary>The selection as it is saved and the engine reads it.</summary>
    public SyncSelection Value => SyncSelection.Of(Mode, Ids);

    /// <summary>Everything is synced, also what comes later (the exclusion model, nothing excluded).</summary>
    public bool IsEverything => Mode == FolderSelectionMode.Exclude && _ids.Count == 0;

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

    /// <summary>A stored folder that is gone on the server (deleted, trashed): nothing to keep away or to keep any more.</summary>
    public void Forget(long id) => _ids.Remove(id);

    public CheckState StateOf(long id)
    {
        var marked = _ids.Contains(id) || Ancestors(id).Any(_ids.Contains);
        if (marked)
        {
            return Mode == FolderSelectionMode.Exclude ? CheckState.Unchecked : CheckState.Checked;
        }

        if (_ids.Any(other => Ancestors(other).Contains(id)))
        {
            return CheckState.Partial;
        }

        return Mode == FolderSelectionMode.Exclude ? CheckState.Checked : CheckState.Unchecked;
    }

    /// <summary>The state after a click: checked and partial → unchecked / checked; unchecked → checked.</summary>
    public void Toggle(long id) => Set(id, StateOf(id) != CheckState.Checked);

    /// <summary>Ticks (the folder with everything in it) or unticks (the folder with everything in it) a folder.</summary>
    public void Set(long id, bool include)
    {
        // the ids below go either way: the folder takes its whole subtree now (all in, or all out)
        _ids.RemoveWhere(other => Ancestors(other).Contains(id));

        // "mark" = add to the model's set: unticking in the exclusion model, ticking in the inclusion model
        var mark = include == (Mode == FolderSelectionMode.Include);
        if (mark)
        {
            if (!Ancestors(id).Any(_ids.Contains))
            {
                _ids.Add(id);
            }

            OnChanged();
            return;
        }

        if (!_ids.Remove(id))
        {
            // marked because of a folder above: that one becomes partial, the siblings on the way down are marked instead
            var path = Ancestors(id).Reverse().Append(id).ToList(); // from the top down to the folder
            var from = path.FindIndex(_ids.Contains);
            if (from >= 0)
            {
                _ids.Remove(path[from]);
                for (var i = from; i < path.Count - 1; i++)
                {
                    if (!_children.TryGetValue(path[i], out var siblings))
                    {
                        throw new InvalidOperationException($"The folders inside {PathOf(path[i])} are not loaded.");
                    }

                    foreach (var sibling in siblings.Where(s => s != path[i + 1]))
                    {
                        _ids.Add(sibling);
                    }
                }
            }
        }

        OnChanged();
    }

    /// <summary>"Alle auswählen": every folder ticked (the inclusion model: every folder at the top – needs the top loaded).</summary>
    public void SelectAll()
    {
        var top = Mode == FolderSelectionMode.Include ? TopFolders() : [];
        _ids.Clear();
        _ids.UnionWith(top);

        OnChanged();
    }

    /// <summary>"Keine": no folder ticked (the files directly in MatDrive stay synced). The exclusion model needs the top loaded.</summary>
    public void SelectNone()
    {
        var top = Mode == FolderSelectionMode.Exclude ? TopFolders() : [];
        _ids.Clear();
        _ids.UnionWith(top);

        OnChanged();
    }

    /// <summary>
    /// The folders whose folders must be loaded before <see cref="SetMode"/> can turn the model around: the top and every partial folder (the folders above a stored
    /// id) that is not loaded yet, top-most first.
    /// </summary>
    public IReadOnlyList<long?> FoldersToLoadForModeChange()
    {
        var result = new List<long?>();
        if (!IsLoaded(null))
        {
            result.Add(null);
        }

        var partial = _ids.SelectMany(Ancestors).Distinct().Where(id => !_children.ContainsKey(id));
        result.AddRange(partial.OrderBy(id => Ancestors(id).Count()).Select(id => (long?)id));
        return result;
    }

    /// <summary>
    /// The switch "Neue Ordner automatisch synchronisieren": the same ticks in the other model – on: the unticked folders whose parent is the top or partial are
    /// excluded; off: the ticked folders whose parent is the top or partial are included. Throws when a folder needed is not loaded
    /// (<see cref="FoldersToLoadForModeChange"/>).
    /// </summary>
    public void SetMode(FolderSelectionMode mode)
    {
        if (mode == Mode)
        {
            return;
        }

        if (FoldersToLoadForModeChange().Count > 0)
        {
            throw new InvalidOperationException("The folders inside the partial folders are not loaded.");
        }

        var wanted = mode == FolderSelectionMode.Include ? CheckState.Checked : CheckState.Unchecked;
        var next = new List<long>();
        var queue = new Queue<long>([Top]);
        while (queue.Count > 0)
        {
            foreach (var child in _children.GetValueOrDefault(queue.Dequeue()) ?? [])
            {
                var state = StateOf(child);
                if (state == wanted)
                {
                    next.Add(child);
                }
                else if (state == CheckState.Partial)
                {
                    queue.Enqueue(child);
                }
            }
        }

        Mode = mode;
        _ids.Clear();
        _ids.UnionWith(next);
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

    private List<long> TopFolders() =>
        _children.TryGetValue(Top, out var top) ? top : throw new InvalidOperationException("The folders at the top are not loaded.");

    private static long? NullIfTop(long? parentId) => parentId is null or Top ? null : parentId;

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
