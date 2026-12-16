using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatCloud.Contract.Drive;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Dialogs;

/// <summary>
/// "Versionen …" of a file (docs/DESIGN.md "Versions"): the table of its versions, newest first (Nr., when it was written, size, the device and person, how it came;
/// the current one marked), and below: Öffnen (a read-only copy "Name (Version 3).ext" in the cache, opened with its program), Speichern unter …, Wiederherstellen
/// (asked first: the version becomes a new one, nothing is lost) and Aktualisieren. The list is never cached: the server thins old versions out.
/// </summary>
public sealed class VersionsDialog : MatWindow
{
    private readonly DriveItem _item;
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();

    public VersionsDialog(DriveItem item)
    {
        _item = item;
        Title = F("Versionen – {0}", "Versions – {0}", item.Name);
        Width = 860;
        Height = 560;
        MinWidth = 640;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Nr.", "No."), new GridLength(110), row => NumberCell((DriveVersion)row)),
            new TableColumn(T("Gespeichert", "Saved"), new GridLength(150), row => DataTable.Text(Ui.FormatDateTime(((DriveVersion)row).ModifiedAt ?? ((DriveVersion)row).CreatedAt))),
            new TableColumn(T("Größe", "Size"), new GridLength(90), row => DataTable.Text(Ui.FormatSize(((DriveVersion)row).Size), muted: true), HorizontalAlignment.Right),
            new TableColumn(T("Gerät / Person", "Device / person"), new GridLength(2, GridUnitType.Star), row => DataTable.Text(Who((DriveVersion)row))),
            new TableColumn(T("Herkunft", "Origin"), new GridLength(1.5, GridUnitType.Star), row => DataTable.Text(Origin((DriveVersion)row), muted: true)),
        ], T("Versionen", "Versions"))
        {
            KeyOf = row => ((DriveVersion)row).Id,
            EmptyText = T("Lädt …", "Loading …"),
        };
        _table.List.SelectionMode = SelectionMode.Single;
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, _) => LastAction = OpenAsync();
        OpenButton = PageLayout.Primary("external", T("Öffnen", "Open"));
        OpenButton.Click += (_, _) => LastAction = OpenAsync();
        SaveButton = PageLayout.Button("save-as", T("Speichern unter …", "Save as …"));
        SaveButton.Click += (_, _) => LastAction = SaveAsAsync();
        RestoreButton = PageLayout.Button("restore", T("Wiederherstellen", "Restore"));
        RestoreButton.Click += (_, _) => LastAction = RestoreAsync();
        RefreshButton = PageLayout.Button("refresh", T("Aktualisieren", "Refresh"));
        RefreshButton.Click += (_, _) => Reload();
        var close = new Button { Content = new IconLabel { Icon = "x", Text = T("Schließen", "Close") }, IsCancel = true };
        close.Click += (_, _) => Close();

        var header = MatDialogChrome.Header(Ui.Logo, T("Versionen", "Versions"), item.Name);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(28, 16, 28, 12) };
        var intro = new TextBlock
        {
            Text = T("Jede gespeicherte Fassung der Datei. Öffnen zeigt eine Fassung schreibgeschützt; Wiederherstellen macht sie zur neuesten – die anderen bleiben.", "Every saved version of the file. Open shows a version read-only; Restore makes it the newest – the others stay."),
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        }.Themed("MatText.Muted");
        body.Children.Add(intro);
        Grid.SetRow(_message, 1);
        body.Children.Add(_message);
        Grid.SetRow(_table, 2);
        body.Children.Add(_table);
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(new ActionBar { Children = { OpenButton, SaveButton, RestoreButton, RefreshButton } });
        _count.Themed("MatText.Muted");
        _count.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_count, 1);
        actions.Children.Add(_count);
        Grid.SetRow(actions, 3);
        body.Children.Add(actions);
        var footer = MatDialogChrome.Footer(null, close);
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(body);
        Content = dock;
        UpdateActions();
        Loading = LoadAsync();
    }

    public DataTable Table => _table;

    public Button OpenButton { get; }

    public Button SaveButton { get; }

    public Button RestoreButton { get; }

    public Button RefreshButton { get; }

    public InfoBar Message => _message;

    /// <summary>The loading of the list (tests wait for it).</summary>
    public Task Loading { get; private set; }

    /// <summary>The last action of a button (tests wait for it).</summary>
    public Task LastAction { get; private set; } = Task.CompletedTask;

    /// <summary>The versions shown.</summary>
    public IReadOnlyList<DriveVersion> Versions => _table.Items.Cast<DriveVersion>().ToList();

    /// <summary>Shows the dialog in front of <paramref name="owner"/> (or alone, in front, when the window is in the tray).</summary>
    public static async Task ShowAsync(Window? owner, DriveItem item)
    {
        var dialog = new VersionsDialog(item);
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

    public Task Reload() => Loading = LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            var versions = await FilesService.VersionsAsync(_item.Id);
            _table.EmptyText = T("Keine Versionen.", "No versions.");
            _table.Items = versions.Cast<object>().ToList();
            if (_table.SelectedItem is null && versions.Count > 0)
            {
                _table.SelectedItem = versions[0];
            }

            _count.Text = Texts.Count(versions.Count, "Version", "Versionen", "version", "versions");
        }
        catch (BusinessException exception)
        {
            _table.EmptyText = "";
            _table.Items = [];
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        UpdateActions();
    }

    private DriveVersion? Selected => _table.SelectedItem as DriveVersion;

    private void UpdateActions()
    {
        OpenButton.IsEnabled = SaveButton.IsEnabled = Selected is not null;
        RestoreButton.IsEnabled = Selected is { IsCurrent: false };
    }

    private async Task OpenAsync()
    {
        if (Selected is not { } version)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var path = await FilesService.OpenVersionAsync(_item, version);
            Ui.OpenExternal(path);
            _message.Show(F("Version {0} ist schreibgeschützt geöffnet ({1}). Was du darin änderst, bleibt auf diesem Computer.", "Version {0} is open read-only ({1}). What you change in it stays on this computer.", version.Number, Path.GetFileName(path)), InfoSeverity.Info);
        });
    }

    private async Task SaveAsAsync()
    {
        if (Selected is not { } version || await Ui.PickSaveFileAsync(this, T("Version speichern unter", "Save version as"), FilesService.VersionFileName(_item.Name, version.Number)) is not { } target)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await FilesService.SaveVersionAsAsync(_item, version, target);
            _message.Show(F("Version {0} gespeichert: {1}", "Version {0} saved: {1}", version.Number, target), InfoSeverity.Success);
        });
    }

    private async Task RestoreAsync()
    {
        if (Selected is not { IsCurrent: false } version)
        {
            return;
        }

        var question = F("Version {0} vom {1} wird zur neuesten Fassung von „{2}“. " +
                       "Die jetzige bleibt als ältere Version erhalten – nichts geht verloren.",
                       "Version {0} from {1} becomes the newest version of “{2}”. The current one is kept as an older version – nothing is lost.",
                       version.Number, Ui.FormatDateTime(version.ModifiedAt ?? version.CreatedAt), _item.Name);
        if (!await ConfirmDialog.AskAsync(this, T("Version wiederherstellen?", "Restore version?"), question, T("Wiederherstellen", "Restore")))
        {
            return;
        }

        await RunAsync(async () =>
        {
            var restored = await FilesService.RestoreVersionAsync(_item, version);
            _message.Show(F("Version {0} ist wiederhergestellt – als neue Version {1}.", "Version {0} is restored – as the new version {1}.", version.Number, restored.Version), InfoSeverity.Success);
            _table.SelectedItem = null;
            await Reload();
        });
    }

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            _message.Hide();
            await action();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private static Control NumberCell(DriveVersion version)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(DataTable.Text(version.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), strong: version.IsCurrent));
        if (version.IsCurrent)
        {
            panel.Children.Add(DataTable.Badge(T("Aktuell", "Current"), soft: false));
        }

        return panel;
    }

    private static string Who(DriveVersion version)
    {
        var device = version.Source is { Length: > 0 } source ? source == "Web" ? "Browser" : source : "–";
        return version.CreatedBy is { Length: > 0 } person ? $"{device} · {person}" : device;
    }

    private static string Origin(DriveVersion version) => Texts.OriginWord(version.Origin) + (version.KeepForever ? T(" · dauerhaft", " · kept forever") : "");
}
