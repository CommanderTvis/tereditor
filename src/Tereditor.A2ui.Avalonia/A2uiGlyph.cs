using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Tereditor.A2ui.Avalonia;

/// <summary>A 24×24 icon geometry drawn in the inherited text color, so an icon in a primary button takes the button's text color.</summary>
internal sealed class A2uiGlyph : Control
{
    private Geometry? geometry;

    static A2uiGlyph() => AffectsRender<A2uiGlyph>(TextElement.ForegroundProperty);

    public Geometry? Geometry
    {
        get => geometry;
        set
        {
            if (ReferenceEquals(geometry, value)) return;
            geometry = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (geometry is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var brush = TextElement.GetForeground(this) ?? Brushes.Gray;
        using (context.PushTransform(Matrix.CreateScale(Bounds.Width / 24, Bounds.Height / 24)))
            context.DrawGeometry(brush, null, geometry);
    }
}