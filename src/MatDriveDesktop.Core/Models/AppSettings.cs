using System.Text.Json.Serialization;

namespace MatDriveDesktop.Core.Models;

public enum ThemeChoice
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>How dense the file list of "Dateien" is (Einstellungen › Allgemein › Dichte).</summary>
public enum ListDensity
{
    /// <summary>"Kompakt" (the default): flat rows of about 32 px with hairlines between them, like the Explorer and the Finder.</summary>
    Compact = 0,

    /// <summary>"Normal": every row a card with a gap (the look of the other lists).</summary>
    Normal = 1,
}

/// <summary>The settings of this computer (settings.json). Only <see cref="Business.SettingsService"/> (and the account part <see cref="Business.AccountService"/>) writes them.</summary>
public sealed record AppSettings
{
    public ThemeChoice Theme { get; init; } = ThemeChoice.System;

    /// <summary>The language of the program: null = the system's (German for a German system, else English), "de" or "en" (MatDesktop's MatLanguage; takes effect at the next start).</summary>
    public string? Language { get; init; }

    /// <summary>The density of the file list of "Dateien" (Aktivität and the dialogs keep their cards).</summary>
    public ListDensity FileListDensity { get; init; } = ListDensity.Compact;

    // ---- Sync -------------------------------------------------------------------------------------------------------

    /// <summary>The upload limit in KB/s (0: no limit).</summary>
    public int UploadLimitKilobytes { get; init; }

    /// <summary>The download limit in KB/s (0: no limit).</summary>
    public int DownloadLimitKilobytes { get; init; }

    /// <summary>A notification when files changed elsewhere arrived (off by default: only problems are announced).</summary>
    public bool NotifyOnChanges { get; init; }

    /// <summary>The sync is paused until then (null: not paused; <see cref="DateTimeOffset.MaxValue"/>: until "Fortsetzen").</summary>
    public DateTimeOffset? PausedUntil { get; init; }

    /// <summary>
    /// Windows: "Dateien bei Bedarf" (on, the default: placeholders, the bytes come when a file is opened) or "Alle Dateien herunterladen" (off: every file is kept
    /// here). Without the platform's support the full sync is used anyway (<see cref="Business.FilesOnDemand.Current"/> says why).
    /// </summary>
    public bool FilesOnDemand { get; init; } = true;

    /// <summary>
    /// "So erscheint MatDrive auf diesem Computer": in Explorer / Finder (the default: Windows' cloud folder, macOS' File Provider when the app has it), a plain
    /// synced folder without any shell integration, or only in the app (no local folder, nothing synced: <see cref="Business.AppFiles"/>). Changed only through
    /// <see cref="Business.IntegrationService"/> or the setup.
    /// </summary>
    public IntegrationMode Integration { get; init; } = IntegrationMode.Integrated;

    /// <summary>The most the cache of files opened in the app may hold (MB); files with changes not uploaded yet are never removed.</summary>
    public int AppCacheLimitMegabytes { get; init; } = 5120;

    // ---- Start ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The window was shown once. The first start after the setup (which starts MatDrive in the tray) opens the window for the sign-in; later starts in the background
    /// (autostart, after an update) stay in the tray.
    /// </summary>
    public bool WindowShownOnce { get; init; }

    // ---- Updates ----------------------------------------------------------------------------------------------------

    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Full auto update: install new versions without asking (on by default, the setup offers it).</summary>
    public bool InstallUpdatesAutomatically { get; init; } = true;

    /// <summary>
    /// "Anwendung ins Tray minimieren" (installer.json, Einstellungen › Allgemein): on, the icon in the tray (macOS: the menu bar, in the Dock only while the window is
    /// open) and closing the window only hides it; off, no tray icon, closing the window ends MatDrive. On by default: the folder is synced only while MatDrive runs.
    /// </summary>
    public bool MinimizeToTray { get; init; } = true;

    // ---- Remembered -------------------------------------------------------------------------------------------------

    /// <summary>Size of the main window (device-independent pixels).</summary>
    public double WindowWidth { get; init; } = 1080;

    public double WindowHeight { get; init; } = 740;

    /// <summary>The menu at the left of the main window is folded to its icons.</summary>
    public bool IsSidebarCollapsed { get; init; }

    /// <summary>The secrets of this device, protected for this user (Windows DPAPI; macOS: the Keychain, here empty).</summary>
    public IReadOnlyDictionary<string, string> ProtectedSecrets { get; init; } = new Dictionary<string, string>();

    /// <summary>The account this computer syncs with (v1: one at a time).</summary>
    public AccountSettings Account { get; init; } = new();
}

/// <summary>How MatDrive appears on this computer (<see cref="AppSettings.Integration"/>, <see cref="Business.IntegrationService"/>).</summary>
public enum IntegrationMode
{
    /// <summary>
    /// "Im Explorer / Finder (empfohlen)": Windows – the folder is a cloud sync root (files on demand or every file, the navigation pane, the status of each file);
    /// macOS – the system's File Provider when the signed app has it, else the plain folder.
    /// </summary>
    Integrated = 0,

    /// <summary>"Normaler Ordner": every selected file in a plain folder, no shell integration at all (no sync root, no File Provider domain).</summary>
    PlainFolder = 1,

    /// <summary>"Nur in der App": no local sync folder, the engine does not run; files are opened from the app through a cache (<see cref="Business.AppFiles"/>).</summary>
    AppOnly = 2,
}

/// <summary>Which kind of server the account lives on.</summary>
public enum ServerKind
{
    /// <summary>A MatCloud (matcloud.info or self-hosted): the device token of the app <c>drive</c> (Bearer).</summary>
    MatCloud = 1,

    /// <summary>A standalone MatDrive: the address and an app password (HTTP Basic).</summary>
    MatDrive = 2,
}

/// <summary>
/// The account and its sync folder. The secret (MatCloud: the device token, MatDrive: the app password) is kept by <see cref="Business.SecretService"/> (DPAPI /
/// Keychain), never in here.
/// </summary>
public sealed record AccountSettings
{
    public ServerKind Kind { get; init; } = ServerKind.MatCloud;

    /// <summary>The address of the server, e.g. https://matcloud.info. Empty = not signed in.</summary>
    public string ServerUrl { get; init; } = "";

    /// <summary>MatCloud: the user name; MatDrive: the e-mail address (the user of HTTP Basic).</summary>
    public string UserName { get; init; } = "";

    public string DisplayName { get; init; } = "";

    /// <summary>The name of this device as the server knows it ("PC-TERMINAL").</summary>
    public string DeviceName { get; init; } = "";

    /// <summary>MatCloud: the id of the device (0 for a MatDrive).</summary>
    public long DeviceId { get; init; }

    /// <summary>The synced folder (empty: <see cref="Business.AccountService.DefaultFolder"/>).</summary>
    public string Folder { get; init; } = "";

    /// <summary>
    /// Selective sync, the switch "Neue Ordner automatisch synchronisieren": <see cref="FolderSelectionMode.Exclude"/> (on, the default – also every setting written
    /// before the switch existed, 0.1.6 and older) keeps <see cref="ExcludedFolderIds"/>, <see cref="FolderSelectionMode.Include"/> (off) keeps
    /// <see cref="IncludedFolderIds"/>.
    /// </summary>
    public FolderSelectionMode SelectionMode { get; init; } = FolderSelectionMode.Exclude;

    /// <summary>
    /// Mode <see cref="FolderSelectionMode.Exclude"/>: the remote folders (ids) that are NOT on this computer – the top-most unticked folders of the tree
    /// (<see cref="Business.FolderSelection"/>). Everything else is synced, also folders that appear later inside an included or partly included folder.
    /// </summary>
    public IReadOnlyList<long> ExcludedFolderIds { get; init; } = [];

    /// <summary>
    /// Mode <see cref="FolderSelectionMode.Include"/>: the remote folders (ids) that ARE on this computer with everything in them – the top-most fully ticked folders.
    /// The folders above them are partial (synced, their loose files too); a folder that appears later next to them is not synced.
    /// </summary>
    public IReadOnlyList<long> IncludedFolderIds { get; init; } = [];

    /// <summary>The selection as the engine reads it.</summary>
    [JsonIgnore]
    public SyncSelection Selection => SyncSelection.Of(SelectionMode, SelectionMode == FolderSelectionMode.Include ? IncludedFolderIds : ExcludedFolderIds);

    /// <summary>
    /// The first-start setup (<see cref="Business.SetupService"/>: folder, selection, files on demand) is done: only then the sync starts. False right after a sign-in
    /// of a new account; null = settings written before the setup existed (release 0.1.4 and older, an installation that syncs already) – counts as done.
    /// </summary>
    public bool? SetupCompleted { get; init; }

    /// <summary>A server answered 401 on a fresh request: the sign-in expired; the account stays named until the person signs in again or out.</summary>
    public bool IsExpired { get; init; }

    /// <summary>Windows: the folder registered as a cloud sync root for this account (files on demand); empty = none. Released at sign-out and uninstall.</summary>
    public string SyncRootPath { get; init; } = "";

    public bool IsSignedIn => ServerUrl.Length > 0 && UserName.Length > 0;

    /// <summary>The key of the account: names its state database (<c>sync-&lt;key&gt;.db</c>) and its secret.</summary>
    public string Key => Business.AccountService.KeyOf(ServerUrl, UserName);
}
