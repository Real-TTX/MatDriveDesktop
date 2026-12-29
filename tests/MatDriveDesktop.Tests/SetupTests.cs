using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The business layer of the setup and of selective sync: the tri-state ticks of the folder tree and the minimal set of excluded folders they map to (only A, A and
/// B, nested partial, everything, nothing, the same state when the tree opens again), the folders of the server loaded lazily, the sizes of the drive and what a
/// selection downloads against the free space, the rules of the folder, and the setup flag (no engine before the setup is done; settings of 0.1.4 count as done).
/// </summary>
public sealed class SetupTests : IDisposable
{
    // Fotos(1){Urlaub(11), Archiv(12)}, Projekte(2){A(21){A1(211)}, B(22), C(23)}, Rechnungen(3)
    private static readonly RemoteFolder[] Tree =
    [
        new(1, null, "Fotos", "Fotos"),
        new(11, 1, "Urlaub", "Fotos/Urlaub"),
        new(12, 1, "Archiv", "Fotos/Archiv"),
        new(2, null, "Projekte", "Projekte"),
        new(21, 2, "A", "Projekte/A"),
        new(211, 21, "A1", "Projekte/A/A1"),
        new(22, 2, "B", "Projekte/B"),
        new(23, 2, "C", "Projekte/C"),
        new(3, null, "Rechnungen", "Rechnungen"),
    ];

    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    // ---- the tri-state ticks → the excluded folders ----

    [Fact]
    public async Task Everything_ticked_excludes_nothing_and_Keine_excludes_the_folders_at_the_top()
    {
        var selection = await OpenAsync([]);
        Assert.True(selection.IsEverything);
        Assert.All(Tree, folder => Assert.Equal(CheckState.Checked, selection.StateOf(folder.Id)));

        selection.SelectNone();
        Assert.Equal([1L, 2L, 3L], selection.Excluded);
        Assert.All(Tree, folder => Assert.Equal(CheckState.Unchecked, selection.StateOf(folder.Id)));
        Assert.Empty(selection.SelectedRoots());

        selection.SelectAll();
        Assert.Empty(selection.Excluded);
    }

    [Fact]
    public async Task Only_Projekte_A_excludes_its_siblings_and_the_other_folders_and_makes_Projekte_partial()
    {
        var selection = await OpenAsync([]);
        selection.SelectNone();
        selection.Set(21, include: true);

        Assert.Equal([1L, 3L, 22L, 23L], selection.Excluded);
        Assert.Equal(CheckState.Partial, selection.StateOf(2));
        Assert.Equal(CheckState.Checked, selection.StateOf(21));
        Assert.Equal(CheckState.Checked, selection.StateOf(211));
        Assert.Equal(CheckState.Unchecked, selection.StateOf(22));
        Assert.Equal(CheckState.Unchecked, selection.StateOf(1));
        Assert.Equal([21L], selection.SelectedRoots());
        Assert.Equal("Projekte/A", selection.PathOf(21));

        // A and B
        selection.Toggle(22);
        Assert.Equal([1L, 3L, 23L], selection.Excluded);
        Assert.Equal([21L, 22L], selection.SelectedRoots());
    }

    [Fact]
    public async Task A_folder_deep_inside_unticked_makes_every_folder_above_it_partial_and_unticking_a_parent_swallows_it()
    {
        var selection = await OpenAsync([]);
        selection.Toggle(211);
        Assert.Equal([211L], selection.Excluded);
        Assert.Equal(CheckState.Partial, selection.StateOf(2));
        Assert.Equal(CheckState.Partial, selection.StateOf(21));
        Assert.Equal(CheckState.Unchecked, selection.StateOf(211));
        Assert.Equal(CheckState.Checked, selection.StateOf(22));

        // Projekte off: one exclusion (A1 is inside it now)
        selection.Set(2, include: false);
        Assert.Equal([2L], selection.Excluded);

        // A1 ticked inside the unticked Projekte: Projekte and A partial… A has no other folder, so A is ticked fully; B and C stay away
        selection.Toggle(211);
        Assert.Equal([22L, 23L], selection.Excluded);
        Assert.Equal(CheckState.Partial, selection.StateOf(2));
        Assert.Equal(CheckState.Checked, selection.StateOf(21));

        // a click on a partial folder ticks all of it
        selection.Toggle(2);
        Assert.Empty(selection.Excluded);
    }

    [Fact]
    public async Task The_saved_exclusions_show_the_same_ticks_when_the_tree_opens_again_without_loading_the_folders_inside()
    {
        var first = await OpenAsync([]);
        first.SelectNone();
        first.Set(21, include: true);
        first.Set(12, include: true);
        var states = Tree.ToDictionary(f => f.Id, f => first.StateOf(f.Id));
        var saved = first.Excluded;
        Assert.Equal([3L, 11L, 22L, 23L], saved);

        // the tree opens again: the top and the ancestry of every excluded folder (asked from the server), nothing inside loaded
        var again = await OpenAsync(saved, loadAll: false);
        Assert.Equal(CheckState.Partial, again.StateOf(1));
        Assert.Equal(CheckState.Partial, again.StateOf(2));
        Assert.Equal(CheckState.Unchecked, again.StateOf(3));
        Assert.Equal(saved, again.Excluded);

        var loaded = await OpenAsync(saved);
        Assert.All(Tree, folder => Assert.Equal(states[folder.Id], loaded.StateOf(folder.Id)));
    }

    [Fact]
    public async Task Exclusions_inside_an_excluded_folder_are_not_saved_and_one_that_is_gone_is_forgotten()
    {
        var selection = await OpenAsync([2, 211, 999]);
        Assert.Equal([2L], selection.Excluded); // 999 is gone on the server, 211 lies inside Projekte
    }

    [Fact]
    public void Ticking_inside_an_unticked_folder_whose_folders_are_not_loaded_is_refused()
    {
        var selection = new FolderSelection([2]);
        selection.AddChildren(null, Nodes(null));
        selection.AddAncestry(21, [new FolderNode(2, null, "Projekte")]);
        Assert.Throws<InvalidOperationException>(() => selection.Set(21, include: true));
    }

    // ---- "Neue Ordner automatisch synchronisieren" off: the included folders ----

    [Fact]
    public async Task Without_new_folders_only_Projekte_A_is_one_inclusion_and_the_same_ticks_map_to_exclusions_and_back()
    {
        var selection = await OpenAsync(SyncSelection.Including([]));
        Assert.Equal(FolderSelectionMode.Include, selection.Mode);
        Assert.All(Tree, folder => Assert.Equal(CheckState.Unchecked, selection.StateOf(folder.Id)));

        selection.Set(21, include: true);
        Assert.Equal([21L], selection.Included);
        Assert.Empty(selection.Excluded);
        Assert.Equal(CheckState.Partial, selection.StateOf(2));
        Assert.Equal(CheckState.Checked, selection.StateOf(211));
        Assert.Equal(CheckState.Unchecked, selection.StateOf(22));
        Assert.Equal([21L], selection.SelectedRoots());

        // A and B; then the switch on: the same ticks as exclusions (the other top folders and C), and off again
        selection.Toggle(22);
        Assert.Equal([21L, 22L], selection.Included);
        selection.SetMode(FolderSelectionMode.Exclude);
        Assert.Equal([1L, 3L, 23L], selection.Excluded);
        Assert.Equal(SyncSelection.Excluding([1, 3, 23]), selection.Value);
        Assert.Equal(CheckState.Partial, selection.StateOf(2));
        selection.SetMode(FolderSelectionMode.Include);
        Assert.Equal([21L, 22L], selection.Included);

        // a click on the partial Projekte ticks it fully: one inclusion swallows the two
        selection.Toggle(2);
        Assert.Equal([2L], selection.Included);

        // unticking A inside the ticked Projekte: Projekte partial, its other folders included instead
        selection.Set(21, include: false);
        Assert.Equal([22L, 23L], selection.Included);
        Assert.Equal(CheckState.Partial, selection.StateOf(2));

        // "Alle auswählen" = every folder at the top (new ones next to them still not), "Keine" = none
        selection.SelectAll();
        Assert.Equal([1L, 2L, 3L], selection.Included);
        Assert.All(Tree, folder => Assert.Equal(CheckState.Checked, selection.StateOf(folder.Id)));
        Assert.False(selection.IsEverything);
        selection.SelectNone();
        Assert.Empty(selection.Included);
        Assert.Equal(SyncSelection.Including([]), selection.Value);
    }

    [Fact]
    public async Task The_switch_needs_the_folders_inside_every_partial_folder_and_the_saved_inclusions_show_the_same_ticks_again()
    {
        var excluding = await OpenAsync(SyncSelection.Excluding([22]), loadAll: false);
        Assert.Equal([2L], excluding.FoldersToLoadForModeChange());
        Assert.Throws<InvalidOperationException>(() => excluding.SetMode(FolderSelectionMode.Include));
        excluding.AddChildren(2, Nodes(2));
        excluding.SetMode(FolderSelectionMode.Include);
        Assert.Equal([1L, 3L, 21L, 23L], excluding.Included);

        // the tree opens again with the inclusions: the folders above them partial at once, nothing inside loaded
        var again = await OpenAsync(SyncSelection.Including([211, 12]), loadAll: false);
        Assert.Equal(CheckState.Partial, again.StateOf(1));
        Assert.Equal(CheckState.Partial, again.StateOf(2));
        Assert.Equal(CheckState.Partial, again.StateOf(21));
        Assert.Equal(CheckState.Unchecked, again.StateOf(3));
        Assert.Equal(CheckState.Checked, again.StateOf(12));
        Assert.Equal([12L, 211L], again.Included);

        // an inclusion inside another one is not saved; one that is gone is forgotten
        var nested = await OpenAsync(SyncSelection.Including([2, 211, 999]));
        Assert.Equal([2L], nested.Included);
    }

    [Fact]
    public void The_sizes_of_a_selection_without_new_folders_count_the_ticked_folders_the_loose_files_and_the_files_of_partial_folders()
    {
        var now = DateTimeOffset.UtcNow;
        var nodes = Tree.Select(f => new RemoteNode(f.Id, f.ParentId, EntryKind.Folder, f.Name, 0, null, null, now, null)).ToList();
        var id = 1000L;
        void File(long? parent, long bytes) => nodes.Add(new RemoteNode(id++, parent, EntryKind.File, $"f{id}", bytes, "\"1\"", null, now, null));
        File(null, 1);     // loose at the top: always
        File(2, 10);       // loose in the partial Projekte
        File(21, 100);     // Projekte/A: included
        File(211, 1000);   // Projekte/A/A1: inside it
        File(22, 10_000);  // Projekte/B: no
        File(1, 100_000);  // Fotos: no
        var sizes = FolderSizes.From(nodes);
        Assert.Equal(1111L, sizes.SelectedBytes(SyncSelection.Including([21])));
        Assert.Equal(1L, sizes.SelectedBytes(SyncSelection.Including([])));
        Assert.Equal(sizes.SelectedBytes(SyncSelection.Excluding([1, 3, 22, 23])), sizes.SelectedBytes(SyncSelection.Including([21])));
    }

    [Fact]
    public async Task Settings_of_release_0_1_6_keep_their_exclusions_with_the_switch_on_and_appear_in_Explorer()
    {
        // what 0.1.6 wrote: exclusions, no selection mode, no inclusions, no integration, no cache limit
        Directory.CreateDirectory(AppPaths.DataDirectory);
        File.WriteAllText(AppPaths.SettingsFile, """
            {
              "Theme": "System",
              "FilesOnDemand": true,
              "WindowShownOnce": true,
              "Account": {
                "Kind": "MatDrive",
                "ServerUrl": "https://drive.test",
                "UserName": "admin@example.com",
                "DeviceName": "ANNA-PC",
                "Folder": "C:\\Users\\Anna\\MatDrive",
                "ExcludedFolderIds": [ 7, 12 ],
                "SetupCompleted": true,
                "SyncRootPath": ""
              }
            }
            """);
        SettingsStore.Reset();
        var settings = SettingsService.Get();
        Assert.Equal(IntegrationMode.Integrated, settings.Integration);
        Assert.Equal(5120, settings.AppCacheLimitMegabytes);
        Assert.Equal(FolderSelectionMode.Exclude, settings.Account.SelectionMode);
        Assert.Empty(settings.Account.IncludedFolderIds);
        Assert.Equal(SyncSelection.Excluding([7, 12]), settings.Account.Selection);
        Assert.True(settings.Account.Selection.SyncsNewFolders);

        // the tree shows the switch on and the same ticks; saving the other model keeps only its own ids
        var selection = await OpenAsync(settings.Account.Selection);
        Assert.Equal(FolderSelectionMode.Exclude, selection.Mode);
        Assert.Equal(CheckState.Partial, selection.StateOf(1));
        SettingsService.SetSelection(SyncSelection.Including([21]));
        var account = SettingsService.Get().Account;
        Assert.Equal(FolderSelectionMode.Include, account.SelectionMode);
        Assert.Equal([21L], account.IncludedFolderIds);
        Assert.Empty(account.ExcludedFolderIds);
        Assert.DoesNotContain("\"Selection\"", File.ReadAllText(AppPaths.SettingsFile)); // the computed selection is not written
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_setup_saves_a_selection_without_new_folders_and_a_new_folder_next_to_it_stays_on_the_server()
    {
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        server.AddFolder("Projekte/A");
        server.AddFolder("Projekte/B");
        server.AddFile("Projekte/A/a.txt", "a");
        server.AddFile("Projekte/lose.txt", "lose");
        AccountService.HandlerForTests = () => server;
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        SetupService.Complete(new SetupPlan(folder, SyncSelection.Including([server.IdOf("Projekte/A")]), FilesOnDemand: false));
        Assert.Equal(FolderSelectionMode.Include, AccountService.Current.SelectionMode);
        await SyncService.RestartAsync();
        await Until(() => File.Exists(Path.Combine(folder, "Projekte", "A", "a.txt")) && File.Exists(Path.Combine(folder, "Projekte", "lose.txt")));
        Assert.False(Directory.Exists(Path.Combine(folder, "Projekte", "B")));

        // a folder made here inside the partial Projekte: uploaded, included (saved), kept
        Directory.CreateDirectory(Path.Combine(folder, "Projekte", "Hier"));
        File.WriteAllText(Path.Combine(folder, "Projekte", "Hier", "h.txt"), "hier");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "Projekte", "Hier", "h.txt"), DateTime.UtcNow.AddSeconds(-10));
        SyncService.Kick();
        await Until(() => server.Exists("Projekte/Hier/h.txt") && AccountService.Current.IncludedFolderIds.Contains(server.IdOf("Projekte/Hier")));
        server.AddFolder("Projekte/Neu");
        server.AddFile("Projekte/Neu/n.txt", "neu");
        server.AddFile("Projekte/A/später.txt", "später");
        await Until(() => File.Exists(Path.Combine(folder, "Projekte", "A", "später.txt")));
        await Task.Delay(500);
        Assert.False(Directory.Exists(Path.Combine(folder, "Projekte", "Neu")));
        Assert.True(File.Exists(Path.Combine(folder, "Projekte", "Hier", "h.txt")));
    }

    // ---- the folders of the server ----

    [Fact]
    public async Task The_server_lists_only_folders_page_by_page_and_names_the_folders_above_one()
    {
        var server = new FakeDriveServer();
        for (var i = 0; i < 502; i++)
        {
            server.AddFolder($"Ordner {i:000}");
        }

        server.AddFile("lose.txt", "x");
        var a = server.AddFolder("Ordner 000/A");
        var deep = server.AddFolder("Ordner 000/A/Tief");
        using var source = new ServerFolderSource(Client(server));

        var top = await source.ChildrenAsync(null, CancellationToken.None);
        Assert.Equal(502, top.Count);
        Assert.Equal(2, server.Listings); // two pages of 500; the first file ends it

        var ancestors = (await source.AncestorsAsync(deep, CancellationToken.None))!;
        Assert.Equal(["Ordner 000", "A"], ancestors.Select(n => n.Name));
        Assert.Equal(a, ancestors[1].Id);

        server.SendsAncestors = false; // an older server: walked up parent by parent
        var walked = await source.AncestorsAsync(deep, CancellationToken.None);
        Assert.Equal(ancestors.Select(n => n.Id), walked!.Select(n => n.Id));

        server.Trash("Ordner 000/A");
        Assert.Null(await source.AncestorsAsync(a, CancellationToken.None));
    }

    // ---- sizes and space ----

    [Fact]
    public void The_sizes_of_the_folders_add_up_and_a_selection_downloads_what_is_not_excluded()
    {
        var now = DateTimeOffset.UtcNow;
        var nodes = Tree.Select(f => new RemoteNode(f.Id, f.ParentId, EntryKind.Folder, f.Name, 0, null, null, now, null)).ToList();
        nodes.Add(new RemoteNode(500, null, EntryKind.File, "lose.txt", 10, "\"1\"", null, now, null));
        nodes.Add(new RemoteNode(501, 11, EntryKind.File, "a.jpg", 100, "\"1\"", null, now, null));
        nodes.Add(new RemoteNode(502, 12, EntryKind.File, "b.jpg", 1000, "\"1\"", null, now, null));
        nodes.Add(new RemoteNode(503, 211, EntryKind.File, "c.pdf", 5, "\"1\"", null, now, null));
        nodes.Add(new RemoteNode(504, 77, EntryKind.File, "verwaist.txt", 99999, "\"1\"", null, now, null)); // its folder is unknown

        var sizes = FolderSizes.From(nodes);
        Assert.Equal(1115, sizes.TotalBytes);
        Assert.Equal(1100, sizes.BytesOf(1));
        Assert.Equal(5, sizes.BytesOf(2));
        Assert.Equal(0, sizes.BytesOf(3));
        Assert.Null(sizes.BytesOf(77));
        Assert.Equal(1115, sizes.SelectedBytes([]));
        Assert.Equal(115, sizes.SelectedBytes([12]));
        Assert.Equal(10, sizes.SelectedBytes([1, 2]));
    }

    [Fact]
    public async Task The_sizes_come_from_one_listing_of_the_feed_or_folder_by_folder_without_it()
    {
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        server.AddFile("Projekte/a.txt", new byte[300]);
        server.AddFile("b.txt", new byte[20]);
        server.AddFile("weg.txt", new byte[5000]);
        server.Trash("weg.txt");
        using var client = Client(server);

        var withFeed = await FolderSizes.ScanAsync(client, CancellationToken.None);
        Assert.Equal(320, withFeed.TotalBytes);
        Assert.Equal(300, withFeed.BytesOf(server.IdOf("Projekte")));

        server.HasFeed = false;
        var listed = await FolderSizes.ScanAsync(client, CancellationToken.None);
        Assert.Equal(320, listed.TotalBytes);
    }

    [Fact]
    public void The_estimate_warns_when_the_download_does_not_fit_and_placeholders_need_no_room()
    {
        var plan = new SetupPlan("C:/MatDrive", SyncSelection.Everything, FilesOnDemand: false);
        var sizes = SampleData.Sizes();
        var fits = SetupService.Estimate(plan, sizes, DownloadMode.Everything, 200L << 30);
        Assert.Equal(sizes.TotalBytes, fits.DownloadBytes);
        Assert.True(fits.Fits);

        var tight = SetupService.Estimate(plan, sizes, DownloadMode.Everything, sizes.TotalBytes);
        Assert.False(tight.Fits); // no room left beside it

        var smaller = SetupService.Estimate(plan with { Selection = SyncSelection.Excluding([7]) }, sizes, DownloadMode.Everything, 2L << 30);
        Assert.True(smaller.Fits);
        Assert.Equal(sizes.TotalBytes - sizes.BytesOf(7), smaller.SelectedBytes);

        var placeholders = SetupService.Estimate(plan, sizes, DownloadMode.Placeholders, 1000);
        Assert.Equal(0, placeholders.DownloadBytes);
        Assert.True(placeholders.Fits);

        var unknown = SetupService.Estimate(plan, null, DownloadMode.Everything, 1000);
        Assert.Null(unknown.DownloadBytes);
        Assert.True(unknown.Fits); // nothing to warn about yet
    }

    // ---- the folder ----

    [Fact]
    public void The_folder_must_be_full_not_a_drive_not_the_data_folder_not_a_system_folder_and_not_another_cloud()
    {
        Assert.Equal(nameof(AccountSettings.Folder), Assert.Throws<BusinessException>(() => FolderRules.Check("relativ")).Field);
        Assert.Throws<BusinessException>(() => FolderRules.Check(Path.GetPathRoot(_data.Folder)!));
        Assert.Throws<BusinessException>(() => FolderRules.Check(Path.Combine(AppPaths.DataDirectory, "drin")));
        Assert.Throws<BusinessException>(() => FolderRules.Check(Path.GetDirectoryName(AppPaths.DataDirectory)!)); // around the data folder

        // the system's folders (the test's own): inside and around, the home only itself
        Assert.Contains("Ordner des Systems", Assert.Throws<BusinessException>(() => FolderRules.Check(Path.Combine(_data.Folder, "Windows", "System32"))).Message);
        Assert.Throws<BusinessException>(() => FolderRules.Check(_data.Folder)); // contains "Windows"
        Assert.Throws<BusinessException>(() => FolderRules.Check(Path.Combine(_data.Folder, "Users", "anna")));
        Assert.Equal(0, FolderRules.Check(Path.Combine(_data.Folder, "Users", "anna", "MatDrive")).EntryCount);

        // another cloud's folder: inside or around it
        var oneDrive = Path.Combine(_data.Folder, "Users", "anna", "OneDrive");
        FolderRules.OtherCloudFoldersForTests = () => [oneDrive];
        Assert.Contains("anderen Cloud-Ordner", Assert.Throws<BusinessException>(() => FolderRules.Check(Path.Combine(oneDrive, "MatDrive"))).Message);
        Assert.Throws<BusinessException>(() => FolderRules.Check(Path.Combine(_data.Folder, "Users")));
        Assert.Null(FolderRules.Check(Path.Combine(_data.Folder, "Users", "anna", "OneDrive2")).MergeNote);
    }

    [Fact]
    public void The_real_system_folders_include_the_home_and_the_systems_own()
    {
        FolderRules.SystemFoldersForTests = null;
        var folders = FolderRules.SystemFolders().ToList();
        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Assert.Contains(folders, f => f.Folder == home && f.Exactly);
        Assert.Contains(folders, f => f.Folder == (OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : OperatingSystem.IsMacOS() ? "/System" : "/usr") && !f.Exactly);
        Assert.Throws<BusinessException>(() => FolderRules.Check(home));
        Assert.Throws<BusinessException>(() => FolderRules.Check(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MatDrive-Test")));
    }

    [Fact]
    public void A_folder_that_is_not_empty_is_merged_and_a_drive_without_files_on_demand_says_so()
    {
        var full = Path.Combine(_data.Folder, "Dokumente");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "a.txt"), "a");
        File.WriteAllText(Path.Combine(full, "b.txt"), "b");
        var check = FolderRules.Check(full + Path.DirectorySeparatorChar);
        Assert.Equal(full, check.FullPath);
        Assert.Equal(2, check.EntryCount);
        Assert.Contains("zusammengeführt", check.MergeNote);

        FolderRules.PlatformForTests = _ => new OnDemandPlatform(true, new Version(10, 0, 26100), "exFAT", IsNetworkDrive: false);
        Assert.Contains("nur NTFS", FolderRules.Check(full).OnDemandNote);
        FolderRules.PlatformForTests = _ => new OnDemandPlatform(true, new Version(10, 0, 26100), "NTFS", IsNetworkDrive: true);
        Assert.Contains("Netzlaufwerk", FolderRules.Check(full).OnDemandNote);
        FolderRules.PlatformForTests = _ => new OnDemandPlatform(true, new Version(10, 0, 26100), "NTFS", IsNetworkDrive: false);
        Assert.Null(FolderRules.Check(full).OnDemandNote);

        FolderRules.FreeBytesForTests = _ => 4711;
        Assert.Equal(4711, FolderRules.FreeBytes(full));
    }

    // ---- the setup flag ----

    [Fact]
    public async Task After_the_sign_in_nothing_syncs_until_the_setup_is_done()
    {
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        server.AddFolder("Projekte/A");
        server.AddFolder("Projekte/B");
        server.AddFile("Projekte/A/a.txt", "a");
        server.AddFile("Projekte/B/b.txt", "b");
        server.AddFile("Willkommen.txt", "hallo");
        AccountService.HandlerForTests = () => server;
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");

        Assert.False(AccountService.Current.SetupCompleted);
        Assert.True(SetupService.IsRequiredNow);
        SyncService.Start();
        Assert.Null(SyncService.Engine);
        Assert.Equal(SyncState.SetupRequired, SyncService.Status.State);
        Assert.Equal(SetupService.NotCompletedMessage, SyncService.Status.Message);
        await Task.Delay(300);
        Assert.False(Directory.Exists(folder));

        // only Projekte/A
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Schon hier.txt"), "lokal"); // not empty: merged
        SetupService.Complete(new SetupPlan(folder, SyncSelection.Excluding([server.IdOf("Projekte/B")]), FilesOnDemand: false));
        var account = AccountService.Current;
        Assert.True(account.SetupCompleted);
        Assert.Equal([server.IdOf("Projekte/B")], account.ExcludedFolderIds);
        Assert.False(SettingsService.Get().FilesOnDemand);
        Assert.False(SetupService.IsRequiredNow);

        await SyncService.RestartAsync();
        Assert.NotNull(SyncService.Engine);
        await Until(() => File.Exists(Path.Combine(folder, "Projekte", "A", "a.txt")) && server.Exists("Schon hier.txt"));
        Assert.False(File.Exists(Path.Combine(folder, "Projekte", "B", "b.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "Willkommen.txt")));
    }

    [Fact]
    public async Task Settings_of_release_0_1_4_count_as_set_up_and_the_same_account_signed_in_again_keeps_its_state()
    {
        var server = new FakeDriveServer();
        server.AddFile("Alt.txt", "schon immer");
        AccountService.HandlerForTests = () => server;
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");

        // what 0.1.4 wrote: the same account, no flag
        var json = File.ReadAllText(AppPaths.SettingsFile);
        Assert.Contains("\"SetupCompleted\": false", json);
        File.WriteAllText(AppPaths.SettingsFile, json.Replace("\"SetupCompleted\": false,", "").Replace(",\n    \"SetupCompleted\": false", ""));
        SettingsStore.Reset();
        Assert.Null(AccountService.Current.SetupCompleted);
        Assert.False(SetupService.IsRequiredNow);
        SyncService.Start();
        Assert.NotNull(SyncService.Engine);
        await Until(() => File.Exists(Path.Combine(folder, "Alt.txt")));
        await SyncService.StopAsync();

        // the same account again (e.g. a second sign-in): no setup; another account: the setup
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        Assert.False(SetupService.IsRequiredNow);
        await AccountService.SignOutAsync();
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        Assert.True(SetupService.IsRequiredNow);
    }

    [Fact]
    public async Task The_setup_refuses_a_system_folder_and_under_a_locked_configuration_only_marks_itself_done()
    {
        var server = new FakeDriveServer();
        AccountService.HandlerForTests = () => server;
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");

        var refused = Assert.Throws<BusinessException>(() => SetupService.Complete(new SetupPlan(Path.Combine(_data.Folder, "Windows"), SyncSelection.Everything, true)));
        Assert.Equal(nameof(AccountSettings.Folder), refused.Field);
        Assert.True(SetupService.IsRequiredNow);

        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        SetupService.Complete(new SetupPlan(Path.Combine(_data.Folder, "Anders"), SyncSelection.Excluding([42]), false));
        Assert.False(SetupService.IsRequiredNow);
        Assert.Equal(folder, AccountService.Current.Folder);
        Assert.Empty(AccountService.Current.ExcludedFolderIds);
        Assert.True(SettingsService.Get().FilesOnDemand);
    }

    // ---- the files not uploaded yet ----

    [Fact]
    public async Task Files_changed_or_new_in_a_folder_are_named_before_it_is_deselected_and_stay_here_afterwards()
    {
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        server.AddFile("Projekte/alt.txt", "alt");
        server.AddFile("Projekte/gleich.txt", "gleich");
        var excluded = new HashSet<long>();
        await using var pc = new TestComputer(_data.Folder, "PC", server, () => excluded);
        await pc.SyncTwiceAsync();
        var projekte = server.IdOf("Projekte");
        Assert.Empty(pc.Engine.UnsyncedLocalFiles([projekte]));

        pc.Write("Projekte/alt.txt", "hier geändert", DateTime.UtcNow.AddMinutes(-1));
        pc.Write("Projekte/neu.txt", "ganz neu");
        Assert.Equal(["Projekte/alt.txt", "Projekte/neu.txt"], pc.Engine.UnsyncedLocalFiles([projekte]));

        // deselected anyway: the unchanged copy goes (it is on the server), the changed and the new file stay
        excluded.Add(projekte);
        await pc.SyncAsync();
        Assert.False(pc.Exists("Projekte/gleich.txt"));
        Assert.Equal("hier geändert", pc.Read("Projekte/alt.txt"));
        Assert.Equal("ganz neu", pc.Read("Projekte/neu.txt"));
        Assert.Equal("alt", server.Read("Projekte/alt.txt"));
    }

    // ---- helpers ----

    private static Task<FolderSelection> OpenAsync(IReadOnlyList<long> excluded, bool loadAll = true) => OpenAsync(SyncSelection.Excluding(excluded), loadAll);

    /// <summary>A selection as the tree opens it: the top, the ancestry of the stored folders and – <paramref name="loadAll"/> – every folder inside.</summary>
    private static async Task<FolderSelection> OpenAsync(SyncSelection stored, bool loadAll = true)
    {
        using var source = new ListFolderSource(Tree);
        var selection = new FolderSelection(stored);
        selection.AddChildren(null, await source.ChildrenAsync(null, CancellationToken.None));
        foreach (var id in selection.Ids.ToList())
        {
            if (await source.AncestorsAsync(id, CancellationToken.None) is { } ancestors)
            {
                selection.AddAncestry(id, ancestors);
            }
            else
            {
                selection.Forget(id);
            }
        }

        if (loadAll)
        {
            foreach (var folder in Tree)
            {
                selection.AddChildren(folder.Id, await source.ChildrenAsync(folder.Id, CancellationToken.None));
            }
        }

        return selection;
    }

    private static IEnumerable<FolderNode> Nodes(long? parent) => Tree.Where(f => f.ParentId == parent).Select(f => new FolderNode(f.Id, f.ParentId, f.Name));

    private static DriveClient Client(FakeDriveServer server) =>
        new(FakeDriveServer.Url, new DriveCredentials.AppPassword(FakeDriveServer.Email, FakeDriveServer.Password), "PC", server);

    private static async Task Until(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                Assert.Fail($"The condition did not come true in time (status: {SyncService.Status.State} {SyncService.Status.Message}).");
            }

            await Task.Delay(50);
        }
    }
}
