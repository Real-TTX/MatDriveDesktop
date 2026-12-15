namespace MatDriveDesktop.Core.Models;

/// <summary>How the selection of folders is kept – the switch "Neue Ordner automatisch synchronisieren".</summary>
public enum FolderSelectionMode
{
    /// <summary>
    /// The switch is on (the default, and every installation from before it existed): the selection is the minimal set of folders that are NOT synced. Everything
    /// else is synced, also folders that appear later anywhere outside an excluded folder.
    /// </summary>
    Exclude = 0,

    /// <summary>
    /// The switch is off: the selection is the minimal set of folders that ARE synced (fully ticked, with everything inside them, also what appears later). The
    /// folders above them are partial (synced themselves, their loose files too); a folder that appears later in a partial folder or at the top is not synced.
    /// </summary>
    Include = 1,
}

/// <summary>
/// What of the drive is on this computer (selective sync), as the engine reads it: <see cref="Mode"/> and the folder ids of that mode – the minimal set (none inside
/// another of the set). The files directly at the top of My Drive are always synced, so are the files directly in a partial folder.
/// <list type="bullet">
/// <item><see cref="FolderSelectionMode.Exclude"/>: a folder is synced unless it or a folder above it is in <see cref="FolderIds"/>.</item>
/// <item><see cref="FolderSelectionMode.Include"/>: a folder is synced when it or a folder above it is in <see cref="FolderIds"/> (fully), or when one of
/// <see cref="FolderIds"/> lies below it (partial).</item>
/// </list>
/// </summary>
public sealed record SyncSelection
{
    /// <summary>Everything: nothing excluded, new folders come.</summary>
    public static readonly SyncSelection Everything = new();

    public FolderSelectionMode Mode { get; init; } = FolderSelectionMode.Exclude;

    /// <summary>The excluded (<see cref="FolderSelectionMode.Exclude"/>) or included (<see cref="FolderSelectionMode.Include"/>) folders, ascending.</summary>
    public IReadOnlyList<long> FolderIds { get; init; } = [];

    /// <summary>"Neue Ordner automatisch synchronisieren": new folders next to the chosen ones come too.</summary>
    public bool SyncsNewFolders => Mode == FolderSelectionMode.Exclude;

    /// <summary>Everything is synced (no folder excluded).</summary>
    public bool IsEverything => Mode == FolderSelectionMode.Exclude && FolderIds.Count == 0;

    public IReadOnlyList<long> ExcludedFolderIds => Mode == FolderSelectionMode.Exclude ? FolderIds : [];

    public IReadOnlyList<long> IncludedFolderIds => Mode == FolderSelectionMode.Include ? FolderIds : [];

    public static SyncSelection Excluding(IEnumerable<long> folderIds) => new() { Mode = FolderSelectionMode.Exclude, FolderIds = Sorted(folderIds) };

    public static SyncSelection Including(IEnumerable<long> folderIds) => new() { Mode = FolderSelectionMode.Include, FolderIds = Sorted(folderIds) };

    public static SyncSelection Of(FolderSelectionMode mode, IEnumerable<long> folderIds) => new() { Mode = mode, FolderIds = Sorted(folderIds) };

    /// <summary>
    /// The rule for the folders of a tree whose parents <paramref name="parentOf"/> names (null: the top or unknown): true when a folder is on this computer (fully or
    /// partly). The top (null) is always synced.
    /// </summary>
    public Func<long?, bool> FolderFilter(Func<long, long?> parentOf)
    {
        var set = FolderIds.ToHashSet();
        var cache = new Dictionary<long, bool>();
        if (Mode == FolderSelectionMode.Exclude)
        {
            bool Excluded(long id)
            {
                if (cache.TryGetValue(id, out var known))
                {
                    return known;
                }

                var seen = new HashSet<long>();
                var result = false;
                for (long? current = id; current is { } c && seen.Add(c); current = parentOf(c))
                {
                    if (set.Contains(c))
                    {
                        result = true;
                        break;
                    }
                }

                cache[id] = result;
                return result;
            }

            return folder => folder is not { } id || !Excluded(id);
        }

        // partial = every folder above an included one
        var partial = new HashSet<long>();
        foreach (var included in set)
        {
            var seen = new HashSet<long> { included };
            for (var parent = parentOf(included); parent is { } p && seen.Add(p); parent = parentOf(p))
            {
                partial.Add(p);
            }
        }

        bool Included(long id)
        {
            if (cache.TryGetValue(id, out var known))
            {
                return known;
            }

            var seen = new HashSet<long>();
            var result = false;
            for (long? current = id; current is { } c && seen.Add(c); current = parentOf(c))
            {
                if (set.Contains(c))
                {
                    result = true;
                    break;
                }
            }

            cache[id] = result;
            return result;
        }

        return folder => folder is not { } id || partial.Contains(id) || Included(id);
    }

    public bool Equals(SyncSelection? other) => other is not null && Mode == other.Mode && FolderIds.SequenceEqual(other.FolderIds);

    public override int GetHashCode() => FolderIds.Aggregate((int)Mode, HashCode.Combine);

    private static List<long> Sorted(IEnumerable<long> ids) => ids.Distinct().Order().ToList();
}
