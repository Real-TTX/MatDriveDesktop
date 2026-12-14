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
        NotifySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { NotifyOnChanges = NotifySwitch.IsChecked == true }));
        UploadLimitBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { UploadLimitKilobytes = (int)(UploadLimitBox.Value ?? 0) }));
        DownloadLimitBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { DownloadLimitKilobytes = (int)(DownloadLimitBox.Value ?? 0) }));
        CheckUpdatesSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { CheckForUpdates = CheckUpdatesSwitch.IsChecked == true }));
        AutoInstallSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = AutoInstallSwitch.IsChecked == true }));
        OnDemandChoice.IsCheckedChanged += (_, _) => ChooseFilesOnDemand(OnDemandChoice, true);
        AllLocalChoice.IsCheckedChanged += (_, _) => ChooseFilesOnDemand(AllLocalChoice, false);
        IgnoreRow.Description = string.Join(", ", IgnoreRules.Patterns) + " – und Namen, die Windows oder der Server nicht erlauben (< > : \" / \\ | ? *, Punkt oder Leerzeichen am Ende): sie stehen unter Aktivität.";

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
            NotifySwitch.IsChecked = settings.NotifyOnChanges;
            UploadLimitBox.Value = settings.UploadLimitKilobytes;
            DownloadLimitBox.Value = settings.DownloadLimitKilobytes;
            foreach (var control in new Control[] { TraySwitch, ThemeChoice, NotifySwitch, UploadLimitBox, DownloadLimitBox, ChangeFolderButton })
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
            LoadLocalMode();

            CheckUpdatesSwitch.IsChecked = settings.CheckForUpdates;
            AutoInstallSwitch.IsChecked = settings.InstallUpdatesAutomatically;
            InstalledVersionText.Text = MatVersion.Value(AppInfo.Version, AppInfo.Channel);
            ChannelText.Text = AppInfo.Channel switch
            {
                "release" => "Release (Branch main)",
                "nightly" => "Nightly (Branch dev)",
                _ => "Lokaler Build – keine Updates",
            };
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            CheckUpdatesSwitch.IsEnabled = AutoInstallSwitch.IsEnabled = UpdateService.CanUpdate && !locked;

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
            AccountMessage.Show("Von deiner Organisation festgelegt: die Anmeldung an einem Server ist ausgeschaltet (Richtlinie DisableCloud).", InfoSeverity.Warning);
        }
        else if (account.IsSignedIn && account.IsExpired)
        {
            AccountMessage.Show("Die Anmeldung ist abgelaufen – bitte neu anmelden. Der Ordner bleibt, wie er ist.", InfoSeverity.Warning);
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
        ? "Angemeldet. Richte jetzt ein, wo dein MatDrive liegt und was abgeglichen wird – vorher wird nichts synchronisiert."
        : "Angemeldet. Dein MatDrive wird jetzt mit diesem Computer abgeglichen.";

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
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Abmelden?", LocalModeText.SignOutQuestion(SyncService.LocalMode, SyncService.IsFileProvider), "Abmelden", isDestructive: true))
        {
            return;
        }

        await AccountService.SignOutAsync();
        AccountMessage.Show("Abgemeldet. Der Ordner ist geblieben.", InfoSeverity.Info);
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

        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "MatDrive-Ordner wählen (leer oder neu)", AllowMultiple = false });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            SettingsService.SetFolder(path);
            await SyncService.RestartAsync();
            PageMessage.Show($"MatDrive gleicht jetzt in {path} ab. Der alte Ordner bleibt, wie er ist.", InfoSeverity.Success);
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
        InstallUpdateButton.IsVisible = result.IsUpdateAvailable;
        UpdateMessage.Show(result.Message, result.IsUpdateAvailable ? InfoSeverity.Success : InfoSeverity.Info);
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

            UpdateMessage.Show($"Das Update ist fehlgeschlagen: {exception.Message}", InfoSeverity.Error);
            InstallUpdateButton.IsEnabled = true;
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            UpdateProgress.IsVisible = false;
        }
    }

    private void OnReleasePageClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(UpdateService.ReleasePageUrl(AppInfo.IsLocalBuild ? "release" : AppInfo.Channel));

    private void OnOpenDataFolderClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(AppPaths.DataDirectory);

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Ui.OpenExternal(AppPaths.LogDirectory);
    }
}
