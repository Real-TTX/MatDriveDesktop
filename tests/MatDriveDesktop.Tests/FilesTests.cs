using System.Text;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform.Windows;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// "Dateien", "Freigeben" and "Versionen" in the business layer against <see cref="FakeDriveServer"/>: the client's calls of sharing (links with password, expiry,
/// upload, download, note – changed, the password kept and removed, deleted; people found by the exact address, the role changed, removed; errors with their field)
/// and of versions (list, content, restore as a new version), the lists of the page (a folder with its path, search, Zuletzt, Mit Stern, Papierkorb, restore, delete
/// for good), the checks of <see cref="FilesService"/>, a version opened as a read-only copy, uploads of folders, the path → item lookup of the engine and where items
/// are on this computer, the commands of the Explorer and Finder (arguments, matdrive:// addresses, request files, the single instance forwarding them), and the
/// Explorer's context menu written into a fake registry (never the real one).
/// </summary>
public sealed class FilesTests : IAsyncLifetime
{
    private readonly TestData _data = new();
    private readonly FakeDriveServer _server = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _data.Dispose();
        return Task.CompletedTask;
    }

    private DriveClient Client() => new(FakeDriveServer.Url, new DriveCredentials.AppPassword(FakeDriveServer.Email, FakeDriveServer.Password), "ANNA-PC", _server);

    private async Task SignInAsync(IntegrationMode mode = IntegrationMode.AppOnly)
    {
        AccountService.HandlerForTests = () => _server;
        SettingsService.SetFolder(Path.Combine(_data.Folder, "MatDrive"));
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        _data.FinishSetup();
        SettingsService.SetIntegration(mode);
    }

    // ---- the client ----

    [Fact]
    public async Task The_client_makes_changes_and_deletes_links_and_keeps_or_removes_the_password()
    {
        var folder = _server.AddFolder("Projekte");
        var file = _server.AddFile("Projekte/Plan.pdf", "plan");
        using var client = Client();

        var empty = await client.GetSharesAsync(folder, CancellationToken.None);
        Assert.Empty(empty.Links);
        Assert.Equal(FakeDriveServer.WebUrlOf(folder, folder: true), empty.WebUrl);
        Assert.True(empty.CanShare);

        var until = DateTimeOffset.UtcNow.AddDays(3);
        var link = await client.CreateLinkAsync(folder, new DriveLinkRequest("geheim1", false, until, AllowUpload: true, AllowDownload: false, Note: "Für Bert"), CancellationToken.None);
        Assert.True(link.HasPassword);
        Assert.True(link.AllowUpload);
        Assert.False(link.AllowDownload);
        Assert.Equal("Für Bert", link.Note);
        Assert.Equal("geheim1", _server.LinkPasswords[link.Id]);

        // PUT is the whole state: a password left out stays, removePassword takes it away; the address stays the same
        var changed = await client.ChangeLinkAsync(folder, link.Id, new DriveLinkRequest(null, false, null, false, true, null), CancellationToken.None);
        Assert.Equal(link.Url, changed.Url);
        Assert.True(changed.HasPassword);
        Assert.Null(changed.ExpiresAt);
        var removed = await client.ChangeLinkAsync(folder, link.Id, new DriveLinkRequest(null, RemovePassword: true), CancellationToken.None);
        Assert.False(removed.HasPassword);

        // the server's checks come back with their field
        var upload = await Assert.ThrowsAsync<DriveApiException>(() => client.CreateLinkAsync(file, new DriveLinkRequest(AllowUpload: true), CancellationToken.None));
        Assert.Equal("allowUpload", upload.Field);
        var past = await Assert.ThrowsAsync<DriveApiException>(() => client.CreateLinkAsync(file, new DriveLinkRequest(ExpiresAt: DateTimeOffset.UtcNow.AddDays(-1)), CancellationToken.None));
        Assert.Equal("expiresAt", past.Field);

        await client.DeleteLinkAsync(folder, link.Id, CancellationToken.None);
        Assert.Empty(_server.LinksOf(folder));
        Assert.True((await Assert.ThrowsAsync<DriveApiException>(() => client.DeleteLinkAsync(folder, link.Id, CancellationToken.None))).IsNotFound);

        // an item in the trash cannot be shared
        _server.Trash("Projekte/Plan.pdf");
        Assert.True((await Assert.ThrowsAsync<DriveApiException>(() => client.GetSharesAsync(file, CancellationToken.None))).IsNotFound);
    }

    [Fact]
    public async Task The_client_shares_with_people_by_their_exact_address_changes_the_role_and_removes_them()
    {
        var id = _server.AddFile("Angebot.pdf", "angebot");
        using var client = Client();

        var bert = await client.ShareWithAsync(id, new DriveShareRequest("Bert@Example.com", DriveShareRole.Editor), CancellationToken.None);
        Assert.Equal("bert@example.com", bert.Email);
        Assert.Equal(DriveShareRole.Editor, bert.Role);
        var nobody = await Assert.ThrowsAsync<DriveApiException>(() => client.ShareWithAsync(id, new DriveShareRequest("niemand@example.com"), CancellationToken.None));
        Assert.True(nobody.IsNotFound);
        Assert.Equal("email", nobody.Field);
        Assert.Contains("niemand@example.com", nobody.Message);
        Assert.True((await Assert.ThrowsAsync<DriveApiException>(() => client.ShareWithAsync(id, new DriveShareRequest("bert@example.com"), CancellationToken.None))).IsNameTaken);

        var viewer = await client.ChangeShareAsync(id, bert.Id, DriveShareRole.Viewer, CancellationToken.None);
        Assert.Equal(DriveShareRole.Viewer, viewer.Role);
        Assert.Equal(DriveShareRole.Viewer, (await client.GetSharesAsync(id, CancellationToken.None)).People.Single().Role);
        await client.RemoveShareAsync(id, bert.Id, CancellationToken.None);
        Assert.Empty(_server.PeopleOf(id));
    }

    [Fact]
    public async Task The_client_lists_versions_reads_one_and_restores_it_as_a_new_version()
    {
        var id = _server.AddFile("Notizen.txt", "Fassung 1");
        _server.Update("Notizen.txt", "Fassung 2");
        _server.Update("Notizen.txt", "Fassung 3");
        using var client = Client();

        var list = await client.GetVersionsAsync(id, CancellationToken.None);
        Assert.Equal([3, 2, 1], list.Versions.Select(v => v.Number));
        Assert.True(list.Versions[0].IsCurrent);
        Assert.Equal("upload", list.Versions[0].Origin);
        Assert.NotNull(list.Versions[0].ModifiedAt);

        using var bytes = new MemoryStream();
        await client.DownloadVersionAsync(id, list.Versions[2].Id, bytes, null, CancellationToken.None);
        Assert.Equal("Fassung 1", Encoding.UTF8.GetString(bytes.ToArray()));

        var restored = await client.RestoreVersionAsync(id, list.Versions[2].Id, CancellationToken.None);
        Assert.Equal(4, restored.Version);
        Assert.Equal("Fassung 1", _server.Read("Notizen.txt"));
        var after = await client.GetVersionsAsync(id, CancellationToken.None);
        Assert.Equal("restore", after.Versions[0].Origin);
        Assert.Equal(4, after.Versions.Count); // nothing is lost
    }

    // ---- the business layer of "Dateien" ----

    [Fact]
    public async Task The_page_lists_a_folder_with_its_path_searches_and_shows_recent_starred_and_the_trash()
    {
        await SignInAsync();
        var projekte = _server.AddFolder("Projekte");
        var umbau = _server.AddFolder("Projekte/Umbau");
        _server.AddFile("Projekte/Umbau/Angebot Küche.pdf", "a");
        _server.AddFile("Projekte/Umbau/Grundriss.pdf", "g");
        _server.AddFolder("Projekte/Umbau/Bilder");
        _server.AddFile("Notizen.txt", "n");

        var top = await FilesService.ListAsync(null);
        Assert.Empty(top.Path);
        Assert.Equal(["Projekte", "Notizen.txt"], top.Items.Select(i => i.Name));
        var inner = await FilesService.ListAsync(umbau);
        Assert.Equal(["Projekte", "Umbau"], inner.Path.Select(c => c.Name));
        Assert.Equal(["Bilder", "Angebot Küche.pdf", "Grundriss.pdf"], inner.Items.Select(i => i.Name)); // folders first

        Assert.Equal(["Angebot Küche.pdf"], (await FilesService.SearchAsync("küche")).Select(i => i.Name));
        Assert.Empty(await FilesService.SearchAsync("   "));
        Assert.Contains(await FilesService.RecentAsync(), i => i.Name == "Notizen.txt");

        await FilesService.SetStarAsync(inner.Items.Where(i => i.Name == "Grundriss.pdf").ToList(), starred: true);
        Assert.Equal(["Grundriss.pdf"], (await FilesService.StarredAsync()).Select(i => i.Name));

        // trash, restore, delete for good (only from the trash)
        var plan = inner.Items.Single(i => i.Name == "Angebot Küche.pdf");
        await Assert.ThrowsAsync<BusinessException>(() => FilesService.DeleteForeverAsync([plan]));
        await FilesService.TrashItemsAsync([plan]);
        var trash = await FilesService.TrashAsync();
        Assert.Equal(["Angebot Küche.pdf"], trash.Select(i => i.Name));
        Assert.Equal("/Projekte/Umbau", trash[0].Location);
        await FilesService.RestoreAsync(trash);
        Assert.True(_server.Exists("Projekte/Umbau/Angebot Küche.pdf"));
        await FilesService.TrashItemsAsync([plan]);
        await FilesService.DeleteForeverAsync(await FilesService.TrashAsync());
        Assert.Contains(plan.Id, _server.Deleted);
        Assert.Empty(await FilesService.TrashAsync());

        // a folder that went: the message says so
        Assert.Equal("Diesen Ordner gibt es auf dem Server nicht mehr.", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.ListAsync(9999))).Message);
        Assert.Equal(projekte, top.Items[0].Id);
    }

    [Fact]
    public async Task New_folders_renames_and_moves_are_checked_here_and_name_conflicts_stand_at_the_name()
    {
        await SignInAsync();
        _server.AddFolder("Ziel");
        _server.AddFile("Bericht.pdf", "b");
        var folder = await FilesService.CreateFolderAsync(null, "  Neu  ");
        Assert.Equal("Neu", folder.Name);
        Assert.Equal("name", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.CreateFolderAsync(null, ""))).Field);
        Assert.Equal("name", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.CreateFolderAsync(null, "a:b"))).Field);
        var taken = await Assert.ThrowsAsync<BusinessException>(() => FilesService.CreateFolderAsync(null, "Ziel"));
        Assert.Equal("name", taken.Field);

        var items = (await FilesService.ListAsync(null)).Items;
        var report = items.Single(i => i.Name == "Bericht.pdf");
        var renamed = await FilesService.RenameAsync(report, "Bericht 2026.pdf");
        Assert.True(_server.Exists("Bericht 2026.pdf"));
        Assert.Same(renamed, await FilesService.RenameAsync(renamed, "Bericht 2026.pdf")); // the same name: nothing to do

        var target = items.Single(i => i.Name == "Ziel");
        Assert.Equal(1, await FilesService.MoveAsync([renamed], target.Id, [new DriveCrumb(target.Id, target.Name)]));
        Assert.True(_server.Exists("Ziel/Bericht 2026.pdf"));
        await Assert.ThrowsAsync<BusinessException>(() => FilesService.MoveAsync([target], target.Id));
        var inside = await FilesService.CreateFolderAsync(target.Id, "Innen");
        await Assert.ThrowsAsync<BusinessException>(() => FilesService.MoveAsync([target], inside.Id, [new DriveCrumb(target.Id, "Ziel"), new DriveCrumb(inside.Id, "Innen")]));
    }

    [Fact]
    public void A_link_is_checked_before_it_goes_to_the_server()
    {
        var today = new DateTime(2026, 12, 15);
        var request = FilesService.LinkRequest(new LinkOptions("geheim1", ExpiresOn: new DateTime(2026, 12, 31), Note: "  Für Bert "), isFolder: false, today);
        Assert.Equal("geheim1", request.Password);
        Assert.Equal("Für Bert", request.Note);
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 59), request.ExpiresAt!.Value.ToLocalTime().DateTime); // the end of that day, local time
        Assert.Equal(TimeSpan.Zero, request.ExpiresAt.Value.Offset);
        Assert.Null(FilesService.LinkRequest(new LinkOptions(""), false, today).Password);
        Assert.True(FilesService.LinkRequest(new LinkOptions(null, RemovePassword: true), false, today).RemovePassword);
        Assert.False(FilesService.LinkRequest(new LinkOptions("neues-passwort", RemovePassword: true), false, today).RemovePassword); // a new one wins

        Assert.Equal("password", Assert.Throws<BusinessException>(() => FilesService.LinkRequest(new LinkOptions("kurz"), false, today)).Field);
        Assert.Equal("expiresAt", Assert.Throws<BusinessException>(() => FilesService.LinkRequest(new LinkOptions(ExpiresOn: today.AddDays(-1)), false, today)).Field);
        Assert.Equal("allowUpload", Assert.Throws<BusinessException>(() => FilesService.LinkRequest(new LinkOptions(AllowUpload: true), isFolder: false, today)).Field);
        Assert.True(FilesService.LinkRequest(new LinkOptions(AllowUpload: true), isFolder: true, today).AllowUpload);
        Assert.Equal("note", Assert.Throws<BusinessException>(() => FilesService.LinkRequest(new LinkOptions(Note: new string('x', 201)), false, today)).Field);

        Assert.Equal("E-Mail-Adresse oder Benutzername", FilesService.AddressLabel(ServerKind.MatCloud));
        Assert.Equal("E-Mail-Adresse", FilesService.AddressLabel(ServerKind.MatDrive));
        Assert.Equal("Angebot (Version 3).pdf", FilesService.VersionFileName("Angebot.pdf", 3));
        Assert.Equal("Makefile (Version 2)", FilesService.VersionFileName("Makefile", 2));
        Assert.Equal(".bashrc (Version 1)", FilesService.VersionFileName(".bashrc", 1));
    }

    [Fact]
    public async Task Link_kopieren_makes_a_plain_link_once_and_then_copies_the_first_and_people_and_versions_go_through_the_service()
    {
        await SignInAsync();
        var id = _server.AddFile("Plan.pdf", "v1");
        _server.Update("Plan.pdf", "v2");
        var first = await FilesService.LinkAsync(id);
        Assert.Equal(first, await FilesService.LinkAsync(id));
        Assert.Single(_server.LinksOf(id));
        Assert.False(_server.LinksOf(id)[0].HasPassword);
        Assert.Equal(FakeDriveServer.WebUrlOf(id, folder: false), await FilesService.WebUrlAsync(id));
        _server.SendsWebUrl = false;
        Assert.Equal(FakeDriveServer.Url, await FilesService.WebUrlAsync(id)); // an older server: the top of the drive

        var item = await FilesService.GetItemAsync(id);
        var nobody = await Assert.ThrowsAsync<BusinessException>(() => FilesService.AddPersonAsync(item, "niemand@example.com", DriveShareRole.Viewer));
        Assert.Equal("email", nobody.Field);
        Assert.Equal("email", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.AddPersonAsync(item, " ", DriveShareRole.Viewer))).Field);
        Assert.Equal("email", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.AddPersonAsync(item, FakeDriveServer.Email, DriveShareRole.Viewer))).Field);
        var bert = await FilesService.AddPersonAsync(item, "bert@example.com", DriveShareRole.Viewer);
        Assert.Equal("email", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.AddPersonAsync(item, "bert@example.com", DriveShareRole.Viewer))).Field); // 409 at the field
        await FilesService.ChangeRoleAsync(item, bert, DriveShareRole.Editor);
        Assert.Equal(DriveShareRole.Editor, _server.PeopleOf(id).Single().Role);
        await FilesService.RemovePersonAsync(item, bert);
        Assert.Empty(_server.PeopleOf(id));

        // a version as a read-only copy "Plan (Version 1).pdf", saved elsewhere, restored
        var versions = await FilesService.VersionsAsync(id);
        var oldest = versions[^1];
        var copy = await FilesService.OpenVersionAsync(item, oldest);
        Assert.Equal("Plan (Version 1).pdf", Path.GetFileName(copy));
        Assert.StartsWith(FilesService.VersionsFolder(), copy);
        Assert.Equal("v1", await File.ReadAllTextAsync(copy));
        Assert.True(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(copy, await FilesService.OpenVersionAsync(item, oldest)); // the same version is not loaded twice
        var saved = Path.Combine(_data.Folder, "Plan alt.pdf");
        await FilesService.SaveVersionAsAsync(item, oldest, saved);
        Assert.Equal("v1", await File.ReadAllTextAsync(saved));
        await Assert.ThrowsAsync<BusinessException>(() => FilesService.RestoreVersionAsync(item, versions[0])); // the current one
        var restored = await FilesService.RestoreVersionAsync(item, oldest);
        Assert.Equal(3, restored.Version);
        Assert.Equal("v1", _server.Read("Plan.pdf"));

        // "Herunterladen …"
        var download = Path.Combine(_data.Folder, "Downloads", "Plan.pdf");
        await FilesService.DownloadAsync(restored, download);
        Assert.Equal("v1", await File.ReadAllTextAsync(download));
        Assert.False(File.Exists(download + IgnoreRules.PartSuffix));

        // the read-only copies go with the cache at the sign-out (Windows refuses to delete a read-only file without help)
        var versionsFolder = FilesService.VersionsFolder();
        await AccountService.SignOutAsync();
        Assert.False(Directory.Exists(versionsFolder));
    }

    [Fact]
    public async Task Uploads_take_files_and_whole_folders_and_offline_says_so()
    {
        await SignInAsync();
        SyncService.Start();
        var source = Path.Combine(_data.Folder, "Quelle");
        Directory.CreateDirectory(Path.Combine(source, "Bilder"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        File.WriteAllText(Path.Combine(source, "Bilder", "b.jpg"), "b");
        File.WriteAllText(Path.Combine(source, "Thumbs.db"), "x");
        var single = Path.Combine(_data.Folder, "c.txt");
        File.WriteAllText(single, "c");
        var target = _server.AddFolder("Ziel");
        _server.AddFolder("Ziel/Quelle"); // there already: it takes the files

        Assert.Equal(3, await FilesService.UploadAsync([source, single], target));
        Assert.Equal("a", _server.Read("Ziel/Quelle/a.txt"));
        Assert.Equal("b", _server.Read("Ziel/Quelle/Bilder/b.jpg"));
        Assert.Equal("c", _server.Read("Ziel/c.txt"));
        Assert.False(_server.Exists("Ziel/Quelle/Thumbs.db"));
        Assert.Equal(1, await FilesService.UploadAsync([single], target));
        Assert.Equal("c", _server.Read("Ziel/c (2).txt")); // a taken name gets a number

        _server.Offline = true;
        Assert.StartsWith("Keine Verbindung", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.ListAsync(null))).Message);
    }

    [Fact]
    public async Task Without_an_account_the_page_has_nothing_to_show()
    {
        Assert.False(FilesService.IsAvailable);
        Assert.Equal("Nicht angemeldet – bitte erst anmelden.", (await Assert.ThrowsAsync<BusinessException>(() => FilesService.ListAsync(null))).Message);
        Assert.Equal(LocalPresence.NotHere, SyncService.LocalStates([1L])[1].Presence);
    }

    // ---- this computer: the path of an item and where items are ----

    [Fact]
    public async Task The_engine_finds_the_item_at_a_path_and_tells_where_items_are()
    {
        var archive = _server.AddFolder("Archiv");
        _server.AddFile("Archiv/alt.txt", "alt");
        var projekte = _server.AddFolder("Projekte");
        var plan = _server.AddFile("Projekte/Plan Ä.txt", "plan");
        await using var pc = new TestComputer(_data.Folder, "PC", _server, excluded: () => new HashSet<long> { archive });
        await pc.SyncTwiceAsync();

        Assert.Equal(plan, pc.Engine.ItemAt(pc.Full("Projekte/Plan Ä.txt"))!.Id);
        Assert.Equal(plan, pc.Engine.ItemAt("\"" + pc.Full("projekte/PLAN Ä.txt") + "\"")!.Id); // case does not matter (Windows, macOS), quotes of the shell go
        var folder = pc.Engine.ItemAt(pc.Full("Projekte") + Path.DirectorySeparatorChar)!;
        Assert.Equal(projekte, folder.Id);
        Assert.True(folder.IsFolder);
        Assert.Null(pc.Engine.ItemAt(pc.Folder)); // the folder itself is no item
        Assert.Null(pc.Engine.ItemAt(Path.Combine(_data.Folder, "anderswo.txt")));
        pc.Write("Projekte/neu.txt", "noch nicht oben");
        Assert.Null(pc.Engine.ItemAt(pc.Full("Projekte/neu.txt")));

        var fresh = _server.AddFile("Projekte/frisch.txt", "f");
        var states = pc.Engine.LocalStates([plan, projekte, archive, _server.IdOf("Archiv/alt.txt"), fresh]);
        Assert.Equal(LocalPresence.Here, states[plan].Presence);
        Assert.Equal(pc.Full("Projekte/Plan Ä.txt"), states[plan].FullPath);
        Assert.Equal(LocalPresence.Here, states[projekte].Presence);
        Assert.Equal(LocalPresence.NotSelected, states[archive].Presence);
        Assert.Equal(LocalPresence.NotSelected, states[_server.IdOf("Archiv/alt.txt")].Presence);
        Assert.Equal(LocalPresence.Pending, states[fresh].Presence);
        File.Delete(pc.Full("Projekte/Plan Ä.txt"));
        Assert.Equal(LocalPresence.Pending, pc.Engine.LocalStates([plan])[plan].Presence);
    }

    // ---- the commands of the Explorer and Finder ----

    [Fact]
    public void The_command_line_and_the_addresses_name_one_command_for_one_item()
    {
        var path = @"C:\Users\anna\MatDrive\Projekte\Plan.pdf";
        Assert.Equal(new AppCommand(AppCommandKind.Share, Path: path), AppCommands.FromArguments(["--share", path]));
        Assert.Equal(new AppCommand(AppCommandKind.CopyLink, Path: path), AppCommands.FromArguments(["--copy-link", $"\"{path}\""]));
        Assert.Equal(AppCommandKind.Versions, AppCommands.FromArguments(["--tray", "--versions", path])!.Kind);
        Assert.Equal(AppCommandKind.OpenWeb, AppCommands.FromArguments(["--open-web", path])!.Kind);
        Assert.Null(AppCommands.FromArguments(["--share"]));
        Assert.Null(AppCommands.FromArguments(["--share", "--tray"]));
        Assert.Null(AppCommands.FromArguments(["--autostart"]));

        Assert.Equal(new AppCommand(AppCommandKind.Share, ItemId: 12), AppCommands.FromUrl("matdrive://share?id=12"));
        Assert.Equal(new AppCommand(AppCommandKind.Versions, ItemId: 7, RequestId: "a1b2-c3"), AppCommands.FromUrl("MATDRIVE://versions?id=7&request=a1b2-c3"));
        Assert.Equal(AppCommandKind.CopyLink, AppCommands.FromUrl("matdrive:copy-link?id=3")!.Kind);
        Assert.Equal(AppCommandKind.OpenWeb, AppCommands.FromArguments(["matdrive://open-web?id=9"])!.Kind);
        Assert.Null(AppCommands.FromUrl("matdrive://share"));
        Assert.Null(AppCommands.FromUrl("matdrive://share?id=-1"));
        Assert.Null(AppCommands.FromUrl("matdrive://delete?id=1"));
        Assert.Null(AppCommands.FromUrl("https://share?id=1"));
        Assert.Null(AppCommands.FromUrl("matdrive://share?id=1&request=../../x")!.RequestId);
        foreach (var kind in Enum.GetValues<AppCommandKind>())
        {
            Assert.Equal(new AppCommand(kind, ItemId: 42, RequestId: "r-1"), AppCommands.FromUrl(AppCommands.ToUrl(kind, 42, "r-1")));
        }
    }

    [Fact]
    public async Task A_second_start_hands_the_command_to_the_running_MatDrive()
    {
        var product = "MatDriveTest" + Guid.NewGuid().ToString("N")[..8];
        using var first = new MatDesktop.MatSingleInstance(product);
        var received = new TaskCompletionSource<string[]>();
        first.SecondStart += (_, args) => received.TrySetResult(args);
        Assert.True(first.TryClaim([]));

        using var second = new MatDesktop.MatSingleInstance(product);
        var path = Path.Combine(_data.Folder, "MatDrive", "Plan mit Leerzeichen.pdf");
        Assert.False(second.TryClaim(["--share", path], TimeSpan.FromSeconds(5)));
        var args = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new AppCommand(AppCommandKind.Share, Path: path), AppCommands.FromArguments(args));
    }

    [Fact]
    public void Finder_requests_are_read_once_and_old_or_handled_ones_are_dropped()
    {
        var folder = FinderRequests.Folder!;
        Directory.CreateDirectory(folder);
        void Request(string id, string action, string item, DateTimeOffset at) =>
            File.WriteAllText(Path.Combine(folder, id + ".json"), $$"""{ "id": "{{id}}", "action": "{{action}}", "itemId": "{{item}}", "createdAt": "{{at:O}}" }""");
        var now = DateTimeOffset.UtcNow;
        Request("r1", "share", "12", now.AddSeconds(-2));
        Request("r2", "versions", "13", now.AddSeconds(-1));
        Request("r3", "share", "14", now.AddMinutes(-30)); // nobody waits for it any more
        Request("r4", "delete", "15", now);
        File.WriteAllText(Path.Combine(folder, "kaputt.json"), "{");
        Request("r5", "copy-link", "16", now);
        FinderRequests.MarkHandled("r5"); // came as an address first: its file goes

        var taken = FinderRequests.Take();
        Assert.Equal([new AppCommand(AppCommandKind.Share, ItemId: 12, RequestId: "r1"), new AppCommand(AppCommandKind.Versions, ItemId: 13, RequestId: "r2")], taken);
        Assert.Empty(Directory.GetFiles(folder));
        Request("r1", "share", "12", now); // the same request again: handled
        Assert.Empty(FinderRequests.Take());
    }

    // ---- the Explorer's context menu ----

    [Fact]
    public void The_context_menu_is_a_cascading_MatDrive_menu_for_files_and_folders_below_the_folder_only()
    {
        var registry = new FakeRegistry();
        var root = @"C:\Users\Anna Berger\MatDrive";
        var exe = @"C:\Users\Anna Berger\AppData\Local\Programs\MatDrive\MatDrive.exe";
        ShellMenu.Register(registry, root + @"\", exe);
        Assert.True(ShellMenu.IsRegistered(registry, root, exe));

        Assert.Equal("MatDrive", registry.GetValue(@"*\shell\MatDrive", "MUIVerb"));
        Assert.Equal("", registry.GetValue(@"*\shell\MatDrive", "SubCommands"));
        Assert.Equal("System.ItemPathDisplay:~<\"C:\\Users\\Anna Berger\\MatDrive\\\"", registry.GetValue(@"*\shell\MatDrive", "AppliesTo"));
        Assert.Equal(registry.GetValue(@"*\shell\MatDrive", "AppliesTo"), registry.GetValue(@"Directory\shell\MatDrive", "AppliesTo"));
        Assert.Equal($"\"{exe}\",0", registry.GetValue(@"*\shell\MatDrive", "Icon"));
        Assert.Equal("Freigeben …", registry.GetValue(@"*\shell\MatDrive\shell\01-share", "MUIVerb"));
        Assert.Equal($"\"{exe}\" --share \"%1\"", registry.GetValue(@"*\shell\MatDrive\shell\01-share\command", null));
        Assert.Equal($"\"{exe}\" --copy-link \"%1\"", registry.GetValue(@"*\shell\MatDrive\shell\02-copy-link\command", null));
        Assert.Equal($"\"{exe}\" --versions \"%1\"", registry.GetValue(@"*\shell\MatDrive\shell\03-versions\command", null));
        Assert.Equal($"\"{exe}\" --open-web \"%1\"", registry.GetValue(@"*\shell\MatDrive\shell\04-open-web\command", null));
        Assert.Equal("Im Browser öffnen", registry.GetValue(@"Directory\shell\MatDrive\shell\03-open-web", "MUIVerb"));
        Assert.DoesNotContain(registry.Keys.Keys, key => key.StartsWith(@"Directory\shell\MatDrive", StringComparison.OrdinalIgnoreCase) && key.Contains("versions", StringComparison.Ordinal));
        Assert.All(registry.Keys.Keys, key => Assert.True(key.StartsWith(@"*\shell\MatDrive", StringComparison.Ordinal) || key.StartsWith(@"Directory\shell\MatDrive", StringComparison.Ordinal), key));

        // the command a verb starts is what the running app reads
        var line = registry.GetValue(@"*\shell\MatDrive\shell\01-share\command", null)!.Replace("%1", @"C:\Users\Anna Berger\MatDrive\Plan.pdf", StringComparison.Ordinal);
        var args = System.Text.RegularExpressions.Regex.Matches(line, "\"([^\"]*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Skip(1).ToList();
        Assert.Equal(new AppCommand(AppCommandKind.Share, Path: @"C:\Users\Anna Berger\MatDrive\Plan.pdf"), AppCommands.FromArguments(args));

        // another folder: registered again for it; then gone
        Assert.False(ShellMenu.IsRegistered(registry, @"D:\MatDrive", exe));
        ShellMenu.Register(registry, @"D:\MatDrive", exe);
        Assert.Contains("D:\\MatDrive\\\"", registry.GetValue(@"*\shell\MatDrive", "AppliesTo"));
        ShellMenu.Unregister(registry);
        Assert.Empty(registry.Keys);
    }

    [Fact]
    public async Task MatDrive_registers_the_menu_with_the_Explorer_mode_and_takes_it_away_in_other_modes_and_at_the_sign_out()
    {
        Assert.True(ShellIntegration.ShouldRegister(isWindows: true, IntegrationMode.Integrated, engineRuns: true));
        Assert.False(ShellIntegration.ShouldRegister(isWindows: false, IntegrationMode.Integrated, engineRuns: true));
        Assert.False(ShellIntegration.ShouldRegister(isWindows: true, IntegrationMode.PlainFolder, engineRuns: true));
        Assert.False(ShellIntegration.ShouldRegister(isWindows: true, IntegrationMode.Integrated, engineRuns: false));
        if (!OperatingSystem.IsWindows())
        {
            return; // the menu is Windows' only
        }

        _server.AddFile("a.txt", "a");
        await SignInAsync(IntegrationMode.Integrated);
        SyncService.Start();
        var folder = SyncService.Engine!.Root;
        Assert.True(ShellMenu.IsRegistered(_data.Registry, folder, ShellIntegration.Executable));

        await IntegrationService.ChangeAsync(IntegrationMode.PlainFolder);
        Assert.Empty(_data.Registry.Keys);
        await IntegrationService.ChangeAsync(IntegrationMode.Integrated);
        Assert.True(ShellMenu.IsRegistered(_data.Registry, folder, ShellIntegration.Executable));
        await IntegrationService.ChangeAsync(IntegrationMode.AppOnly);
        Assert.Empty(_data.Registry.Keys);
        await IntegrationService.ChangeAsync(IntegrationMode.Integrated);
        Assert.NotEmpty(_data.Registry.Keys);

        await AccountService.SignOutAsync();
        Assert.Empty(_data.Registry.Keys);
    }

    // ---- Windows 11's new context menu (the sparse package) ----

    private sealed class FakePackageSystem : IShellPackageSystem
    {
        public bool Trusted { get; set; }

        public string? Version { get; set; }

        public List<(string Package, string Folder)> Registered { get; } = [];

        public int Removed { get; private set; }

        public bool IsTrusted(byte[] certificate) => Trusted;

        public string? RegisteredVersion(string publisher) => publisher == "CN=Matthias Schmoldt" ? Version : null;

        public Task RegisterAsync(string packageFile, string externalFolder)
        {
            Registered.Add((packageFile, externalFolder));
            Version = "0.1.42.0";
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string publisher)
        {
            Removed++;
            Version = null;
            return Task.CompletedTask;
        }

        public void Trust(byte[] certificate) => Trusted = true;
    }

    private FakePackageSystem UsePackage(bool trusted, string? registered = null)
    {
        var system = new FakePackageSystem { Trusted = trusted, Version = registered };
        ShellPackage.SystemForTests = system;
        ShellPackage.PayloadForTests = new ShellPayload([1, 2, 3], [4, 5], [6], "0.1.42.0", "CN=Matthias Schmoldt");
        ShellPackage.ProgramFolderForTests = Path.Combine(_data.Folder, "program");
        Directory.CreateDirectory(ShellPackage.ProgramFolderForTests);
        return system;
    }

    [Fact]
    public void Without_the_package_the_new_menu_is_not_there_and_the_classic_verbs_carry_the_folder_and_the_program_for_its_DLL()
    {
        // tests have no payload and never the real package manager
        Assert.Equal(ShellPackageState.NotAvailable, ShellPackage.State());

        var root = @"C:\Users\Anna\MatDrive\";
        ShellIntegration.Apply(root);
        Assert.True(ShellMenu.IsRegistered(_data.Registry, root, ShellIntegration.Executable));
        Assert.Equal(@"C:\Users\Anna\MatDrive", _data.Registry.GetValue(ShellIntegration.ValuesKey, "Root"));
        Assert.Equal(@"C:\Programme\MatDrive\MatDrive.exe", _data.Registry.GetValue(ShellIntegration.ValuesKey, "Executable"));
        Assert.Null(ShellIntegration.PendingRegistration);

        ShellIntegration.Apply(null);
        Assert.Empty(_data.Registry.Keys);
    }

    [Fact]
    public async Task A_trusted_certificate_registers_the_package_in_the_background_and_the_classic_verbs_go()
    {
        var system = UsePackage(trusted: true);
        Assert.Equal(ShellPackageState.Ready, ShellPackage.State());

        var root = @"C:\Users\Anna\MatDrive";
        ShellIntegration.Apply(root);
        await ShellIntegration.PendingRegistration!;

        var (package, folder) = Assert.Single(system.Registered);
        Assert.Equal(ShellPackage.ProgramFolderForTests, folder);
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(package));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(folder, ShellPackage.LibraryName)));
        Assert.Equal(ShellPackageState.Registered, ShellPackage.State());
        Assert.False(ShellMenu.IsRegistered(_data.Registry, root, ShellIntegration.Executable)); // not twice under "Weitere Optionen anzeigen"
        Assert.Equal(root, _data.Registry.GetValue(ShellIntegration.ValuesKey, "Root"));

        // registered and current: nothing more to do; an older version is replaced
        ShellIntegration.Apply(root);
        Assert.Single(system.Registered);
        system.Version = "0.1.41.0";
        Assert.Equal(ShellPackageState.Ready, ShellPackage.State());
        Assert.True(await ShellPackage.EnsureRegisteredAsync());
        Assert.Equal(2, system.Registered.Count);

        // the sign-out: the values go (the DLL shows nothing without them), the package stays; the uninstall removes it
        ShellIntegration.Unregister();
        Assert.Empty(_data.Registry.Keys);
        Assert.Equal(0, system.Removed);
        ShellIntegration.RemoveAll();
        Assert.Equal(1, system.Removed);
    }

    [Fact]
    public async Task An_untrusted_certificate_keeps_the_classic_verbs_until_Einrichten_trusts_it_once()
    {
        var system = UsePackage(trusted: false);
        var root = @"C:\Users\Anna\MatDrive";
        ShellIntegration.Apply(root);
        Assert.Equal(ShellPackageState.NeedsTrust, ShellPackage.State());
        Assert.Null(ShellIntegration.PendingRegistration);
        Assert.Empty(system.Registered);
        Assert.True(ShellMenu.IsRegistered(_data.Registry, root, ShellIntegration.Executable));
        Assert.False(await ShellPackage.EnsureRegisteredAsync()); // never without the trust

        Assert.True(await ShellIntegration.EnableNewMenuAsync());
        Assert.True(system.Trusted);
        Assert.Single(system.Registered);
        Assert.False(ShellMenu.IsRegistered(_data.Registry, root, ShellIntegration.Executable));

        // the elevated start trusts exactly the certificate the program carries
        system.Trusted = false;
        Assert.Equal(0, ShellPackage.TrustElevated());
        Assert.True(system.Trusted);
    }
}
