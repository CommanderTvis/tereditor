// Derived from Scintilla 5.6.7 (c) 1998-2021 Neil Hodgson; license in licenses/Scintilla.txt.
using System.Buffers;
using System.Text;

using SkiaSharp;

using Tereditor.Scintilla.Core;

namespace Tereditor.Scintilla.View;

/// <summary>
/// Lays out document lines (wrapping into sub-lines) and paints the editor onto an SKCanvas
/// (upstream src/EditView.cxx, MarginView.cxx, PositionCache.cxx LineLayout, trimmed). The editor drives it.
/// </summary>
internal sealed partial class EditView(LineShaper shaper)
{
    // Representation blobs are their mnemonic plus padding, drawn as a rounded box.
    private const float RepresentationPadding = 4;

    private static readonly string[] ControlMnemonics =
    [
        "NUL", "SOH", "STX", "ETX", "EOT", "ENQ", "ACK", "BEL", "BS", "HT", "LF", "VT", "FF", "CR", "SO", "SI",
        "DLE", "DC1", "DC2", "DC3", "DC4", "NAK", "SYN", "ETB", "CAN", "EM", "SUB", "ESC", "FS", "GS", "RS", "US",
    ];

    /// <summary>Lines longer than this many bytes are never shaped whole: they split into fixed-width rows that are shaped when painted.</summary>
    internal const int LongLine = 10_000;

    /// <summary>A document line's text (EOL excluded), its wrap sub-lines and their shapes, built when a row is first asked for.</summary>
    private sealed class LineLayout
    {
        public required byte[] Text;
        public required byte[] Styles;
        public required float WrapWidth;
        /// <summary>Sub-line start offsets, plus the text length as a final entry.</summary>
        public required int[] Starts;
        public required Func<int, ShapeItem[]> BuildItems;
        public required Func<int, ShapeItem[], LineShape> BuildShape;
        private LineShape?[]? shapes;
        private ShapeItem[]?[]? items;
        public int Count => Starts.Length - 1;
        /// <summary>Whether the line was too long to shape whole.</summary>
        public bool Long => Text.Length > LongLine;
        public LineShape Shape(int sub)
        {
            shapes ??= new LineShape?[Count];
            return shapes[sub] ??= BuildShape(sub, Items(sub));
        }
        /// <summary>The items that fall in a row, in line offsets.</summary>
        public ShapeItem[] Items(int sub)
        {
            this.items ??= new ShapeItem[Count][];
            return this.items[sub] ??= BuildItems(sub);
        }
        /// <summary>The widest row shaped so far; a long line shapes only the rows that were painted.</summary>
        public float BuiltWidth => shapes is null ? 0 : shapes.Max(shape => shape?.Width ?? 0);
        public int SubLineOf(int offset)
        {
            var index = Array.BinarySearch(Starts, 0, Count, offset);
            return Math.Max(0, index >= 0 ? index : ~index - 1);
        }
    }

    private readonly Dictionary<int, LineLayout> layouts = [];

    public LineShaper Shaper => shaper;

    /// <summary>Drops cached layouts from <paramref name="line"/> on, after edits, style or width changes; with <paramref name="only"/> just that line, for an edit that moved no line.</summary>
    public void Invalidate(int line = 0, bool only = false)
    {
        if (only && line >= 0) { layouts.Remove(line); return; }
        if (line <= 0) { layouts.Clear(); return; }
        foreach (var key in layouts.Keys.Where(k => k >= line).ToList()) layouts.Remove(key);
    }

    /// <summary>Display rows a document line takes at <paramref name="wrapWidth"/> (text-area pixels; infinity = no wrap).</summary>
    /// <remarks>
    /// A printable ASCII line whose widest-glyph bound fits is one row without shaping. Otherwise the line is shaped,
    /// and cached only when <paramref name="cache"/> is set, so background wrapping keeps no layouts off screen.
    /// </remarks>
    public int WrapLine(Document document, ViewStyle style, int line, float wrapWidth, bool cache = true)
    {
        if (layouts.TryGetValue(line, out var cached) && cached.WrapWidth.Equals(wrapWidth)) return cached.Count;
        if (!float.IsFinite(wrapWidth)) return 1;
        if (document.LineEnd(line) - document.LineStart(line) > LongLine)
        {
            if (cache) return Layout(document, style, line, wrapWidth).Count;
            var text = new byte[document.LineEnd(line) - document.LineStart(line)];
            document.GetCharRange(text, document.LineStart(line), text.Length);
            return FixedRows(text, Metrics(style), wrapWidth).Count - 1;
        }
        if (FitsUnshaped(document, style, line, wrapWidth)) return 1;
        return cache ? Layout(document, style, line, wrapWidth).Count : Break(document, style, line, wrapWidth).Starts.Count - 1;
    }

    // Slack for kerning across the space-separated pieces a single-row estimate measures apart.
    private const float WordSlack = 2;
    private const int WordWidthLimit = 65536;
    private readonly Dictionary<byte[], float> wordWidths = new(WordComparer.Instance);
    private FontSpec? wordFont;
    private readonly float[] asciiWidths = new float[0x80];

    /// <summary>
    /// Whether a line fits on one row without shaping it whole: a printable ASCII bound first, then, for a single-font
    /// line, the sum of its words' widths, ASCII ones per character and others from a cache (upstream PositionCache
    /// measures runs alike). Shaping can differ from the sum by kerning, so the sum must fit with slack.
    /// </summary>
    private bool FitsUnshaped(Document document, ViewStyle style, int line, float wrapWidth)
    {
        if (style.MaxAsciiAdvance <= 0) return false;
        int start = document.LineStart(line), end = document.LineEnd(line);
        var tab = TabPixels(style);
        var width = 0f;
        var ascii = true;
        for (var position = start; position < end && ascii; position++)
        {
            var b = document.CharAt(position);
            if (b == (byte)'\t') width += tab;
            else if (b is >= 0x20 and < 0x7F) width += style.MaxAsciiAdvance;
            else ascii = false;
            if (width > wrapWidth) break;
        }
        if (ascii && width <= wrapWidth) return true;
        return LineFont(document, style, start, end) is { } font && SumOfWords(document, font, start, end, tab, wrapWidth - WordSlack) <= wrapWidth - WordSlack;
    }

    /// <summary>The font of every style on a line, or null when the line mixes fonts.</summary>
    private static FontSpec? LineFont(Document document, ViewStyle style, int start, int end)
    {
        var length = end - start;
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            var styles = rented.AsSpan(0, length);
            document.GetStyleRange(styles, start, length);
            var font = style.Styles[length > 0 ? styles[0] : ViewStyle.Default].FontSpec;
            foreach (var s in styles)
                if (style.Styles[s].FontSpec != font) return null;
            return font;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private float SumOfWords(Document document, FontSpec font, int start, int end, float tab, float limit)
    {
        if (wordFont != font || wordWidths.Count > WordWidthLimit)
        {
            wordWidths.Clear();
            wordFont = font;
            Span<byte> glyph = stackalloc byte[1];
            for (glyph[0] = 0x20; glyph[0] < 0x7F; glyph[0]++) asciiWidths[glyph[0]] = shaper.Measure(font, glyph);
        }
        var lookup = wordWidths.GetAlternateLookup<ReadOnlySpan<byte>>();
        var length = end - start;
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            var text = rented.AsSpan(0, length);
            document.GetCharRange(text, start, length);
            var width = 0f;
            var word = 0;
            for (var i = 0; i <= length && width <= limit; i++)
            {
                if (i < length && text[i] is not ((byte)' ' or (byte)'\t')) continue;
                if (i > word)
                {
                    var piece = text[word..i];
                    if (piece.ContainsAnyInRange((byte)0, (byte)0x1F) || piece.IndexOf((byte)0x7F) >= 0) return float.PositiveInfinity;
                    if (!piece.ContainsAnyInRange((byte)0x80, (byte)0xFF))
                        foreach (var b in piece) width += asciiWidths[b];
                    else
                    {
                        if (!lookup.TryGetValue(piece, out var measured)) lookup[piece] = measured = shaper.Measure(font, piece);
                        width += measured;
                    }
                }
                if (i < length) width += text[i] == (byte)'\t' ? tab : asciiWidths[' '];
                word = i + 1;
            }
            return width;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private sealed class WordComparer : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        public static readonly WordComparer Instance = new();
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(byte[] obj) => GetHashCode((ReadOnlySpan<byte>)obj);
        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);
        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }
        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }

    /// <summary>Drops cached layouts outside the painted lines and a margin around them, bounding memory on large documents.</summary>
    private void Trim(int first, int last)
    {
        const int margin = 256;
        if (layouts.Count <= last - first + 2 * margin) return;
        foreach (var key in layouts.Keys.Where(k => k < first - margin || k > last + margin).ToList()) layouts.Remove(key);
    }

    /// <summary>Width in pixels of the widest row of a line, for scroll-width tracking.</summary>
    public float LineWidth(Document document, ViewStyle style, int line)
    {
        var layout = layouts.TryGetValue(line, out var cached) ? cached : Layout(document, style, line, float.PositiveInfinity);
        var width = 0f;
        if (layout.Long) return layout.BuiltWidth;
        for (var sub = 0; sub < layout.Count; sub++) width = Math.Max(width, layout.Shape(sub).Width);
        return width;
    }

    /// <summary>Text-area point (x before scroll, y relative to the line's first row) of a position.</summary>
    public SKPoint LocationInLine(Document document, ViewStyle style, int position, float wrapWidth)
    {
        var line = document.LineFromPosition(position);
        var layout = Layout(document, style, line, wrapWidth);
        var offset = Math.Clamp(position - document.LineStart(line), 0, layout.Text.Length);
        var sub = layout.SubLineOf(offset);
        return new(layout.Shape(sub).XFromPosition(offset - layout.Starts[sub]), sub * Metrics(style).LineHeight);
    }

    /// <summary>Position in a document line nearest x on a given sub-row; characterPosition picks the cluster start, not nearest edge.</summary>
    public int PositionInLine(Document document, ViewStyle style, int line, int subLine, float x, bool characterPosition, float wrapWidth)
    {
        var layout = Layout(document, style, line, wrapWidth);
        var sub = Math.Clamp(subLine, 0, layout.Count - 1);
        var offset = layout.Starts[sub] + layout.Shape(sub).PositionFromX(x, characterPosition);
        // The wrap point belongs to the next row, so a hit past a wrapped row's end stays before its last character.
        if (sub < layout.Count - 1 && offset >= layout.Starts[sub + 1])
            offset = layout.Starts[sub] + LastClusterStart(layout.Shape(sub));
        return document.LineStart(line) + offset;
    }

    private static int LastClusterStart(LineShape shape)
    {
        var start = 0;
        foreach (var c in shape.Clusters) start = Math.Max(start, c.Start);
        return start;
    }

    /// <summary>Fills the derived metrics when the editor has not (zero line height or space width).</summary>
    private ViewStyle Metrics(ViewStyle style)
    {
        if (style.LineHeight > 0 && style.SpaceWidth > 0) return style;
        var font = style.Styles[ViewStyle.Default].FontSpec;
        (style.Ascent, style.Descent, style.LineHeight) = shaper.Metrics(font);
        style.SpaceWidth = shaper.Measure(font, " "u8);
        return style;
    }

    private float TabPixels(ViewStyle style) =>
        style.TabPixels > 0 ? style.TabPixels : Metrics(style).SpaceWidth * Math.Max(1, style.TabWidth);

    private LineLayout Layout(Document document, ViewStyle style, int line, float wrapWidth, bool cache = true)
    {
        if (layouts.TryGetValue(line, out var cached) && cached.WrapWidth.Equals(wrapWidth)) return cached;
        var (text, styles, items, whole, starts) = Break(document, style, line, wrapWidth);
        var tab = TabPixels(style);
        var starting = starts.ToArray();
        // A short line shapes its rows from the whole line's items; a long one reads each row's own bytes.
        ShapeItem[] RowItems(int sub)
        {
            int a = starting[sub], b = starting[sub + 1];
            if (items is not null) return Offset(Clip(items, a, b), a);
            return Offset(Items(style, text[a..b], styles[a..b]), a);
        }
        LineShape RowShape(int sub, ShapeItem[] rowItems) =>
            sub == 0 && whole is not null && starting.Length == 2 ? whole
            : shaper.Shape(text.AsSpan(starting[sub], starting[sub + 1] - starting[sub]), Offset(rowItems, -starting[sub]), tab);
        var layout = new LineLayout { Text = text, Styles = styles, WrapWidth = wrapWidth, Starts = starting, BuildItems = RowItems, BuildShape = RowShape };
        if (cache) layouts[line] = layout;
        return layout;
    }

    private static ShapeItem[] Offset(ShapeItem[] items, int by) =>
        by == 0 ? items : [.. items.Select(item => item with { Start = item.Start + by, End = item.End + by })];

    /// <summary>Reads a line and finds its wrap points. A short line is shaped once whole; a long one is cut into fixed-width rows without shaping.</summary>
    private (byte[] Text, byte[] Styles, ShapeItem[]? Items, LineShape? Whole, List<int> Starts) Break(Document document, ViewStyle style, int line, float wrapWidth)
    {
        var start = document.LineStart(line);
        var length = Math.Max(0, document.LineEnd(line) - start);
        var text = new byte[length];
        var styles = new byte[length];
        document.GetCharRange(text, start, length);
        document.GetStyleRange(styles, start, length);
        if (length > LongLine) return (text, styles, null, null, FixedRows(text, Metrics(style), wrapWidth));
        var items = Items(style, text, styles);
        var tab = TabPixels(style);
        var whole = shaper.Shape(text, items, tab);
        List<int> starts = [0];
        if (float.IsFinite(wrapWidth) && wrapWidth > 0 && whole.Width > wrapWidth)
            starts.AddRange(WrapPoints(text, whole, wrapWidth));
        starts.Add(length);
        return (text, styles, items, whole, starts);
    }

    /// <summary>
    /// Row starts for a long line: as many characters as fit the width, counted without shaping at the widest ASCII advance (the
    /// space width in a monospace font), a tab stop for a tab, two cells for other characters and four for a control, preferring a break
    /// at a space or punctuation in the last quarter. The cost is one pass over the bytes. Counting wide keeps a row inside the width.
    /// </summary>
    private List<int> FixedRows(byte[] text, ViewStyle style, float wrapWidth)
    {
        var cell = Math.Max(1f, style.MaxAsciiAdvance > 0 ? style.MaxAsciiAdvance : style.SpaceWidth);
        var limit = float.IsFinite(wrapWidth) && wrapWidth > 0 ? Math.Max(wrapWidth, 8 * cell) : 1000 * cell;
        var tab = Math.Max(cell, TabPixels(style));
        List<int> starts = [0];
        var position = 0;
        while (true)
        {
            var end = position;
            var width = 0f;
            while (end < text.Length)
            {
                var next = end + 1;
                while (next < text.Length && (text[next] & 0xC0) == 0x80) next++;
                var b = text[end];
                var advance = b == (byte)'\t' ? tab : b is >= 0x20 and < 0x7F ? cell : b < 0x80 ? 4 * cell : 2 * cell;
                if (width + advance > limit && end > position) break;
                width += advance;
                end = next;
            }
            if (end >= text.Length) break;
            for (var back = end; back > end - (end - position) / 4 && back > position; back--)
                if ((text[back] & 0xC0) != 0x80 && IsBreak(text, back)) { end = back; break; }
            starts.Add(end);
            position = end;
        }
        starts.Add(text.Length);
        return starts;
    }

    private static ShapeItem[] Clip(ShapeItem[] items, int start, int end)
    {
        var clipped = new List<ShapeItem>();
        foreach (var item in items)
        {
            int s = Math.Max(item.Start, start), e = Math.Min(item.End, end);
            if (s < e) clipped.Add(item with { Start = s - start, End = e - start });
        }
        return [.. clipped];
    }

    // Items split where the font changes, at tabs and at control-character or invalid-byte representations.
    private ShapeItem[] Items(ViewStyle style, byte[] text, byte[] styles)
    {
        var items = new List<ShapeItem>();
        var runStart = 0;
        FontSpec? runFont = null;
        void Flush(int end)
        {
            if (runFont is { } font && runStart < end) items.Add(new(runStart, end, font, 0));
            runFont = null;
        }
        for (var i = 0; i < text.Length;)
        {
            var font = style.Styles[styles[i]].FontSpec;
            var representation = Representation(text.AsSpan(i), out var consumed);
            if (representation is not null || text[i] == '\t')
            {
                Flush(i);
                items.Add(new(i, i + consumed, font, representation is null ? -1 : RepresentationWidth(font, representation)));
                i += consumed;
                continue;
            }
            if (runFont is { } current && current != font) Flush(i);
            if (runFont is null) { runStart = i; runFont = font; }
            i += consumed;
        }
        Flush(text.Length);
        return [.. items];
    }

    private float RepresentationWidth(FontSpec font, string text) =>
        shaper.Measure(font, Encoding.ASCII.GetBytes(text)) + RepresentationPadding;

    /// <summary>The mnemonic shown for a C0 control, DEL or an invalid UTF-8 byte (xHH) at the start of bytes, else null.</summary>
    internal static string? Representation(ReadOnlySpan<byte> bytes, out int consumed)
    {
        if (Rune.DecodeFromUtf8(bytes, out var rune, out consumed) != OperationStatus.Done)
        {
            consumed = 1;
            return $"x{bytes[0]:X2}";
        }
        return rune.Value < 0x20 && rune.Value != '\t' ? ControlMnemonics[rune.Value] : rune.Value == 0x7f ? "DEL" : null;
    }

    // Greedy wrap over clusters in logical order: break after the last space or punctuation boundary that
    // fits, else before the cluster that overflows, keeping at least one cluster on each sub-line.
    // Linear in the line: cluster starts are looked up by flag and binary search, never by scanning every cluster.
    private static List<int> WrapPoints(byte[] text, LineShape whole, float wrapWidth)
    {
        var clusters = whole.Clusters.OrderBy(c => c.Start).ToArray();
        var starts = new int[clusters.Length];
        var isStart = new bool[text.Length + 1];
        for (var i = 0; i < clusters.Length; i++) { starts[i] = clusters[i].Start; isStart[clusters[i].Start] = true; }
        var points = new List<int>();
        var subStart = 0;
        var width = 0f;
        for (var i = 0; i < clusters.Length; i++)
        {
            var c = clusters[i];
            if (width + c.Width <= wrapWidth || c.Start <= subStart)
            {
                width += c.Width;
                continue;
            }
            int point;
            if (IsSpace(text[c.Start]))
            {
                // Overflowing spaces stay at the end of this row; the next row starts at the following word.
                point = c.Start;
                while (point < text.Length && IsSpace(text[point])) point++;
                if (point >= text.Length) break;
            }
            else
            {
                point = c.Start;
                for (var b = c.Start; b > subStart; b--)
                    if (IsBreak(text, b) && isStart[b]) { point = b; break; }
            }
            points.Add(point);
            subStart = point;
            width = 0;
            var next = Array.BinarySearch(starts, point);
            if (next < 0) next = ~next;
            if (next >= clusters.Length) break;
            i = next - 1;
        }
        return points;
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t';

    private static bool IsPunctuation(byte b) => b < 0x80 && (char.IsPunctuation((char)b) || char.IsSymbol((char)b));

    private static bool IsBreak(byte[] text, int b) =>
        b > 0 && b < text.Length && !IsSpace(text[b]) &&
        (IsSpace(text[b - 1]) || (text[b] < 0x80 && text[b - 1] < 0x80 && IsPunctuation(text[b - 1]) != IsPunctuation(text[b])));
}

/// <summary>Everything a paint needs from the editor model.</summary>
internal sealed record PaintState(
    Document Document,
    ViewStyle Style,
    ContractionState Display,
    Selection Selection,
    SKRect Client,
    int TopDisplayLine,
    float XOffset,
    float WrapWidth,
    bool Focused,
    bool CaretVisible,
    bool ReadOnly);