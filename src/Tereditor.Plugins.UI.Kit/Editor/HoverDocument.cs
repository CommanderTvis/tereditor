using System.Text;

using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Tereditor.Plugins.UI.Kit.Editor;

/// <summary>
/// A language server's hover, ready to draw: code (fences and inline code) in the editor's monospace font, fences colored
/// like the editor, prose in the interface font. <see cref="Parse"/> loads grammars, so it runs off the UI thread;
/// <see cref="CreateView"/> only builds controls. Links show their text: a tooltip cannot be clicked.
/// </summary>
internal sealed class HoverDocument
{
    /// <summary>Hovers longer than this many characters of source are cut.</summary>
    internal const int MaximumCharacters = 4000;

    private sealed record Span(string Text, bool Code = false, bool Bold = false, bool Italic = false);

    /// <summary>One paragraph, code block or rule. A code block has <paramref name="Styles"/>; a rule has neither.</summary>
    private sealed record Block(IReadOnlyList<Span> Spans, byte[]? Styles = null, int Indent = 0);

    // HTML stays text: a signature such as "List<T>" outside a fence must not vanish as a tag.
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();

    private readonly List<Block> blocks = [];

    private HoverDocument() { }

    /// <summary>
    /// Reads each part as Markdown, or as it is where the server sent plain text. A fence that names no language is read
    /// as the language of <paramref name="path"/>. Null when there is nothing to show.
    /// </summary>
    public static HoverDocument? Parse(IEnumerable<(string Text, bool PlainText)> parts, string path, CancellationToken token)
    {
        var document = new HoverDocument();
        var highlighter = new TextMateHighlighter();
        var left = MaximumCharacters;
        foreach (var (source, plain) in parts)
        {
            var text = source.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n');
            if (string.IsNullOrWhiteSpace(text) || left <= 0) continue;
            if (text.Length > left) text = text[..(char.IsHighSurrogate(text[left - 1]) ? left - 1 : left)] + "…";
            left -= text.Length;
            if (plain) document.blocks.Add(new([new(text)]));
            else document.Add(Markdig.Markdown.Parse(text, Pipeline), highlighter, path, 0, "", token);
        }
        return document.blocks.Count == 0 ? null : document;
    }

    private void Add(MarkdownObject node, TextMateHighlighter highlighter, string path, int indent, string marker, CancellationToken token)
    {
        switch (node)
        {
            case CodeBlock code:
                var text = code.Lines.ToString().TrimEnd('\n');
                if (string.IsNullOrWhiteSpace(text)) return;
                var language = (code as FencedCodeBlock)?.Info ?? "";
                var scope = language.Length == 0 ? null : TextMateHighlighter.FenceScope(language) ?? TextMateHighlighter.PlainText;
                blocks.Add(new([new(text, Code: true)], highlighter.Highlight(text, path, null, token, scope), indent));
                break;
            case ThematicBreakBlock:
                blocks.Add(new([], Indent: indent));
                break;
            case Table table:
                foreach (var row in table.OfType<TableRow>())
                {
                    var cells = new List<Span>();
                    foreach (var cell in row.OfType<TableCell>())
                    {
                        if (cells.Count > 0) cells.Add(new("  |  "));
                        foreach (var paragraph in cell.OfType<LeafBlock>()) Inlines(paragraph.Inline, cells, row.IsHeader, false);
                    }
                    blocks.Add(new(cells, Indent: indent));
                }
                break;
            case LeafBlock leaf:
                var spans = new List<Span>();
                if (marker.Length > 0) spans.Add(new(marker));
                if (leaf.Inline is null) spans.Add(new(leaf.Lines.ToString()));
                else Inlines(leaf.Inline, spans, leaf is HeadingBlock, false);
                if (spans.Any(span => !string.IsNullOrWhiteSpace(span.Text))) blocks.Add(new(spans, Indent: indent));
                break;
            case ListBlock list:
                var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var bullet = list.IsOrdered ? $"{number++}. " : "• ";
                    foreach (var child in item)
                    {
                        Add(child, highlighter, path, indent + 1, bullet, token);
                        bullet = "";
                    }
                }
                break;
            case ContainerBlock container:
                foreach (var child in container) Add(child, highlighter, path, container is QuoteBlock ? indent + 1 : indent, marker, token);
                break;
        }
    }

    private static void Inlines(ContainerInline? container, List<Span> spans, bool bold, bool italic)
    {
        foreach (var inline in container ?? Enumerable.Empty<Markdig.Syntax.Inlines.Inline>())
            switch (inline)
            {
                case CodeInline code: spans.Add(new(code.Content, true, bold, italic)); break;
                case LiteralInline literal: spans.Add(new(literal.Content.ToString(), false, bold, italic)); break;
                case HtmlEntityInline entity: spans.Add(new(entity.Transcoded.ToString(), false, bold, italic)); break;
                case AutolinkInline link: spans.Add(new(link.Url, false, bold, italic)); break;
                case LineBreakInline line: spans.Add(new(line.IsHard ? "\n" : " ", false, bold, italic)); break;
                case EmphasisInline emphasis: Inlines(emphasis, spans, bold || emphasis.DelimiterCount > 1, italic || emphasis.DelimiterCount == 1); break;
                case ContainerInline nested: Inlines(nested, spans, bold, italic); break;
            }
    }

    /// <summary>
    /// The hover's tooltip: its own, because the theme's is too narrow for a signature and a control's other tips keep
    /// the theme's width.
    /// </summary>
    public ToolTip CreateToolTip() => new() { MaxWidth = double.PositiveInfinity, Content = CreateView() };

    /// <summary>The content of a hover tooltip.</summary>
    public Control CreateView()
    {
        var codeFont = EditorFonts.Resolve(EditorFonts.Family) is null ? Ui.CodeFont : new FontFamily(EditorFonts.Family);
        var view = new StackPanel { Name = "LanguageHover", Spacing = 8, MaxWidth = 560 };
        foreach (var block in blocks)
        {
            var margin = new Avalonia.Thickness(block.Indent * 12, 0, 0, 0);
            if (block.Spans.Count == 0)
            {
                view.Children.Add(new Border { Height = 1, Background = Ui.BorderBrush, Margin = margin });
                continue;
            }
            var line = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Margin = margin,
                FontFamily = block.Styles is null ? Ui.InterfaceFont : codeFont
            };
            var inlines = new InlineCollection();
            if (block.Styles is { } styles) Color(inlines, block.Spans[0].Text, styles);
            else
                foreach (var span in block.Spans)
                {
                    var run = new Run(span.Text)
                    {
                        FontWeight = span.Bold ? FontWeight.Bold : Ui.InterfaceWeight,
                        FontStyle = span.Italic ? FontStyle.Italic : FontStyle.Normal
                    };
                    if (span.Code) run.FontFamily = codeFont;
                    inlines.Add(run);
                }
            line.Inlines = inlines;
            view.Children.Add(line);
        }
        return view;
    }

    // Styles hold one role index for every UTF-8 byte of the text.
    private static void Color(InlineCollection inlines, string text, byte[] styles)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var start = 0; start < bytes.Length;)
        {
            var end = start + 1;
            while (end < bytes.Length && styles[end] == styles[start]) end++;
            var role = TextMateHighlighter.Roles[Math.Min(styles[start], TextMateHighlighter.Roles.Length - 1)];
            inlines.Add(new Run(Encoding.UTF8.GetString(bytes, start, end - start)) { Foreground = Ui.SyntaxBrush(role) });
            start = end;
        }
    }
}