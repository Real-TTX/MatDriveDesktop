using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatCloud.Contract.Drive;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Dialogs;

/// <summary>
/// "Freigeben …" of a file or folder (docs/DESIGN.md "Sharing and versions"): two tabs. <b>Link</b>: the links of the item (the address with a copy button, password
/// yes/no, until when, upload (folders), download, visits and downloads, the note) – change, delete (asked first) – and a new one with a password (at least 6
/// characters), a last day, "Hochladen erlauben" (folders), "Herunterladen erlauben" and a note. <b>Personen</b>: add somebody by the address the server expects
/// (MatCloud: the sign-in name, a standalone MatDrive: the e-mail address – <see cref="FilesService.AddressLabel"/>) as Leser or Bearbeiter, change the role,
/// remove. Errors of the server stand at their field. Every check is <see cref="FilesService"/>'s.
/// </summary>
public sealed class ShareDialog : MatWindow
{
    private readonly DriveItem _item;
    private readonly InfoBar _message = new();
    private readonly StackPanel _links = new() { Spacing = 10 };
    private readonly StackPanel _people = new() { Spacing = 6 };
    private readonly TextBlock _linksEmpty = new TextBlock { Text = "Noch kein Link. Mit einem Link kann jeder, der ihn hat, das Element öffnen – auch ohne Konto.", TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted");
    private readonly TextBlock _peopleEmpty = new TextBlock { Text = "Mit niemandem geteilt.", TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted");
    private readonly TextBlock _formTitle = new TextBlock { Text = "Neuer Link", Margin = new Thickness(0, 6, 0, 2) }.Themed("MatText.SectionTitle");
    private readonly Button _cancelEdit = new() { Content = new IconLabel { Icon = "x", Text = "Abbrechen" } };
    private DriveLink? _editing;
    private DriveShares? _shares;

    public ShareDialog(DriveItem item)
    {
        _item = item;
        var isFolder = item.Kind == DriveItemKind.Folder;
        Title = $"Freigeben – {item.Name}";
        Width = 680;
        Height = 720;
        MinWidth = 560;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        // ---- Link ----
        PasswordBox = new TextBox { PasswordChar = '•', Watermark = "Ohne Passwort" };
        PasswordField = FormFields.Field("Passwort", PasswordBox, "password", $"Mindestens {FilesService.MinPasswordLength} Zeichen; leer = ohne Passwort.");
        RemovePasswordCheck = FormFields.Check("Passwort entfernen");
        RemovePasswordCheck.IsVisible = false;
        RemovePasswordCheck.IsCheckedChanged += (_, _) => PasswordBox.IsEnabled = RemovePasswordCheck.IsChecked != true;
        ExpiryCheck = FormFields.Check("Läuft ab");
        ExpiryPicker = new CalendarDatePicker { IsEnabled = false, Width = 200, HorizontalAlignment = HorizontalAlignment.Left, SelectedDateFormat = CalendarDatePickerFormat.Short };
        ExpiryPicker.DisplayDateStart = AppClock.Today;
        ExpiryCheck.IsCheckedChanged += (_, _) =>
        {
            ExpiryPicker.IsEnabled = ExpiryCheck.IsChecked == true;
            if (ExpiryCheck.IsChecked == true && ExpiryPicker.SelectedDate is null)
            {
                ExpiryPicker.SelectedDate = AppClock.Today.AddDays(7);
            }
        };
        ExpiryField = FormFields.Field("Gültig bis", new StackPanel { Children = { ExpiryCheck, ExpiryPicker } }, "expiresAt", "Der Link funktioniert bis zum Ende dieses Tages.");
        UploadCheck = FormFields.Check("Hochladen erlauben – wer den Link hat, kann Dateien in den Ordner legen");
        var uploadField = FormFields.Field("Hochladen", UploadCheck, "allowUpload");
        uploadField.IsVisible = isFolder;
        DownloadCheck = FormFields.Check("Herunterladen erlauben");
        DownloadCheck.IsChecked = true;
        var downloadField = FormFields.Field("Herunterladen", DownloadCheck, "allowDownload", "Aus: der Link zeigt das Element und seine Vorschau, bietet aber keinen Download.");
        NoteBox = new TextBox { Watermark = "Nur für dich, z. B. für wen der Link ist", MaxLength = FilesService.MaxNoteLength };
        var noteField = FormFields.Field("Notiz", NoteBox, "note");
        CreateButton = PageLayout.Primary("link", "Link erstellen");
        CreateButton.Click += async (_, _) => await SaveLinkAsync();
        _cancelEdit.IsVisible = false;
        _cancelEdit.Click += (_, _) => ResetLinkForm();
        LinkForm = new StackPanel
        {
            Children = { _formTitle, PasswordField, RemovePasswordCheck, ExpiryField, uploadField, downloadField, noteField, new ActionBar { Margin = new Thickness(0, 6, 0, 0), Children = { CreateButton, _cancelEdit } } },
        };
        var linkTab = new StackPanel
        {
            Margin = new Thickness(0, 14, 0, 0),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = isFolder ? "Wer einen Link hat, sieht den Ordner und alles darin." : "Wer einen Link hat, kann die Datei öffnen.", TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted"),
                _linksEmpty,
                _links,
                new Border { Height = 1, Margin = new Thickness(0, 8) }.Use(Border.BackgroundProperty, "Mat.Border"),
                LinkForm,
            },
        };

        // ---- Personen ----
        var kind = FilesService.ServerKind;
        AddressBox = new TextBox { Watermark = kind == ServerKind.MatCloud ? "name@example.com oder benutzername" : "name@example.com" };
        AddressField = FormFields.Field(FilesService.AddressLabel(kind), AddressBox, "email", FilesService.AddressHint(kind));
        RoleBox = RoleChoice(DriveShareRole.Viewer);
        AddButton = PageLayout.Primary("plus", "Hinzufügen");
        AddButton.Click += async (_, _) => await AddPersonAsync();
        AddressBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                e.Handled = true;
                await AddPersonAsync();
            }
        };
        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
        addRow.Children.Add(AddressField);
        var roleField = FormFields.Field("Rolle", RoleBox, "role");
        Grid.SetColumn(roleField, 1);
        addRow.Children.Add(roleField);
        AddButton.VerticalAlignment = VerticalAlignment.Top;
        AddButton.Margin = new Thickness(0, 26, 0, 0);
        Grid.SetColumn(AddButton, 2);
        addRow.Children.Add(AddButton);
        var peopleTab = new StackPanel
        {
            Margin = new Thickness(0, 14, 0, 0),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Leser dürfen ansehen und herunterladen, Bearbeiter auch ändern. Die Freigabe gilt für alles in einem Ordner.", TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted"),
                addRow,
                new TextBlock { Text = "Geteilt mit", Margin = new Thickness(0, 8, 0, 0) }.Themed("MatText.SectionTitle"),
                _peopleEmpty,
                _people,
            },
        };

        LinkTab = PageLayout.Tab("Link", linkTab);
        PeopleTab = PageLayout.Tab("Personen", peopleTab);
        Tabs = new TabControl { Items = { LinkTab, PeopleTab } };
        var close = new Button { Content = new IconLabel { Icon = "x", Text = "Schließen" }, IsCancel = true };
        close.Click += (_, _) => Close();
        var header = MatDialogChrome.Header(Ui.Logo, "Freigeben", item.Name);
        var body = new DockPanel { Margin = new Thickness(28, 16, 28, 12) };
        DockPanel.SetDock(_message, Dock.Top);
        body.Children.Add(_message);
        body.Children.Add(Tabs);
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        var footer = MatDialogChrome.Footer(null, close);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(body);
        Content = dock;
        Loading = LoadAsync();
    }

    public TabControl Tabs { get; }

    public TabItem LinkTab { get; }

    public TabItem PeopleTab { get; }

    public StackPanel LinkForm { get; }

    public TextBox PasswordBox { get; }

    public MatFormField PasswordField { get; }

    public CheckBox RemovePasswordCheck { get; }

    public CheckBox ExpiryCheck { get; }

    public CalendarDatePicker ExpiryPicker { get; }

    public MatFormField ExpiryField { get; }

    public CheckBox UploadCheck { get; }

    public CheckBox DownloadCheck { get; }

    public TextBox NoteBox { get; }

    public Button CreateButton { get; }

    public TextBox AddressBox { get; }

    public MatFormField AddressField { get; }

    public ComboBox RoleBox { get; }

    public Button AddButton { get; }

    public InfoBar Message => _message;

    /// <summary>The rows of the links shown (tests).</summary>
    public IReadOnlyList<LinkRow> LinkRows => _links.Children.OfType<LinkRow>().ToList();

    /// <summary>The rows of the people shown (tests).</summary>
    public IReadOnlyList<PersonRow> PersonRows => _people.Children.OfType<PersonRow>().ToList();

    /// <summary>The loading of the sharing (tests wait for it; again after every change).</summary>
    public Task Loading { get; private set; }

    /// <summary>The last action of a button (tests wait for it).</summary>
    public Task LastAction { get; private set; } = Task.CompletedTask;

    /// <summary>Shows the dialog in front of <paramref name="owner"/> (or alone, in front, when the window is in the tray).</summary>
    public static async Task ShowAsync(Window? owner, DriveItem item)
    {
        var dialog = new ShareDialog(item);
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
            return;
        }

        var closed = new TaskCompletionSource();
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        dialog.ShowInTaskbar = true;
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        dialog.Activate();
        await closed.Task;
    }

    /// <summary>Reads the sharing again.</summary>
    public Task Reload() => Loading = LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            _shares = await FilesService.GetSharesAsync(_item.Id);
            Show(_shares);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
            LinkForm.IsEnabled = AddButton.IsEnabled = false;
        }
    }

    private void Show(DriveShares shares)
    {
        _links.Children.Clear();
        foreach (var link in shares.Links)
        {
            var row = new LinkRow(link, _item.Kind == DriveItemKind.Folder);
            row.CopyButton.Click += async (_, _) =>
            {
                await Ui.CopyTextAsync(this, link.Url);
                _message.Show("Link kopiert.", InfoSeverity.Success);
            };
            row.EditButton.Click += (_, _) => Edit(link);
            row.DeleteButton.Click += (_, _) => LastAction = DeleteLinkAsync(link);
            _links.Children.Add(row);
        }

        _linksEmpty.IsVisible = shares.Links.Count == 0;
        _people.Children.Clear();
        foreach (var person in shares.People)
        {
            var row = new PersonRow(person);
            row.RoleBox.SelectionChanged += (_, _) =>
            {
                if (row.Role != person.Role)
                {
                    LastAction = ChangeRoleAsync(person, row.Role);
                }
            };
            row.RemoveButton.Click += (_, _) => LastAction = RemovePersonAsync(person);
            _people.Children.Add(row);
        }

        _peopleEmpty.IsVisible = shares.People.Count == 0;
        if (!shares.CanShare)
        {
            _message.Show("Dieses Element kannst du nicht freigeben – das geht nur mit eigenen Dateien und Ordnern.", InfoSeverity.Warning);
        }

        LinkForm.IsEnabled = AddButton.IsEnabled = AddressBox.IsEnabled = shares.CanShare;
        foreach (var row in LinkRows)
        {
            row.EditButton.IsEnabled = row.DeleteButton.IsEnabled = shares.CanShare;
        }

        foreach (var row in PersonRows)
        {
            row.RoleBox.IsEnabled = row.RemoveButton.IsEnabled = shares.CanShare;
        }
    }

    /// <summary>The form takes the state of a link ("Ändern").</summary>
    public void Edit(DriveLink link)
    {
        _editing = link;
        Tabs.SelectedItem = LinkTab;
        _formTitle.Text = "Link ändern";
        PasswordBox.Text = "";
        PasswordBox.Watermark = link.HasPassword ? "Bleibt, wie es ist" : "Ohne Passwort";
        PasswordField.Hint = link.HasPassword ? $"Ein neues Passwort (mindestens {FilesService.MinPasswordLength} Zeichen) ersetzt das bisherige; leer = es bleibt." : $"Mindestens {FilesService.MinPasswordLength} Zeichen; leer = ohne Passwort.";
        RemovePasswordCheck.IsVisible = link.HasPassword;
        RemovePasswordCheck.IsChecked = false;
        ExpiryCheck.IsChecked = link.ExpiresAt is not null;
        ExpiryPicker.SelectedDate = link.ExpiresAt?.ToLocalTime().Date;
        UploadCheck.IsChecked = link.AllowUpload;
        DownloadCheck.IsChecked = link.AllowDownload;
        NoteBox.Text = link.Note ?? "";
        ((IconLabel)CreateButton.Content!).Text = "Speichern";
        _cancelEdit.IsVisible = true;
        FormErrors.ShowError(this, null, "");
    }

    private void ResetLinkForm()
    {
        _editing = null;
        _formTitle.Text = "Neuer Link";
        PasswordBox.Text = "";
        PasswordBox.Watermark = "Ohne Passwort";
        PasswordField.Hint = $"Mindestens {FilesService.MinPasswordLength} Zeichen; leer = ohne Passwort.";
        RemovePasswordCheck.IsVisible = false;
        RemovePasswordCheck.IsChecked = false;
        ExpiryCheck.IsChecked = false;
        ExpiryPicker.SelectedDate = null;
        UploadCheck.IsChecked = false;
        DownloadCheck.IsChecked = true;
        NoteBox.Text = "";
        ((IconLabel)CreateButton.Content!).Text = "Link erstellen";
        _cancelEdit.IsVisible = false;
    }

    /// <summary>"Link erstellen" / "Speichern" (the button).</summary>
    public Task SaveLinkAsync() => LastAction = SaveLinkCoreAsync();

    private async Task SaveLinkCoreAsync()
    {
        var options = new LinkOptions(PasswordBox.Text, RemovePasswordCheck.IsChecked == true, ExpiryCheck.IsChecked == true ? ExpiryPicker.SelectedDate : null,
            UploadCheck.IsChecked == true, DownloadCheck.IsChecked == true, NoteBox.Text);
        if (ExpiryCheck.IsChecked == true && ExpiryPicker.SelectedDate is null)
        {
            ShowError(new BusinessException("Bitte einen Tag wählen – oder „Läuft ab“ ausschalten.", "expiresAt"));
            return;
        }

        await RunAsync(async () =>
        {
            DriveLink link;
            if (_editing is { } editing)
            {
                link = await FilesService.ChangeLinkAsync(_item, editing, options);
                _message.Show("Link gespeichert.", InfoSeverity.Success);
            }
            else
            {
                link = await FilesService.CreateLinkAsync(_item, options);
                await Ui.CopyTextAsync(this, link.Url);
                _message.Show("Link erstellt und kopiert.", InfoSeverity.Success);
            }

            ResetLinkForm();
            await Reload();
        }, CreateButton);
    }

    private async Task DeleteLinkAsync(DriveLink link)
    {
        if (!await ConfirmDialog.AskAsync(this, "Link löschen?", $"Die Adresse {link.Url} funktioniert danach sofort nicht mehr – wer sie hat, kommt nicht mehr an „{_item.Name}“.", "Link löschen", isDestructive: true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            await FilesService.DeleteLinkAsync(_item, link);
            if (_editing?.Id == link.Id)
            {
                ResetLinkForm();
            }

            _message.Show("Link gelöscht.", InfoSeverity.Success);
            await Reload();
        }, null);
    }

    /// <summary>"Hinzufügen" (the button, Enter in the field).</summary>
    public Task AddPersonAsync() => LastAction = AddPersonCoreAsync();

    private async Task AddPersonCoreAsync()
    {
        var role = (DriveShareRole)(RoleBox.SelectedIndex + 1);
        await RunAsync(async () =>
        {
            var person = await FilesService.AddPersonAsync(_item, AddressBox.Text ?? "", role);
            AddressBox.Text = "";
            _message.Show($"Mit {(person.Name.Length > 0 ? person.Name : person.Email)} geteilt ({Texts.RoleWord(person.Role)}).", InfoSeverity.Success);
            await Reload();
        }, AddButton);
    }

    private Task ChangeRoleAsync(DriveSharePerson person, DriveShareRole role) => RunAsync(async () =>
    {
        var changed = await FilesService.ChangeRoleAsync(_item, person, role);
        _message.Show($"{(changed.Name.Length > 0 ? changed.Name : changed.Email)} ist jetzt {Texts.RoleWord(changed.Role)}.", InfoSeverity.Success);
        await Reload();
    }, null);

    private Task RemovePersonAsync(DriveSharePerson person) => RunAsync(async () =>
    {
        await FilesService.RemovePersonAsync(_item, person);
        _message.Show($"Nicht mehr mit {(person.Name.Length > 0 ? person.Name : person.Email)} geteilt.", InfoSeverity.Success);
        await Reload();
    }, null);

    private async Task RunAsync(Func<Task> action, Button? button)
    {
        if (button is not null)
        {
            button.IsEnabled = false;
        }

        try
        {
            FormErrors.ShowError(this, null, "");
            _message.Hide();
            await action();
        }
        catch (BusinessException exception)
        {
            ShowError(exception);
        }
        finally
        {
            if (button is not null)
            {
                button.IsEnabled = _shares?.CanShare != false;
            }
        }
    }

    private void ShowError(BusinessException exception)
    {
        if (exception.Field is { } field)
        {
            Tabs.SelectedItem = field is "email" or "role" ? PeopleTab : LinkTab;
        }

        // the tab's fields are in the visual tree only after the switch
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (exception.Field is null || !FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    internal static ComboBox RoleChoice(DriveShareRole role)
    {
        var box = new ComboBox { ItemsSource = new[] { Texts.RoleWord(DriveShareRole.Viewer), Texts.RoleWord(DriveShareRole.Editor) }, SelectedIndex = (int)role - 1, MinWidth = 140 };
        Avalonia.Automation.AutomationProperties.SetName(box, "Rolle");
        return box;
    }
}

/// <summary>A link of the item in "Freigeben": the address with a copy button, what it allows, how often it was used, its note; "Ändern" and "Löschen".</summary>
public sealed class LinkRow : Border
{
    public LinkRow(DriveLink link, bool isFolder)
    {
        Link = link;
        this.Themed("MatCard");
        Padding = new Thickness(14, 10);
        var url = new SelectableTextBlock { Text = link.Url, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = MatTokens.Type.FsSm };
        url.Use(TextBlock.FontFamilyProperty, "Mat.Mono");
        CopyButton = PageLayout.Named(new Button { Content = new MatIcon { Icon = "copy", Size = 16 } }.Themed("MatButton.Icon"), "Link kopieren");
        ToolTip.SetTip(CopyButton, "Link kopieren");
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        top.Children.Add(url);
        Grid.SetColumn(CopyButton, 1);
        top.Children.Add(CopyButton);

        var facts = new List<string>
        {
            link.HasPassword ? "Mit Passwort" : "Ohne Passwort",
            link.ExpiresAt is { } expires ? $"gültig bis {expires.ToLocalTime():dd.MM.yyyy}" : "unbegrenzt gültig",
        };
        if (isFolder)
        {
            facts.Add(link.AllowUpload ? "Hochladen erlaubt" : "kein Hochladen");
        }

        facts.Add(link.AllowDownload ? "Herunterladen erlaubt" : "nur ansehen");
        facts.Add($"{Texts.Count(link.Visits, "Aufruf", "Aufrufe")} · {Texts.Count(link.Downloads, "Download", "Downloads")}");
        FactsText = string.Join(" · ", facts);
        var detail = new TextBlock { Text = FactsText, TextWrapping = TextWrapping.Wrap, FontSize = MatTokens.Type.FsSm }.Themed("MatText.Muted");
        EditButton = PageLayout.Button("edit", "Ändern");
        DeleteButton = PageLayout.Button("trash", "Löschen");
        DeleteButton.Themed("MatButton.Danger");
        var panel = new StackPanel { Spacing = 6, Children = { top, detail } };
        if (link.Note is { Length: > 0 } note)
        {
            panel.Children.Add(new TextBlock { Text = $"„{note}“", TextWrapping = TextWrapping.Wrap, FontStyle = FontStyle.Italic });
        }

        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { EditButton, DeleteButton } });
        Child = panel;
    }

    public DriveLink Link { get; }

    public string FactsText { get; }

    public Button CopyButton { get; }

    public Button EditButton { get; }

    public Button DeleteButton { get; }
}

/// <summary>A person the item is shared with: name and address, the role to change, "Entfernen".</summary>
public sealed class PersonRow : Grid
{
    public PersonRow(DriveSharePerson person)
    {
        Person = person;
        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto");
        ColumnSpacing = 10;
        var icon = new MatIcon { Icon = "user-circle", Size = 22, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText");
        Children.Add(icon);
        var names = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = person.Name.Length > 0 ? person.Name : person.Email, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (person.Name.Length > 0)
        {
            names.Children.Add(new TextBlock { Text = person.Email, FontSize = MatTokens.Type.FsXs, TextTrimming = TextTrimming.CharacterEllipsis }.Themed("MatText.Muted"));
        }
        SetColumn(names, 1);
        Children.Add(names);
        RoleBox = ShareDialog.RoleChoice(person.Role);
        SetColumn(RoleBox, 2);
        Children.Add(RoleBox);
        RemoveButton = PageLayout.Named(new Button { Content = new MatIcon { Icon = "x", Size = 16 } }.Themed("MatButton.Icon"), $"{person.Email} entfernen");
        ToolTip.SetTip(RemoveButton, "Nicht mehr teilen");
        RemoveButton.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(RemoveButton, 3);
        Children.Add(RemoveButton);
    }

    public DriveSharePerson Person { get; }

    public ComboBox RoleBox { get; }

    public Button RemoveButton { get; }

    /// <summary>The role chosen in the row.</summary>
    public DriveShareRole Role => (DriveShareRole)(RoleBox.SelectedIndex + 1);
}
