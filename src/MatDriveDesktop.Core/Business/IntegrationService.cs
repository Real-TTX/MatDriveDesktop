using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Core.Business;

/// <summary>One choice of "So erscheint MatDrive auf diesem Computer", in the words of this computer.</summary>
public sealed record IntegrationOption(IntegrationMode Mode, string Title, string Description)
{
    /// <summary>False: this computer has the choice already under another name (Linux: the plain folder is the first one), so nobody is asked twice.</summary>
    public bool IsOffered { get; init; } = true;
}

/// <summary>What happens to the MatDrive folder when MatDrive goes "Nur in der App".</summary>
public enum FolderAfterAppOnly
{
    /// <summary>The folder stays with its files as plain files, just no longer connected (the default).</summary>
    Keep,

    /// <summary>The folder goes into the system's trash (it can be restored from there).</summary>
    Trash,
}

/// <summary>
/// What a switch of <see cref="AppSettings.Integration"/> does, said before it is done (the confirm dialog): <see cref="Question"/>, the button
/// (<see cref="ConfirmText"/>), whether it asks what happens to the folder (<see cref="AsksAboutFolder"/>, to "Nur in der App"), whether the folder and the selection
/// must be chosen first (<see cref="NeedsFolderSetup"/>, from "Nur in der App": the setup's steps), what is downloaded first (<see cref="DownloadFiles"/>,
/// <see cref="DownloadBytes"/>), a warning when that does not fit (<see cref="SpaceWarning"/>) and the files that are not uploaded yet (<see cref="NotUploaded"/>).
/// </summary>
public sealed record IntegrationChange(
    IntegrationMode From,
    IntegrationMode To,
    string Title,
    string Question,
    string ConfirmText,
    bool AsksAboutFolder,
    bool NeedsFolderSetup,
    int DownloadFiles,
    long DownloadBytes,
    string? SpaceWarning,
    IReadOnlyList<string> NotUploaded)
{
    /// <summary>Nothing changes (the same mode).</summary>
    public bool IsNone => From == To;
}

/// <summary>
/// "So erscheint MatDrive auf diesem Computer" (<see cref="AppSettings.Integration"/>): the choices in the words of this computer (<see cref="Options"/>), what a
/// switch does (<see cref="Describe"/>) and the switch itself (<see cref="ChangeAsync"/>), always safe for the person's files:
/// <list type="bullet">
/// <item>Explorer → Normaler Ordner (Windows): the cloud folder stays until every file that was only online is downloaded (the root pinned, like "Alle Dateien
/// herunterladen"), then it is released – placeholders become plain files, the sync root and the navigation pane entry go (<see cref="FilesOnDemand.ReleasePending"/>).
/// macOS with the File Provider → Normaler Ordner: the domain goes (macOS keeps changes not uploaded yet in a folder it names), the engine syncs the account's folder
/// (default ~/MatDrive) from scratch.</item>
/// <item>Normaler Ordner → Explorer: Windows converts the folder into a cloud folder (the files stay as they are, <c>PlaceholderReplica</c> commits them); macOS with
/// the File Provider adds the domain – the plain folder stays as it is, no longer connected.</item>
/// <item>A folder mode → Nur in der App: the sync stops, the folder is kept as plain files (Windows: what was only online goes from it, it is on the server) or moved
/// into the system's trash (<see cref="FolderAfterAppOnly"/>); the state database goes. Then nothing syncs; <see cref="AppFiles"/> opens files through its cache.</item>
/// <item>Nur in der App → a folder mode: the folder is checked (<see cref="FolderRules"/>: one that is not empty is merged – equal files adopted by SHA-256) and synced
/// from scratch; the app asks the folder and the selection first with the setup's steps.</item>
/// </list>
/// </summary>
public static class IntegrationService
{
    /// <summary>How MatDrive appears now.</summary>
    public static IntegrationMode Current => SettingsService.Get().Integration;

    /// <summary>"Nur in der App": no local folder, nothing synced.</summary>
    public static bool IsAppOnly => Current == IntegrationMode.AppOnly;

    /// <summary>The three choices with their words for this computer (Windows: Explorer; macOS: Finder – with or without the File Provider of the signed app; Linux: one folder).</summary>
    public static IReadOnlyList<IntegrationOption> Options() => Options(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), SetupService.FileProviderAvailable);

    public static IReadOnlyList<IntegrationOption> Options(bool isWindows, bool isMacOS, bool fileProvider)
    {
        var integrated = isWindows
            ? new IntegrationOption(IntegrationMode.Integrated, T("Im Explorer (empfohlen)", "In Explorer (recommended)"),
                T("Ein Cloud-Ordner mit eigenem Eintrag im Navigationsbereich und dem Status jeder Datei – Dateien bei Bedarf oder alle Dateien auf diesem Computer.",
                    "A cloud folder with its own entry in the navigation pane and the status of every file – files on demand or all files on this computer."))
            : isMacOS && fileProvider
                ? new IntegrationOption(IntegrationMode.Integrated, T("Im Finder (empfohlen)", "In Finder (recommended)"),
                    T("MatDrive steht im Finder unter „Orte“; jede Datei ist zu sehen und kommt beim Öffnen. Der Finder entscheidet, was auf diesem Mac liegt.",
                        "MatDrive is in Finder under “Locations”; every file is visible and comes when you open it. Finder decides what is kept on this Mac."))
                : new IntegrationOption(IntegrationMode.Integrated, isMacOS ? T("Im Finder (empfohlen)", "In Finder (recommended)") : T("Ordner (empfohlen)", "Folder (recommended)"),
                    !isMacOS ? T("Jede ausgewählte Datei liegt in einem gewöhnlichen Ordner und bleibt aktuell. Braucht den Platz für alle ausgewählten Dateien.",
                        "Every selected file is kept up to date in an ordinary folder. Needs the space for all selected files.") : T("Diese Fassung von MatDrive bindet den Finder nicht ein: ein Ordner mit jeder ausgewählten Datei – wie „Normaler Ordner“.",
                        "This version of MatDrive doesn’t integrate with Finder: a folder with every selected file – like “Plain folder”."));
        return
        [
            integrated,
            new IntegrationOption(IntegrationMode.PlainFolder, T("Normaler Ordner", "Plain folder"),
                F("Jede ausgewählte Datei liegt in einem gewöhnlichen Ordner und bleibt aktuell – ohne Eintrag im {0}, ohne Platzhalter und " +
                  "Status-Symbole. Braucht den Platz für alle ausgewählten Dateien.",
                  "Every selected file is kept up to date in an ordinary folder – no entry in {0}, no placeholders or status icons. " +
                  "Needs the space for all selected files.", isWindows ? "Explorer" : isMacOS ? "Finder" : T("Dateimanager", "the file manager"))) { IsOffered = isWindows || isMacOS },
            new IntegrationOption(IntegrationMode.AppOnly, T("Nur in der App", "Only in the app"),
                T("Kein MatDrive-Ordner auf diesem Computer, nichts wird abgeglichen. Du öffnest, lädst hoch und teilst in MatDrive selbst; eine geöffnete Datei liegt im " +
                  "Zwischenspeicher, und was du speicherst, geht gleich hoch.",
                  "No MatDrive folder on this computer, nothing is synced. You open, upload and share in MatDrive itself; an opened file is kept in the " +
                  "cache, and what you save is uploaded right away.")),
        ];
    }

    /// <summary>The words of a mode ("Im Explorer", "Normaler Ordner", "Nur in der App") for the summary and the overview.</summary>
    public static string NameOf(IntegrationMode mode) => mode switch
    {
        IntegrationMode.Integrated => Options().First().Title.Replace(T(" (empfohlen)", " (recommended)"), "", StringComparison.Ordinal),
        IntegrationMode.PlainFolder => T("Normaler Ordner", "Plain folder"),
        _ => T("Nur in der App", "Only in the app"),
    };

    /// <summary>What switching to <paramref name="target"/> would do now (the confirm dialog says it before <see cref="ChangeAsync"/>).</summary>
    public static IntegrationChange Describe(IntegrationMode target)
    {
        var settings = SettingsService.Get();
        var account = settings.Account;
        var from = settings.Integration;
        var folder = AccountService.FolderOf(account);
        var fileProviderNow = from == IntegrationMode.Integrated && SyncService.IsFileProvider;
        var name = NameOf(target);
        if (from == target)
        {
            return new IntegrationChange(from, target, name, "", "", false, false, 0, 0, null, []);
        }

        if (target == IntegrationMode.AppOnly)
        {
            var notUploaded = SyncService.UnsyncedLocalFiles(); // the whole folder is given up: what is not on the server yet is named
            var question = fileProviderNow
                ? T("MatDrive verschwindet aus dem Finder und gleicht nichts mehr ab – Dateien öffnest du dann in der App. Änderungen, die noch nicht hochgeladen waren, " +
                    "legt macOS in einem eigenen Ordner ab; auf dem Server ändert sich nichts.",
                    "MatDrive disappears from Finder and no longer syncs – you then open files in the app. macOS puts changes that weren’t uploaded yet " +
                    "into a folder of their own; nothing changes on the server.")
                : F("Es gibt dann keinen MatDrive-Ordner mehr, der abgeglichen wird – Dateien öffnest du in der App. Was soll mit dem Ordner {0} geschehen? ",
                      "There will be no synced MatDrive folder anymore – you open files in the app. What should happen to the folder {0}? ", folder) +
                  (account.SyncRootPath.Length > 0
                      ? T("Behalten: heruntergeladene Dateien bleiben als normale Dateien, Dateien, die nur online waren, verschwinden aus ihm (sie bleiben auf dem Server).",
                          "Keep: downloaded files stay as ordinary files, files that were online only disappear from it (they stay on the server).")
                      : T("Behalten: er bleibt mit allen Dateien liegen, nur nicht mehr verbunden.", "Keep: it stays with all its files, just no longer connected.")) +
                  T(" In den Papierkorb: er lässt sich von dort wiederherstellen. Auf dem Server ändert sich nichts.",
                    " Move to trash: it can be restored from there. Nothing changes on the server.");
            return new IntegrationChange(from, target, T("Nur in der App?", "Only in the app?"), question + NotUploadedText(notUploaded), T("Nur in der App verwenden", "Use only in the app"),
                AsksAboutFolder: !fileProviderNow && Directory.Exists(folder), NeedsFolderSetup: false, 0, 0, null, notUploaded);
        }

        if (from == IntegrationMode.AppOnly)
        {
            return new IntegrationChange(from, target, $"{name}?",
                T("MatDrive legt wieder einen Ordner an und gleicht ihn ab. Wähle zuerst, wo er liegt und was auf diesem Computer liegen soll.",
                    "MatDrive creates a folder again and syncs it. First choose where it goes and what should be on this computer."), T("Weiter", "Next"),
                AsksAboutFolder: false, NeedsFolderSetup: !SetupService.UsesFileProviderFor(target), 0, 0, null, []);
        }

        if (target == IntegrationMode.PlainFolder)
        {
            if (fileProviderNow)
            {
                var bytes = SyncService.FolderSizes()?.SelectedBytes(account.Selection) ?? 0;
                return new IntegrationChange(from, target, T("Normaler Ordner?", "Plain folder?"),
                    F("MatDrive verschwindet aus dem Finder (Änderungen, die noch nicht hochgeladen waren, legt macOS in einem eigenen Ordner ab). Danach lädt MatDrive " +
                      "alle ausgewählten Dateien in den Ordner {0} herunter{1} und hält ihn aktuell.",
                      "MatDrive disappears from Finder (macOS puts changes that weren’t uploaded yet into a folder of their own). Then MatDrive downloads " +
                      "all selected files into the folder {0}{1} and keeps it up to date.",
                      folder, bytes > 0 ? $" ({FormatSize(bytes)})" : ""),
                    T("Normalen Ordner verwenden", "Use a plain folder"), false, false, 0, bytes, SpaceWarningFor(folder, bytes), []);
            }

            var (files, onlineBytes) = FilesOnDemand.OnlineOnly(account);
            var download = files > 0
                ? F("Zuerst lädt MatDrive alle Dateien herunter, die bisher nur online waren ({0} {1}, {2}) – " +
                    "wie bei „Alle Dateien herunterladen“. ",
                    "First MatDrive downloads all files that were online only so far ({0} {1}, {2}) – " +
                    "as with “Download all files”. ",
                    files, files == 1 ? T("Datei", "file") : T("Dateien", "files"), FormatSize(onlineBytes))
                : "";
            var explorer = OperatingSystem.IsWindows() ? "Explorer" : "Finder";
            return new IntegrationChange(from, target, T("Normaler Ordner?", "Plain folder?"),
                download + F("Danach ist {0} ein gewöhnlicher Ordner: kein Eintrag mehr im Navigationsbereich des {1}s, keine Platzhalter und Status-Symbole. " +
                "Der Inhalt bleibt gleich und wird weiter abgeglichen.",
                "Then {0} is an ordinary folder: no entry in the {1} navigation pane anymore, no placeholders or status icons. " +
                "The content stays the same and keeps being synced.", folder, explorer),
                T("Normalen Ordner verwenden", "Use a plain folder"), false, false, files, onlineBytes, SpaceWarningFor(folder, onlineBytes), []);
        }

        // to Explorer / Finder
        var integratedQuestion = OperatingSystem.IsWindows()
            ? F("{0} wird ein Cloud-Ordner im Explorer: mit eigenem Eintrag im Navigationsbereich und dem Status jeder Datei. Die Dateien bleiben, wie sie sind",
                "{0} becomes a cloud folder in Explorer: with its own entry in the navigation pane and the status of every file. The files stay as they are", folder) +
              (settings.FilesOnDemand
                  ? T("; was du lange nicht brauchst, kannst du mit „Speicherplatz freigeben“ nur online halten.",
                      "; what you don’t need for a long time you can keep online only with “Free up space”.")
                  : ".")
            : SetupService.UsesFileProviderFor(target)
                ? F("MatDrive erscheint im Finder unter „Orte“ und der Finder hält die Dateien. Der Ordner {0} bleibt mit allen Dateien liegen, wird aber nicht mehr abgeglichen.",
                    "MatDrive appears in Finder under “Locations” and Finder keeps the files. The folder {0} stays with all its files but is no longer synced.", folder)
                : T("Diese Fassung von MatDrive bindet den Finder nicht ein – der Ordner bleibt, wie er ist.",
                    "This version of MatDrive doesn’t integrate with Finder – the folder stays as it is.");
        return new IntegrationChange(from, target, $"{name}?", integratedQuestion, F("{0} verwenden", "Use “{0}”", name), false, false, 0, 0, null, []);
    }

    /// <summary>
    /// Switches how MatDrive appears (see the class). From "Nur in der App" to a folder mode the account's folder is checked (the setup chose it before); the sync
    /// starts again in the new mode.
    /// </summary>
    public static async Task ChangeAsync(IntegrationMode target, FolderAfterAppOnly folderAfter = FolderAfterAppOnly.Keep)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (!Enum.IsDefined(target) || !Enum.IsDefined(folderAfter))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice doesn’t exist."));
        }

        var settings = SettingsService.Get();
        var account = settings.Account;
        var from = settings.Integration;
        if (from == target)
        {
            return;
        }

        if (from == IntegrationMode.AppOnly && !SetupService.UsesFileProviderFor(target))
        {
            // a folder again: the setup's rules (a folder that is not empty is merged)
            var check = FolderRules.Check(AccountService.FolderOf(account), settings.FilesOnDemand);
            SettingsService.UpdateAccount(a => a with { Folder = check.FullPath });
        }

        var fileProviderNow = from == IntegrationMode.Integrated && SyncService.IsFileProvider;
        await SyncService.StopAsync();
        if (target != IntegrationMode.Integrated)
        {
            ShellIntegration.Unregister(); // the Explorer's context menu belongs to "Im Explorer" only
        }

        Log.Info($"Integration: {from} → {target}");
        switch (target)
        {
            case IntegrationMode.AppOnly:
                if (fileProviderNow)
                {
                    FileProviderMode.SignOut(account);
                }
                else
                {
                    FilesOnDemand.Release(account); // Windows: a plain folder with what was here
                    var folder = AccountService.FolderOf(account);
                    if (folderAfter == FolderAfterAppOnly.Trash && Directory.Exists(folder))
                    {
                        SyncService.RecycleBin().Recycle(folder);
                        Log.Info($"{folder} moved into the trash");
                    }
                }

                SyncService.DeleteStateDb(account);
                break;
            case IntegrationMode.PlainFolder when fileProviderNow:
                FileProviderMode.SignOut(account); // the domain goes; the engine syncs the account's folder from scratch
                SyncService.DeleteStateDb(account);
                break;
            case IntegrationMode.Integrated when SetupService.UsesFileProviderFor(target):
                break; // macOS: the domain is added by the start; the plain folder stays as it is
            default:
                if (from == IntegrationMode.AppOnly)
                {
                    SyncService.DeleteStateDb(account); // a folder again: compared from scratch (equal files adopted)
                }

                break; // Windows: the start converts (to Explorer) or downloads what was only online and releases (to a plain folder)
        }

        SettingsService.SetIntegration(target);
        SyncService.Start();
    }

    private static string NotUploadedText(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            return "";
        }

        var examples = string.Join(", ", files.Take(3)) + (files.Count > 3 ? F(" und {0} weitere", " and {0} more", files.Count - 3) : "");
        return F("\n\nNoch nicht hochgeladen: {0}. Sie bleiben im Ordner (oder im Papierkorb), auf dem Server fehlen sie – lieber erst warten, bis MatDrive aktuell ist?",
            "\n\nNot uploaded yet: {0}. They stay in the folder (or in the trash) and are missing on the server – better wait until MatDrive is up to date?", examples);
    }

    private static string? SpaceWarningFor(string folder, long bytes)
    {
        if (bytes <= 0 || FolderRules.FreeBytes(folder) is not { } free)
        {
            return null;
        }

        var estimate = new SpaceEstimate(DownloadMode.Everything, bytes, bytes, free);
        return estimate.Fits ? null : F("Das passt nicht: {0} sollen heruntergeladen werden, auf {1} sind nur {2} frei.",
            "That doesn’t fit: {0} would be downloaded, only {2} are free on {1}.", FormatSize(bytes), FolderRules.DriveName(folder), FormatSize(free));
    }

    /// <summary>"1,50 GB" (the same words as the UI's Ui.FormatSize).</summary>
    internal static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = Math.Abs(bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        if (unit == 0)
        {
            return $"{bytes} B";
        }

        var format = value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00";
        var culture = IsGerman ? System.Globalization.CultureInfo.GetCultureInfo("de-DE") : System.Globalization.CultureInfo.DefaultThreadCurrentCulture ?? System.Globalization.CultureInfo.CurrentCulture;
        return value.ToString(format, culture) + " " + units[unit];
    }
}
