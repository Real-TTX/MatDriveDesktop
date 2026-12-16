using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Controls;

/// <summary>
/// The folder tree of selective sync (the setup's step "Was synchronisieren" and the page Auswahl): the folders of the server, loaded folder by folder when they are
/// opened (<see cref="IFolderSource"/>: <c>GET /items?parentId=</c>, so it works before anything was synced), expanded and collapsed to any depth, with a
/// tri-state box per folder (ticked / not ticked / partly – <see cref="FolderSelection"/> keeps the rules and the minimal set of excluded folders) and the size of
/// each folder when it is known. "Alle auswählen" / "Keine" above. Keys: ↑ ↓ move, → opens (or goes to the first folder inside), ← closes (or goes to the folder
/// above), Space ticks, Enter opens or closes.
/// </summary>
public sealed class FolderTree : UserControl
{
    private const double Indent = 22;

    private readonly StackPanel _rows = new();
    private readonly Border _host;
    private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 6), IsVisible = false }.Themed("MatText.Muted");
    private readonly Button _retryButton = PageLayout.Button("refresh", T("Erneut versuchen", "Try again"));
    private readonly Dictionary<long, FolderTreeRow> _rowById = [];
    private readonly HashSet<long> _expanded = [];
    private readonly HashSet<long> _loading = [];
    private FolderSelection _selection = new([]);
    private IFolderSource? _source;
    private CancellationTokenSource _cancel = new();
    private FolderSizes? _sizes;
    private long? _current;
    private bool _isLocked;
    private bool _showingMode;
    private readonly ToggleSwitch _newFolders = new() { OnContent = "", OffContent = "" };

    public FolderTree()
    {
        AllButton = PageLayout.Button("list-checks", T("Alle auswählen", "Select all"));
        NoneButton = PageLayout.Button("x", T("Keine", "None"));
        AllButton.Click += (_, _) => SelectAll();
        NoneButton.Click += (_, _) => SelectNone();
        _retryButton.IsVisible = false;
        _retryButton.Click += (_, _) => _ = ReloadAsync();
        _host = new Border
        {
            Focusable = true,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            MinHeight = 120,
            Child = new StackPanel { Children = { _status, _rows } },
        }.Use(Border.BorderBrushProperty, "Mat.Border").Use(Border.CornerRadiusProperty, "Mat.Radius").Use(Border.BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_host, T("Ordner", "Folders"));
        _host.KeyDown += OnKeyDown;
        _host.GotFocus += (_, _) => RefreshCurrent();
        _host.LostFocus += (_, _) => RefreshCurrent();
        _newFolders.IsCheckedChanged += async (_, _) => await OnNewFoldersChangedAsync();
        AutomationProperties.SetName(_newFolders, NewFoldersTitle);
        var newFoldersRow = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        DockPanel.SetDock(_newFolders, Dock.Left);
        _newFolders.VerticalAlignment = VerticalAlignment.Top;
        newFoldersRow.Children.Add(_newFolders);
        newFoldersRow.Children.Add(new StackPanel
        {
            Margin = new Thickness(4, 4, 0, 0),
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = NewFoldersTitle, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = NewFoldersHint, TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted"),
            },
        });
        NewFoldersRow = newFoldersRow;
        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { AllButton, NoneButton, _retryButton } },
                _host,
                newFoldersRow,
            },
        };
    }

    /// <summary>The words of the switch below the tree.</summary>
    public static string NewFoldersTitle => T("Neue Ordner automatisch synchronisieren", "Sync new folders automatically");

    public static string NewFoldersHint => T(
        "Neue Ordner in ausgewählten Ordnern kommen immer mit. Neue Ordner daneben – ganz oben in MatDrive oder in einem nur teilweise ausgewählten Ordner – kommen nur, " +
        "wenn dieser Schalter an ist. Dateien direkt in MatDrive sind immer hier.",
        "New folders inside selected folders always come along. New folders beside them – at the top of MatDrive or in a partly selected folder – only come " +
        "when this switch is on. Files directly in MatDrive are always here.");

    /// <summary>The switch "Neue Ordner automatisch synchronisieren" (on: the exclusion model, off: the inclusion model of <see cref="FolderSelection"/>).</summary>
    public ToggleSwitch NewFoldersSwitch => _newFolders;

    /// <summary>The row of the switch with its words.</summary>
    public Control NewFoldersRow { get; }

    /// <summary>The selection as it is saved (<see cref="Core.Models.AccountSettings.Selection"/>).</summary>
    public SyncSelection Value => _selection.Value;

    /// <summary>The switch was turned and the folders it needs are being loaded (tests wait for it).</summary>
    public Task ModeChanging { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The switch: the same ticks in the other model. The folders inside every partial folder are loaded first (the inclusion model names the ticked ones beside
    /// the unticked ones); when that fails the switch goes back and the words say why.
    /// </summary>
    public async Task SetModeAsync(FolderSelectionMode mode)
    {
        if (mode == _selection.Mode)
        {
            ShowMode();
            return;
        }

        var selection = _selection;
        _newFolders.IsEnabled = false;
        try
        {
            foreach (var folder in selection.FoldersToLoadForModeChange())
            {
                if (_source is not { } source)
                {
                    throw new InvalidOperationException(T("Die Ordner des Servers sind nicht geladen.", "The server’s folders are not loaded."));
                }

                var children = await source.ChildrenAsync(folder, _cancel.Token);
                if (selection != _selection)
                {
                    return;
                }

                selection.AddChildren(folder, children);
            }

            selection.SetMode(mode);
        }
        catch (Exception exception) when (exception is InvalidOperationException || IsLoadFailure(exception) && exception is not OperationCanceledException)
        {
            Log.Warning($"The selection could not be turned into the other model: {exception.Message}");
            ShowStatus(F("Der Schalter lässt sich gerade nicht umstellen: {0}", "The switch can’t be changed right now: {0}", exception.Message), retry: true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ShowMode();
        }
    }

    private async Task OnNewFoldersChangedAsync()
    {
        if (_showingMode)
        {
            return;
        }

        var mode = _newFolders.IsChecked == true ? FolderSelectionMode.Exclude : FolderSelectionMode.Include;
        ModeChanging = SetModeAsync(mode);
        await ModeChanging;
    }

    /// <summary>The switch shows the model of the selection.</summary>
    private void ShowMode()
    {
        _showingMode = true;
        _newFolders.IsChecked = _selection.Mode == FolderSelectionMode.Exclude;
        _newFolders.IsEnabled = !_isLocked;
        _showingMode = false;
    }

    /// <summary>Raised after every change of the ticks.</summary>
    public event EventHandler? SelectionChanged;

    public Button AllButton { get; }

    public Button NoneButton { get; }

    /// <summary>The ticks and the rules (the minimal set of excluded folders: <see cref="FolderSelection.Excluded"/>).</summary>
    public FolderSelection Selection => _selection;

    /// <summary>The folders not synced, as they are saved (<see cref="Core.Models.AccountSettings.ExcludedFolderIds"/>).</summary>
    public IReadOnlyList<long> Excluded => _selection.Excluded;

    /// <summary>The loading of the top (tests wait for it).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>The top is loaded and has folders.</summary>
    public bool HasFolders => _selection.ChildrenOf(null).Count > 0;

    /// <summary>The shown rows, from the top down.</summary>
    public IReadOnlyList<FolderTreeRow> Rows => _rows.Children.OfType<FolderTreeRow>().ToList();

    /// <summary>The words under the buttons ("Lädt …", an error, "Keine Ordner").</summary>
    public string? StatusText => _status.IsVisible ? _status.Text : null;

    /// <summary>The folders could not be loaded (the words say why, "Erneut versuchen" shows).</summary>
    public bool HasError => _retryButton.IsVisible;

    /// <summary>The row with the keyboard focus.</summary>
    public long? Current => _current;

    /// <summary>The policy locks the selection: the ticks only show it.</summary>
    public bool IsLocked
    {
        get => _isLocked;
        set
        {
            _isLocked = value;
            AllButton.IsEnabled = NoneButton.IsEnabled = _newFolders.IsEnabled = !value;
            RefreshStates();
        }
    }

    /// <summary>The sizes of the folders (shown at the right of a row when known).</summary>
    public FolderSizes? Sizes
    {
        get => _sizes;
        set
        {
            _sizes = value;
            RefreshStates();
        }
    }

    /// <summary>
    /// Shows the folders of <paramref name="source"/> (the tree owns it from now on) with <paramref name="excluded"/> not ticked: the top is loaded, and the folders
    /// above each excluded folder are asked, so that the partial ticks show at once; an excluded folder that is gone is dropped.
    /// </summary>
    public Task LoadAsync(IFolderSource source, IEnumerable<long> excluded) => LoadAsync(source, SyncSelection.Excluding(excluded));

    /// <summary>
    /// Shows the folders of <paramref name="source"/> (the tree owns it from now on) with <paramref name="selection"/> ticked – in either model of "Neue Ordner
    /// automatisch synchronisieren" (the switch below the buttons shows it).
    /// </summary>
    public Task LoadAsync(IFolderSource source, SyncSelection selection)
    {
        _cancel.Cancel();
        _cancel = new CancellationTokenSource();
        _source?.Dispose();
        _source = source;
        _selection = new FolderSelection(selection);
        _selection.Changed += (_, _) =>
        {
            RefreshStates();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        };
        ShowMode();
        var reopen = _expanded.ToList(); // loaded again (F5, back to the page): the open folders stay open
        _expanded.Clear();
        _loading.Clear();
        Loading = LoadTopAsync(_selection, reopen, _cancel.Token);
        return Loading;
    }

    /// <summary>Shows nothing (not signed in, the File Provider).</summary>
    public void Clear(string? message = null)
    {
        _cancel.Cancel();
        _source?.Dispose();
        _source = null;
        _selection = new FolderSelection([]);
        ShowMode();
        _expanded.Clear();
        _rows.Children.Clear();
        _rowById.Clear();
        ShowStatus(message);
    }

    /// <summary>Opens a folder (its folders are loaded the first time).</summary>
    public async Task ExpandAsync(long id)
    {
        if (!_expanded.Add(id))
        {
            return;
        }

        if (!_selection.IsLoaded(id) && _source is { } source && _loading.Add(id))
        {
            Rebuild();
            var selection = _selection;
            try
            {
                var children = await source.ChildrenAsync(id, _cancel.Token);
                if (selection != _selection)
                {
                    return;
                }

                selection.AddChildren(id, children);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && IsLoadFailure(exception))
            {
                Log.Warning($"The folders of {id} could not be loaded: {exception.Message}");
                _expanded.Remove(id);
                ShowStatus(F("Die Ordner in „{0}“ konnten nicht geladen werden: {1}", "The folders in “{0}” could not be loaded: {1}", selection.NameOf(id), exception.Message), retry: true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                _loading.Remove(id);
            }
        }

        Rebuild();
    }

    public void Collapse(long id)
    {
        if (_expanded.Remove(id))
        {
            Rebuild();
        }
    }

    public bool IsExpanded(long id) => _expanded.Contains(id);

    /// <summary>A click on the box of a folder (or Space on it): ticked and partial → not / fully ticked, not ticked → ticked (<see cref="FolderSelection.Toggle"/>).</summary>
    public void Toggle(long id)
    {
        if (_isLocked)
        {
            return;
        }

        _selection.Toggle(id);
    }

    public void SelectAll()
    {
        if (!_isLocked)
        {
            _selection.SelectAll();
        }
    }

    public void SelectNone()
    {
        if (!_isLocked && _selection.IsLoaded(null))
        {
            _selection.SelectNone();
        }
    }

    /// <summary>The row of a folder (null when it is not shown).</summary>
    public FolderTreeRow? RowOf(long id) => _rowById.GetValueOrDefault(id);

    /// <summary>Puts the keyboard focus on the tree, at a folder.</summary>
    public void FocusRow(long id)
    {
        _current = id;
        _host.Focus(NavigationMethod.Tab);
        RefreshCurrent();
    }

    private async Task LoadTopAsync(FolderSelection selection, IReadOnlyList<long> reopen, CancellationToken ct)
    {
        if (_source is not { } source)
        {
            return;
        }

        _rows.Children.Clear();
        _rowById.Clear();
        ShowStatus(T("Die Ordner werden geladen …", "Loading the folders …"));
        try
        {
            var top = await source.ChildrenAsync(null, ct);
            selection.AddChildren(null, top);
            // the folders above each excluded one: the partial ticks reach the top at once
            foreach (var id in selection.Ids.ToList())
            {
                if (await source.AncestorsAsync(id, ct) is { } ancestors)
                {
                    selection.AddAncestry(id, ancestors);
                }
                else
                {
                    selection.Forget(id); // gone on the server: nothing to keep away
                }
            }

            if (selection != _selection)
            {
                return;
            }

            ShowStatus(top.Count == 0 ? T("Noch keine Ordner auf dem Server – alles, was du anlegst, wird abgeglichen.", "No folders on the server yet – everything you create will be synced.") : null);
            Rebuild();
            var tried = new HashSet<long>();
            for (var progress = true; progress && selection == _selection;)
            {
                progress = false;
                foreach (var id in reopen.Where(id => _rowById.ContainsKey(id) && tried.Add(id)).ToList())
                {
                    await ExpandAsync(id);
                    progress = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsLoadFailure(exception))
        {
            Log.Warning($"The folders could not be loaded: {exception.Message}");
            ShowStatus(F("Die Ordner konnten nicht geladen werden: {0}", "The folders could not be loaded: {0}", exception.Message), retry: true);
        }
    }

    private async Task ReloadAsync()
    {
        if (_source is { } source)
        {
            var value = _selection.Value;
            _source = null; // LoadAsync would dispose it
            await LoadAsync(source, value);
        }
    }

    private static bool IsLoadFailure(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or Core.Drive.DriveApiException or IOException;

    private void ShowStatus(string? message, bool retry = false)
    {
        _status.Text = message;
        _status.IsVisible = !string.IsNullOrEmpty(message);
        _retryButton.IsVisible = retry;
    }

    /// <summary>The rows of the open folders, from the top down.</summary>
    private void Rebuild()
    {
        _rows.Children.Clear();
        _rowById.Clear();
        Add(null, 0);
        if (_current is { } current && !_rowById.ContainsKey(current))
        {
            _current = Ancestor(current);
        }

        RefreshStates();
    }

    private long? Ancestor(long id)
    {
        foreach (var above in _selection.Ancestors(id))
        {
            if (_rowById.ContainsKey(above))
            {
                return above;
            }
        }

        return null;
    }

    private void Add(long? parent, int depth)
    {
        foreach (var folder in _selection.ChildrenOf(parent))
        {
            var row = new FolderTreeRow(folder.Id, folder.Name, depth, _selection.PathOf(folder.Id));
            row.Expander.Click += (_, _) => _ = ToggleExpanded(folder.Id);
            row.Box.Toggled += (_, _) =>
            {
                _current = folder.Id;
                Toggle(folder.Id);
            };
            row.PointerPressed += (_, e) =>
            {
                _current = folder.Id;
                _host.Focus(NavigationMethod.Pointer);
                RefreshCurrent();
                if (e.ClickCount == 2)
                {
                    _ = ToggleExpanded(folder.Id);
                }
            };
            _rowById[folder.Id] = row;
            _rows.Children.Add(row);
            if (_expanded.Contains(folder.Id))
            {
                if (_loading.Contains(folder.Id))
                {
                    _rows.Children.Add(new TextBlock { Text = T("Lädt …", "Loading …"), Margin = new Thickness((depth + 1) * Indent + 30, 4, 0, 4) }.Themed("MatText.Muted"));
                }
                else
                {
                    Add(folder.Id, depth + 1);
                }
            }
        }
    }

    private Task ToggleExpanded(long id)
    {
        if (_expanded.Contains(id))
        {
            Collapse(id);
            return Task.CompletedTask;
        }

        return ExpandAsync(id);
    }

    /// <summary>The ticks, the sizes, the arrows and the current row of the shown rows.</summary>
    private void RefreshStates()
    {
        foreach (var (id, row) in _rowById)
        {
            row.Show(_selection.StateOf(id), _expanded.Contains(id), CanHaveChildren(id), _sizes?.BytesOf(id) is { } bytes ? Ui.FormatSize(bytes) : null, !_isLocked);
        }

        RefreshCurrent();
    }

    /// <summary>A folder not loaded yet may have folders inside; a loaded one shows its arrow only when it has.</summary>
    private bool CanHaveChildren(long id) => !_selection.IsLoaded(id) || _selection.ChildrenOf(id).Count > 0;

    private void RefreshCurrent()
    {
        var focused = _host.IsFocused;
        foreach (var (id, row) in _rowById)
        {
            row.SetCurrent(id == _current, focused);
        }

        if (_current is { } current && _rowById.TryGetValue(current, out var shown))
        {
            shown.BringIntoView();
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var rows = _rows.Children.OfType<FolderTreeRow>().ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var index = _current is { } id ? rows.FindIndex(r => r.Id == id) : -1;
        var row = index >= 0 ? rows[index] : null;
        switch (e.Key)
        {
            case Key.Down:
                _current = rows[Math.Min(rows.Count - 1, index + 1)].Id;
                break;
            case Key.Up:
                _current = rows[Math.Max(0, index - 1)].Id;
                break;
            case Key.Home:
                _current = rows[0].Id;
                break;
            case Key.End:
                _current = rows[^1].Id;
                break;
            case Key.Right when row is not null:
                if (!_expanded.Contains(row.Id) && CanHaveChildren(row.Id))
                {
                    _ = ExpandAsync(row.Id);
                }
                else if (index + 1 < rows.Count && rows[index + 1].Depth > row.Depth)
                {
                    _current = rows[index + 1].Id;
                }

                break;
            case Key.Left when row is not null:
                if (_expanded.Contains(row.Id))
                {
                    Collapse(row.Id);
                }
                else if (_selection.ParentOf(row.Id) is { } parent && _rowById.ContainsKey(parent))
                {
                    _current = parent;
                }

                break;
            case Key.Space when row is not null:
                Toggle(row.Id);
                break;
            case Key.Enter when row is not null:
                _ = ToggleExpanded(row.Id);
                break;
            default:
                if (row is null && e.Key is Key.Down or Key.Up)
                {
                    _current = rows[0].Id;
                }

                return;
        }

        e.Handled = true;
        RefreshCurrent();
    }
}

/// <summary>A folder of the tree: the arrow, the tri-state box with the name, the size at the right.</summary>
public sealed class FolderTreeRow : Border
{
    private readonly MatIcon _arrow = new() { Icon = "chevron-right", Size = 14 };
    private readonly IconLabel _label;
    private readonly TextBlock _size = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) }.Themed("MatText.Muted");

    public FolderTreeRow(long id, string name, int depth, string path)
    {
        Id = id;
        Depth = depth;
        Path = path;
        Padding = new Thickness(depth * 22 + 2, 1, 2, 1);
        this.Use(CornerRadiusProperty, "Mat.RadiusSm");
        Expander = new Button { Content = _arrow, Padding = new Thickness(4), Width = 26, Height = 26, Focusable = false }.Themed("MatButton.Ghost");
        AutomationProperties.SetName(Expander, F("{0} öffnen", "Open {0}", path));
        _label = new IconLabel { Icon = "folder", Text = name };
        Box = new TriStateCheckBox { Content = _label, Focusable = false, VerticalAlignment = VerticalAlignment.Center, IsThreeState = true };
        AutomationProperties.SetName(Box, path);
        var dock = new DockPanel();
        DockPanel.SetDock(Expander, Dock.Left);
        DockPanel.SetDock(_size, Dock.Right);
        dock.Children.Add(Expander);
        dock.Children.Add(_size);
        dock.Children.Add(Box);
        Child = dock;
    }

    public long Id { get; }

    public int Depth { get; }

    /// <summary>"Projekte/A".</summary>
    public string Path { get; }

    public Button Expander { get; }

    public TriStateCheckBox Box { get; }

    public CheckState State { get; private set; }

    /// <summary>The size shown ("1,23 GB"), or null.</summary>
    public string? SizeText => _size.IsVisible ? _size.Text : null;

    internal void Show(CheckState state, bool expanded, bool canHaveChildren, string? size, bool enabled)
    {
        State = state;
        Box.IsChecked = state switch
        {
            CheckState.Checked => true,
            CheckState.Unchecked => false,
            _ => null,
        };
        Box.IsEnabled = enabled;
        _arrow.Icon = expanded ? "chevron-down" : "chevron-right";
        Expander.Opacity = canHaveChildren ? 1 : 0;
        Expander.IsHitTestVisible = canHaveChildren;
        _label.Icon = expanded ? "folder-open" : "folder";
        _size.Text = size;
        _size.IsVisible = size is not null;
        Opacity = state == CheckState.Unchecked ? 0.75 : 1;
    }

    internal void SetCurrent(bool current, bool focused)
    {
        if (current && focused)
        {
            this.Use(BackgroundProperty, "Mat.AccentSoft");
        }
        else if (current)
        {
            this.Use(BackgroundProperty, "Mat.Surface2");
        }
        else
        {
            ClearValue(BackgroundProperty);
        }
    }
}

/// <summary>A check box that shows three states but leaves the change to its owner: a click raises <see cref="Toggled"/> (the tree decides the new ticks).</summary>
public sealed class TriStateCheckBox : CheckBox
{
    public event EventHandler? Toggled;

    protected override Type StyleKeyOverride => typeof(CheckBox);

    protected override void Toggle() => Toggled?.Invoke(this, EventArgs.Empty);

    /// <summary>A click as the person makes it (tests).</summary>
    public void PerformClick() => Toggle();
}
