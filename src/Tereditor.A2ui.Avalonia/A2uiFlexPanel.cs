using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Tereditor.A2ui.Avalonia;

/// <summary>
/// The layout of Row, Column and List: children in one direction, flex weights sharing the free space, main-axis
/// justification (start, center, end, spaceBetween, spaceAround, spaceEvenly, stretch) and cross-axis alignment.
/// The panel itself adds no spacing; leaves carry their own margin (the basic catalog's leaf-margin rule).
/// </summary>
internal sealed class A2uiFlexPanel : Panel
{
    public static readonly AttachedProperty<double> WeightProperty = AvaloniaProperty.RegisterAttached<A2uiFlexPanel, Control, double>("Weight");

    public static readonly StyledProperty<Orientation> OrientationProperty = AvaloniaProperty.Register<A2uiFlexPanel, Orientation>(nameof(Orientation), Orientation.Vertical);
    public static readonly StyledProperty<string> JustifyProperty = AvaloniaProperty.Register<A2uiFlexPanel, string>(nameof(Justify), "start");
    public static readonly StyledProperty<string> AlignProperty = AvaloniaProperty.Register<A2uiFlexPanel, string>(nameof(Align), "stretch");

    static A2uiFlexPanel()
    {
        AffectsMeasure<A2uiFlexPanel>(OrientationProperty, JustifyProperty, AlignProperty);
        AffectsParentMeasure<A2uiFlexPanel>(WeightProperty);
    }

    public static double GetWeight(Control control) => control.GetValue(WeightProperty);

    public static void SetWeight(Control control, double value) => control.SetValue(WeightProperty, value);

    public Orientation Orientation { get => GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }

    public string Justify { get => GetValue(JustifyProperty); set => SetValue(JustifyProperty, value); }

    public string Align { get => GetValue(AlignProperty); set => SetValue(AlignProperty, value); }

    private bool Horizontal => Orientation == Orientation.Horizontal;

    private double Main(Size size) => Horizontal ? size.Width : size.Height;

    private double Cross(Size size) => Horizontal ? size.Height : size.Width;

    private Size Make(double main, double cross) => Horizontal ? new Size(main, cross) : new Size(cross, main);

    private static bool Weighted(Control child) => GetWeight(child) > 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var availableMain = Main(availableSize);
        var availableCross = Cross(availableSize);
        double used = 0, cross = 0, weights = 0;
        // Fixed children first, each offered what the ones before it left, so text in a row wraps instead of overflowing.
        foreach (var child in Children.Where(child => child.IsVisible))
        {
            if (Weighted(child)) { weights += GetWeight(child); continue; }
            child.Measure(Make(Math.Max(0, availableMain - used), availableCross));
            used += Main(child.DesiredSize);
            cross = Math.Max(cross, Cross(child.DesiredSize));
        }
        var free = double.IsInfinity(availableMain) ? double.PositiveInfinity : Math.Max(0, availableMain - used);
        foreach (var child in Children.Where(child => child.IsVisible && Weighted(child)))
        {
            child.Measure(Make(double.IsInfinity(free) ? free : free * GetWeight(child) / weights, availableCross));
            used += Main(child.DesiredSize);
            cross = Math.Max(cross, Cross(child.DesiredSize));
        }
        // A row fills the width it is given (the catalog's "fills the available width"); a column takes what it needs.
        var main = Horizontal && !double.IsInfinity(availableMain) ? Math.Max(used, availableMain) : used;
        if (weights > 0 && !double.IsInfinity(availableMain)) main = Math.Max(main, availableMain);
        return Make(main, cross);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = Children.Where(child => child.IsVisible).ToArray();
        if (visible.Length == 0) return finalSize;
        var finalMain = Main(finalSize);
        var finalCross = Cross(finalSize);
        var sizes = new double[visible.Length];
        double fixedTotal = 0, weights = 0;
        for (var index = 0; index < visible.Length; index++)
        {
            if (Weighted(visible[index])) weights += GetWeight(visible[index]);
            else fixedTotal += sizes[index] = Main(visible[index].DesiredSize);
        }
        var free = Math.Max(0, finalMain - fixedTotal);
        if (weights > 0)
        {
            for (var index = 0; index < visible.Length; index++)
                if (Weighted(visible[index])) sizes[index] = free * GetWeight(visible[index]) / weights;
            free = 0;
        }
        else if (Justify == "stretch")
        {
            for (var index = 0; index < sizes.Length; index++) sizes[index] += free / sizes.Length;
            free = 0;
        }
        var count = visible.Length;
        var (start, gap) = Justify switch
        {
            "center" => (free / 2, 0d),
            "end" => (free, 0d),
            "spaceBetween" => (0d, count > 1 ? free / (count - 1) : 0),
            "spaceAround" => (free / count / 2, free / count),
            "spaceEvenly" => (free / (count + 1), free / (count + 1)),
            _ => (0d, 0d)
        };
        var position = start;
        for (var index = 0; index < visible.Length; index++)
        {
            var child = visible[index];
            var childCross = Align == "stretch" ? finalCross : Math.Min(Cross(child.DesiredSize), finalCross);
            var offset = Align switch
            {
                "center" => (finalCross - childCross) / 2,
                "end" => finalCross - childCross,
                _ => 0
            };
            var rect = Horizontal ? new Rect(position, offset, sizes[index], childCross) : new Rect(offset, position, childCross, sizes[index]);
            child.Arrange(rect);
            position += sizes[index] + gap;
        }
        return finalSize;
    }
}