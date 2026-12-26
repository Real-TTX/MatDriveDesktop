using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Pages;

namespace MatDriveDesktop;

/// <summary>
/// The main window: Übersicht, Dateien, Aktivität, Auswahl, the settings and Info in one window (DESK-03/04). The middle of the title bar shows the state of the sync – a click
/// pauses or resumes it, or leads to the sign-in. Closing the window only hides it: MatDrive keeps syncing in the tray / menu bar (with "Anwendung ins Tray
/// minimieren" off it ends: CloseToTrayOrExit). Keys: Ctrl/Cmd+1 … 4 the pages, +, settings, +B fold the menu, F5 refresh.
/// </summary>
public partial class MainWindow : MatWindow
{
    private readonly Lazy<OverviewPage> _overview = new(() => new OverviewPage());
    private readonly Lazy<FilesPage> _files = new(() => new FilesPage());
    private readonly Lazy<ActivityPage> _activity = new(() => new ActivityPage());
    private readonly Lazy<SelectionPage> _selection = new(() => new SelectionPage());
    private readonly Lazy<SettingsPage> _settings = new(() => new SettingsPage());
    private readonly Lazy<AboutPage> _about = new(() => new AboutPage());
    private readonly DispatcherTimer _sizeTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly MatNavItem _navOverview;
    private readonly MatNavItem _navFiles;
    private readonly MatNavItem _navActivity;
    private readonly MatNavItem _navSelection;
    private readonly MatNavItem _navSettings;

    public MainWindow()
    {
        InitializeComponent();
        UseOwnTitleBar();
        var settings = SettingsService.Get();
        Width = settings.WindowWidth;
        Height = settings.WindowHeight;

        TitleBar.Logo = Ui.Logo;
        TitleBar.CloseRequested += (_, e) =>
        {
            e.Handled = true;
            CloseToTrayOrExit();
        };

        var command = Ui.CommandKey.Name;
        _navOverview = new MatNavItem("dashboard", T("Übersicht", "Overview"), $"{command}+1");
        _navFiles = new MatNavItem("folder", T("Dateien", "Files"), $"{command}+2");
        _navActivity = new MatNavItem("activity", T("Aktivität", "Activity"), $"{command}+3");
        _navSelection = new MatNavItem("list-checks", T("Auswahl", "Selection"), $"{command}+4");
        _navSettings = new MatNavItem("settings", T("Einstellungen", "Settings"), $"{command}+,");
        Sidebar.Items.AddRange([_navOverview, _navFiles, _navActivity, _navSelection]);
        Sidebar.Settings = _navSettings;
        Sidebar.Version = AppInfo.Version;
        Sidebar.Channel = AppInfo.Channel;
        Sidebar.TitleBar = TitleBar;
        Sidebar.IsFolded = settings.IsSidebarCollapsed;
        Sidebar.FoldShortcut = $"{command}+B";
        Sidebar.ItemInvoked += (_, item) => OnNavInvoked(item);
        Sidebar.AboutRequested += (_, _) => ShowAbout();
        Sidebar.UpdateRequested += (_, _) => ShowAbout();
        Sidebar.FoldChanged += (_, folded) =>
        {
            SettingsService.Remember(current => current with { IsSidebarCollapsed = folded });
            ApplySidebar();
        };
        AddToMenuFoot();

        StatusButton.Click += (_, _) => OnStatusClick();
        _sizeTimer.Tick += (_, _) =>
        {
            _sizeTimer.Stop();
            if (WindowState == WindowState.Normal)
            {
                SettingsService.Remember(current => current with { WindowWidth = Width, WindowHeight = Height });
            }
        };
        Resized += (_, _) =>
        {
            _sizeTimer.Stop();
            _sizeTimer.Start();
        };

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => LastActivity = DateTime.UtcNow, RoutingStrategies.Tunnel, handledEventsToo: true);
        UpdateCoordinator.Checked += (_, _) => Ui.Post(ApplySidebar);
        SyncService.StatusChanged += (_, _) => Ui.Post(RefreshStatus);
        SettingsService.Changed += (_, _) => Ui.Post(RefreshStatus);
        ApplySidebar();
        RefreshStatus();
        // "Nur in der App": the files are the main page
        if (SyncService.IsAppOnly)
        {
            ShowFiles();
        }
        else
        {
            ShowOverview();
        }
    }

    /// <summary>Set by App when the application ends: then the window really closes.</summary>
    public bool IsExiting { get; set; }

    /// <summary>When the window was last typed or clicked in (a full auto update waits while it is in use).</summary>
    public DateTime LastActivity { get; private set; } = DateTime.MinValue;

    public bool IsSidebarCollapsed => Sidebar.IsFolded;

    public Button SidebarToggle => Sidebar.FoldButton;

    /// <summary>The version at the foot of the menu (<c>Version 1.0.0 · release</c>, SETUP-07): it opens Info.</summary>
    public Button VersionButton => Sidebar.VersionButton;

    public TextBlock AccountText { get; private set; } = null!;

    /// <summary>The words in the middle of the title bar (tests).</summary>
    public string StatusLine => StatusText.Text ?? "";

    public Button PauseButton => StatusButton;

    public OverviewPage OverviewPage => _overview.Value;

    public FilesPage FilesPage => _files.Value;

    public ActivityPage ActivityPage => _activity.Value;

    public SelectionPage SelectionPage => _selection.Value;

    public SettingsPage SettingsPage => _settings.Value;

    public object? CurrentPage => PageHost.Content;

    private Button AccountButton { get; set; } = null!;

    private Ellipse AccountDot { get; set; } = null!;

    public void ToggleSidebar() => Sidebar.IsFolded = !Sidebar.IsFolded;

    /// <summary>Tray, second start, Dock: show the window in front.</summary>
    public void ShowFromTray()
    {
        var wasHidden = !IsVisible;
        TrayBehavior.ApplyDock(windowShown: true);
        Show();
        if (wasHidden && PageHost.Content is IDrivePage page)
        {
            page.Refresh();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        WindowActivation.BringToFront(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    public void ShowOverview() => Select(_navOverview, _overview.Value);

    public void ShowFiles() => Select(_navFiles, _files.Value);

    public void ShowActivity() => Select(_navActivity, _activity.Value);

    public void ShowSelection() => Select(_navSelection, _selection.Value);

    public void ShowSettings(string? tab = null)
    {
        Select(_navSettings, _settings.Value);
        if (tab is not null)
        {
            _settings.Value.SelectTab(tab);
        }
    }

    public void ShowAbout()
    {
        Sidebar.Select(null);
        PageHost.Content = _about.Value;
    }

    /// <summary>The person closes the window. Not so when MatDriveDesktop ends, and when the system logs off or restarts: a window that stays open would refuse that for the whole computer.</summary>
    internal static bool HidesInsteadOfClosing(WindowCloseReason reason, bool isExiting) =>
        !isExiting && reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The X (and Alt+F4) only hides: MatDrive keeps syncing in the tray / menu bar – unless "Anwendung ins Tray minimieren" is off: then it ends.
        if (HidesInsteadOfClosing(e.CloseReason, IsExiting))
        {
            e.Cancel = true;
            CloseToTrayOrExit();
        }

        base.OnClosing(e);
    }

    /// <summary>Raised when closing the window should end MatDrive ("Anwendung ins Tray minimieren" is off); App ends it. Tests listen here.</summary>
    public event EventHandler? ExitRequested;

    /// <summary>The X, Alt+F4 and Cmd+W: into the tray when "Anwendung ins Tray minimieren" is on (macOS: out of the Dock as well), else MatDrive ends.</summary>
    public void CloseToTrayOrExit()
    {
        if (!TrayBehavior.MinimizeToTray)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        Hide();
        TrayBehavior.ApplyDock(windowShown: false);
    }

    private void Select(MatNavItem item, Control page)
    {
        Sidebar.Select(item);
        PageHost.Content = page;
        if (page is IDrivePage drivePage)
        {
            drivePage.Refresh();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        LastActivity = DateTime.UtcNow;
        if (e.Key == Key.F5 && PageHost.Content is IDrivePage page)
        {
            e.Handled = true;
            page.Refresh();
            return;
        }

        if (!e.KeyModifiers.HasFlag(Ui.CommandKey.Modifier))
        {
            return;
        }

        Action? show = e.Key switch
        {
            Key.D1 => ShowOverview,
            Key.D2 => ShowFiles,
            Key.D3 => ShowActivity,
            Key.D4 => ShowSelection,
            Key.OemComma => () => ShowSettings(),
            Key.B when !e.KeyModifiers.HasFlag(KeyModifiers.Shift) => ToggleSidebar,
            _ => null,
        };
        if (show is not null)
        {
            e.Handled = true;
            show();
        }
    }

    private void OnNavInvoked(MatNavItem item)
    {
        if (item == _navSettings)
        {
            ShowSettings();
        }
        else if (item == _navFiles)
        {
            ShowFiles();
        }
        else if (item == _navActivity)
        {
            ShowActivity();
        }
        else if (item == _navSelection)
        {
            ShowSelection();
        }
        else
        {
            ShowOverview();
        }
    }

    // ---- The middle of the title bar ----------------------------------------------------------------------------------------

    private void OnStatusClick()
    {
        var status = SyncService.Status;
        if (status.State == SyncState.SignedOut)
        {
            ShowSettings(SettingsPage.AccountTab);
        }
        else if (status.State == SyncState.SetupRequired)
        {
            Setup.SetupCoordinator.Show(this);
        }
        else if (SyncService.IsPaused)
        {
            SyncService.Resume();
        }
        else if (status.MassDelete is not null || status.ErrorCount > 0 || SyncService.IsAppOnly)
        {
            ShowOverview();
        }
        else
        {
            SyncService.Pause(TimeSpan.FromMinutes(30));
        }
    }

    /// <summary>"Aktuell · 14:28", "Synchronisiere 3 Elemente …", "Pausiert bis 15:00 – fortsetzen", "Nicht angemeldet – anmelden".</summary>
    internal void RefreshStatus()
    {
        var status = SyncService.Status;
        var paused = SyncService.IsPaused && status.State is not (SyncState.SignedOut or SyncState.SetupRequired);
        var state = paused ? SyncState.Paused : status.State;
        StatusIcon.Icon = Texts.StateIcon(state);
        StatusIcon.Use(MatIcon.ForegroundProperty, Texts.StateToken(state));
        (StatusText.Text, var tip, var name) = state switch
        {
            SyncState.SignedOut => (F("{0} – anmelden", "{0} – sign in", status.Message), T("Mit MatCloud oder einem MatDrive anmelden", "Sign in with MatCloud or a MatDrive"),
                T("Anmelden", "Sign in")),
            SyncState.SetupRequired => (F("{0} – fortsetzen", "{0} – continue", status.Message),
                T("Ordner und Auswahl festlegen, dann startet der Abgleich", "Choose the folder and the selection, then syncing starts"), T("Einrichtung fortsetzen", "Continue setup")),
            SyncState.Paused => (F("{0} – fortsetzen", "{0} – resume", SyncService.PausedMessage()), T("Den Abgleich fortsetzen", "Resume syncing"), T("Fortsetzen", "Resume")),
            SyncState.Error => (status.Message, T("Was nicht geklappt hat, steht in der Übersicht und unter Aktivität", "What did not work is shown in Overview and under Activity"),
                T("Übersicht", "Overview")),
            _ when SyncService.IsAppOnly => (Texts.StatusLine(status),
                T("MatDrive ist nur in der App: Dateien öffnest du hier, nichts wird abgeglichen", "MatDrive is only in the app: you open files here, nothing is synced"),
                T("Übersicht", "Overview")),
            _ => (Texts.StatusLine(status), T("Den Abgleich für 30 Minuten pausieren", "Pause syncing for 30 minutes"), T("Pausieren", "Pause")),
        };
        ToolTip.SetTip(StatusButton, tip);
        AutomationProperties.SetName(StatusButton, name);
        RefreshAccount();
    }

    // ---- The foot of the menu -----------------------------------------------------------------------------------------------

    /// <summary>The account at the foot of the menu (above the version); a waiting update is MatNav's own link.</summary>
    private void AddToMenuFoot()
    {
        AccountDot = new Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -2, -1) };
        AccountText = new TextBlock { FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 };
        AccountButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 9,
                Children = { new Panel { Children = { new MatIcon { Icon = "cloud", Size = 18 }, AccountDot } }, AccountText },
            },
        }.Themed("MatButton.Ghost");
        AccountButton.Click += (_, _) => ShowSettings(SettingsPage.AccountTab);
        Sidebar.Foot = new StackPanel { Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { AccountButton } };
    }

    private void ApplySidebar()
    {
        var folded = IsSidebarCollapsed;
        AccountText.IsVisible = !folded;
        AccountButton.HorizontalContentAlignment = folded ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Sidebar.UpdateVersion = UpdateService.LastResult is { IsUpdateAvailable: true, Manifest: { } manifest } ? manifest.Version : null;
        RefreshAccount();
    }

    private void RefreshAccount()
    {
        var account = AccountService.Current;
        var status = SyncService.Status;
        AccountText.Text = account.IsSignedIn ? account.UserName : T("Anmelden", "Sign in");
        AccountDot.IsVisible = account.IsSignedIn;
        AccountDot.Use(Shape.FillProperty, Texts.StateToken(SyncService.IsPaused ? SyncState.Paused : status.State));
        var tip = account.IsSignedIn ? $"{Texts.ServerKindName(account.Kind)} · {account.ServerUrl}\n{status.Message}" : T("Mit MatCloud oder einem MatDrive anmelden", "Sign in with MatCloud or a MatDrive");
        ToolTip.SetTip(AccountButton, tip);
        AutomationProperties.SetName(AccountButton, AccountText.Text);
    }
}

/// <summary>A page of the window: shown again (switching to it, F5, back from the tray) it reads what it shows anew.</summary>
public interface IDrivePage
{
    void Refresh();
}
