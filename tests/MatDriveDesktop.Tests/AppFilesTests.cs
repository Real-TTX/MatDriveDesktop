using System.Text;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The files of the app without a sync folder ("Nur in der App", <see cref="AppFiles"/>) against <see cref="FakeDriveServer"/>: open = download into the cache (used
/// again while the server has that version, resumed with a range), a saved change goes up with If-Match, a change on the server meanwhile becomes a conflict copy
/// next to the original (the edit is never lost, the file follows the copy), a file deleted on the server goes up again, offline the last copy opens and changes
/// wait, the cache limit removes old files but never changed or recently opened ones, the sign-out puts changes not uploaded into the trash.
/// </summary>
public sealed class AppFilesTests : IAsyncLifetime
{
    private readonly TestData _data = new();
    private readonly FakeDriveServer _server = new();
    private readonly List<AppFiles> _files = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var files in _files)
        {
            await files.DisposeAsync();
        }

        _data.Dispose();
    }

    [Fact]
    public async Task Opening_downloads_into_the_cache_and_uses_the_copy_again_while_the_server_has_that_version()
    {
        _server.AddFolder("Projekte");
        var id = _server.AddFile("Projekte/Angebot.txt", "Version 1");
        var files = Create();

        var opened = await files.OpenAsync(id, CancellationToken.None);
        Assert.False(opened.FromCache);
        Assert.False(opened.IsOffline);
        Assert.Equal(Path.Combine(files.CacheFolder, id.ToString(), "Angebot.txt"), opened.Path);
        Assert.Equal("Version 1", File.ReadAllText(opened.Path));
        Assert.StartsWith(Path.Combine(_data.Folder, "data", "cache"), files.CacheFolder);
        Assert.Single(files.Files);
        Assert.Equal(CachedFileState.InSync, files.Files[0].State);

        var contentRequests = ContentRequests();
        var again = await files.OpenAsync(id, CancellationToken.None);
        Assert.True(again.FromCache);
        Assert.Equal(contentRequests, ContentRequests()); // no second download

        // a new version on the server: downloaded into the same place
        _server.Update("Projekte/Angebot.txt", "Version 2");
        var newer = await files.OpenAsync(id, CancellationToken.None);
        Assert.False(newer.FromCache);
        Assert.Equal(opened.Path, newer.Path);
        Assert.Equal("Version 2", File.ReadAllText(newer.Path));

        // the index survives a restart
        var restarted = Create();
        Assert.True((await restarted.OpenAsync(id, CancellationToken.None)).FromCache);

        // a folder is no file; the listing of a folder
        await Assert.ThrowsAsync<BusinessException>(() => files.OpenAsync(_server.IdOf("Projekte"), CancellationToken.None));
        Assert.Equal(["Angebot.txt"], (await files.ListAsync(_server.IdOf("Projekte"), CancellationToken.None)).Select(i => i.Name));
    }

    [Fact]
    public async Task A_broken_download_resumes_with_a_range_and_the_checksum_is_checked()
    {
        var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();
        var id = _server.AddFile("Groß.bin", bytes);
        var files = Create();
        var item = await Client().GetItemAsync(id, CancellationToken.None);

        // a part of this version left by a broken download
        var target = Path.Combine(files.CacheFolder, id.ToString(), "Groß.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = $"{target}.{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(item.ETag!)))[..12]}.matdrive-part";
        File.WriteAllBytes(part, bytes[..100_000]);

        var ranges = _server.RangeRequests;
        var opened = await files.OpenAsync(item, CancellationToken.None);
        Assert.Equal(ranges + 1, _server.RangeRequests);
        Assert.Equal(bytes, File.ReadAllBytes(opened.Path));
        Assert.False(File.Exists(part));
    }

    [Fact]
    public async Task A_saved_change_goes_up_with_the_version_it_came_from()
    {
        var id = _server.AddFile("Notizen.txt", "vorher");
        var files = Create();
        var opened = await files.OpenAsync(id, CancellationToken.None);

        Edit(opened.Path, "in der App geändert");
        await files.SyncOnceAsync(CancellationToken.None);

        Assert.Equal("in der App geändert", _server.Read("Notizen.txt"));
        Assert.Equal(2, _server.Versions("Notizen.txt"));
        Assert.Equal(CachedFileState.InSync, files.Files[0].State);
        Assert.Contains(files.Activity, a => a.Kind == ActivityKind.Uploaded && a.Path == "Notizen.txt");

        // a second save goes up as a third version (the new ETag was kept); a look without a change does nothing
        Edit(opened.Path, "noch einmal");
        await files.SyncOnceAsync(CancellationToken.None);
        await files.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("noch einmal", _server.Read("Notizen.txt"));
        Assert.Equal(3, _server.Versions("Notizen.txt"));
        Assert.Equal(SyncState.UpToDate, files.Status.State);
        Assert.Equal(AppFiles.IdleMessage, files.Status.Message);
    }

    [Fact]
    public async Task Changed_on_the_server_meanwhile_the_edit_goes_up_as_a_conflict_copy_next_to_it_and_the_file_follows_the_copy()
    {
        _server.AddFolder("Projekte");
        var id = _server.AddFile("Projekte/Plan.txt", "Original");
        var files = Create();
        var opened = await files.OpenAsync(id, CancellationToken.None);

        _server.Update("Projekte/Plan.txt", "elsewhere");
        Edit(opened.Path, "meine Fassung");
        await files.SyncOnceAsync(CancellationToken.None);

        Assert.Equal("elsewhere", _server.Read("Projekte/Plan.txt"));
        var copy = _server.Paths().Single(p => p.StartsWith("Projekte/Plan (Konflikt von ANNA-PC ", StringComparison.Ordinal));
        Assert.Equal("meine Fassung", _server.Read(copy));
        var cached = files.Files.Single();
        Assert.Equal(_server.IdOf(copy), cached.ItemId);
        Assert.Equal(opened.Path, files.FullPath(cached)); // the program keeps its file
        Assert.Contains(files.Activity, a => a.Kind == ActivityKind.Conflict);

        Edit(opened.Path, "weiter an meiner Fassung");
        await files.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("weiter an meiner Fassung", _server.Read(copy));
        Assert.Equal("elsewhere", _server.Read("Projekte/Plan.txt"));
    }

    [Fact]
    public async Task Deleted_on_the_server_the_edit_goes_up_again_under_its_name()
    {
        _server.AddFolder("Weg");
        var id = _server.AddFile("Weg/Liste.txt", "alt");
        var files = Create();
        var opened = await files.OpenAsync(id, CancellationToken.None);

        _server.Trash("Weg");
        Edit(opened.Path, "noch gebraucht");
        await files.SyncOnceAsync(CancellationToken.None);

        Assert.Equal("noch gebraucht", _server.Read("Liste.txt")); // its folder is gone too: at the top
        Assert.Equal(_server.IdOf("Liste.txt"), files.Files.Single().ItemId);
    }

    [Fact]
    public async Task Offline_the_last_copy_opens_changes_wait_and_go_up_when_the_server_is_back()
    {
        var id = _server.AddFile("Reise.txt", "Plan");
        var other = _server.AddFile("Nie geöffnet.txt", "x");
        var files = Create();
        var opened = await files.OpenAsync(id, CancellationToken.None);

        _server.Offline = true;
        var offline = await files.OpenAsync(id, CancellationToken.None);
        Assert.True(offline.IsOffline);
        Assert.Equal(opened.Path, offline.Path);
        var refused = await Assert.ThrowsAsync<BusinessException>(() => files.OpenAsync(other, CancellationToken.None));
        Assert.Contains("Keine Verbindung", refused.Message);

        Edit(opened.Path, "unterwegs geändert");
        await files.SyncOnceAsync(CancellationToken.None);
        Assert.Equal(SyncState.Offline, files.Status.State);
        Assert.Contains("1 Änderung", files.Status.Message);
        Assert.Equal(1, files.PendingChanges);
        Assert.Equal("Plan", _server.Read("Reise.txt"));

        _server.Offline = false;
        await files.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("unterwegs geändert", _server.Read("Reise.txt"));
        Assert.Equal(0, files.PendingChanges);
        Assert.Equal(SyncState.UpToDate, files.Status.State);
    }

    [Fact]
    public async Task The_cache_limit_removes_the_files_opened_longest_ago_never_a_changed_or_a_recent_one()
    {
        var ids = Enumerable.Range(1, 4).Select(i => _server.AddFile($"Datei {i}.bin", new byte[1000])).ToList();
        var limit = 100_000L;
        var files = Create(o => o with { MaxCacheBytes = () => limit, KeepRecentlyOpened = TimeSpan.Zero });
        var paths = new List<string>();
        foreach (var id in ids)
        {
            paths.Add((await files.OpenAsync(id, CancellationToken.None)).Path);
            await Task.Delay(20);
        }

        Assert.Equal(4000, files.CacheBytes);
        File.AppendAllText(paths[0], "geändert"); // the oldest, but changed: stays
        limit = 2500;
        Assert.Equal(2, files.Cleanup());
        Assert.True(File.Exists(paths[0]));
        Assert.False(File.Exists(paths[1]));
        Assert.False(File.Exists(paths[2]));
        Assert.True(File.Exists(paths[3]));

        // a recently opened file stays even over the limit; "Leeren" keeps the changed one
        var keep = Create(o => o with { MaxCacheBytes = () => 0 });
        Assert.Equal(0, keep.Cleanup());
        var (removed, kept) = keep.Clear();
        Assert.Equal(1, removed);
        Assert.Equal(1, kept);
        Assert.True(File.Exists(paths[0]));
    }

    [Fact]
    public async Task A_file_its_program_wrote_back_after_a_clean_up_goes_up_as_a_conflict_copy_and_the_sign_out_trashes_changes_not_uploaded()
    {
        var id = _server.AddFile("Brief.txt", "Hallo");
        var files = Create(o => o with { KeepRecentlyOpened = TimeSpan.Zero });
        var opened = await files.OpenAsync(id, CancellationToken.None);
        files.Clear();
        Assert.False(File.Exists(opened.Path));

        // the editor saves again into the folder of the item
        Directory.CreateDirectory(Path.GetDirectoryName(opened.Path)!);
        Edit(opened.Path, "Hallo Welt");
        await files.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("Hallo", _server.Read("Brief.txt"));
        Assert.Contains(_server.Paths(), p => p.StartsWith("Brief (Konflikt von ANNA-PC ", StringComparison.Ordinal));

        // a change not uploaded at the sign-out: into the trash, the cache goes
        _server.Offline = true;
        Edit(opened.Path, "nicht mehr hochgeladen");
        await files.SyncOnceAsync(CancellationToken.None);
        await files.DisposeAsync();
        _files.Remove(files);
        var trash = new FolderRecycleBin(Path.Combine(_data.Folder, "trash"));
        Assert.Equal(1, AppFiles.Discard(files.CacheFolder, trash));
        Assert.Single(trash.Recycled);
        Assert.False(Directory.Exists(files.CacheFolder));
    }

    [Fact]
    public async Task A_new_file_of_the_computer_goes_into_a_folder_of_the_server_with_a_free_name()
    {
        _server.AddFolder("Ablage");
        _server.AddFile("Ablage/Scan.pdf", "alt");
        var files = Create();
        var local = Path.Combine(_data.Folder, "Scan.pdf");
        File.WriteAllText(local, "neu");
        var item = await files.UploadNewAsync(local, _server.IdOf("Ablage"), CancellationToken.None);
        Assert.Equal("Scan (2).pdf", item.Name);
        Assert.Equal("neu", _server.Read("Ablage/Scan (2).pdf"));
    }

    // ---- helpers ----

    private AppFiles Create(Func<AppFilesOptions, AppFilesOptions>? configure = null)
    {
        var options = new AppFilesOptions
        {
            CacheFolder = Path.Combine(_data.Folder, "data", "cache", "account"),
            DeviceName = "ANNA-PC",
            StableFor = TimeSpan.Zero,
            Debounce = TimeSpan.FromMilliseconds(50),
            SimpleUploadLimit = 1024,
        };
        var files = new AppFiles(Client(), configure?.Invoke(options) ?? options);
        _files.Add(files);
        return files;
    }

    private DriveClient Client() => new(FakeDriveServer.Url, new DriveCredentials.AppPassword(FakeDriveServer.Email, FakeDriveServer.Password), "ANNA-PC", _server);

    private int ContentRequests() => _server.Log.Count(l => l.StartsWith("GET ", StringComparison.Ordinal) && l.EndsWith("/content", StringComparison.Ordinal));

    private static void Edit(string path, string text)
    {
        File.WriteAllText(path, text, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-5));
    }
}
