using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform.Mac;

namespace MatDriveDesktop.Core.Business;

/// <summary>
/// Whether the macOS app leaves the files to the system's File Provider (docs/DESIGN.md "macOS: File Provider"): only when the bundle carries the helper
/// <c>Contents/MacOS/matdrive-fpctl</c> and it is signed with the team's app group (<c>matdrive-fpctl info</c> succeeds – the release built and signed on the Mac).
/// An ad-hoc signed build (the CI's artefact, local tests) has neither: it syncs <c>~/MatDrive</c> with the engine as before.
/// </summary>
public static class FileProviderMode
{
    /// <summary>System Settings › General › Login Items &amp; Extensions (the File Providers are listed there).</summary>
    public const string SettingsUrl = "x-apple.systempreferences:com.apple.LoginItems-Settings.extension";

    public static string EnableHint => T("MatDrive im Finder einschalten: Systemeinstellungen › Allgemein › Anmeldeobjekte & Erweiterungen › Datei-Anbieter",
        "Turn on MatDrive in the Finder: System Settings › General › Login Items & Extensions › File Providers");

    public static string FinderDescription => T(
        "Der Finder zeigt MatDrive unter „Orte“. Dateien werden erst beim Öffnen geladen; Rechtsklick › „Herunterladen“ hält eine Datei oder einen Ordner auf " +
        "diesem Mac, „Download entfernen“ gibt den Platz wieder frei.",
        "The Finder shows MatDrive under “Locations”. Files are downloaded only when you open them; right-click › “Download Now” keeps a file or a folder on " +
        "this Mac, “Remove Download” frees the space again.");

    private static readonly object Gate = new();
    private static (string? Helper, bool Usable)? _probe;

    /// <summary>Tests: the helper as a fake (as if this were a signed Mac app); null = the real check.</summary>
    internal static Func<FileProviderControl?>? ControlForTests { get; set; }

    /// <summary>The decision: macOS, the helper in the bundle, and the helper signed with the app group.</summary>
    public static bool Decide(bool isMacOS, bool helperExists, bool helperSigned) => isMacOS && helperExists && helperSigned;

    /// <summary>The helper when the File Provider is to be used, else null (asked once per process: <c>info</c> costs a start of the helper).</summary>
    internal static FileProviderControl? Control()
    {
        if (ControlForTests is { } fake)
        {
            return fake();
        }

        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        var helper = FileProviderControl.HelperOf(MacAppBundle.Current);
        lock (Gate)
        {
            if (_probe is { } known && known.Helper == helper)
            {
                return known.Usable ? new FileProviderControl(helper!) : null;
            }
        }

        var exists = helper is not null && File.Exists(helper);
        var signed = false;
        if (exists)
        {
            try
            {
                signed = new FileProviderControl(helper!).Info().AppGroup.Length > 0;
            }
            catch (FileProviderException exception)
            {
                Log.Info($"matdrive-fpctl is there but not usable ({exception.Message}): the plain folder ~/MatDrive is synced");
            }
        }

        var usable = Decide(true, exists, signed);
        Log.Info(usable ? $"File Provider mode ({helper})" : "No File Provider (no signed matdrive-fpctl in the bundle): the plain folder is synced");
        lock (Gate)
        {
            _probe = (helper, usable);
        }

        return usable ? new FileProviderControl(helper!) : null;
    }

    /// <summary>The folder macOS makes for the domain: <c>~/Library/CloudStorage/MatDrive-&lt;display name without spaces&gt;</c> (macos/README.md).</summary>
    public static string PredictedFolder(string displayName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "CloudStorage", "MatDrive-" + displayName.Replace(" ", "", StringComparison.Ordinal));

    /// <summary>The account for the extension (null when the secret is gone).</summary>
    internal static FileProviderAccount? AccountFor(AccountSettings account, string? secret)
    {
        if (!account.IsSignedIn || string.IsNullOrEmpty(secret))
        {
            return null;
        }

        var device = account.DeviceName.Length > 0 ? account.DeviceName : AppInfo.MachineName;
        return account.Kind == ServerKind.MatCloud
            ? new FileProviderAccount(account.ServerUrl, FileProviderAccount.MatCloud, secret, null, null, device)
            : new FileProviderAccount(account.ServerUrl, FileProviderAccount.MatDrive, null, account.UserName, secret, device);
    }

    /// <summary>Sign-out: the domain goes (changes not uploaded yet are kept by the system in a folder it names) and the account file with it.</summary>
    public static void SignOut(AccountSettings account)
    {
        if (!account.IsSignedIn || Control() is not { } control)
        {
            return;
        }

        try
        {
            var preserved = control.RemoveDomain(account.Key);
            Log.Info(preserved is null ? "File Provider domain removed" : $"File Provider domain removed; changes not uploaded yet were kept in {preserved}");
        }
        catch (FileProviderException exception) when (exception.IsNoSuchDomain)
        {
        }
        catch (FileProviderException exception)
        {
            Log.Warning($"Removing the File Provider domain failed: {exception.Message}");
        }

        try
        {
            control.ClearAccount();
        }
        catch (FileProviderException exception)
        {
            Log.Warning($"Removing account.json failed: {exception.Message}");
        }
    }
}
