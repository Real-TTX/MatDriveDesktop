using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop;

/// <summary>
/// "MatDrive --snapshot &lt;folder&gt;": draws the windows of MatDrive into PNG files without a screen (Avalonia headless
/// with Skia, the real windows, themes and fonts of the machine), in light and dark, at 1x and their natural size – the
/// pictures of the design system and of docs/images, in MatDesktop's look. It works in a temporary data folder (Program sets it) with the sample
/// account of SampleData (Anna at matcloud.info, two files on their way, the last changes, one refused name) shown instead of an engine, a pinned clock,
/// version 1.0.0 on the release channel and a fixed computer name: no server, folder, tray icon, registry value, network or update check is touched.
/// </summary>
internal static class Snapshot
{
    public const string Argument = "--snapshot";

    /// <summary>"--language en": the pictures in English (German without it).</summary>
    public const string LanguageArgument = "--language";

    /// <summary>What every picture shows as version, channel and computer.</summary>
    public const string Version = "1.0.0";

    public const string Channel = "release";

    public const string MachineName = "ANNA-PC";

    /// <summary>"Now" in every picture (local time): Monday, 30 November 2026, 14:32.</summary>
    public static readonly DateTimeOffset Moment = new(new DateTime(2026, 11, 30, 14, 32, 0, DateTimeKind.Local));

    private const string ProgramFolder = @"C:\Users\Anna\AppData\Local\Programs\MatDrive";
    private const string DataFolder = @"C:\Users\Anna\AppData\Local\MatDrive";
    private const string SyncFolder = @"C:\Users\Anna\MatDrive";

    /// <summary>The folder the setup shows (a full path on this system).</summary>
    private static string WizardFolder => OperatingSystem.IsWindows() ? SyncFolder : "/Users/anna/MatDrive";

    private static readonly SyncState[] TrayStates =
        [SyncState.UpToDate, SyncState.Syncing, SyncState.Paused, SyncState.Offline, SyncState.Error, SyncState.SignedOut, SyncState.SetupRequired];

    private static readonly string[] Themes = ["light", "dark"];

    private static readonly string[] ThemedPictures =
    [
        "setup-welcome", "setup-options", "setup-progress", "setup-finish", "setup-update", "setup-uninstall",
        "main-overview", "main-files", "main-files-drop", "main-files-upload", "main-activity", "main-selection", "main-account", "main-folder", "main-settings", "main-about", "main-folded",
        "main-massdelete", "main-apponly", "main-apponly-settings", "main-signin", "main-signin-code", "main-setuprequired", "toast",
        "wizard-integration", "wizard-folder", "wizard-selection", "wizard-files", "wizard-summary", "wizard-summary-apponly",
        "dialog-share", "dialog-share-people", "dialog-versions",
    ];

    /// <summary>Every file a snapshot writes (the tray icons are the same in both themes).</summary>
    public static IReadOnlyList<string> FileNames { get; } =
    [
        .. ThemedPictures.SelectMany(name => Themes.Select(theme => $"{name}-{theme}.png")),
        .. new[] { "windows", "macos" }.SelectMany(platform => TrayStates.Select(state => $"tray-{state.ToString().ToLowerInvariant()}-{platform}.png")),
    ];

    /// <summary>The command: sets Avalonia up headless, draws every picture into the folder, ends with 0 (all written) or 1.</summary>
    public static int Run(string[] args)
    {
        var index = Array.IndexOf(args, Argument);
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Usage: MatDrive {Argument} <folder>");
            return 2;
        }

        var folder = Path.GetFullPath(args[index + 1]);
        // the pictures are German (docs/images) unless "--language en" asks for the English ones, whatever the language of the machine
        var language = Array.IndexOf(args, LanguageArgument) is var at and >= 0 && at + 1 < args.Length ? MatDesktop.MatLanguage.Normalize(args[at + 1]) ?? MatDesktop.MatLanguage.German : MatDesktop.MatLanguage.German;
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        AvaloniaSynchronizationContext.InstallIfNeeded();
        App.ApplyLanguage(language);

        int exitCode;
        try
        {
            var report = Render(folder);
            foreach (var file in report.Written)
            {
                Console.WriteLine($"written  {Path.Combine(folder, file)}");
            }

            foreach (var (file, reason) in report.Skipped)
            {
                Console.WriteLine($"skipped  {file}: {reason}");
            }

            exitCode = report.Written.Count + report.Skipped.Count == FileNames.Count ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Snapshot failed: {exception}");
            exitCode = 1;
        }

        // The temporary data folder goes again.
        try
        {
            Directory.Delete(AppPaths.DataDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return exitCode;
    }

    /// <summary>
    /// Draws every picture into <paramref name="folder"/> (Avalonia must run headless, the data folder must be a fresh
    /// one: the command and the UI tests take care of both). Existing files of the same names are replaced.
    /// </summary>
    public static SnapshotReport Render(string folder)
    {
        Directory.CreateDirectory(folder);
        var report = new SnapshotReport();
        var previousTheme = Application.Current!.RequestedThemeVariant;
        using (Isolate())
        {
            foreach (var theme in Themes)
            {
                Application.Current.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
                RenderSetup(folder, theme, report);
                RenderMainWindow(folder, theme, report);
                RenderSyncSetup(folder, theme, report);
                RenderToast(folder, theme, report);
                RenderFileDialogs(folder, theme, report);
            }

            RenderTrayIcons(folder, report);
        }

        Application.Current.RequestedThemeVariant = previousTheme;
        return report;
    }

    private static void RenderSetup(string folder, string theme, SnapshotReport report)
    {
        foreach (var page in Enum.GetValues<SetupSnapshotPage>())
        {
            var name = $"setup-{page.ToString().ToLowerInvariant()}";
            if (!OperatingSystem.IsWindows())
            {
                report.Skipped.Add(($"{name}-{theme}.png", "the setup assistant exists on Windows only (macOS: the app bundle and the dmg)"));
                continue;
            }

            RenderSetupPage(folder, $"{name}-{theme}.png", page, report);
        }
    }

    /// <summary>
    /// One page of the setup with fixed values (MatSetupWindow, MatDriveSetup.Create): nothing is installed, removed or asked
    /// from the system. Progress shows the steps of an installation two thirds along (the running bar would show wherever its
    /// animation happens to be), Finish the end of one that worked.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RenderSetupPage(string folder, string file, SetupSnapshotPage page, SnapshotReport report)
    {
        // An update brings 1.0.0 over 0.9.0; the uninstall removes the installed 1.0.0.
        var installed = page == SetupSnapshotPage.Update ? "0.9.0" : Version;
        var hold = new TaskCompletionSource();
        var window = Setup.MatDriveSetup.Create(page == SetupSnapshotPage.Uninstall, page == SetupSnapshotPage.Update, installed, ProgramFolder, async run =>
        {
            if (page != SetupSnapshotPage.Progress)
            {
                return;
            }

            run.Progress.Report(new MatSetupReport($"Installiere MatDrive nach {ProgramFolder}", MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport("Programmdatei kopiert", MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Startmenü-Eintrag angelegt", "Start menu entry created"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport("Autostart bei der Windows-Anmeldung eingerichtet", MatSetupStepState.Running, 65));
            await hold.Task;
        });
        window.Show();
        Settle(window);
        if (page == SetupSnapshotPage.Options)
        {
            window.GoTo(MatSetupStepKind.Options);
        }
        else if (page is SetupSnapshotPage.Progress or SetupSnapshotPage.Finish)
        {
            _ = window.RunAsync();
        }

        Settle(window);
        Save(window, folder, file, report);
        hold.TrySetResult();
        Settle(window);
        window.Close();
    }

    private static void RenderMainWindow(string folder, string theme, SnapshotReport report)
    {
        var settings = SettingsService.Get();
        var window = new MainWindow();
        window.ShowFromTray();
        window.Width = settings.WindowWidth;
        window.Height = settings.WindowHeight;
        Settle(window, waitLonger: true);

        foreach (var (name, show) in new (string, Action)[]
                 {
                     ("overview", window.ShowOverview),
                     ("files", window.ShowFiles),
                     ("activity", window.ShowActivity),
                     ("selection", window.ShowSelection),
                 })
        {
            show();
            if (name == "selection")
            {
                // the tree with Fotos open: its archive is not on this computer, so Fotos is ticked partly
                Wait(window.SelectionPage.Tree.Loading);
                Wait(window.SelectionPage.Tree.ExpandAsync(3));
            }

            if (name == "files")
            {
                // the top of Anna's drive: the photo archive not on this computer, the CV only online, the household book chosen
                Wait(window.FilesPage.Loading);
                window.FilesPage.SelectByName("Haushaltsbuch 2026.xlsx");
            }

            Settle(window, waitLonger: true);
            Save(window, folder, $"main-{name}-{theme}.png", report);
            if (name == "files")
            {
                RenderFilesDragAndDrop(window, folder, theme, report);
            }
        }

        window.ShowSettings(Pages.SettingsPage.AccountTab);
        Settle(window);
        Save(window, folder, $"main-account-{theme}.png", report);
        window.ShowSettings(Pages.SettingsPage.FolderTab);
        Settle(window);
        Save(window, folder, $"main-folder-{theme}.png", report);
        window.ShowSettings(Pages.SettingsPage.GeneralTab);
        Settle(window);
        Save(window, folder, $"main-settings-{theme}.png", report);

        // The about page tells this machine's system and folders: the pictures show a typical installation instead.
        window.ShowAbout();
        var about = (Pages.AboutPage)window.CurrentPage!;
        about.SystemText.Text = OperatingSystem.IsMacOS()
            ? $"macOS 15.5 ({UpdateService.PlatformKey}), .NET 10.0.0"
            : $"Microsoft Windows 10.0.26100 ({UpdateService.PlatformKey}), .NET 10.0.0";
        about.DataText.Text = OperatingSystem.IsMacOS() ? "/Users/anna/Library/Application Support/MatDrive" : DataFolder;
        about.FolderText.Text = SyncFolder;
        Settle(window);
        Save(window, folder, $"main-about-{theme}.png", report);

        window.ShowOverview();
        window.ToggleSidebar();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-folded-{theme}.png", report);
        window.ToggleSidebar();
        Settle(window);

        // The mass-delete guard waiting for an answer.
        SyncService.SampleForSnapshots = SampleData.View(syncing: false,
            massDelete: new MassDeletePrompt(184, 0, ["Projekte/Umbau 2026/Angebot Küche.pdf", "Projekte/Umbau 2026/Grundriss EG.pdf", "Projekte/Notizen.docx"]));
        window.OverviewPage.Refresh();
        window.RefreshStatus();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-massdelete-{theme}.png", report);
        SyncService.SampleForSnapshots = SampleData.View();

        // "Nur in der App": no folder synced – the overview and Einstellungen › Einbindung
        SettingsService.SetIntegration(IntegrationMode.AppOnly);
        SyncService.SampleForSnapshots = SampleData.ViewAppOnly();
        window.ShowOverview();
        window.OverviewPage.Refresh();
        window.RefreshStatus();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-apponly-{theme}.png", report);
        window.ShowSettings(Pages.SettingsPage.FolderTab);
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-apponly-settings-{theme}.png", report);
        SettingsService.SetIntegration(IntegrationMode.Integrated);
        SyncService.SampleForSnapshots = SampleData.View();

        window.IsExiting = true;
        window.Close();

        // Not signed in: the first start after the setup (the sign-in in the browser, then the code it shows; no network: the code is a fixed one).
        var account = SettingsService.Get().Account;
        SettingsService.UpdateAccount(_ => new AccountSettings { Folder = account.Folder });
        SyncService.SampleForSnapshots = null;
        var signIn = new MainWindow();
        signIn.ShowFromTray();
        signIn.Width = settings.WindowWidth;
        signIn.Height = settings.WindowHeight;
        signIn.ShowSettings(Pages.SettingsPage.AccountTab);
        Settle(signIn, waitLonger: true);
        Save(signIn, folder, $"main-signin-{theme}.png", report);
        signIn.SettingsPage.ShowBrowserCode("KXQ4-7MPA");
        Settle(signIn);
        Save(signIn, folder, $"main-signin-code-{theme}.png", report);
        signIn.SettingsPage.ShowSignInWay(appPassword: false);
        signIn.IsExiting = true;
        signIn.Close();
        SampleData.SignIn(SyncFolder);
        SyncService.SampleForSnapshots = SampleData.View();
    }

    /// <summary>
    /// The setup after the sign-in (SyncSetupWindow) with Anna's drive: the folder, the selection (Fotos partly – without the archive –, Projekte, not Rechnungen),
    /// Windows' files on demand and the summary; and the overview while the setup is not done. The free space of the drive is a fixed one.
    /// </summary>
    private static void RenderSyncSetup(string folder, string theme, SnapshotReport report)
    {
        var settings = SettingsService.Get();
        SampleData.SignIn(WizardFolder, setupCompleted: false);
        SyncService.SampleForSnapshots = SampleData.View(setupRequired: true);
        try
        {
            var window = new MainWindow();
            window.ShowFromTray();
            window.Width = settings.WindowWidth;
            window.Height = settings.WindowHeight;
            window.ShowOverview();
            Settle(window, waitLonger: true);
            Save(window, folder, $"main-setuprequired-{theme}.png", report);
            window.IsExiting = true;
            window.Close();

            foreach (var step in new[] { Setup.SyncSetupStep.Integration, Setup.SyncSetupStep.Folder, Setup.SyncSetupStep.Selection, Setup.SyncSetupStep.Files, Setup.SyncSetupStep.Summary })
            {
                var name = $"wizard-{step.ToString().ToLowerInvariant()}-{theme}.png";
                var wizard = new Setup.SyncSetupWindow();
                if (!wizard.Steps.Contains(step))
                {
                    report.Skipped.Add((name, "files on demand exist on Windows only (macOS: every file, or Finder with the File Provider)"));
                    wizard.Close();
                    continue;
                }

                wizard.Show();
                Settle(wizard);
                if (step is not (Setup.SyncSetupStep.Folder or Setup.SyncSetupStep.Integration))
                {
                    wizard.GoTo(Setup.SyncSetupStep.Selection);
                    wizard.SomeChoice.IsChecked = true;
                    Wait(wizard.Tree.Loading);
                    Wait(wizard.Tree.ExpandAsync(3)); // Fotos
                    wizard.Tree.Toggle(7); // without "Archiv 2019–2023"
                    wizard.Tree.Toggle(5); // without Rechnungen
                    wizard.GoTo(step);
                }

                Settle(wizard, waitLonger: true);
                Save(wizard, folder, name, report);
                wizard.Close();
                Settle(wizard);
            }

            // "Nur in der App": no folder, no selection – the summary says what that means
            var appOnly = new Setup.SyncSetupWindow();
            appOnly.Show();
            Settle(appOnly);
            appOnly.IntegrationChoice(IntegrationMode.AppOnly).IsChecked = true;
            appOnly.GoTo(Setup.SyncSetupStep.Summary);
            Settle(appOnly, waitLonger: true);
            Save(appOnly, folder, $"wizard-summary-apponly-{theme}.png", report);
            appOnly.Close();
            Settle(appOnly);
        }
        finally
        {
            SampleData.SignIn(SyncFolder);
            SyncService.SampleForSnapshots = SampleData.View();
        }
    }

    /// <summary>"Freigeben" of the folder "Umbau 2026" (a link with password, until the end of the year, upload; two people) and the versions of "Angebot Küche.pdf".</summary>
    private static void RenderFileDialogs(string folder, string theme, SnapshotReport report)
    {
        var items = SampleDrive.Items();
        var share = new Dialogs.ShareDialog(items.First(i => i.Id == SampleDrive.SharedFolderId));
        share.Show();
        Wait(share.Loading);
        Settle(share, waitLonger: true);
        Save(share, folder, $"dialog-share-{theme}.png", report);
        share.Tabs.SelectedItem = share.PeopleTab;
        Settle(share, waitLonger: true);
        Save(share, folder, $"dialog-share-people-{theme}.png", report);
        share.Close();
        Settle(share);

        var versions = new Dialogs.VersionsDialog(items.First(i => i.Id == SampleDrive.OfferId));
        versions.Show();
        Wait(versions.Loading);
        versions.Table.SelectedItem = versions.Versions[1];
        Settle(versions, waitLonger: true);
        Save(versions, folder, $"dialog-versions-{theme}.png", report);
        versions.Close();
        Settle(versions);
    }

    private static void RenderToast(string folder, string theme, SnapshotReport report)
    {
        var toast = MatNotification.Show("Anmeldung abgelaufen", "MatDrive gleicht nicht mehr ab. Bitte neu anmelden – der Ordner bleibt, wie er ist.", isWarning: true);
        Settle(toast);
        Save(toast, folder, $"toast-{theme}.png", report);
        toast.Close();
        Settle(toast);
    }

    /// <summary>The tray / menu bar icons at 64 px (TRAY-02 with a sign in the dot): every state, in colour (Windows) and as the template image (macOS).</summary>
    private static void RenderTrayIcons(string folder, SnapshotReport report)
    {
        foreach (var (template, platform) in new[] { (false, "windows"), (true, "macos") })
        {
            using var mark = Tray.TrayIcon.Mark(template);
            foreach (var state in TrayStates)
            {
                var name = $"tray-{state.ToString().ToLowerInvariant()}-{platform}.png";
                using var bitmap = Tray.TrayIcons.Draw(mark, state, template);
                bitmap.Save(Path.Combine(folder, name));
                report.Written.Add(name);
            }
        }
    }

    /// <summary>Waits for a task of the UI thread while the dispatcher keeps running (its continuations come back to this thread).</summary>
    private static void Wait(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        task.GetAwaiter().GetResult();
    }

    /// <summary>Lets the dispatcher, the layout and the render timer run; longer for the background image decoding and animations.</summary>
    private static void Settle(TopLevel topLevel, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 40 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 40 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        topLevel.UpdateLayout();
    }

    /// <summary>
    /// "Dateien" while files of the computer are dragged onto the folder row "Projekte" (the row in the accent, the words of the drop) and while they go up (the strip:
    /// file 3 of 8, the bytes, Abbrechen).
    /// </summary>
    private static void RenderFilesDragAndDrop(MainWindow window, string folder, string theme, SnapshotReport report)
    {
        var page = window.FilesPage;
        var projects = page.Rows.First(r => r.Item.Name == "Projekte");
        page.Table.Select([]);
        Settle(window);
        page.Table.HighlightRow(projects);
        page.Table.ShowDrop(F("Hier ablegen: in „{0}“ hochladen", "Drop here: upload to “{0}”", "Projekte"));
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-files-drop-{theme}.png", report);
        page.Table.HighlightRow(null);
        page.Table.ShowDrop(null);

        string[] names = ["Baustelle 01.jpg", "Baustelle 02.jpg", "Baustelle 03.jpg", "Baustelle 04.jpg", "Baustelle 05.jpg", "Rechnung Fliesen.pdf", "Notizen Bauleiter.docx", "Maße.xlsx"];
        var plan = new UploadPlan(names.Select(n => new UploadEntry(Path.Combine("C:", "Fotos", n), [], 3_400_000)).ToList(), [], names.Length * 3_400_000L);
        page.UploadProgress.Start(plan, T("Meine Ablage", "My Drive"));
        page.UploadProgress.Report(new UploadProgress(3, names.Length, 2 * 3_400_000L + 1_250_000, plan.TotalBytes, names[2]));
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-files-upload-{theme}.png", report);
        page.UploadProgress.Stop();
        page.SelectByName("Haushaltsbuch 2026.xlsx");
    }

    private static void Save(TopLevel topLevel, string folder, string name, SnapshotReport report)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        // "using" keeps the bitmap alive until Skia has encoded it (otherwise the finalizer may free its pixels mid-encode) and frees it right after
        using var frame = topLevel.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{name}: no frame was rendered");
        frame.Save(Path.Combine(folder, name));
        report.Written.Add(name);
    }

    /// <summary>Pins clock, version and computer name, keeps tokens, policies and autostart in memory and shows the sample account instead of an engine.</summary>
    private static IDisposable Isolate()
    {
        AppClock.Pin(Moment);
        AppInfo.Pin(Version, Channel, buildNumber: 0, MachineName);
        AutostartService.UseInMemoryEntry(true);
        TokenStore.UseMemoryForTests(true);
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        FolderRules.OtherCloudFoldersForTests = () => [];
        FolderRules.FreeBytesForTests = _ => 214_748_364_800; // 200 GB free
        FolderRules.PlatformForTests = _ => new OnDemandPlatform(OperatingSystem.IsWindows(), new Version(10, 0, 26100), "NTFS", IsNetworkDrive: false);
        // the setting Language is the one the pictures are drawn in (the row shows it chosen, without "Jetzt neu starten")
        SettingsService.Update(settings => settings with { Language = MatDesktop.MatLanguage.Setting });
        SampleData.SignIn(SyncFolder);
        SyncService.SampleForSnapshots = SampleData.View();
        return new Restore(() =>
        {
            SyncService.SampleForSnapshots = null;
            FolderRules.OtherCloudFoldersForTests = null;
            FolderRules.FreeBytesForTests = null;
            FolderRules.PlatformForTests = null;
            ProcessRunner.ForTests = null;
            AccessPolicy.UsePolicyReaderForTests(null);
            TokenStore.UseMemoryForTests(false);
            AutostartService.UseInMemoryEntry(null);
            AppInfo.Pin(null);
            AppClock.Pin(null);
        });
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>What a snapshot wrote (file names) and what it left out, with the reason.</summary>
internal sealed class SnapshotReport
{
    public List<string> Written { get; } = [];

    public List<(string File, string Reason)> Skipped { get; } = [];
}

/// <summary>The pages of the setup that "MatDrive --snapshot" draws (setup-welcome ... setup-uninstall).</summary>
internal enum SetupSnapshotPage
{
    Welcome,
    Options,
    Progress,
    Finish,
    Update,
    Uninstall,
}
