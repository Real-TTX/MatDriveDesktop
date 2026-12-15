using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// A folder as the "Dateien" page shows it, with where its items are on this computer (<see cref="States"/>, computed in the same background step as the
/// listing). <see cref="IsComplete"/> is false for a listing prefetched with its first page only; <see cref="IsStale"/> = an own action, the feed or the
/// engine changed something since it was fetched (it is still shown at once, and fetched again).
/// </summary>
public sealed record FolderView(FolderListing Listing, IReadOnlyDictionary<long, LocalState> States, bool IsComplete, DateTimeOffset FetchedAt, bool IsStale = false)
{
    /// <summary>Where an item is on this computer (not known: not here).</summary>
    public LocalState StateOf(long id) => States.GetValueOrDefault(id) ?? new LocalState(LocalPresence.NotHere);
}

/// <summary>
/// The listings of folders seen or prefetched in this session, in memory, per account (stale-while-revalidate for the "Dateien" page): a folder seen before
/// is shown at once and fetched again in the background. Own actions invalidate the folders they touch (<see cref="Invalidate"/>), the feed and the engine
/// every folder (<see cref="InvalidateAll"/>: <see cref="SyncService.ActivityAdded"/>). At most <see cref="Capacity"/> folders, the ones used longest ago go
/// first. Thread-safe.
/// </summary>
public static class FolderCache
{
    /// <summary>The most folders kept.</summary>
    public const int Capacity = 300;

    private static readonly object Gate = new();
    private static readonly Dictionary<(string Account, long Folder), Entry> Entries = [];
    private static long _clock;
    private static int _hooked;

    /// <summary>How many folders are kept (tests).</summary>
    public static int Count
    {
        get
        {
            lock (Gate)
            {
                return Entries.Count;
            }
        }
    }

    /// <summary>The folder as it was fetched last (null: never seen in this session).</summary>
    public static FolderView? Get(long? folderId)
    {
        Hook();
        lock (Gate)
        {
            if (!Entries.TryGetValue(Key(folderId), out var entry))
            {
                return null;
            }

            entry.Used = ++_clock;
            return entry.View;
        }
    }

    /// <summary>Keeps a fetched folder (a prefetched first page never replaces a complete listing that is not stale).</summary>
    public static void Put(long? folderId, FolderView view)
    {
        Hook();
        lock (Gate)
        {
            var key = Key(folderId);
            if (!view.IsComplete && Entries.TryGetValue(key, out var existing) && existing.View is { IsComplete: true, IsStale: false })
            {
                return;
            }

            Entries[key] = new Entry(view) { Used = ++_clock };
            while (Entries.Count > Capacity)
            {
                Entries.Remove(Entries.MinBy(pair => pair.Value.Used).Key);
            }
        }
    }

    /// <summary>One item changed in a folder that is kept (a new row of an upload, a rename): the listing takes it at once.</summary>
    public static void Upsert(long? folderId, DriveItem item, LocalState? state = null)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(Key(folderId), out var entry))
            {
                return;
            }

            var listing = entry.View.Listing;
            var items = listing.Items.Where(i => i.Id != item.Id).Append(item).ToList();
            var states = new Dictionary<long, LocalState>(entry.View.States);
            if (state is not null)
            {
                states[item.Id] = state;
            }

            entry.View = entry.View with { Listing = listing with { Items = FileListRules.FoldersFirst(items) }, States = states };
        }
    }

    /// <summary>These folders changed (an own action): kept, but fetched again when shown or prefetched.</summary>
    public static void Invalidate(IEnumerable<long?> folderIds)
    {
        lock (Gate)
        {
            foreach (var folderId in folderIds.Distinct())
            {
                if (Entries.TryGetValue(Key(folderId), out var entry))
                {
                    entry.View = entry.View with { IsStale = true };
                }
            }
        }
    }

    /// <summary>Something changed somewhere (the feed, the engine, a restore into an unknown folder): every folder is fetched again when shown.</summary>
    public static void InvalidateAll()
    {
        lock (Gate)
        {
            foreach (var entry in Entries.Values)
            {
                entry.View = entry.View with { IsStale = true };
            }
        }
    }

    /// <summary>A folder that is gone (moved away elsewhere, deleted): its listing goes.</summary>
    public static void Remove(long? folderId)
    {
        lock (Gate)
        {
            Entries.Remove(Key(folderId));
        }
    }

    /// <summary>Every folder goes (sign-out, tests).</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
        }
    }

    /// <summary>Whether a folder needs no prefetch: kept, not stale and younger than <paramref name="maxAge"/>.</summary>
    public static bool IsFresh(long? folderId, TimeSpan maxAge)
    {
        lock (Gate)
        {
            return Entries.TryGetValue(Key(folderId), out var entry) && !entry.View.IsStale && AppClock.UtcNow - entry.View.FetchedAt < maxAge;
        }
    }

    private static (string, long) Key(long? folderId) => (AccountKey(), folderId ?? 0);

    private static string AccountKey() => SyncService.SampleForSnapshots?.Drive is not null ? "sample" : AccountService.Current.Key;

    /// <summary>The feed and the engine invalidate every folder (a change of the server or of this computer).</summary>
    private static void Hook()
    {
        if (Interlocked.Exchange(ref _hooked, 1) == 0)
        {
            SyncService.ActivityAdded += (_, _) => InvalidateAll();
        }
    }

    private sealed class Entry(FolderView view)
    {
        public FolderView View { get; set; } = view;

        public long Used { get; set; }
    }
}
