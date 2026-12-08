using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit.Markdown;

/// <summary>
/// The Markdown preview's table look for callers that bring their own cell content (the A2UI Text component): the same cell
/// borders, header fill, zebra rows, widths, scrolling sideways and zoom as a table in a rendered Markdown file.
/// </summary>
public static class MarkdownTables
{
    /// <summary>One cell: a border around the contents, filled by its row (the header, then alternating rows).</summary>
    internal static Border Cell(Control contents, bool header, int row)
    {
        if (header) foreach (var text in contents is Panel panel ? panel.Children.OfType<SelectableTextBlock>() : contents is SelectableTextBlock own ? [own] : []) text.FontWeight = FontWeight.SemiBold;
        return new Border
        {
            Child = contents,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4),
            Background = header ? Ui.Elevated : (row % 2 == 0 ? Ui.Surface : Ui.Sidebar),
            MinWidth = 100,
            MaxWidth = 360
        };
    }

    /// <summary>A table of ready cell contents. The first row is the header. A table wider than its space scrolls sideways.</summary>
    /// <param name="rows">The cells by row; a row with fewer cells leaves the rest empty.</param>
    public static Control Create(IReadOnlyList<IReadOnlyList<Control>> rows)
    {
        var grid = new Grid();
        var columns = rows.Select(row => row.Count).DefaultIfEmpty(0).Max();
        for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new(GridLength.Auto));
        for (var row = 0; row < rows.Count; row++)
        {
            grid.RowDefinitions.Add(new(GridLength.Auto));
            for (var column = 0; column < columns; column++)
                Ui.Place(grid, Cell(column < rows[row].Count ? rows[row][column] : new TextBlock(), row == 0, row), row, column);
        }
        return new ZoomableTable(new TableZoomStore(), 0, grid, ScrollBarVisibility.Auto);
    }
}
