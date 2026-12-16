using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;

namespace MatDriveDesktop.Controls;

/// <summary>
/// The toolbar above every list (UI rule: always above it): the search, a filter and the sort order – and room for a page's own switches
/// (<see cref="AddExtra"/>). <see cref="Changed"/> tells the page to show the list again. Several on one page work: nothing is static.
/// <para>
/// <c>oneLine</c> ("Dateien"): everything stays on one line – the search gives way (down to <see cref="SearchMinWidth"/>) before anything wraps; else the parts wrap
/// onto a second line when the page is narrow.
/// </para>
/// </summary>
public sealed class ListToolbar : WrapPanel
{
    /// <summary>The search at its widest.</summary>
    public const double SearchWidth = 260;

    /// <summary>The narrowest the search gets on one line.</summary>
    public const double SearchMinWidth = 140;

    private readonly TextBox _search;
    private readonly ComboBox? _filter;
    private readonly ComboBox? _sort;
    private readonly bool _oneLine;

    public ListToolbar(string searchWatermark, IReadOnlyList<string>? filters = null, IReadOnlyList<string>? sorts = null, bool oneLine = false)
    {
        _oneLine = oneLine;
        Orientation = Orientation.Horizontal;
        Margin = new Thickness(0, 0, 0, 12);
        _search = new TextBox { Width = SearchWidth, Watermark = searchWatermark, Theme = Ui.Theme("MatSearchBox") };
        if (oneLine)
        {
            _search.Width = double.NaN;
            _search.MinWidth = SearchMinWidth;
            _search.MaxWidth = SearchWidth;
        }

        AutomationProperties.SetName(_search, searchWatermark);
        _search.TextChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        Add(_search);
        if (filters is { Count: > 0 })
        {
            _filter = new ComboBox { MinWidth = 170, ItemsSource = filters, SelectedIndex = 0 };
            AutomationProperties.SetName(_filter, "Filter");
            ToolTip.SetTip(_filter, "Filter");
            _filter.SelectionChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            Add(_filter);
        }

        if (sorts is { Count: > 0 })
        {
            _sort = new ComboBox { MinWidth = 180, ItemsSource = sorts, SelectedIndex = 0 };
            AutomationProperties.SetName(_sort, T("Sortierung", "Sort order"));
            ToolTip.SetTip(_sort, T("Sortierung", "Sort order"));
            _sort.SelectionChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            Add(_sort);
        }
    }

    /// <summary>Search, filter or sort changed.</summary>
    public event EventHandler? Changed;

    public TextBox Search => _search;

    public ComboBox? Filter => _filter;

    public ComboBox? Sort => _sort;

    public string SearchText => (_search.Text ?? "").Trim();

    public int FilterIndex
    {
        get => Math.Max(0, _filter?.SelectedIndex ?? 0);
        set
        {
            if (_filter is not null)
            {
                _filter.SelectedIndex = value;
            }
        }
    }

    public int SortIndex
    {
        get => Math.Max(0, _sort?.SelectedIndex ?? 0);
        set
        {
            if (_sort is not null)
            {
                _sort.SelectedIndex = value;
            }
        }
    }

    /// <summary>True when the text contains the search (any of <paramref name="values"/>, ignoring case).</summary>
    public bool Matches(params string?[] values)
    {
        var search = SearchText;
        return search.Length == 0 || values.Any(value => value?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true);
    }

    /// <summary>A switch or button of the page's own (a toggle "Nach Stack gruppieren", a refresh button).</summary>
    public void AddExtra(Control control)
    {
        Add(control);
        control.VerticalAlignment = VerticalAlignment.Center;
    }

    /// <summary>Raises <see cref="Changed"/> (a page's extra switch changed).</summary>
    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!_oneLine)
        {
            return base.MeasureOverride(availableSize);
        }

        // the others at their size, the search takes what is left (between its least and its most)
        double others = 0, height = 0;
        foreach (var child in Children.Where(c => c.IsVisible && !ReferenceEquals(c, _search)))
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            others += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        _search.Measure(new Size(SearchSlot(availableSize.Width, others), availableSize.Height));
        height = Math.Max(height, _search.DesiredSize.Height);
        return new Size(_search.DesiredSize.Width + others, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!_oneLine)
        {
            return base.ArrangeOverride(finalSize);
        }

        var others = Children.Where(c => c.IsVisible && !ReferenceEquals(c, _search)).Sum(c => c.DesiredSize.Width);
        var x = 0.0;
        foreach (var child in Children.Where(c => c.IsVisible))
        {
            var width = ReferenceEquals(child, _search) ? SearchSlot(finalSize.Width, others) : child.DesiredSize.Width;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        return finalSize;
    }

    /// <summary>The room of the search with its margin on one line.</summary>
    private double SearchSlot(double available, double others)
    {
        var margin = _search.Margin.Left + _search.Margin.Right;
        var room = double.IsInfinity(available) ? SearchWidth : available - others - margin;
        return Math.Clamp(room, SearchMinWidth, SearchWidth) + margin;
    }

    private void Add(Control control)
    {
        control.Margin = new Thickness(0, 0, 10, 6);
        Children.Add(control);
    }
}
