using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The account and the sync of the app against <see cref="FakeDriveServer"/>: the kind of server, the sign-in in the browser of a standalone MatDrive (device start /
/// poll → an app password), the sign-in with an app password typed by hand, the sync started by <see cref="SyncService"/> in the chosen folder, pausing, the signed
/// out account (the folder stays, the state database and the secret go). No browser opens, no secret leaves the memory of the test.
/// </summary>
public sealed class AccountTests : IDisposable
{
    private readonly TestData _data = new();
    private readonly FakeDriveServer _server = new();

    public AccountTests() => AccountService.HandlerForTests = () => _server;

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task A_standalone_MatDrive_is_told_from_a_MatCloud_and_an_unknown_address_is_an_error_at_its_field()
    {
        var probe = await AccountService.DetectAsync("drive.test");
        Assert.Equal(ServerKind.MatDrive, probe.Kind);
        Assert.True(probe.HasBrowserSignIn);
        Assert.Equal(FakeDriveServer.Url, probe.Url);

        var empty = await Assert.ThrowsAsync<BusinessException>(() => AccountService.DetectAsync(" "));
        Assert.Equal(nameof(AccountSettings.ServerUrl), empty.Field);
    }

    [Fact]
    public async Task The_sign_in_in_the_browser_of_a_MatDrive_keeps_the_app_password_protected_and_syncs_the_folder()
    {
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        _server.AddFile("Willkommen.txt", "Hallo Anna");
        string? code = null;
        string? opened = null;

        Assert.True(await AccountService.SignInInBrowserAsync(FakeDriveServer.Url, "ANNA-PC", c => code = c, address => opened = address));

        Assert.Equal("ABCD-1234", code);
        Assert.StartsWith(FakeDriveServer.Url + "/Account/Apps/Link", opened);
        var account = AccountService.Current;
        Assert.Equal(ServerKind.MatDrive, account.Kind);
        Assert.Equal(FakeDriveServer.Email, account.UserName);
        Assert.Equal("ANNA-PC", account.DeviceName);
        var settingsFile = File.ReadAllText(Core.Infrastructure.AppPaths.SettingsFile);
        Assert.DoesNotContain(FakeDriveServer.Password, settingsFile);

        _data.FinishSetup();
        SyncService.Start();
        await Until(() => File.Exists(Path.Combine(folder, "Willkommen.txt")) && SyncService.Status.State == SyncState.UpToDate);
        Assert.Equal("Hallo Anna", File.ReadAllText(Path.Combine(folder, "Willkommen.txt")));
        Assert.Contains(SyncService.RecentChanges(), entry => entry.Path == "Willkommen.txt");
        Assert.True(File.Exists(SyncService.StateDbFile(account)));
    }

    [Fact]
    public async Task A_wrong_app_password_is_said_at_its_field_and_a_right_one_signs_in()
    {
        var wrong = await Assert.ThrowsAsync<BusinessException>(() =>
            AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, "falsch", "ANNA-PC"));
        Assert.Equal("AppPassword", wrong.Field);
        Assert.False(AccountService.IsSignedIn);

        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        Assert.True(AccountService.IsSignedIn);
        Assert.NotNull(AccountService.CreateClient(AccountService.Current));
    }

    [Fact]
    public async Task Pausing_holds_the_sync_until_resumed_and_says_until_when()
    {
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        _data.FinishSetup();
        SyncService.Start();
        await Until(() => SyncService.Status.State == SyncState.UpToDate);

        SyncService.Pause(TimeSpan.FromMinutes(30));
        Assert.True(SyncService.IsPaused);
        Assert.StartsWith("Pausiert bis ", SyncService.PausedMessage());
        _server.AddFile("Später.txt", "nach der Pause");
        await Task.Delay(600);
        Assert.False(File.Exists(Path.Combine(folder, "Später.txt")));

        SyncService.Resume();
        Assert.False(SyncService.IsPaused);
        await Until(() => File.Exists(Path.Combine(folder, "Später.txt")));
    }

    [Fact]
    public async Task Signing_in_again_after_the_sign_in_expired_keeps_folder_selection_setup_and_state()
    {
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        _server.AddFile("Bleibt.txt", "auf der Platte");
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        _data.FinishSetup();
        SettingsService.SetExcludedFolders([4711]);
        SyncService.Start();
        await Until(() => File.Exists(Path.Combine(folder, "Bleibt.txt")));
        var stateDb = SyncService.StateDbFile(AccountService.Current);

        await SyncService.StopAsync();
        AccountService.MarkExpired();
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");

        var account = AccountService.Current;
        Assert.False(account.IsExpired);
        Assert.True(account.SetupCompleted);
        Assert.False(SetupService.IsRequiredNow);
        Assert.Equal([4711L], account.ExcludedFolderIds);
        Assert.Equal(folder, account.Folder);
        Assert.True(File.Exists(stateDb));
        Assert.True(File.Exists(Path.Combine(folder, "Bleibt.txt")));
        Assert.NotNull(AccountService.CreateClient(account));
    }

    [Fact]
    public async Task Signing_out_keeps_the_folder_and_forgets_the_secret_and_the_state()
    {
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        _server.AddFile("Bleibt.txt", "auf der Platte");
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        var account = AccountService.Current;
        _data.FinishSetup();
        SyncService.Start();
        await Until(() => File.Exists(Path.Combine(folder, "Bleibt.txt")));

        await AccountService.SignOutAsync();

        Assert.False(AccountService.IsSignedIn);
        Assert.True(File.Exists(Path.Combine(folder, "Bleibt.txt")));
        Assert.Equal(folder, AccountService.Current.Folder);
        Assert.False(File.Exists(SyncService.StateDbFile(account)));
        Assert.Null(AccountService.CreateClient(account));
        Assert.Equal(SyncState.SignedOut, SyncService.Status.State);
    }

    [Fact]
    public void The_folder_must_be_a_full_path_outside_the_data_folder_and_new_or_empty()
    {
        Assert.Equal(nameof(AccountSettings.Folder), Assert.Throws<BusinessException>(() => SettingsService.SetFolder("relativ")).Field);
        Assert.Throws<BusinessException>(() => SettingsService.SetFolder(Path.Combine(Core.Infrastructure.AppPaths.DataDirectory, "drin")));
        var full = Path.Combine(_data.Folder, "voll");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "x.txt"), "x");
        Assert.Throws<BusinessException>(() => SettingsService.SetFolder(full));
        SettingsService.SetFolder(Path.Combine(_data.Folder, "neu"));
        Assert.Equal(Path.Combine(_data.Folder, "neu"), SyncService.Folder);
    }

    [Fact]
    public void A_locked_configuration_refuses_the_folder_and_the_selection_but_pausing_works()
    {
        Core.Business.AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        Assert.Throws<BusinessException>(() => SettingsService.SetFolder(Path.Combine(_data.Folder, "neu")));
        Assert.Throws<BusinessException>(() => SettingsService.SetExcludedFolders([1]));
        SyncService.Pause(null);
        Assert.True(SyncService.IsPaused);
        Assert.Equal("Pausiert", SyncService.PausedMessage());
        SyncService.Resume();
    }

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
