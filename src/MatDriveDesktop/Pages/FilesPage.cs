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

/// <summary>
/// "Dateien" (every mode; the page MatDrive opens with in "Nur in der App"): the server's My Drive folder by folder (the path above as links, back / forward, folders
/// first, name, where it is on this computer in the folder modes, when and by whom it was changed, size, an icon by type), the search of the whole drive, and the views
/// Zuletzt, Mit Stern and Papierkorb (Wiederherstellen, Endgültig löschen).
/// <para>
/// Smooth: the list is virtualized (<see cref="FileList"/>), a folder seen before shows at once from <see cref="FolderCache"/> and is fetched again in the background
/// (in place: selection, focus and scroll position stay; a thin line under the header while it loads), the subfolders of the folder shown are prefetched, back and
/// forward keep the scroll position of each folder, typing letters jumps to a name, the headers sort (the toolbar is search, view and count on one line). Results
/// of actions float in a <see cref="Controls.Snackbar"/> over the foot of the list (the rows never move under the pointer); only errors stand above it.
/// </para>
/// <para>
/// Drag &amp; drop: files and folders of the computer dropped onto the list go into the folder shown, onto a folder row or a crumb of the path into that folder (the
/// target highlighted, the words "Hier ablegen: in „…“ hochladen"), with a progress strip (file n of m, bytes, Abbrechen); rows dragged onto a folder row or a crumb are
/// moved there (Strg / ⌥: copied; a folder never into itself – the forbidden cursor and why), with "Rückgängig"; rows dragged out of the window become files in Explorer /
/// Finder (<see cref="FilesService.PrepareExportAsync"/>).
/// </para>
/// Below: Öffnen, Hochladen, Neuer Ordner, Freigeben …, Link kopieren, Versionen …, "Mehr" (Herunterladen …, Umbenennen, Verschieben …, Stern, Im Ordner zeigen, Im Browser
/// öffnen) and In den Papierkorb – the same in the right-click menu. Keys: Enter opens, F2 renames in the row, Entf puts into the trash, Strg/⌘+A selects all, Strg/⌘+C
/// copies the link, Strg/⌘+X / Strg/⌘+V move (paste of files of the system: upload), Rücktaste / Alt+↑ goes up, Alt+←/→ and the mouse's side buttons go back and
/// forward. Every check and request is <see cref="FilesService"/>'s.
/// </summary>
public sealed class FilesPage : UserControl, IDrivePage
{
    public const int DriveView = 0;
    public const int RecentView = 1;
    public const int StarredView = 2;
    public const int TrashView = 3;

    /// <summary>The format of rows dragged inside the app (the account and the ids).</summary>
    public static readonly DataFormat<string> RowsFormat = DataFormat.CreateStringApplicationFormat("matdrive-rows");

    private static readonly string[] Views = ["Meine Ablage", "Zuletzt", "Mit Stern", "Papierkorb"];

    /// <summary>The order by the headers (and the right-click menu's "Sortieren nach"); the toolbar has no sort of its own.</summary>
    private static readonly (string Text, FileSortColumn Column)[] SortColumns = [("Name", FileSortColumn.Name), ("Geändert", FileSortColumn.Modified), ("Größe", FileSortColumn.Size)];

    /// <summary>The rows being dragged out of a page of this app (an internal drop reads them; null when no drag is on).</summary>
    private static IReadOnlyList<DriveItem>? _draggedItems;

    private readonly ListToolbar _toolbar = new("Ganzen Drive durchsuchen", Views, oneLine: true);
    private readonly StackPanel _crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 2, MinHeight = 30, VerticalAlignment = VerticalAlignment.Center };
    private readonly InfoBar _message = new();
    private readonly Snackbar _snackbar = new();
    private readonly FileList _list = new("Dateien");
    private readonly UploadStrip _upload = new();
    private readonly TextBlock _count = new();
    private readonly TextBlock _intro;
    private readonly Canvas _ghostLayer = new() { IsHitTestVisible = false };
    private readonly Border _ghost = new() { Padding = new Thickness(10, 5), IsVisible = false };
    private readonly TextBlock _ghostText = new() { FontWeight = FontWeight.SemiBold };
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _refreshDelay = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly NavigationHistory<FolderKey> _history = new();
    private readonly Dictionary<long, (Vector Offset, long? Selected)> _places = [];
    private readonly Dictionary<long, FileRow> _rowsById = [];
    private readonly List<DriveItem> _cut = [];
    private long? _folderId;
    private IReadOnlyList<DriveCrumb> _path = [];
    private FileSort _sort = FileSort.ByName;
    private bool _userSorted;
    private int _loads;
    private int _shownView = -1;
    private long? _shownFolder = -1;
    private string _shownSearch = "";
    private CancellationTokenSource? _prefetch;
    private CancellationTokenSource? _uploadCancel;
    private Task _uploads = Task.CompletedTask;
    private string _typed = "";
    private DateTime _typedAt;
    private Point? _pressAt;
    private FileRow? _pressRow;
    private bool _pressPending;
    private bool _pointerDown;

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
        RefreshButton = IconButton("refresh", "Aktualisieren", "Aktualisieren (F5)");
        BackButton = IconButton("chevron-left", "Zurück", "Zurück (Alt+←)");
        ForwardButton = IconButton("chevron-right", "Vor", "Vor (Alt+→)");
        UpButton = IconButton("arrow-up", "Übergeordneter Ordner", "Übergeordneter Ordner (Rücktaste)");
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
        BackButton.Click += (_, _) => _ = GoBack();
        ForwardButton.Click += (_, _) => _ = GoForward();
        UpButton.Click += (_, _) => _ = GoUp();
        _upload.CancelButton.Click += (_, _) => _uploadCancel?.Cancel();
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
            // the feed brought a change (folder modes), or the cache uploaded one: the list follows (in place)
            if (!_refreshDelay.IsEnabled)
            {
                _refreshDelay.Start();
            }
        });

        _list.SelectionChanged += (_, _) => UpdateActions();
        _list.RowActivated += (_, _) => Run(OpenSelectedAsync);
        _list.HeaderClicked += (_, column) => SortBy(_sort.Click(column));
        _list.RenameEnded += (_, end) => Run(() => FinishRenameAsync(end.Row, end.Text, end.Save));
        _list.List.ContextRequested += OnContextRequested;
        _list.List.AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);
        _list.List.AddHandler(PointerMovedEvent, OnRowMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        _list.List.AddHandler(PointerReleasedEvent, OnRowReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        var tableHost = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        tableHost.Children.Add(_upload);
        Grid.SetRow(_list, 1);
        tableHost.Children.Add(_list);
        Grid.SetRow(_snackbar, 1); // over the foot of the list: a message never moves the rows
        tableHost.Children.Add(_snackbar);
        _list.Density = SettingsService.Get().FileListDensity;
        EventHandler<AppSettings> densityChanged = (_, settings) => Dispatcher.UIThread.Post(() => _list.Density = settings.FileListDensity);
        AttachedToVisualTree += (_, _) =>
        {
            _list.Density = SettingsService.Get().FileListDensity;
            SettingsService.Changed += densityChanged;
        };
        DetachedFromVisualTree += (_, _) => SettingsService.Changed -= densityChanged;

        var actions = new ActionBar { Children = { OpenButton, RestoreButton, UploadButton, NewFolderButton, ShareButton, CopyLinkButton, VersionsButton, MoreButton, TrashButton, DeleteForeverButton } };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"), ColumnSpacing = 2 };
        top.Children.Add(BackButton);
        Grid.SetColumn(ForwardButton, 1);
        top.Children.Add(ForwardButton);
        Grid.SetColumn(UpButton, 2);
        top.Children.Add(UpButton);
        _crumbs.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_crumbs, 3);
        top.Children.Add(_crumbs);
        RefreshButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(RefreshButton, 4);
        top.Children.Add(RefreshButton);
        var layout = PageLayout.List("Dateien", IntroText(), _toolbar, _message, tableHost, actions, _count, top);
        _intro = layout.Children.OfType<TextBlock>().ElementAt(1);

        _ghost.Use(Border.BackgroundProperty, "Mat.Accent").Use(Border.CornerRadiusProperty, "Mat.RadiusPill");
        _ghostText.Use(TextBlock.ForegroundProperty, "Mat.Surface");
        _ghost.Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new MatIcon { Icon = "file", Size = 14 }.Use(MatIcon.ForegroundProperty, "Mat.Surface"), _ghostText } };
        _ghostLayer.Children.Add(_ghost);
        Content = new Panel { Children = { layout, _ghostLayer } };

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Bubble);
        AddHandler(PointerPressedEvent, OnSideButton, RoutingStrategies.Tunnel, handledEventsToo: true);
        _history.Visit(new FolderKey(null));
        Load();
    }

    public ListToolbar Toolbar => _toolbar;

    /// <summary>The list (virtualized, rows by id).</summary>
    public FileList Table => _list;

    /// <summary>Errors (above the list; the only messages that move it).</summary>
    public InfoBar Message => _message;

    /// <summary>The results of actions ("… verschoben. Rückgängig"), floating over the foot of the list and fading after 8 s.</summary>
    public Snackbar Snackbar => _snackbar;

    /// <summary>"3 Ordner, 1.500 Dateien" at the right of the toolbar.</summary>
    public TextBlock CountLabel => _count;

    /// <summary>The strip of a running upload (file n of m, bytes, Abbrechen).</summary>
    public UploadStrip UploadProgress => _upload;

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

    public Button BackButton { get; }

    public Button ForwardButton { get; }

    public Button UpButton { get; }

    /// <summary>The folder shown (null: the top of My Drive).</summary>
    public long? FolderId => _folderId;

    /// <summary>The names of the path above the list ("Meine Ablage", "Projekte", …).</summary>
    public IReadOnlyList<string> PathNames => Crumbs.Select(c => c.Content as string ?? "").ToList();

    /// <summary>The links of the path (drop targets too).</summary>
    public IReadOnlyList<Button> Crumbs => _crumbs.Children.OfType<Border>().Select(b => b.Child).OfType<Button>().ToList();

    /// <summary>The rows shown, in their order.</summary>
    public IReadOnlyList<FileRow> Rows => _list.Rows;

    /// <summary>Whether the column "Auf diesem Computer" is shown (the folder modes).</summary>
    public bool ShowsPresence => _list.ShowPresence;

    /// <summary>The loading of the list – the fresh listing shown (tests wait for it).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>The last action of a button, a key or the menu (tests wait for it).</summary>
    public Task LastAction { get; private set; } = Task.CompletedTask;

    /// <summary>The prefetch of the subfolders of the folder shown (tests wait for it).</summary>
    public Task Prefetching { get; private set; } = Task.CompletedTask;

    /// <summary>The words of the drop under the pointer (tests), or null.</summary>
    public string? DropText => _list.DropText;

    /// <summary>What the last drag over the page was told (None: the forbidden cursor; tests).</summary>
    public DragDropEffects LastDragEffects { get; private set; }

    /// <summary>The words of the drag ghost ("3 Elemente"), or null.</summary>
    public string? GhostText => _ghost.IsVisible ? _ghostText.Text : null;

    public void Refresh() => Load();

    /// <summary>Opens a folder of the server (null: the top) in "Meine Ablage"; a folder seen before shows at once.</summary>
    public Task Navigate(long? folderId) => Navigate(folderId, fromHistory: false);

    private Task Navigate(long? folderId, bool fromHistory)
    {
        RememberPlace();
        _list.EndRename();
        _folderId = folderId;
        if (!fromHistory)
        {
            _history.Visit(new FolderKey(folderId));
        }

        _lastSearch = "";
        _toolbar.Search.Text = "";
        _searchDelay.Stop();
        _message.Hide();
        if (_toolbar.FilterIndex != DriveView)
        {
            _toolbar.FilterIndex = DriveView; // loads through Changed
            return Loading;
        }

        return Load();
    }

    /// <summary>Back to the folder before (Alt+←, the mouse's back button).</summary>
    public Task GoBack() => _toolbar.FilterIndex == DriveView && _toolbar.SearchText.Length == 0 && _history.TryBack(out var key) ? Navigate(key.Id, fromHistory: true) : Task.CompletedTask;

    /// <summary>Forward again (Alt+→, the mouse's forward button).</summary>
    public Task GoForward() => _toolbar.FilterIndex == DriveView && _toolbar.SearchText.Length == 0 && _history.TryForward(out var key) ? Navigate(key.Id, fromHistory: true) : Task.CompletedTask;

    /// <summary>The folder above (Rücktaste, Alt+↑).</summary>
    public Task GoUp() => _toolbar.FilterIndex == DriveView && _path.Count > 0 ? Navigate(_path.Count > 1 ? _path[^2].Id : null) : Task.CompletedTask;

    /// <summary>Selects the row of an item (by id).</summary>
    public void Select(long itemId)
    {
        if (_rowsById.TryGetValue(itemId, out var row))
        {
            _list.Select([row]);
        }
    }

    /// <summary>The keys go to the list: the selected row (or the list) gets the focus.</summary>
    public void FocusList()
    {
        if (_list.SelectedRows.FirstOrDefault() is { } row)
        {
            _list.List.ScrollIntoView(row);
            if (_list.ContainerOf(row) is { } container)
            {
                container.Focus();
                return;
            }
        }

        if (!_list.List.Focus())
        {
            Focus();
        }
    }

    /// <summary>Selects rows by name (tests).</summary>
    public void SelectByName(params string[] names) => _list.Select(_list.Rows.Where(r => names.Contains(r.Item.Name)).ToList());

    private IReadOnlyList<FileRow> Selected => _list.SelectedRows;

    private FileRow? Single => Selected is [var only] ? only : null;

    private bool InFolder => _toolbar.FilterIndex == DriveView && _toolbar.SearchText.Length == 0;

    // ---- loading ----

    private Task Load() => Loading = LoadAsync();

    private async Task LoadAsync()
    {
        var load = ++_loads;
        var view = _toolbar.FilterIndex;
        var search = _toolbar.SearchText;
        _prefetch?.Cancel();
        _intro.Text = IntroText();
        if (!FilesService.IsAvailable)
        {
            ShowItems([], new Dictionary<long, LocalState>());
            _list.EmptyIcon = null;
            _list.EmptyText = AccountService.IsSignedIn
                ? "Erst die Einrichtung abschließen – dann stehen hier die Dateien deines Drives."
                : "Nach der Anmeldung stehen hier die Dateien deines Drives: öffnen, hochladen, teilen, alte Versionen.";
            HideMessages();
            ShowCrumbs(view, search);
            UpdateActions();
            return;
        }

        var place = (view, search.Length > 0 ? null : view == DriveView ? _folderId : null, search);
        var samePlace = place == (_shownView, _shownFolder, _shownSearch);
        _list.IsLoading = true;
        if (view == DriveView && search.Length == 0 && FilesService.CachedFolder(_folderId) is { } cached)
        {
            // seen before: at once, then fetched again in the background
            ShowFolder(cached, restorePlace: !samePlace);
            (_shownView, _shownFolder, _shownSearch) = place;
            samePlace = true;
        }
        else if (!samePlace)
        {
            ShowItems([], new Dictionary<long, LocalState>());
            _list.EmptyIcon = null;
            _list.EmptyText = "Lädt …";
            ShowCrumbs(view, search, loading: true);
            UpdateActions();
        }

        try
        {
            if (view == DriveView && search.Length == 0)
            {
                FolderView fresh;
                try
                {
                    fresh = await FilesService.LoadFolderAsync(_folderId);
                }
                catch (BusinessException) when (_folderId is not null && load == _loads)
                {
                    // the folder went (moved, deleted elsewhere): back to the top
                    FolderCache.Remove(_folderId);
                    _folderId = null;
                    _history.Visit(new FolderKey(null));
                    fresh = await FilesService.LoadFolderAsync(null);
                }

                if (load != _loads)
                {
                    return;
                }

                ShowFolder(fresh, restorePlace: !samePlace);
                (_shownView, _shownFolder, _shownSearch) = (view, _folderId, "");
                StartPrefetch(fresh);
            }
            else
            {
                var items = search.Length > 0
                    ? await FilesService.SearchAsync(search)
                    : view switch
                    {
                        RecentView => await FilesService.RecentAsync(),
                        StarredView => await FilesService.StarredAsync(),
                        _ => await FilesService.TrashAsync(),
                    };
                var states = view == TrashView && search.Length == 0
                    ? items.ToDictionary(i => i.Id, _ => new LocalState(LocalPresence.NotHere))
                    : await Task.Run(() => FilesService.LocalStates(items));
                if (load != _loads)
                {
                    return;
                }

                if (!samePlace)
                {
                    _list.Offset = default;
                }

                ShowItems(items, states);
                (_shownView, _shownFolder, _shownSearch) = place;
                _list.EmptyIcon = null;
                _list.EmptyText = EmptyText(view, search);
                ShowCrumbs(view, search);
            }
        }
        catch (BusinessException exception)
        {
            if (load != _loads)
            {
                return;
            }

            if (!samePlace)
            {
                ShowItems([], new Dictionary<long, LocalState>());
                _list.EmptyText = "";
            }

            Notify(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            if (load == _loads)
            {
                _list.IsLoading = false;
            }
        }

        UpdateActions();
    }

    /// <summary>A folder (from the cache or fresh): its rows in place, the path, the empty text; a folder entered by back/forward gets its scroll position again.</summary>
    private void ShowFolder(FolderView folder, bool restorePlace)
    {
        _path = folder.Listing.Path;
        ShowItems(folder.Listing.Items, folder.States);
        _list.EmptyIcon = "upload";
        _list.EmptyText = EmptyText(DriveView, "");
        ShowCrumbs(DriveView, "");
        if (restorePlace)
        {
            if (_places.TryGetValue(_folderId ?? 0, out var place))
            {
                _list.Offset = place.Offset;
                if (place.Selected is { } id && _rowsById.TryGetValue(id, out var row))
                {
                    _list.Select([row]);
                }
            }
            else
            {
                _list.Offset = default;
            }
        }

        UpdateActions();
    }

    /// <summary>The scroll position and the selected row of the folder shown, for back / forward.</summary>
    private void RememberPlace()
    {
        if (_shownView == DriveView && _shownSearch.Length == 0 && _shownFolder != -1)
        {
            _places[_shownFolder ?? 0] = (_list.Offset, Single?.Id);
        }
    }

    /// <summary>The rows of these items: a row that is there already changes in place, new ones come, gone ones go; then the order.</summary>
    private void ShowItems(IReadOnlyList<DriveItem> items, IReadOnlyDictionary<long, LocalState> states)
    {
        var seen = new HashSet<long>();
        var cut = _cut.Select(i => i.Id).ToHashSet();
        _orderOfServer = items.Select((item, index) => (item.Id, index)).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().index);
        foreach (var item in items)
        {
            seen.Add(item.Id);
            var state = states.GetValueOrDefault(item.Id) ?? new LocalState(LocalPresence.NotHere);
            if (_rowsById.TryGetValue(item.Id, out var row))
            {
                row.Update(item, state);
            }
            else
            {
                _rowsById[item.Id] = row = new FileRow(item, state);
            }

            row.SetCut(cut.Contains(item.Id));
        }

        foreach (var gone in _rowsById.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _rowsById.Remove(gone);
        }

        _list.ShowPresence = _rowsById.Values.Any(r => r.Local.Presence != LocalPresence.NotHere);
        _list.ShowLocation = !InFolder;
        ShowRows();
    }

    /// <summary>The rows in the order chosen (in place when the order of the rows that stay is the same).</summary>
    private void ShowRows()
    {
        var sort = EffectiveSort;
        _list.Sort = sort;
        var rows = FileListRules.Sort(_rowsById.Values, r => r.Item, sort);
        if (sort.ServerOrder)
        {
            var order = _orderOfServer;
            rows = rows.OrderBy(r => order.GetValueOrDefault(r.Id, int.MaxValue)).ToList();
        }

        _list.SetRows(rows);
        var folders = rows.Count(r => r.IsFolder);
        _count.Text = CountText(folders, rows.Count - folders);
        UpdateActions();
    }

    /// <summary>"3 Ordner, 1.500 Dateien" (what there is none of is left out, so the toolbar keeps its line).</summary>
    private static string CountText(int folders, int files) => string.Join(", ", new[]
    {
        folders > 0 ? $"{Ui.FormatCount(folders)} Ordner" : "",
        files > 0 ? (files == 1 ? "1 Datei" : $"{Ui.FormatCount(files)} Dateien") : "",
    }.Where(part => part.Length > 0));

    private Dictionary<long, int> _orderOfServer = [];

    /// <summary>Zuletzt and Papierkorb keep the server's order (the latest first) until a header or the sort is chosen.</summary>
    private FileSort EffectiveSort =>
        !_userSorted && _sort == FileSort.ByName && _toolbar.FilterIndex is RecentView or TrashView && _toolbar.SearchText.Length == 0 ? _sort with { ServerOrder = true } : _sort;

    /// <summary>The order chosen by a header or the right-click menu (from then on also in Zuletzt and Papierkorb instead of the server's).</summary>
    private void SortBy(FileSort sort)
    {
        _sort = sort;
        _userSorted = true;
        ShowRows();
    }

    private void StartPrefetch(FolderView folder)
    {
        _prefetch?.Cancel();
        var cancel = _prefetch = new CancellationTokenSource();
        var items = folder.Listing.Items;
        var path = folder.Listing.Path;
        if (!items.Any(i => i.Kind == DriveItemKind.Folder))
        {
            return;
        }

        // after the folder is shown, at a low priority: one subfolder after another, only the first page
        Prefetching = Task.Run(async () =>
        {
            await Task.Delay(250, cancel.Token).ConfigureAwait(false);
            await FilesService.PrefetchAsync(items, path, cancel.Token).ConfigureAwait(false);
        }, cancel.Token).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private void OnToolbarChanged()
    {
        var view = _toolbar.FilterIndex;
        var search = _toolbar.SearchText;
        if (view != _lastView)
        {
            // another view: at once
            RememberPlace();
            (_lastView, _lastSearch) = (view, search);
            _userSorted = false;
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
        }
    }

    /// <summary>
    /// A message of the page: an error stands above the list (it stays until the next action or place); everything else – results, hints – floats over the foot
    /// of the list (<see cref="Snackbar"/>), so the rows never move under the pointer.
    /// </summary>
    private void Notify(string text, InfoSeverity severity, string? actionText = null, Action? action = null)
    {
        if (severity == InfoSeverity.Error)
        {
            _snackbar.Hide();
            _message.Show(text, severity, actionText, action);
            return;
        }

        _message.Hide();
        _snackbar.Show(text, severity, actionText, action);
    }

    private void HideMessages()
    {
        _message.Hide();
        _snackbar.Hide();
    }

    private int _lastView;
    private string _lastSearch = "";

    private string IntroText() => SyncService.IsAppOnly
        ? "Dein Drive auf dem Server – MatDrive ist nur in der App, also öffnest, lädst hoch und teilst du hier. Was du in einer geöffneten Datei speicherst, geht gleich hoch. Ziehe Dateien hierher, um sie hochzuladen – oder Zeilen auf einen Ordner, um sie zu verschieben."
        : "Dein Drive auf dem Server, auch was nicht auf diesem Computer liegt: öffnen, hochladen, teilen, alte Versionen. Ziehe Dateien hierher, um sie hochzuladen – oder Zeilen auf einen Ordner, um sie zu verschieben.";

    private static string EmptyText(int view, string search) => search.Length > 0
        ? $"Nichts gefunden für „{search}“."
        : view switch
        {
            RecentView => "Noch nichts geöffnet oder gespeichert.",
            StarredView => "Noch nichts mit Stern. „Stern“ (unter „Mehr“) markiert, was du oft brauchst.",
            TrashView => "Der Papierkorb ist leer. Gelöschtes bleibt hier 30 Tage, dann löscht der Server es endgültig.",
            _ => "Dieser Ordner ist leer. Ziehe Dateien oder Ordner hierher – oder nutze „Hochladen“.",
        };

    private void ShowCrumbs(int view, string search, bool loading = false)
    {
        _crumbs.Children.Clear();
        BackButton.IsEnabled = view == DriveView && search.Length == 0 && _history.CanGoBack;
        ForwardButton.IsEnabled = view == DriveView && search.Length == 0 && _history.CanGoForward;
        UpButton.IsEnabled = view == DriveView && search.Length == 0 && _path.Count > 0 && !loading;
        if (search.Length > 0 || view != DriveView)
        {
            var title = search.Length > 0 ? $"Suche nach „{search}“ im ganzen Drive" : Views[view];
            _crumbs.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) });
            return;
        }

        // a folder not fetched yet: its path is not known – the top and "…"
        IReadOnlyList<DriveCrumb> path = loading && _folderId is not null && (_path.Count == 0 || _path[^1].Id != _folderId) ? [] : _path;
        var crumbs = new List<(long? Id, string Name)> { (null, "Meine Ablage") };
        crumbs.AddRange(path.Select(c => ((long?)c.Id, c.Name)));
        for (var index = 0; index < crumbs.Count; index++)
        {
            if (index > 0)
            {
                _crumbs.Children.Add(new MatIcon { Icon = "chevron-right", Size = 14, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
            }

            var (id, name) = crumbs[index];
            var last = index == crumbs.Count - 1 && !(loading && _folderId is not null);
            var link = new Button { Content = name, FontWeight = last ? FontWeight.SemiBold : FontWeight.Normal }.Themed(last ? "MatButton.Ghost" : "MatButton.Link");
            link.Click += (_, _) => _ = Navigate(id);
            var holder = new Border { Child = link, Padding = new Thickness(2, 0), Tag = new CrumbTarget(id, path.Take(index).ToList(), name) };
            holder.Use(Border.CornerRadiusProperty, "Mat.Radius");
            _crumbs.Children.Add(holder);
        }

        if (loading && _folderId is not null)
        {
            _crumbs.Children.Add(new MatIcon { Icon = "chevron-right", Size = 14, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
            _crumbs.Children.Add(new TextBlock { Text = "…", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0) }.Themed("MatText.Muted"));
        }
    }

    // ---- the actions ----

    private void UpdateActions()
    {
        var available = FilesService.IsAvailable;
        var trash = _toolbar.FilterIndex == TrashView && _toolbar.SearchText.Length == 0;
        var selected = Selected;
        var single = Single;
        OpenButton.IsVisible = ShareButton.IsVisible = CopyLinkButton.IsVisible = VersionsButton.IsVisible = MoreButton.IsVisible = TrashButton.IsVisible = !trash;
        RestoreButton.IsVisible = DeleteForeverButton.IsVisible = trash;
        UploadButton.IsVisible = NewFolderButton.IsVisible = !trash;
        UploadButton.IsEnabled = NewFolderButton.IsEnabled = available && InFolder;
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
        if (all && InFolder)
        {
            entries.Add(("Ausschneiden", "cut", available, CutAsync));
        }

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

        if (all)
        {
            AddListEntries(menu);
        }

        return menu;
    }

    /// <summary>The right-click menu of the list itself (no row chosen): "Sortieren nach" and – after Strg/⌘+X – "Einfügen".</summary>
    internal ContextMenu BuildListMenu()
    {
        var menu = new ContextMenu();
        AddListEntries(menu);
        return menu;
    }

    private void AddListEntries(ContextMenu menu)
    {
        if (_cut.Count > 0 && InFolder)
        {
            var paste = new MenuItem { Header = $"Einfügen ({Texts.Count(_cut.Count, "Element", "Elemente")})", Icon = new MatIcon { Icon = "paste", Size = 16 } };
            paste.Click += (_, _) => Run(PasteAsync);
            menu.Items.Add(paste);
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        // the order of the headers (the toolbar has none): the chosen column ticked, a second choice turns the direction as a click on its header does
        var sort = new MenuItem { Header = "Sortieren nach", Icon = new MatIcon { Icon = "sort", Size = 16 } };
        var shown = EffectiveSort;
        foreach (var (text, column) in SortColumns)
        {
            var current = !shown.ServerOrder && shown.Column == column;
            var item = new MenuItem
            {
                Header = current ? $"{text} ({(shown.Descending ? "absteigend" : "aufsteigend")})" : text,
                Icon = current ? new MatIcon { Icon = "check", Size = 16 } : null,
            };
            item.Click += (_, _) => SortBy(_sort.Click(column));
            sort.Items.Add(item);
        }

        menu.Items.Add(sort);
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
        if (FileList.RowOf(e.Source) is { } row && !Selected.Contains(row))
        {
            _list.Select([row]);
        }

        e.Handled = true;
        var menu = Selected.Count == 0 ? BuildListMenu() : BuildMenu(all: true);
        _list.List.ContextMenu = menu;
        menu.Open(_list.List);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox)
        {
            return;
        }

        var command = e.KeyModifiers.HasFlag(Ui.CommandKey.Modifier);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        Func<Task>? action = (e.Key, command) switch
        {
            (Key.F2, false) when Single is not null && _toolbar.FilterIndex != TrashView => RenameAsync,
            (Key.Delete, false) when Selected.Count > 0 => _toolbar.FilterIndex == TrashView ? DeleteForeverAsync : TrashAsync,
            (Key.A, true) when _list.Rows.Count > 0 => SelectAllAsync,
            (Key.C, true) when Single is not null && _toolbar.FilterIndex != TrashView => CopyLinkAsync,
            (Key.X, true) when Selected.Count > 0 && InFolder => CutAsync,
            (Key.V, true) when InFolder => PasteAsync,
            (Key.Escape, false) when _cut.Count > 0 => ClearCutAsync,
            (Key.Back, false) when InFolder && _path.Count > 0 => GoUp,
            (Key.Up, false) when alt && InFolder && _path.Count > 0 => GoUp,
            (Key.Left, false) when alt => GoBack,
            (Key.Right, false) when alt => GoForward,
            (Key.BrowserBack, false) => GoBack,
            (Key.BrowserForward, false) => GoForward,
            (Key.N, true) when e.KeyModifiers.HasFlag(KeyModifiers.Shift) && NewFolderButton.IsEnabled => NewFolderAsync,
            _ => null,
        };
        if (action is null || e.Handled && e.Key is not (Key.Delete or Key.Back or Key.A or Key.Left or Key.Right or Key.Up))
        {
            return;
        }

        e.Handled = true;
        Run(action);
    }

    /// <summary>The mouse's side buttons: back and forward.</summary>
    private void OnSideButton(object? sender, PointerPressedEventArgs e)
    {
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)
        {
            e.Handled = true;
            Run(kind == PointerUpdateKind.XButton1Pressed ? GoBack : GoForward);
        }
    }

    /// <summary>Type-ahead: letters typed on the list jump to the first name that starts with them (a pause of a second starts over).</summary>
    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Source is TextBox || string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl) || _list.Rows.Count == 0)
        {
            return;
        }

        TypeAhead(e.Text);
        e.Handled = true;
    }

    /// <summary>The jump of type-ahead (also tests): <paramref name="text"/> typed now.</summary>
    public void TypeAhead(string text)
    {
        var now = DateTime.UtcNow;
        _typed = now - _typedAt > TimeSpan.FromSeconds(1) ? text : _typed + text;
        _typedAt = now;
        var rows = _list.Rows;
        var current = Single is { } single ? rows.ToList().IndexOf(single) : -1;
        var index = FileListRules.TypeAhead(rows.Select(r => r.Item.Name).ToList(), _typed, current);
        if (index >= 0)
        {
            _list.Select([rows[index]]);
            FocusList();
        }
    }

    /// <summary>Runs an action of the page; its error stands in the message; the keys stay at the list.</summary>
    private void Run(Func<Task> action) => LastAction = RunAsync(action);

    private async Task RunAsync(Func<Task> action)
    {
        var focused = _list.List.IsKeyboardFocusWithin && _list.EditingRow is null;
        try
        {
            await action();
        }
        catch (BusinessException exception)
        {
            Notify(exception.Message, InfoSeverity.Error);
        }

        if (focused && _list.EditingRow is null && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
        {
            FocusList();
        }
    }

    private Window? Owner => Ui.WindowOf(this);

    private Task SelectAllAsync()
    {
        _list.SelectAll();
        return Task.CompletedTask;
    }

    /// <summary>"Öffnen": a folder on the page, a file with the program the system has for it.</summary>
    public async Task OpenSelectedAsync()
    {
        if (Single is not { } row)
        {
            return;
        }

        if (row.IsFolder)
        {
            if (row.Item.IsTrashed)
            {
                Notify("Ein Ordner im Papierkorb lässt sich erst nach dem Wiederherstellen öffnen.", InfoSeverity.Info);
                return;
            }

            await Navigate(row.Item.Id);
            return;
        }

        Notify($"„{row.Item.Name}“ wird geöffnet …", InfoSeverity.Info);
        var opened = await FilesService.OpenAsync(row.Item);
        Ui.OpenExternal(opened.Path);
        if (opened.IsOffline)
        {
            Notify($"Keine Verbindung – „{row.Item.Name}“ ist die letzte Fassung auf diesem Computer. Was du speicherst, geht hoch, sobald der Server wieder da ist.", InfoSeverity.Warning);
        }
        else if (opened.IsLocal)
        {
            Notify($"„{row.Item.Name}“ ist geöffnet (aus dem MatDrive-Ordner).", InfoSeverity.Success);
        }
        else
        {
            Notify($"„{row.Item.Name}“ ist geöffnet. Was du darin speicherst, lädt MatDrive gleich hoch.", InfoSeverity.Success);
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

    /// <summary>Files and folders of this computer into the folder shown ("Hochladen", dropped onto the list, Strg+V).</summary>
    public Task UploadPathsAsync(IReadOnlyList<string> paths)
    {
        if (!InFolder)
        {
            Notify("Hochladen geht in einen Ordner von „Meine Ablage“ – wechsle dorthin.", InfoSeverity.Info);
            return Task.CompletedTask;
        }

        return UploadPathsAsync(paths, _folderId, _path.Count > 0 ? _path[^1].Name : "Meine Ablage");
    }

    /// <summary>
    /// Files and folders of this computer into a folder (dropped onto a folder row or a crumb): the strip says which file of how many and the bytes, "Abbrechen" stops
    /// after what is up; each file shows as a row as soon as it is there (when its folder is shown). One upload after another.
    /// </summary>
    public Task UploadPathsAsync(IReadOnlyList<string> paths, long? folderId, string folderName)
    {
        var previous = _uploads;
        var task = _uploads = RunUploadAsync();
        return task;

        async Task RunUploadAsync()
        {
            await previous.ContinueWith(_ => { }, TaskScheduler.Default);
            var plan = await Task.Run(() => FilesService.PlanUpload(paths));
            if (plan.Files.Count == 0 && plan.Folders.Count == 0)
            {
                Notify("Nichts zum Hochladen (nur Dateien, die MatDrive auslässt).", InfoSeverity.Info);
                return;
            }

            var cancel = _uploadCancel = new CancellationTokenSource();
            var target = $"„{folderName}“";
            _upload.Start(plan, folderName);
            HideMessages();
            var progress = new Progress<UploadProgress>(_upload.Report);
            UploadResult result;
            try
            {
                result = await FilesService.UploadAsync(plan, folderId, progress, done => Dispatcher.UIThread.Post(() => OnUploaded(done)), cancel.Token);
            }
            finally
            {
                _upload.Stop();
                _uploadCancel = null;
            }

            var renamed = result.Renamed > 0
                ? $" {Texts.Count(result.Renamed, "Datei bekam", "Dateien bekamen")} eine Nummer im Namen – der Name war dort schon vergeben (siehe Aktivität)."
                : "";
            if (result.Cancelled)
            {
                Notify($"Abgebrochen – {result.Files} von {Texts.Count(plan.Files.Count, "Datei", "Dateien")} sind in {target} hochgeladen.{renamed}", InfoSeverity.Warning);
            }
            else
            {
                Notify($"{Texts.Count(result.Files, "Datei", "Dateien")} nach {target} hochgeladen.{renamed}", InfoSeverity.Success);
            }

            if (InFolder)
            {
                await Load();
            }
        }
    }

    /// <summary>A file of an upload is there: its row appears at once when its folder is shown.</summary>
    private void OnUploaded(UploadedFile done)
    {
        if (!InFolder || done.FolderId != _folderId || _rowsById.ContainsKey(done.Item.Id))
        {
            return;
        }

        _rowsById[done.Item.Id] = new FileRow(done.Item, new LocalState(LocalPresence.NotHere));
        ShowRows();
    }

    private async Task NewFolderAsync()
    {
        DriveItem? created = null;
        if (await InputDialog.AskAsync(Owner, "Neuer Ordner", "Name", "Neuer Ordner", "Anlegen", async name => created = await FilesService.CreateFolderAsync(_folderId, name)))
        {
            Notify($"Ordner „{created!.Name}“ angelegt.", InfoSeverity.Success);
            await Load();
            Select(created.Id);
        }
    }

    /// <summary>"Umbenennen" (F2): the name becomes a box in its row – Enter saves (an error stays at the row), Esc cancels.</summary>
    private Task RenameAsync()
    {
        if (Single is { } row && !_list.BeginRename(row))
        {
            Notify("Die Zeile ist gerade nicht zu sehen.", InfoSeverity.Info);
        }

        return Task.CompletedTask;
    }

    private async Task FinishRenameAsync(FileRow row, string text, bool save)
    {
        if (!save)
        {
            FocusList();
            return;
        }

        var before = row.Item.Name;
        DriveItem renamed;
        try
        {
            renamed = await FilesService.RenameAsync(row.Item, text);
        }
        catch (BusinessException exception)
        {
            if (_list.EditingRow == row)
            {
                _list.ShowRenameError(exception.Message);
                return;
            }

            throw;
        }

        _list.EndRename();
        row.Update(renamed, row.Local);
        ShowRows();
        Select(renamed.Id);
        FocusList();
        if (!string.Equals(before, renamed.Name, StringComparison.Ordinal))
        {
            Notify($"„{before}“ heißt jetzt „{renamed.Name}“.", InfoSeverity.Success);
            await Load();
        }
    }

    private async Task MoveAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count == 0 || await FolderPickerDialog.PickAsync(Owner, items.Where(i => i.Kind == DriveItemKind.Folder).Select(i => i.Id).ToList(), _folderId) is not { } target)
        {
            return;
        }

        await MoveItemsAsync(items, target.Id, target.Path, target.Name);
    }

    /// <summary>Moves items into a folder (the picker, a drag onto a folder row or a crumb, Strg+V after Strg+X), with "Rückgängig".</summary>
    private async Task MoveItemsAsync(IReadOnlyList<DriveItem> items, long? targetId, IReadOnlyList<DriveCrumb> targetPath, string targetName)
    {
        var moved = await FilesService.MoveAsync(items, targetId, targetPath);
        if (moved == 0)
        {
            Notify($"Schon in „{targetName}“.", InfoSeverity.Info);
            return;
        }

        var what = items.Count == 1 ? $"„{items[0].Name}“" : Texts.Count(moved, "Element", "Elemente");
        var before = items.Where(i => i.ParentId != targetId).ToList();
        Notify($"{what} nach „{targetName}“ verschoben.", InfoSeverity.Success, "Rückgängig", () => Run(async () =>
        {
            var back = await FilesService.MoveBackAsync(before, targetId);
            Notify($"Rückgängig gemacht – {Texts.Count(back, "Element ist", "Elemente sind")} wieder, wo {(back == 1 ? "es" : "sie")} war{(back == 1 ? "" : "en")}.", InfoSeverity.Success);
            await Load();
        }));
        await Load();
    }

    private async Task CopyItemsAsync(IReadOnlyList<DriveItem> items, long? targetId, IReadOnlyList<DriveCrumb> targetPath, string targetName)
    {
        var copies = await FilesService.CopyAsync(items, targetId, targetPath);
        Notify($"{(copies.Count == 1 ? $"„{copies[0].Name}“" : Texts.Count(copies.Count, "Kopie", "Kopien"))} in „{targetName}“ angelegt.", InfoSeverity.Success);
        await Load();
    }

    /// <summary>Strg/⌘+X: the selection is cut (faded) until Strg/⌘+V moves it into the folder shown; Esc forgets it.</summary>
    private async Task CutAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count == 0)
        {
            return;
        }

        await ClearCutAsync();
        _cut.AddRange(items);
        foreach (var row in Selected)
        {
            row.SetCut(true);
        }

        // the system's clipboard gets the names: something copied in Explorer afterwards wins over the cut (Strg+V then uploads it)
        await Ui.CopyTextAsync(this, string.Join(Environment.NewLine, items.Select(i => i.Name)));
        Notify($"{(items.Count == 1 ? $"„{items[0].Name}“" : Texts.Count(items.Count, "Element", "Elemente"))} ausgeschnitten – öffne den Zielordner und drücke {Ui.CommandKey.Name}+V.", InfoSeverity.Info);
    }

    private Task ClearCutAsync()
    {
        _cut.Clear();
        foreach (var row in _rowsById.Values)
        {
            row.SetCut(false);
        }

        return Task.CompletedTask;
    }

    /// <summary>Strg/⌘+V: files copied in Explorer / Finder are uploaded into the folder shown; else what was cut here moves into it.</summary>
    private async Task PasteAsync()
    {
        var files = await Ui.ClipboardFilesAsync(this);
        if (files.Count > 0)
        {
            await UploadPathsAsync(files);
            return;
        }

        if (_cut.Count == 0)
        {
            Notify($"Nichts zum Einfügen – schneide erst etwas aus ({Ui.CommandKey.Name}+X) oder kopiere Dateien im {(OperatingSystem.IsMacOS() ? "Finder" : "Explorer")}.", InfoSeverity.Info);
            return;
        }

        var items = _cut.ToList();
        var targetPath = _path;
        if (FilesService.DropProblem(items, _folderId, targetPath) is { } problem)
        {
            throw new BusinessException(problem);
        }

        await ClearCutAsync();
        await MoveItemsAsync(items, _folderId, targetPath, _path.Count > 0 ? _path[^1].Name : "Meine Ablage");
    }

    private async Task ToggleStarAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        var star = !items.All(i => i.IsStarred);
        await FilesService.SetStarAsync(items, star);
        Notify(star ? "Mit Stern markiert." : "Stern entfernt.", InfoSeverity.Success);
        foreach (var row in Selected)
        {
            row.Update(row.Item with { IsStarred = star }, row.Local);
        }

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

        var index = _list.Rows.ToList().IndexOf(Selected[0]);
        await FilesService.TrashItemsAsync(items);
        Notify($"{what} {(items.Count == 1 ? "liegt" : "liegen")} im Papierkorb.", InfoSeverity.Success);
        await Load();
        if (_list.Rows.Count > 0 && index >= 0)
        {
            _list.Select([_list.Rows[Math.Min(index, _list.Rows.Count - 1)]]); // the next row, as Explorer does
        }
    }

    private async Task RestoreAsync()
    {
        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count == 0)
        {
            return;
        }

        await FilesService.RestoreAsync(items);
        Notify($"{(items.Count == 1 ? $"„{items[0].Name}“ ist" : Texts.Count(items.Count, "Element ist", "Elemente sind"))} wiederhergestellt.", InfoSeverity.Success);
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
        Notify($"{what} endgültig gelöscht.", InfoSeverity.Success);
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
        Notify($"Link kopiert: {url}", InfoSeverity.Success);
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
        Notify($"Gespeichert: {target}", InfoSeverity.Success);
    }

    private Task RevealAsync()
    {
        if (Single?.Local.FullPath is { } path && (File.Exists(path) || Directory.Exists(path)))
        {
            FileSystemActions.Reveal(path);
        }
        else
        {
            Notify("Dieses Element liegt nicht auf diesem Computer.", InfoSeverity.Info);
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

    // ---- the mouse on the rows: selection kept for a drag, double click, the drag out ----

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_list.List);
        if (!point.Properties.IsLeftButtonPressed || e.Source is TextBox || FileList.RowOf(e.Source) is not { } row)
        {
            return;
        }

        _pointerDown = true;
        _pressAt = point.Position;
        _pressRow = row;
        _pressPending = false;
        if (e.ClickCount == 2)
        {
            // a double click opens (a folder: into it)
            e.Handled = true;
            _pressAt = null;
            _list.Select([row]);
            Run(OpenSelectedAsync);
            return;
        }

        if (e.KeyModifiers == KeyModifiers.None && Selected.Contains(row) && Selected.Count > 1)
        {
            // a press on a selected row keeps the selection for a drag; a click without moving selects it alone (on release)
            e.Handled = true;
            _pressPending = true;
            _list.ContainerOf(row)?.Focus();
        }
    }

    private void OnRowReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pointerDown = false;
        if (_pressPending && _pressRow is { } row)
        {
            _list.Select([row]);
        }

        _pressPending = false;
        _pressAt = null;
    }

    private void OnRowMoved(object? sender, PointerEventArgs e)
    {
        if (_pressAt is not { } start || !_pointerDown || !e.GetCurrentPoint(_list.List).Properties.IsLeftButtonPressed || !InFolderOrList)
        {
            return;
        }

        var position = e.GetPosition(_list.List);
        if (Math.Abs(position.X - start.X) < 6 && Math.Abs(position.Y - start.Y) < 6)
        {
            return;
        }

        _pressAt = null;
        _pressPending = false;
        if (_pressRow is { } row && !Selected.Contains(row))
        {
            _list.Select([row]);
        }

        var items = Selected.Select(r => r.Item).ToList();
        if (items.Count > 0 && _toolbar.FilterIndex != TrashView)
        {
            _ = StartDragAsync(e, items);
        }
    }

    private bool InFolderOrList => _list.EditingRow is null;

    /// <summary>
    /// The drag of rows: inside the app they are moved (or copied) onto a folder row or a crumb; out of the window they become files – what is on this computer is
    /// handed over as it is, the rest is downloaded first (a short wait cursor; more than 200 MB: only inside the app, with a hint).
    /// </summary>
    private async Task StartDragAsync(PointerEventArgs trigger, IReadOnlyList<DriveItem> items)
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(RowsFormat, $"{AccountKey()}|{string.Join(',', items.Select(i => i.Id))}"));
        string? tooLarge = null;
        Cursor = new Cursor(StandardCursorType.Wait);
        try
        {
            var export = await FilesService.PrepareExportAsync(items);
            if (TopLevel.GetTopLevel(this)?.StorageProvider is { } storage)
            {
                foreach (var path in export.Paths)
                {
                    IStorageItem? file = Directory.Exists(path) ? await storage.TryGetFolderFromPathAsync(path) : await storage.TryGetFileFromPathAsync(path);
                    if (file is not null)
                    {
                        transfer.Add(DataTransferItem.CreateFile(file));
                    }
                }
            }

            if (OperatingSystem.IsWindows())
            {
                // Explorer copies by default (never moves a file out of the MatDrive folder or the cache by accident)
                transfer.Add(DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat("Preferred DropEffect"), new byte[] { 1, 0, 0, 0 }));
            }
        }
        catch (BusinessException exception)
        {
            tooLarge = exception.Message; // inside the app it still moves
        }
        finally
        {
            Cursor = null;
        }

        if (!_pointerDown)
        {
            return; // let go while it was prepared: no drag
        }

        _draggedItems = items;
        _ghostText.Text = items.Count == 1 ? items[0].Name : Texts.Count(items.Count, "Element", "Elemente");
        DragDropEffects result;
        try
        {
            result = await DragDrop.DoDragDropAsync(trigger, transfer, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or NullReferenceException)
        {
            result = DragDropEffects.None; // the platform has no drag source (headless)
        }
        finally
        {
            _draggedItems = null;
            _pointerDown = false;
            EndDragFeedback();
        }

        if (result == DragDropEffects.None && tooLarge is not null)
        {
            Notify(tooLarge, InfoSeverity.Info);
        }
    }

    private static string AccountKey() => SyncService.SampleForSnapshots?.Drive is not null ? "sample" : AccountService.Current.Key;

    // ---- drag & drop: the target ----

    /// <summary>A folder a drop goes into: its id (null: the top), its path from the top (itself included), its name; the row or crumb highlighted.</summary>
    private sealed record DropTarget(long? Id, IReadOnlyList<DriveCrumb> Path, string Name, FileRow? Row, Border? Crumb);

    /// <summary>A crumb of the path as a drop target.</summary>
    private sealed record CrumbTarget(long? Id, IReadOnlyList<DriveCrumb> Above, string Name);

    private DropTarget? TargetOf(DragEventArgs e)
    {
        if (e.Source is Visual visual && FindCrumb(visual) is { Tag: CrumbTarget crumb } holder)
        {
            IReadOnlyList<DriveCrumb> path = crumb.Id is { } id ? [.. crumb.Above, new DriveCrumb(id, crumb.Name)] : [];
            return new DropTarget(crumb.Id, path, crumb.Name, null, holder);
        }

        if (FileList.RowOf(e.Source) is { IsFolder: true, Item.IsTrashed: false } row && (InFolder || _toolbar.FilterIndex != TrashView))
        {
            // a folder row: into it (its path: the folder shown and it – in a search or Zuletzt the ancestors are not known, the server refuses a folder into itself)
            IReadOnlyList<DriveCrumb> path = InFolder ? [.. _path, new DriveCrumb(row.Id, row.Item.Name)] : [new DriveCrumb(row.Id, row.Item.Name)];
            return new DropTarget(row.Id, path, row.Item.Name, row, null);
        }

        return InFolder ? new DropTarget(_folderId, _path, _path.Count > 0 ? _path[^1].Name : "Meine Ablage", null, null) : null;
    }

    private static Border? FindCrumb(Visual visual)
    {
        for (Visual? current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is Border { Tag: CrumbTarget } holder)
            {
                return holder;
            }
        }

        return null;
    }

    private Border? _crumbHighlighted;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        DragOverCore(e);
        LastDragEffects = e.DragEffects;
    }

    private void DragOverCore(DragEventArgs e)
    {
        var target = TargetOf(e);
        var dragged = e.DataTransfer.Contains(RowsFormat) ? DraggedItems(e.DataTransfer) : null;
        var files = dragged is null && e.DataTransfer.Contains(DataFormat.File);
        HighlightCrumb(target?.Crumb);
        _list.HighlightRow(target?.Row);
        MoveGhost(e, dragged);
        if (!FilesService.IsAvailable || (dragged is null && !files))
        {
            e.DragEffects = DragDropEffects.None;
            _list.ShowDrop(null);
            return;
        }

        if (_snackbar.IsVisible)
        {
            _snackbar.Hide(); // the words of the drop take its place at the foot of the list
        }

        if (target is null)
        {
            e.DragEffects = DragDropEffects.None;
            _list.ShowDrop(dragged is null ? "Hochladen geht in einen Ordner von „Meine Ablage“" : "Hier lässt sich nichts ablegen", invalid: true);
            return;
        }

        if (dragged is null)
        {
            e.DragEffects = DragDropEffects.Copy;
            _list.ShowDrop($"Hier ablegen: in „{target.Name}“ hochladen", frame: target.Row is null && target.Crumb is null);
            return;
        }

        var copy = IsCopy(e.KeyModifiers);
        if (FilesService.DropProblem(dragged, target.Id, target.Path) is { } problem)
        {
            e.DragEffects = DragDropEffects.None; // the forbidden cursor
            _list.ShowDrop(problem, invalid: true);
            return;
        }

        if (!copy && FileListRules.AllThere(dragged, target.Id))
        {
            e.DragEffects = DragDropEffects.None;
            _list.ShowDrop($"Schon in „{target.Name}“", invalid: true);
            return;
        }

        e.DragEffects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
        _list.ShowDrop(copy ? $"Hierher kopieren: nach „{target.Name}“" : $"Hierher verschieben: nach „{target.Name}“", frame: target.Row is null && target.Crumb is null, icon: copy ? "copy" : "arrow-right");
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        // leaving one element for another inside the page raises DragOver right after, which shows it again
        EndDragFeedback();
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var target = TargetOf(e);
        var dragged = e.DataTransfer.Contains(RowsFormat) ? DraggedItems(e.DataTransfer) : null;
        var copy = IsCopy(e.KeyModifiers);
        EndDragFeedback();
        if (!FilesService.IsAvailable)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        if (dragged is not null)
        {
            if (target is null)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            e.DragEffects = copy ? DragDropEffects.Copy : DragDropEffects.Move;
            Run(() =>
            {
                if (FilesService.DropProblem(dragged, target.Id, target.Path) is { } problem)
                {
                    throw new BusinessException(problem);
                }

                return copy ? CopyItemsAsync(dragged, target.Id, target.Path, target.Name) : MoveItemsAsync(dragged, target.Id, target.Path, target.Name);
            });
            return;
        }

        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        if (paths.Count == 0)
        {
            return;
        }

        if (target is null)
        {
            Notify("Hochladen geht in einen Ordner von „Meine Ablage“ – wechsle dorthin.", InfoSeverity.Info);
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        Run(() => UploadPathsAsync(paths, target.Id, target.Name));
    }

    /// <summary>Strg (Windows) / ⌥ (macOS) while dragging rows: copy instead of move.</summary>
    private static bool IsCopy(KeyModifiers modifiers) => OperatingSystem.IsMacOS() ? modifiers.HasFlag(KeyModifiers.Alt) : modifiers.HasFlag(KeyModifiers.Control);

    /// <summary>The rows of a drag inside the app (this account only; another window of MatDrive drags its own).</summary>
    private static IReadOnlyList<DriveItem>? DraggedItems(IDataTransfer transfer)
    {
        if (transfer.TryGetValue(RowsFormat) is not { } text || text.Split('|') is not [var account, var ids] || account != AccountKey())
        {
            return null;
        }

        var wanted = ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => long.TryParse(id, out var value) ? value : -1).ToHashSet();
        var items = _draggedItems?.Where(i => wanted.Contains(i.Id)).ToList();
        return items is { Count: > 0 } ? items : null;
    }

    /// <summary>Tests: the rows of a drag inside the app as its data (as <see cref="StartDragAsync"/> puts them).</summary>
    public static DataTransfer RowsTransfer(IReadOnlyList<DriveItem> items)
    {
        _draggedItems = items;
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(RowsFormat, $"{AccountKey()}|{string.Join(',', items.Select(i => i.Id))}"));
        return transfer;
    }

    private void HighlightCrumb(Border? crumb)
    {
        if (ReferenceEquals(crumb, _crumbHighlighted))
        {
            return;
        }

        _crumbHighlighted?.ClearValue(Border.BackgroundProperty);
        _crumbHighlighted = crumb;
        crumb?.Use(Border.BackgroundProperty, "Mat.AccentSoft");
    }

    private void MoveGhost(DragEventArgs e, IReadOnlyList<DriveItem>? dragged)
    {
        if (dragged is null)
        {
            _ghost.IsVisible = false;
            return;
        }

        _ghostText.Text = dragged.Count == 1 ? dragged[0].Name : Texts.Count(dragged.Count, "Element", "Elemente");
        var position = e.GetPosition(_ghostLayer);
        Canvas.SetLeft(_ghost, position.X + 16);
        Canvas.SetTop(_ghost, position.Y + 14);
        _ghost.IsVisible = true;
    }

    private void EndDragFeedback()
    {
        HighlightCrumb(null);
        _list.HighlightRow(null);
        _list.ShowDrop(null);
        _ghost.IsVisible = false;
    }

    private static Button IconButton(string icon, string name, string tip)
    {
        var button = PageLayout.Named(new Button { Content = new MatIcon { Icon = icon, Size = 16 } }.Themed("MatButton.Icon"), name);
        ToolTip.SetTip(button, tip);
        button.VerticalAlignment = VerticalAlignment.Center;
        return button;
    }

    /// <summary>An entry of back / forward (the folder; null = the top).</summary>
    private readonly record struct FolderKey(long? Id);
}

/// <summary>The strip of a running upload above the list: "Lädt hoch: Datei 3 von 12 – „Plan.pdf“", the bytes, a bar, "Abbrechen".</summary>
public sealed class UploadStrip : Border
{
    private readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _bytes = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1 };
    private string _folder = "";

    public UploadStrip()
    {
        IsVisible = false;
        Margin = new Thickness(0, 0, 0, 10);
        Padding = new Thickness(MatTokens.Size.Space4, 10);
        this.Use(BackgroundProperty, "Mat.Surface2").Use(CornerRadiusProperty, "Mat.RadiusLg").Use(BorderBrushProperty, "Mat.Border");
        BorderThickness = new Thickness(1);
        _bytes.Themed("MatText.Muted");
        _bar.Themed("MatProgress");
        CancelButton = PageLayout.Button("x", "Abbrechen");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 12, RowSpacing = 8 };
        var icon = new MatIcon { Icon = "upload", Size = 18, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText");
        grid.Children.Add(icon);
        Grid.SetColumn(_title, 1);
        grid.Children.Add(_title);
        Grid.SetColumn(_bytes, 2);
        grid.Children.Add(_bytes);
        Grid.SetColumn(CancelButton, 3);
        Grid.SetRowSpan(CancelButton, 2);
        CancelButton.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(CancelButton);
        Grid.SetRow(_bar, 1);
        Grid.SetColumn(_bar, 1);
        Grid.SetColumnSpan(_bar, 2);
        grid.Children.Add(_bar);
        Child = grid;
    }

    public Button CancelButton { get; }

    /// <summary>The words of the strip (tests): "Lädt hoch nach „Projekte“: Datei 3 von 12 – „Plan.pdf“".</summary>
    public string Title => _title.Text ?? "";

    public string Bytes => _bytes.Text ?? "";

    public void Start(UploadPlan plan, string folder)
    {
        _folder = folder;
        CancelButton.IsEnabled = true;
        Report(new UploadProgress(plan.Files.Count == 0 ? 0 : 1, plan.Files.Count, 0, plan.TotalBytes, plan.Files.FirstOrDefault() is { } first ? Path.GetFileName(first.LocalPath) : ""));
        IsVisible = true;
    }

    public void Report(UploadProgress progress)
    {
        _title.Text = progress.CurrentName.Length > 0
            ? $"Lädt hoch nach „{_folder}“: Datei {progress.FileNumber} von {progress.FileCount} – „{progress.CurrentName}“"
            : $"Lädt hoch nach „{_folder}“: {Texts.Count(progress.FileCount, "Datei", "Dateien")}";
        _bytes.Text = $"{Ui.FormatSize(progress.BytesDone)} von {Ui.FormatSize(progress.BytesTotal)}";
        _bar.Value = progress.BytesTotal > 0 ? (double)progress.BytesDone / progress.BytesTotal : progress.FileCount > 0 ? (double)(progress.FileNumber - 1) / progress.FileCount : 0;
    }

    public void Stop()
    {
        IsVisible = false;
        CancelButton.IsEnabled = false;
    }
}
