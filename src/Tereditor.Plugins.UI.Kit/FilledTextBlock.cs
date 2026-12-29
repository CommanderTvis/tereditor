using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// Selectable text whose runs can have a fill of their own (inline code, a diff mark) that the selection covers. Set
/// <see cref="FillProperty"/>, never <c>Run.Background</c>: the framework paints the selection first and the text layout,
/// run backgrounds included, over it, so a background hides the selection. This block paints the fills first and leaves the
/// selected characters without one: a selection color can be translucent, and a fill under it would tint it.
/// </summary>
public class FilledTextBlock : SelectableTextBlock
{
    public static readonly AttachedProperty<IBrush?> FillProperty = AvaloniaProperty.RegisterAttached<FilledTextBlock, Run, IBrush?>("Fill");

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public static IBrush? GetFill(Run run) => run.GetValue(FillProperty);

    public static void SetFill(Run run, IBrush? fill) => run.SetValue(FillProperty, fill);

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        var position = 0;
        PaintFills(context, origin, Inlines, ref position);
        base.RenderTextLayout(context, origin);
    }

    private void PaintFill(DrawingContext context, Point origin, IBrush fill, int from, int to)
    {
        if (to <= from) return;
        foreach (var rect in TextLayout.HitTestTextRange(from, to - from)) context.FillRectangle(fill, rect.Translate(origin));
    }

    // Positions count as the text layout counts them: an embedded control is one character, a line break a new line.
    private void PaintFills(DrawingContext context, Point origin, InlineCollection? inlines, ref int position)
    {
        foreach (var inline in inlines ?? [])
        {
            switch (inline)
            {
                case Run run:
                    var length = run.Text?.Length ?? 0;
                    if (GetFill(run) is { } fill)
                    {
                        var (from, to) = (Math.Min(SelectionStart, SelectionEnd), Math.Max(SelectionStart, SelectionEnd));
                        if (SelectionBrush is null) (from, to) = (0, 0);
                        PaintFill(context, origin, fill, position, Math.Min(position + length, from));
                        PaintFill(context, origin, fill, Math.Max(position, to), position + length);
                    }
                    position += length;
                    break;
                case LineBreak: position += Environment.NewLine.Length; break;
                case InlineUIContainer: position++; break;
                case Span span: PaintFills(context, origin, span.Inlines, ref position); break;
            }
        }
    }
}