using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Dialogs;
using MatDriveDesktop.Pages;
using MatDriveDesktop.Setup;
using static MatDriveDesktop.Tests.UiLoop;
using static MatDriveDesktop.Tests.UiTests;

namespace MatDriveDesktop.Tests;

/// <summary>The tests that switch the language of the process run alone: every other test reads the German texts.</summary>
[CollectionDefinition(nameof(LanguageCollection), DisableParallelization = true)]
public sealed class LanguageCollection;

/// <summary>
/// MatDrive in English (MatDesign docs/LANGUAGES.md, section 6): every page and settings tab of the main window (signed in with the sample, also "Nur in der App", the setup not
/// done, nobody signed in), the steps of the setup, "Freigeben" and "Versionen" and the tray menu show no German text: no ä, ö, ü or ß and none of the German words of
/// <see cref="GermanWord"/>. The texts read are what a person reads or hears: the text of a text block, the content and header of a control, a watermark, a tooltip, the name for
/// a screen reader, the title, description, label and hint of MatDesktop's rows and fields. Anna's files and folders (the sample drive, the paths of the activity, the
/// conflict copy's name on the disk) are data and stay as they are: <see cref="IsData"/>.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed partial class LanguageTests : IDisposable
{
    /// <summary>Texts that are German on purpose: the name of a language in itself.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "Deutsch" };

    private readonly TestData _data;

    public LanguageTests()
    {
        // English before the test data, so what the fresh data folder makes is made in the language of the program
        App.ApplyLanguage("en");
        _data = new TestData();
    }

    public void Dispose()
    {
        App.ApplyLanguage("de");
        _data.Dispose();
    }

    [GeneratedRegex(@"[äöüÄÖÜß]|\b(?:und|oder|nicht|kein|keine|keinen|mit|ohne|für|bei|auf|von|vom|zum|zur|der|die|das|den|dem|des|ist|sind|wird|werden|alle|Datei|Dateien|Ordner|Übersicht|Aktivität|Auswahl|Einbindung|Bandbreite|Allgemein|Erweitert|Konto|Einstellungen|Speichern|Zurück|Weiter|Abbrechen|Schließen|Papierkorb|Freigeben|Versionen|Hochladen|Herunterladen|Verschieben|Umbenennen|Neu|Neuer|Strg|Uhr|Anmelden|Abmelden|Trennen|Verbindungen?|Einrichtung|Synchronisierung|abgleichen|Aktuell|Pausieren|Fortsetzen|Zuletzt|Stern|Hier|Später|Schritt|Gerät|Speicherplatz|Link kopieren)\b")]
    private static partial Regex GermanWord();

    [AvaloniaFact]
    public void Every_page_dialog_and_setup_step_speaks_english()
    {
        Assert.False(MatLanguage.IsGerman);
        var folder = Path.Combine(_data.Folder, "MatDrive");
        Sample(_data);
        var data = DataTexts();
        var found = new SortedSet<string>(StringComparer.Ordinal);

        void Look(Window window, string where, bool waitLonger = false)
        {
            Settle(window, waitLonger);
            foreach (var text in TextsOf(window))
            {
                if (!Allowed.Contains(text) && !IsData(text, data) && GermanWord().IsMatch(text))
                {
                    found.Add($"{where}: {text}");
                }
            }
        }

        // signed in, the folder synced: every page and every tab of the settings
        var window = Open();
        window.ShowOverview();
        Look(window, "Overview");
        window.ShowFiles();
        WaitFor(window.FilesPage.Loading);
        Look(window, "Files", waitLonger: true);
        window.ShowActivity();
        Look(window, "Activity");
        window.ShowSelection();
        WaitFor(window.SelectionPage.Tree.Loading);
        WaitFor(window.SelectionPage.Tree.ExpandAsync(3));
        Look(window, "Selection");
        window.ShowSettings();
        var tabs = window.SettingsPage.Tabs;
        for (var index = 0; index < tabs.ItemCount; index++)
        {
            tabs.SelectedIndex = index;
            Look(window, $"Settings, tab {index}");
        }

        window.ShowAbout();
        Look(window, "About");

        // the question of the mass-delete guard
        SyncService.SampleForSnapshots = SampleData.View(syncing: false, massDelete: new MassDeletePrompt(120, 3, ["Projekte/Plan.pdf"]));
        window.ShowOverview();
        Look(window, "Overview, mass delete");
        window.IsExiting = true;
        window.Close();

        // "Freigeben" (link and people) and "Versionen"
        var items = SampleDrive.Items();
        var share = new ShareDialog(items.First(item => item.Id == SampleDrive.SharedFolderId));
        share.Show();
        WaitFor(share.Loading);
        Look(share, "Share, link", waitLonger: true);
        share.Tabs.SelectedItem = share.PeopleTab;
        Look(share, "Share, people", waitLonger: true);
        share.Close();
        var versions = new VersionsDialog(items.First(item => item.Id == SampleDrive.OfferId));
        versions.Show();
        WaitFor(versions.Loading);
        Look(versions, "Versions", waitLonger: true);
        versions.Close();

        // the tray menu
        using (var tray = new Tray.TrayIcon(App.Instance))
        {
            foreach (var entry in tray.Menu.Build())
            {
                if (entry.Text is { Length: > 0 } text && !IsData(text, data) && GermanWord().IsMatch(text))
                {
                    found.Add($"Tray: {text}");
                }
            }
        }

        // "Nur in der App"
        SettingsService.SetIntegration(IntegrationMode.AppOnly);
        SyncService.SampleForSnapshots = SampleData.ViewAppOnly();
        window = Open();
        window.ShowOverview();
        Look(window, "Overview, only in the app");
        window.ShowSettings(SettingsPage.FolderTab);
        Look(window, "Settings, integration, only in the app");
        window.IsExiting = true;
        window.Close();
        SettingsService.SetIntegration(IntegrationMode.Integrated);

        // the setup not done: the overview, then every step of the setup
        SampleData.SignIn(folder, setupCompleted: false);
        SyncService.SampleForSnapshots = SampleData.View(setupRequired: true);
        window = Open();
        window.ShowOverview();
        Look(window, "Overview, setup required");
        window.IsExiting = true;
        window.Close();
        foreach (var step in Enum.GetValues<SyncSetupStep>())
        {
            var wizard = new SyncSetupWindow();
            if (!wizard.Steps.Contains(step))
            {
                wizard.Close();
                continue;
            }

            wizard.Show();
            Settle(wizard);
            if (step is not (SyncSetupStep.Folder or SyncSetupStep.Integration))
            {
                wizard.GoTo(SyncSetupStep.Selection);
                wizard.SomeChoice.IsChecked = true;
                WaitFor(wizard.Tree.Loading);
                wizard.GoTo(step);
            }

            Look(wizard, $"Setup, {step}", waitLonger: true);
            wizard.Close();
            Settle(wizard);
        }

        var appOnly = new SyncSetupWindow();
        appOnly.Show();
        Settle(appOnly);
        appOnly.IntegrationChoice(IntegrationMode.AppOnly).IsChecked = true;
        appOnly.GoTo(SyncSetupStep.Summary);
        Look(appOnly, "Setup, summary, only in the app", waitLonger: true);
        appOnly.Close();
        Settle(appOnly);

        // nobody signed in: the sign-in
        SettingsService.UpdateAccount(_ => new AccountSettings { Folder = folder });
        SyncService.SampleForSnapshots = null;
        window = Open();
        window.ShowSettings(SettingsPage.AccountTab);
        Look(window, "Sign-in");
        window.SettingsPage.ShowSignInWay(appPassword: true);
        Look(window, "Sign-in, app password");
        window.SettingsPage.ShowBrowserCode("WXYZ-1234");
        Look(window, "Sign-in, code");
        window.IsExiting = true;
        window.Close();

        Assert.True(found.Count == 0, "German texts in the English program:\n" + string.Join("\n", found));
    }

    [AvaloniaFact]
    public void The_setting_row_offers_the_system_deutsch_and_english_in_english()
    {
        var page = new SettingsPage();
        var row = page.FindControl<MatLanguageRow>("LanguageRow")!;
        Assert.Equal(["Deutsch", "English"], row.Choice.Items.OfType<MatLanguageChoice>().Skip(1).Select(choice => choice.Label));
        Assert.StartsWith("Like the system", row.Choice.Items.OfType<MatLanguageChoice>().First().Label, StringComparison.Ordinal);
    }

    /// <summary>Anna's files and folders (the sample drive, the folders of the selection, the paths of the activity, the account): data, not texts of the program.</summary>
    private static HashSet<string> DataTexts()
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? part)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                return;
            }

            words.Add(part);
            foreach (var piece in part.Split('/', '\\', ' ', '.', '-', '_', '(', ')', '„', '“', '”', '·'))
            {
                if (piece.Length > 2)
                {
                    words.Add(piece);
                }
            }
        }

        // the names, devices ("BÜRO-MAC"), people ("Bert Krämer"), link notes and version authors of Anna's drive
        foreach (var item in SampleDrive.Items())
        {
            Add(item.Name);
            Add(item.ModifiedBy);
            var shares = SampleDrive.Shares(item);
            foreach (var link in shares.Links)
            {
                Add(link.Note);
            }

            foreach (var person in shares.People)
            {
                Add(person.Name);
            }

            foreach (var version in SampleDrive.Versions(item))
            {
                Add(version.Source);
                Add(version.CreatedBy);
            }
        }

        foreach (var remote in SampleData.Folders)
        {
            Add(remote.Path);
        }

        foreach (var entry in SampleData.View().Activity.Concat(SampleData.ViewAppOnly().Activity))
        {
            Add(entry.Path);
        }

        var account = SettingsService.Get().Account;
        Add(account?.UserName);
        Add(account?.DisplayName);
        Add(account?.Folder);
        return words;
    }

    private static bool IsData(string text, HashSet<string> data) =>
        data.Contains(text) || GermanWord().Matches(text).All(match => data.Any(word => word.Contains(match.Value, StringComparison.Ordinal) && text.Contains(word, StringComparison.Ordinal)));

    /// <summary>What a person reads or hears in a window, as it is drawn now.</summary>
    private static IEnumerable<string> TextsOf(Window window)
    {
        var controls = window.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)
            .Concat(window.GetLogicalDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible))
            .Distinct();
        foreach (var control in controls)
        {
            foreach (var text in TextsOf(control))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return text.Trim();
                }
            }
        }
    }

    private static IEnumerable<string?> TextsOf(Control control)
    {
        yield return AutomationProperties.GetName(control);
        yield return ToolTip.GetTip(control) as string;
        switch (control)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case TextBox box:
                yield return box.Watermark;
                break;
            case MatSettingRow row:
                yield return row.Title;
                yield return row.Description;
                break;
            case MatFormField field:
                yield return field.Label;
                yield return field.Hint;
                break;
            case Avalonia.Controls.Primitives.HeaderedContentControl headered:
                yield return headered.Header as string;
                yield return headered.Content as string;
                break;
            case ContentControl content:
                yield return content.Content as string;
                break;
        }
    }
}
