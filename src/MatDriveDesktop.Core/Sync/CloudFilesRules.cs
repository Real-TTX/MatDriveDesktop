using System.Globalization;
using System.Text;

namespace MatDriveDesktop.Core.Sync;

/// <summary>
/// The identity of a placeholder (Windows files on demand): what the server's item is that the placeholder stands for – the item id, its ETag and SHA-256. The Cloud
/// Files API keeps it with the file (<c>CfCreatePlaceholders</c> / <c>CfUpdatePlaceholder</c>) and hands it to the FETCH_DATA callback, so the bytes of exactly that
/// version are streamed. A folder has the id only. Stored as UTF-8 text <c>v1|f|&lt;id&gt;|&lt;sha256&gt;|&lt;etag&gt;</c> (the ETag last: it may contain anything).
/// </summary>
public sealed record PlaceholderIdentity(long ItemId, bool IsFolder, string? ETag, string? Sha256)
{
    /// <summary>The Cloud Files API keeps at most 4 KB of identity per placeholder.</summary>
    public const int MaxBytes = 4096;

    public static PlaceholderIdentity ForFile(long itemId, string? eTag, string? sha256) => new(itemId, false, eTag, sha256);

    public static PlaceholderIdentity ForFolder(long itemId) => new(itemId, true, null, null);

    public byte[] ToBytes()
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"v1|{(IsFolder ? 'd' : 'f')}|{ItemId}|{Sha256 ?? ""}|{ETag ?? ""}");
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxBytes)
        {
            throw new ArgumentException("The identity of the placeholder is too long (the ETag of the server is longer than 4 KB).");
        }

        return bytes;
    }

    /// <summary>The identity in <paramref name="bytes"/>, or null when it is none of ours (another provider, an older format, empty).</summary>
    public static PlaceholderIdentity? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return null;
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        var parts = text.Split('|', 5);
        if (parts.Length != 5 || parts[0] != "v1" || parts[1] is not ("f" or "d")
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        return new PlaceholderIdentity(id, parts[1] == "d", parts[4].Length > 0 ? parts[4] : null, parts[3].Length > 0 ? parts[3] : null);
    }
}

/// <summary>How the local side keeps the files.</summary>
public enum LocalMode
{
    /// <summary>A plain folder with every file (macOS without the File Provider, a volume or Windows that cannot do files on demand).</summary>
    FullSync,

    /// <summary>Windows files on demand: placeholders, the bytes come when a file is opened ("Dateien bei Bedarf").</summary>
    OnDemand,

    /// <summary>A cloud sync root too, but the root is pinned: every file is downloaded ("Alle Dateien herunterladen").</summary>
    AllLocal,
}

/// <summary>What the computer offers for files on demand (the input of <see cref="CloudFilesRules.Decide"/>).</summary>
public sealed record OnDemandPlatform(bool IsWindows, Version OsVersion, string? FileSystem, bool IsNetworkDrive);

/// <summary>The local mode chosen and, when it is not what the setting asked for, why (shown in Einstellungen › Einbindung).</summary>
public sealed record LocalModeDecision(LocalMode Mode, string? Note)
{
    public bool IsCloudSyncRoot => Mode is LocalMode.OnDemand or LocalMode.AllLocal;
}

/// <summary>What a scan does about a placeholder's pin state (Explorer: "Immer auf diesem Gerät behalten" / "Speicherplatz freigeben").</summary>
public enum PinAction
{
    None,

    /// <summary>Pinned but not here: download it (<c>CfHydratePlaceholder</c>).</summary>
    Hydrate,

    /// <summary>"Speicherplatz freigeben" on a file that is here and in sync: drop its bytes (<c>CfDehydratePlaceholder</c>), then forget the unpin.</summary>
    Dehydrate,

    /// <summary>Unpinned and not here already (or not in sync: its change goes up first): only forget the unpin, so that opening the file keeps it here.</summary>
    ClearUnpin,
}

/// <summary>
/// The rules of the Windows files on demand that need no Windows (unit-tested everywhere): which mode a folder gets, the attributes of a placeholder, what a scan
/// does about pins, the paths of the callbacks, the 4 KB pieces of a transfer, the id of the sync root and its recycle-bin page.
/// </summary>
public static class CloudFilesRules
{
    /// <summary>Windows 10 1809: the Cloud Files API as MatDrive uses it.</summary>
    public static readonly Version MinimumWindows = new(10, 0, 17763);

    /// <summary>TRANSFER_DATA wants offsets and lengths in 4 KB steps (the last piece of the file may be shorter).</summary>
    public const int TransferAlignment = 4096;

    // file attributes of the Cloud Files API (winnt.h)
    public const uint AttributeReadOnly = 0x1;
    public const uint AttributeDirectory = 0x10;
    public const uint AttributeNormal = 0x80;
    public const uint AttributeReparsePoint = 0x400;
    public const uint AttributeOffline = 0x1000;
    public const uint AttributePinned = 0x80000;
    public const uint AttributeUnpinned = 0x100000;
    public const uint AttributeRecallOnOpen = 0x40000;
    public const uint AttributeRecallOnDataAccess = 0x400000;

    /// <summary>IO_REPARSE_TAG_CLOUD and its sixteen variants (IO_REPARSE_TAG_CLOUD_1 … _F).</summary>
    public static bool IsCloudReparseTag(uint tag) => (tag & 0xFFFF0FFF) == 0x9000001A;

    /// <summary>The bytes are not (all) here: a dehydrated or partly hydrated placeholder.</summary>
    public static bool IsDehydrated(uint attributes) => (attributes & (AttributeRecallOnDataAccess | AttributeOffline | AttributeRecallOnOpen)) != 0;

    public static bool IsPinned(uint attributes) => (attributes & AttributePinned) != 0;

    public static bool IsUnpinned(uint attributes) => (attributes & AttributeUnpinned) != 0;

    /// <summary>
    /// The mode of the folder: files on demand when the setting wants them (or "Alle Dateien herunterladen" = a sync root with the root pinned) and the platform
    /// can – Windows 10 1809 or newer, an NTFS volume, no network drive; otherwise a plain full sync with the reason.
    /// </summary>
    public static LocalModeDecision Decide(OnDemandPlatform platform, bool filesOnDemand)
    {
        var wanted = filesOnDemand ? LocalMode.OnDemand : LocalMode.AllLocal;
        if (!platform.IsWindows)
        {
            return new LocalModeDecision(LocalMode.FullSync, null);
        }

        if (platform.OsVersion < MinimumWindows)
        {
            return new LocalModeDecision(LocalMode.FullSync, T("Dateien bei Bedarf brauchen Windows 10 Version 1809 oder neuer – hier liegt jede Datei im Ordner.", "Files on demand need Windows 10 version 1809 or later – here every file is in the folder."));
        }

        if (platform.IsNetworkDrive)
        {
            return new LocalModeDecision(LocalMode.FullSync, T("Der Ordner liegt auf einem Netzlaufwerk: dort gibt es keine Dateien bei Bedarf – jede Datei liegt im Ordner.", "The folder is on a network drive: there are no files on demand there – every file is in the folder."));
        }

        if (!string.Equals(platform.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            var system = string.IsNullOrEmpty(platform.FileSystem) ? T("Dieses Laufwerk", "This drive") : F("Das Laufwerk ({0})", "The drive ({0})", platform.FileSystem);
            return new LocalModeDecision(LocalMode.FullSync, F("{0} kann keine Dateien bei Bedarf (nur NTFS) – jede Datei liegt im Ordner.", "{0} can’t do files on demand (NTFS only) – every file is in the folder.", system));
        }

        return new LocalModeDecision(wanted, null);
    }

    /// <summary>Windows refused the folder as a cloud folder: the full sync with the reason.</summary>
    public static LocalModeDecision Refused(string reason) =>
        new(LocalMode.FullSync, F("Windows hat den Ordner nicht als Cloud-Ordner angenommen ({0}) – jede Datei liegt im Ordner.", "Windows didn’t accept the folder as a cloud folder ({0}) – every file is in the folder.", reason));

    /// <summary>What a scan does about a placeholder's pin (only placeholders; <paramref name="inSync"/> = the platform says it equals the server's version).</summary>
    public static PinAction PinActionFor(uint attributes, bool inSync)
    {
        var dehydrated = IsDehydrated(attributes);
        if (IsUnpinned(attributes))
        {
            return !dehydrated && inSync ? PinAction.Dehydrate : PinAction.ClearUnpin;
        }

        return IsPinned(attributes) && dehydrated ? PinAction.Hydrate : PinAction.None;
    }

    /// <summary>The id of the sync root of an account (StorageProviderSyncRootManager: <c>provider!SID!account</c>).</summary>
    public static string SyncRootId(string userSid, string accountKey) => $"MatDrive!{userSid}!{accountKey}";

    /// <summary>The trash page of the account in the browser (the recycle-bin link Explorer shows when a cloud-only file is deleted).</summary>
    public static string RecycleBinUrl(Models.AccountSettings account) =>
        account.Kind == Models.ServerKind.MatCloud ? account.ServerUrl + "/Drive/Trash" : account.ServerUrl + "/drive/trash";

    /// <summary>
    /// The path of a callback (<c>VolumeDosName</c> "C:" + <c>NormalizedPath</c> "\Users\anna\MatDrive\a.txt", or a full path) relative to the sync root, with '/'
    /// – null when it lies outside the root (a rename out of the folder).
    /// </summary>
    public static string? RelativeFromCallback(string root, string? volumeDosName, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var full = path.Length >= 2 && path[1] == ':' || path.StartsWith(@"\\", StringComparison.Ordinal) ? path : (volumeDosName ?? "") + path;
        var rootFull = root.TrimEnd('\\', '/');
        if (string.Equals(full.TrimEnd('\\'), rootFull, StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        if (!full.StartsWith(rootFull + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return SyncPath.Normalize(full[(rootFull.Length + 1)..].Replace('\\', '/'));
    }

    /// <summary>The offset a transfer starts at: the required offset rounded down to 4 KB.</summary>
    public static long AlignDown(long offset) => offset - offset % TransferAlignment;

    /// <summary>
    /// Whether a piece of <paramref name="length"/> bytes at <paramref name="offset"/> may go to TRANSFER_DATA for a file of <paramref name="fileSize"/>: the offset
    /// in 4 KB steps, the length too – unless the piece ends the file.
    /// </summary>
    public static bool IsValidPiece(long offset, long length, long fileSize) =>
        offset >= 0 && length > 0 && offset % TransferAlignment == 0 && offset + length <= fileSize
        && (length % TransferAlignment == 0 || offset + length == fileSize);
}
