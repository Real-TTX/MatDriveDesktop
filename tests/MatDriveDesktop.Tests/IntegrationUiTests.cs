using Avalonia.Headless.XUnit;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Setup;
using static MatDriveDesktop.Tests.UiLoop;
using static MatDriveDesktop.Tests.UiTests;

namespace MatDriveDesktop.Tests;

/// <summary>
/// The window with the new choices, headless: the switch "Neue Ordner automatisch synchronisieren" in Auswahl (off: the ticks become inclusions, the folders inside
/// the partial ones are loaded first, on again: exclusions), "So erscheint MatDrive" in Einstellungen › Einbindung, and "Nur in der App" in the overview, the title
/// bar and the tray (no folder to open, nothing to pause); the setup with "Nur in der App" (only the summary after the choice); every new look light and dark.
/// </summary>
public sealed class IntegrationUiTests
{
    [AvaloniaFact]
    public void The_switch_in_Auswahl_turns_the_ticks_into_inclusions_and_back_and_saves_them()
    {
        using var data = new TestData();
        Sample(data); // Fotos partly (without its archive 7), Projekte, Rechnungen
        var window = Open();
        window.ShowSelection();
        var tree = window.SelectionPage.Tree;
        WaitFor(tree.Loading);
        Settle(window);
        Assert.True(tree.NewFoldersRow.IsVisible);
        Assert.True(tree.NewFoldersSwitch.IsChecked);
        Assert.Contains(Controls.FolderTree.NewFoldersTitle, TextsOf(window));

        // off: Fotos is partial, so its folders are loaded – the same ticks as inclusions
        tree.NewFoldersSwitch.IsChecked = false;
        WaitFor(tree.ModeChanging);
        Settle(window);
        Assert.Equal(FolderSelectionMode.Include, tree.Selection.Mode);
        Assert.Equal(SyncSelection.Including([1, 4, 5]), tree.Value);
        Assert.Equal(CheckState.Partial, tree.RowOf(3)!.State);
        Assert.True(window.SelectionPage.IsChanged);
        Click(window.SelectionPage.ApplyButton);
        Settle(window);
        var account = AccountService.Current;
        Assert.Equal(FolderSelectionMode.Include, account.SelectionMode);
        Assert.Equal([1L, 4L, 5L], account.IncludedFolderIds);
        Assert.Contains("neue Ordner daneben", window.SelectionPage.Message.Text);
        Save(window, "Selection-NewFoldersOff");

        // the page opened again shows the switch off and the same ticks; on again: exclusions
        window.ShowOverview();
        window.ShowSelection();
        WaitFor(tree.Loading);
        Settle(window);
        Assert.False(tree.NewFoldersSwitch.IsChecked);
        Assert.Equal(CheckState.Partial, tree.RowOf(3)!.State);
        tree.NewFoldersSwitch.IsChecked = true;
        WaitFor(tree.ModeChanging);
        Assert.Equal(SyncSelection.Excluding([7]), tree.Value);
        Click(window.SelectionPage.ApplyButton);
        Settle(window);
        Assert.Equal(SyncSelection.Excluding([7]), AccountService.Current.Selection);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void Only_in_the_app_shows_no_folder_and_nothing_to_pause_in_the_overview_the_title_bar_and_the_tray()
    {
        using var data = new TestData();
        Sample(data);
        SettingsService.SetIntegration(IntegrationMode.AppOnly);
        SyncService.SampleForSnapshots = SampleData.ViewAppOnly();
        SyncService.Pause(TimeSpan.FromMinutes(30)); // a pause left from before means nothing here
        Assert.False(SyncService.IsPaused);
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Avalonia.Application.Current!.RequestedThemeVariant = theme;
            var window = Open();
            window.ShowOverview();
            Settle(window, waitLonger: true);
            Assert.Equal("Nur in der App", window.OverviewPage.StateTile.Value);
            Assert.Equal(AppFiles.IdleMessage, window.StatusLine);
            Assert.False(window.OverviewPage.PauseButton.IsVisible);
            var texts = TextsOf(window);
            Assert.DoesNotContain("MatDrive-Ordner öffnen", texts);
            Assert.Contains("Kein Ordner", texts);
            Save(window, $"Overview-AppOnly-{theme}");

            // Einstellungen › Einbindung: the choice, no folder, the cache
            window.ShowSettings(Pages.SettingsPage.FolderTab);
            Settle(window, waitLonger: true);
            var settings = window.SettingsPage;
            Assert.Equal("Einbindung", settings.FolderTabItem.Header);
            Assert.False(settings.FolderRow.IsVisible);
            Assert.True(settings.CacheRow.IsVisible);
            Assert.Contains("Nur in der App", TextsOf(settings));
            Save(window, $"Settings-AppOnly-{theme}");
            window.IsExiting = true;
            window.Close();
        }

        Avalonia.Application.Current!.RequestedThemeVariant = null;
        using var tray = new Tray.TrayIcon(App.Instance);
        var entries = tray.Menu.Build();
        Assert.Equal("Nur in der App", entries[1].Text);
        Assert.DoesNotContain(entries, e => e.Text == "MatDrive-Ordner öffnen");
        Assert.Contains(entries, e => e.Text == "MatDrive öffnen");
        Assert.DoesNotContain(entries, e => e.Text?.StartsWith("Pausieren", StringComparison.Ordinal) == true);
        Assert.Contains(entries, e => e.Text?.StartsWith("Angebot Küche.docx", StringComparison.Ordinal) == true);
    }

    [AvaloniaFact]
    public void Einbindung_offers_the_three_ways_and_the_setup_with_only_in_the_app_has_no_folder_step()
    {
        using var data = new TestData();
        Sample(data);
        var window = Open();
        window.ShowSettings(Pages.SettingsPage.FolderTab);
        Settle(window);
        var settings = window.SettingsPage;
        Assert.True(settings.FolderRow.IsVisible);
        var titles = TextsOf(settings.IntegrationChoices);
        if (OperatingSystem.IsLinux())
        {
            Assert.DoesNotContain("Normaler Ordner", titles); // the first choice is that folder
        }
        else
        {
            Assert.Contains("Normaler Ordner", titles);
        }

        Assert.Contains("Nur in der App", titles);
        Assert.Contains(titles, t => t.EndsWith("(empfohlen)", StringComparison.Ordinal));
        Save(window, "Settings-Einbindung");
        window.IsExiting = true;
        window.Close();

        // the setup: "Nur in der App" leaves only the summary after the choice
        SampleData.SignIn(Path.Combine(data.Folder, "MatDrive"), setupCompleted: false);
        SyncService.SampleForSnapshots = SampleData.View(setupRequired: true);
        var wizard = new SyncSetupWindow();
        wizard.Show();
        Settle(wizard);
        Assert.Equal(SyncSetupStep.Integration, wizard.CurrentStep);
        wizard.IntegrationChoice(IntegrationMode.AppOnly).IsChecked = true;
        Assert.Equal([SyncSetupStep.Integration, SyncSetupStep.Summary], wizard.Steps);
        Assert.Equal("Schritt 1 von 2", wizard.StepText);
        Click(wizard.PrimaryButton);
        Settle(wizard);
        Assert.Equal(SyncSetupStep.Summary, wizard.CurrentStep);
        Assert.Equal("Nur in der App", wizard.SummaryIntegration);
        Assert.StartsWith("Kein Ordner", wizard.SummaryFolder);
        Assert.Contains("Zwischenspeicher", wizard.SummaryFiles);
        Assert.Contains("nur, was du öffnest", wizard.SummarySpace);
        Assert.False(wizard.SpaceNote.IsVisible);
        Save(wizard, "Setup-AppOnly-Summary");

        // a plain folder: the folder and the selection again, no files on demand
        Click(wizard.BackButton);
        wizard.IntegrationChoice(IntegrationMode.PlainFolder).IsChecked = true;
        Assert.Equal([SyncSetupStep.Integration, SyncSetupStep.Folder, SyncSetupStep.Selection, SyncSetupStep.Summary], wizard.Steps);
        wizard.GoTo(SyncSetupStep.Selection);
        Settle(wizard);
        Assert.False(wizard.Tree.NewFoldersRow.IsVisible); // "Alles": new folders come anyway
        wizard.SomeChoice.IsChecked = true;
        WaitFor(wizard.Tree.Loading);
        Settle(wizard);
        Assert.True(wizard.Tree.NewFoldersRow.IsVisible);
        wizard.Tree.NewFoldersSwitch.IsChecked = false;
        WaitFor(wizard.Tree.ModeChanging);
        wizard.Tree.SelectNone();
        wizard.Tree.Toggle(1); // only Projekte
        wizard.GoTo(SyncSetupStep.Summary);
        Settle(wizard);
        Assert.Equal(SyncSelection.Including([1]), wizard.Plan.Selection);
        Assert.Equal("Normaler Ordner", wizard.SummaryIntegration);
        Assert.Equal("Nur ausgewählte Ordner – 1 Ordner: Projekte (neue Ordner daneben nicht)", wizard.SummarySelection);
        Save(wizard, "Setup-PlainFolder-Summary");
        wizard.Close();
    }
}
