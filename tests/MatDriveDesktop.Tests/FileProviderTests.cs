using System.Collections.Concurrent;
using System.Text.Json;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform.Mac;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tests;

/// <summary>
/// A fake <c>matdrive-fpctl</c> (macos/README.md): answers like the real helper, records every call (arguments and stdin). <see cref="UserEnabled"/> plays the
/// switch in System Settings.
/// </summary>
internal sealed class FakeFpctl
{
    public const string Helper = "/Applications/MatDrive.app/Contents/MacOS/matdrive-fpctl";
    public const string Url = "/Users/anna/Library/CloudStorage/MatDrive-admin@example.com";

    public ConcurrentQueue<(IReadOnlyList<string> Arguments, string? Input)> Calls { get; } = new();

    public volatile bool UserEnabled;

    public volatile bool DomainExists;

    public volatile string? FailWith;

    /// <summary>Runs while the helper is at work on a "signal".</summary>
    public volatile Action? OnSignal;

    public FileProviderControl Control() => new(Helper, Run);

    public int Count(string command) => Calls.Count(c => c.Arguments[0] == command);

    public ProcessResult Run(string file, IReadOnlyList<string> arguments, string? input)
    {
        Assert.Equal(Helper, file);
        Calls.Enqueue((arguments.ToList(), input));
        if (FailWith is { } error)
        {
            return new ProcessResult(1, $$"""{"error":"{{error}}","ok":false}""" + "\n", $"matdrive-fpctl: {error}\n");
        }

        var domain = $$"""{"disconnected":false,"displayName":"admin@example.com","id":"{{(arguments.Count > 1 ? arguments[1] : "")}}","userEnabled":{{(UserEnabled ? "true" : "false")}}{{(UserEnabled ? $",\"url\":\"{Url}\"" : "")}}}""";
        switch (arguments[0])
        {
            case "info":
                return Ok("""{"accountFile":"/Users/anna/Library/Group Containers/2U22ALD472.info.schmoldt.matdrive/account.json","appGroup":"2U22ALD472.info.schmoldt.matdrive","container":"/Users/anna/Library/Group Containers/2U22ALD472.info.schmoldt.matdrive","ok":true,"signedIn":false}""");
            case "set-account":
                return Ok("""{"accountFile":"/Users/anna/Library/Group Containers/2U22ALD472.info.schmoldt.matdrive/account.json","ok":true}""");
            case "add-domain":
                DomainExists = true;
                return Ok(domain.Insert(1, "\"ok\":true,"));
            case "list":
                return Ok(DomainExists ? $$"""{"domains":[{{domain.Replace($"\"id\":\"\"", $"\"id\":\"{DomainId}\"", StringComparison.Ordinal)}}],"ok":true}""" : """{"domains":[],"ok":true}""");
            case "signal" or "url" or "remove-domain" when !DomainExists:
                return new ProcessResult(3, $$"""{"error":"no domain {{arguments[1]}}","ok":false}""" + "\n", "");
            case "signal":
                OnSignal?.Invoke();
                return Ok($$"""{"id":"{{arguments[1]}}","ok":true}""");
            case "url":
                return Ok($$"""{"id":"{{arguments[1]}}","ok":true,"url":"{{Url}}"}""");
            case "remove-domain":
                DomainExists = false;
                return Ok($$"""{"id":"{{arguments[1]}}","ok":true}""");
            case "clear-account":
                return Ok("""{"accountFile":"/x/account.json","ok":true}""");
            default:
                return new ProcessResult(2, """{"error":"usage","ok":false}""", "");
        }
    }

    /// <summary>The domain id the app used (the account's key).</summary>
    public string DomainId => Calls.FirstOrDefault(c => c.Arguments[0] == "add-domain").Arguments?[1] ?? "";

    private static ProcessResult Ok(string json) => new(0, json + "\n", "");
}

/// <summary>
/// The macOS File Provider mode of the app with a fake <c>matdrive-fpctl</c> (never the real helper): the decision, the helper's calls and answers, the account
/// file, and the app against <see cref="FakeDriveServer"/> – no engine, the domain added, the hint while it is switched off, the wait for changes signalling
/// Finder with the activity from the feed, the sign-out removing the domain.
/// </summary>
public sealed class FileProviderTests
{
    [Fact]
    public void The_File_Provider_is_used_only_by_a_signed_Mac_app_with_the_helper()
    {
        Assert.True(FileProviderMode.Decide(isMacOS: true, helperExists: true, helperSigned: true));
        Assert.False(FileProviderMode.Decide(isMacOS: true, helperExists: true, helperSigned: false)); // ad hoc: no app group
        Assert.False(FileProviderMode.Decide(isMacOS: true, helperExists: false, helperSigned: false)); // the CI's unsigned app
        Assert.False(FileProviderMode.Decide(isMacOS: false, helperExists: true, helperSigned: true));
        Assert.Equal(Path.Combine("/Applications/MatDrive.app", "Contents", "MacOS", "matdrive-fpctl"), FileProviderControl.HelperOf("/Applications/MatDrive.app"));
        Assert.Null(FileProviderControl.HelperOf(null));
        Assert.EndsWith(Path.Combine("Library", "CloudStorage", "MatDrive-AnnaMüller"), FileProviderMode.PredictedFolder("Anna Müller"));

        using var data = new TestData();
        Assert.Null(FileProviderMode.Control()); // not a Mac app bundle here
    }

    [Fact]
    public void The_helper_is_called_with_its_commands_and_its_answers_are_read()
    {
        var fake = new FakeFpctl();
        var control = fake.Control();

        var info = control.Info();
        Assert.Equal("2U22ALD472.info.schmoldt.matdrive", info.AppGroup);
        Assert.False(info.SignedIn);

        var added = control.AddDomain("0123456789abcdef", "admin@example.com");
        Assert.Equal(new FileProviderDomain("0123456789abcdef", "admin@example.com", false, false, null), added);
        fake.UserEnabled = true;
        Assert.Equal(FakeFpctl.Url, Assert.Single(control.List()).Url);
        Assert.Equal(FakeFpctl.Url, control.Url("0123456789abcdef"));
        control.Signal("0123456789abcdef");
        Assert.Null(control.RemoveDomain("0123456789abcdef"));

        var missing = Assert.Throws<FileProviderException>(() => control.Signal("0123456789abcdef"));
        Assert.True(missing.IsNoSuchDomain);
        Assert.Contains("no domain", missing.Message);

        fake.FailWith = "this binary is signed without the app group entitlement";
        var adHoc = Assert.Throws<FileProviderException>(() => control.Info());
        Assert.Equal(1, adHoc.ExitCode);
        Assert.Contains("app group", adHoc.Message);

        Assert.Equal(["info", "add-domain 0123456789abcdef admin@example.com", "list", "url 0123456789abcdef", "signal 0123456789abcdef",
            "remove-domain 0123456789abcdef", "signal 0123456789abcdef", "info"], fake.Calls.Select(c => string.Join(' ', c.Arguments)));

        var garbage = new FileProviderControl(FakeFpctl.Helper, (_, _, _) => new ProcessResult(0, "Segmentation fault\n", ""));
        Assert.Throws<FileProviderException>(() => garbage.Info());
        var older = new FileProviderControl(FakeFpctl.Helper, (_, _, _) => new ProcessResult(0, """{"displayName":"x","id":"a","ok":true,"disconnected":false}""", ""));
        Assert.True(older.AddDomain("a", "x").UserEnabled); // macOS before 13 has no switch
    }

    [Fact]
    public void The_account_goes_to_the_helper_on_stdin_never_on_the_command_line()
    {
        var fake = new FakeFpctl();
        var matDrive = FileProviderMode.AccountFor(new AccountSettings
        {
            Kind = ServerKind.MatDrive, ServerUrl = "https://drive.example.com", UserName = "anna@example.com", DeviceName = "MacBook von Anna",
        }, "geheim-123")!;
        fake.Control().SetAccount(matDrive);
        var (arguments, input) = Assert.Single(fake.Calls);
        Assert.Equal(["set-account"], arguments);
        using (var json = JsonDocument.Parse(input!))
        {
            Assert.Equal("https://drive.example.com", json.RootElement.GetProperty("server").GetString());
            Assert.Equal("matdrive", json.RootElement.GetProperty("kind").GetString());
            Assert.Equal("anna@example.com", json.RootElement.GetProperty("email").GetString());
            Assert.Equal("geheim-123", json.RootElement.GetProperty("appPassword").GetString());
            Assert.Equal("MacBook von Anna", json.RootElement.GetProperty("deviceName").GetString());
            Assert.False(json.RootElement.TryGetProperty("token", out _));
        }

        var matCloud = FileProviderMode.AccountFor(new AccountSettings
        {
            Kind = ServerKind.MatCloud, ServerUrl = "https://matcloud.info", UserName = "anna", DeviceName = "ANNA-PC",
        }, "token-1")!;
        Assert.Equal("""{"server":"https://matcloud.info","kind":"matcloud","token":"token-1","deviceName":"ANNA-PC"}""", matCloud.ToJson());
        Assert.DoesNotContain("token-1", matCloud.ToString());
        Assert.Null(FileProviderMode.AccountFor(new AccountSettings { ServerUrl = "https://matcloud.info", UserName = "anna" }, null));
    }

    [Fact]
    public async Task On_a_signed_Mac_the_app_hands_the_files_to_Finder_and_signals_it_about_changes()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        server.AddFile("Projekte/Plan.txt", "schon da");
        var fake = new FakeFpctl();
        await SignInAsync(server, fake);
        var key = SettingsService.Get().Account.Key;

        SyncService.Start();

        // no engine on ~/MatDrive: the account for the extension, the domain, the hint while it is switched off
        Assert.Null(SyncService.Engine);
        Assert.True(SyncService.IsFileProvider);
        await WaitAsync(() => SyncService.FinderNeedsEnabling, "the domain is added, switched off");
        var (_, input) = fake.Calls.First();
        Assert.Contains(FakeDriveServer.Password, input);
        Assert.DoesNotContain(fake.Calls.SelectMany(c => c.Arguments), a => a.Contains(FakeDriveServer.Password, StringComparison.Ordinal));
        Assert.Equal(["set-account", "add-domain"], fake.Calls.Take(2).Select(c => c.Arguments[0]));
        Assert.Equal(key, fake.DomainId);
        Assert.Equal("admin@example.com", fake.Calls.ElementAt(1).Arguments[2]);
        Assert.Equal(SyncState.Error, SyncService.Status.State);
        Assert.Equal(FileProviderMode.EnableHint, SyncService.Status.Message);
        Assert.Equal(FileProviderMode.PredictedFolder("admin@example.com"), SyncService.Folder);
        Assert.False(LocalModeText.For(SettingsService.Get(), SyncService.LocalMode).ShowChoices);
        Assert.Equal(FileProviderMode.FinderDescription, LocalModeText.For(SettingsService.Get(), SyncService.LocalMode).Description);

        // switched on in System Settings: the folder Finder shows, up to date
        fake.UserEnabled = true;
        await WaitAsync(() => !SyncService.FinderNeedsEnabling && SyncService.Status.State == SyncState.UpToDate, "the switch is seen");
        Assert.Equal(FakeFpctl.Url, SyncService.Folder);
        Assert.Contains(SyncService.Activity, a => a.Message == "MatDrive ist im Finder eingeschaltet.");
        Assert.DoesNotContain(SyncService.Activity, a => a.Path == "Projekte/Plan.txt"); // the first listing is no activity

        // a change on the server: the wait says so, Finder is signalled, the activity has its path
        var signals = fake.Count("signal");
        server.AddFile("Projekte/Neu.txt", "von woanders");
        await WaitAsync(() => SyncService.Activity.Any(a => a.Path == "Projekte/Neu.txt"), "the change reaches the activity");
        await WaitAsync(() => fake.Count("signal") > signals, "Finder is signalled");
        var entry = SyncService.Activity.First(a => a.Path == "Projekte/Neu.txt");
        Assert.Equal(ActivityKind.Changed, entry.Kind);
        Assert.Contains(SyncService.RecentChanges(), a => a.Path == "Projekte/Neu.txt");
        server.Trash("Projekte/Plan.txt");
        await WaitAsync(() => SyncService.Activity.Any(a => a.Path == "Projekte/Plan.txt" && a.Kind == ActivityKind.DeletedThere), "the removal reaches the activity");

        // "Jetzt abgleichen" signals at once; pausing stops the signals
        signals = fake.Count("signal");
        SyncService.Kick();
        await WaitAsync(() => fake.Count("signal") > signals, "a kick signals");
        SyncService.Pause(TimeSpan.FromMinutes(30));
        Assert.Equal(SyncState.Paused, SyncService.Status.State);
        SyncService.Resume();
        await WaitAsync(() => SyncService.Status.State == SyncState.UpToDate, "resumed");

        // the domain removed behind MatDrive's back: added again
        fake.DomainExists = false;
        SyncService.Kick();
        await WaitAsync(() => fake.DomainExists, "the domain is added again");

        // sign-out: the domain and the account file go
        await AccountService.SignOutAsync();
        Assert.False(SyncService.IsFileProvider);
        Assert.Contains(fake.Calls, c => c.Arguments.SequenceEqual(["remove-domain", key]));
        Assert.Equal("clear-account", fake.Calls.Last().Arguments[0]);
        Assert.False(SettingsService.Get().Account.IsSignedIn);
    }

    [Fact]
    public async Task A_kick_while_Finder_is_being_signalled_is_not_lost()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        var fake = new FakeFpctl { UserEnabled = true };
        await SignInAsync(server, fake);
        SyncService.Start();
        await WaitAsync(() => SyncService.Status.State == SyncState.UpToDate, "up to date");

        // "Jetzt abgleichen" just while the change of somebody else is handed to Finder: it asks once more afterwards
        var signals = fake.Count("signal");
        var kicked = 0;
        fake.OnSignal = () =>
        {
            if (Interlocked.Exchange(ref kicked, 1) == 0)
            {
                SyncService.Kick();
            }
        };
        server.AddFile("Neu.txt", "von woanders");
        await WaitAsync(() => fake.Count("signal") >= signals + 2, "the change and the kick signal");
    }

    [Fact]
    public async Task Without_the_helper_answering_the_status_says_so_and_it_is_tried_again()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        var fake = new FakeFpctl { FailWith = "cannot add the domain: provider not found (NSFileProviderErrorDomain -2001)" };
        await SignInAsync(server, fake);
        SyncService.Start();
        await WaitAsync(() => SyncService.Status.State == SyncState.Error && SyncService.Status.Message.Contains("-2001", StringComparison.Ordinal), "the failure is shown");
        fake.FailWith = null;
        fake.UserEnabled = true;
        await WaitAsync(() => SyncService.Status.State == SyncState.UpToDate, "tried again");
        Assert.True(fake.Count("set-account") >= 2);
    }

    internal static async Task SignInAsync(FakeDriveServer server, FakeFpctl fake)
    {
        AccountService.HandlerForTests = () => server;
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "MacBook");
        FileProviderMode.ControlForTests = fake.Control;
        SetupService.Complete(SetupService.DefaultPlan()); // with the File Provider the setup only explains Finder
        SyncService.FileProviderOptionsForTests = new FileProviderSessionOptions
        {
            WaitSeconds = 1,
            EnabledRecheck = TimeSpan.FromMilliseconds(200),
            Backoff = TimeSpan.FromMilliseconds(100),
        };
    }

    internal static async Task WaitAsync(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, $"timed out: {what}");
            await Task.Delay(50);
        }
    }
}
