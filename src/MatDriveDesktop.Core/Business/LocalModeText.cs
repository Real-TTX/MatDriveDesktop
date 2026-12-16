using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What Einstellungen › Einbindung shows about how the files are kept: the choice (Windows), its words, and a note when the platform could not.</summary>
public sealed record LocalModeView(bool ShowChoices, string Description, string? Note);

/// <summary>The words of "Dateien auf diesem Computer" (decided here, so the page only shows them).</summary>
public static class LocalModeText
{
    public static string OnDemandDescription => T(
        "Dateien liegen als Platzhalter im Explorer und werden erst beim Öffnen geladen. Rechtsklick › „Immer auf diesem Gerät behalten“ lädt eine Datei oder einen " +
        "Ordner herunter, „Speicherplatz freigeben“ entfernt die Kopie hier wieder.",
        "Files are placeholders in Explorer and are downloaded only when you open them. Right-click › “Always keep on this device” downloads a file or a " +
        "folder, “Free up space” removes the copy here again.");

    public static string AllLocalDescription => T(
        "Jede Datei liegt auf diesem Computer und bleibt aktuell. Der Ordner bleibt ein Cloud-Ordner im Explorer (mit dem Status jeder Datei).",
        "Every file is on this computer and stays up to date. The folder stays a cloud folder in Explorer (with the status of each file).");

    public static string FullSyncDescription => T("Jede Datei liegt im MatDrive-Ordner auf diesem Computer.", "Every file is in the MatDrive folder on this computer.");

    public static string PlainFolderDescription => T("Ein normaler Ordner: jede ausgewählte Datei liegt hier, ohne Explorer- bzw. Finder-Einbindung.",
        "A plain folder: every selected file is here, without Explorer or Finder integration.");

    public static string AppOnlyDescription => T("Kein Ordner auf diesem Computer: Dateien öffnest du in MatDrive, sie liegen dann im Zwischenspeicher.",
        "No folder on this computer: you open files in MatDrive, they are then kept in the cache.");

    public static LocalModeView For(AppSettings settings, LocalModeDecision current, bool isWindows, bool fileProvider = false)
    {
        if (fileProvider)
        {
            return new LocalModeView(false, FileProviderMode.FinderDescription, null);
        }

        if (settings.Integration == IntegrationMode.AppOnly)
        {
            return new LocalModeView(false, AppOnlyDescription, null);
        }

        if (!isWindows || settings.Integration == IntegrationMode.PlainFolder)
        {
            // a plain folder; while the files that were only online come down, the note says so
            return new LocalModeView(false, settings.Integration == IntegrationMode.PlainFolder ? PlainFolderDescription : FullSyncDescription,
                current.Note == FilesOnDemand.ReleasePendingNote ? current.Note : null);
        }

        return new LocalModeView(true, settings.FilesOnDemand ? OnDemandDescription : AllLocalDescription, current.Note);
    }

    public static LocalModeView For(AppSettings settings, LocalModeDecision current) =>
        For(settings, current, OperatingSystem.IsWindows(), SyncService.IsFileProvider);

    /// <summary>The question before signing out: what happens to the folder.</summary>
    public static string SignOutQuestion(LocalModeDecision current, bool fileProvider = false, bool appOnly = false) => appOnly
        ? T("MatDrive meldet sich ab. Der Zwischenspeicher der geöffneten Dateien wird geleert (Änderungen, die noch nicht hochgeladen waren, kommen in den Papierkorb); auf dem Server ändert sich nichts.",
            "MatDrive signs out. The cache of opened files is emptied (changes that weren’t uploaded yet go to the trash); nothing changes on the server.")
        : fileProvider
        ? T("MatDrive gleicht nicht mehr ab und verschwindet aus dem Finder. Änderungen, die noch nicht hochgeladen waren, legt macOS in einem eigenen Ordner ab; auf dem Server ändert sich nichts.",
            "MatDrive stops syncing and disappears from the Finder. macOS keeps changes that weren’t uploaded yet in a folder of their own; nothing changes on the server.")
        : current.IsCloudSyncRoot
            ? T("MatDrive gleicht nicht mehr ab. Der Ordner bleibt mit allen heruntergeladenen Dateien auf diesem Computer – Dateien, die nur online waren, verschwinden aus ihm (sie bleiben auf dem Server).",
                "MatDrive stops syncing. The folder stays on this computer with all downloaded files – files that were online only disappear from it (they stay on the server).")
            : T("MatDrive gleicht nicht mehr ab. Der Ordner bleibt mit allen Dateien auf diesem Computer – nur nicht mehr verbunden. Auf dem Server ändert sich nichts.",
                "MatDrive stops syncing. The folder stays on this computer with all files – just no longer connected. Nothing changes on the server.");
}
