using Avalonia.Headless.XUnit;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Setup;
using static MatDriveDesktop.Tests.UiLoop;
using static MatDriveDesktop.Tests.UiTests;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The setup after the sign-in, headless against <see cref="FakeDriveServer"/>: the steps with Weiter / Zurück, the folder refused or merged, the tree of the server
/// ("only Projekte/A"), Windows' files on demand, the summary with the size against the free space, "Synchronisierung starten" (only then the engine runs), and the
/// setup closed early: the state "Einrichtung nicht abgeschlossen" in the title bar, the overview card and the tray.
/// </summary>
public sealed class SetupUiTests
{
    [AvaloniaFact]
    public void The_setup_chooses_the_folder_only_Projekte_A_and_all_files_then_starts_the_sync()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        var a = server.AddFolder("Projekte");
        server.AddFolder("Projekte/A");
        server.AddFolder("Projekte/B");
        server.AddFolder("Projekte/C");
        server.AddFolder("Fotos");
        server.AddFile("Projekte/A/plan.txt", new byte[2048]);
        server.AddFile("Projekte/B/b.txt", new byte[4096]);
        server.AddFile("Fotos/bild.jpg", new byte[8192]);
        SignIn(data, server);

        var wizard = SetupCoordinator.Show(null);
        Settle(wizard);
        var windows = SetupService.OffersFilesOnDemand;
        Assert.Equal(windows
                ? [SyncSetupStep.Integration, SyncSetupStep.Folder, SyncSetupStep.Selection, SyncSetupStep.Files, SyncSetupStep.Summary]
                : [SyncSetupStep.Integration, SyncSetupStep.Folder, SyncSetupStep.Selection, SyncSetupStep.Summary],
            wizard.Steps);
        Assert.Equal($"Schritt 1 von {wizard.Steps.Count}", wizard.StepText);
        Assert.False(wizard.BackButton.IsVisible);
        Assert.Equal(Path.Combine(data.Folder, "MatDrive"), wizard.Plan.Folder);

        // how MatDrive appears: in Explorer / Finder by default
        Assert.Equal(SyncSetupStep.Integration, wizard.CurrentStep);
        Assert.True(wizard.IntegrationChoice(Core.Models.IntegrationMode.Integrated).IsChecked);
        Click(wizard.PrimaryButton);
        Settle(wizard);
        Assert.Equal(SyncSetupStep.Folder, wizard.CurrentStep);

        // a system folder: refused at the field, Weiter stays
        Assert.False(wizard.SetFolder(Path.Combine(data.Folder, "Windows", "MatDrive")));
        Assert.Contains("Ordner des Systems", wizard.FolderField.Error);
        Click(wizard.PrimaryButton);
        Settle(wizard);
        Assert.Equal(SyncSetupStep.Folder, wizard.CurrentStep);

        // a folder that is not empty: merged
        var folder = Path.Combine(data.Folder, "Meine Ablage");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Notiz.txt"), "lokal");
        Assert.True(wizard.SetFolder(folder));
        Assert.Null(wizard.FolderField.Error);
        Assert.True(wizard.MergeNote.IsVisible);
        Assert.Contains("zusammengeführt", wizard.MergeNote.Text);
        Click(wizard.PrimaryButton);
        Settle(wizard);

        // what is synced: everything by default; only Projekte/A through the tree
        Assert.Equal(SyncSetupStep.Selection, wizard.CurrentStep);
        Assert.True(wizard.EverythingChoice.IsChecked);
        Assert.False(wizard.Tree.IsEnabled);
        wizard.SomeChoice.IsChecked = true;
        WaitFor(wizard.Tree.Loading);
        Settle(wizard);
        Assert.True(wizard.Tree.IsEnabled);
        Assert.Equal(["Fotos", "Projekte"], wizard.Tree.Rows.Select(r => r.Path));
        Click(wizard.Tree.NoneButton);
        WaitFor(wizard.Tree.ExpandAsync(a));
        Assert.Equal(["Fotos", "Projekte", "Projekte/A", "Projekte/B", "Projekte/C"], wizard.Tree.Rows.Select(r => r.Path));
        wizard.Tree.RowOf(server.IdOf("Projekte/A"))!.Box.PerformClick();
        Assert.Equal(CheckState.Partial, wizard.Tree.RowOf(a)!.State);
        Assert.Equal(new[] { "Fotos", "Projekte/B", "Projekte/C" }.Select(server.IdOf).Order(), wizard.Tree.Excluded);
        Pump(() => wizard.SizesSettled);
        Settle(wizard);
        Assert.NotNull(wizard.Tree.RowOf(server.IdOf("Projekte/B"))!.SizeText); // the sizes from one listing of the feed
        Click(wizard.PrimaryButton);
        Settle(wizard);

        if (windows)
        {
            Assert.Equal(SyncSetupStep.Files, wizard.CurrentStep);
            Assert.True(wizard.OnDemandChoice.IsChecked); // the default
            wizard.AllLocalChoice.IsChecked = true;
            Click(wizard.PrimaryButton);
            Settle(wizard);
        }

        // the summary: the folder, one folder, 2 KB to download – more than the drive has free
        Assert.Equal(SyncSetupStep.Summary, wizard.CurrentStep);
        Assert.Equal("Synchronisierung starten", wizard.PrimaryButton.Content);
        Assert.StartsWith(folder, wizard.SummaryFolder);
        Assert.Contains("zusammengeführt", wizard.SummaryFolder);
        Assert.Equal("Nur ausgewählte Ordner – 1 Ordner: Projekte/A (neue Ordner kommen dazu)", wizard.SummarySelection);
        Assert.Contains("Herunterzuladen: 2,00 KB", wizard.SummarySpace);
        Assert.False(wizard.SpaceNote.IsVisible);
        FolderRules.FreeBytesForTests = _ => 1000;
        Click(wizard.BackButton);
        Click(wizard.PrimaryButton);
        Settle(wizard);
        Assert.True(wizard.SpaceNote.IsVisible);
        Assert.StartsWith("Das passt nicht", wizard.SpaceNote.Text);
        FolderRules.FreeBytesForTests = _ => 100L << 30;
        Click(wizard.BackButton);
        Click(wizard.PrimaryButton);
        Settle(wizard);
        Assert.False(wizard.SpaceNote.IsVisible);

        // nothing synced until here
        Assert.Null(SyncService.Engine);
        Assert.Equal(SyncState.SetupRequired, SyncService.Status.State);

        WaitFor(wizard.StartAsync());
        Assert.True(wizard.Completed);
        Assert.False(wizard.IsVisible);
        Assert.Null(SetupCoordinator.Window);
        var account = AccountService.Current;
        Assert.True(account.SetupCompleted);
        Assert.Equal(folder, account.Folder);
        Assert.Equal(3, account.ExcludedFolderIds.Count);
        Assert.False(SettingsService.Get().FilesOnDemand && windows);
        Assert.NotNull(SyncService.Engine);
        Pump(() => File.Exists(Path.Combine(folder, "Projekte", "A", "plan.txt")) && server.Exists("Notiz.txt"));
        Assert.False(Directory.Exists(Path.Combine(folder, "Fotos")));
        Assert.False(File.Exists(Path.Combine(folder, "Projekte", "B", "b.txt")));
        System.Threading.Tasks.Task.Run(SyncService.StopAsync).GetAwaiter().GetResult();
    }

    [AvaloniaFact]
    public void Closing_the_setup_leaves_the_account_signed_in_and_the_window_and_the_tray_lead_back_to_it()
    {
        using var data = new TestData();
        var server = new FakeDriveServer();
        server.AddFolder("Projekte");
        SignIn(data, server);
        SyncService.Start();

        var wizard = SetupCoordinator.Show(null);
        Settle(wizard);
        Click(wizard.LaterButton);
        Settle(wizard);
        Assert.False(wizard.Completed);
        Assert.Null(SetupCoordinator.Window);
        Assert.True(AccountService.IsSignedIn);
        Assert.Null(SyncService.Engine);
        Assert.Equal(SyncState.SetupRequired, SyncService.Status.State);

        var window = Open();
        Assert.True(window.OverviewPage.SetupCard.IsVisible);
        Assert.False(window.OverviewPage.SignInCard.IsVisible);
        Assert.Equal("Nicht eingerichtet", window.OverviewPage.StateTile.Value);
        Assert.Equal($"{SetupService.NotCompletedMessage} – fortsetzen", window.StatusLine);
        Assert.Contains("Einrichtung fortsetzen", TextsOf(window.OverviewPage.SetupCard));

        using (var tray = new Tray.TrayIcon(App.Instance))
        {
            var entries = tray.Menu.Build();
            Assert.Equal(SetupService.NotCompletedMessage, entries[1].Text);
            Assert.Contains(entries, e => e.Text == "Einrichtung fortsetzen …");
            Assert.DoesNotContain(entries, e => e.Text?.StartsWith("Pausieren", StringComparison.Ordinal) == true);
            Assert.Equal(SyncState.SetupRequired, Tray.TrayIcon.State);
        }

        // the title bar opens it again
        Click(window.PauseButton);
        Settle(window);
        Assert.NotNull(SetupCoordinator.Window);
        var again = SetupCoordinator.Window!;
        Assert.Same(again, SetupCoordinator.Show(window)); // one at a time
        again.Close();
        Settle(window);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void The_setup_renders_every_step_in_light_and_dark()
    {
        using var data = new TestData();
        Sample(data);
        Core.Business.SampleData.SignIn(Path.Combine(data.Folder, "MatDrive"), setupCompleted: false);
        SyncService.SampleForSnapshots = Core.Business.SampleData.View(setupRequired: true);
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Avalonia.Application.Current!.RequestedThemeVariant = theme;
            var wizard = new SyncSetupWindow();
            wizard.Show();
            Settle(wizard);
            foreach (var step in wizard.Steps)
            {
                wizard.GoTo(step);
                if (step == SyncSetupStep.Selection)
                {
                    wizard.SomeChoice.IsChecked = true;
                    WaitFor(wizard.Tree.Loading);
                }

                Settle(wizard);
                Assert.Equal(step, wizard.CurrentStep);
                Save(wizard, $"Setup-{step}-{theme}");
            }

            Assert.Contains("3,06 GB", wizard.SummarySpace); // the sample drive with Dateien bei Bedarf / every file
            wizard.Close();
        }

        Avalonia.Application.Current!.RequestedThemeVariant = null;
    }

    private static void SignIn(TestData data, FakeDriveServer server)
    {
        AccountService.HandlerForTests = () => server;
        SettingsService.SetFolder(Path.Combine(data.Folder, "MatDrive"));
        System.Threading.Tasks.Task.Run(() => AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC"))
            .GetAwaiter().GetResult();
        Assert.True(SetupService.IsRequiredNow);
    }
}
