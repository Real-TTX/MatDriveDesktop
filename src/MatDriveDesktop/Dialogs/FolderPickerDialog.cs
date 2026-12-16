using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatCloud.Contract.Drive;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Dialogs;

/// <summary>A folder of the server chosen as the target of "Verschieben …": its id (null: the top of My Drive) and the folders above it.</summary>
public sealed record FolderTarget(long? Id, IReadOnlyList<DriveCrumb> Path)
{
    public string Name => Path.Count > 0 ? Path[^1].Name : T("Meine Ablage", "My Drive");
}

/// <summary>
/// "Verschieben …": the folders of the server, folder by folder (the path above as links, a double click or Enter opens a folder), and "Hierher verschieben" into the
/// folder shown. The folders being moved are left out (a folder never goes into itself).
/// </summary>
public sealed class FolderPickerDialog : MatWindow
{
    private readonly HashSet<long> _moving;
    private readonly DataTable _table;
    private readonly StackPanel _crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly InfoBar _message = new();
    private FolderTarget _current = new(null, []);
    private FolderTarget? _chosen;
    private int _loads;

    public FolderPickerDialog(IReadOnlyCollection<long> moving, long? start)
    {
        _moving = [.. moving];
        Title = T("Verschieben nach", "Move to");
        Width = 560;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable([new TableColumn(T("Ordner", "Folder"), new GridLength(1, GridUnitType.Star), row => DataTable.TwoLines(((DriveItem)row).Name, "", "folder"))], T("Ordner", "Folders"))
        {
            KeyOf = row => ((DriveItem)row).Id,
            EmptyText = T("Hier liegen keine weiteren Ordner.", "There are no more folders here."),
        };
        _table.RowActivated += (_, row) => _ = Open(((DriveItem)row).Id);
        MoveButton = PageLayout.Primary("arrow-right", T("Hierher verschieben", "Move here"));
        MoveButton.Click += (_, _) =>
        {
            _chosen = _current;
            Close();
        };
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true };
        cancel.Click += (_, _) => Close();
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"), Margin = new Thickness(24, 22) };
        body.Children.Add(new TextBlock { Text = T("Verschieben nach", "Move to"), FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
        Grid.SetRow(_crumbs, 1);
        _crumbs.Margin = new Thickness(0, 0, 0, 10);
        body.Children.Add(_crumbs);
        Grid.SetRow(_message, 2);
        body.Children.Add(_message);
        Grid.SetRow(_table, 3);
        body.Children.Add(_table);
        var actions = new ActionBar { Margin = new Thickness(0, 14, 0, 0), Children = { MoveButton, cancel } };
        Grid.SetRow(actions, 4);
        body.Children.Add(actions);
        Content = body;
        Loading = LoadAsync(start);
    }

    public DataTable Table => _table;

    public Button MoveButton { get; }

    /// <summary>The folder shown (where "Hierher verschieben" moves to).</summary>
    public FolderTarget Current => _current;

    /// <summary>The loading of the folder shown (tests wait for it).</summary>
    public Task Loading { get; private set; }

    /// <summary>Shows the dialog; the folder chosen, or null when cancelled.</summary>
    public static async Task<FolderTarget?> PickAsync(Window? owner, IReadOnlyCollection<long> moving, long? start)
    {
        var dialog = new FolderPickerDialog(moving, start);
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
        }
        else
        {
            var closed = new TaskCompletionSource();
            dialog.Closed += (_, _) => closed.TrySetResult();
            dialog.Show();
            await closed.Task;
        }

        return dialog._chosen;
    }

    /// <summary>Opens a folder of the server in the dialog (null: the top).</summary>
    public Task Open(long? folderId) => Loading = LoadAsync(folderId);

    private async Task LoadAsync(long? folderId)
    {
        var load = ++_loads;
        _table.EmptyText = T("Lädt …", "Loading …");
        _table.Items = [];
        try
        {
            var listing = await FilesService.ListAsync(folderId);
            if (load != _loads)
            {
                return;
            }

            _current = new FolderTarget(folderId, listing.Path);
            _message.Hide();
            _table.EmptyText = T("Hier liegen keine weiteren Ordner.", "There are no more folders here.");
            _table.Items = listing.Items.Where(i => i.Kind == DriveItemKind.Folder && !_moving.Contains(i.Id)).Cast<object>().ToList();
            ShowCrumbs();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
            _table.EmptyText = "";
        }
    }

    private void ShowCrumbs()
    {
        _crumbs.Children.Clear();
        var crumbs = new List<(long? Id, string Name)> { (null, T("Meine Ablage", "My Drive")) };
        crumbs.AddRange(_current.Path.Select(c => ((long?)c.Id, c.Name)));
        for (var index = 0; index < crumbs.Count; index++)
        {
            if (index > 0)
            {
                _crumbs.Children.Add(new MatIcon { Icon = "chevron-right", Size = 14, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
            }

            var (id, name) = crumbs[index];
            var link = new Button { Content = name, IsEnabled = index < crumbs.Count - 1 }.Themed("MatButton.Link");
            link.Click += (_, _) => _ = Open(id);
            _crumbs.Children.Add(link);
        }
    }
}
