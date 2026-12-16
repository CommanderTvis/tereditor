using Avalonia;
using Avalonia.Controls;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The chips of the composer footer as one flowing strip. Each visible child is one chip. The first row starts <see cref="FirstRowStart"/>
/// from the left (beside the "+" and pie group) and is at least <see cref="FirstRowMinHeight"/> tall; the next rows start at the left edge.
/// A chip that does not fit the rest of its row starts the next one, so a chip is never squeezed or clipped; one wider than the whole strip
/// is measured at the strip width and shortens itself. Unbounded, it is one row and its width is the chips' own.
/// </summary>
internal sealed class ChatChipFlow : WrapPanel
{
    public static readonly StyledProperty<double> FirstRowStartProperty = AvaloniaProperty.Register<ChatChipFlow, double>(nameof(FirstRowStart));
    public static readonly StyledProperty<double> FirstRowMinHeightProperty = AvaloniaProperty.Register<ChatChipFlow, double>(nameof(FirstRowMinHeight));

    static ChatChipFlow() => AffectsMeasure<ChatChipFlow>(FirstRowStartProperty, FirstRowMinHeightProperty);

    public double FirstRowStart { get => GetValue(FirstRowStartProperty); set => SetValue(FirstRowStartProperty, value); }
    public double FirstRowMinHeight { get => GetValue(FirstRowMinHeightProperty); set => SetValue(FirstRowMinHeightProperty, value); }

    /// <summary>Chips that sit on the first row, beside the group.</summary>
    internal int FirstRowCount { get; private set; }

    /// <summary>How many rows the chips take (at least one).</summary>
    internal int Rows { get; private set; } = 1;

    /// <summary>The height of the first row, which the "+" and pie group is centered in.</summary>
    internal double FirstRowHeight => rowHeights.Count > 0 ? rowHeights[0] : 0;

    private readonly List<(Control Chip, int Row, double X)> placed = [];
    private readonly List<double> rowHeights = [];
    private readonly List<double> rowWidths = [];

    /// <summary>The width of every chip in one row with the spacing between, ignoring the group.</summary>
    internal double NaturalWidth
    {
        get
        {
            var shown = Children.Where(chip => chip.IsVisible).ToList();
            foreach (var chip in shown) chip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return shown.Count == 0 ? 0 : shown.Sum(chip => chip.DesiredSize.Width) + (shown.Count - 1) * ItemSpacing;
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        foreach (var chip in Children)
            chip.Measure(chip.IsVisible ? new Size(available.Width, double.PositiveInfinity) : default);
        return Layout(available.Width);
    }

    // Places the chips by their measured sizes. Arrange runs it again at its own width: an unbounded measure by the footer's density pass
    // must not leave a stale single row behind.
    private Size Layout(double width)
    {
        placed.Clear(); rowHeights.Clear(); rowWidths.Clear();
        var spacing = ItemSpacing;
        var row = 0;
        var x = FirstRowStart;
        var rowHeight = 0d;
        var rowEnd = 0d; // right edge of the last chip on the row
        var any = false;  // the row holds a chip
        FirstRowCount = 0;
        void Close()
        {
            rowHeights.Add(row == 0 ? Math.Max(rowHeight, FirstRowMinHeight) : rowHeight);
            rowWidths.Add(rowEnd);
            row++; x = 0; rowHeight = 0; rowEnd = 0; any = false;
        }
        foreach (var chip in Children)
        {
            if (!chip.IsVisible) continue;
            var w = chip.DesiredSize.Width;
            var start = any ? x + spacing : x;
            if (!double.IsInfinity(width) && start + w > width + 0.01 && (any || row == 0 && FirstRowStart > 0 || x > 0)) { Close(); start = 0; }
            placed.Add((chip, row, start));
            if (row == 0) FirstRowCount++;
            x = start + w; rowEnd = x; any = true;
            rowHeight = Math.Max(rowHeight, chip.DesiredSize.Height);
        }
        Close();
        Rows = row;
        // A trailing empty row only happens when nothing was placed after a Close; the last Close above always closes a real row.
        var height = rowHeights.Sum() + Math.Max(0, rowHeights.Count - 1) * LineSpacing;
        var widest = rowWidths.Count == 0 ? 0 : rowWidths.Max();
        return new Size(double.IsInfinity(width) ? widest - 0 : Math.Min(width, Math.Max(widest, 0)), height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        Layout(final.Width);
        var tops = new List<double>();
        var y = 0d;
        foreach (var height in rowHeights) { tops.Add(y); y += height + LineSpacing; }
        foreach (var (chip, rowIndex, x) in placed)
            chip.Arrange(new Rect(x, tops[rowIndex] + Math.Max(0, (rowHeights[rowIndex] - chip.DesiredSize.Height) / 2), Math.Min(chip.DesiredSize.Width, final.Width), chip.DesiredSize.Height));
        return final;
    }
}

/// <summary>
/// The strip under the composer: the "+" and pie group, the usage hint and the chip flow, in that child order.
/// When the chips fit beside the group they sit at the right of one row, with the hint between. When they do not, they flow: as many as fit stay
/// on the first row beside the group, and the rest continue on rows that start at the left edge, under the "+". The hint then takes what is left of the first row.
/// </summary>
internal sealed class ChatFooterPanel : Panel
{
    private bool wrapped, below;

    /// <summary>True while the chips take more than one row.</summary>
    internal bool Wrapped => wrapped;

    /// <summary>True while no chip fits beside the group, so they all sit under it.</summary>
    internal bool ChipsBelow => below;

    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    private (Control Left, Control Hint, ChatChipFlow Chips)? Parts() =>
        Children.Count >= 3 && Children[2] is ChatChipFlow flow ? (Children[0], Children[1], flow) : null;

    protected override Size MeasureOverride(Size available)
    {
        if (Parts() is not var (left, hint, chips)) return default;
        var gap = ChatView.Space.Gap;
        var width = double.IsInfinity(available.Width) ? double.PositiveInfinity : Math.Max(0, available.Width);
        left.Measure(Unbounded);
        chips.FirstRowStart = 0; chips.FirstRowMinHeight = 0;
        var chipsWidth = chips.IsVisible ? chips.NaturalWidth : 0;
        var inline = chipsWidth == 0 || left.DesiredSize.Width + gap + chipsWidth <= width;
        if (inline)
        {
            wrapped = below = false;
            chips.Measure(Unbounded);
            var room = width - left.DesiredSize.Width - chipsWidth - 2 * gap;
            hint.Measure(new Size(double.IsInfinity(room) ? room : Math.Max(0, room), double.PositiveInfinity));
            return new Size(double.IsInfinity(width) ? left.DesiredSize.Width + hint.DesiredSize.Width + chipsWidth + 2 * gap : width, Math.Max(left.DesiredSize.Height, chips.DesiredSize.Height));
        }
        chips.FirstRowStart = left.DesiredSize.Width + gap;
        chips.FirstRowMinHeight = left.DesiredSize.Height;
        chips.Measure(new Size(width, double.PositiveInfinity));
        wrapped = chips.Rows > 1;
        below = chips.FirstRowCount == 0;
        var room2 = below ? width - left.DesiredSize.Width - gap : width - chips.FirstRowStart - FirstRowChipsEnd(chips) - gap;
        hint.Measure(new Size(Math.Max(0, room2), double.PositiveInfinity));
        return new Size(width, chips.DesiredSize.Height);
    }

    // The right edge of the last chip on the first row (the flow's first row width, from its own placement).
    private static double FirstRowChipsEnd(ChatChipFlow chips)
    {
        var end = 0d;
        var count = 0;
        foreach (var chip in chips.Children)
        {
            if (!chip.IsVisible) continue;
            if (count++ >= chips.FirstRowCount) break;
            end += chip.DesiredSize.Width + chips.ItemSpacing;
        }
        return Math.Max(0, end - (count > 0 ? chips.ItemSpacing : 0));
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (Parts() is not var (left, hint, chips)) return final;
        var gap = ChatView.Space.Gap;
        var rowHeight = !wrapped && !below && chips.FirstRowStart == 0 ? final.Height : Math.Max(chips.FirstRowHeight, left.DesiredSize.Height);
        var leftTop = Math.Max(0, (rowHeight - left.DesiredSize.Height) / 2);
        left.Arrange(new Rect(0, leftTop, Math.Min(left.DesiredSize.Width, final.Width), left.DesiredSize.Height));
        var hintX = left.DesiredSize.Width + gap;
        if (!wrapped && !below && chips.FirstRowStart == 0)
        {
            var chipsWidth = Math.Min(chips.DesiredSize.Width, final.Width);
            var chipsX = Math.Max(0, final.Width - chipsWidth);
            hint.Arrange(new Rect(hintX, 0, Math.Max(0, Math.Min(hint.DesiredSize.Width, chipsX - hintX - gap)), Math.Max(final.Height, 0)));
            chips.Arrange(new Rect(chipsX, Math.Max(0, (final.Height - chips.DesiredSize.Height) / 2), chipsWidth, chips.DesiredSize.Height));
            return final;
        }
        chips.Arrange(new Rect(0, 0, final.Width, final.Height));
        var x = below ? hintX : chips.FirstRowStart + FirstRowChipsEnd(chips) + gap;
        hint.Arrange(new Rect(x, 0, Math.Max(0, Math.Min(hint.DesiredSize.Width, final.Width - x)), rowHeight));
        return final;
    }
}