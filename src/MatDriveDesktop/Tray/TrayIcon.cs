using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tray;

/// <summary>
/// The icon in the notification area (Windows) or the menu bar (macOS), with MatDesktop's tray (TRAY-01 … TRAY-04): the menu in the order of every Mat tray –
/// "MatDrive 1.0.0", the state in words, "MatDrive öffnen", MatDrive's own items ("MatDrive-Ordner öffnen", "Im Browser öffnen", the last five changes – a click
/// shows the file –, "Pausieren: 30 Minuten / 2 Stunden / bis morgen" or "Fortsetzen"), "Einstellungen …", "Log-Ordner öffnen", "Update installieren …" while one
/// waits, "Beenden". The state is the icon (<see cref="TrayIcons"/>): aktuell, synchronisiert (turning), pausiert, offline, Fehler, nicht angemeldet.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly App _app;
    private readonly MatTrayMenu _menu;
    private readonly MatTray _tray;
    private readonly Bitmap _mark;
    private readonly bool _template = OperatingSystem.IsMacOS();
    private readonly DispatcherTimer _turn = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private (SyncState State, int Frame)? _drawn;
    private int _frame;
    private bool _updateAvailable;
    private int _refreshPosted;

    public TrayIcon(App app)
    {
        _app = app;
        _mark = Mark();
        _menu = new MatTrayMenu(AppInfo.ProductName, AppInfo.Version, () => _ = _app.RequestExitAsync())
        {
            Open = () => _app.ShowMainWindow(),
            Settings = () => _app.ShowMainWindow(window => window.ShowSettings()),
            LogFolder = () => Ui.OpenExternal(AppPaths.LogDirectory),
        };
        Update();
        _tray = new MatTray(app, _menu, _mark);
        _tray.MenuOpening += (_, _) => Update();
        _turn.Tick += (_, _) =>
        {
            _frame = (_frame + 1) % TrayIcons.Frames;
            ApplyIcon();
        };
        SyncService.StatusChanged += OnStatus;
        SettingsService.Changed += OnSettings;
        ApplyIcon();
    }

    /// <summary>The model of the menu (MatTray builds the menu from it).</summary>
    public MatTrayMenu Menu => _menu;

    /// <summary>The state the icon shows now.</summary>
    public static SyncState State
    {
        get
        {
            var status = SyncService.Status;
            return SyncService.IsPaused && status.State is not (SyncState.SignedOut or SyncState.SetupRequired) ? SyncState.Paused : status.State;
        }
    }

    /// <summary>The mark the tray icons are drawn from: the logo on Windows, the template image (black on transparent) on macOS.</summary>
    public static Bitmap Mark(bool? template = null) =>
        new(AssetLoader.Open(new Uri((template ?? OperatingSystem.IsMacOS()) ? "avares://MatDrive/Assets/tray-macos.png" : "avares://MatDrive/Assets/logo-64.png")));

    public void SetUpdateAvailable(bool available)
    {
        _updateAvailable = available;
        Refresh();
    }

    /// <summary>A notification of MatDrive's own (TRAY-04); a click opens the window.</summary>
    public void ShowNotification(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        MatNotification.Show(title, text, isWarning, () => _app.ShowMainWindow(navigate));

    public void Dispose()
    {
        _turn.Stop();
        SyncService.StatusChanged -= OnStatus;
        SettingsService.Changed -= OnSettings;
        _tray.Dispose();
    }

    private void OnStatus(object? sender, SyncStatus status) => PostRefresh();

    private void OnSettings(object? sender, AppSettings settings) => PostRefresh();

    /// <summary>Something changed (any thread): the menu and the icon follow, once for many changes in a row.</summary>
    private void PostRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) == 1)
        {
            return;
        }

        Ui.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            Refresh();
        });
    }

    private void Refresh()
    {
        Update();
        _tray.Refresh();
        _drawn = null; // MatTray may have drawn its own picture: ours goes on top again
        ApplyIcon();
    }

    /// <summary>The picture of the state (the arrows turn while syncing).</summary>
    private void ApplyIcon()
    {
        var state = State;
        var turning = state is SyncState.Syncing or SyncState.Starting;
        if (turning && !_turn.IsEnabled)
        {
            _turn.Start();
        }
        else if (!turning && _turn.IsEnabled)
        {
            _turn.Stop();
            _frame = 0;
        }

        var look = (state, turning ? _frame : 0);
        if (_drawn == look || Avalonia.Application.Current is not { } application || Avalonia.Controls.TrayIcon.GetIcons(application) is not { Count: > 0 } icons)
        {
            return;
        }

        icons[0].Icon = TrayIcons.Icon(_mark, state, _template, look.Item2);
        _drawn = look;
    }

    /// <summary>The model: the state, MatDrive's own items and whether an update waits.</summary>
    private void Update()
    {
        var status = SyncService.Status;
        var state = State;
        var account = AccountService.Current;
        var appOnly = SyncService.IsAppOnly && account.IsSignedIn && !SetupService.IsRequired(account);
        _menu.State = state switch
        {
            SyncState.UpToDate when appOnly => MatState.Custom(T("Nur in der App", "Only in the app"), "--mat-info", MatStateMark.None),
            SyncState.UpToDate => MatState.Custom(T("Aktuell", "Up to date"), "--mat-success", MatStateMark.None),
            SyncState.Syncing or SyncState.Starting => MatState.Custom(T("Synchronisiert …", "Syncing …"), "--mat-info", MatStateMark.Ring),
            SyncState.Paused => MatState.Custom(T("Pausiert", "Paused"), "--mat-warning", MatStateMark.Pause),
            SyncState.Offline => MatState.Custom(T("Offline", "Offline"), "--mat-warning", MatStateMark.Ring),
            SyncState.Error => MatState.Custom(T("Fehler", "Error"), "--mat-danger", MatStateMark.Cross),
            SyncState.SetupRequired => MatState.Custom(SetupService.NotCompletedMessage, "--mat-warning", MatStateMark.Ring),
            _ => MatState.Custom(T("Nicht angemeldet", "Not signed in"), "--mat-text-muted", MatStateMark.Dot),
        };
        _menu.TooltipText = state == SyncState.Paused ? SyncService.PausedMessage() : Texts.StatusLine(status);
        _menu.InstallUpdate = _updateAvailable ? () => _app.ShowMainWindow(window => window.ShowSettings(Pages.SettingsPage.UpdatesTab)) : null;
        _menu.ClearOwn();
        if (!appOnly)
        {
            // "Nur in der App" has no folder: "MatDrive öffnen" (above) opens the window, where the files are
            _menu.AddOwn(T("MatDrive-Ordner öffnen", "Open MatDrive folder"), () =>
            {
                if (!SyncService.IsFileProvider)
                {
                    Directory.CreateDirectory(SyncService.Folder); // never the File Provider's folder: macOS makes that one
                }

                Ui.OpenExternal(SyncService.Folder);
            }, enabled: account.IsSignedIn || Directory.Exists(SyncService.Folder));
        }
        if (SyncService.FinderNeedsEnabling)
        {
            _menu.AddOwn(T("MatDrive im Finder einschalten …", "Turn on MatDrive in Finder …"), () => Ui.OpenExternal(FileProviderMode.SettingsUrl));
        }

        _menu.AddOwn(T("Im Browser öffnen", "Open in browser"), () => Ui.OpenExternal(AccountService.WebAddress(AccountService.Current)), enabled: account.IsSignedIn);
        if (!account.IsSignedIn || account.IsExpired)
        {
            _menu.AddOwn(T("Anmelden …", "Sign in …"), () => _app.ShowMainWindow(window => window.ShowSettings(Pages.SettingsPage.AccountTab)));
        }

        if (SetupService.IsRequired(account))
        {
            _menu.AddOwn(T("Einrichtung fortsetzen …", "Continue setup …"), () => _app.ShowSetup());
        }

        var recent = SyncService.RecentChanges();
        if (recent.Count > 0)
        {
            _menu.AddOwnSeparator();
            foreach (var entry in recent)
            {
                var path = entry.Path;
                _menu.AddOwn($"{Short(SyncPath.Name(path), 34)} – {Texts.ActivityWord(entry.Kind)}", appOnly ? () => _app.ShowMainWindow() : () => Reveal(path));
            }
        }

        if (account.IsSignedIn && !account.IsExpired && !SetupService.IsRequired(account) && !appOnly)
        {
            _menu.AddOwnSeparator();
            if (SyncService.IsPaused)
            {
                _menu.AddOwn(T("Fortsetzen", "Resume"), SyncService.Resume);
            }
            else
            {
                _menu.AddOwn(T("Pausieren: 30 Minuten", "Pause for 30 minutes"), () => SyncService.Pause(TimeSpan.FromMinutes(30)));
                _menu.AddOwn(T("Pausieren: 2 Stunden", "Pause for 2 hours"), () => SyncService.Pause(TimeSpan.FromHours(2)));
                _menu.AddOwn(T("Pausieren: bis morgen", "Pause until tomorrow"), SyncService.PauseUntilTomorrow);
            }
        }
    }

    private static void Reveal(string path)
    {
        var full = SyncPath.Full(SyncService.Folder, path);
        if (File.Exists(full) || Directory.Exists(full))
        {
            FileSystemActions.Reveal(full);
        }
        else if (Path.GetDirectoryName(full) is { } folder && Directory.Exists(folder))
        {
            Ui.OpenExternal(folder);
        }
    }

    private static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}
