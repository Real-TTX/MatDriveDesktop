using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatCloud.Contract.Drive;
using MatDesktop;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Models;
using MatDriveDesktop.Core.Platform;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Controls;

/// <summary>
/// A row of the file list: one per item id while the folder is shown, so a refresh changes it in place (<see cref="Update"/>) – the selection, the focus and the
/// scroll position stay. <see cref="IsCut"/>: cut with Strg/⌘+X (shown faded until it is pasted).
/// </summary>
public sealed class FileRow(DriveItem item, LocalState local)
{
    public long Id => Item.Id;

    public DriveItem Item { get; private set; } = item;

    public LocalState Local { get; private set; } = local;

    public bool IsFolder => Item.Kind == DriveItemKind.Folder;

    public bool IsCut { get; private set; }

    /// <summary>The item or its state changed (the view of the row shows it again).</summary>
    public event EventHandler? Changed;

    /// <summary>The item as the server has it now; answers whether anything changed.</summary>
    public bool Update(DriveItem item, LocalState local)
    {
        if (Equals(item, Item) && Equals(local, Local))
        {
            return false;
        }

        (Item, Local) = (item, local);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void SetCut(bool cut)
    {
        if (cut != IsCut)
        {
            IsCut = cut;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>
/// The list of "Dateien" (the look of <see cref="DataTable"/>: a header, the rows as cards): <b>virtualized</b> (a <see cref="VirtualizingStackPanel"/> realizes only
/// the rows in view, their views are recycled), no pages, rows kept by id (<see cref="SetRows"/> changes the list in place), the headers Name, Geändert and Größe
/// sort (a second click turns the direction), a thin progress line under the header while a folder is fetched, the empty folder with a drop hint, the highlight of a
/// drop target (a folder row) and the frame with the words of a drop over the whole list, and the name of a row edited in place (F2).
/// <para>
/// <see cref="Density"/>: <see cref="ListDensity.Compact"/> = flat rows of 32 px with hairlines between them (hover, selection and the drop target as in the cards),
/// <see cref="ListDensity.Normal"/> = the cards of <c>MatCardRow</c>. The wheel scrolls as many rows per notch as the system says (<see cref="WheelSettings"/>, the
/// Explorer's 3 by default), a notch eased over a few frames, a touchpad's fine steps at once and in proportion.
/// </para>
/// </summary>
public sealed class FileList : Grid
{
    /// <summary>The height of a compact row (the frame; the hairline lies inside it).</summary>
    public const double CompactRowHeight = 32;

    /// <summary>How long a notch of the wheel glides.</summary>
    private static readonly TimeSpan GlideTime = TimeSpan.FromMilliseconds(140);

    private readonly ListBox _list = new();
    private readonly AvaloniaList<FileRow> _rows = [];
    private readonly Grid _header = new();
    private readonly ProgressBar _loading = new() { IsIndeterminate = true, Height = 3, MinHeight = 3, VerticalAlignment = VerticalAlignment.Top, Opacity = 0 };
    private readonly StackPanel _empty = new() { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsVisible = false, MaxWidth = 460 };
    private readonly MatIcon _emptyIcon = new() { Icon = "upload", Size = 34, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _emptyText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly Border _dropFrame = new() { BorderThickness = new Thickness(2), IsHitTestVisible = false, IsVisible = false };
    private readonly Border _dropPill = new() { IsHitTestVisible = false, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 18), Padding = new Thickness(14, 8) };
    private readonly MatIcon _dropIcon = new() { Size = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _dropText = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeight.SemiBold };
    private readonly Dictionary<FileSortColumn, MatIcon> _sortIcons = [];
    private bool _showPresence;
    private bool _showLocation;
    private FileSort _sort = FileSort.ByName;
    private FileRow? _dropTarget;
    private bool _refilling;
    private ListDensity _density = ListDensity.Compact;
    private readonly System.Diagnostics.Stopwatch _glideClock = new();
    private bool _gliding;
    private bool _frameRequested;
    private double _glideFrom;
    private double _glideTo;
    private double _glideLast;

    public FileList(string name)
    {
        RowDefinitions = new RowDefinitions("Auto,3,*");
        _header.Margin = new Thickness(MatTokens.Size.Space4 - 1, 0, MatTokens.Size.Space4 - 1, 3);
        Children.Add(_header);
        _loading.Themed("MatProgress");
        _loading.Height = 3;
        _loading.MinHeight = 3;
        AutomationProperties.SetName(_loading, T("Lädt", "Loading"));
        SetRow(_loading, 1);
        Children.Add(_loading);

        _list.Theme = Ui.Theme("MatList");
        _list.ItemContainerTheme = RowTheme(_density);
        _list.SelectionMode = SelectionMode.Multiple;
        _list.IsTextSearchEnabled = false; // the page's type-ahead (by name) instead of the ListBox's (by ToString)
        _list.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        _list.ItemTemplate = new FuncDataTemplate<FileRow>((_, _) => new FileRowView(this), supportsRecycling: true);
        _list.ItemsSource = _rows;
        _list.Margin = new Thickness(0, 3, 0, 0);
        AutomationProperties.SetName(_list, name);
        _list.SelectionChanged += (_, _) =>
        {
            if (!_refilling)
            {
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        };
        _list.AddHandler(KeyDownEvent, (_, e) =>
        {
            // ListBox handles Enter itself: listen to handled events too (not while a name is edited)
            if (e.Key == Key.Enter && e.Source is not TextBox && _list.SelectedItem is FileRow row)
            {
                e.Handled = true;
                RowActivated?.Invoke(this, row);
            }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _list.AddHandler(PointerWheelChangedEvent, OnWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SetRow(_list, 2);
        Children.Add(_list);

        _emptyIcon.Use(MatIcon.ForegroundProperty, "Mat.TextFaint");
        _emptyText.Themed("MatText.Muted");
        _empty.Children.Add(_emptyIcon);
        _empty.Children.Add(_emptyText);
        SetRow(_empty, 2);
        Children.Add(_empty);

        _dropFrame.Use(Border.BorderBrushProperty, "Mat.Accent").Use(Border.CornerRadiusProperty, "Mat.RadiusLg");
        SetRow(_dropFrame, 2);
        Children.Add(_dropFrame);
        _dropPill.Use(Border.CornerRadiusProperty, "Mat.RadiusPill");
        _dropPill.Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _dropIcon, _dropText } };
        SetRow(_dropPill, 2);
        Children.Add(_dropPill);

        // a folder row under a drag: the tint of the accent and its line (a style beats the row's own :selected / :pointerover)
        var target = new Style(x => x.OfType<ListBoxItem>().Class("drop-target").Template().OfType<Border>().Name("Frame"));
        target.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Mat.AccentSoft")));
        target.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("Mat.Accent")));
        Styles.Add(target);
        var targetLine = new Style(x => x.OfType<ListBoxItem>().Class("drop-target").Template().OfType<Border>().Name("Line"));
        targetLine.Setters.Add(new Setter(IsVisibleProperty, false));
        Styles.Add(targetLine);
        BuildHeader();
    }

    /// <summary>The selection changed (not while the list refills itself).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>A row was opened (Enter; a double click is the page's, it comes with the drag gesture).</summary>
    public event EventHandler<FileRow>? RowActivated;

    /// <summary>A header was clicked (the page decides the order and sets <see cref="Sort"/>).</summary>
    public event EventHandler<FileSortColumn>? HeaderClicked;

    /// <summary>The edit of a name in place ended: the row, the text, true = Enter (save), false = Esc / the row left (cancel).</summary>
    public event EventHandler<(FileRow Row, string Text, bool Save)>? RenameEnded;

    public ListBox List => _list;

    /// <summary>The rows in the order shown.</summary>
    public IReadOnlyList<FileRow> Rows => _rows;

    public IReadOnlyList<FileRow> SelectedRows => _list.SelectedItems?.OfType<FileRow>().ToList() ?? [];

    /// <summary>The header buttons by column (tests click them).</summary>
    public IReadOnlyDictionary<FileSortColumn, Button> HeaderButtons { get; private set; } = new Dictionary<FileSortColumn, Button>();

    /// <summary>How many row containers exist (the virtualization keeps this to the rows in view and a few around them).</summary>
    public int RealizedCount => _list.GetRealizedContainers().Count();

    /// <summary>The column "Hier" (the folder modes).</summary>
    public bool ShowPresence
    {
        get => _showPresence;
        set
        {
            if (value != _showPresence)
            {
                _showPresence = value;
                BuildHeader();
                RefreshViews();
            }
        }
    }

    /// <summary>A second line under each name with where it lies (search, Zuletzt, Mit Stern, Papierkorb).</summary>
    public bool ShowLocation
    {
        get => _showLocation;
        set
        {
            if (value != _showLocation)
            {
                _showLocation = value;
                RefreshViews();
            }
        }
    }

    /// <summary>Compact rows (flat, 32 px, hairlines) or the cards (Einstellungen › Allgemein › Dichte); the selection and the scroll position stay.</summary>
    public ListDensity Density
    {
        get => _density;
        set
        {
            if (value == _density)
            {
                return;
            }

            _density = value;
            EndRename();
            StopGlide();
            var selected = SelectedRows;
            var offset = Offset;
            _refilling = true;
            try
            {
                // the containers take the new theme when they are made again
                _list.ItemContainerTheme = RowTheme(value);
                _list.ItemsSource = null;
                _list.ItemsSource = _rows;
                foreach (var row in selected)
                {
                    _list.SelectedItems?.Add(row);
                }
            }
            finally
            {
                _refilling = false;
            }

            Offset = offset;
        }
    }

    /// <summary>How far one row is from the next (its height and the gap of a card), measured on a row in view.</summary>
    public double RowPitch
    {
        get
        {
            if (_list.GetRealizedContainers().FirstOrDefault(c => c.Bounds.Height > 0) is { } container)
            {
                return container.Bounds.Height + container.Margin.Top + container.Margin.Bottom;
            }

            return _density == ListDensity.Compact ? CompactRowHeight : 49;
        }
    }

    /// <summary>A notch of the wheel is still gliding (tests wait for it).</summary>
    public bool IsGliding => _gliding;

    /// <summary>The order shown by the arrows of the headers (the page sorts the rows).</summary>
    public FileSort Sort
    {
        get => _sort;
        set
        {
            _sort = value;
            foreach (var (column, icon) in _sortIcons)
            {
                icon.IsVisible = !value.ServerOrder && value.Column == column;
                icon.Icon = value.Descending ? "sort-desc" : "sort-asc";
            }
        }
    }

    /// <summary>The thin line under the header: a folder is being fetched (what is shown stays).</summary>
    public bool IsLoading
    {
        get => _loading.Opacity > 0;
        set => _loading.Opacity = value ? 1 : 0;
    }

    /// <summary>The text while there are no rows (an empty folder, nothing found, "Lädt …").</summary>
    public string EmptyText
    {
        get => _emptyText.Text ?? "";
        set
        {
            _emptyText.Text = value;
            UpdateEmpty();
        }
    }

    /// <summary>The icon above the empty text ("upload" for an empty folder – drop files here –, none while loading).</summary>
    public string? EmptyIcon
    {
        get => _emptyIcon.IsVisible ? _emptyIcon.Icon : null;
        set
        {
            _emptyIcon.IsVisible = value is not null;
            if (value is not null)
            {
                _emptyIcon.Icon = value;
            }
        }
    }

    /// <summary>The text of the drop shown over the list (tests), or null.</summary>
    public string? DropText => _dropPill.IsVisible ? _dropText.Text : null;

    /// <summary>The folder row highlighted as the target of a drag, or null.</summary>
    public FileRow? DropTarget => _dropTarget;

    /// <summary>
    /// Shows <paramref name="ordered"/> in place: rows that stay keep their container, selection and focus; new rows are inserted, gone ones removed; another order
    /// (a click on a header) fills the list again with the same row objects (the selection and the scroll position are restored).
    /// </summary>
    public void SetRows(IReadOnlyList<FileRow> ordered)
    {
        var wanted = new HashSet<FileRow>(ordered);
        var selected = SelectedRows;
        var gone = _rows.Count(r => !wanted.Contains(r));
        var kept = _rows.Where(wanted.Contains).ToList();
        var keptSet = new HashSet<FileRow>(kept);
        var sameOrder = kept.SequenceEqual(ordered.Where(keptSet.Contains));
        _refilling = true;
        try
        {
            if (sameOrder && gone <= 200 && ordered.Count - kept.Count <= 200)
            {
                for (var index = _rows.Count - 1; index >= 0; index--)
                {
                    if (!wanted.Contains(_rows[index]))
                    {
                        _rows.RemoveAt(index);
                    }
                }

                for (var index = 0; index < ordered.Count; index++)
                {
                    if (index >= _rows.Count || !ReferenceEquals(_rows[index], ordered[index]))
                    {
                        _rows.Insert(index, ordered[index]);
                    }
                }
            }
            else
            {
                var offset = Offset;
                _rows.Clear();
                _rows.AddRange(ordered);
                if (kept.Count > 0)
                {
                    Offset = offset;
                }
            }

            var keep = selected.Where(wanted.Contains).ToList();
            if (!keep.SequenceEqual(SelectedRows))
            {
                _list.SelectedItems?.Clear();
                foreach (var row in keep)
                {
                    _list.SelectedItems?.Add(row);
                }
            }
        }
        finally
        {
            _refilling = false;
        }

        UpdateEmpty();
        if (!selected.SequenceEqual(SelectedRows))
        {
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Selects these rows (the first one scrolled into view).</summary>
    public void Select(IReadOnlyList<FileRow> rows)
    {
        _refilling = true;
        try
        {
            _list.SelectedItems?.Clear();
            foreach (var row in rows.Where(_rows.Contains))
            {
                _list.SelectedItems?.Add(row);
            }
        }
        finally
        {
            _refilling = false;
        }

        if (rows.FirstOrDefault(_rows.Contains) is { } first)
        {
            _list.ScrollIntoView(first);
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll() => Select(_rows.ToList());

    /// <summary>The scroll position of the list.</summary>
    public Vector Offset
    {
        get => Scroller?.Offset ?? default;
        set
        {
            StopGlide();

            // new rows: the extent is known after the next layout – set it now and once more after that layout (else it would be cut to the old extent)
            if (Scroller is { } scroller)
            {
                scroller.Offset = value;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (Scroller is { } later && later.Offset != value)
                {
                    later.Offset = value;
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private ScrollViewer? Scroller => _list.FindDescendantOfType<ScrollViewer>();

    /// <summary>The container of a row when it is realized (in view), else null.</summary>
    public ListBoxItem? ContainerOf(FileRow row) => _list.ContainerFromItem(row) as ListBoxItem;

    /// <summary>The row under a visual of the list (a drag over it, a right click), or null.</summary>
    public static FileRow? RowOf(object? source) =>
        source is Visual visual && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: FileRow row } ? row : null;

    /// <summary>Highlights a folder row as the target of a drag (null: none).</summary>
    public void HighlightRow(FileRow? row)
    {
        if (ReferenceEquals(row, _dropTarget))
        {
            return;
        }

        if (_dropTarget is not null && ContainerOf(_dropTarget) is { } previous)
        {
            previous.Classes.Set("drop-target", false);
        }

        _dropTarget = row;
        if (row is not null && ContainerOf(row) is { } container)
        {
            container.Classes.Set("drop-target", true);
        }
    }

    /// <summary>
    /// The words of a drag over the list in a pill at its bottom ("Hier ablegen: in „Projekte“ hochladen"); <paramref name="frame"/> = the whole list is the target
    /// (the accent's line around it); <paramref name="invalid"/> = the target refuses (the danger colours). Null hides it.
    /// </summary>
    public void ShowDrop(string? text, bool frame = false, bool invalid = false, string icon = "upload")
    {
        _dropPill.IsVisible = text is not null;
        _dropFrame.IsVisible = text is not null && frame && !invalid;
        if (text is null)
        {
            return;
        }

        _dropText.Text = text;
        _dropIcon.Icon = invalid ? "x-circle" : icon;
        _dropPill.Use(Border.BackgroundProperty, invalid ? "Mat.DangerBg" : "Mat.Accent");
        _dropText.Use(TextBlock.ForegroundProperty, invalid ? "Mat.DangerText" : "Mat.Surface");
        _dropIcon.Use(MatIcon.ForegroundProperty, invalid ? "Mat.DangerText" : "Mat.Surface");
    }

    // ---- the wheel ----

    /// <summary>
    /// The wheel: a notch (a whole step of the wheel) scrolls <see cref="WheelSettings.ScrollLines"/> rows and glides there in <see cref="GlideTime"/> (notches in a
    /// row add up); a fine step of a touchpad or a high-resolution wheel (a fraction) scrolls at once and in proportion – on Windows by the same measure (as the
    /// Explorer does), on macOS as Avalonia gives it (the trackpad's own pixels). Shift (sideways) and a list that fits are left to the scroll viewer.
    /// </summary>
    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Scroller is not { } scroller || e.Delta.Y == 0 || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        var notch = Math.Abs(e.Delta.Y) >= 0.999 && Math.Abs(e.Delta.Y - Math.Round(e.Delta.Y)) < 0.001;
        if (max <= 0 || (!notch && !OperatingSystem.IsWindows()))
        {
            return;
        }

        e.Handled = true;
        var lines = WheelSettings.ScrollLines();
        var step = lines == WheelSettings.PageScroll ? Math.Max(RowPitch, scroller.Viewport.Height - RowPitch) : lines * RowPitch;
        var from = _gliding ? _glideTo : scroller.Offset.Y;
        var to = Math.Clamp(from - e.Delta.Y * step, 0, max);
        if (!notch)
        {
            StopGlide();
            scroller.Offset = new Vector(scroller.Offset.X, to);
            return;
        }

        _glideFrom = _glideLast = scroller.Offset.Y;
        _glideTo = to;
        _glideClock.Restart();
        _gliding = true;
        NextFrame();
    }

    /// <summary>The glide moves once a frame (the window's animation frame: in step with the screen).</summary>
    private void NextFrame()
    {
        if (_frameRequested)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            // not in a window: there at once
            if (Scroller is { } scroller)
            {
                scroller.Offset = new Vector(scroller.Offset.X, _glideTo);
            }

            StopGlide();
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(_ =>
        {
            _frameRequested = false;
            if (_gliding)
            {
                GlideStep();
            }

            if (_gliding)
            {
                NextFrame();
            }
        });
    }

    private void GlideStep()
    {
        if (Scroller is not { } scroller || Math.Abs(scroller.Offset.Y - _glideLast) > 1)
        {
            // gone, or moved by something else meanwhile (the scroll bar, a key): that wins
            StopGlide();
            return;
        }

        var progress = Math.Min(1, _glideClock.Elapsed.TotalMilliseconds / GlideTime.TotalMilliseconds);
        var eased = 1 - Math.Pow(1 - progress, 3);
        _glideLast = _glideFrom + (_glideTo - _glideFrom) * eased;
        scroller.Offset = new Vector(scroller.Offset.X, _glideLast);
        _glideLast = scroller.Offset.Y;
        if (progress >= 1)
        {
            StopGlide();
        }
    }

    private void StopGlide()
    {
        _gliding = false;
        _glideClock.Reset();
    }

    // ---- the look of a row ----

    private static ControlTheme? _cardRow;
    private static ControlTheme? _compactRow;

    private static ControlTheme RowTheme(ListDensity density) => density == ListDensity.Compact
        ? _compactRow ??= CompactRowTheme()
        : _cardRow ??= Ui.Theme("MatCardRow");

    /// <summary>
    /// A compact row: MatCardRow's states (a step darker under the pointer, the tint of the accent with its line all around when chosen, the ring's colour with the
    /// keyboard focus) on a flat row of <see cref="CompactRowHeight"/> without a gap, its frame in the colour of the surface and a hairline at its foot (hidden while
    /// the row is under the pointer, chosen or a drop target). Only MatDesktop's tokens.
    /// </summary>
    private static ControlTheme CompactRowTheme()
    {
        var theme = new ControlTheme(typeof(ListBoxItem)) { BasedOn = Ui.Theme("MatCardRow") };
        theme.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("Mat.Surface")));
        theme.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new DynamicResourceExtension("Mat.Radius")));
        theme.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(MatTokens.Size.Space4 - 2, 0)));
        theme.Setters.Add(new Setter(MarginProperty, new Thickness(0)));
        theme.Setters.Add(new Setter(MinHeightProperty, CompactRowHeight));
        theme.Setters.Add(new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<ListBoxItem>((item, scope) =>
        {
            var presenter = new ContentPresenter
            {
                Name = "PART_ContentPresenter",
                VerticalAlignment = VerticalAlignment.Center,
                [~ContentPresenter.ContentProperty] = new TemplateBinding(ContentControl.ContentProperty),
                [~ContentPresenter.ContentTemplateProperty] = new TemplateBinding(ContentControl.ContentTemplateProperty),
                [~ContentPresenter.ForegroundProperty] = new TemplateBinding(TemplatedControl.ForegroundProperty),
                [~ContentPresenter.HorizontalContentAlignmentProperty] = new TemplateBinding(ContentControl.HorizontalContentAlignmentProperty),
            }.RegisterInNameScope(scope);
            var frame = new Border
            {
                Name = "Frame",
                [~Border.BackgroundProperty] = new TemplateBinding(TemplatedControl.BackgroundProperty),
                [~Border.BorderBrushProperty] = new TemplateBinding(TemplatedControl.BorderBrushProperty),
                [~Border.BorderThicknessProperty] = new TemplateBinding(TemplatedControl.BorderThicknessProperty),
                [~Border.CornerRadiusProperty] = new TemplateBinding(TemplatedControl.CornerRadiusProperty),
                [~Decorator.PaddingProperty] = new TemplateBinding(TemplatedControl.PaddingProperty),
                [~MinHeightProperty] = new TemplateBinding(MinHeightProperty),
                Child = presenter,
            }.RegisterInNameScope(scope);
            var line = new Border { Name = "Line", Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(MatTokens.Size.Space2, 0), IsHitTestVisible = false }
                .Use(Border.BackgroundProperty, "Mat.Border")
                .RegisterInNameScope(scope);
            return new Panel { Children = { frame, line } };
        })));
        foreach (var state in new[] { ":pointerover", ":selected" })
        {
            var hide = new Style(x => x.Nesting().Class(state).Template().OfType<Border>().Name("Line"));
            hide.Setters.Add(new Setter(IsVisibleProperty, false));
            theme.Children.Add(hide);
        }

        return theme;
    }

    // ---- the name edited in place ----

    private FileRowView? _editing;

    /// <summary>The row whose name is edited, or null.</summary>
    public FileRow? EditingRow => _editing?.Row;

    /// <summary>The box of the name edited in place (tests type into it), or null.</summary>
    public TextBox? RenameBox => _editing?.Box;

    /// <summary>The error under the name edited in place, or null.</summary>
    public string? RenameError => _editing?.Error;

    /// <summary>Edits the name of a row in place (F2): the box takes the name with the part before the extension selected. Answers false when the row is not shown.</summary>
    public bool BeginRename(FileRow row)
    {
        EndRename();
        _list.ScrollIntoView(row);
        UpdateLayout();
        if (ContainerOf(row)?.GetVisualDescendants().OfType<FileRowView>().FirstOrDefault() is not { } view)
        {
            return false;
        }

        _editing = view;
        view.StartEdit();
        return true;
    }

    /// <summary>An error at the name edited in place (the box stays open).</summary>
    public void ShowRenameError(string message) => _editing?.ShowError(message);

    /// <summary>Ends the edit of a name (without raising <see cref="RenameEnded"/>).</summary>
    public void EndRename()
    {
        var view = _editing;
        _editing = null;
        view?.StopEdit();
    }

    internal void OnEditEnded(FileRowView view, string text, bool save)
    {
        if (!ReferenceEquals(view, _editing) || view.Row is not { } row)
        {
            return;
        }

        if (!save)
        {
            EndRename();
        }

        RenameEnded?.Invoke(this, (row, text, save));
    }

    // ---- layout ----

    /// <summary>The columns: Name, (Hier), Geändert, Von, Größe – the same widths in the header and in every row.</summary>
    internal ColumnDefinitions Columns() =>
        new(_showPresence ? "3*,160,110,110,80" : "3*,0,110,110,80");

    private void BuildHeader()
    {
        _header.Children.Clear();
        _header.ColumnDefinitions = Columns();
        _header.ColumnSpacing = 0;
        _sortIcons.Clear();
        var buttons = new Dictionary<FileSortColumn, Button>();
        Add(0, "Name", FileSortColumn.Name, HorizontalAlignment.Left);
        if (_showPresence)
        {
            Add(1, T("Hier", "Here"), null, HorizontalAlignment.Left);
        }

        Add(2, T("Geändert", "Modified"), FileSortColumn.Modified, HorizontalAlignment.Right);
        Add(3, T("Von", "By"), null, HorizontalAlignment.Left);
        Add(4, T("Größe", "Size"), FileSortColumn.Size, HorizontalAlignment.Right);
        HeaderButtons = buttons;
        Sort = _sort;

        void Add(int column, string text, FileSortColumn? sort, HorizontalAlignment alignment)
        {
            var label = new TextBlock { Text = text, FontSize = MatTokens.Type.FsXs, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted");
            Control cell = label;
            if (sort is { } by)
            {
                var icon = new MatIcon { Size = 12, VerticalAlignment = VerticalAlignment.Center, IsVisible = false }.Use(MatIcon.ForegroundProperty, "Mat.AccentText");
                _sortIcons[by] = icon;
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { label, icon } };
                var button = new Button { Content = content, Padding = new Thickness(0), MinHeight = 0, Height = 22, HorizontalAlignment = alignment, Cursor = new Cursor(StandardCursorType.Hand) }
                    .Themed("MatButton.Ghost");
                AutomationProperties.SetName(button, F("Sortieren nach {0}", "Sort by {0}", text));
                ToolTip.SetTip(button, F("Nach {0} sortieren", "Sort by {0}", text));
                button.Click += (_, _) => HeaderClicked?.Invoke(this, by);
                buttons[by] = button;
                cell = button;
            }
            else
            {
                label.HorizontalAlignment = alignment;
                label.Height = 22;
                label.Padding = new Thickness(0, 4, 0, 0);
            }

            // the cells of the rows stand 14 px apart: the header keeps the same gaps inside its columns
            cell.Margin = new Thickness(column == 0 ? 0 : 7, 0, column == 4 ? 0 : 7, 0);
            Grid.SetColumn(cell, column);
            _header.Children.Add(cell);
        }
    }

    private void RefreshViews()
    {
        foreach (var view in _list.GetRealizedContainers().SelectMany(c => c.GetVisualDescendants().OfType<FileRowView>()))
        {
            view.Bind();
        }
    }

    private void UpdateEmpty() => _empty.IsVisible = _rows.Count == 0 && _emptyText.Text is { Length: > 0 };
}

/// <summary>
/// The view of one row of <see cref="FileList"/>, recycled for other rows while scrolling (it follows its <see cref="StyledElement.DataContext"/> and the row's
/// <see cref="FileRow.Changed"/>): icon by type, name (or the box of the name edited in place with its error), star, where it lies, "Hier", Geändert, Von, Größe.
/// </summary>
internal sealed class FileRowView : Grid
{
    private readonly FileList _owner;
    private readonly MatIcon _icon = new() { Size = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly MatIcon _star = new() { Icon = "star", Size = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _where = new() { FontSize = MatTokens.Type.FsXs, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(24, 0, 0, 0) };
    private readonly TextBox _box = new() { MinHeight = 0, Padding = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly TextBlock _error = new() { FontSize = MatTokens.Type.FsXs, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 2, 0, 0), IsVisible = false };
    private readonly StackPanel _presence = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
    private readonly MatIcon _presenceIcon = new() { Size = 14, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _presenceText = new() { FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _modified = Cell(HorizontalAlignment.Right);
    private readonly TextBlock _by = Cell(HorizontalAlignment.Left);
    private readonly TextBlock _size = Cell(HorizontalAlignment.Right);
    private FileRow? _row;
    private bool _presenceShown;

    public FileRowView(FileList owner)
    {
        _owner = owner;
        ColumnDefinitions = owner.Columns();
        ColumnSpacing = 0;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        top.Children.Add(_icon);
        SetColumn(_name, 1);
        top.Children.Add(_name);
        SetColumn(_box, 1);
        top.Children.Add(_box);
        _star.Use(MatIcon.ForegroundProperty, "Mat.Warning");
        ToolTip.SetTip(_star, T("Mit Stern", "Starred"));
        SetColumn(_star, 2);
        top.Children.Add(_star);
        _where.Themed("MatText.Muted");
        _error.Use(TextBlock.ForegroundProperty, "Mat.DangerText");
        var name = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0), Children = { top, _where, _error } };
        Children.Add(name);
        _presence.Children.Add(_presenceIcon);
        _presence.Children.Add(_presenceText);
        _presence.Margin = new Thickness(7, 0);
        SetColumn(_presence, 1);
        Children.Add(_presence);
        Place(_modified, 2);
        Place(_by, 3);
        Place(_size, 4);
        _size.Margin = new Thickness(7, 0, 0, 0);
        _box.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Escape)
            {
                e.Handled = true;
                _owner.OnEditEnded(this, _box.Text ?? "", e.Key == Key.Enter);
            }
        };
        _box.LostFocus += (_, _) =>
        {
            if (_box.IsVisible)
            {
                // clicking elsewhere saves a changed name (as Explorer and Finder do), an unchanged one just ends the edit
                var text = _box.Text ?? "";
                _owner.OnEditEnded(this, text, save: _row is not null && !string.Equals(text.Trim(), _row.Item.Name, StringComparison.Ordinal));
            }
        };
        DataContextChanged += (_, _) => Attach(DataContext as FileRow);
    }

    public FileRow? Row => _row;

    public TextBox Box => _box;

    public string? Error => _error.IsVisible ? _error.Text : null;

    private void Attach(FileRow? row)
    {
        if (ReferenceEquals(row, _row))
        {
            return;
        }

        if (_row is not null)
        {
            _row.Changed -= OnRowChanged;
            if (_box.IsVisible)
            {
                _owner.OnEditEnded(this, _box.Text ?? "", save: false); // recycled for another row: the edit ends
            }
        }

        _row = row;
        if (row is not null)
        {
            row.Changed += OnRowChanged;
        }

        Bind();
    }

    private void OnRowChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Bind);

    /// <summary>Shows the row (again): after a change of the row, of the column "Hier" or of the second line.</summary>
    public void Bind()
    {
        if (_owner.ShowPresence != _presenceShown)
        {
            _presenceShown = _owner.ShowPresence;
            ColumnDefinitions = _owner.Columns();
        }

        if (_row is not { } row)
        {
            return;
        }

        var item = row.Item;
        var folder = item.Kind == DriveItemKind.Folder;
        _icon.Icon = Texts.FileIcon(item.Name, folder);
        _icon.Use(MatIcon.ForegroundProperty, folder ? "Mat.AccentText" : "Mat.TextMuted");
        _name.Text = item.Name;
        _name.FontWeight = folder ? FontWeight.SemiBold : FontWeight.Normal;
        ToolTip.SetTip(_name, item.Name.Length > 40 ? item.Name : null);
        _star.IsVisible = item.IsStarred;
        _where.IsVisible = _owner.ShowLocation;
        _where.Text = _owner.ShowLocation ? (item.IsTrashed ? F("war in {0}", "was in {0}", Location(item)) : $"in {Location(item)}") : "";
        Opacity = row.IsCut ? 0.5 : 1;

        _presence.IsVisible = _presenceShown && row.Local.Presence != LocalPresence.NotHere;
        if (_presence.IsVisible)
        {
            _presenceIcon.Icon = Texts.PresenceIcon(row.Local.Presence);
            _presenceIcon.Use(MatIcon.ForegroundProperty, Texts.PresenceToken(row.Local.Presence));
            _presenceText.Text = Texts.PresenceWord(row.Local.Presence);
        }

        _modified.Text = Ui.FormatTime(item.TrashedAt ?? item.ModifiedAt);
        _by.Text = ByWhom(item);
        _size.Text = folder ? "–" : Ui.FormatSize(item.Size);
    }

    public void StartEdit()
    {
        if (_row is null)
        {
            return;
        }

        _box.Text = _row.Item.Name;
        _error.IsVisible = false;
        _name.IsVisible = false;
        _box.IsVisible = true;
        _box.Focus();
        var extension = _row.IsFolder ? "" : Path.GetExtension(_row.Item.Name);
        _box.SelectionStart = 0;
        _box.SelectionEnd = extension.Length > 0 && extension.Length < _row.Item.Name.Length ? _row.Item.Name.Length - extension.Length : _row.Item.Name.Length;
    }

    public void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
        _box.Focus();
    }

    public void StopEdit()
    {
        _box.IsVisible = false;
        _error.IsVisible = false;
        _name.IsVisible = true;
    }

    private static string Location(DriveItem item) => item.Location is { Length: > 1 } location ? T("Meine Ablage", "My Drive") + location : T("Meine Ablage", "My Drive");

    private static string ByWhom(DriveItem item) => item.ModifiedBy switch
    {
        null or "" => "–",
        "Web" => "Browser",
        var by => by,
    };

    private static TextBlock Cell(HorizontalAlignment alignment) =>
        new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = alignment, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0) }.Themed("MatText.Muted");

    private void Place(Control cell, int column)
    {
        SetColumn(cell, column);
        Children.Add(cell);
    }
}
