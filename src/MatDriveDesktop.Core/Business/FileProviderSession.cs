using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Platform.Mac;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>The timing of a <see cref="FileProviderSession"/> (tests make it short).</summary>
public sealed record FileProviderSessionOptions
{
    /// <summary>The wait for changes (seconds).</summary>
    public int WaitSeconds { get; init; } = DriveRoutes.WaitSeconds;

    /// <summary>While the File Provider is switched off in System Settings: how often it is asked again.</summary>
    public TimeSpan EnabledRecheck { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the space of the account is asked.</summary>
    public TimeSpan QuotaInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>After a failure (offline, the helper): the first wait before trying again.</summary>
    public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// macOS with the File Provider (docs/DESIGN.md "macOS: File Provider"): the system keeps the files (the extension speaks the drive API itself); the app only
/// writes the account (<c>matdrive-fpctl set-account</c>), adds the domain (<c>add-domain &lt;account&gt; &lt;user&gt;</c>), keeps the wait for changes open and
/// calls <c>signal</c> when it says <c>changed</c>, so Finder shows a change within seconds. The changes of the feed are its "Aktivität" (with their paths from the
/// listing at the start), the space of the account its status. When the person has not switched the provider on yet (macOS 15+: <c>userEnabled: false</c>) the
/// status says how (<see cref="FileProviderMode.EnableHint"/>) and the domain is asked again until it is on.
/// </summary>
public sealed class FileProviderSession : IAsyncDisposable
{
    private const int ActivityKept = 500;

    private readonly DriveClient _client;
    private readonly FileProviderControl _control;
    private readonly FileProviderAccount _account;
    private readonly string _domainId;
    private readonly string _displayName;
    private readonly FileProviderSessionOptions _options;
    private readonly object _gate = new();
    private readonly List<ActivityEntry> _activity = [];
    private readonly Dictionary<long, (long? Parent, string Name, bool IsFolder)> _tree = [];
    private CancellationTokenSource? _stop;
    private CancellationTokenSource? _wake;
    private Task? _loop;
    private string? _cursor;
    private bool _kicked;
    private bool _paused;
    private bool _domainReady;
    private bool? _feedSupported;
    private DriveQuota? _quota;
    private DateTimeOffset _quotaAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastSync;

    public FileProviderSession(DriveClient client, FileProviderControl control, FileProviderAccount account, string domainId, string displayName,
        FileProviderSessionOptions? options = null)
    {
        _client = client;
        _control = control;
        _account = account;
        _domainId = domainId;
        _displayName = displayName;
        _options = options ?? new FileProviderSessionOptions();
        FolderUrl = FileProviderMode.PredictedFolder(displayName);
    }

    public event EventHandler<SyncStatus>? StatusChanged;

    public event EventHandler<ActivityEntry>? ActivityAdded;

    /// <summary>A fresh request confirmed the 401: the sign-in expired.</summary>
    public event EventHandler? SignedOut;

    public SyncStatus Status { get; private set; } = new(SyncState.Starting, T("Startet …", "Starting …"));

    /// <summary>The folder Finder shows (<c>~/Library/CloudStorage/MatDrive-…</c>; predicted until the helper names it).</summary>
    public string FolderUrl { get; private set; }

    /// <summary>The provider is switched off in System Settings: the person has to turn it on.</summary>
    public bool NeedsEnabling { get; private set; }

    public string DomainId => _domainId;

    /// <summary>The newest lines first.</summary>
    public IReadOnlyList<ActivityEntry> Activity
    {
        get
        {
            lock (_gate)
            {
                return _activity.AsEnumerable().Reverse().ToList();
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(token), token);
        }
    }

    /// <summary>"Jetzt abgleichen", the network is back: the domain is asked again and Finder told to look. While a round is at work the next one does it.</summary>
    public void Kick()
    {
        CancellationTokenSource? wake;
        lock (_gate)
        {
            _kicked = true;
            wake = _wake;
        }

        try
        {
            wake?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // the round has just ended
        }
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (paused)
        {
            SetStatus(new SyncStatus(SyncState.Paused, T("Pausiert", "Paused")) { LastSync = _lastSync, UsedBytes = _quota?.UsedBytes, QuotaBytes = _quota?.QuotaBytes });
        }

        Kick();
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? stop;
        lock (_gate)
        {
            stop = _stop;
            _stop = null;
        }

        if (stop is null)
        {
            return;
        }

        // without the caller's thread: a caller may block it waiting for the stop (the UI thread at exit)
        await stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
            }
        }

        stop.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    // ---- the loop ----

    private async Task RunAsync(CancellationToken stop)
    {
        var backoff = _options.Backoff;
        while (!stop.IsCancellationRequested)
        {
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(stop);
            lock (_gate)
            {
                _wake = wake;
                if (_kicked)
                {
                    wake.Cancel(); // while the round before was at work: this one does not wait
                }
            }

            try
            {
                if (!_domainReady)
                {
                    SetUpDomain();
                }
                else if (NeedsEnabling)
                {
                    RefreshDomain();
                }

                if (_paused)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, wake.Token);
                    continue;
                }

                await CheckQuotaAsync(stop);
                if (_cursor is null && _feedSupported != false)
                {
                    await PullAsync(initial: true, stop);
                    Signal();
                }

                if (_feedSupported == false)
                {
                    // a server without the feed: the extension has no working set to signal – nothing to do but the status
                    await Task.Delay(NeedsEnabling ? _options.EnabledRecheck : TimeSpan.FromMinutes(5), wake.Token);
                    continue;
                }

                var seconds = NeedsEnabling ? (int)Math.Max(1, Math.Min(_options.WaitSeconds, _options.EnabledRecheck.TotalSeconds)) : _options.WaitSeconds;
                var answer = await _client.WaitForChangesAsync(_cursor, Math.Clamp(seconds, 1, DriveRoutes.MaxWaitSeconds), wake.Token);
                if (answer.Changed)
                {
                    await PullAsync(initial: false, stop);
                    Signal();
                }

                backoff = _options.Backoff;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // woken: "Jetzt abgleichen", pause / resume – look at the server and tell Finder
                lock (_gate)
                {
                    _kicked = false;
                }

                if (!_paused && _domainReady && !stop.IsCancellationRequested)
                {
                    await TryAsync(async () =>
                    {
                        if (_feedSupported != false && _cursor is not null)
                        {
                            await PullAsync(initial: false, stop);
                        }

                        Signal();
                    }, stop);
                }
            }
            catch (DriveApiException exception) when (exception.IsUnauthorized)
            {
                if (await ConfirmSignedOutAsync(stop))
                {
                    return;
                }
            }
            catch (DriveApiException exception) when (exception.IsNotFound && _feedSupported != true)
            {
                _feedSupported = false;
                Log.Info("The server has no change feed: Finder lists the folders itself, without pushed changes");
                UpToDate();
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or TimeoutException or DriveApiException
                                                  or System.Text.Json.JsonException)
            {
                SetStatus(new SyncStatus(SyncState.Offline, T("Offline – der Server ist nicht erreichbar", "Offline – the server can’t be reached")) { LastSync = _lastSync });
                Log.Warning($"File Provider: the wait for changes failed ({exception.Message}); again in {backoff.TotalSeconds:0} s");
                await Delay(backoff, stop);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
            catch (FileProviderException exception)
            {
                if (exception.IsNoSuchDomain)
                {
                    _domainReady = false; // removed meanwhile (the person, a reinstall): added again
                }

                SetStatus(new SyncStatus(SyncState.Error, F("Der Datei-Anbieter antwortet nicht: {0}", "The file provider doesn’t answer: {0}", exception.Message)) { LastSync = _lastSync });
                Log.Warning($"File Provider: {exception.Message}");
                await Delay(backoff, stop);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
            finally
            {
                lock (_gate)
                {
                    _wake = null;
                }
            }
        }
    }

    /// <summary>The account for the extension, then the domain (Finder's "Orte").</summary>
    private void SetUpDomain()
    {
        _control.SetAccount(_account);
        var domain = _control.AddDomain(_domainId, _displayName);
        _domainReady = true;
        Apply(domain);
        Log.Info($"File Provider domain {_domainId} added ({(domain.UserEnabled ? "on" : "switched off in System Settings")}), folder {FolderUrl}");
    }

    private void RefreshDomain()
    {
        if (_control.List().FirstOrDefault(d => d.Id == _domainId) is { } domain)
        {
            Apply(domain);
        }
        else
        {
            _domainReady = false;
        }
    }

    private void Apply(FileProviderDomain domain)
    {
        var wasOff = NeedsEnabling;
        NeedsEnabling = !domain.UserEnabled;
        if (domain.Url is { Length: > 0 } url)
        {
            FolderUrl = url;
        }
        else if (domain.UserEnabled && TryUrl() is { Length: > 0 } asked)
        {
            FolderUrl = asked;
        }

        if (NeedsEnabling)
        {
            SetStatus(new SyncStatus(SyncState.Error, FileProviderMode.EnableHint) { LastSync = _lastSync, UsedBytes = _quota?.UsedBytes, QuotaBytes = _quota?.QuotaBytes });
        }
        else if (wasOff || Status.State is SyncState.Starting or SyncState.Error or SyncState.Offline)
        {
            if (wasOff)
            {
                AddActivity(ActivityKind.Info, "", T("MatDrive ist im Finder eingeschaltet.", "MatDrive is turned on in the Finder."));
            }

            UpToDate();
        }
    }

    private string? TryUrl()
    {
        try
        {
            return _control.Url(_domainId);
        }
        catch (FileProviderException)
        {
            return null;
        }
    }

    private void Signal()
    {
        if (!_domainReady)
        {
            return;
        }

        try
        {
            _control.Signal(_domainId);
        }
        catch (FileProviderException exception) when (exception.IsNoSuchDomain)
        {
            SetUpDomain();
            _control.Signal(_domainId);
        }

        _lastSync = DateTimeOffset.Now;
        if (!NeedsEnabling)
        {
            UpToDate();
        }
    }

    /// <summary>The feed from the cursor to its end: the cursor for the wait, the paths of the items, and (after the first listing) the activity.</summary>
    private async Task PullAsync(bool initial, CancellationToken ct)
    {
        var cursor = initial ? null : _cursor;
        var silent = initial;
        while (true)
        {
            var page = await _client.GetChangesAsync(cursor, DriveRoutes.MaxChangesPage, ct);
            _feedSupported = true;
            if (page.Reset)
            {
                lock (_gate)
                {
                    _tree.Clear();
                }

                cursor = null;
                silent = true;
                continue;
            }

            foreach (var change in page.Changes)
            {
                Note(change, silent);
            }

            cursor = page.Cursor;
            if (!page.HasMore)
            {
                break;
            }
        }

        _cursor = cursor;
    }

    private void Note(DriveChange change, bool silent)
    {
        string? path;
        if (change.Removed || change.Item is null || change.Item.IsTrashed)
        {
            lock (_gate)
            {
                path = _tree.ContainsKey(change.Id) ? PathOf(change.Id) : null;
                _tree.Remove(change.Id);
            }

            if (!silent && path is not null)
            {
                AddActivity(ActivityKind.DeletedThere, path, T("Entfernt – im Papierkorb des Servers", "Removed – in the server’s trash"));
            }

            return;
        }

        var item = change.Item;
        bool known;
        bool sameFolder;
        lock (_gate)
        {
            known = _tree.TryGetValue(item.Id, out var before);
            sameFolder = known && before.Parent == item.ParentId && before.Name == item.Name;
            _tree[item.Id] = (item.ParentId, item.Name, item.Kind == DriveItemKind.Folder);
            path = PathOf(item.Id);
        }

        if (silent || (item.Kind == DriveItemKind.Folder && known && sameFolder))
        {
            return;
        }

        if (known && !sameFolder)
        {
            AddActivity(ActivityKind.Moved, path, T("Verschoben oder umbenannt", "Moved or renamed"));
            return;
        }

        var fromHere = string.Equals(item.ModifiedBy, _account.DeviceName, StringComparison.OrdinalIgnoreCase);
        if (item.Kind == DriveItemKind.Folder)
        {
            AddActivity(fromHere ? ActivityKind.Created : ActivityKind.Changed, path, T("Neuer Ordner", "New folder"));
        }
        else if (fromHere)
        {
            AddActivity(known ? ActivityKind.Uploaded : ActivityKind.Created, path, F("Aus dem Finder hochgeladen ({0})", "Uploaded from the Finder ({0})", Ui(item.Size)));
        }
        else
        {
            AddActivity(ActivityKind.Changed, path,
                F("{0}{1} ({2}) – der Finder lädt es beim Öffnen", "{0}{1} ({2}) – the Finder downloads it when it’s opened",
                    known ? T("Geändert", "Changed") : T("Neu", "New"), item.ModifiedBy is { Length: > 0 } by ? F(" von {0}", " by {0}", by) : "", Ui(item.Size)));
        }
    }

    /// <summary>The path of an item from the listing ('/', the top of My Drive is the root); an unknown parent leaves the name alone.</summary>
    private string PathOf(long id)
    {
        var names = new List<string>();
        var seen = new HashSet<long>();
        for (long? current = id; current is { } at && seen.Add(at) && _tree.TryGetValue(at, out var node); current = node.Parent)
        {
            names.Add(node.Name);
        }

        names.Reverse();
        return SyncPath.Normalize(string.Join('/', names));
    }

    private async Task CheckQuotaAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _quotaAt < _options.QuotaInterval)
        {
            return;
        }

        try
        {
            _quota = await _client.GetQuotaAsync(ct);
            _quotaAt = DateTimeOffset.UtcNow;
        }
        catch (DriveApiException exception) when (!exception.IsUnauthorized)
        {
            _quotaAt = DateTimeOffset.UtcNow; // a server without the quota route
        }
    }

    private async Task<bool> ConfirmSignedOutAsync(CancellationToken stop)
    {
        try
        {
            await _client.GetQuotaAsync(stop);
            return false;
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            SetStatus(new SyncStatus(SyncState.SignedOut, T("Anmeldung abgelaufen – bitte neu anmelden", "Sign-in expired – please sign in again")));
            AddActivity(ActivityKind.Error, "", T("Die Anmeldung ist abgelaufen.", "Your sign-in has expired."));
            SignedOut?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or DriveApiException)
        {
            return false;
        }
    }

    private async Task TryAsync(Func<Task> work, CancellationToken stop)
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (!stop.IsCancellationRequested && exception is HttpRequestException or TaskCanceledException or DriveApiException
                                              or FileProviderException or System.Text.Json.JsonException)
        {
            Log.Warning($"File Provider: {exception.Message}");
        }
    }

    private void UpToDate()
    {
        if (_paused)
        {
            return;
        }

        SetStatus(new SyncStatus(SyncState.UpToDate, T("Aktuell – der Finder gleicht ab", "Up to date – the Finder syncs"))
        {
            LastSync = _lastSync,
            UsedBytes = _quota?.UsedBytes,
            QuotaBytes = _quota?.QuotaBytes,
            HasNoFeed = _feedSupported == false,
        });
    }

    private void SetStatus(SyncStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, status);
    }

    private void AddActivity(ActivityKind kind, string path, string message)
    {
        var entry = new ActivityEntry(DateTimeOffset.Now, kind, path, message);
        lock (_gate)
        {
            _activity.Add(entry);
            if (_activity.Count > ActivityKept)
            {
                _activity.RemoveRange(0, _activity.Count - ActivityKept);
            }
        }

        ActivityAdded?.Invoke(this, entry);
    }

    private static string Ui(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    private static async Task Delay(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
