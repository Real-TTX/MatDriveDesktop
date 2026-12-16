using MatCloud.Contract.Drive;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the list of "Dateien" is sorted by (a click on a column header, or the sort of the toolbar).</summary>
public enum FileSortColumn
{
    Name,
    Modified,
    Size,
}

/// <summary>The order of the list: a column and its direction; <see cref="ServerOrder"/> keeps the order of the server (Zuletzt, Papierkorb: the latest first).</summary>
public sealed record FileSort(FileSortColumn Column, bool Descending, bool ServerOrder = false)
{
    public static FileSort ByName { get; } = new(FileSortColumn.Name, false);

    /// <summary>The direction a column starts with when it is clicked: names A–Z, the newest and the largest first.</summary>
    public static FileSort Default(FileSortColumn column) => new(column, column != FileSortColumn.Name);

    /// <summary>A click on the header of <paramref name="column"/>: the same column turns round, another one starts with its default direction.</summary>
    public FileSort Click(FileSortColumn column) => !ServerOrder && column == Column ? this with { Descending = !Descending } : Default(column);
}

/// <summary>
/// The rules of the file list of the "Dateien" page, without UI: the order (folders always first), the jump of type-ahead, whether a drop target takes the
/// dragged items (a folder never into itself or below itself), and the history of back and forward (<see cref="NavigationHistory{T}"/>).
/// </summary>
public static class FileListRules
{
    /// <summary>Folders first, then by name (as the server lists a folder).</summary>
    public static List<DriveItem> FoldersFirst(IEnumerable<DriveItem> items) =>
        items.OrderBy(i => i.Kind == DriveItemKind.Folder ? 0 : 1).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Id).ToList();

    /// <summary>The order of <paramref name="sort"/>, folders first (also descending); equal values by name, then id (a stable order for in-place updates).</summary>
    public static List<T> Sort<T>(IEnumerable<T> rows, Func<T, DriveItem> itemOf, FileSort sort)
    {
        if (sort.ServerOrder)
        {
            return rows.ToList();
        }

        var folders = rows.OrderBy(r => itemOf(r).Kind == DriveItemKind.Folder ? 0 : 1);
        IOrderedEnumerable<T> ordered = (sort.Column, sort.Descending) switch
        {
            (FileSortColumn.Modified, false) => folders.ThenBy(r => itemOf(r).TrashedAt ?? itemOf(r).ModifiedAt),
            (FileSortColumn.Modified, true) => folders.ThenByDescending(r => itemOf(r).TrashedAt ?? itemOf(r).ModifiedAt),
            (FileSortColumn.Size, false) => folders.ThenBy(r => itemOf(r).Size),
            (FileSortColumn.Size, true) => folders.ThenByDescending(r => itemOf(r).Size),
            (_, true) => folders.ThenByDescending(r => itemOf(r).Name, StringComparer.CurrentCultureIgnoreCase),
            _ => folders.ThenBy(r => itemOf(r).Name, StringComparer.CurrentCultureIgnoreCase),
        };
        if (sort.Column != FileSortColumn.Name)
        {
            ordered = ordered.ThenBy(r => itemOf(r).Name, StringComparer.CurrentCultureIgnoreCase);
        }

        return ordered.ThenBy(r => itemOf(r).Id).ToList();
    }

    /// <summary>
    /// Type-ahead (letters typed on the list, as in Explorer and Finder): the index of the first name that starts with <paramref name="typed"/> (case and accents
    /// as the culture compares them), searched from the row <paramref name="current"/> on and round; the same letter again goes on to the next such name.
    /// -1: none.
    /// </summary>
    public static int TypeAhead(IReadOnlyList<string> names, string typed, int current)
    {
        if (names.Count == 0 || string.IsNullOrEmpty(typed))
        {
            return -1;
        }

        // "aaa" typed quickly = the third name with "a" (Explorer's cycling), any other text: the first name with that start
        var repeated = typed.Length > 1 && typed.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(typed[0]));
        var prefix = repeated ? typed[..1] : typed;
        var cycling = repeated || typed.Length == 1;
        var start = current < 0 ? 0 : cycling && Matches(names[Math.Min(current, names.Count - 1)], prefix) ? current + 1 : current;
        for (var step = 0; step < names.Count; step++)
        {
            var index = (start + step) % names.Count;
            if (Matches(names[index], prefix))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool Matches(string name, string prefix) => name.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>
    /// Why the dragged <paramref name="items"/> cannot go into the folder <paramref name="targetId"/> (null: the top) whose path from the top is
    /// <paramref name="targetPath"/> (the target included) – a folder into itself or into a folder below it; null: they can (items already there are left alone).
    /// </summary>
    public static string? DropProblem(IReadOnlyList<DriveItem> items, long? targetId, IReadOnlyList<DriveCrumb> targetPath)
    {
        if (items.Count == 0)
        {
            return T("Nichts ausgewählt.", "Nothing selected.");
        }

        if (targetId is { } target && items.FirstOrDefault(i => i.Id == target) is { } self)
        {
            return F("„{0}“ lässt sich nicht in sich selbst verschieben.", "“{0}” can’t be moved into itself.", self.Name);
        }

        if (items.FirstOrDefault(i => i.Kind == DriveItemKind.Folder && targetPath.Any(c => c.Id == i.Id)) is { } above)
        {
            return F("„{0}“ lässt sich nicht in einen Ordner darin verschieben.", "“{0}” can’t be moved into a folder inside it.", above.Name);
        }

        if (items.Any(i => i.IsTrashed))
        {
            return T("Was im Papierkorb liegt, erst wiederherstellen.", "Restore what is in the trash first.");
        }

        return null;
    }

    /// <summary>Whether every item is in <paramref name="targetId"/> already (a drop there changes nothing).</summary>
    public static bool AllThere(IReadOnlyList<DriveItem> items, long? targetId) => items.Count > 0 && items.All(i => i.ParentId == targetId);
}

/// <summary>Back and forward through the folders visited (Alt+←/→, the mouse's side buttons) like a browser: a new visit drops what was ahead.</summary>
public sealed class NavigationHistory<T>
{
    private readonly List<T> _entries = [];
    private int _index = -1;

    public T? Current => _index >= 0 ? _entries[_index] : default;

    public bool CanGoBack => _index > 0;

    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;

    public int Count => _entries.Count;

    /// <summary>A folder opened (not by back/forward): the entries ahead go; the same folder again is not added twice.</summary>
    public void Visit(T entry)
    {
        if (_index >= 0 && EqualityComparer<T>.Default.Equals(_entries[_index], entry))
        {
            return;
        }

        _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        _entries.Add(entry);
        _index = _entries.Count - 1;
    }

    public bool TryBack(out T entry)
    {
        var can = CanGoBack;
        entry = can ? _entries[--_index] : default!;
        return can;
    }

    public bool TryForward(out T entry)
    {
        var can = CanGoForward;
        entry = can ? _entries[++_index] : default!;
        return can;
    }
}
