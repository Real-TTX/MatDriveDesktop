using MatDesktop;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop;

/// <summary>The German words, icons and colour tokens of the model values (the UI's only translation table).</summary>
internal static class Texts
{
    /// <summary>"1 Datei", "3 Dateien".</summary>
    public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    /// <summary>"1 Datei", "3 Dateien" / "1 file", "3 files" in the language of the UI.</summary>
    public static string Count(int count, string one, string many, string oneEnglish, string manyEnglish) =>
        MatLanguage.IsGerman ? Count(count, one, many) : Count(count, oneEnglish, manyEnglish);

    /// <summary>The state in one word (the tray, the overview).</summary>
    public static string StateWord(SyncState state) => state switch
    {
        SyncState.UpToDate => T("Aktuell", "Up to date"),
        SyncState.Syncing => T("Synchronisiert …", "Syncing …"),
        SyncState.Starting => T("Startet …", "Starting …"),
        SyncState.Paused => T("Pausiert", "Paused"),
        SyncState.Offline => T("Offline", "Offline"),
        SyncState.Error => T("Fehler", "Error"),
        SyncState.SetupRequired => T("Nicht eingerichtet", "Not set up"),
        _ => T("Nicht angemeldet", "Not signed in"),
    };

    /// <summary>The icon of a state (the sprite of MatDesktop).</summary>
    public static string StateIcon(SyncState state) => state switch
    {
        SyncState.UpToDate => "check-circle",
        SyncState.Syncing or SyncState.Starting => "refresh",
        SyncState.Paused => "pause",
        SyncState.Offline => "cloud",
        SyncState.Error => "alert",
        SyncState.SetupRequired => "settings",
        _ => "user",
    };

    /// <summary>The colour of a state (a token of MatDesktop's theme).</summary>
    public static string StateToken(SyncState state) => state switch
    {
        SyncState.UpToDate => "Mat.Success",
        SyncState.Syncing or SyncState.Starting => "Mat.AccentText",
        SyncState.Paused or SyncState.Offline or SyncState.SetupRequired => "Mat.Warning",
        SyncState.Error => "Mat.Danger",
        _ => "Mat.TextMuted",
    };

    public static string ActivityWord(ActivityKind kind) => kind switch
    {
        ActivityKind.Downloaded => T("Heruntergeladen", "Downloaded"),
        ActivityKind.Uploaded => T("Hochgeladen", "Uploaded"),
        ActivityKind.Created => T("Neu hochgeladen", "Uploaded as new"),
        ActivityKind.Moved => T("Verschoben", "Moved"),
        ActivityKind.DeletedHere => T("Hier gelöscht", "Deleted here"),
        ActivityKind.DeletedThere => T("Dort gelöscht", "Deleted there"),
        ActivityKind.Conflict => T("Konflikt", "Conflict"),
        ActivityKind.Error => T("Fehler", "Error"),
        ActivityKind.Changed => T("Geändert", "Changed"),
        _ => T("Hinweis", "Note"),
    };

    public static string ActivityIcon(ActivityKind kind) => kind switch
    {
        ActivityKind.Downloaded => "download",
        ActivityKind.Uploaded or ActivityKind.Created => "upload",
        ActivityKind.Moved => "arrow-right",
        ActivityKind.DeletedHere or ActivityKind.DeletedThere => "trash",
        ActivityKind.Conflict => "copy",
        ActivityKind.Error => "alert",
        ActivityKind.Changed => "edit",
        _ => "info",
    };

    public static string ActivityToken(ActivityKind kind) => kind switch
    {
        ActivityKind.Error => "Mat.Danger",
        ActivityKind.Conflict => "Mat.Warning",
        _ => "Mat.TextMuted",
    };

    public static string ServerKindName(ServerKind kind) => kind == ServerKind.MatCloud ? "MatCloud" : "MatDrive";

    /// <summary>The icon of a file by its type (the extension), a folder's own.</summary>
    public static string FileIcon(string name, bool isFolder)
    {
        if (isFolder)
        {
            return "folder";
        }

        return Path.GetExtension(name).TrimStart('.').ToLowerInvariant() switch
        {
            "jpg" or "jpeg" or "png" or "gif" or "heic" or "heif" or "webp" or "bmp" or "tif" or "tiff" or "svg" or "raw" or "dng" or "cr2" or "nef" or "arw" => "image",
            "pdf" or "doc" or "docx" or "odt" or "rtf" or "txt" or "md" or "pages" => "file-text",
            "xls" or "xlsx" or "xlsm" or "ods" or "csv" or "numbers" => "table",
            "ppt" or "pptx" or "odp" or "key" => "presentation",
            "zip" or "7z" or "rar" or "tar" or "gz" or "tgz" or "bz2" or "xz" or "dmg" or "iso" => "archive",
            "mp3" or "wav" or "flac" or "m4a" or "aac" or "ogg" or "opus" => "volume",
            "mp4" or "mov" or "mkv" or "avi" or "webm" or "m4v" => "play",
            "cs" or "js" or "ts" or "json" or "xml" or "html" or "css" or "py" or "sh" or "ps1" or "yml" or "yaml" or "sql" or "java" or "swift" => "code",
            _ => "file",
        };
    }

    /// <summary>Where an item is on this computer, in a word or two (the column of "Dateien"); empty: no column.</summary>
    public static string PresenceWord(LocalPresence presence) => presence switch
    {
        LocalPresence.Here => T("Auf diesem Computer", "On this computer"),
        LocalPresence.OnlineOnly => T("Nur online", "Online only"),
        LocalPresence.NotSelected => T("Nicht ausgewählt", "Not selected"),
        LocalPresence.Pending => T("Noch nicht hier", "Not here yet"),
        _ => "",
    };

    public static string PresenceIcon(LocalPresence presence) => presence switch
    {
        LocalPresence.Here => "check-circle",
        LocalPresence.OnlineOnly => "cloud",
        LocalPresence.NotSelected => "eye-off",
        _ => "clock",
    };

    public static string PresenceToken(LocalPresence presence) => presence switch
    {
        LocalPresence.Here => "Mat.Success",
        LocalPresence.OnlineOnly => "Mat.AccentText",
        _ => "Mat.TextMuted",
    };

    /// <summary>The role of a person an item is shared with.</summary>
    public static string RoleWord(MatCloud.Contract.Drive.DriveShareRole role) => role == MatCloud.Contract.Drive.DriveShareRole.Editor ? T("Bearbeiter", "Editor") : T("Leser", "Viewer");

    /// <summary>What a role may do (the hint beside the choice).</summary>
    public static string RoleHint(MatCloud.Contract.Drive.DriveShareRole role) => role == MatCloud.Contract.Drive.DriveShareRole.Editor
        ? T("darf ansehen, herunterladen und ändern", "can view, download and change")
        : T("darf ansehen und herunterladen", "can view and download");

    /// <summary>How a version came, in German words (the server's <c>origin</c>).</summary>
    public static string OriginWord(string? origin) => origin?.ToLowerInvariant() switch
    {
        "upload" => T("Im Browser hochgeladen", "Uploaded in the browser"),
        "app" => T("Aus einer App", "From an app"),
        "webdav" => T("Über WebDAV", "Through WebDAV"),
        "office" => T("Office im Browser", "Office in the browser"),
        "editor" => T("Texteditor im Browser", "Text editor in the browser"),
        "restore" => T("Wiederhergestellt", "Restored"),
        "copy" => T("Kopiert", "Copied"),
        null or "" => "–",
        var other => other,
    };

    /// <summary>"Aktuell · 14:28" for the title bar.</summary>
    public static string StatusLine(SyncStatus status) => status.State switch
    {
        SyncState.UpToDate when Core.Business.SyncService.IsAppOnly => status.Message,
        SyncState.UpToDate when status.LastSync is { } last => F("Aktuell · {0}", "Up to date · {0}", Ui.FormatTime(last)),
        _ => status.Message,
    };
}
