using System.Security.Cryptography;
using System.Text;
using MatCloud.Contract;
using MatDriveDesktop.Core.Drive;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the address of a server turned out to be.</summary>
public sealed record ServerProbe(ServerKind Kind, bool HasBrowserSignIn, string Url);

/// <summary>
/// The account (v1: one at a time): which kind of server an address is (<see cref="DetectAsync"/>: MatCloud first, then a standalone MatDrive), the sign-in in the
/// browser for both (MatCloud: its device sign-in of the app <c>drive</c>; MatDrive: <c>/api/v1/drive/device/start|poll</c> → an app password "MatDrive · &lt;computer&gt;"),
/// the sign-in with an app password typed by hand (an older MatDrive), the hand-over of MatLauncher, the sign-out. The secret is kept by <see cref="SecretService"/>;
/// the client of the files is <see cref="CreateClient"/>.
/// </summary>
public static class AccountService
{
    /// <summary>The default of the matcloud.info service.</summary>
    public const string DefaultServer = "https://matcloud.info";

    private const string SecretPrefix = "account:";

    /// <summary>Tests: the in-memory server every client talks to.</summary>
    internal static Func<HttpMessageHandler>? HandlerForTests { get; set; }

    /// <summary>The default sync folder: %USERPROFILE%\MatDrive, ~/MatDrive.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MatDrive");

    public static AccountSettings Current => SettingsService.Get().Account;

    public static bool IsSignedIn => Current.IsSignedIn;

    /// <summary>The folder of the account (the default when none was chosen).</summary>
    public static string FolderOf(AccountSettings account) => account.Folder.Length > 0 ? account.Folder : DefaultFolder;

    /// <summary>A short key of server + user (names the state database and the secret).</summary>
    public static string KeyOf(string serverUrl, string userName)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{serverUrl.TrimEnd('/').ToLowerInvariant()}|{userName.ToLowerInvariant()}"));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    /// <summary>The address as it is stored: https:// when it is missing, no trailing slash.</summary>
    public static string NormalizeServerUrl(string serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new BusinessException(T("Bitte die Adresse des Servers angeben.", "Please enter the server’s address."), nameof(AccountSettings.ServerUrl));
        }

        try
        {
            return MatCloudClient.NormalizeServerUrl(serverUrl);
        }
        catch (UriFormatException)
        {
            throw new BusinessException(T("Das ist keine gültige Adresse (z. B. https://matcloud.info oder https://drive.example.com).",
                "That isn’t a valid address (e.g. https://matcloud.info or https://drive.example.com)."), nameof(AccountSettings.ServerUrl));
        }
    }

    /// <summary>Asks the address what it is: a MatCloud (its /api/health says "matcloud"), a standalone MatDrive (/api/v1/drive/info), or neither (an error at the field).</summary>
    public static async Task<ServerProbe> DetectAsync(string serverUrl, CancellationToken ct = default)
    {
        var url = NormalizeServerUrl(serverUrl);
        using var client = new DriveClient(url, null, AppInfo.MachineName, HandlerForTests?.Invoke());
        try
        {
            var app = await client.GetPlatformAppAsync(ct);
            if (string.Equals(app, "matcloud", StringComparison.OrdinalIgnoreCase))
            {
                return new ServerProbe(ServerKind.MatCloud, true, url);
            }

            if (await client.GetServerInfoAsync(ct) is { } info)
            {
                return new ServerProbe(ServerKind.MatDrive, info.DeviceSignIn, url);
            }

            if (string.Equals(app, "matdrive", StringComparison.OrdinalIgnoreCase))
            {
                return new ServerProbe(ServerKind.MatDrive, false, url);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new BusinessException(F("Unter {0} antwortet kein Server ({1}).", "No server answers at {0} ({1}).", url, exception.Message), nameof(AccountSettings.ServerUrl));
        }

        throw new BusinessException(F("Unter {0} antwortet weder eine MatCloud noch ein MatDrive.", "Neither a MatCloud nor a MatDrive answers at {0}.", url), nameof(AccountSettings.ServerUrl));
    }

    /// <summary>
    /// Signs this computer in in the browser: <paramref name="onCode"/> shows the code, <paramref name="openAddress"/> opens the page where the person confirms it;
    /// then this waits until it is confirmed, refused or expired. False when <paramref name="ct"/> ended the wait.
    /// </summary>
    public static async Task<bool> SignInInBrowserAsync(string serverUrl, string deviceName, Action<string> onCode, Action<string> openAddress, CancellationToken ct = default)
    {
        AccessPolicy.EnsureCloudAllowed();
        AccessPolicy.EnsureConfigurationEditable();
        deviceName = CheckDeviceName(deviceName);
        var probe = await DetectAsync(serverUrl, ct);
        try
        {
            if (probe.Kind == ServerKind.MatCloud)
            {
                using var cloud = CloudClient.Create(probe.Url, null);
                var start = await cloud.StartLinkAsync(deviceName, ct);
                onCode(start.Code);
                openAddress(start.VerificationUrl);
                var login = await cloud.WaitForLinkAsync(start, ct);
                await CompleteAsync(ServerKind.MatCloud, probe.Url, login.Account.UserName, login.Account.DisplayName, login.Account.DeviceName, login.DeviceId, login.Token);
                return true;
            }

            if (!probe.HasBrowserSignIn)
            {
                throw new BusinessException(T("Dieser MatDrive kennt die Anmeldung im Browser noch nicht – bitte mit E-Mail und App-Passwort anmelden.",
                    "This MatDrive doesn’t support signing in in the browser yet – please sign in with your e-mail and an app password."),
                    nameof(AccountSettings.ServerUrl));
            }

            using var drive = new DriveClient(probe.Url, null, deviceName, HandlerForTests?.Invoke());
            var device = await drive.StartDeviceSignInAsync(deviceName, ct);
            onCode(device.UserCode);
            openAddress(device.VerificationUrl);
            var until = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, device.ExpiresIn));
            var interval = TimeSpan.FromSeconds(Math.Clamp(device.Interval, 1, 30));
            while (true)
            {
                await Task.Delay(interval, ct);
                DriveDevicePoll poll;
                try
                {
                    poll = await drive.PollDeviceSignInAsync(device.DeviceCode, ct);
                }
                catch (DriveApiException exception) when ((int)exception.Status == 410)
                {
                    throw new BusinessException(T("Der Code ist abgelaufen – bitte noch einmal anmelden.", "The code has expired – please sign in again."));
                }
                catch (DriveApiException exception) when ((int)exception.Status == 403)
                {
                    throw new BusinessException(T("Die Anmeldung wurde im Browser abgelehnt.", "The sign-in was declined in the browser."));
                }

                if (poll.Status == "done" && poll.Email is { Length: > 0 } email && poll.AppPassword is { Length: > 0 } password)
                {
                    await CompleteAsync(ServerKind.MatDrive, probe.Url, email, poll.Name ?? email, deviceName, 0, password);
                    return true;
                }

                if (DateTimeOffset.UtcNow > until)
                {
                    throw new BusinessException(T("Der Code ist abgelaufen – bitte noch einmal anmelden.", "The code has expired – please sign in again."));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (CloudException exception)
        {
            throw new BusinessException(exception.Message, nameof(AccountSettings.ServerUrl));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            throw new BusinessException(F("Der Server unter {0} ist nicht erreichbar ({1}).", "The server at {0} can’t be reached ({1}).", probe.Url, exception.Message), nameof(AccountSettings.ServerUrl));
        }
        catch (DriveApiException exception)
        {
            throw new BusinessException(exception.Message, nameof(AccountSettings.ServerUrl));
        }
    }

    /// <summary>Signs in at a standalone MatDrive with the e-mail address and an app password (made in MatDrive under Konto › App-Passwörter); checked with one request.</summary>
    public static async Task SignInWithAppPasswordAsync(string serverUrl, string email, string appPassword, string deviceName, CancellationToken ct = default)
    {
        AccessPolicy.EnsureCloudAllowed();
        AccessPolicy.EnsureConfigurationEditable();
        var url = NormalizeServerUrl(serverUrl);
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new BusinessException(T("Bitte die E-Mail-Adresse angeben.", "Please enter the e-mail address."), nameof(AccountSettings.UserName));
        }

        if (string.IsNullOrWhiteSpace(appPassword))
        {
            throw new BusinessException(T("Bitte das App-Passwort angeben.", "Please enter the app password."), "AppPassword");
        }

        deviceName = CheckDeviceName(deviceName);
        using var client = new DriveClient(url, new DriveCredentials.AppPassword(email.Trim(), appPassword.Trim()), deviceName, HandlerForTests?.Invoke());
        try
        {
            await client.GetQuotaAsync(ct);
        }
        catch (DriveApiException exception) when (exception.IsUnauthorized)
        {
            throw new BusinessException(T("E-Mail-Adresse oder App-Passwort stimmen nicht.", "The e-mail address or app password is wrong."), "AppPassword");
        }
        catch (DriveApiException exception)
        {
            throw new BusinessException(exception.Message, nameof(AccountSettings.ServerUrl));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            throw new BusinessException(F("Der Server unter {0} ist nicht erreichbar ({1}).", "The server at {0} can’t be reached ({1}).", url, exception.Message), nameof(AccountSettings.ServerUrl));
        }

        await CompleteAsync(ServerKind.MatDrive, url, email.Trim(), email.Trim(), deviceName, 0, appPassword.Trim());
    }

    /// <summary>
    /// At start: the sign-in MatLauncher left when it installed MatDrive (<see cref="CloudHandoff"/>, app <c>drive</c>). Used once; kept when the cloud did not answer.
    /// Returns the account it signed in with, or null. Never throws.
    /// </summary>
    public static async Task<string?> ConnectFromLauncherAsync(CancellationToken ct = default)
    {
        if (IsSignedIn || AccessPolicy.IsCloudDisabled)
        {
            CloudHandoff.Remove(CloudApps.Drive);
            return null;
        }

        if (CloudHandoff.Find(CloudApps.Drive) is not { } handoff)
        {
            return null;
        }

        string url;
        DeviceLoginResponse? login;
        try
        {
            url = NormalizeServerUrl(handoff.ServerUrl);
            using var client = CloudClient.Create(url, null);
            login = await client.RedeemHandoffAsync(handoff, ct);
        }
        catch (BusinessException)
        {
            CloudHandoff.Remove(CloudApps.Drive);
            return null;
        }
        catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Log.Warning($"The sign-in of MatLauncher could not be fetched ({exception.Message}); trying again at the next start");
            return null;
        }

        CloudHandoff.Remove(CloudApps.Drive);
        if (login is null || IsSignedIn)
        {
            return null;
        }

        await CompleteAsync(ServerKind.MatCloud, url, login.Account.UserName, login.Account.DisplayName, login.Account.DeviceName, login.DeviceId, login.Token);
        Log.Info("Signed in with the sign-in of MatLauncher");
        return login.Account.DisplayName.Length > 0 ? login.Account.DisplayName : login.Account.UserName;
    }

    /// <summary>
    /// Signs out: the sync stops, a MatCloud forgets the device, the secret goes. The folder stays as it is (just disconnected) unless
    /// <paramref name="removeFolder"/> – then it goes into the system's trash. The state database goes.
    /// </summary>
    public static async Task SignOutAsync(bool removeFolder = false)
    {
        var account = Current;
        await SyncService.StopAsync();
        FilesOnDemand.Release(account); // Windows: the cloud folder becomes a plain folder (what was only online goes, the rest stays)
        FileProviderMode.SignOut(account); // macOS with the File Provider: the domain and account.json go
        ShellIntegration.Unregister(); // Windows: MatDrive leaves the Explorer's context menu
        FolderCache.Clear(); // the listings of the "Dateien" page belong to the account
        if (account.Kind == ServerKind.MatCloud && account.IsSignedIn && await Task.Run(() => ReadSecret(account)) is { } token)
        {
            try
            {
                using var client = CloudClient.Create(account.ServerUrl, token);
                await client.LogoutAsync(CancellationToken.None);
            }
            catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException)
            {
                Log.Warning($"Logout at the cloud failed ({exception.Message}); signing out here");
            }
        }

        if (account.IsSignedIn)
        {
            SecretService.Forget(SecretPrefix + account.Key);
            SyncService.DeleteStateDb(account);
            var trashed = AppFiles.Discard(SyncService.CacheFolder(account), SyncService.RecycleBin()); // files opened in the app: changes not uploaded go to the trash
            if (trashed > 0)
            {
                Log.Warning($"{trashed} files changed in the app and not uploaded were moved into the trash");
            }
        }

        var folder = FolderOf(account);
        SettingsService.UpdateAccount(_ => new AccountSettings { Folder = account.Folder });
        if (removeFolder && Directory.Exists(folder))
        {
            SyncService.RecycleBin().Recycle(folder);
        }

        Log.Info("Signed out");
    }

    /// <summary>Linux: this computer is signed in, but the keyring with its sign-in is closed (a computer that signs in without a password).</summary>
    internal static bool IsLocked(AccountSettings account) => account.IsSignedIn && TokenStore.IsLocked(SecretPrefix + account.Key);

    internal static string KeyringLocked => T("Schlüsselbund gesperrt – zum Entsperren die App neu starten", "Keyring locked – restart the app to unlock it");

    /// <summary>The client of the files for the account (null when not signed in, or the secret is gone or <see cref="IsLocked"/>).</summary>
    public static DriveClient? CreateClient(AccountSettings account)
    {
        if (IsLocked(account))
        {
            _ = TokenStore.UnlockAsync(SecretPrefix + account.Key); // the desktop asks for the password of the keyring; nobody waits for the answer here
            return null;
        }

        if (!account.IsSignedIn || ReadSecret(account) is not { } secret)
        {
            return null;
        }

        DriveCredentials credentials = account.Kind == ServerKind.MatCloud
            ? new DriveCredentials.Token(secret)
            : new DriveCredentials.AppPassword(account.UserName, secret);
        return new DriveClient(account.ServerUrl, credentials, account.DeviceName.Length > 0 ? account.DeviceName : AppInfo.MachineName, HandlerForTests?.Invoke());
    }

    /// <summary>The address of the drive in the browser.</summary>
    public static string WebAddress(AccountSettings account) => account.Kind == ServerKind.MatCloud ? account.ServerUrl + "/Drive" : account.ServerUrl;

    /// <summary>A fresh request confirmed the 401: the sign-in expired (the account stays named until the person signs in again or out).</summary>
    internal static void MarkExpired() => SettingsService.UpdateAccount(account => account with { IsExpired = true });

    private static string? ReadSecret(AccountSettings account) => SecretService.Read(SecretPrefix + account.Key);

    /// <summary>The secret of the account for the macOS File Provider's account.json (never logged).</summary>
    internal static string? SecretOf(AccountSettings account) => ReadSecret(account);

    /// <summary>
    /// The end of every sign-in. The same account signed in again (e.g. after the sign-in expired) keeps everything: folder, selection, setup, the state
    /// database and – on Windows – the cloud folder, so nothing is listed, hashed or downloaded again. Another account signs the previous one out first
    /// (its secret, state database and cloud folder go; the folder stays), then starts with the setup.
    /// </summary>
    private static async Task CompleteAsync(ServerKind kind, string url, string userName, string displayName, string deviceName, long deviceId, string secret)
    {
        if (Current.IsSignedIn && Current.Key != KeyOf(url, userName))
        {
            Log.Info("Another account signs in: the previous one is signed out first");
            await SignOutAsync();
        }

        var previous = Current;
        var sameAccount = previous.IsSignedIn && previous.Key == KeyOf(url, userName);
        var account = new AccountSettings
        {
            Kind = kind,
            ServerUrl = url,
            UserName = userName,
            DisplayName = displayName,
            DeviceName = deviceName,
            DeviceId = deviceId,
            Folder = previous.Folder,
            SelectionMode = sameAccount ? previous.SelectionMode : FolderSelectionMode.Exclude,
            ExcludedFolderIds = sameAccount ? previous.ExcludedFolderIds : [],
            IncludedFolderIds = sameAccount ? previous.IncludedFolderIds : [],
            SyncRootPath = previous.SyncRootPath,
            // a new account (or the first sign-in) goes through the setup before anything is synced; the same account signed in again keeps its state
            SetupCompleted = sameAccount ? previous.SetupCompleted : false,
        };
        SecretService.Save(SecretPrefix + account.Key, secret);
        SettingsService.UpdateAccount(_ => account);
        Log.Info($"Signed in at {url} ({kind})");
    }

    private static string CheckDeviceName(string deviceName)
    {
        deviceName = string.IsNullOrWhiteSpace(deviceName) ? AppInfo.MachineName : deviceName.Trim();
        if (deviceName.Length > CloudContract.MaxDeviceNameLength)
        {
            throw new BusinessException(F("Der Gerätename ist zu lang (höchstens {0} Zeichen).", "The device name is too long (at most {0} characters).", CloudContract.MaxDeviceNameLength), nameof(AccountSettings.DeviceName));
        }

        return deviceName;
    }
}
