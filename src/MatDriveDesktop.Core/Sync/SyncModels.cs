using MatCloud.Contract.Drive;

namespace MatDriveDesktop.Core.Sync;

public enum EntryKind
{
    Folder = 1,
    File = 2,
}

/// <summary>
/// An item of the local side as a scan sees it. <see cref="Path"/> is relative to the sync folder, with '/' and in Unicode NFC. <see cref="Mtime"/> = the last write
/// time in UTC ticks. <see cref="IsPlaceholder"/>: the bytes are not on this computer (Windows files on demand: a dehydrated placeholder) – never uploaded.
/// <see cref="NeedsCommit"/>: the local side wants <see cref="ILocalReplica.Commit"/> for this item even when nothing changed (files on demand: a plain file or
/// folder in the sync root that is not a placeholder yet – e.g. after switching from the full sync).
/// </summary>
public sealed record LocalEntry(string Path, EntryKind Kind, long Size, long Mtime, bool IsPlaceholder = false, bool NeedsCommit = false);

/// <summary>An item of the server as the feed or the listing said (the mirror of the server in the state database).</summary>
public sealed record RemoteNode(long Id, long? ParentId, EntryKind Kind, string Name, long Size, string? ETag, string? Sha256, DateTimeOffset Modified, string? ModifiedBy)
{
    public static RemoteNode From(DriveItem item) => new(item.Id, item.ParentId, item.Kind == DriveItemKind.Folder ? EntryKind.Folder : EntryKind.File, item.Name,
        item.Size, item.ETag, item.Sha256, item.ModifiedAt, item.ModifiedBy);
}

/// <summary>The state of an item in the state database.</summary>
public enum ItemState
{
    Synced = 0,

    /// <summary>Windows files on demand: the item is a placeholder, its bytes are on the server only.</summary>
    Placeholder = 1,

    Conflict = 2,
    Error = 3,
}

/// <summary>
/// The base of the three-way comparison: the last state both sides agreed on – the server's (<see cref="ETag"/>, <see cref="Sha256"/>, <see cref="Size"/>) and this
/// computer's (<see cref="LocalMtime"/>, <see cref="LocalSize"/>) – and where the item lies (<see cref="Path"/>).
/// </summary>
public sealed record BaseEntry(
    long Id,
    long? ParentId,
    EntryKind Kind,
    string Name,
    string Path,
    string? ETag,
    string? Sha256,
    DateTimeOffset RemoteModified,
    long Size,
    long LocalMtime,
    long LocalSize,
    ItemState State = ItemState.Synced);

/// <summary>A file of the server that the local side should have (<see cref="ILocalReplica.PutFileAsync"/>).</summary>
public sealed record RemoteFile(long Id, string Name, long Size, string? ETag, string? Sha256, DateTimeOffset Modified);

/// <summary>A change the watcher saw (<see cref="OldPath"/> with a rename).</summary>
public sealed record LocalChange(string Path, string? OldPath = null);

/// <summary>The bytes of a remote file, from an offset on (a range request).</summary>
public interface IRemoteContent
{
    Task<Drive.DownloadResult> CopyToAsync(Stream destination, long offset, IProgress<long>? progress, CancellationToken ct);
}

/// <summary>The bytes of the item <paramref name="id"/> through the drive client (<c>GET /items/{id}/content</c> with a range).</summary>
public sealed class RemoteContent(Drive.DriveClient client, long id) : IRemoteContent
{
    public Task<Drive.DownloadResult> CopyToAsync(Stream destination, long offset, IProgress<long>? progress, CancellationToken ct) =>
        client.DownloadAsync(id, destination, offset, progress, ct);
}

/// <summary>The local file changed while a download was on its way: the engine keeps it as a conflict copy.</summary>
public sealed class LocalChangedException(string path) : IOException(F("{0} wurde während der Übertragung geändert.", "{0} was changed during the transfer.", path))
{
    public string Path { get; } = path;
}

/// <summary>What the engine does right now (the tray, the overview).</summary>
public enum SyncState
{
    /// <summary>Not signed in.</summary>
    SignedOut,

    /// <summary>Starting: the first listing.</summary>
    Starting,

    UpToDate,
    Syncing,
    Paused,

    /// <summary>The server cannot be reached.</summary>
    Offline,

    /// <summary>Something needs the person: items that failed, a full drive, a mass delete waiting for an answer.</summary>
    Error,

    /// <summary>Signed in, but the first-start setup (folder, selection) is not done: nothing is synced yet (<see cref="Business.SetupService"/>).</summary>
    SetupRequired,
}

/// <summary>The state with its words, what is on its way and the space of the account.</summary>
public sealed record SyncStatus(SyncState State, string Message)
{
    public int Pending { get; init; }

    public IReadOnlyList<TransferProgress> Transfers { get; init; } = [];

    public DateTimeOffset? LastSync { get; init; }

    public long? UsedBytes { get; init; }

    public long? QuotaBytes { get; init; }

    /// <summary>The storage on the server is full: uploads wait (the notification "Speicherplatz voll"; the message says it in the language of the program).</summary>
    public bool QuotaFull { get; init; }

    public int ErrorCount { get; init; }

    /// <summary>The mass-delete guard waits for an answer.</summary>
    public MassDeletePrompt? MassDelete { get; init; }

    /// <summary>The server has no change feed (an older server): a listing every 5 minutes.</summary>
    public bool HasNoFeed { get; init; }
}

public enum TransferDirection
{
    Upload,
    Download,
}

/// <summary>A transfer on its way.</summary>
public sealed record TransferProgress(string Path, TransferDirection Direction, long Size, long Done);

public enum ActivityKind
{
    Downloaded,
    Uploaded,
    Created,
    Moved,
    DeletedHere,
    DeletedThere,
    Conflict,
    Error,
    Info,

    /// <summary>macOS File Provider: changed or new on the server (the Finder brings it when it is opened).</summary>
    Changed,
}

/// <summary>A line of "Aktivität".</summary>
public sealed record ActivityEntry(DateTimeOffset Time, ActivityKind Kind, string Path, string Message)
{
    public bool IsError => Kind == ActivityKind.Error;
}

/// <summary>More deletions than the guard allows wait for the person: <see cref="Local"/> on this computer (to the trash on the server), <see cref="Remote"/> elsewhere.</summary>
public sealed record MassDeletePrompt(int Local, int Remote, IReadOnlyList<string> Examples)
{
    public int Total => Local + Remote;
}

/// <summary>Where an item of the server is on this computer (the folder modes; "Nur in der App": always <see cref="NotHere"/>).</summary>
public enum LocalPresence
{
    /// <summary>No synced folder ("Nur in der App", macOS' File Provider, not signed in) – the page shows no column.</summary>
    NotHere,

    /// <summary>On this computer (the bytes are here).</summary>
    Here,

    /// <summary>Windows' files on demand: a placeholder, the bytes come when it is opened.</summary>
    OnlineOnly,

    /// <summary>In a folder that is not selected (Auswahl): only on the server.</summary>
    NotSelected,

    /// <summary>Not synced yet (new on the server, or the engine has not come to it).</summary>
    Pending,
}

/// <summary>An item's place on this computer: <see cref="Presence"/> and its full path when it has one.</summary>
public sealed record LocalState(LocalPresence Presence, string? FullPath = null);

/// <summary>An item of the synced folder found by its path (the Explorer's context menu).</summary>
public sealed record LocalItem(long Id, string Name, bool IsFolder, string FullPath);
