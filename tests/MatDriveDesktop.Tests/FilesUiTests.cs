using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MatCloud.Contract.Drive;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Dialogs;
using MatDriveDesktop.Pages;
using static MatDriveDesktop.Tests.UiLoop;
using static MatDriveDesktop.Tests.UiTests;

namespace MatDriveDesktop.Tests;

/// <summary>
/// "Dateien", "Freigeben" and "Versionen" headless against <see cref="FakeDriveServer"/>, driven like a person would: the list of the server, a folder opened with
/// Enter, a file opened through the cache, files dropped onto the page, F2 rename, Entf into the trash (asked first), the trash view and "Wiederherstellen", Strg+C
/// copies the link; a link with password and expiry made, copied, changed and deleted, a field error at the password and at the address, a person added, the role
/// changed, removed; the versions listed, one opened read-only, one restored; the folder modes show where each item is; the Explorer's "Link kopieren" through
/// the app's command; every new look light and dark.
/// </summary>
public sealed class FilesUiTests
{
    private static async Task<FakeDriveServer> SignInAsync(TestData data, IntegrationMode mode = IntegrationMode.AppOnly)
    {
        var server = new FakeDriveServer();
        AccountService.HandlerForTests = () => server;
        SettingsService.SetFolder(Path.Combine(data.Folder, "MatDrive"));
        await AccountService.SignInWithAppPasswordAsync(FakeDriveServer.Url, FakeDriveServer.Email, FakeDriveServer.Password, "ANNA-PC");
        data.FinishSetup();
        SettingsService.SetIntegration(mode);
        return server;
    }

    private static T WaitForDialog<T>(Window owner)
        where T : Window
    {
        Pump(() => owner.OwnedWindows.OfType<T>().Any());
        var dialog = owner.OwnedWindows.OfType<T>().First();
        Settle(dialog);
        return dialog;
    }

    /// <summary>Clicks the button of a dialog by its words.</summary>
    private static void ClickButton(Window dialog, string text)
    {
        var button = dialog.GetVisualDescendants().OfType<Button>().First(b => b.Content is IconLabel label && label.Text == text);
        Click(button);
    }

    [AvaloniaFact]
    public async Task The_page_browses_opens_uploads_by_drop_renames_trashes_and_restores()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        server.AddFolder("Projekte");
        server.AddFile("Projekte/Plan.txt", "plan");
        server.AddFile("Notizen.txt", "notizen");
        SyncService.Start();
        string? opened = null;
        Ui.OpenExternalForTests = path => opened = path;

        // "Nur in der App": the window opens on the files
        var window = Open();
        Assert.IsType<FilesPage>(window.CurrentPage);
        var page = window.FilesPage;
        WaitFor(page.Loading);
        Settle(window);
        Assert.Equal(["Projekte", "Notizen.txt"], page.Rows.Select(r => r.Item.Name));
        Assert.False(page.ShowsPresence); // no folder on this computer
        Assert.Equal(["Meine Ablage"], page.PathNames);
        Assert.False(page.OpenButton.IsEnabled);

        // Enter on a folder opens it
        page.SelectByName("Projekte");
        Settle(window);
        page.FocusList();
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        WaitFor(page.LastAction);
        WaitFor(page.Loading);
        Settle(window);
        Assert.Equal(["Meine Ablage", "Projekte"], page.PathNames);
        Assert.Equal(["Plan.txt"], page.Rows.Select(r => r.Item.Name));

        // a file opens through the cache of the app
        page.SelectByName("Plan.txt");
        Assert.True(page.OpenButton.IsEnabled);
        Assert.True(page.VersionsButton.IsEnabled);
        Click(page.OpenButton);
        WaitFor(page.LastAction);
        Assert.NotNull(opened);
        Assert.StartsWith(SyncService.CacheFolder(AccountService.Current), opened);
        Assert.Equal("plan", File.ReadAllText(opened));

        // files dropped onto the page go into the folder shown
        var dropped = Path.Combine(data.Folder, "Angebot.pdf");
        File.WriteAllText(dropped, "angebot");
        var transfer = new DataTransfer();
        var file = await window.StorageProvider.TryGetFileFromPathAsync(dropped);
        Assert.NotNull(file); // the headless platform hands out files of the computer as the system's drag and drop does
        transfer.Add(DataTransferItem.CreateFile(file));
        var middle = new Point(window.Width / 2, window.Height / 2);
        window.DragDrop(middle, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy);
        window.DragDrop(middle, RawDragEventType.Drop, transfer, DragDropEffects.Copy);
        Pump(() => server.Exists("Projekte/Angebot.pdf"));
        WaitFor(page.LastAction);
        WaitFor(page.Loading);
        Assert.Equal(["Angebot.pdf", "Plan.txt"], page.Rows.Select(r => r.Item.Name));
        Assert.Contains("hochgeladen", page.Snackbar.Text);
        Save(window, "Files-Folder");

        // F2 renames in the row (Enter saves, an error stays at the row, the part before the extension is selected), Entf asks and puts into the trash
        page.SelectByName("Angebot.pdf");
        Settle(window);
        page.FocusList();
        Settle(window);
        var renamedRow = page.Rows.Single(r => r.Item.Name == "Angebot.pdf");
        window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        WaitFor(page.LastAction);
        Settle(window);
        var box = page.Table.RenameBox;
        Assert.NotNull(box);
        Assert.Same(renamedRow, page.Table.EditingRow);
        Assert.Equal("Angebot", box.SelectedText);
        box.Text = "Plan.txt";
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        WaitFor(page.LastAction);
        Settle(window);
        Assert.NotNull(page.Table.RenameError); // the name is taken: the box stays with the error
        Assert.Same(renamedRow, page.Table.EditingRow);
        box.Text = "Angebot 2026.pdf";
        box.Focus();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        WaitFor(page.LastAction);
        Assert.Null(page.Table.EditingRow);
        Assert.True(server.Exists("Projekte/Angebot 2026.pdf"));
        Assert.Same(renamedRow, page.Rows.Single(r => r.Item.Name == "Angebot 2026.pdf")); // the same row, changed in place

        // Esc cancels an edit
        page.SelectByName("Plan.txt");
        page.FocusList();
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        WaitFor(page.LastAction);
        Settle(window);
        page.Table.RenameBox!.Text = "Anders.txt";
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        WaitFor(page.LastAction);
        Assert.Null(page.Table.EditingRow);
        Assert.True(server.Exists("Projekte/Plan.txt"));
        Assert.Equal("Angebot 2026.pdf", page.Rows.Single(r => r.Item.Id == server.IdOf("Projekte/Angebot 2026.pdf")).Item.Name);

        page.SelectByName("Angebot 2026.pdf");
        Settle(window);
        page.FocusList();
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        var ask = WaitForDialog<ConfirmDialog>(window);
        ClickButton(ask, "In den Papierkorb");
        WaitFor(page.LastAction);
        Assert.False(server.Exists("Projekte/Angebot 2026.pdf"));
        Assert.Equal(["Plan.txt"], page.Rows.Select(r => r.Item.Name));

        // the trash: Wiederherstellen
        page.Toolbar.FilterIndex = FilesPage.TrashView;
        WaitFor(page.Loading);
        Settle(window);
        Assert.Equal(["Angebot 2026.pdf"], page.Rows.Select(r => r.Item.Name));
        Assert.True(page.RestoreButton.IsVisible);
        Assert.False(page.UploadButton.IsVisible);
        Assert.Contains("war in Meine Ablage/Projekte", TextsOf(page.Table));
        page.SelectByName("Angebot 2026.pdf");
        Assert.Equal(["Wiederherstellen", "Endgültig löschen …"], page.MenuEntries(all: true).Select(e => e.Text));
        Save(window, "Files-Trash");
        Click(page.RestoreButton);
        WaitFor(page.LastAction);
        Assert.True(server.Exists("Projekte/Angebot 2026.pdf"));
        Assert.Empty(page.Rows);

        // Strg+C copies the link (a plain one is made once)
        WaitFor(page.Navigate(server.IdOf("Projekte")));
        page.SelectByName("Plan.txt");
        Settle(window);
        page.FocusList();
        Settle(window);
        window.KeyPressQwerty(PhysicalKey.C, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        WaitFor(page.LastAction);
        var link = Assert.Single(server.LinksOf(server.IdOf("Projekte/Plan.txt")));
        Assert.Equal(link.Url, Ui.CopiedForTests);

        // the search of the whole drive, the right-click menu has every action
        page.Toolbar.Search.Text = "notiz";
        page.Toolbar.Search.Focus();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        WaitFor(page.Loading);
        Assert.Equal(["Notizen.txt"], page.Rows.Select(r => r.Item.Name));
        Assert.Contains("Suche nach „notiz“ im ganzen Drive", TextsOf(page));
        page.SelectByName("Notizen.txt");
        var entries = page.MenuEntries(all: true).Select(e => e.Text).ToList();
        Assert.Equal(["Öffnen", "Freigeben …", "Link kopieren", "Versionen …", "Herunterladen …", "Umbenennen", "Verschieben …", "Stern", "Im Browser öffnen", "In den Papierkorb …"], entries);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public async Task Freigeben_makes_copies_changes_and_deletes_a_link_and_shares_with_people_with_errors_at_their_field()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var id = server.AddFolder("Umbau");
        var item = await FilesService.GetItemAsync(id);
        var dialog = new ShareDialog(item);
        dialog.Show();
        WaitFor(dialog.Loading);
        Settle(dialog);
        Assert.Empty(dialog.LinkRows);
        Assert.Equal("E-Mail-Adresse", dialog.AddressField.Label); // a standalone MatDrive finds people by their address

        // a password too short stands at its field
        dialog.PasswordBox.Text = "kurz";
        WaitFor(dialog.SaveLinkAsync());
        Settle(dialog);
        Assert.Contains("mindestens 6", dialog.PasswordField.Error);
        Assert.Empty(server.LinksOf(id));

        // password, until a day, upload, a note: made and copied
        var day = DateTime.Today.AddDays(10);
        dialog.PasswordBox.Text = "geheim12";
        dialog.ExpiryCheck.IsChecked = true;
        dialog.ExpiryPicker.SelectedDate = day;
        dialog.UploadCheck.IsChecked = true;
        dialog.NoteBox.Text = "Für die Handwerker";
        WaitFor(dialog.SaveLinkAsync());
        WaitFor(dialog.Loading);
        Settle(dialog);
        var link = Assert.Single(server.LinksOf(id));
        Assert.True(link.HasPassword);
        Assert.Equal("geheim12", server.LinkPasswords[link.Id]);
        Assert.Equal(day.AddDays(1).AddSeconds(-1), link.ExpiresAt!.Value.ToLocalTime().DateTime);
        Assert.True(link.AllowUpload);
        Assert.Equal("Für die Handwerker", link.Note);
        Assert.Equal(link.Url, Ui.CopiedForTests);
        var row = Assert.Single(dialog.LinkRows);
        Assert.Contains("Mit Passwort", row.FactsText);
        Assert.Contains($"gültig bis {day:dd.MM.yyyy}", row.FactsText);
        Assert.Contains("Hochladen erlaubt", row.FactsText);
        Save(dialog, "Share-Link");

        Ui.CopiedForTests = null;
        Click(row.CopyButton);
        Pump(() => Ui.CopiedForTests == link.Url);
        Assert.Equal("Link kopiert.", dialog.Message.Text);

        // changed: the password goes, no expiry
        Click(row.EditButton);
        Settle(dialog);
        Assert.True(dialog.RemovePasswordCheck.IsVisible);
        Assert.True(dialog.ExpiryCheck.IsChecked);
        dialog.RemovePasswordCheck.IsChecked = true;
        dialog.ExpiryCheck.IsChecked = false;
        WaitFor(dialog.SaveLinkAsync());
        WaitFor(dialog.Loading);
        var changed = Assert.Single(server.LinksOf(id));
        Assert.False(changed.HasPassword);
        Assert.Null(changed.ExpiresAt);
        Assert.Equal(link.Url, changed.Url);

        // deleted (asked first)
        Click(dialog.LinkRows[0].DeleteButton);
        var ask = WaitForDialog<ConfirmDialog>(dialog);
        ClickButton(ask, "Link löschen");
        WaitFor(dialog.LastAction);
        WaitFor(dialog.Loading);
        Assert.Empty(server.LinksOf(id));
        Assert.Empty(dialog.LinkRows);

        // people: nobody with that address → at the field; Bert as Bearbeiter, then Leser, then removed
        dialog.Tabs.SelectedItem = dialog.PeopleTab;
        Settle(dialog);
        dialog.AddressBox.Text = "niemand@example.com";
        WaitFor(dialog.AddPersonAsync());
        Settle(dialog);
        Assert.Contains("niemand@example.com", dialog.AddressField.Error);
        dialog.AddressBox.Text = "bert@example.com";
        dialog.RoleBox.SelectedIndex = 1;
        WaitFor(dialog.AddPersonAsync());
        WaitFor(dialog.Loading);
        Settle(dialog);
        Assert.Equal(DriveShareRole.Editor, Assert.Single(server.PeopleOf(id)).Role);
        var person = Assert.Single(dialog.PersonRows);
        Assert.Equal(DriveShareRole.Editor, person.Role);
        Save(dialog, "Share-People");
        person.RoleBox.SelectedIndex = 0;
        WaitFor(dialog.LastAction);
        WaitFor(dialog.Loading);
        Assert.Equal(DriveShareRole.Viewer, Assert.Single(server.PeopleOf(id)).Role);
        Click(dialog.PersonRows[0].RemoveButton);
        WaitFor(dialog.LastAction);
        WaitFor(dialog.Loading);
        Assert.Empty(server.PeopleOf(id));
        Assert.Empty(dialog.PersonRows);
        dialog.Close();
    }

    [AvaloniaFact]
    public async Task Versionen_lists_opens_a_read_only_copy_and_restores_a_version()
    {
        using var data = new TestData();
        var server = await SignInAsync(data);
        var id = server.AddFile("Notizen.txt", "Fassung 1");
        server.Update("Notizen.txt", "Fassung 2");
        server.Update("Notizen.txt", "Fassung 3");
        string? opened = null;
        Ui.OpenExternalForTests = path => opened = path;
        var dialog = new VersionsDialog(await FilesService.GetItemAsync(id));
        dialog.Show();
        WaitFor(dialog.Loading);
        Settle(dialog);
        Assert.Equal([3, 2, 1], dialog.Versions.Select(v => v.Number));
        Assert.True(dialog.OpenButton.IsEnabled);
        Assert.False(dialog.RestoreButton.IsEnabled); // the current one is selected
        Assert.Contains("Aktuell", TextsOf(dialog.Table));
        Assert.Contains("Im Browser hochgeladen", TextsOf(dialog.Table));

        dialog.Table.SelectedItem = dialog.Versions[2];
        Click(dialog.OpenButton);
        WaitFor(dialog.LastAction);
        Assert.Equal("Notizen (Version 1).txt", Path.GetFileName(opened));
        Assert.Equal("Fassung 1", File.ReadAllText(opened!));

        Assert.True(dialog.RestoreButton.IsEnabled);
        Click(dialog.RestoreButton);
        var ask = WaitForDialog<ConfirmDialog>(dialog);
        ClickButton(ask, "Wiederherstellen");
        WaitFor(dialog.LastAction);
        WaitFor(dialog.Loading);
        Settle(dialog);
        Assert.Equal("Fassung 1", server.Read("Notizen.txt"));
        Assert.Equal([4, 3, 2, 1], dialog.Versions.Select(v => v.Number));
        Assert.Equal("restore", dialog.Versions[0].Origin);
        Assert.Contains("Wiederhergestellt", TextsOf(dialog.Table));
        Assert.Contains("neue Version 4", dialog.Message.Text);
        Save(dialog, "Versions");
        dialog.Close();
    }

    [AvaloniaFact]
    public async Task In_a_folder_mode_the_page_shows_where_each_item_is_and_the_Explorer_command_copies_the_link()
    {
        using var data = new TestData();
        var server = await SignInAsync(data, IntegrationMode.PlainFolder);
        var archive = server.AddFolder("Archiv");
        server.AddFile("Archiv/alt.txt", "alt");
        server.AddFile("Plan.txt", "plan");
        SettingsService.SetSelection(SyncSelection.Excluding([archive]));
        SyncService.Start();
        var folder = SyncService.Engine!.Root;
        Pump(() => SyncService.Status.State == SyncState.UpToDate && File.Exists(Path.Combine(folder, "Plan.txt")));
        var window = Open();
        window.ShowFiles();
        var page = window.FilesPage;
        WaitFor(page.Loading);
        Settle(window);
        Assert.True(page.ShowsPresence);
        Assert.Equal(LocalPresence.NotSelected, page.Rows.Single(r => r.Item.Name == "Archiv").Local.Presence);
        Assert.Equal(LocalPresence.Here, page.Rows.Single(r => r.Item.Name == "Plan.txt").Local.Presence);
        Assert.Contains("Nicht ausgewählt", TextsOf(page.Table));
        Assert.Contains("Auf diesem Computer", TextsOf(page.Table));
        page.SelectByName("Plan.txt");
        Assert.Contains(page.MenuEntries(all: true), e => e is { Text: "Im Ordner zeigen", Enabled: true });
        Save(window, "Files-PlainFolder");

        // the Explorer's "Link kopieren" of a file in the folder: its item from the state database, a plain link, the clipboard
        await App.Instance.HandleCommandAsync(new AppCommand(AppCommandKind.CopyLink, Path: Path.Combine(folder, "Plan.txt")));
        var link = Assert.Single(server.LinksOf(server.IdOf("Plan.txt")));
        Assert.Equal(link.Url, Ui.CopiedForTests);
        string? opened = null;
        Ui.OpenExternalForTests = url => opened = url;
        await App.Instance.HandleCommandAsync(new AppCommand(AppCommandKind.OpenWeb, Path: Path.Combine(folder, "Plan.txt")));
        Assert.Equal(FakeDriveServer.WebUrlOf(server.IdOf("Plan.txt"), folder: false), opened);
        opened = null;
        await App.Instance.HandleCommandAsync(new AppCommand(AppCommandKind.OpenWeb, Path: Path.Combine(data.Folder, "anderswo.txt"))); // not in the folder: a notification, nothing opened
        Assert.Null(opened);
        window.IsExiting = true;
        window.Close();
    }

    [AvaloniaFact]
    public void The_page_and_the_dialogs_render_the_sample_in_light_and_dark()
    {
        using var data = new TestData();
        Sample(data);
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            var window = Open();
            window.ShowFiles();
            WaitFor(window.FilesPage.Loading);
            Settle(window, waitLonger: true);
            Assert.True(window.FilesPage.ShowsPresence);
            Assert.Contains("Nur online", TextsOf(window.FilesPage.Table));
            Save(window, $"Files-{theme}");

            var items = SampleDrive.Items();
            var share = new ShareDialog(items.First(i => i.Id == SampleDrive.SharedFolderId));
            share.Show();
            WaitFor(share.Loading);
            Settle(share);
            Assert.Equal("E-Mail-Adresse oder Benutzername", share.AddressField.Label); // MatCloud: the sign-in name
            Assert.Single(share.LinkRows);
            Assert.Equal(2, share.PersonRows.Count);
            Save(share, $"Share-{theme}");
            share.Close();
            var versions = new VersionsDialog(items.First(i => i.Id == SampleDrive.OfferId));
            versions.Show();
            WaitFor(versions.Loading);
            Settle(versions);
            Assert.Equal(4, versions.Versions.Count);
            Save(versions, $"Versions-{theme}");
            versions.Close();
            window.IsExiting = true;
            window.Close();
        }

        Application.Current!.RequestedThemeVariant = null;
    }
}
