using System.Text;
using MatCloud.Contract;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Core.Sync;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MatDriveDesktop.Tests;

/// <summary>
/// Every test gets its own data folder (its own settings, its own state databases), a token store in memory, no machine policies, a handoff folder of its own and no
/// browser. Nothing a test does touches the real settings, the Keychain, the registry, the network, the system's trash or a real sync folder.
/// </summary>
internal sealed class TestData : IDisposable
{
    public TestData()
    {
        Folder = Path.Combine(Path.GetTempPath(), "matdrive-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        AppPaths.UseDirectoryForTests(Path.Combine(Folder, "data"));
        SettingsStore.Reset();
        TokenStore.UseMemoryForTests(true);
        CloudHandoff.Folder = Path.Combine(Folder, "handoff"); // never the sign-in a real MatLauncher left
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        CloudClient.HandlerForTests = null;
        AccountService.HandlerForTests = null;
        SyncService.RecycleBinForTests = new FolderRecycleBin(Path.Combine(Folder, "trash-of-the-app"));
        SyncService.SampleForSnapshots = null;
        FilesService.ExportLimitForTests = null;
        FolderCache.Clear(); // the listings of the page are kept per account: every test starts without them
        FilesOnDemand.DisabledForTests = true; // never a cloud sync root (CloudFilesTests registers one in a temp folder on purpose)
        FileProviderMode.ControlForTests = null; // never a real matdrive-fpctl (FileProviderTests use a fake)
        Registry = new FakeRegistry();
        ShellIntegration.RegistryForTests = Registry; // never the real registry: the Explorer's context menu goes into a dictionary
        ShellIntegration.ExecutableForTests = @"C:\Programme\MatDrive\MatDrive.exe";
        FinderRequests.FolderForTests = Path.Combine(Folder, "group-container", FinderRequests.FolderName);
        Ui.CopiedForTests = null;
        Ui.ClipboardFilesForTests = () => []; // never the real clipboard
        Ui.PickFilesForTests = () => [];
        Ui.PickSaveFileForTests = _ => null;
        SyncService.FileProviderOptionsForTests = null;
        Ui.OpenExternalForTests = _ => { }; // never a real browser or folder
        FileSystemActions.ForTests = (_, _) => { };
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        // the folder rules: system folders of the test's own (the temp folder lies in AppData / /var), no other cloud, never the real volume's free space
        FolderRules.SystemFoldersForTests = () => [(Path.Combine(Folder, "Windows"), false), (Path.Combine(Folder, "Users", "anna"), true)];
        FolderRules.OtherCloudFoldersForTests = () => [];
        FolderRules.FreeBytesForTests = null;
        FolderRules.PlatformForTests = _ => new OnDemandPlatform(OperatingSystem.IsWindows(), new Version(10, 0, 26100), "NTFS", IsNetworkDrive: false);
        AppInfo.Pin("1.0.0", "release", 1, "ANNA-PC");
    }

    public string Folder { get; }

    /// <summary>The registry of the test (HKCU\Software\Classes as a dictionary).</summary>
    public FakeRegistry Registry { get; }

    /// <summary>The setup after the sign-in, done as it is (the account's folder, everything, the setting of files on demand): the sync may start.</summary>
    public void FinishSetup()
    {
        var plan = SetupService.DefaultPlan();
        Assert.StartsWith(Folder, plan.Folder); // never the real ~/MatDrive
        SetupService.Complete(plan);
    }

    public void Dispose()
    {
        SyncService.StopAsync().GetAwaiter().GetResult();
        FileProviderMode.ControlForTests = null;
        ShellIntegration.RegistryForTests = null;
        ShellIntegration.ExecutableForTests = null;
        Core.Platform.Windows.ShellPackage.SystemForTests = null;
        Core.Platform.Windows.ShellPackage.PayloadForTests = null;
        Core.Platform.Windows.ShellPackage.ProgramFolderForTests = null;
        ShellIntegration.PendingRegistration?.Wait(TimeSpan.FromSeconds(5));
        ShellIntegration.PendingRegistration = null;
        FinderRequests.FolderForTests = null;
        Ui.CopiedForTests = null;
        Ui.PickFilesForTests = null;
        Ui.PickSaveFileForTests = null;
        SyncService.FileProviderOptionsForTests = null;
        SyncService.RecycleBinForTests = null;
        SyncService.SampleForSnapshots = null;
        ProcessRunner.ForTests = null;
        FolderRules.SystemFoldersForTests = null;
        FolderRules.OtherCloudFoldersForTests = null;
        FolderRules.FreeBytesForTests = null;
        FolderRules.PlatformForTests = null;
        CloudClient.HandlerForTests = null;
        AccountService.HandlerForTests = null;
        Ui.OpenExternalForTests = null;
        FileSystemActions.ForTests = null;
        AccessPolicy.UsePolicyReaderForTests(null);
        TokenStore.UseMemoryForTests(false);
        CloudHandoff.Folder = CloudHandoff.DefaultFolder();
        SettingsStore.Reset();
        AppPaths.UseDirectoryForTests(null);
        AppClock.Pin(null);
        AppInfo.Pin(null);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // a file still open by a failed test: the temp folder cleans itself
        }
    }
}

/// <summary><c>HKCU\Software\Classes</c> of a test: keys (case-insensitive) with their values.</summary>
internal sealed class FakeRegistry : Core.Platform.Windows.IClassesRegistry
{
    public Dictionary<string, Dictionary<string, string>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void SetValue(string key, string? name, string value)
    {
        if (!Keys.TryGetValue(key, out var values))
        {
            Keys[key] = values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        values[name ?? ""] = value;
    }

    public string? GetValue(string key, string? name) => Keys.TryGetValue(key, out var values) && values.TryGetValue(name ?? "", out var value) ? value : null;

    public void DeleteTree(string key)
    {
        foreach (var below in Keys.Keys.Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase) || k.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Keys.Remove(below);
        }
    }
}

/// <summary>The "system's trash" of a test: a folder (the name gets a number when it is taken).</summary>
internal sealed class FolderRecycleBin(string folder) : IRecycleBin
{
    public List<string> Recycled { get; } = [];

    public void Recycle(string fullPath)
    {
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, $"{Recycled.Count}-{Path.GetFileName(fullPath)}");
        if (Directory.Exists(fullPath))
        {
            Directory.Move(fullPath, target);
        }
        else
        {
            File.Move(fullPath, target);
        }

        Recycled.Add(fullPath);
    }
}

/// <summary>
/// A computer of a test: its own sync folder, state database and trash, an engine against the <see cref="FakeDriveServer"/> (the limits small, files stable at once).
/// Paths are relative with '/'.
/// </summary>
internal sealed class TestComputer : IAsyncDisposable
{
    private readonly string _home;

    public TestComputer(string root, string name, FakeDriveServer server, Func<IReadOnlySet<long>>? excluded = null, long simpleUploadLimit = 1024,
        Func<SyncOptions, SyncOptions>? configure = null)
    {
        Name = name;
        Server = server;
        _home = Path.Combine(root, name);
        Folder = Path.Combine(_home, "MatDrive");
        Trash = new FolderRecycleBin(Path.Combine(_home, "Papierkorb"));
        Options = new SyncOptions
        {
            StateDbFile = Path.Combine(_home, "data", "sync-test.db"),
            DeviceName = name,
            Selection = excluded is null ? () => SyncSelection.Everything : () => SyncSelection.Excluding(excluded()),
            SimpleUploadLimit = simpleUploadLimit,
            ChunkSize = 64,
            StableFor = TimeSpan.Zero,
            Debounce = TimeSpan.FromMilliseconds(100),
            WaitSeconds = 2,
            PageSize = 3,
            QuotaRecheck = TimeSpan.Zero,
        };
        Options = configure?.Invoke(Options) ?? Options;
        Engine = Create();
    }

    public string Name { get; }

    public FakeDriveServer Server { get; }

    public string Folder { get; }

    public FolderRecycleBin Trash { get; }

    public SyncOptions Options { get; }

    public SyncEngine Engine { get; private set; }

    public Task<PassResult> SyncAsync() => Engine.SyncOnceAsync(CancellationToken.None);

    /// <summary>Two passes: what the first one uploaded or moved is seen as settled by the second (the feed echoes the own changes).</summary>
    public async Task<PassResult> SyncTwiceAsync()
    {
        var first = await SyncAsync();
        var second = await SyncAsync();
        Assert.True(second.Changes == 0, $"{Name}: the second pass still changed {second.Changes} ({string.Join("; ", Engine.Problems.Select(p => $"{p.Key}: {p.Value}"))})");
        return first;
    }

    /// <summary>MatDrive ends and starts again: a new engine on the same state database and folder.</summary>
    public async Task RestartAsync()
    {
        await Engine.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Engine = Create();
    }

    public string Full(string path) => Path.Combine(Folder, path.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string path, string text, DateTime? modified = null)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(full, modified ?? DateTime.UtcNow.AddSeconds(-10 + Interlocked.Increment(ref _tick) * 0.001));
    }

    public void WriteBytes(string path, byte[] bytes)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddSeconds(-5));
    }

    public string? Read(string path) => File.Exists(Full(path)) ? File.ReadAllText(Full(path)) : null;

    public bool Exists(string path) => File.Exists(Full(path)) || Directory.Exists(Full(path));

    public void Delete(string path)
    {
        if (Directory.Exists(Full(path)))
        {
            Directory.Delete(Full(path), recursive: true);
        }
        else
        {
            File.Delete(Full(path));
        }
    }

    public void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(to))!);
        if (Directory.Exists(Full(from)))
        {
            Directory.Move(Full(from), Full(to));
        }
        else
        {
            File.Move(Full(from), Full(to));
        }
    }

    public void MkDir(string path) => Directory.CreateDirectory(Full(path));

    /// <summary>Every path in the folder (folders end with '/'), as the server's <see cref="FakeDriveServer.Paths"/>.</summary>
    public IReadOnlyList<string> Paths() =>
        Directory.Exists(Folder)
            ? Directory.EnumerateFileSystemEntries(Folder, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Folder, p).Replace('\\', '/') + (Directory.Exists(p) ? "/" : ""))
                .Order(StringComparer.Ordinal).ToList()
            : [];

    public async ValueTask DisposeAsync() => await Engine.DisposeAsync();

    private static int _tick;

    private SyncEngine Create()
    {
        var client = new DriveClient(FakeDriveServer.Url, new DriveCredentials.AppPassword(FakeDriveServer.Email, FakeDriveServer.Password), Name, Server);
        return new SyncEngine(client, new FullSyncReplica(Folder, Trash), Options);
    }
}
