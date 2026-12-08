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
/// Other markup shows as written. Colors are inherited, so text inside a primary button takes the button's text color.
/// </summary>
internal static class A2uiText
{
    public const double BaseSize = 13;

    /// <summary>The address a link label opens; set on the label's run.</summary>
    public static readonly AttachedProperty<string?> UrlProperty = AvaloniaProperty.RegisterAttached<Run, string?>("Url", typeof(A2uiText));

    private static readonly double[] HeadingSizes = [22, 19, 16, 14, 13];

    /// <summary>Fills a text block's inlines from Markdown; returns the plain text for accessibility.</summary>
    public static string Fill(SelectableTextBlock block, string text)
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
            var weight = FontWeight.Normal;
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