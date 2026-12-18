using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.BranchGraph.UI;

/// <summary>
/// One row's lane art. It is drawn at the width the whole read can need, so a row never has to be redrawn to widen,
/// and shown at the width the rows on screen need, sliding between widths rather than jumping.
/// </summary>
internal sealed class LaneArt : Control
{
    public const double LaneWidth = 14;
    public const double RowHeight = 40;
    // The radius every corner turns through, so one turn looks like every other.
    private const double Turn = LaneWidth / 2;
    private GraphRow row;
    private int drawn;
    private bool marked;

    public LaneArt(GraphRow row, int drawn, int shown, bool marked)
    {
        this.row = row; this.drawn = drawn; this.marked = marked;
        Name = "GraphLanes";
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        Width = shown * LaneWidth;
        ClipToBounds = true;
        Transitions = [new DoubleTransition { Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(120) }];
    }

    public int Shown { set => Width = value * LaneWidth; }

    internal void Update(GraphRow model, int width, int shown, bool hasWorktree)
    {
        row = model;
        drawn = width;
        marked = hasWorktree;
        Shown = shown;
        InvalidateVisual();
    }

    /// <summary>Where the dot sits, measured down from the top of the art: the middle of whatever height the row has.</summary>
    internal double DotY => Bounds.Height / 2;

    private static double Centre(int lane) => lane * LaneWidth + LaneWidth / 2;

    // Every turn is the same quarter of the same circle, whatever distance the line covers: a fan of merges reads
    // as one comb rather than a splay of different curvatures.
    private static void Arriving(StreamGeometryContext path, int from, int to, double middle)
    {
        double x = Centre(from), y = Centre(to);
        var step = Math.Sign(y - x) * Math.Min(Turn, Math.Abs(y - x));
        path.BeginFigure(new Point(x, 0), false);
        path.LineTo(new Point(x, middle - Turn));
        path.QuadraticBezierTo(new Point(x, middle), new Point(x + step, middle));
        path.LineTo(new Point(y, middle));
        path.EndFigure(false);
    }

    private static void Leaving(StreamGeometryContext path, int from, int to, double middle, double height)
    {
        double x = Centre(from), y = Centre(to);
        var step = Math.Sign(y - x) * Math.Min(Turn, Math.Abs(y - x));
        path.BeginFigure(new Point(x, middle), false);
        path.LineTo(new Point(y - step, middle));
        path.QuadraticBezierTo(new Point(y, middle), new Point(y, middle + Turn));
        path.LineTo(new Point(y, height));
        path.EndFigure(false);
    }

    private static void Line(StreamGeometryContext path, double x, double from, double to)
    {
        path.BeginFigure(new Point(x, from), false);
        path.LineTo(new Point(x, to));
        path.EndFigure(false);
    }

    /// <summary>How many lanes this row opens below its dot, for the checks.</summary>
    public int BranchCount => row.Branches.Count;

    public override void Render(DrawingContext context)
    {
        double height = Bounds.Height, middle = height / 2;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            if (row.FromAbove) Line(path, Centre(row.Lane), 0, middle);
            if (row.ToBelow) Line(path, Centre(row.Lane), middle, height);
            foreach (var branch in row.Branches) Leaving(path, row.Lane, branch, middle, height);
            foreach (var edge in row.Edges)
            {
                if (edge.Joins is { } joins) Arriving(path, edge.Lane, joins, middle);
                else Line(path, Centre(edge.Lane), 0, height);
            }
        }
        using (context.PushClip(new Rect(0, 0, drawn * LaneWidth, height)))
        {
            context.DrawGeometry(null, new Pen(Ui.Hint, 1.5), geometry);
            context.DrawEllipse(marked ? Ui.Accent : Ui.Hint, null, new Point(Centre(row.Lane), middle), marked ? 4.5 : 3.5, marked ? 4.5 : 3.5);
        }
    }
}