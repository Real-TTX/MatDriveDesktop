using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatCloud.Contract.Drive;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Core.Sync;
using MatDriveDesktop.Dialogs;

namespace MatDriveDesktop.Pages;

/// <summary>A row of "Dateien": the item of the server and where it is on this computer.</summary>
public sealed record FileRow(DriveItem Item, LocalState Local);

/// <summary>
/// "Dateien" (every mode; the page MatDrive opens with in "Nur in der App"): the server's My Drive folder by folder (the path above as links, folders first, name, where
/// it is on this computer in the folder modes, when and by whom it was changed, size, an icon by type), the search of the whole drive, and the views Zuletzt, Mit Stern
/// and Papierkorb (Wiederherstellen, Endgültig löschen). Below: Öffnen (the local file when it is here, else a copy in the cache that goes up again when saved),
/// Hochladen (also by dropping files or folders onto the page), Neuer Ordner, Freigeben …, Link kopieren, Versionen …, "Mehr" (Herunterladen …, Umbenennen,
/// Verschieben …, Stern, Im Ordner zeigen, Im Browser öffnen) and In den Papierkorb – the same in the right-click menu. Keys: Enter opens, F2 renames, Entf puts
/// into the trash, Strg/⌘+C copies the link, Rücktaste goes up. Every check and request is <see cref="FilesService"/>'s.
/// </summary>
public sealed class FilesPage : UserControl, IDrivePage
{
    public const int DriveView = 0;
    public const int RecentView = 1;
    public const int StarredView = 2;
    public const int TrashView = 3;

    private static readonly string[] Views = ["Meine Ablage", "Zuletzt", "Mit Stern", "Papierkorb"];
    private static readonly string[] Sorts = ["Nach Name", "Zuletzt geändert", "Nach Größe"];

    private readonly ListToolbar _toolbar = new("Ganzen Drive durchsuchen", Views, Sorts);
    private readonly StackPanel _crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 2, MinHeight = 30 };
    private readonly InfoBar _message = new();
    private readonly Border _tableHost = new();
    private readonly TextBlock _count = new();
    private readonly TextBlock _intro;
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _refreshDelay = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private DataTable _table = null!;
    private bool? _withPresence;
    private long? _folderId;
    private IReadOnlyList<DriveCrumb> _path = [];
    private IReadOnlyList<FileRow> _rows = [];
    private int _loads;
    private int _shownView = -1;

    public FilesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        Focusable = true;
        OpenButton = PageLayout.Primary("external", "Öffnen");
        UploadButton = PageLayout.Button("upload", "Hochladen");
        NewFolderButton = PageLayout.Button("plus", "Neuer Ordner");
        ShareButton = PageLayout.Button("share", "Freigeben …");
        CopyLinkButton = PageLayout.Button("link", "Link kopieren");
        VersionsButton = PageLayout.Button("clock", "Versionen …");
        MoreButton = PageLayout.Button("more-horizontal", "Mehr");
        TrashButton = PageLayout.Delete("In den Papierkorb");
        RestoreButton = PageLayout.Primary("restore", "Wiederherstellen");
        DeleteForeverButton = PageLayout.Delete("Endgültig löschen");
        RefreshButton = PageLayout.Named(new Button { Content = new MatIcon { Icon = "refresh", Size = 16 } }.Themed("MatButton.Icon"), "Aktualisieren");
        ToolTip.SetTip(RefreshButton, "Aktualisieren (F5)");
        if (_toolbar.Filter is { } view)
        {
            Avalonia.Automation.AutomationProperties.SetName(view, "Ansicht");
            ToolTip.SetTip(view, "Ansicht");
        }

        OpenButton.Click += (_, _) => Run(OpenSelectedAsync);
        UploadButton.Click += (_, _) => Run(UploadAsync);
        NewFolderButton.Click += (_, _) => Run(NewFolderAsync);
        ShareButton.Click += (_, _) => Run(ShareAsync);
        CopyLinkButton.Click += (_, _) => Run(CopyLinkAsync);
        VersionsButton.Click += (_, _) => Run(VersionsAsync);
        MoreButton.Click += (_, _) => OpenMoreMenu();
        TrashButton.Click += (_, _) => Run(TrashAsync);
        RestoreButton.Click += (_, _) => Run(RestoreAsync);
        DeleteForeverButton.Click += (_, _) => Run(DeleteForeverAsync);
        RefreshButton.Click += (_, _) => Refresh();
        _toolbar.Changed += (_, _) => OnToolbarChanged();
        _toolbar.Search.KeyDown += (_, e) =>
        {
            // Enter searches at once (typing waits a moment)
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _searchDelay.Stop();
                _lastSearch = _toolbar.SearchText;
                Load();
            }
        };
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            Load();
        };
        _refreshDelay.Tick += (_, _) =>
        {
            _refreshDelay.Stop();
            if (this.IsAttachedToVisualTree() && IsEffectivelyVisible && _toolbar.FilterIndex != TrashView)
            {
                Load();
            }
        };
        SyncService.ActivityAdded += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // the feed brought a change (folder modes), or the cache uploaded one: the list follows
            if (!_refreshDelay.IsEnabled)
            {
                _refreshDelay.Start();
            }
        });

        BuildTable(withPresence: false);
        var actions = new ActionBar { Children = { OpenButton, RestoreButton, UploadButton, NewFolderButton, ShareButton, CopyLinkButton, VersionsButton, MoreButton, TrashButton, DeleteForeverButton } };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(_crumbs);
        RefreshButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(RefreshButton, 1);
        top.Children.Add(RefreshButton);
        var layout = PageLayout.List("Dateien", IntroText(), _toolbar, _message, _tableHost, actions, _count, top);
        _intro = layout.Children.OfType<TextBlock>().ElementAt(1);
        Content = layout;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        Load();
    }

    public ListToolbar Toolbar => _toolbar;

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public Button OpenButton { get; }

    public Button UploadButton { get; }

    public Button NewFolderButton { get; }

    public Button ShareButton { get; }

    public Button CopyLinkButton { get; }

    public Button VersionsButton { get; }

    public Button MoreButton { get; }

    public Button TrashButton { get; }

    public Button RestoreButton { get; }

    public Button DeleteForeverButton { get; }

    public Button RefreshButton { get; }

    /// <summary>The folder shown (null: the top of My Drive).</summary>
    public long? FolderId => _folderId;

    /// <summary>The names of the path above the list ("Meine Ablage", "Projekte", …).</summary>
    public IReadOnlyList<string> PathNames => _crumbs.Children.OfType<Button>().Select(b => b.Content as string ?? "").ToList();

    /// <summary>The rows shown.</summary>
    public IReadOnlyList<FileRow> Rows => _table.Items.Cast<FileRow>().ToList();

    /// <summary>Whether the column "Auf diesem Computer" is shown (the folder modes).</summary>
    public bool ShowsPresence => _withPresence == true;

    /// <summary>The loading of the list (tests wait for it).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>The last action of a button, a key or the menu (tests wait for it).</summary>
    public Task LastAction { get; private set; } = Task.CompletedTask;

    public void Refresh() => Load();

    /// <summary>Opens a folder of the server (null: the top) in "Meine Ablage".</summary>
    public Task Navigate(long? folderId)
    {
        _folderId = folderId;
        _lastSearch = "";
        _toolbar.Search.Text = "";
        _searchDelay.Stop();
        _message.Hide();
        _table.SelectedItem = null;
        if (_toolbar.FilterIndex != DriveView)
        {
            _toolbar.FilterIndex = DriveView; // loads through Changed
            return Loading;
        }

        return Load();
    }

    /// <summary>Selects the row of an item (by id).</summary>
    public void Select(long itemId)
    {
        if (_rows.FirstOrDefault(r => r.Item.Id == itemId) is { } row)
        {
            _table.Select([row]);
        }
    }

    /// <summary>The keys go to the list: the selected row (or the list) gets the focus.</summary>
    public void FocusList()
    {
        if (_table.SelectedItem is { } row && _table.List.ContainerFromItem(row) is { } container)
        {
            container.Focus();
            return;
        }

        _table.List.Focus();
    }

    /// <summary>Selects rows by name (tests).</summary>
    public void SelectByName(params string[] names) => _table.Select(_rows.Where(r => names.Contains(r.Item.Name)).Cast<object>().ToList());

    private IReadOnlyList<FileRow> Selected => _table.SelectedItems.OfType<FileRow>().ToList();

    private FileRow? Single => Selected is [var only] ? only : null;

    // ---- loading ----

    private Task Load() => Loading = LoadAsync();

    private async Task LoadAsync()
    {
        var load = ++_loads;
        var view = _toolbar.FilterIndex;
        var search = _toolbar.SearchText;
        _intro.Text = IntroText();
        if (!FilesService.IsAvailable)
        {
            _rows = [];
            _table.EmptyText = AccountService.IsSignedIn
                ? "Erst die Einrichtung abschließen – dann stehen hier die Dateien deines Drives."
                : "Nach der Anmeldung stehen hier die Dateien deines Drives: öffnen, hochladen, teilen, alte Versionen.";
            _table.Items = [];
            _message.Hide();
            ShowCrumbs(view, search);
            UpdateActions();
            return;
        }

        if (_rows.Count == 0 || view != _shownView)
        {
            _table.EmptyText = "Lädt …";
            _table.Items = [];
        }

        try
        {
            IReadOnlyList<DriveItem> items;
            if (search.Length > 0)
            {
                items = await FilesService.SearchAsync(search);
            }
            else if (view == DriveView)
            {
                FolderListing listing;
                try
                {
                    listing = await FilesService.ListAsync(_folderId);
                }
                catch (BusinessException) when (_folderId is not null)
                {
                    // the folder went (moved, deleted elsewhere): back to the top
                    _folderId = null;
                    listing = await FilesService.ListAsync(null);
                }

                _path = listing.Path;
                items = listing.Items;
            }
            else
            {
                items = view switch
                {
                    RecentView => await FilesService.RecentAsync(),
                    StarredView => await FilesService.StarredAsync(),
                    _ => await FilesService.TrashAsync(),
                };
            }

            var states = view == TrashView && search.Length == 0
                ? items.ToDictionary(i => i.Id, _ => new LocalState(LocalPresence.NotHere))
                : await Task.Run(() => FilesService.LocalStates(items));
            if (load != _loads)
            {
                return;
            }

            _rows = items.Select(i => new FileRow(i, states.GetValueOrDefault(i.Id) ?? new LocalState(LocalPresence.NotHere))).ToList();
            var withPresence = _rows.Any(r => r.Local.Presence != LocalPresence.NotHere);
            if (withPresence != _withPresence)
            {
                BuildTable(withPresence);
            }

            _shownView = view;
            _table.EmptyText = EmptyText(view, search);
            ShowRows();
            ShowCrumbs(view, search);
        }
        catch (BusinessException exception)
        {
            if (load != _loads)
            {
                return;
            }

            _rows = [];
            _table.EmptyText = "";
            _table.Items = [];
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        UpdateActions();
    }

    private void OnToolbarChanged()
    {
        var view = _toolbar.FilterIndex;
        var search = _toolbar.SearchText;
        if (view != _lastView)
        {
            // another view: at once
            (_lastView, _lastSearch) = (view, search);
            _searchDelay.Stop();
            _message.Hide();
            Load();
            return;
        }

        if (!string.Equals(search, _lastSearch, StringComparison.Ordinal))
        {
            // typing waits a moment (the search asks the server)
            _lastSearch = search;
            _searchDelay.Stop();
            _searchDelay.Start();
            return;
        }

        ShowRows(); // the sort only orders what is there
    }

    private int _lastView;
    private string _lastSearch = "";

    private void ShowRows()
    {
        IEnumerable<FileRow> rows = _rows;
        rows = _toolbar.SortIndex switch
        {
            1 => rows.OrderBy(r => r.Item.Kind == DriveItemKind.Folder ? 0 : 1).ThenByDescending(r => r.Item.TrashedAt ?? r.Item.ModifiedAt),
            2 => rows.OrderBy(r => r.Item.Kind == DriveItemKind.Folder ? 0 : 1).ThenByDescending(r => r.Item.Size).ThenBy(r => r.Item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ when _toolbar.FilterIndex is RecentView or TrashView && _toolbar.SearchText.Length == 0 => rows, // the server's order: the latest first
            _ => rows.OrderBy(r => r.Item.Kind == DriveItemKind.Folder ? 0 : 1).ThenBy(r => r.Item.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        var list = rows.ToList();
        _table.Items = list.Cast<object>().ToList();
        var folders = list.Count(r => r.Item.Kind == DriveItemKind.Folder);
        _count.Text = list.Count == 0 ? "" : $"{Texts.Count(folders, "Ordner", "Ordner")}, {Texts.Count(list.Count - folders, "Datei", "Dateien")}";
        UpdateActions();
    }

    private string IntroText() => SyncService.IsAppOnly
        ? "Dein Drive auf dem Server – MatDrive ist nur in der App, also öffnest, lädst hoch und teilst du hier. Was du in einer geöffneten Datei speicherst, geht gleich hoch. Ziehe Dateien hierher, um sie hochzuladen."
        : "Dein Drive auf dem Server, auch was nicht auf diesem Computer liegt: öffnen, hochladen, teilen, alte Versionen. Ziehe Dateien hierher, um sie hochzuladen.";

    private static string EmptyText(int view, string search) => search.Length > 0
        ? $"Nichts gefunden für „{search}“."
        : view switch
        {
            RecentView => "Noch nichts geöffnet oder gespeichert.",
            StarredView => "Noch nichts mit Stern. „Stern“ (unter „Mehr“) markiert, was du oft brauchst.",
            TrashView => "Der Papierkorb ist leer. Gelöschtes bleibt hier 30 Tage, dann löscht der Server es endgültig.",
            _ => "Dieser Ordner ist leer. Ziehe Dateien hierher oder nutze „Hochladen“.",
        };

    private void ShowCrumbs(int view, string search)
    {
        _crumbs.Children.Clear();
        if (search.Length > 0 || view != DriveView)
        {
            var title = search.Length > 0 ? $"Suche nach „{search}“ im ganzen Drive" : Views[view];
            _crumbs.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) });
            return;
        }

        var crumbs = new List<(long? Id, string Name)> { (null, "Meine Ablage") };
        crumbs.AddRange(_path.Select(c => ((long?)c.Id, c.Name)));
        for (var index = 0; index < crumbs.Count; index++)
        {
            if (index > 0)
            {
                _crumbs.Children.Add(new MatIcon { Icon = "chevron-right", Size = 14, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
            }

            var (id, name) = crumbs[index];
            var last = index == crumbs.Count - 1;
            var link = new Button { Content = name, FontWeight = last ? FontWeight.SemiBold : FontWeight.Normal }.Themed(last ? "MatButton.Ghost" : "MatButton.Link");
            link.Click += (_, _) => _ = Navigate(id);
            _crumbs.Children.Add(link);
        }
    }

    private void BuildTable(bool withPresence)
    {
        var selected = _table?.SelectedItems.OfType<FileRow>().ToList() ?? [];
        var columns = new List<TableColumn>
        {
            new("Name", new GridLength(3, GridUnitType.Star), row => NameCell((FileRow)row)),
        };
        if (withPresence)
        {
            columns.Add(new TableColumn("Hier", new GridLength(160), row => PresenceCell(((FileRow)row).Local.Presence)));
        }

        columns.Add(new TableColumn("Geändert", new GridLength(110), row => DataTable.Text(Ui.FormatTime(((FileRow)row).Item.TrashedAt ?? ((FileRow)row).Item.ModifiedAt), muted: true), HorizontalAlignment.Right));
        columns.Add(new TableColumn("Von", new GridLength(110), row => DataTable.Text(ByWhom(((FileRow)row).Item), muted: true)));
        columns.Add(new TableColumn("Größe", new GridLength(80), row => DataTable.Text(((FileRow)row).Item.Kind == DriveItemKind.Folder ? "–" : Ui.FormatSize(((FileRow)row).Item.Size), muted: true), HorizontalAlignment.Right));
        _table = new DataTable(columns, "Dateien", pageSize: 200) { KeyOf = row => ((FileRow)row).Item.Id };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, _) => Run(OpenSelectedAsync);
        _table.List.ContextRequested += OnContextRequested;
        _tableHost.Child = _table;
        _withPresence = withPresence;
        if (selected.Count > 0)
        {
            _table.Items = _rows.Cast<object>().ToList();
            _table.Select(selected.Cast<object>().ToList());
        }
    }

    private Control NameCell(FileRow row)
    {
        var item = row.Item;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        top.Children.Add(new MatIcon { Icon = Texts.FileIcon(item.Name, item.Kind == DriveItemKind.Folder), Size = 16, VerticalAlignment = VerticalAlignment.Center }
            .Use(MatIcon.ForegroundProperty, item.Kind == DriveItemKind.Folder ? "Mat.AccentText" : "Mat.TextMuted"));
        var name = new TextBlock { Text = item.Name, FontWeight = item.Kind == DriveItemKind.Folder ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(name, item.Name.Length > 40 ? item.Name : null);
        Grid.SetColumn(name, 1);
        top.Children.Add(name);
        if (item.IsStarred)
        {
            var star = new MatIcon { Icon = "star", Size = 13, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.Warning");
            ToolTip.SetTip(star, "Mit Stern");
            Grid.SetColumn(star, 2);
            top.Children.Add(star);
        }

        var where = _toolbar.FilterIndex != DriveView || _toolbar.SearchText.Length > 0
            ? item.IsTrashed ? $"war in {Location(item)}" : $"in {Location(item)}"
            : "";
        if (where.Length == 0)
        {
            return top;
        }

        return new StackPanel
        {
            Spacing = 1,
            Children = { top, new TextBlock { Text = where, FontSize = MatTokens.Type.FsXs, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(24, 0, 0, 0) }.Themed("MatText.Muted") },
        };
    }

    private static string Location(DriveItem item) => item.Location is { Length: > 1 } location ? "Meine Ablage" + location : "Meine Ablage";

    private static Control PresenceCell(LocalPresence presence)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (presence == LocalPresence.NotHere)
        {
            return panel;
        }

        panel.Children.Add(new MatIcon { Icon = Texts.PresenceIcon(presence), Size = 14, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, Texts.PresenceToken(presence)));
        panel.Children.Add(new TextBlock { Text = Texts.PresenceWord(presence), FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return panel;
    }

    private static string ByWhom(DriveItem item) => item.ModifiedBy switch
    {
        null or "" => "–",
        "Web" => "Browser",
        var by => by,
    };

    // ---- the actions ----

    private void UpdateActions()
    {
        var available = FilesService.IsAvailable;
        var trash = _toolbar.FilterIndex == TrashView && _toolbar.SearchText.Length == 0;
        var inFolder = _toolbar.FilterIndex == DriveView && _toolbar.SearchText.Length == 0;
        var selected = Selected;
        var single = Single;
        OpenButton.IsVisible = ShareButton.IsVisible = CopyLinkButton.IsVisible = VersionsButton.IsVisible = MoreButton.IsVisible = TrashButton.IsVisible = !trash;
        RestoreButton.IsVisible = DeleteForeverButton.IsVisible = trash;
        UploadButton.IsVisible = NewFolderButton.IsVisible = !trash;
        UploadButton.IsEnabled = NewFolderButton.IsEnabled = available && inFolder;
        OpenButton.IsEnabled = available && single is not null;
        ShareButton.IsEnabled = CopyLinkButton.IsEnabled = available && single is not null;
        VersionsButton.IsEnabled = available && single is { Item.Kind: DriveItemKind.File };
        MoreButton.IsEnabled = available && selected.Count > 0;
        TrashButton.IsEnabled = available && selected.Count > 0;
        RestoreButton.IsEnabled = DeleteForeverButton.IsEnabled = available && selected.Count > 0;
    }

    /// <summary>The actions of the selection as menu entries: the right-click menu and "Mehr" (<paramref name="all"/>: every entry, else those not below).</summary>
    public IReadOnlyList<(string Text, string Icon, bool Enabled, Func<Task> Action)> MenuEntries(bool all)
    {
        var selected = Selected;
        var single = Single;
        var available = FilesService.IsAvailable && selected.Count > 0;
        if (_toolbar.FilterIndex == TrashView && _toolbar.SearchText.Length == 0)
        {
            return
            [
                ("Wiederherstellen", "restore", available, RestoreAsync),
                ("Endgültig löschen …", "trash", available, DeleteForeverAsync),
            ];
        }

        var allStarred = selected.Count > 0 && selected.All(r => r.Item.IsStarred);
        var entries = new List<(string, string, bool, Func<Task>)>();
        if (all)
        {
            entries.Add(("Öffnen", "external", available && single is not null, OpenSelectedAsync));
            entries.Add(("Freigeben …", "share", available && single is not null, ShareAsync));
            entries.Add(("Link kopieren", "link", available && single is not null, CopyLinkAsync));
            entries.Add(("Versionen …", "clock", available && single is { Item.Kind: DriveItemKind.File }, VersionsAsync));
        }

        entries.Add(("Herunterladen …", "download", available && single is { Item.Kind: DriveItemKind.File }, DownloadAsync));
        entries.Add(("Umbenennen", "edit", available && single is not null, RenameAsync));
        entries.Add(("Verschieben …", "arrow-right", available, MoveAsync));
        entries.Add((allStarred ? "Stern entfernen" : "Stern", "star", available, ToggleStarAsync));
        if (!SyncService.IsAppOnly && !SyncService.IsFileProvider || single?.Local.FullPath is not null)
        {
            entries.Add(("Im Ordner zeigen", "folder-open", available && single?.Local is { Presence: LocalPresence.Here or LocalPresence.OnlineOnly }, RevealAsync));
        }

        entries.Add(("Im Browser öffnen", "globe", available && single is not null, OpenWebAsync));
        if (all)
        {
            entries.Add(("In den Papierkorb …", "trash", available, TrashAsync));
        }

        return entries;
    }

    private ContextMenu BuildMenu(bool all)
    {
        var menu = new ContextMenu();
        foreach (var (text, icon, enabled, action) in MenuEntries(all))
        {
            var item = new MenuItem { Header = text, Icon = new MatIcon { Icon = icon, Size = 16 }, IsEnabled = enabled };
            item.Click += (_, _) => Run(action);
            menu.Items.Add(item);
        }

        return menu;
    }

    private void OpenMoreMenu()
    {
        var menu = BuildMenu(all: false);
        menu.Placement = PlacementMode.TopEdgeAlignedLeft;
        MoreButton.ContextMenu = menu;
        menu.Open(MoreButton);
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        // a right click on a row that is not selected selects it alone (as Explorer and Finder do)
        if (e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: FileRow row } && !_table.SelectedItems.Contains(row))
        {
            _table.Select([row]);
        }

        if (Selected.Count == 0)
        {
            return;
        }

        e.Handled = true;
        var menu = BuildMenu(all: true);
        _table.List.ContextMenu = menu;
        menu.Open(_table.List);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox)
        {
            return;
        }

        var command = e.KeyModifiers.HasFlag(Ui.CommandKey.Modifier);
        Func<Task>? action = (e.Key, command) switch
        {
            (Key.F2, false) when Single is not null => RenameAsync,
            (Key.Delete, false) when Selected.Count > 0 => _toolbar.FilterIndex == TrashView ? DeleteForeverAsync : TrashAsync,
            (Key.C, true) when Single is not null && _toolbar.FilterIndex != TrashView => CopyLinkAsync,
            (Key.Back, false) when _toolbar.FilterIndex == DriveView && _path.Count > 0 => UpAsync,
            (Key.Up, false) when e.KeyModifiers.HasFlag(KeyModifiers.Alt) && _path.Count > 0 => UpAsync,
            (Key.N, true) when e.KeyModifiers.HasFlag(KeyModifiers.Shift) && NewFolderButton.IsEnabled => NewFolderAsync,
            _ => null,
        };
        if (action is null || e.Handled && e.Key != Key.Delete && e.Key != Key.Back)
        {
            return;
        }

        e.Handled = true;
        Run(action);
    }

    /// <summary>Runs an action of the page; its error stands in the message.</summary>
    private void Run(Func<Task> action) => LastAction = RunAsync(action);

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private Window? Owner => Ui.WindowOf(this);

    private Task UpAsync() => Navigate(_path.Count > 1 ? _path[^2].Id : null);

    /// <summary>"Öffnen": a folder on the page, a file with the program the system has for it.</summary>
    public async Task OpenSelectedAsync()
    {
        if (Single is not { } row)
        {
            return;
        }

        if (row.Item.Kind == DriveItemKind.Folder)
        {
            if (row.Item.IsTrashed)
            {
                _message.Show("Ein Ordner im Papierkorb lässt sich erst nach dem Wiederherstellen öffnen.", InfoSeverity.Info);
                return;
            }

            await Navigate(row.Item.Id);
            return;
        }

        _message.Show($"„{row.Item.Name}“ wird geöffnet …", InfoSeverity.Info);
        var opened = await FilesService.OpenAsync(row.Item);
        Ui.OpenExternal(opened.Path);
        if (opened.IsOffline)
        {
            _message.Show($"Keine Verbindung – „{row.Item.Name}“ ist die letzte Fassung auf diesem Computer. Was du speicherst, geht hoch, sobald der Server wieder da ist.", InfoSeverity.Warning);
        }
        else if (opened.IsLocal)
        {
            _message.Show($"„{row.Item.Name}“ ist geöffnet (aus dem MatDrive-Ordner).", InfoSeverity.Success);
        }
        else
        {
            _message.Show($"„{row.Item.Name}“ ist geöffnet. Was du darin speicherst, lädt MatDrive gleich hoch.", InfoSeverity.Success);
        }
    }

    private async Task UploadAsync()
    {
        var files = await Ui.PickFilesAsync(this, "Dateien hochladen");
        if (files.Count > 0)
        {
            await UploadPathsAsync(files);
        }
    }

    /// <summary>Files and folders of this computer into the folder shown ("Hochladen", dropped onto the page).</summary>
    public async Task UploadPathsAsync(IReadOnlyList<string> paths)
    {
        if (_toolbar.FilterIndex != DriveView || _toolbar.SearchText.Length > 0)
        {
            _message.Show("Hochladen geht in einen Ordner von „Meine Ablage“ – wechsle dorthin.", InfoSeverity.Info);
            return;
        }

        var target = _path.Count > 0 ? $"„{_path[^1].Name}“" : "„Meine Ablage“";
        _message.Show($"Lädt {Texts.Count(paths.Count, "Element", "Elemente")} nach {target} hoch …", InfoSeverity.Info);
        var count = await FilesService.UploadAsync(paths, _folderId);
        _message.Show($"{Texts.Count(count, "Datei", "Dateien")} nach {target} hochgeladen.", InfoSeverity.Success);
        await Load();
    }

    private async Task NewFolderAsync()
    {
        DriveItem? created = null;
        if (await InputDialog.AskAsync(Owner, "Neuer Ordner", "Name", "Neuer Ordner", "Anlegen", async name => created = await FilesService.CreateFolderAsync(_folderId, name)))
        {
            _message.Show($"Ordner „{created!.Name}“ angelegt.", InfoSeverity.Success);
            await Load();
            Select(created.Id);
        }
    }

    private async Task RenameAsync()
    {
        if (Single is not { } row)
        {
            return;
        }

        DriveItem? renamed = null;
        if (await InputDialog.AskAsync(Owner, "Umbenennen", "Neuer Name", row.Item.Name, "Umbenennen", async name => renamed = await FilesService.RenameAsync(row.Item, name)))
        {
            _message.Show($"„{row.Item.Name}“ heißt jetzt „{renamed!.Name}“.", InfoSeverity.Success);
            await Load();
            Select(renamed.Id);
        }
    }

    private async Task MoveAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count == 0 || await FolderPickerDialog.PickAsync(Owner, items.Where(i => i.Kind == DriveItemKind.Folder).Select(i => i.Id).ToList(), _folderId) is not { } target)
        {
            return;
        }

        var moved = await FilesService.MoveAsync(items, target.Id, target.Path);
        _message.Show(moved == 0 ? $"Schon in „{target.Name}“." : $"{Texts.Count(moved, "Element", "Elemente")} nach „{target.Name}“ verschoben.", InfoSeverity.Success);
        await Load();
    }

    private async Task ToggleStarAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        var star = !items.All(i => i.IsStarred);
        await FilesService.SetStarAsync(items, star);
        _message.Show(star ? "Mit Stern markiert." : "Stern entfernt.", InfoSeverity.Success);
        await Load();
    }

    private async Task TrashAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count == 0)
        {
            return;
        }

        var what = items.Count == 1 ? $"„{items[0].Name}“" : Texts.Count(items.Count, "Element", "Elemente");
        var here = SyncService.IsAppOnly || SyncService.IsFileProvider ? "" : " Auf diesem Computer verschwindet es auch (in den Papierkorb des Systems).";
        if (!await ConfirmDialog.AskAsync(Owner, "In den Papierkorb?",
                $"{what} {(items.Count == 1 ? "kommt" : "kommen")} in den Papierkorb des Servers – {DriveContract.TrashDays} Tage lang lässt sich alles wiederherstellen (Ansicht „Papierkorb“).{here}",
                "In den Papierkorb", isDestructive: true))
        {
            return;
        }

        await FilesService.TrashItemsAsync(items);
        _message.Show($"{what} {(items.Count == 1 ? "liegt" : "liegen")} im Papierkorb.", InfoSeverity.Success);
        await Load();
    }

    private async Task RestoreAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count == 0)
        {
            return;
        }

        await FilesService.RestoreAsync(items);
        _message.Show($"{(items.Count == 1 ? $"„{items[0].Name}“ ist" : Texts.Count(items.Count, "Element ist", "Elemente sind"))} wiederhergestellt.", InfoSeverity.Success);
        await Load();
    }

    private async Task DeleteForeverAsync()
    {
        var items = Selected.Select(r => r.Item).Where(i => i.IsTrashed).ToList();
        if (items.Count == 0)
        {
            return;
        }

        var what = items.Count == 1 ? $"„{items[0].Name}“" : Texts.Count(items.Count, "Element", "Elemente");
        if (!await ConfirmDialog.AskAsync(Owner, "Endgültig löschen?",
                $"{what} {(items.Count == 1 ? "wird" : "werden")} mit allen Versionen gelöscht. Das lässt sich nicht rückgängig machen.", "Endgültig löschen", isDestructive: true))
        {
            return;
        }

        await FilesService.DeleteForeverAsync(items);
        _message.Show($"{what} endgültig gelöscht.", InfoSeverity.Success);
        await Load();
    }

    private async Task ShareAsync()
    {
        if (Single is { } row)
        {
            await ShareDialog.ShowAsync(Owner, row.Item);
        }
    }

    private async Task CopyLinkAsync()
    {
        if (Single is not { } row)
        {
            return;
        }

        var url = await FilesService.LinkAsync(row.Item.Id);
        await Ui.CopyTextAsync(this, url);
        _message.Show($"Link kopiert: {url}", InfoSeverity.Success);
    }

    private async Task VersionsAsync()
    {
        if (Single is { Item.Kind: DriveItemKind.File } row)
        {
            await VersionsDialog.ShowAsync(Owner, row.Item);
            await Load();
        }
    }

    private async Task DownloadAsync()
    {
        if (Single is not { Item.Kind: DriveItemKind.File } row || await Ui.PickSaveFileAsync(this, "Herunterladen", row.Item.Name) is not { } target)
        {
            return;
        }

        await FilesService.DownloadAsync(row.Item, target);
        _message.Show($"Gespeichert: {target}", InfoSeverity.Success);
    }

    private Task RevealAsync()
    {
        if (Single?.Local.FullPath is { } path && (File.Exists(path) || Directory.Exists(path)))
        {
            FileSystemActions.Reveal(path);
        }
        else
        {
            _message.Show("Dieses Element liegt nicht auf diesem Computer.", InfoSeverity.Info);
        }

        return Task.CompletedTask;
    }

    private async Task OpenWebAsync()
    {
        if (Single is { } row)
        {
            Ui.OpenExternal(await FilesService.WebUrlAsync(row.Item.Id));
        }
    }

    // ---- drag & drop ----

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) && UploadButton.IsEnabled ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        e.Handled = true;
        if (paths.Count > 0)
        {
            Run(() => UploadPathsAsync(paths));
        }
    }
}
