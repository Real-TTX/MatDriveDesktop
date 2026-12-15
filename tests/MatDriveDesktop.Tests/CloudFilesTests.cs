using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform.Windows.CloudFiles;
using MatDriveDesktop.Core.Sync;
using Xunit.Abstractions;

namespace MatDriveDesktop.Tests;

/// <summary>Runs only on Windows with <c>MATDRIVE_TEST_CFAPI=1</c>: it registers a real cloud sync root (in a temp folder, unregistered afterwards).</summary>
public sealed class CfApiFactAttribute : FactAttribute
{
    public CfApiFactAttribute()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || Environment.GetEnvironmentVariable("MATDRIVE_TEST_CFAPI") != "1")
        {
            Skip = "Cloud Files API test: Windows 10 1809+ and MATDRIVE_TEST_CFAPI=1.";
        }
    }
}

/// <summary>
/// The Windows files on demand: the rules that need no Windows (identity, mode, pins, paths, pieces) everywhere; the real Cloud Files API – a sync root in a temp
/// folder, placeholders made by the engine, hydration through FETCH_DATA from <see cref="FakeDriveServer"/>, pins, dehydration, uploads made placeholders, deletes
/// and renames acknowledged – behind <see cref="CfApiFactAttribute"/>.
/// </summary>
public sealed class CloudFilesTests(ITestOutputHelper output)
{
    // ---- the rules ----

    [Fact]
    public void The_identity_of_a_placeholder_round_trips_and_ignores_what_is_not_ours()
    {
        var file = PlaceholderIdentity.ForFile(4711, "\"12|x\"", "ab" + new string('0', 62));
        Assert.Equal(file, PlaceholderIdentity.Parse(file.ToBytes()));
        Assert.Equal("v1|f|4711|ab" + new string('0', 62) + "|\"12|x\"", Encoding.UTF8.GetString(file.ToBytes()));

        var folder = PlaceholderIdentity.ForFolder(12);
        Assert.Equal(folder, PlaceholderIdentity.Parse(folder.ToBytes()));
        Assert.Equal(PlaceholderIdentity.ForFile(1, null, null), PlaceholderIdentity.Parse(PlaceholderIdentity.ForFile(1, null, null).ToBytes()));

        Assert.Null(PlaceholderIdentity.Parse([]));
        Assert.Null(PlaceholderIdentity.Parse(Encoding.UTF8.GetBytes("OneDrive:1234")));
        Assert.Null(PlaceholderIdentity.Parse(Encoding.UTF8.GetBytes("v2|f|1||")));
        Assert.Null(PlaceholderIdentity.Parse(Encoding.UTF8.GetBytes("v1|f|-1||")));
        Assert.Null(PlaceholderIdentity.Parse([0xff, 0xfe, 0x00]));
        Assert.Throws<ArgumentException>(() => PlaceholderIdentity.ForFile(1, new string('e', 5000), null).ToBytes());
    }

    [Fact]
    public void The_mode_follows_the_setting_and_falls_back_to_the_full_sync_where_the_platform_cannot()
    {
        var windows = new Version(10, 0, 26100);
        Assert.Equal(new LocalModeDecision(LocalMode.OnDemand, null), CloudFilesRules.Decide(new OnDemandPlatform(true, windows, "NTFS", false), filesOnDemand: true));
        Assert.Equal(new LocalModeDecision(LocalMode.AllLocal, null), CloudFilesRules.Decide(new OnDemandPlatform(true, windows, "NTFS", false), filesOnDemand: false));
        Assert.Equal(new LocalModeDecision(LocalMode.FullSync, null), CloudFilesRules.Decide(new OnDemandPlatform(false, new Version(15, 0), "apfs", false), true));

        var old = CloudFilesRules.Decide(new OnDemandPlatform(true, new Version(10, 0, 17134), "NTFS", false), true);
        Assert.Equal(LocalMode.FullSync, old.Mode);
        Assert.Contains("1809", old.Note);

        var exfat = CloudFilesRules.Decide(new OnDemandPlatform(true, windows, "exFAT", false), true);
        Assert.Equal(LocalMode.FullSync, exfat.Mode);
        Assert.Contains("exFAT", exfat.Note);
        Assert.Equal(LocalMode.FullSync, CloudFilesRules.Decide(new OnDemandPlatform(true, windows, "FAT32", false), false).Mode);
        Assert.Equal(LocalMode.FullSync, CloudFilesRules.Decide(new OnDemandPlatform(true, windows, null, false), true).Mode);

        var network = CloudFilesRules.Decide(new OnDemandPlatform(true, windows, "NTFS", true), true);
        Assert.Equal(LocalMode.FullSync, network.Mode);
        Assert.Contains("Netzlaufwerk", network.Note);

        var refused = CloudFilesRules.Refused("Zugriff verweigert");
        Assert.Equal(LocalMode.FullSync, refused.Mode);
        Assert.Contains("Zugriff verweigert", refused.Note);
        Assert.False(refused.IsCloudSyncRoot);
        Assert.True(new LocalModeDecision(LocalMode.AllLocal, null).IsCloudSyncRoot);
    }

    [Fact]
    public void Explorer_pins_become_downloads_and_freed_space()
    {
        const uint dehydrated = CloudFilesRules.AttributeRecallOnDataAccess | CloudFilesRules.AttributeOffline;
        Assert.Equal(PinAction.Hydrate, CloudFilesRules.PinActionFor(CloudFilesRules.AttributePinned | dehydrated, inSync: true));
        Assert.Equal(PinAction.None, CloudFilesRules.PinActionFor(CloudFilesRules.AttributePinned, inSync: true)); // pinned and here
        Assert.Equal(PinAction.Dehydrate, CloudFilesRules.PinActionFor(CloudFilesRules.AttributeUnpinned, inSync: true));
        Assert.Equal(PinAction.ClearUnpin, CloudFilesRules.PinActionFor(CloudFilesRules.AttributeUnpinned, inSync: false)); // a change goes up first
        Assert.Equal(PinAction.ClearUnpin, CloudFilesRules.PinActionFor(CloudFilesRules.AttributeUnpinned | dehydrated, inSync: true));
        Assert.Equal(PinAction.None, CloudFilesRules.PinActionFor(dehydrated, inSync: true));
        Assert.Equal(PinAction.None, CloudFilesRules.PinActionFor(CloudFilesRules.AttributeNormal, inSync: false));

        Assert.True(CloudFilesRules.IsDehydrated(CloudFilesRules.AttributeRecallOnDataAccess));
        Assert.True(CloudFilesRules.IsDehydrated(CloudFilesRules.AttributeOffline));
        Assert.False(CloudFilesRules.IsDehydrated(CloudFilesRules.AttributeNormal | CloudFilesRules.AttributePinned));
        Assert.True(CloudFilesRules.IsCloudReparseTag(0x9000001A));
        Assert.True(CloudFilesRules.IsCloudReparseTag(0x9000F01A));
        Assert.False(CloudFilesRules.IsCloudReparseTag(0xA000000C)); // a symbolic link
    }

    [Fact]
    public void Callback_paths_are_made_relative_to_the_root_and_pieces_keep_to_4_KB()
    {
        const string root = @"C:\Users\anna\MatDrive";
        Assert.Equal("Ordner/a.txt", CloudFilesRules.RelativeFromCallback(root, "C:", @"\Users\anna\MatDrive\Ordner\a.txt"));
        Assert.Equal("Ordner/a.txt", CloudFilesRules.RelativeFromCallback(root, null, @"C:\Users\anna\MatDrive\Ordner\a.txt"));
        Assert.Equal("Ä.txt", CloudFilesRules.RelativeFromCallback(root, "c:", "\\users\\ANNA\\matdrive\\A\u0308.txt"));
        Assert.Equal("", CloudFilesRules.RelativeFromCallback(root, "C:", @"\Users\anna\MatDrive"));
        Assert.Null(CloudFilesRules.RelativeFromCallback(root, "C:", @"\Users\anna\MatDrive2\a.txt"));
        Assert.Null(CloudFilesRules.RelativeFromCallback(root, "C:", @"\$Recycle.Bin\S-1-5\a.txt"));
        Assert.Null(CloudFilesRules.RelativeFromCallback(root, "C:", null));

        Assert.Equal(8192, CloudFilesRules.AlignDown(12000));
        Assert.Equal(0, CloudFilesRules.AlignDown(4095));
        Assert.True(CloudFilesRules.IsValidPiece(0, 4096, 10_000));
        Assert.True(CloudFilesRules.IsValidPiece(8192, 1808, 10_000)); // the end of the file
        Assert.False(CloudFilesRules.IsValidPiece(0, 1000, 10_000)); // short in the middle
        Assert.False(CloudFilesRules.IsValidPiece(100, 4096, 10_000)); // not aligned
        Assert.False(CloudFilesRules.IsValidPiece(8192, 4096, 10_000)); // beyond the end
    }

    [Fact]
    public void The_sync_root_has_the_id_of_the_user_and_account_and_the_trash_page_of_its_server()
    {
        Assert.Equal("MatDrive!S-1-5-21-1!0123456789abcdef", CloudFilesRules.SyncRootId("S-1-5-21-1", "0123456789abcdef"));
        Assert.Equal("https://matcloud.info/Drive/Trash",
            CloudFilesRules.RecycleBinUrl(new AccountSettings { Kind = ServerKind.MatCloud, ServerUrl = "https://matcloud.info", UserName = "anna" }));
        Assert.Equal("https://drive.example.com/drive/trash",
            CloudFilesRules.RecycleBinUrl(new AccountSettings { Kind = ServerKind.MatDrive, ServerUrl = "https://drive.example.com", UserName = "anna@example.com" }));
    }

    [Fact]
    public void The_settings_say_what_the_choice_means_and_why_the_platform_could_not()
    {
        var onDemand = LocalModeText.For(new AppSettings(), new LocalModeDecision(LocalMode.OnDemand, null), isWindows: true);
        Assert.True(onDemand.ShowChoices);
        Assert.Contains("Immer auf diesem Gerät behalten", onDemand.Description);
        Assert.Null(onDemand.Note);

        var allLocal = LocalModeText.For(new AppSettings { FilesOnDemand = false }, new LocalModeDecision(LocalMode.AllLocal, null), isWindows: true);
        Assert.Equal(LocalModeText.AllLocalDescription, allLocal.Description);

        var refused = LocalModeText.For(new AppSettings(), CloudFilesRules.Decide(new OnDemandPlatform(true, new Version(10, 0, 26100), "exFAT", false), true), isWindows: true);
        Assert.Contains("exFAT", refused.Note);

        var mac = LocalModeText.For(new AppSettings(), new LocalModeDecision(LocalMode.FullSync, null), isWindows: false);
        Assert.False(mac.ShowChoices);

        Assert.Contains("nur online", LocalModeText.SignOutQuestion(new LocalModeDecision(LocalMode.OnDemand, null)));
        Assert.DoesNotContain("nur online", LocalModeText.SignOutQuestion(new LocalModeDecision(LocalMode.FullSync, null)));
    }

    [Fact]
    public async Task Without_the_platform_the_app_syncs_every_file_and_says_nothing_about_on_demand()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        server.AddFile("a.txt", "eins");
        AccountService.HandlerForTests = () => server;
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "PC");
        SettingsService.SetFolder(Path.Combine(data.Folder, "MatDrive"));
        data.FinishSetup();

        SyncService.Start();

        Assert.IsType<FullSyncReplica>(SyncService.Engine!.Replica);
        Assert.Equal(LocalMode.FullSync, FilesOnDemand.Current.Mode);
        Assert.Null(FilesOnDemand.Current.Note);
        Assert.True(SettingsService.Get().FilesOnDemand); // on by default
        Assert.Equal("", SettingsService.Get().Account.SyncRootPath);
    }

    // ---- the real Cloud Files API ----

    [CfApiFact]
    [SupportedOSPlatform("windows10.0.17763")]
    public Task A_cloud_sync_root_registered_with_the_shell_keeps_placeholders_hydrates_pins_and_dehydrates() => RunRealSyncRootAsync(skipWinRt: false);

    [CfApiFact]
    [SupportedOSPlatform("windows10.0.17763")]
    public Task The_Win32_registration_works_as_well() => RunRealSyncRootAsync(skipWinRt: true);

    [CfApiFact]
    [SupportedOSPlatform("windows10.0.17763")]
    public async Task The_app_turns_a_full_sync_folder_into_a_cloud_folder_downloads_all_on_request_and_releases_it_at_sign_out()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        server.AddFile("Alt.txt", "schon da");
        server.AddFile("Online.txt", "nur online");
        AccountService.HandlerForTests = () => server;
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "PC");
        var folder = Path.Combine(data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        data.FinishSetup();
        var id = CloudSyncRoot.IdFor(SettingsService.Get().Account.Key);
        try
        {
            // the full sync first (an older MatDrive): plain files
            SyncService.Start();
            await SyncService.Engine!.SyncOnceAsync(CancellationToken.None);
            Assert.Equal("schon da", File.ReadAllText(Path.Combine(folder, "Alt.txt")));
            await SyncService.StopAsync();

            // files on demand: the folder becomes a cloud folder, the plain files placeholders in sync (still here)
            FilesOnDemand.DisabledForTests = false;
            SyncService.Start();
            Assert.IsType<PlaceholderReplica>(SyncService.Engine!.Replica);
            Assert.Equal(LocalMode.OnDemand, FilesOnDemand.Current.Mode);
            output.WriteLine($"registered with {FilesOnDemand.RegistrationMethod}");
            Assert.Equal(folder, SettingsService.Get().Account.SyncRootPath);
            await SyncService.Engine.SyncOnceAsync(CancellationToken.None);
            var converted = PlaceholderReplica.Inspect(Path.Combine(folder, "Alt.txt"))!;
            Assert.True(converted.InSync);
            Assert.Equal(server.IdOf("Alt.txt"), converted.Identity!.ItemId);
            Assert.False(SyncService.Engine.Replica.Stat("Alt.txt")!.IsPlaceholder);

            // "Alle Dateien herunterladen": the root pinned, a new file comes with its bytes
            SettingsService.Update(s => s with { FilesOnDemand = false });
            await SyncService.RestartAsync();
            Assert.Equal(LocalMode.AllLocal, FilesOnDemand.Current.Mode);
            server.AddFile("Neu.txt", "gleich da");
            await SyncService.Engine!.SyncOnceAsync(CancellationToken.None);
            Assert.False(SyncService.Engine.Replica.Stat("Neu.txt")!.IsPlaceholder);
            Assert.Equal("gleich da", File.ReadAllText(Path.Combine(folder, "Neu.txt")));
            await WaitAsync(() => SyncService.Engine.Replica.Stat("Online.txt") is { IsPlaceholder: false }, "every file is downloaded");

            // back to on demand, a file only online again; sign-out: it goes, the rest stays as plain files, the sync root is gone
            SettingsService.Update(s => s with { FilesOnDemand = true });
            await SyncService.RestartAsync();
            server.AddFile("Später.txt", "nur online");
            await SyncService.Engine!.SyncOnceAsync(CancellationToken.None);
            Assert.True(SyncService.Engine.Replica.Stat("Später.txt")!.IsPlaceholder);
            await AccountService.SignOutAsync();
            Assert.False(File.Exists(Path.Combine(folder, "Später.txt")));
            Assert.Equal("schon da", File.ReadAllText(Path.Combine(folder, "Alt.txt")));
            Assert.Null(PlaceholderReplica.Inspect(Path.Combine(folder, "Alt.txt")));
            Assert.DoesNotContain(CloudSyncRoot.RegisteredRoots(), r => r.Id == id);
            Assert.Equal("", SettingsService.Get().Account.SyncRootPath);
        }
        finally
        {
            await SyncService.StopAsync();
            PlaceholderReplica.Detach(folder);
            CloudSyncRoot.Unregister(folder, id);
            FilesOnDemand.DisabledForTests = true;
        }
    }

    [CfApiFact]
    [SupportedOSPlatform("windows10.0.17763")]
    public async Task Switching_to_a_plain_folder_downloads_what_was_only_online_first_then_releases_the_cloud_folder_and_back()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        server.AddFolder("Ordner");
        server.AddFile("Ordner/Online.txt", "nur online");
        server.AddFile("Auch online.txt", "auch nur online");
        AccountService.HandlerForTests = () => server;
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "PC");
        var folder = Path.Combine(data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        data.FinishSetup();
        var id = CloudSyncRoot.IdFor(SettingsService.Get().Account.Key);
        SyncService.ReleaseCheckInterval = TimeSpan.FromMilliseconds(300);
        FilesOnDemand.DisabledForTests = false;
        try
        {
            SyncService.Start();
            Assert.Equal(LocalMode.OnDemand, FilesOnDemand.Current.Mode);
            await SyncService.Engine!.SyncOnceAsync(CancellationToken.None);
            Assert.True(SyncService.Engine.Replica.Stat("Ordner/Online.txt")!.IsPlaceholder);

            // what the confirm dialog says: two files only online are downloaded first
            var change = IntegrationService.Describe(IntegrationMode.PlainFolder);
            Assert.Equal(2, change.DownloadFiles);
            Assert.Contains("nur online", change.Question);

            await IntegrationService.ChangeAsync(IntegrationMode.PlainFolder);
            Assert.True(FilesOnDemand.ReleasePending);
            Assert.Equal(FilesOnDemand.ReleasePendingNote, FilesOnDemand.Current.Note);
            await WaitAsync(() => SyncService.Engine?.Replica is FullSyncReplica, "the folder is released once every file is here");
            Assert.False(FilesOnDemand.ReleasePending);
            Assert.Equal("nur online", File.ReadAllText(Path.Combine(folder, "Ordner", "Online.txt")));
            Assert.Equal("auch nur online", File.ReadAllText(Path.Combine(folder, "Auch online.txt")));
            Assert.Null(PlaceholderReplica.Inspect(Path.Combine(folder, "Auch online.txt")));
            Assert.DoesNotContain(CloudSyncRoot.RegisteredRoots(), r => r.Id == id);
            Assert.Equal("", SettingsService.Get().Account.SyncRootPath);
            var pass = await SyncService.Engine!.SyncOnceAsync(CancellationToken.None);
            Assert.Equal(0, pass.Deleted);
            Assert.True(server.Exists("Ordner/Online.txt"));

            // back into Explorer: converted, the files stay here
            await IntegrationService.ChangeAsync(IntegrationMode.Integrated);
            Assert.IsType<PlaceholderReplica>(SyncService.Engine!.Replica);
            await SyncService.Engine.SyncOnceAsync(CancellationToken.None);
            Assert.True(PlaceholderReplica.Inspect(Path.Combine(folder, "Auch online.txt"))!.InSync);
            Assert.False(SyncService.Engine.Replica.Stat("Auch online.txt")!.IsPlaceholder);

            // only in the app, the folder kept: a plain folder, no sync root
            await IntegrationService.ChangeAsync(IntegrationMode.AppOnly);
            Assert.Null(SyncService.Engine);
            Assert.Equal("auch nur online", File.ReadAllText(Path.Combine(folder, "Auch online.txt")));
            Assert.DoesNotContain(CloudSyncRoot.RegisteredRoots(), r => r.Id == id);
        }
        finally
        {
            await SyncService.StopAsync();
            PlaceholderReplica.Detach(folder);
            CloudSyncRoot.Unregister(folder, id);
            FilesOnDemand.DisabledForTests = true;
            SyncService.ReleaseCheckInterval = TimeSpan.FromSeconds(15);
        }
    }

    [SupportedOSPlatform("windows10.0.17763")]
    private async Task RunRealSyncRootAsync(bool skipWinRt)
    {
        using var data = new TestData();
        var home = Path.Combine(Path.GetTempPath(), "matdrive-cfapi", Guid.NewGuid().ToString("N")[..8]);
        var root = Path.Combine(home, "MatDrive");
        var id = CloudSyncRoot.IdFor("test" + Guid.NewGuid().ToString("N")[..12]);
        var server = new FakeDriveServer();
        var big = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 1234); // three full pieces and an unaligned end
        server.AddFile("Plan.txt", "vom Server", DateTimeOffset.UtcNow.AddDays(-2));
        server.AddFolder("Ordner");
        server.AddFile("Ordner/Tief.txt", "tief unten");
        server.AddFile("Groß.bin", big);
        server.AddFile("Anheften.txt", "bitte immer hier");
        server.AddFile("Weg.txt", "wird gelöscht");

        CloudSyncRoot.SkipWinRtForTests = skipWinRt;
        SyncEngine? engine = null;
        try
        {
            var registration = CloudSyncRoot.Register(new SyncRootSpec(root, id, "MatDrive", (Environment.ProcessPath ?? "") + ",0", "1.0.0", "https://drive.test/drive/trash"));
            output.WriteLine($"registered with {registration.Method}; WinRT: {registration.WinRtError ?? "ok"}");
            if (registration.Method == "WinRT")
            {
                // the shell's registration: its key (navigation pane entry, name, icon, the trash page) and this user's folder
                Assert.Contains(CloudSyncRoot.RegisteredRoots(), r => r.Id == id && string.Equals(r.Path, root, StringComparison.OrdinalIgnoreCase));
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\" + id)!;
                Assert.Equal("MatDrive", key.GetValue("DisplayNameResource"));
                Assert.Equal("https://drive.test/drive/trash", key.GetValue("RecycleBinUrl"));
                Assert.NotNull(key.GetValue("NamespaceCLSID"));
            }

            var client = new DriveClient(FakeDriveServer.Url, new DriveCredentials.AppPassword(FakeDriveServer.Email, FakeDriveServer.Password), "PC", server);
            var trash = new FolderRecycleBin(Path.Combine(home, "Papierkorb"));
            var replica = new PlaceholderReplica(root, trash, itemId => new RemoteContent(client, itemId));
            engine = new SyncEngine(client, replica, new SyncOptions
            {
                StateDbFile = Path.Combine(home, "data", "sync.db"),
                DeviceName = "PC",
                StableFor = TimeSpan.Zero,
                PageSize = 3,
            });

            // 1. the first pass makes placeholders only: nothing is downloaded
            var first = await engine.SyncOnceAsync(CancellationToken.None);
            Assert.Equal(0, first.Errors);
            Assert.Equal(0, server.RangeRequests);
            var plan = replica.Stat("Plan.txt")!;
            Assert.True(plan.IsPlaceholder);
            Assert.Equal(Encoding.UTF8.GetByteCount("vom Server"), plan.Size);
            Assert.True(replica.Stat("Groß.bin")!.IsPlaceholder);
            Assert.Equal(big.Length, replica.Stat("Groß.bin")!.Size);
            Assert.True(replica.Stat("Ordner/Tief.txt")!.IsPlaceholder);
            var (attributes, tag) = PlaceholderReplica.Attributes(Full(root, "Plan.txt"))!.Value;
            output.WriteLine($"a dehydrated placeholder: attributes 0x{attributes:X8}, reparse tag 0x{tag:X8}");
            Assert.True(CloudFilesRules.IsCloudReparseTag(tag), $"the cloud tag is visible (0x{tag:X8})");
            var state = PlaceholderReplica.Inspect(Full(root, "Plan.txt"));
            Assert.NotNull(state);
            Assert.True(state.InSync);
            Assert.Equal(server.IdOf("Plan.txt"), state.Identity!.ItemId);
            Assert.Contains(engine.Activity, a => a.Path == "Plan.txt" && a.Message.StartsWith("Nur online", StringComparison.Ordinal));
            Assert.Equal(0, (await engine.SyncOnceAsync(CancellationToken.None)).Changes);

            // 2. another program opens a file: FETCH_DATA streams it; the big one in 4 KB-aligned pieces
            Assert.Equal("vom Server", ReadElsewhere(Full(root, "Plan.txt")));
            Assert.False(replica.Stat("Plan.txt")!.IsPlaceholder);
            Assert.Equal(plan.Mtime, replica.Stat("Plan.txt")!.Mtime); // hydrating changes nothing the engine compares
            CopyElsewhere(Full(root, "Groß.bin"));
            Assert.Equal(SHA256.HashData(big), SHA256.HashData(File.ReadAllBytes(Full(root, "Groß.bin"))));
            Assert.True(replica.Hydrations >= 2);
            Assert.Equal(0, (await engine.SyncOnceAsync(CancellationToken.None)).Changes); // nothing to upload after a hydration

            // 3. "Immer auf diesem Gerät behalten" → downloaded by the next scan; "Speicherplatz freigeben" → dehydrated
            Attrib("+P", Full(root, "Anheften.txt"));
            await engine.SyncOnceAsync(CancellationToken.None);
            await WaitAsync(() => replica.Stat("Anheften.txt") is { IsPlaceholder: false }, "the pinned file is downloaded");
            Assert.Equal("bitte immer hier", File.ReadAllText(Full(root, "Anheften.txt")));
            Attrib("-P +U", Full(root, "Plan.txt"));
            await engine.SyncOnceAsync(CancellationToken.None);
            Assert.True(replica.Stat("Plan.txt")!.IsPlaceholder, "freed");
            Assert.False(CloudFilesRules.IsUnpinned(PlaceholderReplica.Attributes(Full(root, "Plan.txt"))!.Value.Attributes), "the unpin is forgotten");

            // 4. a change on the server: the placeholder takes the new version (still only online); a pinned one is downloaded again
            server.Update("Plan.txt", "Fassung 2 vom Server – länger");
            server.Update("Anheften.txt", "neue Fassung, angeheftet");
            await engine.SyncOnceAsync(CancellationToken.None);
            Assert.True(replica.Stat("Plan.txt")!.IsPlaceholder);
            Assert.Equal(Encoding.UTF8.GetByteCount("Fassung 2 vom Server – länger"), replica.Stat("Plan.txt")!.Size);
            Assert.Equal("Fassung 2 vom Server – länger", ReadElsewhere(Full(root, "Plan.txt")));
            Assert.False(replica.Stat("Anheften.txt")!.IsPlaceholder);
            Assert.Equal("neue Fassung, angeheftet", File.ReadAllText(Full(root, "Anheften.txt")));
            Assert.True(CloudFilesRules.IsPinned(PlaceholderReplica.Attributes(Full(root, "Anheften.txt"))!.Value.Attributes));

            // 5. an edit of a hydrated file: not in sync until it is uploaded, then in sync with the new identity
            File.WriteAllText(Full(root, "Plan.txt"), "hier bearbeitet");
            File.SetLastWriteTimeUtc(Full(root, "Plan.txt"), DateTime.UtcNow.AddSeconds(-5));
            var afterEdit = PlaceholderReplica.Inspect(Full(root, "Plan.txt"));
            output.WriteLine($"after an edit: {afterEdit?.ToString() ?? "a plain file (writing over a placeholder replaced it)"}");
            Assert.NotEqual(true, afterEdit?.InSync);
            var up = await engine.SyncOnceAsync(CancellationToken.None);
            Assert.Equal(1, up.Uploaded);
            Assert.Equal("hier bearbeitet", server.Read("Plan.txt"));
            var edited = PlaceholderReplica.Inspect(Full(root, "Plan.txt"))!;
            Assert.True(edited.InSync);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("hier bearbeitet"))), edited.Identity!.Sha256);

            // 6. a new file and a new folder here: uploaded, then placeholders in sync
            Directory.CreateDirectory(Full(root, "Neu"));
            File.WriteAllText(Full(root, "Neu/Lokal.txt"), "von hier");
            File.SetLastWriteTimeUtc(Full(root, "Neu/Lokal.txt"), DateTime.UtcNow.AddSeconds(-5));
            Assert.True(replica.Stat("Neu/Lokal.txt")!.NeedsCommit);
            await engine.SyncOnceAsync(CancellationToken.None);
            Assert.Equal("von hier", server.Read("Neu/Lokal.txt"));
            Assert.Equal(server.IdOf("Neu/Lokal.txt"), PlaceholderReplica.Inspect(Full(root, "Neu/Lokal.txt"))!.Identity!.ItemId);
            Assert.True(PlaceholderReplica.Inspect(Full(root, "Neu"))!.InSync);
            Assert.False(replica.Stat("Neu/Lokal.txt")!.NeedsCommit);

            // 7. removed on the server: a placeholder only online goes, a hydrated file into the trash as a plain file
            server.Trash("Weg.txt");
            server.Trash("Groß.bin");
            await engine.SyncOnceAsync(CancellationToken.None);
            Assert.False(File.Exists(Full(root, "Weg.txt")));
            Assert.False(File.Exists(Full(root, "Groß.bin")));
            Assert.Contains(trash.Recycled, p => p.EndsWith("Groß.bin", StringComparison.Ordinal));
            Assert.DoesNotContain(trash.Recycled, p => p.EndsWith("Weg.txt", StringComparison.Ordinal));

            // 8. deleted and renamed here (the platform asks the provider first: acknowledged) → on the server
            File.Delete(Full(root, "Ordner/Tief.txt"));
            File.Move(Full(root, "Anheften.txt"), Full(root, "Angeheftet.txt"));
            await engine.SyncOnceAsync(CancellationToken.None);
            Assert.False(server.Exists("Ordner/Tief.txt"));
            Assert.True(server.Exists("Angeheftet.txt"));
            Assert.Equal(0, (await engine.SyncOnceAsync(CancellationToken.None)).Changes);
            Assert.Empty(engine.Problems);
        }
        finally
        {
            if (engine is not null)
            {
                await engine.DisposeAsync();
            }

            var removed = PlaceholderReplica.Detach(root);
            CloudSyncRoot.Unregister(root, id);
            CloudSyncRoot.SkipWinRtForTests = false;
            output.WriteLine($"detached ({removed} only online removed), unregistered");
            Assert.DoesNotContain(CloudSyncRoot.RegisteredRoots(), r => r.Id == id);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(home, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                output.WriteLine($"{home} stays: {exception.Message}");
            }
        }
    }

    private static string Full(string root, string path) => Path.Combine(root, path.Replace('/', '\\'));

    /// <summary>Another process reads the file (this one blocks its own implicit hydration).</summary>
    private static string ReadElsewhere(string full)
    {
        var copy = full + ".copy-elsewhere";
        CopyElsewhere(full, copy);
        var text = File.ReadAllText(copy);
        File.Delete(copy);
        return text;
    }

    private static void CopyElsewhere(string full, string? target = null) =>
        Run("cmd.exe", $"/c copy /b /y \"{full}\" \"{target ?? "NUL"}\"");

    private static void Attrib(string flags, string full) => Run("attrib.exe", $"{flags} \"{full}\"");

    private static void Run(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        var text = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60_000), $"{program} {arguments} did not end");
        Assert.True(process.ExitCode == 0, $"{program} {arguments}: {process.ExitCode} {text}");
    }

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, $"timed out: {what}");
            await Task.Delay(100);
        }
    }
}
