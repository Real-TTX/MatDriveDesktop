using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// "So erscheint MatDrive auf diesem Computer" (<see cref="IntegrationService"/>) against <see cref="FakeDriveServer"/>, without a cloud sync root (the Windows
/// switch Explorer → Normaler Ordner with real placeholders is in <see cref="CloudFilesTests"/>): a folder mode → "Nur in der App" (the folder kept or trashed, the
/// state database gone, no engine, the cache works), back to a folder (merged: equal files adopted, nothing uploaded twice, nothing deleted), the words of each switch,
/// the policy, the sign-out of "Nur in der App", and another folder in the settings starting from scratch (nothing looks deleted).
/// </summary>
public sealed class IntegrationTests : IDisposable
{
    private readonly TestData _data = new();
    private readonly FakeDriveServer _server = new();

    public void Dispose() => _data.Dispose();

    [Fact]
    public void Linux_offers_the_folder_once()
    {
        var linux = IntegrationService.Options(isWindows: false, isMacOS: false, fileProvider: false);
        Assert.Equal([IntegrationMode.Integrated, IntegrationMode.AppOnly], linux.Where(option => option.IsOffered).Select(option => option.Mode));
        Assert.Equal("Ordner (empfohlen)", linux[0].Title);
        Assert.All(IntegrationService.Options(isWindows: true, isMacOS: false, fileProvider: false), option => Assert.True(option.IsOffered));
        Assert.All(IntegrationService.Options(isWindows: false, isMacOS: true, fileProvider: true), option => Assert.True(option.IsOffered));
    }

    [Fact]
    public async Task Only_in_the_app_stops_the_sync_keeps_the_folder_and_opens_files_through_the_cache_then_a_plain_folder_merges_it_again()
    {
        _server.AddFolder("Projekte");
        _server.AddFile("Projekte/plan.txt", "plan");
        _server.AddFile("Willkommen.txt", "hallo");
        var folder = await SignInAndSyncAsync();
        Assert.Equal(IntegrationMode.Integrated, IntegrationService.Current);

        var change = IntegrationService.Describe(IntegrationMode.AppOnly);
        Assert.True(change.AsksAboutFolder);
        Assert.Contains(folder, change.Question);
        Assert.Empty(change.NotUploaded);

        await IntegrationService.ChangeAsync(IntegrationMode.AppOnly);
        Assert.True(SyncService.IsAppOnly);
        Assert.Null(SyncService.Engine);
        Assert.NotNull(SyncService.Files);
        Assert.False(File.Exists(SyncService.StateDbFile(AccountService.Current)));
        Assert.Equal("plan", File.ReadAllText(Path.Combine(folder, "Projekte", "plan.txt"))); // kept, just no longer connected
        await Until(() => SyncService.Status.Message == AppFiles.IdleMessage);
        Assert.False(SyncService.IsPaused);

        // a change there is not synced any more; a file opened in the app is
        File.WriteAllText(Path.Combine(folder, "Willkommen.txt"), "nicht mehr verbunden");
        var opened = await SyncService.Files!.OpenAsync(_server.IdOf("Projekte/plan.txt"), CancellationToken.None);
        Assert.StartsWith(SyncService.CacheFolder(AccountService.Current), opened.Path);
        File.WriteAllText(opened.Path, "in der App");
        File.SetLastWriteTimeUtc(opened.Path, DateTime.UtcNow.AddSeconds(-5));
        SyncService.Kick();
        await Until(() => _server.Read("Projekte/plan.txt") == "in der App");
        Assert.Equal("hallo", _server.Read("Willkommen.txt"));
        Assert.Contains(SyncService.Activity, a => a.Kind == ActivityKind.Uploaded && a.Path == "plan.txt");

        // back to a folder: it comes back from the setup's words, then the folder is merged
        var back = IntegrationService.Describe(IntegrationMode.PlainFolder);
        Assert.True(back.NeedsFolderSetup);
        await IntegrationService.ChangeAsync(IntegrationMode.PlainFolder);
        Assert.Equal(IntegrationMode.PlainFolder, IntegrationService.Current);
        Assert.NotNull(SyncService.Engine);
        await Until(() => ReadSafe(Path.Combine(folder, "Projekte", "plan.txt")) == "in der App" && SyncService.Status.State == SyncState.UpToDate);
        // the local edit made while disconnected is never lost: it went up as a conflict copy or as the newer version
        Assert.Contains(_server.Paths(), p => p.StartsWith("Willkommen", StringComparison.Ordinal));
        Assert.Contains(_server.Paths().Select(_server.Read), text => text == "nicht mehr verbunden");
        Assert.True(_server.Exists("Willkommen.txt")); // nothing deleted on the server
    }

    [Fact]
    public async Task Only_in_the_app_can_move_the_folder_into_the_trash()
    {
        _server.AddFile("a.txt", "a");
        var folder = await SignInAndSyncAsync();

        await IntegrationService.ChangeAsync(IntegrationMode.AppOnly, FolderAfterAppOnly.Trash);
        Assert.False(Directory.Exists(folder));
        Assert.True(_server.Exists("a.txt"));
        Assert.Equal(SyncState.UpToDate, SyncService.Status.State);
    }

    [Fact]
    public async Task Explorer_and_a_plain_folder_switch_without_touching_the_files_and_the_policy_locks_the_choice()
    {
        _server.AddFile("a.txt", "a");
        var folder = await SignInAndSyncAsync();
        var plain = IntegrationService.Describe(IntegrationMode.PlainFolder);
        Assert.False(plain.AsksAboutFolder);
        Assert.False(plain.NeedsFolderSetup);
        Assert.Equal(0, plain.DownloadFiles); // no cloud folder in the tests: nothing only online

        await IntegrationService.ChangeAsync(IntegrationMode.PlainFolder);
        Assert.NotNull(SyncService.Engine);
        Assert.Equal(LocalMode.FullSync, SyncService.LocalMode.Mode);
        Assert.Equal(LocalModeText.PlainFolderDescription, LocalModeText.For(SettingsService.Get(), SyncService.LocalMode, isWindows: true).Description);
        Assert.False(LocalModeText.For(SettingsService.Get(), SyncService.LocalMode, isWindows: true).ShowChoices);
        await IntegrationService.ChangeAsync(IntegrationMode.Integrated);
        Assert.Equal("a", File.ReadAllText(Path.Combine(folder, "a.txt")));

        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        await Assert.ThrowsAsync<BusinessException>(() => IntegrationService.ChangeAsync(IntegrationMode.AppOnly));
        Assert.Equal(IntegrationMode.Integrated, IntegrationService.Current);

        // Einstellungen › Allgemein cannot change the integration on the side
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        SettingsService.Update(s => s with { Integration = IntegrationMode.AppOnly, NotifyOnChanges = true });
        Assert.Equal(IntegrationMode.Integrated, IntegrationService.Current);
    }

    [Fact]
    public async Task The_setup_can_choose_only_in_the_app_and_the_sign_out_empties_the_cache()
    {
        var id = _server.AddFile("a.txt", "a");
        AccountService.HandlerForTests = () => _server;
        SettingsService.SetFolder(Path.Combine(_data.Folder, "MatDrive"));
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        var plan = SetupService.DefaultPlan() with { Integration = IntegrationMode.AppOnly };
        Assert.Equal(DownloadMode.None, SetupService.ModeOf(plan));
        Assert.Equal(0, SetupService.Estimate(plan, null, DownloadMode.None, null).DownloadBytes);
        SetupService.Complete(plan);
        await SyncService.RestartAsync();
        Assert.Null(SyncService.Engine);
        Assert.True(SyncService.IsAppOnly);
        Assert.False(Directory.Exists(Path.Combine(_data.Folder, "MatDrive"))); // no folder made

        var opened = await SyncService.Files!.OpenAsync(id, CancellationToken.None);
        Assert.True(File.Exists(opened.Path));
        var cache = SyncService.CacheFolder(AccountService.Current);
        await AccountService.SignOutAsync();
        Assert.False(Directory.Exists(cache));
        Assert.Null(SyncService.Files);
    }

    [Fact]
    public async Task Another_folder_in_the_settings_starts_from_scratch_and_nothing_looks_deleted()
    {
        _server.AddFile("a.txt", "a");
        _server.AddFile("b.txt", "b");
        await SignInAndSyncAsync();
        var other = Path.Combine(_data.Folder, "Woanders");
        await SyncService.ChangeFolderAsync(other);
        await Until(() => File.Exists(Path.Combine(other, "a.txt")) && File.Exists(Path.Combine(other, "b.txt")));
        Assert.False(_server.IsTrashed(_server.IdOf("a.txt")));
        Assert.False(_server.IsTrashed(_server.IdOf("b.txt")));
    }

    private async Task<string> SignInAndSyncAsync()
    {
        AccountService.HandlerForTests = () => _server;
        var folder = Path.Combine(_data.Folder, "MatDrive");
        SettingsService.SetFolder(folder);
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        _data.FinishSetup();
        SyncService.Start();
        await Until(() => SyncService.Status.State == SyncState.UpToDate && _server.Paths().All(p => File.Exists(Path.Combine(folder, p)) || Directory.Exists(Path.Combine(folder, p))));
        return folder;
    }

    private static string? ReadSafe(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null; // being replaced right now
        }
    }

    private static async Task Until(Func<bool> condition, int seconds = 20)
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
