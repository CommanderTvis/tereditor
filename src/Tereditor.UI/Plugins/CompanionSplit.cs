using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Terminal;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The arrangement of a tab's body and its companion, shared by terminal and document tabs. Wide, from top to bottom: the
/// companion selector, the notices, then the body beside the companion. Narrow with the companion open: the notices, the body
/// with its own rows, the splitter, the selector, the companion. The selector changes rows but never its parent, so its menus,
/// the keyboard and a pointer capture survive the move. The place is decided while measuring, so crossing the limit is one
/// layout and the body gets its final size at once.
/// </summary>
internal sealed class CompanionSplit : Grid
{
    // The rows of the arrangement: the last two are empty unless the companion is stacked.
    private const int TopRow = 0, NoticesRow = 1, BodyRow = 2, SplitterRow = 3, StackedRow = 4;

    private readonly ContentControl companion = new() { IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly GridSplitter columnSplitter = new() { Width = 1, IsVisible = false, Background = Ui.BorderBrush, ResizeDirection = GridResizeDirection.Columns };
    private readonly GridSplitter rowSplitter = new() { Height = 1, IsVisible = false, Background = Ui.BorderBrush, ResizeDirection = GridResizeDirection.Rows };
    private readonly Grid selector = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto"), VerticalAlignment = VerticalAlignment.Top };
    private readonly Border closeSlot;
    private Control? notices;
    private Grid? body;
    private GridLength companionWidth = new(45.0 / 55, GridUnitType.Star);
    private bool beside, moved;

    public CompanionSplit()
    {
        RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,0");
        ColumnDefinitions = new ColumnDefinitions("*,Auto,0");
        var close = new Button
        {
            Name = "CompanionSelectorClose",
            Content = Ui.Icon("close"),
            Width = 24,
            Height = 24,
            Padding = new Thickness(4),
            Margin = new Thickness(4, 0),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            BorderThickness = default,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(close, "Close companion");
        AutomationProperties.SetName(close, "Close companion");
        CompanionStrip.Above(close);
        close.Click += (_, _) => Frame?.Close();
        // As tall as the selector's row and with its divider, so the two read as one row.
        closeSlot = new Border { IsVisible = false, Height = CompanionStrip.Height, BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = Ui.BorderBrush, Child = close };
        SetColumn(closeSlot, 1);
        selector.Children.Add(Strips);
        selector.Children.Add(closeSlot);
        SetColumnSpan(selector, 3);
        SetRow(columnSplitter, BodyRow);
        SetColumn(columnSplitter, 1);
        SetRow(rowSplitter, SplitterRow);
        SetColumnSpan(rowSplitter, 3);
        SetRow(companion, BodyRow);
        SetColumn(companion, 2);
        Children.AddRange([selector, columnSplitter, rowSplitter, companion]);
        columnSplitter.DragCompleted += (_, _) => WidthChanged?.Invoke(ColumnDefinitions[2].ActualWidth);
        // The second press of a double click lands where the selector was before it moved: it was meant for the selector, not for what is there now.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.ClickCount <= 1) moved = false;
            else if (moved) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Starts the names of the parts: "Terminal" gives TerminalCompanion, TerminalCompanionSplitter, TerminalCompanionStackSplitter and TerminalCompanionStrips.</summary>
    public string Prefix
    {
        set
        {
            companion.Name = value + "Companion";
            columnSplitter.Name = value + "CompanionSplitter";
            rowSplitter.Name = value + "CompanionStackSplitter";
            Strips.Name = value + "CompanionStrips";
        }
    }

    /// <summary>Whether the columns keep the body's and the companion's minimum widths.</summary>
    public bool KeepsColumnMinimums { get; set; }

    /// <summary>What the body offers or reports, full width above it.</summary>
    public Control? Notices
    {
        get => notices;
        set
        {
            if (notices is not null) Children.Remove(notices);
            notices = value;
            if (value is null) return;
            SetRow(value, NoticesRow);
            SetColumnSpan(value, 3);
            Children.Insert(Children.IndexOf(selector) + 1, value);
        }
    }

    /// <summary>The body's box: its first row is the surface, the rows below it (status lines, chips) take their own height and stay with the surface.</summary>
    public Grid? Body
    {
        get => body;
        set
        {
            if (body is not null) Children.Remove(body);
            body = value;
            if (value is null) return;
            SetRow(value, BodyRow);
            Children.Insert(Children.IndexOf(columnSplitter), value);
        }
    }

    /// <summary>Holds the row that stands for the tab's companions; empty when it has none.</summary>
    public StackPanel Strips { get; } = new();

    /// <summary>Whether the open companion is stacked below the body (the view is narrower than <see cref="TerminalView.CompanionStackBelow"/>).</summary>
    public bool Stacked { get; private set; }

    /// <summary>Raised with the column's width in pixels after the user drags the splitter or closes a resized companion.</summary>
    public event Action<double>? WidthChanged;

    /// <summary>
    /// The companion column's width in pixels when it is open or was resized, else null (the first opening takes 45%).
    /// Setting it restores a saved width; it applies at once when the companion is open beside the body.
    /// </summary>
    public double? CompanionWidth
    {
        get => beside && ColumnDefinitions[2].ActualWidth > 0 ? ColumnDefinitions[2].ActualWidth : companionWidth.IsAbsolute ? companionWidth.Value : null;
        set
        {
            if (value is not > 0) return;
            companionWidth = new GridLength(value.Value);
            if (beside) TakeColumns();
        }
    }

    /// <summary>The companion pane beside the body (below it when narrow); null closes it.</summary>
    public Control? Companion
    {
        get => companion.Content as Control;
        set
        {
            // The first opening takes 45%; afterwards the width the user left is restored in pixels.
            if (value is null && companion.IsVisible && beside && ColumnDefinitions[2].ActualWidth is > 0 and var width)
            {
                companionWidth = new GridLength(width);
                WidthChanged?.Invoke(width);
            }
            if (Frame is { } old) old.CloseOfferChanged -= InvalidateMeasure;
            companion.Content = value;
            companion.IsVisible = value is not null;
            if (Frame is { } next) next.CloseOfferChanged += InvalidateMeasure;
            InvalidateMeasure();
        }
    }

    private CompanionPane? Frame => companion.Content as CompanionPane;

    // Every change made here is final after the first call for a size, so the pass it asks for changes nothing.
    protected override Size MeasureOverride(Size availableSize)
    {
        Place(availableSize);
        return base.MeasureOverride(availableSize);
    }

    private void Place(Size available)
    {
        var open = companion.IsVisible;
        var stacked = open && available.Width > 0 && available.Width < TerminalView.CompanionStackBelow;
        PlaceColumns(open && !stacked, available.Width);
        if (stacked != Stacked)
        {
            Stacked = stacked;
            moved = true;
            SetRow(selector, stacked ? StackedRow : TopRow);
            SetRow(companion, stacked ? StackedRow : BodyRow);
            SetColumn(companion, stacked ? 0 : 2);
            SetColumnSpan(companion, stacked ? 3 : 1);
            RowDefinitions[BodyRow].Height = new GridLength(stacked ? 3 : 1, GridUnitType.Star);
            RowDefinitions[StackedRow].Height = stacked ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        }
        columnSplitter.IsVisible = beside;
        rowSplitter.IsVisible = stacked;
        // The selector sits directly on the pane only when stacked: then it has the ×, unless the content draws its own.
        var hosts = stacked && Strips.Children.Count > 0;
        if (Frame is { } frame) frame.CloseIsOutside = hosts;
        closeSlot.IsVisible = hosts && Frame is { OffersClose: true };
        if (!stacked)
        {
            companion.Margin = default;
            RowDefinitions[BodyRow].MinHeight = RowDefinitions[StackedRow].MinHeight = 0;
            return;
        }

        // The selector and the companion share the last row, so the splitter resizes the body's box against the companion's.
        var row = new Size(available.Width, double.PositiveInfinity);
        selector.Measure(row);
        var above = selector.DesiredSize.Height;
        companion.Margin = new Thickness(0, above, 0, 0);
        // The minimums are the surface's and the pane's own; the rows around them come on top. In a tab too short for all, the pane gives way first.
        rowSplitter.Measure(row);
        var room = available.Height - rowSplitter.DesiredSize.Height;
        if (notices is not null) { notices.Measure(row); room -= notices.DesiredSize.Height; }
        var bodyLeast = Math.Max(TerminalView.StackedSurfaceMinHeight, double.IsInfinity(room) ? 0 : available.Height * (1 - TerminalView.CompanionStackMaxShare)) + RowsUnderSurface(row);
        var paneLeast = Math.Max(above, Math.Min(above + TerminalView.StackedCompanionMinHeight, room - bodyLeast));
        RowDefinitions[BodyRow].MinHeight = Math.Clamp(room - paneLeast, 0, bodyLeast);
        RowDefinitions[StackedRow].MinHeight = paneLeast;
    }

    private void PlaceColumns(bool value, double width)
    {
        if (value != beside)
        {
            if (beside && ColumnDefinitions[2].ActualWidth is > 0 and var last) companionWidth = new GridLength(last);
            beside = value;
            TakeColumns();
        }
        if (!KeepsColumnMinimums) return;
        // One clamp for every path (drag, restored width, resize, zoom): the body keeps its minimum, the companion yields.
        var bounded = beside && width > 0 && !double.IsInfinity(width);
        ColumnDefinitions[0].MinWidth = bounded ? Math.Min(Math.Max(TerminalView.SurfaceMinWidth, TerminalView.SurfaceMinShare * width), width) : 0;
        ColumnDefinitions[2].MinWidth = beside ? TerminalView.CompanionMinWidth : 0;
        ColumnDefinitions[2].MaxWidth = bounded ? TerminalView.CompanionMaxWidth(width) : double.PositiveInfinity;
    }

    // A splitter drag rescales both star columns; the body's is reset to 1* so it owns the rest.
    private void TakeColumns()
    {
        ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        ColumnDefinitions[2].Width = beside ? companionWidth : new GridLength(0);
    }

    private double RowsUnderSurface(Size row)
    {
        if (body is null) return 0;
        var heights = new double[body.RowDefinitions.Count];
        foreach (var child in body.Children)
        {
            if (GetRow(child) is not (> 0 and var at)) continue;
            child.Measure(row);
            heights[at] = Math.Max(heights[at], child.DesiredSize.Height);
        }
        return heights.Sum();
    }
}