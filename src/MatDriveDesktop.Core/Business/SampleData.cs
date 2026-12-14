using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the pages show instead of a running engine (the snapshots of "MatDrive --snapshot", the UI tests).</summary>
public sealed record SampleView(SyncStatus Status, IReadOnlyList<ActivityEntry> Activity, IReadOnlyList<RemoteFolder> Folders);

/// <summary>
/// The sample account of the snapshots and the UI tests: Anna at matcloud.info, her folder with Projekte, Fotos and Rechnungen, two files on their way, the last changes
/// and one name Windows does not allow. Times are relative to <see cref="AppClock.Now"/> (pinned in the snapshots).
/// </summary>
public static class SampleData
{
    public const string Server = "https://matcloud.info";

    public const string UserName = "anna@example.com";

    /// <summary>Signs the sample account in (settings only: no secret, no engine) with the folder <paramref name="folder"/>.</summary>
    public static void SignIn(string folder) => SettingsService.UpdateAccount(_ => new AccountSettings
    {
        Kind = ServerKind.MatCloud,
        ServerUrl = Server,
        UserName = UserName,
        DisplayName = "Anna Berger",
        DeviceName = "ANNA-PC",
        DeviceId = 42,
        Folder = folder,
        ExcludedFolderIds = [7],
    });

    public static SampleView View(bool syncing = true, MassDeletePrompt? massDelete = null)
    {
        var now = AppClock.Now;
        var status = syncing
            ? new SyncStatus(SyncState.Syncing, "Synchronisiere 3 Elemente …")
            {
                Pending = 3,
                Transfers =
                [
                    new TransferProgress("Projekte/Umbau 2026/Grundriss EG.pdf", TransferDirection.Download, 18_400_000, 11_200_000),
                    new TransferProgress("Fotos/Urlaub/IMG_4711.jpg", TransferDirection.Upload, 6_300_000, 1_900_000),
                ],
            }
            : new SyncStatus(SyncState.UpToDate, "Aktuell");
        if (massDelete is not null)
        {
            status = new SyncStatus(SyncState.Error, $"{massDelete.Total} Dateien sollen gelöscht werden – bitte bestätigen") { MassDelete = massDelete };
        }

        status = status with { LastSync = now.AddMinutes(-2), UsedBytes = 3_650_000_000, QuotaBytes = 10_737_418_240 };
        IReadOnlyList<ActivityEntry> activity =
        [
            new(now.AddMinutes(-1), ActivityKind.Downloaded, "Projekte/Umbau 2026/Angebot Küche.pdf", "Heruntergeladen (412 KB)"),
            new(now.AddMinutes(-3), ActivityKind.Uploaded, "Rechnungen/2026/Strom Dezember.pdf", "Neue Fassung hochgeladen (88 KB)"),
            new(now.AddMinutes(-8), ActivityKind.Conflict, "Projekte/Notizen (Konflikt von ANNA-PC 2026-11-30 1424).docx",
                "Beide geändert – deine Fassung heißt jetzt „Notizen (Konflikt von ANNA-PC 2026-11-30 1424).docx“."),
            new(now.AddMinutes(-12), ActivityKind.Moved, "Fotos/Urlaub/Strand.jpg", "Verschoben (von Fotos/Strand.jpg)"),
            new(now.AddMinutes(-25), ActivityKind.Error, "Projekte/Plan: Version 2.txt", "Der Name enthält ein Zeichen, das nicht erlaubt ist (< > : \" / \\ | ? *)."),
            new(now.AddMinutes(-41), ActivityKind.DeletedThere, "Fotos/Unscharf.jpg", "Auf dem Server entfernt – hier im Papierkorb."),
            new(now.AddHours(-2), ActivityKind.Created, "Rechnungen/2026/Internet November.pdf", "Hochgeladen (64 KB)"),
        ];
        IReadOnlyList<RemoteFolder> folders =
        [
            new(3, null, "Fotos", "Fotos"),
            new(4, 3, "Urlaub", "Fotos/Urlaub"),
            new(7, 3, "Archiv 2019–2023", "Fotos/Archiv 2019–2023"),
            new(1, null, "Projekte", "Projekte"),
            new(2, 1, "Umbau 2026", "Projekte/Umbau 2026"),
            new(5, null, "Rechnungen", "Rechnungen"),
            new(6, 5, "2026", "Rechnungen/2026"),
        ];
        return new SampleView(status with { ErrorCount = massDelete is null ? 1 : 0 }, activity, folders);
    }
}
