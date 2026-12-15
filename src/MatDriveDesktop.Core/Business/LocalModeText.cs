using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What Einstellungen › Einbindung shows about how the files are kept: the choice (Windows), its words, and a note when the platform could not.</summary>
public sealed record LocalModeView(bool ShowChoices, string Description, string? Note);

/// <summary>The words of "Dateien auf diesem Computer" (decided here, so the page only shows them).</summary>
public static class LocalModeText
{
    public const string OnDemandDescription =
        "Dateien liegen als Platzhalter im Explorer und werden erst beim Öffnen geladen. Rechtsklick › „Immer auf diesem Gerät behalten“ lädt eine Datei oder einen " +
        "Ordner herunter, „Speicherplatz freigeben“ entfernt die Kopie hier wieder.";

    public const string AllLocalDescription =
        "Jede Datei liegt auf diesem Computer und bleibt aktuell. Der Ordner bleibt ein Cloud-Ordner im Explorer (mit dem Status jeder Datei).";

    public const string FullSyncDescription = "Jede Datei liegt im MatDrive-Ordner auf diesem Computer.";

    public const string PlainFolderDescription = "Ein normaler Ordner: jede ausgewählte Datei liegt hier, ohne Explorer- bzw. Finder-Einbindung.";

    public const string AppOnlyDescription = "Kein Ordner auf diesem Computer: Dateien öffnest du in MatDrive, sie liegen dann im Zwischenspeicher.";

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
        ? "MatDrive meldet sich ab. Der Zwischenspeicher der geöffneten Dateien wird geleert (Änderungen, die noch nicht hochgeladen waren, kommen in den Papierkorb); auf dem Server ändert sich nichts."
        : fileProvider
        ? "MatDrive gleicht nicht mehr ab und verschwindet aus dem Finder. Änderungen, die noch nicht hochgeladen waren, legt macOS in einem eigenen Ordner ab; auf dem Server ändert sich nichts."
        : current.IsCloudSyncRoot
            ? "MatDrive gleicht nicht mehr ab. Der Ordner bleibt mit allen heruntergeladenen Dateien auf diesem Computer – Dateien, die nur online waren, verschwinden aus ihm (sie bleiben auf dem Server)."
            : "MatDrive gleicht nicht mehr ab. Der Ordner bleibt mit allen Dateien auf diesem Computer – nur nicht mehr verbunden. Auf dem Server ändert sich nichts.";
}
