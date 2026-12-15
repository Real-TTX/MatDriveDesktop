using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The business layer behind the smooth "Dateien" page: the listing cache (stale-while-revalidate, invalidated by own actions, a prefetched first page never
/// replacing a complete listing, the oldest going first), the prefetch of subfolders, uploads with progress, a name conflict and cancelling, copies, the move back
/// of "Rückgängig", the drag out (local file, the cache, a folder downloaded, the limit), and the pure rules (order, type-ahead, drop targets, back/forward).
/// </summary>
public sealed class FileListTests
{
    private static async Task<FakeDriveServer> SignInAsync(TestData data, IntegrationMode mode = IntegrationMode.AppOnly)
    {
        var server = new FakeDriveServer();
        AccountService.HandlerForTests = () => server;
        SettingsService.SetFolder(Path.Combine(data.Folder, "MatDrive"));
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        data.FinishSetup();
        SettingsService.SetIntegration(mode);
        SyncService.Start();
        return server;
    }

    private static DriveItem Item(long id, string name, bool folder = false, long size = 0, long? parent = null, int minutesAgo = 0) => new()
    {
        Id = id,
        Name = name,
        Kind = folder ? DriveItemKind.Folder : DriveItemKind.File,
        Size = size,
        ParentId = parent,
        ModifiedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
    };

    [Fact]
    public async Task A_folder_is_kept_after_its_listing_invalidated_by_own_actions_and_fetched_again()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var projects = server.AddFolder("Projekte");
        server.AddFile("Projekte/Plan.txt", "plan");
        server.AddFile("Notizen.txt", "notizen");
        try
        {
            Assert.Null(FilesService.CachedFolder(projects));
            var view = await FilesService.LoadFolderAsync(projects);
            Assert.True(view.IsComplete);
            Assert.Equal(["Plan.txt"], view.Listing.Items.Select(i => i.Name));
            Assert.Equal(["Projekte"], view.Listing.Path.Select(c => c.Name));
            Assert.Equal(LocalPresence.NotHere, view.StateOf(view.Listing.Items[0].Id).Presence);
            var cached = FilesService.CachedFolder(projects);
            Assert.NotNull(cached);
            Assert.False(cached.IsStale);

            // a rename here: the folder's listing takes the new name at once and is marked to be fetched again
            var renamed = await FilesService.RenameAsync(view.Listing.Items[0], "Plan 2026.txt");
            cached = FilesService.CachedFolder(projects)!;
            Assert.True(cached.IsStale);
            Assert.Equal(["Plan 2026.txt"], cached.Listing.Items.Select(i => i.Name));
            Assert.Equal(renamed.Id, cached.Listing.Items[0].Id);

            // a new folder in it, a move out of it: both folders stale; the fresh listing is no longer stale
            await FilesService.LoadFolderAsync(null);
            Assert.False(FilesService.CachedFolder(null)!.IsStale);
            await FilesService.MoveAsync([renamed], null);
            Assert.True(FilesService.CachedFolder(null)!.IsStale);
            Assert.True(FilesService.CachedFolder(projects)!.IsStale);
            var top = await FilesService.LoadFolderAsync(null);
            Assert.Contains(top.Listing.Items, i => i.Name == "Plan 2026.txt");
            Assert.False(FilesService.CachedFolder(null)!.IsStale);

            // the trash of a folder drops its listing
            var gone = top.Listing.Items.Single(i => i.Name == "Projekte");
            await FilesService.TrashItemsAsync([gone]);
            Assert.Null(FilesService.CachedFolder(projects));
            Assert.True(FilesService.CachedFolder(null)!.IsStale);

            // another account's listings are not this one's: signing out empties the cache
            await AccountService.SignOutAsync();
            Assert.Equal(0, FolderCache.Count);
        }
        finally
        {
            await SyncService.StopAsync();
        }
    }

    [Fact]
    public void The_cache_keeps_a_complete_listing_over_a_prefetched_page_and_drops_the_oldest_folders()
    {
        using var data = new TestData();
        SampleData.SignIn(Path.Combine(data.Folder, "MatDrive"));
        var empty = new Dictionary<long, LocalState>();
        FolderListing Listing(long id, params string[] names) => new(Item(id, $"F{id}", folder: true), [new DriveCrumb(id, $"F{id}")], names.Select((n, i) => Item(id * 1000 + i, n, parent: id)).ToList());

        FolderCache.Put(1, new FolderView(Listing(1, "a", "b", "c"), empty, IsComplete: true, AppClock.UtcNow));
        FolderCache.Put(1, new FolderView(Listing(1, "a"), empty, IsComplete: false, AppClock.UtcNow)); // a prefetch of the first page: ignored
        Assert.Equal(3, FolderCache.Get(1)!.Listing.Items.Count);
        Assert.True(FolderCache.IsFresh(1, TimeSpan.FromMinutes(1)));
        FolderCache.Invalidate([1]);
        Assert.False(FolderCache.IsFresh(1, TimeSpan.FromMinutes(1)));
        FolderCache.Put(1, new FolderView(Listing(1, "a"), empty, IsComplete: false, AppClock.UtcNow)); // stale: the first page is better than nothing new
        Assert.Single(FolderCache.Get(1)!.Listing.Items);

        // an upsert sorts the new row in, folders first
        FolderCache.Upsert(1, Item(5, "Neu", folder: true, parent: 1));
        Assert.Equal(["Neu", "a"], FolderCache.Get(1)!.Listing.Items.Select(i => i.Name));
        FolderCache.InvalidateAll();
        Assert.True(FolderCache.Get(1)!.IsStale);

        for (var id = 2L; id <= FolderCache.Capacity + 5; id++)
        {
            FolderCache.Put(id, new FolderView(Listing(id, "x"), empty, IsComplete: true, AppClock.UtcNow));
            if (id == 10)
            {
                Assert.NotNull(FolderCache.Get(1)); // used: it stays longer than folder 2
            }
        }

        Assert.Equal(FolderCache.Capacity, FolderCache.Count);
        Assert.Null(FolderCache.Get(2));
        Assert.NotNull(FolderCache.Get(FolderCache.Capacity + 5));
    }

    [Fact]
    public async Task Prefetching_keeps_the_first_page_of_each_subfolder_and_skips_fresh_ones()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var a = server.AddFolder("A");
        var b = server.AddFolder("B");
        server.AddFile("A/eins.txt", "1");
        for (var index = 0; index < DriveContract.MaxPageSize + 20; index++)
        {
            server.AddFile($"B/datei {index:0000}.txt", "x");
        }

        try
        {
            var top = await FilesService.LoadFolderAsync(null);
            var listings = server.Listings;
            Assert.Equal(2, await FilesService.PrefetchAsync(top.Listing.Items, top.Listing.Path));
            Assert.Equal(listings + 2, server.Listings); // one page each
            var first = FilesService.CachedFolder(a)!;
            Assert.True(first.IsComplete);
            Assert.Equal(["A"], first.Listing.Path.Select(c => c.Name));
            var big = FilesService.CachedFolder(b)!;
            Assert.False(big.IsComplete);
            Assert.Equal(DriveContract.MaxPageSize, big.Listing.Items.Count);
            Assert.Equal(0, await FilesService.PrefetchAsync(top.Listing.Items, top.Listing.Path)); // fresh: nothing again

            // opening it fetches everything
            var full = await FilesService.LoadFolderAsync(b);
            Assert.True(full.IsComplete);
            Assert.Equal(DriveContract.MaxPageSize + 20, full.Listing.Items.Count);
        }
        finally
        {
            await SyncService.StopAsync();
        }
    }

    [Fact]
    public async Task An_upload_reports_its_progress_names_a_conflict_in_the_activity_and_stops_when_cancelled()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var target = server.AddFolder("Ziel");
        server.AddFile("Ziel/b.txt", "schon da");
        var source = Path.Combine(data.Folder, "Quelle");
        Directory.CreateDirectory(Path.Combine(source, "Unter"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "aaaa");
        File.WriteAllText(Path.Combine(source, "Unter", "c.txt"), "cc");
        File.WriteAllText(Path.Combine(source, "Thumbs.db"), "ignored");
        var loose = Path.Combine(data.Folder, "b.txt");
        File.WriteAllText(loose, "bbb");
        try
        {
            var plan = FilesService.PlanUpload([source, loose]);
            Assert.Equal(3, plan.Files.Count);
            Assert.Equal(9, plan.TotalBytes);
            Assert.Equal([["Quelle"], ["Quelle", "Unter"]], plan.Folders.Select(f => f.ToArray()));

            var reports = new List<UploadProgress>();
            var uploaded = new List<UploadedFile>();
            var result = await FilesService.UploadAsync(plan, target, new SyncProgress<UploadProgress>(reports.Add), uploaded.Add);
            Assert.Equal(new UploadResult(3, 1, Cancelled: false), result);
            Assert.Equal([1, 2, 3], reports.Where(r => r.CurrentName.Length > 0).Select(r => r.FileNumber).Distinct());
            Assert.Equal(9, reports[^1].BytesDone);
            Assert.True(server.Exists("Ziel/Quelle/Unter/c.txt"));
            Assert.True(server.Exists("Ziel/b (2).txt"));
            Assert.Equal("schon da", server.Read("Ziel/b.txt"));
            var conflict = Assert.Single(uploaded, u => u.Renamed);
            Assert.Equal("b (2).txt", conflict.Item.Name);
            Assert.Contains(SyncService.Activity, a => a.Message.Contains("„b.txt“ gab es dort schon", StringComparison.Ordinal));
            Assert.Contains(uploaded, u => u.Item is { Name: "Quelle", Kind: DriveItemKind.Folder }); // the folder dropped shows as a row at once

            // cancelled after the first file: what is up stays, the rest is not sent
            using var cancel = new CancellationTokenSource();
            var second = FilesService.PlanUpload([Path.Combine(source, "a.txt"), loose]);
            var cancelled = await FilesService.UploadAsync(second, null, null, _ => cancel.Cancel(), cancel.Token);
            Assert.Equal(new UploadResult(1, 0, Cancelled: true), cancelled);
            Assert.True(server.Exists("a.txt"));
            Assert.False(server.Exists("b.txt"));
        }
        finally
        {
            await SyncService.StopAsync();
        }
    }

    [Fact]
    public async Task Copies_moves_back_and_refuses_a_folder_into_itself()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var a = server.AddFolder("A");
        var inner = server.AddFolder("A/Innen");
        var b = server.AddFolder("B");
        server.AddFile("A/Innen/x.txt", "x");
        server.AddFile("plan.txt", "plan");
        try
        {
            var top = (await FilesService.LoadFolderAsync(null)).Listing.Items;
            var folder = top.Single(i => i.Name == "A");
            var plan = top.Single(i => i.Name == "plan.txt");
            IReadOnlyList<DriveCrumb> innerPath = [new DriveCrumb(a, "A"), new DriveCrumb(inner, "Innen")];

            Assert.NotNull(FilesService.DropProblem([folder], a, [new DriveCrumb(a, "A")]));
            Assert.Contains("darin", FilesService.DropProblem([folder], inner, innerPath));
            var error = await Assert.ThrowsAsync<BusinessException>(() => FilesService.CopyAsync([folder], inner, innerPath));
            Assert.Contains("kopieren", error.Message);

            var copies = await FilesService.CopyAsync([folder, plan], b, [new DriveCrumb(b, "B")]);
            Assert.Equal(["A", "plan.txt"], copies.Select(c => c.Name));
            Assert.True(server.Exists("B/A/Innen/x.txt"));
            Assert.Equal("plan", server.Read("B/plan.txt"));
            Assert.True(server.Exists("A/Innen/x.txt")); // the original stays
            var again = await FilesService.CopyAsync([plan], null, []);
            Assert.Equal("Kopie von plan.txt", again.Single().Name);

            // a move and its "Rückgängig"
            Assert.Equal(1, await FilesService.MoveAsync([plan], a, [new DriveCrumb(a, "A")]));
            Assert.True(server.Exists("A/plan.txt"));
            Assert.Equal(1, await FilesService.MoveBackAsync([plan], a));
            Assert.True(server.Exists("plan.txt"));
            Assert.False(server.Exists("A/plan.txt"));
        }
        finally
        {
            await SyncService.StopAsync();
        }
    }

    [Fact]
    public async Task A_drag_out_hands_over_local_files_the_cache_and_downloaded_folders_within_its_limit()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        server.AddFolder("Ordner");
        server.AddFolder("Ordner/Tief");
        server.AddFile("Ordner/eins.txt", "eins");
        server.AddFile("Ordner/Tief/zwei.txt", "zwei");
        server.AddFile("datei.txt", "datei");
        try
        {
            var top = (await FilesService.LoadFolderAsync(null)).Listing.Items;
            var export = await FilesService.PrepareExportAsync(top);
            Assert.Equal(2, export.Paths.Count);
            var folder = export.Paths.Single(p => Path.GetFileName(p) == "Ordner");
            Assert.StartsWith(FilesService.ExportFolder(), folder);
            Assert.Equal("zwei", File.ReadAllText(Path.Combine(folder, "Tief", "zwei.txt")));
            var file = export.Paths.Single(p => Path.GetFileName(p) == "datei.txt");
            Assert.StartsWith(SyncService.CacheFolder(AccountService.Current), file); // the copy of the cache
            Assert.Equal("datei", File.ReadAllText(file));
            Assert.Equal(13, export.DownloadedBytes);

            // the file is in the cache now: no download the second time
            var second = await FilesService.PrepareExportAsync([top.Single(i => i.Name == "datei.txt")]);
            Assert.Equal(0, second.DownloadedBytes);

            // more than the limit: nothing is downloaded, the person is told to use "Herunterladen …"
            FilesService.ExportLimitForTests = 6;
            var error = await Assert.ThrowsAsync<BusinessException>(() => FilesService.PrepareExportAsync([top.Single(i => i.Name == "Ordner")]));
            Assert.Contains("Herunterladen", error.Message);
        }
        finally
        {
            await SyncService.StopAsync();
        }
    }

    [Fact]
    public void The_rules_order_jump_refuse_and_go_back_and_forward()
    {
        var rows = new[]
        {
            Item(1, "beta.txt", size: 30, minutesAgo: 5),
            Item(2, "Alpha", folder: true, minutesAgo: 1),
            Item(3, "alpha.txt", size: 10, minutesAgo: 1),
            Item(4, "Zeta", folder: true, minutesAgo: 9),
            Item(5, "gamma.txt", size: 20, minutesAgo: 3),
        };
        string[] Names(FileSort sort) => FileListRules.Sort(rows, r => r, sort).Select(r => r.Name).ToArray();
        Assert.Equal(["Alpha", "Zeta", "alpha.txt", "beta.txt", "gamma.txt"], Names(FileSort.ByName));
        Assert.Equal(["Zeta", "Alpha", "gamma.txt", "beta.txt", "alpha.txt"], Names(FileSort.ByName.Click(FileSortColumn.Name)));
        Assert.Equal(["Alpha", "Zeta", "beta.txt", "gamma.txt", "alpha.txt"], Names(FileSort.Default(FileSortColumn.Size)));
        Assert.Equal(["Alpha", "Zeta", "alpha.txt", "gamma.txt", "beta.txt"], Names(FileSort.Default(FileSortColumn.Size).Click(FileSortColumn.Size)));
        Assert.Equal(["Alpha", "Zeta", "alpha.txt", "gamma.txt", "beta.txt"], Names(FileSort.Default(FileSortColumn.Modified)));
        Assert.True(FileSort.ByName.Click(FileSortColumn.Size).Descending); // the largest first

        string[] names = ["Alpha", "Zeta", "alpha.txt", "beta.txt", "Ärger.txt", "gamma.txt"];
        Assert.Equal(0, FileListRules.TypeAhead(names, "a", -1));
        Assert.Equal(2, FileListRules.TypeAhead(names, "a", 0)); // the same letter again: the next one
        Assert.Equal(2, FileListRules.TypeAhead(names, "aa", 0));
        Assert.Equal(2, FileListRules.TypeAhead(names, "alpha.", 0));
        Assert.Equal(3, FileListRules.TypeAhead(names, "b", 2));
        Assert.Equal(0, FileListRules.TypeAhead(names, "a", 2)); // round to the start
        Assert.Equal(-1, FileListRules.TypeAhead(names, "q", 0));

        var folder = Item(7, "Projekte", folder: true);
        Assert.Contains("sich selbst", FileListRules.DropProblem([folder], 7, [new DriveCrumb(7, "Projekte")]));
        Assert.Contains("darin", FileListRules.DropProblem([folder], 9, [new DriveCrumb(7, "Projekte"), new DriveCrumb(9, "A")]));
        Assert.Null(FileListRules.DropProblem([folder, rows[0]], 4, [new DriveCrumb(4, "Zeta")]));
        Assert.True(FileListRules.AllThere([rows[0]], null));

        var history = new NavigationHistory<string>();
        history.Visit("top");
        history.Visit("a");
        history.Visit("a"); // the same again: not twice
        history.Visit("b");
        Assert.True(history.TryBack(out var back) && back == "a");
        Assert.True(history.TryBack(out back) && back == "top");
        Assert.False(history.TryBack(out _));
        Assert.True(history.TryForward(out var forward) && forward == "a");
        history.Visit("c"); // a new way: "b" ahead goes
        Assert.False(history.CanGoForward);
        Assert.Equal(3, history.Count);
    }

    /// <summary>An <see cref="IProgress{T}"/> that reports at once (no synchronization context).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
