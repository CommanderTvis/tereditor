using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.A2ui.Avalonia;

/// <summary>
/// The Markdown subset a Text component shows: headings (# to #####), bullet and numbered lines, paragraphs, and
/// inline **bold**, *italic* or _italic_, `code` and [label](address). An http or https address makes the label a link: a click
/// asks the surface to open it, a right click offers Copy link and Open link (<see cref="LinkAt"/> finds it). Any other address
/// shows only its label.
/// A GFM table (a header row, a delimiter row such as |---|:-:|, then rows) shows as a table in the Markdown preview's style, as
/// our extension: the basic catalog only promises simple Markdown. <see cref="Parts"/> splits a text into prose and tables.
/// Other markup shows as written. Colors are inherited, so text inside a primary button takes the button's text color.
/// </summary>
internal static class A2uiText
{
    public const double BaseSize = 13;

    /// <summary>The address a link label opens; set on the label's run.</summary>
    public static readonly AttachedProperty<string?> UrlProperty = AvaloniaProperty.RegisterAttached<Run, string?>("Url", typeof(A2uiText));

    private static readonly double[] HeadingSizes = [22, 19, 16, 14, 13];

    /// <summary>Fills a text block's inlines from Markdown; returns the plain text for accessibility.</summary>
    public static string Fill(SelectableTextBlock block, string text, FontWeight? baseWeight = null)
    {
        var inlines = new InlineCollection();
        var plain = new System.Text.StringBuilder();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var first = true;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (!first) inlines.Add(new LineBreak());
            first = false;
            if (line.Length == 0) continue;
            var level = 0;
            while (level < line.Length && level < 6 && line[level] == '#') level++;
            double? size = null;
            var weight = baseWeight ?? FontWeight.Normal;
            if (level is > 0 and <= 5 && line.Length > level && line[level] == ' ')
            {
                size = HeadingSizes[level - 1];
                weight = FontWeight.SemiBold;
                line = line[(level + 1)..];
            }
            else
            {
                var trimmed = line.TrimStart();
                var indent = new string(' ', Math.Min(8, line.Length - trimmed.Length));
                if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)) line = indent + "• " + trimmed[2..];
            }
            plain.AppendLine(Inline(inlines, line, size, weight));
        }
        block.Inlines = inlines;
        return plain.ToString().TrimEnd();
    }

    /// <summary>A piece of a Text component: lines of prose, or one table.</summary>
    internal abstract record Part;

    /// <summary>Lines of prose, joined with newlines.</summary>
    internal sealed record Prose(string Text) : Part;

    /// <summary>A table: the header cells, each column's alignment and the body rows (each as wide as the header).</summary>
    internal sealed record Table(IReadOnlyList<string> Header, IReadOnlyList<TextAlignment> Alignments, IReadOnlyList<IReadOnlyList<string>> Rows) : Part;

    /// <summary>Tables beyond these bounds stay prose, so a hostile text cannot build a huge grid.</summary>
    internal const int MaxTableRows = 200, MaxTableColumns = 24;

    /// <summary>Splits a text into prose and GFM tables. A table needs a delimiter row right under its header row.</summary>
    internal static List<Part> Parts(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var parts = new List<Part>();
        var prose = new List<string>();
        void Flush()
        {
            if (prose.Count > 0) parts.Add(new Prose(string.Join('\n', prose)));
            prose.Clear();
        }
        var index = 0;
        while (index < lines.Length)
        {
            if (index + 1 < lines.Length && Cells(lines[index]) is { Count: > 0 } header && header.Count <= MaxTableColumns && lines[index].Contains('|', StringComparison.Ordinal)
                && Alignment(lines[index + 1], header.Count) is { } alignments)
            {
                var rows = new List<IReadOnlyList<string>>();
                var next = index + 2;
                while (next < lines.Length && lines[next].Trim().Length > 0 && lines[next].Contains('|', StringComparison.Ordinal))
                {
                    var cells = Cells(lines[next]);
                    rows.Add([.. Enumerable.Range(0, header.Count).Select(column => column < cells.Count ? cells[column] : "")]);
                    next++;
                }
                if (rows.Count <= MaxTableRows)
                {
                    Flush();
                    parts.Add(new Table(header, alignments, rows));
                    index = next;
                    continue;
                }
            }
            prose.Add(lines[index]);
            index++;
        }
        Flush();
        // The table's own margin spaces it from the prose, so blank lines next to it are dropped.
        for (var at = parts.Count - 1; at >= 0; at--)
        {
            if (parts[at] is not Prose near) continue;
            var trimmed = near.Text;
            if (at > 0 && parts[at - 1] is Table) trimmed = trimmed.TrimStart('\n');
            if (at + 1 < parts.Count && parts[at + 1] is Table) trimmed = trimmed.TrimEnd('\n');
            if (trimmed.Length == 0) parts.RemoveAt(at);
            else parts[at] = near with { Text = trimmed };
        }
        return parts;
    }

    /// <summary>The cells of one table row: split at pipes that are not escaped, outer pipes and spaces dropped.</summary>
    private static List<string> Cells(string line)
    {
        var trimmed = line.Trim();
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        for (var index = 0; index < trimmed.Length; index++)
        {
            var c = trimmed[index];
            if (c == '\\' && index + 1 < trimmed.Length && trimmed[index + 1] == '|') { cell.Append('|'); index++; }
            else if (c == '|') { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(c);
        }
        cells.Add(cell.ToString().Trim());
        if (trimmed.StartsWith('|')) cells.RemoveAt(0);
        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal) && cells.Count > 0) cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    /// <summary>The column alignments a delimiter row (|---|:-:|) states, or null when the line is not one for this many columns.</summary>
    private static List<TextAlignment>? Alignment(string line, int columns)
    {
        if (!line.Contains('|', StringComparison.Ordinal) || !line.Contains('-', StringComparison.Ordinal)) return null;
        var cells = Cells(line);
        if (cells.Count != columns) return null;
        var alignments = new List<TextAlignment>();
        foreach (var cell in cells)
        {
            var body = cell.TrimStart(':').TrimEnd(':');
            if (body.Length == 0 || body.Any(c => c != '-')) return null;
            alignments.Add(cell.StartsWith(':') && cell.EndsWith(':') ? TextAlignment.Center : cell.EndsWith(':') ? TextAlignment.Right : TextAlignment.Left);
        }
        return alignments;
    }

    /// <summary>Adds one line's inline runs; returns its text without markers.</summary>
    private static string Inline(InlineCollection inlines, string line, double? size, FontWeight weight)
    {
        var plain = new System.Text.StringBuilder();
        bool bold = false, italic = false;
        var run = new System.Text.StringBuilder();
        void Flush(bool code = false)
        {
            if (run.Length == 0) return;
            var piece = new Run(run.ToString())
            {
                FontWeight = bold ? FontWeight.Bold : weight,
                FontStyle = italic ? FontStyle.Italic : FontStyle.Normal
            };
            if (size is { } fontSize) piece.FontSize = fontSize;
            if (code) { piece.FontFamily = Ui.CodeFont; piece.Background = Ui.ChipFill; }
            inlines.Add(piece);
            plain.Append(run);
            run.Clear();
        }
        for (var index = 0; index < line.Length; index++)
        {
            var c = line[index];
            if (c == '\\' && index + 1 < line.Length && "\\`*_[]()#".Contains(line[index + 1], StringComparison.Ordinal)) { run.Append(line[++index]); continue; }
            if (c == '`' && line.IndexOf('`', index + 1) is var close and > 0)
            {
                Flush();
                run.Append(line, index + 1, close - index - 1);
                Flush(code: true);
                index = close;
                continue;
            }
            if (c == '*' && index + 1 < line.Length && line[index + 1] == '*' && (bold || line.IndexOf("**", index + 2, StringComparison.Ordinal) > 0)) { Flush(); bold = !bold; index++; continue; }
            if (c is '*' or '_' && (italic || line.IndexOf(c, index + 1) > index + 1) && (c == '*' || index == 0 || !char.IsLetterOrDigit(line[index - 1]) || italic)) { Flush(); italic = !italic; continue; }
            if (c == '[' && line.IndexOf("](", index, StringComparison.Ordinal) is var middle and > 0 && line.IndexOf(')', middle) is var end and > 0)
            {
                Flush();
                run.Append(line, index + 1, middle - index - 1);
                var label = new Run(run.ToString()) { Foreground = Ui.Accent, TextDecorations = TextDecorations.Underline, FontWeight = weight };
                if (A2uiUrls.Link(line.Substring(middle + 2, end - middle - 2).Trim()) is { } address) label.SetValue(UrlProperty, address);
                if (size is { } fontSize) label.FontSize = fontSize;
                inlines.Add(label);
                plain.Append(run);
                run.Clear();
                index = end;
                continue;
            }
            run.Append(c);
        }
        Flush();
        return plain.ToString();
    }

    /// <summary>The address of the link under a point of the block (in the block's own coordinates), or null.</summary>
    public static string? LinkAt(SelectableTextBlock block, Point point)
    {
        if (block.Inlines is not { Count: > 0 } inlines) return null;
        var layout = block.TextLayout;
        var hit = layout.HitTestPoint(new Point(point.X - block.Padding.Left, point.Y - block.Padding.Top));
        if (!hit.IsInside) return null;
        var start = 0;
        foreach (var inline in inlines)
        {
            var length = inline switch { Run run => run.Text?.Length ?? 0, LineBreak => Environment.NewLine.Length, _ => 0 };
            if (hit.TextPosition < start + length) return inline is Run linked ? linked.GetValue(UrlProperty) : null;
            start += length;
        }
        return null;
    }
}