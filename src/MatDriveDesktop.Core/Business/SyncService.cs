using System.Runtime.Versioning;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// The sync of the app: one <see cref="SyncEngine"/> for the signed-in account and its folder (the local side chosen by <see cref="FilesOnDemand.CreateReplica"/>:
/// placeholders on Windows, else the full sync), started and stopped with the account, paused and resumed (Pause 30 min / 2 h / bis morgen in the
/// tray: <see cref="AppSettings.PausedUntil"/>), the bandwidth limits of the settings, the answer to the mass-delete guard. The UI reads <see cref="Status"/>,
/// <see cref="Activity"/> and <see cref="RecentChanges"/> and listens to <see cref="StatusChanged"/> and <see cref="ActivityAdded"/>.
/// </summary>
public static class SyncService
{
    private static readonly object Gate = new();
    private static readonly BandwidthLimiter Upload = new(0);
    private static readonly BandwidthLimiter Download = new(0);
    private static SyncEngine? _engine;
    private static FileProviderSession? _fileProvider;
    private static AppFiles? _appFiles;
    private static Timer? _resumeTimer;
    private static Timer? _releaseTimer;
    private static bool _waitsForKeyring;
    private static int _releasing;
    private static bool _settingsHooked;

    /// <summary>Raised when the status changes (any thread).</summary>
    public static event EventHandler<SyncStatus>? StatusChanged;

    /// <summary>A new line of "Aktivität" (any thread).</summary>
    public static event EventHandler<ActivityEntry>? ActivityAdded;

    /// <summary>Tests: the trash of the system is a folder of their own.</summary>
    internal static IRecycleBin? RecycleBinForTests { get; set; }

    /// <summary>The snapshots and the UI tests: what the pages show instead of an engine.</summary>
    public static SampleView? SampleForSnapshots { get; set; }

    /// <summary>The engine of the account (null when not signed in).</summary>
    public static SyncEngine? Engine => _engine;

    public static SyncStatus Status
    {
        get
        {
            if (SampleForSnapshots is { } sample)
            {
                return sample.Status;
            }

            if (_engine is { } engine)
            {
                return engine.Status;
            }

            if (_fileProvider is { } fileProvider)
            {
                return fileProvider.Status;
            }

            if (_appFiles is { } files && IsAppOnly)
            {
                return files.Status;
            }

            var account = AccountService.Current;
            if (SetupService.IsRequired(account))
            {
                return new SyncStatus(SyncState.SetupRequired, SetupService.NotCompletedMessage);
            }

            if (_waitsForKeyring && account is { IsSignedIn: true, IsExpired: false })
            {
                return new SyncStatus(SyncState.Offline, AccountService.KeyringLocked);
            }

            return account.IsSignedIn && account.IsExpired
                ? new SyncStatus(SyncState.SignedOut, T("Anmeldung abgelaufen – bitte neu anmelden", "Sign-in expired – please sign in again"))
                : new SyncStatus(SyncState.SignedOut, T("Nicht angemeldet", "Not signed in"));
        }
    }

    /// <summary>The newest lines first.</summary>
    public static IReadOnlyList<ActivityEntry> Activity
    {
        get
        {
            if (SampleForSnapshots is { } sample)
            {
                return sample.Activity;
            }

            var sync = _engine?.Activity ?? _fileProvider?.Activity ?? [];
            var files = _appFiles?.Activity ?? [];
            return files.Count == 0 ? sync : sync.Concat(files).OrderByDescending(a => a.Time).ToList();
        }
    }

    /// <summary>"Nur in der App": no folder, nothing synced – the files are opened through <see cref="Files"/> (<see cref="AppSettings.Integration"/>).</summary>
    public static bool IsAppOnly => SettingsService.Get().Integration == IntegrationMode.AppOnly;

    /// <summary>
    /// The files of the drive in the app (open into the cache, upload, list – <see cref="AppFiles"/>): there while the account is signed in and set up, in every mode;
    /// null otherwise. The "Dateien" page uses it.
    /// </summary>
    public static AppFiles? Files => _appFiles;

    /// <summary>The last changes of files (the tray shows five).</summary>
    public static IReadOnlyList<ActivityEntry> RecentChanges(int count = 5) =>
        Activity.Where(a => a.Kind is ActivityKind.Downloaded or ActivityKind.Uploaded or ActivityKind.Created or ActivityKind.Moved or ActivityKind.DeletedHere
            or ActivityKind.DeletedThere or ActivityKind.Conflict or ActivityKind.Changed && a.Path.Length > 0).Take(count).ToList();

    /// <summary>macOS: the system's File Provider keeps the files; MatDrive only tells Finder about changes (<see cref="FileProviderSession"/>).</summary>
    public static bool IsFileProvider => _fileProvider is not null;

    /// <summary>macOS: the File Provider is switched off in System Settings – the window and the tray say how to turn it on.</summary>
    public static bool FinderNeedsEnabling => _fileProvider?.NeedsEnabling == true;

    /// <summary>How the local side keeps the files (Windows files on demand, every file here, the plain full sync) and why, when it is not what was asked for.</summary>
    public static LocalModeDecision LocalMode => FilesOnDemand.Current;

    /// <summary>The synced folder of the account (macOS with the File Provider: the folder Finder shows, <c>~/Library/CloudStorage/MatDrive-…</c>).</summary>
    public static string Folder => _fileProvider?.FolderUrl ?? AccountService.FolderOf(AccountService.Current);

    public static string StateDbFile(AccountSettings account) => Path.Combine(AppPaths.DataDirectory, $"sync-{account.Key}.db");

    /// <summary>Paused (never "Nur in der App": there is nothing to pause – what is saved in the app goes up at once).</summary>
    public static bool IsPaused => SettingsService.Get() is { Integration: not IntegrationMode.AppOnly, PausedUntil: { } until } && until > DateTimeOffset.Now;

    /// <summary>Starts the engine of the signed-in account (nothing when there is none or its secret is gone) – or, "Nur in der App", only the cache of opened files.</summary>
    public static void Start()
    {
        HookSettings();
        var settings = SettingsService.Get();
        var account = settings.Account;
        if (!account.IsSignedIn || account.IsExpired || SetupService.IsRequired(account))
        {
            // nothing is synced before the setup is done (the folder and the selection are chosen there)
            if (!account.IsSignedIn)
            {
                ShellIntegration.Unregister();
            }

            Raise(Status);
            return;
        }

        if (OperatingSystem.IsLinux() && AccountService.IsLocked(account))
        {
            StartWhenKeyringIsOpen();
            return;
        }

        lock (Gate)
        {
            if (_engine is not null || _fileProvider is not null || _appFiles is not null)
            {
                return;
            }

            if (AccountService.CreateClient(account) is not { } client)
            {
                Log.Warning("The secret of the account is gone: signed out");
                return;
            }

            StartAppFiles(account, settings);
            if (settings.Integration == IntegrationMode.AppOnly)
            {
                client.Dispose();
                ShellIntegration.Unregister();
                Log.Info("Only in the app: no folder is synced");
                Raise(Status);
                return;
            }

            if (settings.Integration == IntegrationMode.Integrated && FileProviderMode.Control() is { } control)
            {
                ShellIntegration.Unregister();
                StartFileProvider(account, client, control, settings);
                return;
            }

            ApplyLimits(settings);
            client.UploadLimit = Upload;
            client.DownloadLimit = Download;
            var choice = FilesOnDemand.CreateReplica(account, settings, client, RecycleBin());
            if (choice.ResetState)
            {
                Log.Info("Files that were only online were removed with the cloud folder: the state database starts from scratch");
                DeleteStateDb(account);
            }

            var replica = choice.Replica;
            var engine = new SyncEngine(client, replica, new SyncOptions
            {
                StateDbFile = StateDbFile(account),
                DeviceName = account.DeviceName.Length > 0 ? account.DeviceName : AppInfo.MachineName,
                Selection = () => SettingsService.Get().Account.Selection,
                IncludeFolder = SettingsService.IncludeFolder,
            });
            engine.StatusChanged += (_, status) =>
            {
                Raise(status);
                if (status.State == SyncState.UpToDate && FilesOnDemand.ReleasePending)
                {
                    CheckReleasePending();
                }
            };
            engine.ActivityAdded += (_, entry) => ActivityAdded?.Invoke(null, entry);
            engine.SignedOut += (_, _) =>
            {
                AccountService.MarkExpired();
                _ = StopAsync();
            };
            _engine = engine;
            engine.SetPaused(IsPaused);
            engine.Start();
            ScheduleResume(settings.PausedUntil);
            if (FilesOnDemand.ReleasePending)
            {
                _releaseTimer = new Timer(_ => CheckReleasePending(), null, ReleaseCheckInterval, ReleaseCheckInterval);
            }

            // Windows "Im Explorer": Freigeben, Link kopieren, Versionen and Im Browser öffnen in the Explorer's context menu of the folder
            ShellIntegration.Apply(ShellIntegration.ShouldRegister(OperatingSystem.IsWindows(), settings.Integration, engineRuns: true) ? replica.Root : null);
            Log.Info($"Sync started in {replica.Root}");
        }
    }

    /// <summary>The desktop asks for the password of its keyring; the window goes on meanwhile, and the sync starts by itself when that is open.</summary>
    [SupportedOSPlatform("linux")]
    private static void StartWhenKeyringIsOpen()
    {
        lock (Gate)
        {
            if (_waitsForKeyring)
            {
                return;
            }

            _waitsForKeyring = true;
        }

        Log.Info("The keyring is closed: the sync starts when it is open");
        Raise(Status);
        _ = Task.Run(async () =>
        {
            if (!await LinuxApp.WaitForKeyringAsync(CancellationToken.None))
            {
                await Task.Delay(TimeSpan.FromSeconds(5)); // opened just now
            }

            _waitsForKeyring = false;
            Start();
        });
    }

    /// <summary>How often the switch to a plain folder looks whether every file that was only online is here now.</summary>
    internal static TimeSpan ReleaseCheckInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The cache of files opened in the app, for the account (every mode; "Nur in der App" its state is the state of MatDrive). Called under <see cref="Gate"/>.</summary>
    private static void StartAppFiles(AccountSettings account, AppSettings settings)
    {
        if (AccountService.CreateClient(account) is not { } client)
        {
            return;
        }

        var files = new AppFiles(client, (AppFilesOptionsForTests ?? (o => o))(new AppFilesOptions
        {
            CacheFolder = CacheFolder(account),
            DeviceName = account.DeviceName.Length > 0 ? account.DeviceName : AppInfo.MachineName,
            MaxCacheBytes = () => SettingsService.Get().AppCacheLimitMegabytes * (1L << 20),
        }));
        files.StatusChanged += (_, status) =>
        {
            if (IsAppOnly)
            {
                Raise(status);
            }
        };
        files.ActivityAdded += (_, entry) => ActivityAdded?.Invoke(null, entry);
        files.SignedOut += (_, _) =>
        {
            AccountService.MarkExpired();
            _ = StopAsync();
        };
        _appFiles = files;
        files.Start();
    }

    /// <summary>Tests: short waits for the cache of opened files.</summary>
    internal static Func<AppFilesOptions, AppFilesOptions>? AppFilesOptionsForTests { get; set; }

    /// <summary>The cache of an account: <c>&lt;data&gt;/cache/&lt;account key&gt;</c>.</summary>
    public static string CacheFolder(AccountSettings account) => Path.Combine(AppPaths.CacheDirectory, account.Key);

    /// <summary>The system's trash (tests: a folder of their own).</summary>
    internal static IRecycleBin RecycleBin() => RecycleBinForTests ?? new Platform.SystemRecycleBin();

    /// <summary>The state database of an account goes (it is a cache: the next start compares both sides from scratch and adopts equal files). The engine is stopped.</summary>
    internal static void DeleteStateDb(AccountSettings account)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { "", "-wal", "-shm" }.Select(suffix => StateDbFile(account) + suffix))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"{file} could not be deleted: {exception.Message}");
            }
        }
    }

    /// <summary>"Normaler Ordner" waits for the files that were only online: when none is left, the sync starts again and the cloud folder is released.</summary>
    private static void CheckReleasePending()
    {
        if (!FilesOnDemand.ReleasePending || _engine is not { } engine || Interlocked.Exchange(ref _releasing, 1) == 1)
        {
            return;
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && PlaceholderReplica.CountOnlineOnly(engine.Root).Files > 0)
        {
            Interlocked.Exchange(ref _releasing, 0);
            return;
        }

        Log.Info("Every file that was only online is here: the cloud folder becomes a plain folder");
        _ = Task.Run(async () =>
        {
            try
            {
                await RestartAsync();
            }
            finally
            {
                Interlocked.Exchange(ref _releasing, 0);
            }
        });
    }

    /// <summary>
    /// macOS with the File Provider: no engine on ~/MatDrive – the account goes to the extension, the domain is added, and the wait for changes tells Finder
    /// (<see cref="FileProviderSession"/>). Called under <see cref="Gate"/>.
    /// </summary>
    private static void StartFileProvider(AccountSettings account, DriveClient client, Platform.Mac.FileProviderControl control, AppSettings settings)
    {
        if (FileProviderMode.AccountFor(account, AccountService.SecretOf(account)) is not { } fileProviderAccount)
        {
            Log.Warning("The secret of the account is gone: signed out");
            return;
        }

        var session = new FileProviderSession(client, control, fileProviderAccount, account.Key, account.UserName, FileProviderOptionsForTests);
        session.StatusChanged += (_, status) => Raise(status);
        session.ActivityAdded += (_, entry) => ActivityAdded?.Invoke(null, entry);
        session.SignedOut += (_, _) =>
        {
            AccountService.MarkExpired();
            _ = StopAsync();
        };
        _fileProvider = session;
        session.SetPaused(IsPaused);
        session.Start();
        ScheduleResume(settings.PausedUntil);
        Log.Info($"File Provider started for {account.ServerUrl}");
    }

    /// <summary>Tests: short waits for the File Provider session.</summary>
    internal static FileProviderSessionOptions? FileProviderOptionsForTests { get; set; }

    public static async Task StopAsync()
    {
        SyncEngine? engine;
        FileProviderSession? fileProvider;
        AppFiles? files;
        lock (Gate)
        {
            engine = _engine;
            _engine = null;
            fileProvider = _fileProvider;
            _fileProvider = null;
            files = _appFiles;
            _appFiles = null;
            _releaseTimer?.Dispose();
            _releaseTimer = null;
        }

        if (files is not null)
        {
            await files.DisposeAsync().ConfigureAwait(false);
        }

        if (engine is not null)
        {
            await engine.DisposeAsync().ConfigureAwait(false);
            Log.Info("Sync stopped");
        }

        if (fileProvider is not null)
        {
            await fileProvider.DisposeAsync().ConfigureAwait(false);
            Log.Info("File Provider session stopped");
        }

        Raise(Status);
    }

    /// <summary>Stops and starts again (another folder, another account).</summary>
    public static async Task RestartAsync()
    {
        await StopAsync();
        Start();
    }

    /// <summary>A pass now ("Jetzt abgleichen", the network is back).</summary>
    public static void Kick()
    {
        _engine?.Kick();
        _fileProvider?.Kick();
        _appFiles?.Kick();
    }

    /// <summary>Pauses for a while (null: until "Fortsetzen"). With the File Provider: Finder is no longer told about changes of the server meanwhile.</summary>
    public static void Pause(TimeSpan? duration)
    {
        var until = duration is { } span ? DateTimeOffset.Now + span : DateTimeOffset.MaxValue;
        SettingsService.SetPausedUntil(until);
        _engine?.SetPaused(true);
        _fileProvider?.SetPaused(true);
        ScheduleResume(until);
    }

    /// <summary>Pauses until tomorrow morning (06:00).</summary>
    public static void PauseUntilTomorrow()
    {
        var tomorrow = DateTime.Today.AddDays(1).AddHours(6);
        Pause(tomorrow - DateTime.Now);
    }

    public static void Resume()
    {
        SettingsService.SetPausedUntil(null);
        _resumeTimer?.Dispose();
        _resumeTimer = null;
        _engine?.SetPaused(false);
        _fileProvider?.SetPaused(false);
    }

    /// <summary>The answer to the mass-delete guard (true: delete; false: restore).</summary>
    public static void AnswerMassDelete(bool delete) => _engine?.AnswerMassDelete(delete);

    /// <summary>
    /// Where these items are on this computer ("Dateien"): the engine of the folder modes knows it; "Nur in der App", macOS' File Provider and without an engine
    /// every item is <see cref="LocalPresence.NotHere"/>. The sample of the snapshots: Fotos/Archiv not selected, the rest here.
    /// </summary>
    public static IReadOnlyDictionary<long, LocalState> LocalStates(IReadOnlyCollection<long> ids)
    {
        if (SampleForSnapshots is { Drive: not null } && !IsAppOnly)
        {
            return ids.ToDictionary(id => id, id => new LocalState(SampleDrive.Presence(id)));
        }

        if (_engine is { } engine && !IsAppOnly)
        {
            try
            {
                return engine.LocalStates(ids);
            }
            catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException)
            {
                Log.Info($"Where the items are is not known: {exception.Message}");
            }
        }

        return ids.ToDictionary(id => id, _ => new LocalState(LocalPresence.NotHere));
    }

    /// <summary>
    /// The item of the synced folder at <paramref name="fullPath"/> (the Explorer's context menu: "Freigeben …" of a file there) from the engine's state database; null
    /// when it is outside the folder, the folder itself, not synced yet, or no engine runs.
    /// </summary>
    public static LocalItem? ItemAt(string fullPath)
    {
        if (_engine is not { } engine || string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        try
        {
            return engine.ItemAt(fullPath);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or ArgumentException or IOException)
        {
            Log.Info($"No item at the path: {exception.Message}");
            return null;
        }
    }

    /// <summary>The folders of the server as the engine's mirror knows them.</summary>
    public static IReadOnlyList<RemoteFolder> RemoteFolders() => SampleForSnapshots?.Folders ?? _engine?.RemoteFolders() ?? [];

    /// <summary>
    /// Where the tree of "Auswahl" and of the setup gets its folders: the server, folder by folder (works before the engine ever ran), or the sample of the snapshots.
    /// Null when not signed in. The caller disposes it.
    /// </summary>
    public static IFolderSource? FolderSource()
    {
        if (SampleForSnapshots is { } sample)
        {
            return new ListFolderSource(sample.Folders);
        }

        return AccountService.CreateClient(AccountService.Current) is { } client ? new ServerFolderSource(client) : null;
    }

    /// <summary>The sizes of the folders from the engine's mirror (null before the engine listed the server; the sample's in the snapshots).</summary>
    public static FolderSizes? FolderSizes()
    {
        if (SampleForSnapshots is { } sample)
        {
            return sample.Sizes;
        }

        var mirror = _engine?.RemoteMirror();
        return mirror is { Count: > 0 } ? Business.FolderSizes.From(mirror) : null;
    }

    /// <summary>The sizes of the folders: the engine's mirror when there is one, else one listing of the server (the setup, before anything synced).</summary>
    public static async Task<FolderSizes?> FolderSizesAsync(CancellationToken ct)
    {
        if (FolderSizes() is { } known)
        {
            return known;
        }

        if (SampleForSnapshots is not null || AccountService.CreateClient(AccountService.Current) is not { } client)
        {
            return null;
        }

        using (client)
        {
            return await Business.FolderSizes.ScanAsync(client, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Files in these folders that changed or are new here and are not uploaded yet (the question before deselecting them); empty without an engine.</summary>
    public static IReadOnlyList<string> UnsyncedLocalFiles(IEnumerable<long> folderIds) => _engine?.UnsyncedLocalFiles(folderIds) ?? [];

    /// <summary>Files in folders a new selection no longer has that changed or are new here (the question of Auswahl before it saves); empty without an engine.</summary>
    public static IReadOnlyList<string> UnsyncedLocalFiles(SyncSelection next) => _engine?.UnsyncedLocalFiles(next) ?? [];

    /// <summary>Every file of the folder that changed or is new here and is not uploaded yet (before the folder is given up); empty without an engine.</summary>
    public static IReadOnlyList<string> UnsyncedLocalFiles() => _engine?.UnsyncedLocalFiles() ?? [];

    /// <summary>
    /// Einstellungen › Einbindung "Ändern …": another folder (empty or new, <see cref="SettingsService.SetFolder"/>). The sync stops, the state database starts from
    /// scratch (the base of the old folder means nothing in the new one – else its files would look deleted here), the sync starts in the new folder; the old one
    /// stays as it is (a cloud folder becomes a plain folder).
    /// </summary>
    public static async Task ChangeFolderAsync(string folder)
    {
        var before = AccountService.Current;
        var saved = SettingsService.SetFolder(folder);
        if (string.Equals(AccountService.FolderOf(before), AccountService.FolderOf(saved.Account), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await StopAsync();
        DeleteStateDb(saved.Account);
        Start();
    }

    private static void ScheduleResume(DateTimeOffset? until)
    {
        _resumeTimer?.Dispose();
        _resumeTimer = null;
        if (until is not { } moment || moment == DateTimeOffset.MaxValue)
        {
            return;
        }

        var due = moment - DateTimeOffset.Now;
        if (due <= TimeSpan.Zero)
        {
            Resume();
            return;
        }

        _resumeTimer = new Timer(_ => Resume(), null, due > TimeSpan.FromDays(40) ? TimeSpan.FromDays(40) : due, Timeout.InfiniteTimeSpan);
    }

    private static void HookSettings()
    {
        lock (Gate)
        {
            if (_settingsHooked)
            {
                return;
            }

            _settingsHooked = true;
        }

        SettingsService.Changed += (_, settings) =>
        {
            ApplyLimits(settings);
            _engine?.Kick();
        };
    }

    private static void ApplyLimits(AppSettings settings)
    {
        Upload.BytesPerSecond = settings.UploadLimitKilobytes * 1024L;
        Download.BytesPerSecond = settings.DownloadLimitKilobytes * 1024L;
    }

    private static void Raise(SyncStatus status)
    {
        if (status.State != SyncState.Paused && IsPaused && (_engine is not null || _fileProvider is not null))
        {
            status = status with { State = SyncState.Paused, Message = PausedMessage() };
        }

        StatusChanged?.Invoke(null, status);
    }

    /// <summary>"Pausiert bis 14:30" / "Pausiert bis morgen 06:00" / "Pausiert".</summary>
    public static string PausedMessage()
    {
        if (SettingsService.Get().PausedUntil is not { } until || until == DateTimeOffset.MaxValue)
        {
            return T("Pausiert", "Paused");
        }

        var local = until.ToLocalTime();
        return local.Date == DateTime.Today ? F("Pausiert bis {0:t}", "Paused until {0:t}", local) : F("Pausiert bis morgen {0:t}", "Paused until tomorrow {0:t}", local);
    }
}
