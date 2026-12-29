using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MatDesktop;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;
using TrayIcon = MatDriveDesktop.Tray.TrayIcon;

namespace MatDriveDesktop;

/// <summary>
/// Start-up and end of MatDrive: the sync of the account (SyncService), the tray, notifications.
///  - Windows: the published MatDrive.exe is also its setup (RunSetupIfRequested).
///  - The look is MatDesktop's theme with MatDrive's accent (DESK-02).
///  - One instance per user and data folder (MatSingleInstance, DESK-05): a second start opens the window of the first one.
///  - Tray-first: "--autostart" (sign-in) and "--tray" (after the setup or an update) start hidden in the tray / menu bar – except the very first start (the window
///    opens once for the sign-in, AppSettings.WindowShownOnce) and after an update asked for in the window (UpdateService.TakeShowWindowAfterUpdate).
///  - "Anwendung ins Tray minimieren" off (TrayBehavior): no tray icon, closing the window ends MatDrive, every start shows the window.
/// </summary>
public partial class App : Application
{
    public const string TrayArgument = "--tray";

    /// <summary>MatDrive's accent (IDENT-01, MatDrive's violet): MatDesktop derives every accent token of light and dark from it.</summary>
    public const string Accent = "#8e24aa";

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MatSingleInstance? _instance;
    private TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _isExiting;
    private SyncState _lastState = SyncState.Starting;
    private DispatcherTimer? _finderRequests;

    /// <summary>The program file; the autostart entry points to it.</summary>
    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MatDrive");

    public static App Instance => (App)Current!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // German or English (the system, or the setting Language): MatDesktop's texts, the windows and the core library follow this one choice.
        ApplyLanguage(LanguageForTests ?? SettingsService.Get().Language);
        // the icon of every window (MatWindow.DefaultIcon): the main window, the dialogs, the setup
        MatTheme.Install(this, new MatThemeOptions(Accent) { Icon = Ui.AppIcon });
        // the menu of the program on macOS: Über MatDrive = Info, Einstellungen … = the settings page, beenden (⌘Q) = the same end as the tray's "Beenden"
        MatAppMenu.Install(this, "MatDrive",
            about: () => ShowMainWindow(window => window.ShowAbout()),
            settings: () => ShowMainWindow(window => window.ShowSettings()),
            quit: () => _ = RequestExitAsync());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        _desktop = desktop;
        var args = desktop.Args ?? [];

        var selfTest = Array.IndexOf(args, SelfTest.Argument);
        if (selfTest >= 0)
        {
            var report = selfTest + 1 < args.Length ? args[selfTest + 1] : Path.Combine(AppPaths.DataDirectory, "self-test.txt");
            Dispatcher.UIThread.Post(async () => EndProcess(await SelfTest.RunAsync(report)));
            return;
        }

        if (RunSetupIfRequested(args))
        {
            return;
        }

        if (!TakeSingleInstance())
        {
            EndProcess(0);
            return;
        }

        Start(args);
    }

    /// <summary>The main window (null during setup).</summary>
    public MainWindow? MainWindow => _mainWindow;

    /// <summary>The main window is on the screen (not only in the tray).</summary>
    public bool IsMainWindowShown => _mainWindow is { IsVisible: true };

    /// <summary>
    /// Ends the process through the main loop. Shutting down straight from OnFrameworkInitializationCompleted (update, quiet uninstall, second instance) throws
    /// "Dispatcher shut down" because the loop has not started yet.
    /// </summary>
    private void EndProcess(int exitCode) => Dispatcher.UIThread.Post(() => _desktop?.Shutdown(exitCode));

    /// <summary>Installed by MatLauncher: its sign-in at MatCloud goes along (in the background; a cloud that does not answer changes nothing).</summary>
    private async Task ConnectFromLauncherAsync()
    {
        if (await Task.Run(() => AccountService.ConnectFromLauncherAsync()) is not { } account)
        {
            return;
        }

        if (SetupService.IsRequiredNow)
        {
            // a new account: the setup first (in front of the window when it is open, else a notification leads there)
            Ui.Post(() =>
            {
                if (IsMainWindowShown)
                {
                    ShowSetup();
                }
                else
                {
                    _trayIcon?.ShowNotification(T("Mit der MatCloud verbunden", "Connected to MatCloud"),
                        F("Angemeldet als {0} (von MatLauncher). Richte jetzt ein, was abgeglichen wird.", "Signed in as {0} (by MatLauncher). Now set up what is synced.", account),
                        navigate: _ => ShowSetup());
                }
            });
            return;
        }

        await SyncService.RestartAsync();
        Ui.Post(() => _trayIcon?.ShowNotification(T("Mit der MatCloud verbunden", "Connected to MatCloud"),
            F("MatDrive gleicht jetzt deinen Drive mit {0} ab (Konto {1}, angemeldet von MatLauncher).", "MatDrive now syncs your drive with {0} (account {1}, signed in by MatLauncher).",
                SyncService.Folder, account)));
    }

    private void Start(string[] args)
    {
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;
        ReleaseAtExitOf(_desktop!);
        UiWatchdog.Start();
        Log.Info($"MatDrive {AppInfo.Version} starting on {UpdateService.PlatformKey} ({string.Join(' ', args)})");

        ApplyTheme(SettingsService.Get().Theme);
        SettingsService.Changed += (_, settings) => Ui.Post(() => ApplyTheme(settings.Theme));

        _mainWindow = new MainWindow();
        _mainWindow.ExitRequested += (_, _) => Dispatcher.UIThread.Post(() => ExitApplication());
        _trayIcon = new TrayIcon(this);
        // "Anwendung ins Tray minimieren": the icon only while it is on (Einstellungen › Allgemein changes it at once)
        TrayBehavior.ApplyTrayIcon();
        SettingsService.Changed += (_, _) => Ui.Post(TrayBehavior.ApplyTrayIcon);

        SyncService.StatusChanged += (_, status) => Ui.Post(() => Notify(status));
        SyncService.ActivityAdded += (_, entry) => Ui.Post(() => NotifyActivity(entry));
        SyncService.Start();
        _ = ConnectFromLauncherAsync();

        // Tray-first: a start in the background stays in the tray – except the very first one (the window opens once for the sign-in) and after an update asked
        // for in the window. Without the tray a start in the background would leave nothing to see: then the window shows.
        var settings = SettingsService.Get();
        // a command of the Explorer's context menu or Finder (MatDrive was not running) shows only its dialog, not the window
        var command = AppCommands.FromArguments(args);
        var inBackground = args.Contains(TrayArgument) || args.Contains(AutostartService.StartupArgument) || command is not null;
        var startHidden = inBackground && settings.WindowShownOnce && !UpdateService.TakeShowWindowAfterUpdate() && TrayBehavior.MinimizeToTray;
        if (!startHidden)
        {
            _mainWindow.ShowFromTray();
            if (!AccountService.IsSignedIn)
            {
                _mainWindow.ShowSettings(Pages.SettingsPage.AccountTab);
            }
            else if (SetupService.IsRequiredNow)
            {
                // signed in, but the setup was closed before it was done: it goes on (nothing is synced until then)
                Dispatcher.UIThread.Post(() => ShowSetup(), DispatcherPriority.Background);
            }
        }

        if (!settings.WindowShownOnce)
        {
            SettingsService.Remember(current => current with { WindowShownOnce = true });
        }

        if (command is not null)
        {
            Dispatcher.UIThread.Post(() => _ = HandleCommandAsync(command), DispatcherPriority.Background);
        }

        // macOS File Provider: Finder's actions leave their requests in the app group container (FinderRequests)
        _finderRequests = new DispatcherTimer { Interval = FinderRequests.PollInterval };
        _finderRequests.Tick += (_, _) => TakeFinderRequests();
        if (OperatingSystem.IsMacOS())
        {
            _finderRequests.Start();
        }

        // Crashed or hung last time: say so, with the report.
        Dispatcher.UIThread.Post(() => Dialogs.ProblemReportDialog.ShowUnseen(), DispatcherPriority.Background);

        // macOS: opening the app again (Finder, Spotlight, Dock) shows the window; a matdrive:// address (Finder's actions) runs its command.
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, activation) =>
            {
                if (activation is ProtocolActivatedEventArgs { Kind: ActivationKind.OpenUri } protocol)
                {
                    if (AppCommands.FromUrl(protocol.Uri.ToString()) is { } fromUrl)
                    {
                        Ui.Post(() => _ = HandleCommandAsync(fromUrl));
                    }
                }
                else if (activation.Kind == ActivationKind.Reopen)
                {
                    ShowMainWindow();
                }
            };
        }

        UpdateCoordinator.Checked += (_, result) =>
        {
            _trayIcon?.SetUpdateAvailable(result.IsUpdateAvailable);
            if (result is { IsUpdateAvailable: true, Manifest: { } manifest } && (!SettingsService.Get().InstallUpdatesAutomatically || !UpdateService.MayInstallAutomatically(manifest)))
            {
                _trayIcon?.ShowNotification(T("Update verfügbar", "Update available"),
                    F("MatDrive {0} kann installiert werden (Einstellungen › Updates).", "MatDrive {0} can be installed (Settings › Updates).", manifest.Version));
            }
        };
        UpdateCoordinator.Start();

        // After sleep, a network change or a new Wi-Fi the server is asked at once.
        NetworkChange.NetworkAvailabilityChanged += (_, availability) =>
        {
            if (availability.IsAvailable)
            {
                SyncService.Kick();
            }
        };
        NetworkChange.NetworkAddressChanged += (_, _) => SyncService.Kick();
    }

    /// <summary>
    /// Notifications only for what the person did not cause (TRAY-04): the sign-in expired, the server cannot be reached (and is back), the space is full, the
    /// mass-delete guard waits.
    /// </summary>
    private void Notify(SyncStatus status)
    {
        var previous = _lastState;
        _lastState = status.State;
        if (_isExiting || status.State == previous)
        {
            return;
        }

        if (status.State == SyncState.SignedOut && AccountService.Current.IsExpired)
        {
            _trayIcon?.ShowNotification(T("Anmeldung abgelaufen", "Sign-in expired"),
                T("MatDrive gleicht nicht mehr ab. Bitte neu anmelden – der Ordner bleibt, wie er ist.", "MatDrive no longer syncs. Please sign in again – the folder stays as it is."), isWarning: true,
                navigate: window => window.ShowSettings(Pages.SettingsPage.AccountTab));
        }
        else if (status.MassDelete is { } prompt)
        {
            _trayIcon?.ShowNotification(T("Viele Dateien sollen gelöscht werden", "Many files are about to be deleted"),
                F("{0} Dateien – MatDrive wartet auf deine Bestätigung.", "{0} files – MatDrive is waiting for you to confirm.", prompt.Total), isWarning: true,
                navigate: window => window.ShowOverview());
        }
        else if (status.QuotaFull)
        {
            _trayIcon?.ShowNotification(T("Speicherplatz voll", "Storage full"),
                T("Neue und geänderte Dateien werden nicht hochgeladen, bis wieder Platz ist.", "New and changed files are not uploaded until there is space again."), isWarning: true,
                navigate: window => window.ShowOverview());
        }
    }

    /// <summary>"Dateien angekommen" when the person wants it (off by default).</summary>
    private void NotifyActivity(ActivityEntry entry)
    {
        if (entry.Kind == ActivityKind.Downloaded && SettingsService.Get().NotifyOnChanges && !_isExiting)
        {
            _trayIcon?.ShowNotification(F("„{0}“ ist da", "“{0}” has arrived", SyncPath.Name(entry.Path)), entry.Path, navigate: window => window.ShowActivity());
        }
    }

    /// <summary>"Beenden" from the tray or the menu.</summary>
    public Task RequestExitAsync()
    {
        ExitApplication();
        return Task.CompletedTask;
    }

    /// <summary>A notification of MatDrive (a click opens the window).</summary>
    public void Notify(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        _trayIcon?.ShowNotification(title, text, isWarning, navigate);

    /// <summary>The setup ("Einrichtung fortsetzen"): in front of the main window, which opens for it.</summary>
    public void ShowSetup()
    {
        if (_isExiting)
        {
            return;
        }

        _mainWindow?.ShowFromTray();
        Setup.SetupCoordinator.Show(_mainWindow);
    }

    /// <summary>Opens the main window (tray, second start, Dock) and optionally navigates.</summary>
    public void ShowMainWindow(Action<MainWindow>? navigate = null)
    {
        if (_mainWindow is null || _isExiting)
        {
            return;
        }

        _mainWindow.ShowFromTray();
        navigate?.Invoke(_mainWindow);
    }

    /// <summary>
    /// A command of the Explorer's context menu (a path in the synced folder: its item from the state database, <see cref="SyncService.ItemAt"/>) or of Finder
    /// (<c>matdrive://share?id=12</c>, a request file): "Freigeben …" and "Versionen …" open their dialog (in front of the window when it is open, else alone in
    /// front), "Link kopieren" copies the first link (or a new one) with a notification, "Im Browser öffnen" opens the item's address. An error is a notification.
    /// </summary>
    public async Task HandleCommandAsync(AppCommand command)
    {
        if (_isExiting)
        {
            return;
        }

        try
        {
            if (command.RequestId is { } request)
            {
                FinderRequests.MarkHandled(request);
            }

            var item = await ItemOfAsync(command);
            var owner = IsMainWindowShown ? _mainWindow : null;
            switch (command.Kind)
            {
                case AppCommandKind.Share:
                    await Dialogs.ShareDialog.ShowAsync(owner, item);
                    break;
                case AppCommandKind.Versions when item.Kind == DriveItemKind.Folder:
                    throw new BusinessException(F("„{0}“ ist ein Ordner – Versionen haben nur Dateien.", "“{0}” is a folder – only files have versions.", item.Name));
                case AppCommandKind.Versions:
                    await Dialogs.VersionsDialog.ShowAsync(owner, item);
                    break;
                case AppCommandKind.CopyLink:
                    var url = await FilesService.LinkAsync(item.Id);
                    await Ui.CopyTextAsync(_mainWindow, url);

                    Notify(T("Link kopiert", "Link copied"), F("Der Link zu „{0}“ ist in der Zwischenablage: {1}", "The link to “{0}” is on the clipboard: {1}", item.Name, url));
                    break;
                default:
                    Ui.OpenExternal(await FilesService.WebUrlAsync(item.Id));
                    break;
            }
        }
        catch (BusinessException exception)
        {
            Log.Warning($"Command {command.Kind} failed: {exception.Message}");
            Notify("MatDrive", exception.Message, isWarning: true);
        }
    }

    /// <summary>The item of a command: by its id, or by its path in the synced folder.</summary>
    private static async Task<DriveItem> ItemOfAsync(AppCommand command)
    {
        if (command.ItemId is { } id)
        {
            return await FilesService.GetItemAsync(id);
        }

        var path = command.Path ?? "";
        if (SyncService.Engine is null)
        {
            throw new BusinessException(T("MatDrive gleicht gerade keinen Ordner ab – „Freigeben“ und die anderen Befehle gehen im Fenster unter „Dateien“.",
                "MatDrive is not syncing a folder right now – “Share” and the other commands work in the window under “Files”."));
        }

        var local = SyncService.ItemAt(path)
                    ?? throw new BusinessException(F("„{0}“ ist noch nicht auf dem Server – MatDrive lädt es gerade hoch, oder es wird nicht abgeglichen.",
                        "“{0}” is not on the server yet – MatDrive is uploading it, or it is not synced.", Path.GetFileName(Path.TrimEndingDirectorySeparator(path))));
        return await FilesService.GetItemAsync(local.Id);
    }

    /// <summary>macOS File Provider: the requests of Finder's actions that did not come as an address (FinderRequests).</summary>
    private void TakeFinderRequests()
    {
        if (!SyncService.IsFileProvider || _isExiting)
        {
            return;
        }

        foreach (var request in FinderRequests.Take())
        {
            _ = HandleCommandAsync(request);
        }
    }

    /// <summary>The setting "Erscheinungsbild": Wie das System, Hell, Dunkel (DESK-02).</summary>
    public static void ApplyTheme(ThemeChoice theme) => MatTheme.SetAppearance(theme switch
    {
        ThemeChoice.Light => MatAppearance.Light,
        ThemeChoice.Dark => MatAppearance.Dark,
        _ => MatAppearance.System,
    });

    /// <summary>The language the tests run in, whatever the system and the settings say (set before the test app starts; else an English runner of CI starts the app in English).</summary>
    internal static string? LanguageForTests { get; set; }

    /// <summary>Sets the language of the process (null = the system); at the start, and in the tests and the snapshots.</summary>
    public static string ApplyLanguage(string? setting) => MatLanguage.Apply(setting);

    /// <summary>"Jetzt neu starten" of the setting Language: a new process waits for this one, which ends as Beenden does.</summary>
    public void Restart()
    {
        if (MatRestart.Start())
        {
            ExitApplication();
        }
    }

    /// <summary>Ends the application (<paramref name="forUpdate"/>: the update of the window or the automatic one, the setup that asks a running MatDrive to end).</summary>
    public void ExitApplication(bool forUpdate = false)
    {
        if (_isExiting)
        {
            return;
        }

        Release(forUpdate);
        _desktop?.Shutdown(0);
    }

    /// <summary>Logging off, a restart of the computer and "Beenden" in the Dock end MatDriveDesktop without <see cref="ExitApplication"/>: what it holds goes there too.</summary>
    internal void ReleaseAtExitOf(IControlledApplicationLifetime lifetime) => lifetime.Exit += (_, _) => Release();

    private void Release(bool forUpdate = false)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        _finderRequests?.Stop();
        UiWatchdog.Stop();
        Log.Info(forUpdate ? "MatDrive exiting for an update" : "MatDrive exiting");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        void Step(string name, Action action)
        {
            var started = watch.ElapsedMilliseconds;
            action();
            if (watch.ElapsedMilliseconds - started > 300)
            {
                Log.Warning($"Exit step {name} took {watch.ElapsedMilliseconds - started} ms");
            }
        }

        Step("sync", () => SyncService.StopAsync().Wait(TimeSpan.FromSeconds(8)));
        Step("tray icon", () => _trayIcon?.Dispose());
        if (_mainWindow is not null)
        {
            _mainWindow.IsExiting = true;
            Step("main window", _mainWindow.Close);
        }

        _instance?.Dispose();
        Log.Info($"MatDrive ended after {watch.ElapsedMilliseconds} ms");
    }

    /// <summary>
    /// The command line of SETUP-05 with the install options of SETUP-08 (InstallerOptions; a wrong value: exit code 2).
    /// Windows: the published MatDrive.exe is its own setup (InstallService):
    ///  - "--uninstall" (from "Installierte Apps"): the uninstall assistant, or silently with "--quiet".
    ///  - "--quiet [options]" (MatLauncher, ThixInstall, an administrator): installs without a window; "--start" starts it in the tray.
    ///  - "--update [options]" (downloaded by the update check): installs itself silently and starts the installed MatDrive in the tray.
    ///  - started anywhere else than the program folder (e.g. from Downloads): the setup assistant.
    /// Both systems: "--configure [options]" applies the options to the installed MatDrive and ends (macOS: MatLauncher calls
    /// it after it copied the bundle). A development build (not single-file) runs as the application otherwise.
    /// </summary>
    private bool RunSetupIfRequested(string[] args)
    {
        SetupRequest request;
        try
        {
            request = InstallerOptions.Parse(args);
        }
        catch (BusinessException exception)
        {
            Log.Warning($"Setup arguments refused: {exception.Message}");
            Console.Error.WriteLine(exception.Message);
            EndProcess(2);
            return true;
        }

        if (request.Action == SetupAction.Configure)
        {
            var executable = OperatingSystem.IsWindows() && File.Exists(InstallService.InstalledExecutable) ? InstallService.InstalledExecutable : ExecutablePath;
            InstallerOptions.Apply(request.Choices, executable, Log.Info);
            EndProcess(0);
            return true;
        }

        return OperatingSystem.IsWindows() && RunWindowsSetup(request);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private bool RunWindowsSetup(SetupRequest request)
    {
        if (request.Action == SetupAction.Uninstall)
        {
            if (request.Quiet)
            {
                if (InstallService.Uninstall(deleteUserData: false, Log.Info))
                {
                    InstallService.ScheduleProgramFolderRemoval();
                }

                EndProcess(0);
                return true;
            }

            Setup.MatDriveSetup.Run(isUninstall: true, removeProgramFolder =>
            {
                if (removeProgramFolder)
                {
                    InstallService.ScheduleProgramFolderRemoval();
                }

                EndProcess(0);
            });
            return true;
        }

        if (request.Action is SetupAction.Install or SetupAction.Update)
        {
            var exitCode = 0;
            try
            {
                InstallService.Install(ExecutablePath, request.Choices, Log.Info);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
                                                  or System.Runtime.InteropServices.COMException or System.Security.SecurityException)
            {
                Log.Error(request.Action == SetupAction.Update ? "Update failed" : "Quiet install failed", exception);
                Console.Error.WriteLine(exception.Message);
                exitCode = 1;
            }

            // an update starts MatDrive again in the tray; a quiet install only with "--start"
            if ((request.Action == SetupAction.Update || request.Start) && File.Exists(InstallService.InstalledExecutable))
            {
                InstallService.StartInstalled(TrayArgument);
            }

            EndProcess(exitCode);
            return true;
        }

#if SINGLE_FILE
        const bool isPublishedBuild = true;
#else
        const bool isPublishedBuild = false;
#endif
        if (isPublishedBuild && !InstallService.IsInstalledExecutable(ExecutablePath))
        {
            Setup.MatDriveSetup.Run(isUninstall: false, _ => EndProcess(0));
            return true;
        }

        return false;
    }

    /// <summary>
    /// One instance per user and data folder (MatSingleInstance, DESK-05: a named mutex and a pipe, on macOS a lock file
    /// and a socket): a second start hands its arguments to the first one, which shows its window, and ends. A development
    /// run with its own MATDRIVE_DATA_DIR does not meet the installed one. On Windows the setup may also ask the running
    /// instance to end (ListenForExitSignal).
    /// </summary>
    private bool TakeSingleInstance()
    {
        _instance = new MatSingleInstance(AppInfo.ProductName, AppPaths.HasOverride ? AppPaths.DataDirectory : null);
        // a second start shows the window – or, from the Explorer's context menu (--share "<path>" …), runs its command
        _instance.SecondStart += (_, args) => Ui.Post(() =>
        {
            if (AppCommands.FromArguments(args) is { } command)
            {
                _ = HandleCommandAsync(command);
            }
            else
            {
                ShowMainWindow();
            }
        });
        if (!_instance.TryClaim(_desktop?.Args ?? []))
        {
            Log.Info("MatDrive runs already: its window was asked to show");
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            ListenForExitSignal();
        }

        return true;
    }

    /// <summary>
    /// The setup asks a running MatDrive to end (install, update, uninstall); an update starts MatDrive again afterwards.

    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void ListenForExitSignal()
    {
        if (AppPaths.HasOverride)
        {
            return; // a development run with its own data folder is none of the setup's business
        }

        var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstallService.ExitSignalName);
        var listener = new Thread(() =>
        {
            exitSignal.WaitOne();
            Ui.Post(() =>
            {
                Log.Info("Setup asked MatDrive to end");
                ExitApplication(forUpdate: true);
            });
        })
        {
            IsBackground = true,
            Name = "MatDrive exit signal listener",
        };
        listener.Start();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled error", e.Exception);
        e.Handled = true;
        if (e.Exception is BusinessException business)
        {
            _trayIcon?.ShowNotification("MatDrive", business.Message, isWarning: true);
            return;
        }

        _trayIcon?.ShowNotification(T("Unerwarteter Fehler", "Unexpected error"),
            F("{0} – Details im Protokoll ({1}).", "{0} – details in the log ({1}).", e.Exception.Message, AppPaths.LogDirectory), isWarning: true);
    }
}

