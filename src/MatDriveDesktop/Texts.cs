using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop;

/// <summary>The German words, icons and colour tokens of the model values (the UI's only translation table).</summary>
internal static class Texts
{
    /// <summary>"1 Datei", "3 Dateien".</summary>
    public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

    /// <summary>The state in one word (the tray, the overview).</summary>
    public static string StateWord(SyncState state) => state switch
    {
        SyncState.UpToDate => "Aktuell",
        SyncState.Syncing => "Synchronisiert …",
        SyncState.Starting => "Startet …",
        SyncState.Paused => "Pausiert",
        SyncState.Offline => "Offline",
        SyncState.Error => "Fehler",
        SyncState.SetupRequired => "Nicht eingerichtet",
        _ => "Nicht angemeldet",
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
        ActivityKind.Downloaded => "Heruntergeladen",
        ActivityKind.Uploaded => "Hochgeladen",
        ActivityKind.Created => "Neu hochgeladen",
        ActivityKind.Moved => "Verschoben",
        ActivityKind.DeletedHere => "Hier gelöscht",
        ActivityKind.DeletedThere => "Dort gelöscht",
        ActivityKind.Conflict => "Konflikt",
        ActivityKind.Error => "Fehler",
        ActivityKind.Changed => "Geändert",
        _ => "Hinweis",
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

    /// <summary>"Aktuell · 14:28" for the title bar.</summary>
    public static string StatusLine(SyncStatus status) => status.State switch
    {
        SyncState.UpToDate when Core.Business.SyncService.IsAppOnly => status.Message,
        SyncState.UpToDate when status.LastSync is { } last => $"Aktuell · {Ui.FormatTime(last)}",
        _ => status.Message,
    };
}
