using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Dialogs;

namespace MatDriveDesktop.Pages;

/// <summary>
/// The settings. Every change goes through the business layer (SettingsService, AccountService, AutostartService, SyncService, UpdateService), which checks values and
/// policies; an error is shown at its field or above the tabs.
/// </summary>
public partial class SettingsPage : UserControl, IDrivePage
{
    public const string AccountTab = "account";
    public const string FolderTab = "folder";
    public const string GeneralTab = "general";
    public const string UpdatesTab = "updates";

    private bool _isLoading;
    private UpdateManifest? _availableUpdate;
    private CancellationTokenSource? _browserSignIn;
    private string? _browserAddress;
    private bool _signingInAgain;
    private readonly Dictionary<IntegrationMode, RadioButton> _integrationChoices = [];

    /// <summary>The sizes the cache of the app may have (GB).</summary>
    private static readonly int[] CacheLimits = [1, 2, 5, 10, 20, 50];

    public SettingsPage()
    {
        InitializeComponent();
        AutostartSwitch.IsCheckedChanged += (_, _) => Apply(() =>
        {
            if (AutostartSwitch.IsChecked == true)
            {
                AutostartService.Enable(App.ExecutablePath);
            }
            else
            {
                AutostartService.Disable();
            }
        });
        TrayRow.Description = TrayBehavior.Description;
        TraySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { MinimizeToTray = TraySwitch.IsChecked == true }));
        ThemeChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Theme = (ThemeChoice)Math.Max(0, ThemeChoice.SelectedIndex) }));
        LanguageRow.LanguageChanged += (_, language) => Apply(() => SettingsService.Update(settings => settings with { Language = language }));
        LanguageRow.RestartRequested += (_, _) => App.Instance.Restart();
        DensityChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { FileListDensity = (ListDensity)Math.Max(0, DensityChoice.SelectedIndex) }));
        NotifySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { NotifyOnChanges = NotifySwitch.IsChecked == true }));
        UploadLimitBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { UploadLimitKilobytes = (int)(UploadLimitBox.Value ?? 0) }));
        DownloadLimitBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { DownloadLimitKilobytes = (int)(DownloadLimitBox.Value ?? 0) }));
        CheckUpdatesSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { CheckForUpdates = CheckUpdatesSwitch.IsChecked == true }));
        AutoInstallSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = AutoInstallSwitch.IsChecked == true }));
        OnDemandChoice.IsCheckedChanged += (_, _) => ChooseFilesOnDemand(OnDemandChoice, true);
        AllLocalChoice.IsCheckedChanged += (_, _) => ChooseFilesOnDemand(AllLocalChoice, false);
        IgnoreRow.Description = string.Join(", ", IgnoreRules.Patterns) + T(" – und Namen, die Windows oder der Server nicht erlauben (< > : \" / \\ | ? *, Punkt oder Leerzeichen am Ende): sie stehen unter Aktivität.",
            " – and names that Windows or the server don’t allow (< > : \" / \\ | ? *, a dot or a space at the end): they show under Activity.");
        PolicyText.Text = T("Administratoren können MatDrive per Richtlinie einschränken (LockConfiguration, DisableCloud, DisableUpdates) – unter Windows in HKLM\\SOFTWARE\\Policies\\MatDrive, unter macOS per Konfigurationsprofil info.schmoldt.matdrive.desktop.",
            "Administrators can restrict MatDrive by policy (LockConfiguration, DisableCloud, DisableUpdates) – on Windows in HKLM\\SOFTWARE\\Policies\\MatDrive, on macOS with the configuration profile info.schmoldt.matdrive.desktop.");
        foreach (var option in IntegrationService.Options())
        {
            var radio = new RadioButton { GroupName = "Integration", Content = option.Title, IsVisible = option.IsOffered };
            AutomationProperties.SetName(radio, option.Title);
            ToolTip.SetTip(radio, option.Description);
            radio.IsCheckedChanged += async (_, _) =>
            {
                if (radio.IsChecked == true)
                {
                    await ChooseIntegrationAsync(option.Mode);
                }
            };
            _integrationChoices[option.Mode] = radio;
            IntegrationChoices.Children.Add(radio);
        }

        foreach (var gigabytes in CacheLimits)
        {
            CacheLimitChoice.Items.Add(new ComboBoxItem { Content = F("höchstens {0} GB", "at most {0} GB", gigabytes) });
        }

        CacheLimitChoice.SelectionChanged += (_, _) => Apply(() =>
        {
            if (CacheLimitChoice.SelectedIndex >= 0)
            {
                SettingsService.Update(settings => settings with { AppCacheLimitMegabytes = CacheLimits[CacheLimitChoice.SelectedIndex] * 1024 });
                SyncService.Files?.Cleanup();
            }
        });

        SettingsService.Changed += (_, _) => Ui.Post(Load);
        SyncService.StatusChanged += (_, _) => Ui.Post(() =>
        {
            LoadAccount();
            LoadLocalMode();
        });
        UpdateCoordinator.Checked += (_, result) => ShowUpdateResult(result);
        Load();
    }

    /// <summary>A sign-in in the browser is waiting for its confirmation.</summary>
    public bool IsSigningInInBrowser => _browserSignIn is not null;

    public void Refresh() => Load();

    public void SelectTab(string tab) => Tabs.SelectedItem = tab switch
    {
        FolderTab => FolderTabItem,
        GeneralTab => GeneralTabItem,
        UpdatesTab => UpdatesTabItem,
        _ => AccountTabItem,
    };

    /// <summary>Shows the stored settings (again after every change, also from the tray).</summary>
    private void Load()
    {
        _isLoading = true;
        try
        {
            var settings = SettingsService.Get();
            var locked = AccessPolicy.IsConfigurationLocked;
            PolicyNote.IsVisible = locked || AccessPolicy.IsCloudDisabled || AccessPolicy.AreUpdatesDisabled;

            AutostartSwitch.IsChecked = AutostartService.IsEnabled();
            AutostartSwitch.IsEnabled = AutostartService.IsSupported && !locked;
            TraySwitch.IsChecked = settings.MinimizeToTray;
            ThemeChoice.SelectedIndex = (int)settings.Theme;
            LanguageRow.Show(settings.Language);
            DensityChoice.SelectedIndex = (int)settings.FileListDensity;
            NotifySwitch.IsChecked = settings.NotifyOnChanges;
            UploadLimitBox.Value = settings.UploadLimitKilobytes;
            DownloadLimitBox.Value = settings.DownloadLimitKilobytes;
            foreach (var control in new Control[] { TraySwitch, ThemeChoice, LanguageRow, DensityChoice, NotifySwitch, UploadLimitBox, DownloadLimitBox, ChangeFolderButton })
            {
                control.IsEnabled = !locked;
            }

            var folder = SyncService.Folder;
            FolderRow.Description = folder;
            OpenFolderButton.IsEnabled = Directory.Exists(folder);
            ChangeFolderButton.IsEnabled = !locked && !SyncService.IsFileProvider; // the File Provider's folder belongs to macOS
            OnDemandChoice.IsChecked = settings.FilesOnDemand;
            AllLocalChoice.IsChecked = !settings.FilesOnDemand;
            OnDemandChoice.IsEnabled = AllLocalChoice.IsEnabled = !locked;
            LoadIntegration(settings, locked);
            LoadLocalMode();

            CheckUpdatesSwitch.IsChecked = settings.CheckForUpdates;
            AutoInstallSwitch.IsChecked = settings.InstallUpdatesAutomatically;
            InstalledVersionText.Text = MatVersion.Value(AppInfo.Version, AppInfo.Channel);
            ChannelText.Text = AppInfo.Channel switch
            {
                "release" => T("Release (Branch main)", "Release (branch main)"),
                "nightly" => T("Nightly (Branch dev)", "Nightly (branch dev)"),
                _ => T("Lokaler Build – keine Updates", "Local build – no updates"),
            };
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            CheckUpdatesSwitch.IsEnabled = AutoInstallSwitch.IsEnabled = UpdateService.CanUpdate && !locked;
            LauncherManagedCard.IsVisible = LauncherLink.IsManaged;

            DataFolderRow.Description = AppPaths.DataDirectory;
            LogFolderRow.Description = AppPaths.LogDirectory;
            LoadAccount();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void LoadAccount()
    {
        var account = SettingsService.Get().Account;
        var status = SyncService.Status;
        _signingInAgain &= account.IsSignedIn && account.IsExpired; // a finished sign-in (or a sign-out) ends it
        SignInPanel.IsVisible = !account.IsSignedIn || _signingInAgain;
        SignedInPanel.IsVisible = account.IsSignedIn && !_signingInAgain;
        SignInPanel.IsEnabled = !AccessPolicy.IsCloudDisabled && !AccessPolicy.IsConfigurationLocked;
        if (AccessPolicy.IsCloudDisabled)
        {
            AccountMessage.Show(T("Von deiner Organisation festgelegt: die Anmeldung an einem Server ist ausgeschaltet (Richtlinie DisableCloud).",
                "Set by your organization: signing in to a server is turned off (policy DisableCloud)."), InfoSeverity.Warning);
        }
        else if (account.IsSignedIn && account.IsExpired)
        {
            AccountMessage.Show(T("Die Anmeldung ist abgelaufen – bitte neu anmelden. Der Ordner bleibt, wie er ist.",
                "The sign-in has expired – please sign in again. The folder stays as it is."), InfoSeverity.Warning);
        }

        if (!account.IsSignedIn || _signingInAgain)
        {
            if (string.IsNullOrEmpty(ServerUrlBox.Text))
            {
                ServerUrlBox.Text = account.ServerUrl.Length > 0 ? account.ServerUrl : AccountService.DefaultServer;
            }

            if (string.IsNullOrEmpty(DeviceNameBox.Text))
            {
                DeviceNameBox.Text = account.DeviceName.Length > 0 ? account.DeviceName : AppInfo.MachineName;
            }

            return;
        }

        ServerText.Text = $"{account.ServerUrl} ({Texts.ServerKindName(account.Kind)})";
        AccountText.Text = account.DisplayName.Length > 0 && account.DisplayName != account.UserName ? $"{account.DisplayName} ({account.UserName})" : account.UserName;
        DeviceText.Text = account.DeviceName;
        StateText.Text = SyncService.IsPaused ? SyncService.PausedMessage() : status.Message;
        LastSyncText.Text = status.LastSync is { } last ? Ui.FormatDateTime(last) : "–";
        SignInAgainButton.IsVisible = account.IsExpired;
    }

    /// <summary>"So erscheint MatDrive auf diesem Computer": the choice, its words, and what goes with it (a folder, files on demand, the cache of the app).</summary>
    private void LoadIntegration(AppSettings settings, bool locked)
    {
        var account = settings.Account;
        foreach (var (mode, radio) in _integrationChoices)
        {
            radio.IsChecked = mode == settings.Integration;
            radio.IsVisible |= mode == settings.Integration;
            radio.IsEnabled = !locked && account.IsSignedIn && !SetupService.IsRequired(account);
        }

        var option = IntegrationService.Options().First(o => o.Mode == settings.Integration);
        IntegrationRow.Description = account.IsSignedIn && !SetupService.IsRequired(account)
            ? option.Description
            : F("{0} Wählbar nach der Anmeldung und der Einrichtung.", "{0} You can choose it after you sign in and finish the setup.", option.Description);
        var appOnly = settings.Integration == IntegrationMode.AppOnly;
        FolderRow.IsVisible = !appOnly;
        OnDemandRow.IsVisible = IgnoreRow.IsVisible = !appOnly;
        var files = SyncService.Files;
        var limit = settings.AppCacheLimitMegabytes * (1L << 20);
        CacheRow.Description = (files is null
            ? T("Dateien, die du in MatDrive öffnest, liegen hier, bis der Platz gebraucht wird.", "Files you open in MatDrive lie here until the space is needed.")
            : $"{Ui.FormatSize(files.CacheBytes)} in {FileCount(files.Files.Count)}" +
              (files.PendingChanges switch
              {
                  0 => "",
                  1 => T(", 1 Änderung wartet aufs Hochladen", ", 1 change waiting to upload"),
                  var pending => F(", {0} Änderungen warten aufs Hochladen", ", {0} changes waiting to upload", pending),
              }) +
              T(". Ältere Dateien gehen, wenn der Platz gebraucht wird; geänderte bleiben, bis sie hochgeladen sind.",
                ". Older files go when the space is needed; changed ones stay until they are uploaded."));
        CacheLimitChoice.SelectedIndex = Array.IndexOf(CacheLimits, (int)(limit >> 30)) is >= 0 and var index ? index : -1;
        CacheLimitChoice.IsEnabled = !locked;
        ClearCacheButton.IsEnabled = files is { Files.Count: > 0 };
    }

    /// <summary>
    /// A choice of "So erscheint MatDrive": what it does is said first (IntegrationService.Describe) – to "Nur in der App" with the question what happens to the
    /// folder (default: keep it), from "Nur in der App" through the setup's steps (folder, selection) – then switched (IntegrationService.ChangeAsync).
    /// </summary>
    private async Task ChooseIntegrationAsync(IntegrationMode target)
    {
        if (_isLoading || target == SettingsService.Get().Integration)
        {
            return;
        }

        var owner = Ui.WindowOf(this);
        IntegrationMessage.Hide();
        var change = await Task.Run(() => IntegrationService.Describe(target)); // it may look through the whole folder
        if (change.NeedsFolderSetup)
        {
            Load();
            Setup.SetupCoordinator.Show(owner, target);
            return;
        }

        var folderAfter = FolderAfterAppOnly.Keep;
        if (change.AsksAboutFolder)
        {
            var choice = await ConfirmDialog.ChooseAsync(owner, change.Title, change.Question, change.ConfirmText,
                [T("Ordner behalten – als normale Dateien, nicht mehr verbunden", "Keep the folder – as plain files, no longer connected"), T("Ordner in den Papierkorb legen", "Move the folder to the trash")]);
            if (choice is null)
            {
                Load();
                return;
            }

            folderAfter = choice == 1 ? FolderAfterAppOnly.Trash : FolderAfterAppOnly.Keep;
        }
        else
        {
            var question = change.SpaceWarning is { } warning ? $"{change.Question}\n\n{warning}" : change.Question;
            if (!await ConfirmDialog.AskAsync(owner, change.Title, question, change.ConfirmText))
            {
                Load();
                return;
            }
        }

        try
        {
            await IntegrationService.ChangeAsync(target, folderAfter);
            IntegrationMessage.Show(target switch
            {
                IntegrationMode.AppOnly => T("MatDrive ist jetzt nur in der App: nichts wird abgeglichen, Dateien öffnest du in MatDrive.",
                    "MatDrive is now only in the app: nothing is synced, you open files in MatDrive."),
                IntegrationMode.PlainFolder when change.DownloadFiles > 0 => T("MatDrive lädt jetzt herunter, was nur online war – danach ist der Ordner ein normaler Ordner.",
                    "MatDrive is now downloading what was online only – then the folder is a plain folder."),
                _ => F("So erscheint MatDrive jetzt: {0}.", "How MatDrive appears now: {0}.", IntegrationService.NameOf(target)),
            }, InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            IntegrationMessage.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private void OnClearCacheClick(object? sender, RoutedEventArgs e)
    {
        if (SyncService.Files is not { } files)
        {
            return;
        }

        var (removed, kept) = files.Clear();
        IntegrationMessage.Show(kept == 0
            ? F("Zwischenspeicher geleert ({0}).", "Cache cleared ({0}).", FileCount(removed))
            : F("{0} entfernt; ", "{0} removed; ", FileCount(removed)) + (kept == 1
                ? T("1 Datei bleibt (geändert und noch nicht hochgeladen, oder noch geöffnet).", "1 file stays (changed and not uploaded yet, or still open).")
                : F("{0} Dateien bleiben (geändert und noch nicht hochgeladen, oder noch geöffnet).", "{0} files stay (changed and not uploaded yet, or still open).", kept)),
            InfoSeverity.Info);
        Load();
    }

    /// <summary>"1 Datei", "3 Dateien".</summary>
    private static string FileCount(int count) => count == 1 ? T("1 Datei", "1 file") : F("{0} Dateien", "{0} files", count);

    /// <summary>"Dateien auf diesem Computer": what the choice means here and – when the platform could not – why every file lies in the folder.</summary>
    private void LoadLocalMode()
    {
        var view = LocalModeText.For(SettingsService.Get(), SyncService.LocalMode);
        FolderRow.Description = SyncService.Folder;
        OnDemandChoices.IsVisible = view.ShowChoices;
        OnDemandRow.Description = view.Description;
        if (view.Note is { } note)
        {
            OnDemandNote.Show(note, InfoSeverity.Warning);
        }
        else
        {
            OnDemandNote.Hide();
        }
    }

    private async void ChooseFilesOnDemand(RadioButton choice, bool filesOnDemand)
    {
        if (_isLoading || choice.IsChecked != true || SettingsService.Get().FilesOnDemand == filesOnDemand)
        {
            return;
        }

        Apply(() => SettingsService.Update(settings => settings with { FilesOnDemand = filesOnDemand }));
        if (SettingsService.Get().FilesOnDemand == filesOnDemand && AccountService.IsSignedIn)
        {
            await SyncService.RestartAsync();
            LoadLocalMode();
        }
    }

    private void Apply(Action change)
    {
        if (_isLoading)
        {
            return;
        }

        try
        {
            FormErrors.ShowError(this, null, "");
            PageMessage.Hide();
            change();
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
            Load();
        }
    }

    private void ShowError(string message, string? field)
    {
        if (!FormErrors.ShowError(this, field, message))
        {
            PageMessage.Show(message, InfoSeverity.Error);
        }
    }

    private void ShowAccountError(BusinessException exception)
    {
        if (!FormErrors.ShowError(this, exception.Field, exception.Message))
        {
            AccountMessage.Show(exception.Message, InfoSeverity.Error);
        }
    }

    // ---- the account ----

    /// <summary>The first way: the server shows a code, the browser opens, the person confirms it there; MatDrive waits (Abbrechen ends it).</summary>
    private async void OnBrowserSignInClick(object? sender, RoutedEventArgs e)
    {
        if (_browserSignIn is not null)
        {
            return;
        }

        AccountMessage.Hide();
        FormErrors.ShowError(this, null, "");
        _browserSignIn = new CancellationTokenSource();
        ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserSignInButton.IsEnabled = ShowAppPasswordButton.IsEnabled = false;
        try
        {
            if (await AccountService.SignInInBrowserAsync(ServerUrlBox.Text ?? "", DeviceNameBox.Text ?? "", code => Ui.Post(() => ShowBrowserCode(code)),
                    address =>
                    {
                        _browserAddress = address;
                        Ui.OpenExternal(address);
                    }, _browserSignIn.Token))
            {
                AccountMessage.Show(SignedInMessage(), InfoSeverity.Success);
                await Setup.SetupCoordinator.AfterSignInAsync(Ui.WindowOf(this));
            }
        }
        catch (BusinessException exception)
        {
            ShowAccountError(exception);
        }
        finally
        {
            _browserSignIn.Dispose();
            _browserSignIn = null;
            ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserSignInButton.IsEnabled = ShowAppPasswordButton.IsEnabled = true;
            ShowSignInWay(appPassword: false);
            LoadAccount();
        }
    }

    /// <summary>The code of a started sign-in in the browser, big, with the hint to confirm it there.</summary>
    internal void ShowBrowserCode(string code)
    {
        BrowserCodeText.Text = code;
        BrowserSignIn.IsVisible = AppPasswordSignIn.IsVisible = false;
        BrowserCode.IsVisible = true;
        FocusAfterLayout(CancelLinkButton);
    }

    /// <summary>The way to sign in: in the browser (first) or with e-mail and app password (second).</summary>
    internal void ShowSignInWay(bool appPassword)
    {
        BrowserCode.IsVisible = false;
        BrowserSignIn.IsVisible = !appPassword;
        AppPasswordSignIn.IsVisible = appPassword;
        BrowserSignInButton.IsDefault = !appPassword;
        AppPasswordSignInButton.IsDefault = appPassword;
    }

    private void OnShowAppPasswordClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(appPassword: true);
        FocusAfterLayout(string.IsNullOrEmpty(EmailBox.Text) ? EmailBox : AppPasswordBox);
    }

    private void OnShowBrowserSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(appPassword: false);
        FocusAfterLayout(BrowserSignInButton);
    }

    private static void FocusAfterLayout(Control control) =>
        Dispatcher.UIThread.Post(() => control.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);

    private void OnOpenLinkClick(object? sender, RoutedEventArgs e)
    {
        if (_browserAddress is not null)
        {
            Ui.OpenExternal(_browserAddress);
        }
    }

    private void OnCancelLinkClick(object? sender, RoutedEventArgs e) => _browserSignIn?.Cancel();

    private async void OnAppPasswordSignInClick(object? sender, RoutedEventArgs e)
    {
        AppPasswordSignInButton.IsEnabled = false;
        AccountMessage.Hide();
        try
        {
            FormErrors.ShowError(this, null, "");
            await AccountService.SignInWithAppPasswordAsync(ServerUrlBox.Text ?? "", EmailBox.Text ?? "", AppPasswordBox.Text ?? "", DeviceNameBox.Text ?? "");
            AppPasswordBox.Text = "";
            AccountMessage.Show(SignedInMessage(), InfoSeverity.Success);
            await Setup.SetupCoordinator.AfterSignInAsync(Ui.WindowOf(this));
        }
        catch (BusinessException exception)
        {
            ShowAccountError(exception);
        }
        finally
        {
            AppPasswordSignInButton.IsEnabled = true;
            LoadAccount();
        }
    }

    private static string SignedInMessage() => SetupService.IsRequiredNow
        ? T("Angemeldet. Richte jetzt ein, wo dein MatDrive liegt und was abgeglichen wird – vorher wird nichts synchronisiert.",
            "Signed in. Now set up where your MatDrive lies and what is synced – nothing is synced before that.")
        : T("Angemeldet. Dein MatDrive wird jetzt mit diesem Computer abgeglichen.", "Signed in. Your MatDrive is now synced with this computer.");

    private void OnSyncNowClick(object? sender, RoutedEventArgs e) => SyncService.Kick();

    private void OnOpenWebClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(AccountService.WebAddress(AccountService.Current));

    /// <summary>
    /// The sign-in expired: the sign-in shows again with the same server, device and address – WITHOUT signing out. The same account keeps its folder,
    /// selection, setup and state (AccountService.CompleteAsync); another account signs the old one out first.
    /// </summary>
    private void OnSignInAgainClick(object? sender, RoutedEventArgs e)
    {
        var account = AccountService.Current;
        _signingInAgain = true;
        ServerUrlBox.Text = account.ServerUrl;
        DeviceNameBox.Text = account.DeviceName;
        EmailBox.Text = account.Kind == ServerKind.MatDrive ? account.UserName : EmailBox.Text;
        ShowSignInWay(appPassword: false);
        LoadAccount();
        FocusAfterLayout(BrowserSignInButton);
    }

    private async void OnSignOutClick(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Abmelden?", "Sign out?"), LocalModeText.SignOutQuestion(SyncService.LocalMode, SyncService.IsFileProvider, SyncService.IsAppOnly), T("Abmelden", "Sign out"), isDestructive: true))
        {
            return;
        }

        await AccountService.SignOutAsync();
        AccountMessage.Show(T("Abgemeldet. Der Ordner ist geblieben.", "Signed out. The folder has stayed."), InfoSeverity.Info);
        LoadAccount();
    }

    // ---- the folder ----

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(SyncService.Folder);

    private async void OnChangeFolderClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("MatDrive-Ordner wählen (leer oder neu)", "Choose the MatDrive folder (empty or new)"), AllowMultiple = false });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            await SyncService.ChangeFolderAsync(path);
            PageMessage.Show(F("MatDrive gleicht jetzt in {0} ab. Der alte Ordner bleibt, wie er ist.", "MatDrive now syncs in {0}. The old folder stays as it is.", path), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
        }
    }

    // ---- updates ----

    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            ShowUpdateResult(await UpdateCoordinator.CheckAsync());
        }
        catch (BusinessException exception)
        {
            UpdateMessage.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
        }
    }

    private void ShowUpdateResult(UpdateCheckResult result)
    {
        _availableUpdate = result.Manifest;
        InstallUpdateButton.IsVisible = result is { IsUpdateAvailable: true, CanInstall: true }; // else the message names the way
        UpdateMessage.Show(result.Message, result.HasFailed ? InfoSeverity.Warning : result.IsUpdateAvailable ? InfoSeverity.Success : InfoSeverity.Info);
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null)
        {
            return;
        }

        InstallUpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = false;
        UpdateProgress.IsVisible = true;
        try
        {
            await UpdateCoordinator.InstallAsync(_availableUpdate, new Progress<double>(value => UpdateProgress.Value = value), showWindow: true);
        }
        catch (Exception exception)
        {
            // whatever went wrong (a blocked installer, a timeout, no right to write): say so here, the page stays usable for another try
            if (exception is not (BusinessException or HttpRequestException or IOException))
            {
                Log.Error("Installing the update failed", exception);
            }

            UpdateMessage.Show(F("Das Update ist fehlgeschlagen: {0}", "The update failed: {0}", exception.Message), InfoSeverity.Error);
            InstallUpdateButton.IsEnabled = true;
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            UpdateProgress.IsVisible = false;
        }
    }

    /// <summary>An app MatLauncher keeps up to date: its page in the launcher (MatLauncher docs/MANAGED-APPS.md).</summary>
    private void OnShowInLauncherClick(object? sender, RoutedEventArgs e) => LauncherLink.ShowInLauncher();

    private void OnReleasePageClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(UpdateService.ReleasePageUrl(AppInfo.IsLocalBuild ? "release" : AppInfo.Channel));

    private void OnOpenDataFolderClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(AppPaths.DataDirectory);

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Ui.OpenExternal(AppPaths.LogDirectory);
    }
}
