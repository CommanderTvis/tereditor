namespace Tereditor.Scintilla;

public readonly record struct EditorScroll(double Maximum, double Viewport, double Value);

public sealed partial class ScintillaEditor
{
    private (EditorScroll Vertical, EditorScroll Horizontal) scroll;
    // Scintilla scrolls in whole lines; the wheel keeps a pixel remainder past the first visible
    // line so trackpad and momentum scrolling move smoothly instead of in line-sized jumps.
    private double subLine;
    private int subLineTop = -1;
    public event EventHandler? ScrollChanged;
    /// <summary>Raised as soon as the wheel or <see cref="ScrollToLine"/> moves <see cref="VerticalPixelOffset"/>, for views that scroll in step.</summary>
    public event EventHandler? VerticalOffsetChanged;

    // Vertical units are display lines, which differ from document lines when wrapping; horizontal units are pixels.
    public EditorScroll VerticalScroll => scroll.Vertical;
    public EditorScroll HorizontalScroll => scroll.Horizontal;
    public double VerticalPixelOffset => FirstVisibleLine * LineHeight + SubLine;
    /// <summary>The full document height in pixels, including wrapped rows, for an outer scrolling surface.</summary>
    public double ContentHeight
    {
        get
        {
            var last = document.Send(ScintillaMessage.GetLineCount) - 1;
            return (document.Send(ScintillaMessage.VisibleFromDocLine, last) + document.Send(ScintillaMessage.WrapCount, last)) * LineHeight;
        }
    }
    private double LineHeight => document.Send(ScintillaMessage.TextHeight);
    // Any other scroll (keyboard, scrollbar, caret) moves the first line and drops the remainder.
    private double SubLine => subLineTop == FirstVisibleLine ? subLine : 0;

    private long MaxFirstLine()
    {
        var last = document.Send(ScintillaMessage.GetLineCount) - 1;
        var displayLines = document.Send(ScintillaMessage.VisibleFromDocLine, last) + document.Send(ScintillaMessage.WrapCount, last);
        return Math.Max(0, displayLines - document.Send(ScintillaMessage.LinesOnScreen));
    }

    private void ScrollPixels(double pixels)
    {
        var height = LineHeight;
        var previousSubLine = SubLine;
        var total = SubLine + pixels;
        var lines = (long)Math.Floor(total / height);
        var before = FirstVisibleLine;
        if (lines != 0) document.Send(ScintillaMessage.LineScroll, 0, (nint)lines);
        subLineTop = FirstVisibleLine;
        // An edge clamped the scroll, or the last line is fully shown: no partial line remains.
        subLine = FirstVisibleLine - before != lines || FirstVisibleLine >= MaxFirstLine() ? 0 : total - lines * height;
        if (FirstVisibleLine != before || subLine != previousSubLine) VerticalOffsetChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The document line at the top and how far, in pixels, the view has scrolled into its wrapped rows.</summary>
    public (int Line, double Offset) DocumentPosition
    {
        get
        {
            var display = FirstVisibleLine;
            var line = checked((int)document.Send(ScintillaMessage.DocLineFromVisible, display));
            return (line, (display - document.Send(ScintillaMessage.VisibleFromDocLine, line)) * LineHeight + SubLine);
        }
    }

    /// <summary>The viewport y of a document line's first row, for overlays that follow a line; outside the viewport when scrolled away.</summary>
    public double LineTop(int line) => (document.Send(ScintillaMessage.VisibleFromDocLine, line) - FirstVisibleLine) * LineHeight - SubLine;

    /// <summary>Scrolls a document line to the top, offset into its wrapped rows; for views whose lines wrap differently.</summary>
    public void ScrollToDocumentPosition(int line, double offset)
    {
        var height = LineHeight;
        var rows = document.Send(ScintillaMessage.WrapCount, line);
        ScrollToPixel(document.Send(ScintillaMessage.VisibleFromDocLine, line) * height + Math.Clamp(offset, 0, Math.Max(0, rows * height - 1)));
    }

    /// <summary>Scrolls to a pixel offset from the top, keeping the partial line; it does not raise <see cref="VerticalOffsetChanged"/>.</summary>
    public void ScrollToPixel(double offset)
    {
        if (disposed) return;
        var height = LineHeight;
        var line = (long)Math.Floor(Math.Max(0, offset) / height);
        document.Send(ScintillaMessage.SetFirstVisibleLine, (nint)line);
        subLineTop = FirstVisibleLine;
        subLine = FirstVisibleLine != line || FirstVisibleLine >= MaxFirstLine() ? 0 : Math.Max(0, offset) - line * height;
        InvalidateVisual(); inputClient.NotifyScrolled();
    }

    /// <summary>Centers a zero-based document line in the viewport, accounting for wrapped display lines.</summary>
    public void CenterLine(int line)
    {
        if (disposed) return;
        var target = document.Send(ScintillaMessage.VisibleFromDocLine, Math.Clamp(line, 0, (int)document.Send(ScintillaMessage.GetLineCount) - 1));
        var visible = document.Send(ScintillaMessage.LinesOnScreen);
        ScrollToLine(Math.Max(0, target - visible / 2));
    }

    public void ScrollToLine(double line)
    {
        if (disposed) return;
        document.Send(ScintillaMessage.SetFirstVisibleLine, (nint)Math.Round(line));
        InvalidateVisual(); inputClient.NotifyScrolled();
        VerticalOffsetChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ScrollToX(double x)
    {
        if (disposed) return;
        document.Send(ScintillaMessage.SetXOffset, (nint)Math.Round(Math.Clamp(x, 0, HorizontalMaximum())));
        InvalidateVisual(); inputClient.NotifyScrolled();
    }

    private double TextViewport()
    {
        double margins = document.Send(ScintillaMessage.GetMarginLeft) + document.Send(ScintillaMessage.GetMarginRight);
        for (var margin = 0; margin < document.Send(ScintillaMessage.GetMargins); margin++)
            margins += document.Send(ScintillaMessage.GetMarginWidthN, margin);
        return Math.Max(0, Bounds.Width - margins);
    }

    private double HorizontalMaximum()
    {
        if (WrapAlways || wrapToPane || document.WrapForced) return 0;
        // The tracked width is that of the unwrapped lines; a row is never wider than the wrap column.
        double widest = document.Send(ScintillaMessage.GetScrollWidth);
        if (double.IsFinite(wrapWidth)) widest = Math.Min(widest, document.WrapColumn);
        return Math.Max(0, Math.Floor(widest - TextViewport()));
    }

    private void UpdateScroll()
    {
        if (disposed) return;
        var lines = document.Send(ScintillaMessage.LinesOnScreen);
        var vertical = new EditorScroll(MaxFirstLine(), lines, FirstVisibleLine);
        var text = TextViewport();
        var maximum = HorizontalMaximum();
        var x = Math.Clamp((double)document.Send(ScintillaMessage.GetXOffset), 0, maximum);
        if (x != document.Send(ScintillaMessage.GetXOffset))
        {
            document.Send(ScintillaMessage.SetXOffset, (nint)Math.Round(x));
            InvalidateVisual(); inputClient.NotifyScrolled();
        }
        var horizontal = new EditorScroll(maximum, text, x);
        if (scroll == (vertical, horizontal)) return;
        scroll = (vertical, horizontal);
        ScrollChanged?.Invoke(this, EventArgs.Empty);
    }
}