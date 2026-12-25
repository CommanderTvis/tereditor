using Avalonia;
using Avalonia.Controls;

namespace Tereditor.UI.Panels;

/// <summary>
/// The browser connect page's two parts, the host instructions and the connect form, given in that order. A wide page shows them
/// side by side; a narrower one stacks them, so a visitor reads how to start a host before the fields that connect to it.
/// Without instructions the form stands alone in the middle.
/// </summary>
public sealed class ConnectColumns : Panel
{
    public const double FormWidth = 360;
    // Wide enough for a whole start command on one line; the prose inside keeps its own narrower measure.
    public const double InstructionsWidth = 820;
    // The instructions are not squeezed narrower than this to make room for the form.
    public const double InstructionsBesideForm = 680;
    public const double ColumnGap = 40;
    public const double RowGap = 32;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : InstructionsWidth + ColumnGap + FormWidth;
        var (instructions, form) = Widths(width);
        Children[0].Measure(new Size(instructions, double.PositiveInfinity));
        Children[1].Measure(new Size(form, double.PositiveInfinity));
        var (first, second) = (Children[0].DesiredSize.Height, Children[1].DesiredSize.Height);
        return new Size(width, !Children[0].IsVisible ? second : Beside(width) ? Math.Max(first, second) : first + RowGap + second);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (instructions, form) = Widths(finalSize.Width);
        var (first, second) = (Children[0].DesiredSize.Height, Children[1].DesiredSize.Height);
        if (Children[0].IsVisible && Beside(finalSize.Width))
        {
            var left = Math.Max(0, (finalSize.Width - instructions - ColumnGap - form) / 2);
            Children[0].Arrange(new Rect(left, 0, instructions, first));
            Children[1].Arrange(new Rect(left + instructions + ColumnGap, 0, form, second));
        }
        else
        {
            var top = 0.0;
            if (Children[0].IsVisible)
            {
                Children[0].Arrange(new Rect(Math.Max(0, (finalSize.Width - instructions) / 2), 0, instructions, first));
                top = first + RowGap;
            }
            Children[1].Arrange(new Rect(Math.Max(0, (finalSize.Width - form) / 2), top, form, second));
        }
        return finalSize;
    }

    private static bool Beside(double width) => width >= InstructionsBesideForm + ColumnGap + FormWidth;

    private (double Instructions, double Form) Widths(double width) =>
        (Math.Min(InstructionsWidth, Children[0].IsVisible && Beside(width) ? width - ColumnGap - FormWidth : width), Math.Min(FormWidth, width));
}