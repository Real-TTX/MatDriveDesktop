using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Core.Business;

/// <summary>What the pages show instead of a running engine (the snapshots of "MatDrive --snapshot", the UI tests).</summary>
public sealed record SampleView(SyncStatus Status, IReadOnlyList<ActivityEntry> Activity, IReadOnlyList<RemoteFolder> Folders)
{
    /// <summary>The sizes of the folders (what the engine's mirror would know).</summary>
    public FolderSizes? Sizes { get; init; }

    /// <summary>Anna's drive behind the "Dateien" page, "Freigeben" and "Versionen" (<see cref="SampleDrive"/>; null: the account's server).</summary>
    public HttpMessageHandler? Drive { get; init; }
}

/// <summary>
/// The sample account of the snapshots and the UI tests: Anna at matcloud.info, her folder with Projekte, Fotos and Rechnungen, two files on their way, the last changes
/// and one name Windows does not allow. Times are relative to <see cref="AppClock.Now"/> (pinned in the snapshots).
/// </summary>
public static class SampleData
{
    public const string Server = "https://matcloud.info";

    public const string UserName = "anna@example.com";

    /// <summary>The name of Anna's computer.</summary>
    public const string DeviceName = "ANNA-PC";

    /// <summary>Anna's drive (one for every view: it keeps nothing).</summary>
    public static SampleDrive Drive { get; } = new();

    /// <summary>
    /// Signs the sample account in (settings only: no secret, no engine) with the folder <paramref name="folder"/>; <paramref name="setupCompleted"/> false = right
    /// after the sign-in, before the setup.
    /// </summary>
    public static void SignIn(string folder, bool setupCompleted = true) => SettingsService.UpdateAccount(_ => new AccountSettings
    {
        Kind = ServerKind.MatCloud,
        ServerUrl = Server,
        UserName = UserName,
        DisplayName = "Anna Berger",
        DeviceName = "ANNA-PC",
        DeviceId = 42,
        Folder = folder,
        ExcludedFolderIds = setupCompleted ? [7] : [],
        SetupCompleted = setupCompleted,
    });

    /// <summary>The folders of Anna's drive.</summary>
    public static IReadOnlyList<RemoteFolder> Folders { get; } =
    [
        new(3, null, "Fotos", "Fotos"),
        new(4, 3, "Urlaub", "Fotos/Urlaub"),
        new(7, 3, "Archiv 2019–2023", "Fotos/Archiv 2019–2023"),
        new(1, null, "Projekte", "Projekte"),
        new(2, 1, "Umbau 2026", "Projekte/Umbau 2026"),
        new(5, null, "Rechnungen", "Rechnungen"),
        new(6, 5, "2026", "Rechnungen/2026"),
    ];

    /// <summary>The sizes of Anna's folders (3.4 GB in all, most of it the photo archive).</summary>
    public static FolderSizes Sizes()
    {
        var now = AppClock.Now;
        var nodes = Folders.Select(f => new RemoteNode(f.Id, f.ParentId, EntryKind.Folder, f.Name, 0, null, null, now, null)).ToList();
        var id = 100L;
        void File(long? parent, long bytes) => nodes.Add(new RemoteNode(id++, parent, EntryKind.File, $"Datei {id}", bytes, "\"1\"", null, now, null));
        File(null, 4_800_000); // loose files in MatDrive
        File(3, 35_000_000);
        File(4, 640_000_000);
        File(7, 2_150_000_000);
        File(1, 96_000_000);
        File(2, 312_000_000);
        File(5, 36_000_000);
        File(6, 12_400_000);
        return FolderSizes.From(nodes);
    }

    /// <summary>"Nur in der App": no folder synced; the last files opened and saved in the app went up (one of them as a conflict copy).</summary>
    public static SampleView ViewAppOnly()
    {
        var now = AppClock.Now;
        var status = new SyncStatus(SyncState.UpToDate, AppFiles.IdleMessage) { LastSync = now.AddMinutes(-1), UsedBytes = 3_650_000_000, QuotaBytes = 10_737_418_240 };
        IReadOnlyList<ActivityEntry> activity =
        [
            new(now.AddMinutes(-4), ActivityKind.Uploaded, "Angebot Küche.docx", T("In der App geändert – hochgeladen", "Changed in the app – uploaded")),
            new(now.AddMinutes(-19), ActivityKind.Conflict, "Notizen (Konflikt von ANNA-PC 2026-11-30 1413).docx",
                F("Auf dem Server inzwischen geändert – deine Fassung heißt „{0}“", "Changed on the server meanwhile – your version is called “{0}”",
                    "Notizen (Konflikt von ANNA-PC 2026-11-30 1413).docx")),
            new(now.AddHours(-1), ActivityKind.Uploaded, "Grundriss EG.pdf", T("Hochgeladen", "Uploaded")),
        ];
        return new SampleView(status, activity, Folders) { Sizes = Sizes(), Drive = Drive };
    }

    public static SampleView View(bool syncing = true, MassDeletePrompt? massDelete = null, bool setupRequired = false)
    {
        var now = AppClock.Now;
        var status = syncing
            ? new SyncStatus(SyncState.Syncing, T("Synchronisiere 3 Elemente …", "Syncing 3 items …"))
            {
                Pending = 3,
                Transfers =
                [
                    new TransferProgress("Projekte/Umbau 2026/Grundriss EG.pdf", TransferDirection.Download, 18_400_000, 11_200_000),
                    new TransferProgress("Fotos/Urlaub/IMG_4711.jpg", TransferDirection.Upload, 6_300_000, 1_900_000),
                ],
            }
            : new SyncStatus(SyncState.UpToDate, T("Aktuell", "Up to date"));
        if (massDelete is not null)
        {
            status = new SyncStatus(SyncState.Error, F("{0} Dateien sollen gelöscht werden – bitte bestätigen", "{0} files are about to be deleted – please confirm", massDelete.Total)) { MassDelete = massDelete };
        }

        if (setupRequired)
        {
            return new SampleView(new SyncStatus(SyncState.SetupRequired, SetupService.NotCompletedMessage), [], Folders) { Sizes = Sizes() };
        }

        status = status with { LastSync = now.AddMinutes(-2), UsedBytes = 3_650_000_000, QuotaBytes = 10_737_418_240 };
        IReadOnlyList<ActivityEntry> activity =
        [
            new(now.AddMinutes(-1), ActivityKind.Downloaded, "Projekte/Umbau 2026/Angebot Küche.pdf", T("Heruntergeladen (412 KB)", "Downloaded (412 KB)")),
            new(now.AddMinutes(-3), ActivityKind.Uploaded, "Rechnungen/2026/Strom Dezember.pdf", T("Neue Fassung hochgeladen (88 KB)", "New version uploaded (88 KB)")),
            new(now.AddMinutes(-8), ActivityKind.Conflict, "Projekte/Notizen (Konflikt von ANNA-PC 2026-11-30 1424).docx",
                F("Beide geändert – deine Fassung heißt jetzt „{0}“.", "Both changed – your version is now called “{0}”.", "Notizen (Konflikt von ANNA-PC 2026-11-30 1424).docx")),
            new(now.AddMinutes(-12), ActivityKind.Moved, "Fotos/Urlaub/Strand.jpg", F("Verschoben (von {0})", "Moved (from {0})", "Fotos/Strand.jpg")),
            new(now.AddMinutes(-25), ActivityKind.Error, "Projekte/Plan: Version 2.txt", T("Der Name enthält ein Zeichen, das nicht erlaubt ist (< > : \" / \\ | ? *).",
                "The name contains a character that isn’t allowed (< > : \" / \\ | ? *).")),
            new(now.AddMinutes(-41), ActivityKind.DeletedThere, "Fotos/Unscharf.jpg", T("Auf dem Server entfernt – hier im Papierkorb.", "Removed on the server – in the trash here.")),
            new(now.AddHours(-2), ActivityKind.Created, "Rechnungen/2026/Internet November.pdf", T("Hochgeladen (64 KB)", "Uploaded (64 KB)")),
        ];
        return new SampleView(status with { ErrorCount = massDelete is null ? 1 : 0 }, activity, Folders) { Sizes = Sizes(), Drive = Drive };
    }
}
