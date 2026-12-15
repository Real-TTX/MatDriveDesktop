using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>A test against a real server: skipped unless MATDRIVE_E2E_URL, MATDRIVE_E2E_EMAIL and MATDRIVE_E2E_PASSWORD (an app password) name one.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (LiveServer.Url is null)
        {
            Skip = "No live server (MATDRIVE_E2E_URL, MATDRIVE_E2E_EMAIL, MATDRIVE_E2E_PASSWORD).";
        }
    }
}

internal static class LiveServer
{
    public static string? Url => Environment.GetEnvironmentVariable("MATDRIVE_E2E_URL") is { Length: > 0 } url
                                 && Environment.GetEnvironmentVariable("MATDRIVE_E2E_PASSWORD") is { Length: > 0 } ? url : null;

    public static string Email => Environment.GetEnvironmentVariable("MATDRIVE_E2E_EMAIL") ?? "admin@example.com";

    public static string Password => Environment.GetEnvironmentVariable("MATDRIVE_E2E_PASSWORD") ?? "";
}

/// <summary>
/// The engine end to end against a real standalone MatDrive (CLAUDE.md "End-to-end check": run natively with a throwaway Postgres): two computers of one account in
/// folders of the test, the feed and its wait, uploads (one in pieces), a conflict, a move, a delete into the server's trash. Every test works in a folder of its own
/// on the server and trashes it at the end.
/// </summary>
public sealed class LiveServerTests : IAsyncLifetime
{
    private readonly TestData _data = new();
    private readonly List<SyncEngine> _engines = [];
    private readonly string _top = $"e2e-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
    private DriveClient _web = null!;

    public Task InitializeAsync()
    {
        if (LiveServer.Url is { } url)
        {
            _web = new DriveClient(url, new DriveCredentials.AppPassword(LiveServer.Email, LiveServer.Password), "e2e-web");
        }

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines)
        {
            await engine.DisposeAsync();
        }

        if (_web is not null)
        {
            var listing = await _web.ListFolderAsync(null, 0, 500, CancellationToken.None);
            foreach (var item in listing.Items.Where(i => i.Name == _top))
            {
                await _web.TrashAsync(item.Id, CancellationToken.None);
            }

            _web.Dispose();
        }

        _data.Dispose();
    }

    [LiveFact]
    public async Task Two_computers_meet_on_a_real_MatDrive()
    {
        var (pc, pcFolder) = Engine("PC");
        var (mac, macFolder) = Engine("MAC");
        Directory.CreateDirectory(Path.Combine(pcFolder, _top, "Projekte"));
        await File.WriteAllTextAsync(Path.Combine(pcFolder, _top, "Projekte", "Plan.txt"), "Fassung 1");
        var big = Enumerable.Range(0, 3 * 1024 * 1024 + 17).Select(i => (byte)(i * 31 % 251)).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(pcFolder, _top, "Groß.bin"), big);
        Stamp(pcFolder);

        var first = await pc.SyncOnceAsync(CancellationToken.None);
        Assert.Equal(2, first.Uploaded);
        Assert.True(pc.HasFeed, "the server has the change feed");
        await mac.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("Fassung 1", await File.ReadAllTextAsync(Path.Combine(macFolder, _top, "Projekte", "Plan.txt")));
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(macFolder, _top, "Groß.bin")));

        // an edit on the Mac reaches the PC through the feed
        await File.WriteAllTextAsync(Path.Combine(macFolder, _top, "Projekte", "Plan.txt"), "Fassung 2 vom Mac");
        Stamp(macFolder);
        await mac.SyncOnceAsync(CancellationToken.None);
        await pc.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("Fassung 2 vom Mac", await File.ReadAllTextAsync(Path.Combine(pcFolder, _top, "Projekte", "Plan.txt")));

        // both edit: a conflict copy on both, the server's version keeps the name
        await File.WriteAllTextAsync(Path.Combine(macFolder, _top, "Projekte", "Plan.txt"), "Fassung 3 vom Mac");
        await File.WriteAllTextAsync(Path.Combine(pcFolder, _top, "Projekte", "Plan.txt"), "Fassung 3 vom PC");
        Stamp(macFolder);
        Stamp(pcFolder);
        await mac.SyncOnceAsync(CancellationToken.None);
        var conflict = await pc.SyncOnceAsync(CancellationToken.None);
        Assert.Equal(1, conflict.Conflicts);
        await mac.SyncOnceAsync(CancellationToken.None);
        Assert.Equal("Fassung 3 vom Mac", await File.ReadAllTextAsync(Path.Combine(pcFolder, _top, "Projekte", "Plan.txt")));
        var copy = Directory.GetFiles(Path.Combine(macFolder, _top, "Projekte"), "Plan (Konflikt von PC *).txt").Single();
        Assert.Equal("Fassung 3 vom PC", await File.ReadAllTextAsync(copy));

        // a folder moved on the PC moves on the Mac (by id, no upload)
        Directory.Move(Path.Combine(pcFolder, _top, "Projekte"), Path.Combine(pcFolder, _top, "Archiv"));
        var moved = await pc.SyncOnceAsync(CancellationToken.None);
        Assert.Equal(1, moved.Moved);
        Assert.Equal(0, moved.Uploaded);
        await mac.SyncOnceAsync(CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(macFolder, _top, "Archiv", "Plan.txt")));
        Assert.False(Directory.Exists(Path.Combine(macFolder, _top, "Projekte")));

        // a delete on the Mac: into the server's trash, and into the trash of the PC
        File.Delete(Path.Combine(macFolder, _top, "Groß.bin"));
        var deleted = await mac.SyncOnceAsync(CancellationToken.None);
        Assert.Equal(1, deleted.Deleted);
        await pc.SyncOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(Path.Combine(pcFolder, _top, "Groß.bin")));
        var second = await pc.SyncOnceAsync(CancellationToken.None);
        Assert.Equal(0, second.Changes);
    }

    [LiveFact]
    public async Task The_wait_of_the_server_wakes_the_engine_for_a_change_made_elsewhere()
    {
        var (pc, pcFolder) = Engine("PC");
        pc.Start();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (pc.Status.State != SyncState.UpToDate && DateTime.UtcNow < until)
        {
            await Task.Delay(100);
        }

        var folder = await _web.CreateFolderAsync(null, _top, CancellationToken.None);
        await using (var bytes = new MemoryStream("vom Browser"u8.ToArray()))
        {
            await _web.CreateFileAsync(folder.Id, "Push.txt", bytes, bytes.Length, MatCloud.Contract.Drive.DriveNameConflict.Fail, null, CancellationToken.None);
        }

        var file = Path.Combine(pcFolder, _top, "Push.txt");
        until = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(file) && DateTime.UtcNow < until)
        {
            await Task.Delay(100);
        }

        Assert.Equal("vom Browser", await File.ReadAllTextAsync(file));
    }

    /// <summary>
    /// The sign-in in the browser of AccountService against the real server: the code is confirmed on /Account/Apps/Link by a "browser" signed in with the account's
    /// password (MATDRIVE_E2E_ACCOUNT_PASSWORD), the app password "MatDrive · E2E-PC" comes back and works.
    /// </summary>
    [LiveFact]
    public async Task The_sign_in_in_the_browser_hands_out_an_app_password_that_works()
    {
        if (Environment.GetEnvironmentVariable("MATDRIVE_E2E_ACCOUNT_PASSWORD") is not { Length: > 0 } accountPassword)
        {
            return;
        }

        var cookies = new System.Net.CookieContainer();
        using var browser = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = new Uri(LiveServer.Url! + "/") };
        await PostFormAsync(browser, "Account/Login", "Account/Login", new() { ["Email"] = LiveServer.Email, ["Password"] = accountPassword, ["Remember"] = "true" });
        var confirmed = new TaskCompletionSource();
        string? code = null;
        var signIn = Core.Business.AccountService.SignInInBrowserAsync(LiveServer.Url!, "E2E-PC", c => code = c, address => _ = Task.Run(async () =>
        {
            var path = address[(LiveServer.Url!.Length + 1)..];
            await PostFormAsync(browser, path, path.Replace("?", "?handler=Allow&", StringComparison.Ordinal), new() { ["Code"] = code! });
            confirmed.TrySetResult();
        }));

        Assert.True(await signIn.WaitAsync(TimeSpan.FromSeconds(60)));
        await confirmed.Task;
        var account = Core.Business.AccountService.Current;
        Assert.Equal(Core.Models.ServerKind.MatDrive, account.Kind);
        Assert.Equal(LiveServer.Email, account.UserName);
        using var client = Core.Business.AccountService.CreateClient(account)!;
        var quota = await client.GetQuotaAsync(CancellationToken.None);
        Assert.True(quota.UsedBytes >= 0);
    }

    /// <summary>A form of the server: GET for its antiforgery token, then POST the fields with it.</summary>
    private static async Task PostFormAsync(HttpClient browser, string page, string action, Dictionary<string, string> fields)
    {
        var html = await browser.GetStringAsync(page);
        var match = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"");
        Assert.True(match.Success, $"no form on {page}");
        fields["__RequestVerificationToken"] = match.Groups[1].Value;
        using var response = await browser.PostAsync(action, new FormUrlEncodedContent(fields));
        Assert.True((int)response.StatusCode is 200 or 302, $"{action}: {(int)response.StatusCode}");
    }

    private (SyncEngine Engine, string Folder) Engine(string name)
    {
        var folder = Path.Combine(_data.Folder, name, "MatDrive");
        Directory.CreateDirectory(folder);
        var client = new DriveClient(LiveServer.Url!, new DriveCredentials.AppPassword(LiveServer.Email, LiveServer.Password), $"e2e-{name}");
        var engine = new SyncEngine(client, new FullSyncReplica(folder, new FolderRecycleBin(Path.Combine(_data.Folder, name, "Papierkorb"))), new SyncOptions
        {
            StateDbFile = Path.Combine(_data.Folder, name, "sync.db"),
            DeviceName = name,
            StableFor = TimeSpan.Zero,
            SimpleUploadLimit = 1024 * 1024,
            Debounce = TimeSpan.FromMilliseconds(200),
            // only this test's folder: everything else of the account is left out
            Selection = () => MatDriveDesktop.Core.Models.SyncSelection.Excluding(Others(client)),
        });
        _engines.Add(engine);
        return (engine, folder);
    }

    /// <summary>The top folders of the account other than this test's (selective sync keeps the test away from whatever else the account has).</summary>
    private IReadOnlySet<long> Others(DriveClient client)
    {
        var listing = client.ListFolderAsync(null, 0, 500, CancellationToken.None).GetAwaiter().GetResult();
        return listing.Items.Where(i => i.Kind == MatCloud.Contract.Drive.DriveItemKind.Folder && i.Name != _top).Select(i => i.Id).ToHashSet();
    }

    /// <summary>Files written just now count as settled (the engine waits for files younger than its StableFor, here 0).</summary>
    private static void Stamp(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(-5));
        }
    }
}
