using Avalonia;
using Avalonia.Controls;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The strip under the composer: the "+" and pie group, the usage hint and the chip row, in that child order.
/// When the chips fit beside the group they sit at the right of one row. When they do not, they drop to their own full-width row below it
/// and wrap there, so no chip is ever squeezed into a sliver at the right edge, stacked one per line or clipped.
/// </summary>
internal sealed class ChatFooterPanel : Panel
{
    private bool stacked;

    /// <summary>True while the chips sit on their own row under the group.</summary>
    internal bool Stacked => stacked;

    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    private (Control Left, Control Hint, Control Chips)? Parts() =>
        Children.Count >= 3 ? (Children[0], Children[1], Children[2]) : null;

    protected override Size MeasureOverride(Size available)
    {
        if (Parts() is not var (left, hint, chips)) return default;
        var gap = ChatView.Space.Gap;
        var width = double.IsInfinity(available.Width) ? double.PositiveInfinity : Math.Max(0, available.Width);
        left.Measure(Unbounded);
        chips.Measure(Unbounded);
        var chipsWidth = chips.IsVisible ? chips.DesiredSize.Width : 0;
        var inline = chipsWidth == 0 || left.DesiredSize.Width + gap + chipsWidth <= width;
        stacked = !inline;
        if (inline)
        {
            var room = width - left.DesiredSize.Width - chipsWidth - 2 * gap;
            hint.Measure(new Size(double.IsInfinity(room) ? room : Math.Max(0, room), double.PositiveInfinity));
            return new Size(double.IsInfinity(width) ? left.DesiredSize.Width + hint.DesiredSize.Width + chipsWidth + 2 * gap : width, Math.Max(left.DesiredSize.Height, chips.DesiredSize.Height));
        }
        hint.Measure(new Size(Math.Max(0, width - left.DesiredSize.Width - gap), double.PositiveInfinity));
        chips.Measure(new Size(width, double.PositiveInfinity));
        var top = Math.Max(left.DesiredSize.Height, hint.IsVisible ? hint.DesiredSize.Height : 0);
        return new Size(width, top + gap + chips.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (Parts() is not var (left, hint, chips)) return final;
        var gap = ChatView.Space.Gap;
        left.Arrange(new Rect(0, 0, Math.Min(left.DesiredSize.Width, final.Width), left.DesiredSize.Height));
        var hintX = left.DesiredSize.Width + gap;
        if (!stacked)
        {
            var chipsWidth = Math.Min(chips.DesiredSize.Width, final.Width);
            var chipsX = Math.Max(0, final.Width - chipsWidth);
            hint.Arrange(new Rect(hintX, 0, Math.Max(0, Math.Min(hint.DesiredSize.Width, chipsX - hintX - gap)), Math.Max(final.Height, 0)));
            chips.Arrange(new Rect(chipsX, 0, chipsWidth, chips.DesiredSize.Height));
            return final;
        }
        var top = Math.Max(left.DesiredSize.Height, hint.IsVisible ? hint.DesiredSize.Height : 0);
        hint.Arrange(new Rect(hintX, 0, Math.Max(0, Math.Min(hint.DesiredSize.Width, final.Width - hintX)), top));
        var width = Math.Min(chips.DesiredSize.Width, final.Width);
        chips.Arrange(new Rect(Math.Max(0, final.Width - width), top + gap, width, chips.DesiredSize.Height));
        return final;
    }
}