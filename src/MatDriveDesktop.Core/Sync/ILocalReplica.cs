namespace MatDriveDesktop.Core.Sync;

/// <summary>
/// The local side of the sync – everything the engine does to the sync folder goes through here, so that another way of keeping the files can take its place:
/// <see cref="FullSyncReplica"/> keeps every file in the folder (Windows' full-sync mode, macOS without the File Provider, every test); the Windows files on
/// demand (Cloud Files API, a cloud sync root with placeholders, docs/DESIGN.md) are the second implementation of this interface (<see cref="PlaceholderReplica"/>):
/// <see cref="PutFileAsync"/> then makes or updates a placeholder (<c>CfCreatePlaceholders</c> / <c>CfUpdatePlaceholder</c>) instead of downloading – the
/// <see cref="IRemoteContent"/> it gets is what its FETCH_DATA callback streams with ranges –, <see cref="Scan"/> reports a dehydrated file with
/// <see cref="LocalEntry.IsPlaceholder"/> (the engine never uploads it, its state is <see cref="ItemState.Placeholder"/>), and a hydrated file that changed is an
/// ordinary local change. The engine (<see cref="SyncEngine"/>) stays the same.
/// <para>Paths are relative to <see cref="Root"/>, with '/', in NFC.</para>
/// </summary>
public interface ILocalReplica : IDisposable
{
    /// <summary>The sync folder (full path).</summary>
    string Root { get; }

    /// <summary>
    /// Every file and folder below the root, except what <paramref name="skip"/> says (ignored names, folders not selected – a skipped folder is not entered) and
    /// links (never followed). A name the rules refuse is reported to <paramref name="problems"/> (path, message) and left out.
    /// </summary>
    IReadOnlyDictionary<string, LocalEntry> Scan(Func<string, EntryKind, bool> skip, Action<string, string> problems);

    /// <summary>The item at <paramref name="path"/>, or null.</summary>
    LocalEntry? Stat(string path);

    /// <summary>Opens a file for reading (others may read too; an <see cref="IOException"/> while another program writes it).</summary>
    Stream OpenRead(string path);

    /// <summary>The SHA-256 of a file (hex, lower case).</summary>
    Task<string> HashAsync(string path, CancellationToken ct);

    void CreateFolder(string path);

    /// <summary>Moves or renames a file or a folder (with everything in it); the parent of the target is made when it is missing.</summary>
    void Move(string from, string to);

    /// <summary>Into the system's trash (Windows recycle bin, macOS Trash): what was removed on the server. Never a hard delete.</summary>
    void Recycle(string path);

    /// <summary>Removes a synced, unchanged copy whose folder is no longer selected (its content is on the server).</summary>
    void RemoveCopy(string path);

    /// <summary>
    /// Brings a file of the server here: the bytes into <c>name.&lt;etag&gt;.matdrive-part</c> (resumed with a range when one of the same version is there), checked
    /// against the SHA-256, then the target replaced at once; its modification time = the server's. When the target is no longer <paramref name="expected"/> (null: it
    /// must not exist) a <see cref="LocalChangedException"/> leaves it untouched. Answers the item as it is now.
    /// </summary>
    Task<LocalEntry> PutFileAsync(string path, RemoteFile file, IRemoteContent content, LocalEntry? expected, IProgress<long>? progress, CancellationToken ct);

    /// <summary>
    /// Both sides agree on the item now (uploaded, adopted with equal bytes, a folder made or found, or <see cref="LocalEntry.NeedsCommit"/>): the local side records
    /// it. Files on demand: the item becomes a placeholder with the server's identity (id, ETag, SHA-256) and is marked in sync. The full sync does nothing.
    /// </summary>
    void Commit(string path, BaseEntry entry);

    /// <summary>Reports changes in the folder (debounced by the engine). Changes the engine makes itself are reported too: a pass that finds nothing to do is cheap.</summary>
    void StartWatching(Action<LocalChange> changed);

    void StopWatching();
}

/// <summary>The system's trash; tests use a folder of their own.</summary>
public interface IRecycleBin
{
    void Recycle(string fullPath);
}
