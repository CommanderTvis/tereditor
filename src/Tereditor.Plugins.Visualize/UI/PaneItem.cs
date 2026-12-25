using Avalonia;
using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>One thing in the pane's column: the live drawing or an A2UI surface. It lives as long as its item, so its state survives every update and every other item.</summary>
internal abstract class PaneItem : Border
{
    protected PaneItem() => BorderBrush = Ui.BorderBrush;

    /// <summary>The item's key in <see cref="VisualizeItems"/>.</summary>
    internal required string Key { get; init; }

    /// <summary>Brings the item up to date with what the host last published.</summary>
    internal abstract void Refresh();

    /// <summary>Places the item: alone it fills the pane; in the column it takes the height it needs, and a part that pans or scrolls by itself at most <paramref name="limit"/>.</summary>
    internal virtual void Place(bool alone, bool first, double limit) => BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0);

    /// <summary>Whether the user has text selected in the item now.</summary>
    internal abstract bool HasSelection { get; }

    /// <summary>Tells the agent what the user selected in the item, when it changed.</summary>
    internal abstract void ReportSelection();

    /// <summary>Makes the next <see cref="ReportSelection"/> tell a selection that did not change.</summary>
    internal abstract void ForgetSelection();

    /// <summary>The item is gone from the tab: what it reported as selected goes with it.</summary>
    internal abstract void Close();
}

/// <summary>
/// Holds the drawing that shows and, unseen above it, the one that takes its place once it is drawn. Only the shown one decides
/// the size, so the column does not move while the next one draws.
/// </summary>
internal sealed class DrawingStack : Panel
{
    private Control? shown;

    internal Control? Shown
    {
        get => shown;
        set
        {
            shown = value;
            foreach (var child in Children)
            {
                child.Opacity = child == value ? 1 : 0;
                child.IsHitTestVisible = child == value;
            }
            InvalidateMeasure();
        }
    }

    /// <summary>Adds a drawing out of sight: it is laid out, so it draws.</summary>
    internal void Prepare(Control drawing)
    {
        drawing.Opacity = 0;
        drawing.IsHitTestVisible = false;
        Children.Add(drawing);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(availableSize);
        return shown?.DesiredSize ?? default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
            child.Arrange(new Rect(child == shown ? finalSize : finalSize.WithHeight(Math.Max(finalSize.Height, child.DesiredSize.Height))));
        return finalSize;
    }
}

/// <summary>The pane's column: a single item fills it, several stack at the height each needs. Items are never moved to another parent, so focus and state stay when others come and go.</summary>
internal sealed class ItemColumn : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is [{ } alone])
        {
            alone.Measure(availableSize);
            return alone.DesiredSize;
        }
        double width = 0, height = 0;
        foreach (var child in Children)
        {
            child.Measure(availableSize.WithHeight(double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is [{ } alone])
        {
            alone.Arrange(new Rect(finalSize));
            return finalSize;
        }
        double top = 0;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(0, top, finalSize.Width, child.DesiredSize.Height));
            top += child.DesiredSize.Height;
        }
        return finalSize;
    }
}