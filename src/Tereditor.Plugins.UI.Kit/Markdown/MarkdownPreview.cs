using System.Diagnostics;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Markdig;
using Markdig.Extensions.Alerts;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.Plugins.UI.Kit.Markdown;

public sealed partial class MarkdownPreview : ScrollViewer, IDisposable
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().UseYamlFrontMatter().Build();
    private static readonly HttpClient Images = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, Control> anchors = [];
    private readonly MarkdownContext context;
    private readonly string path;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<IDisposable> loadedImages = [];
    private readonly List<(Border Holder, string Text)> diagrams = [];
    private ThemeManifest? diagramTheme;
    private readonly bool renderDiagrams;
    private string? diffMark;
    private readonly TableZoomStore tableZoom = new();
    private int tableCount;
    public MarkdownDocument Document { get; }

    public MarkdownPreview(string text, string path, MarkdownContext context)
        : this(Parse(text), path, context, frontmatter: Frontmatter.Parse(text)) { }

    /// <summary>
    /// Renders an already parsed document, so callers can parse large sources off the UI thread. The frontmatter
    /// renders as a properties block; a rendered diff passes the original side's as <paramref name="previousFrontmatter"/>
    /// so changed properties carry the same marks as the prose.
    /// </summary>
    public MarkdownPreview(MarkdownDocument document, string path, MarkdownContext context,
        bool renderDiagrams = true, DiffFocus? focus = null, FrontmatterBlock? frontmatter = null, FrontmatterBlock? previousFrontmatter = null,
        bool progressive = false)
    {
        this.context = context; this.path = path; this.renderDiagrams = renderDiagrams;
        Name = "MarkdownPreview";
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        Document = document;
        var body = new StackPanel
        {
            Spacing = 0,
            Margin = new Thickness(24, 16),
            MaxWidth = LineWidths.Markdown(context.LineWidth, context.LineWidthBounded, context.FontSize),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Spec = Frontmatter.Spec(frontmatter);
        if (Spec?.Title is { } specTitle)
        {
            SpecTitle = Ui.Text(specTitle, Ui.TextBrush, 24);
            SpecTitle.Name = "SpecTitle";
            SpecTitle.FontWeight = FontWeight.SemiBold;
            SpecTitle.TextWrapping = TextWrapping.Wrap;
            SpecTitle.Margin = new Thickness(0, 0, 0, 12);
            body.Children.Add(SpecTitle);
        }
        if (frontmatter is not null || previousFrontmatter is not null)
        {
            var properties = Properties(frontmatter, previousFrontmatter);
            if (Document.OfType<YamlFrontMatterBlock>().FirstOrDefault() is { } yaml) Sourced(properties, yaml, selection: false);
            body.Children.Add(properties);
        }
        IEnumerator<Control>? rest = null;
        if (focus is not null) RenderFocused(body, focus);
        else if (!progressive) body.Children.AddRange(RenderBlocks(Document, chunk: true));
        else
        {
            rest = RenderBlocks(Document, chunk: true).GetEnumerator();
            if (!RenderSlice(rest, body.Children)) { rest.Dispose(); rest = null; }
        }
        var lastBottom = body.Children.Count > 0 ? body.Children[^1].Margin.Bottom : 0;
        CollapseMargins(body);
        Content = body.Children.Count > VirtualizeAbove || chunked || rest is not null ? new MarkdownBlockList(body, lastBottom) : body;
        WireSelection();
        selection.Refresh();
        if (rest is not null) Dispatcher.UIThread.Post(() => RenderMore(rest), DispatcherPriority.Background);
        else RenderComplete = true;
    }

    // One slice of progressive rendering: long enough to make progress, short enough not to hold the UI thread.
    private static readonly TimeSpan RenderBudget = TimeSpan.FromMilliseconds(8);

    /// <summary>
    /// False until a progressive preview has built every block; <see cref="Rendered"/> fires when it has. Until then
    /// only the blocks rendered so far answer <see cref="LineOffset"/>, anchors and selection.
    /// </summary>
    public bool RenderComplete { get; private set; }

    /// <summary>Raised once a progressive preview has built its last block.</summary>
    public event Action? Rendered;

    private static bool RenderSlice(IEnumerator<Control> blocks, ICollection<Control> into)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < RenderBudget)
        {
            if (!blocks.MoveNext()) return false;
            into.Add(blocks.Current);
        }
        return true;
    }

    // Builds the next slice of a progressive preview's blocks and appends them below those already in the list.
    private void RenderMore(IEnumerator<Control> blocks)
    {
        if (lifetime.IsCancellationRequested || Content is not MarkdownBlockList list) { blocks.Dispose(); return; }
        var added = new List<Control>();
        var more = RenderSlice(blocks, added);
        if (added.Count > 0)
        {
            list.Append(added);
            selectionCatalog = null;
            foreach (var text in added.SelectMany(control => control.GetLogicalDescendants().Prepend(control)).OfType<SelectableTextBlock>())
                if (observedSelection.Add(text)) text.PropertyChanged += SelectionMoved;
        }
        if (more) { Dispatcher.UIThread.Post(() => RenderMore(blocks), DispatcherPriority.Background); return; }
        blocks.Dispose();
        RenderComplete = true;
        Rendered?.Invoke();
    }

    /// <summary>Raised with the selected text whenever a selection in the rendered document changes; empty when cleared.</summary>
    public event Action<string>? SelectionChanged;

    private void SelectionMoved(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not SelectableTextBlock text || (e.Property != SelectableTextBlock.SelectionStartProperty && e.Property != SelectableTextBlock.SelectionEndProperty)) return;
        selection.Track(text);
        if (e.Property != SelectableTextBlock.SelectionEndProperty || text is DocumentText { Restoring: true }) return;
        SelectionChanged?.Invoke(Words(text));
    }

    /// <summary>Parses Markdown with the pipeline every preview uses.</summary>
    public static MarkdownDocument Parse(string text) => Markdig.Markdown.Parse(text, Pipeline);

    public SpecIdentity? Spec { get; }

    /// <summary>A spec's frontmatter title, drawn above its properties; an element, not a heading in the source.</summary>
    public TextBlock? SpecTitle { get; }

    /// <summary>The document's headings in order, with the anchor each renders under and its zero-based source line.</summary>
    public IEnumerable<(int Level, string Text, string Id, int Line)> Headings =>
        Document.Descendants<HeadingBlock>().Select(heading => (heading.Level, Plain(heading.Inline ?? new ContainerInline()), heading.GetAttributes().Id ?? "", heading.Line));

    public void ScrollToTitle()
    {
        if (SpecTitle is { } title) { RevealBlock(title); title.BringIntoView(); }
    }

    public void ScrollToAnchor(string? id)
    {
        if (id is not null && anchors.TryGetValue(Uri.UnescapeDataString(id.TrimStart('#')), out var control))
        {
            RevealBlock(control);
            control.BringIntoView();
        }
    }

    internal IEnumerable<SelectableTextBlock> TextBlocks() =>
        (Content is MarkdownBlockList list ? list.Blocks : [(Control)Content!])
        .SelectMany(control => control.GetLogicalDescendants().Prepend(control)).OfType<SelectableTextBlock>();

    internal void RevealBlock(Control control)
    {
        if (control is SelectableTextBlock block && selection.IndexOf(block) == int.MaxValue)
        {
            selectionCatalog = null;
            selection.Refresh();
        }
        (Content as MarkdownBlockList)?.Reveal(control);
    }

    private Control Render(Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = Paragraph(heading.Inline, heading.Level switch { 1 => 24, 2 => 20, 3 => 18, 4 => 16, 5 => 14, _ => 12 }, FontWeight.SemiBold);
                title.LineHeight = title.FontSize * 1.25;
                title.FontWeight = FontWeight.SemiBold; title.Foreground = heading.Level == 6 ? Ui.Muted : Ui.TextBrush;
                title.Margin = new Thickness(0, heading.Level == 1 ? 0 : heading.Level == 2 ? 24 : heading.Level <= 4 ? 16 : 12,
                    0, heading.Level <= 2 ? 12 : heading.Level <= 4 ? 8 : 4);
                var anchor = heading.GetAttributes().Id ?? "";
                if (anchor.Length > 0) anchors[anchor] = title;
                if (heading.Level > 2) return title;
                var margin = title.Margin;
                title.Margin = new(0);
                return new Border
                {
                    Child = title,
                    BorderBrush = Ui.BorderBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 0, 0, 4),
                    Margin = margin
                };
            case ParagraphBlock paragraph:
                var content = Paragraph(paragraph.Inline, context.FontSize);
                content.Margin = new Thickness(0, 12);
                return content;
            case FencedCodeBlock fence when renderDiagrams && string.Equals(fence.Info?.Trim(), "mermaid", StringComparison.OrdinalIgnoreCase):
                return Mermaid(fence.Lines.ToString());
            case CodeBlock code:
                return CodeFrame(code.Lines.ToString());
            case ListBlock list:
                var items = new StackPanel { Spacing = 4, Margin = new Thickness(0, 12) };
                foreach (var row in ListRows(list)) items.Children.Add(row());
                return items;
            case Table table:
                var grid = new Grid();
                var rows = table.OfType<TableRow>().ToArray();
                var columns = rows.Select(row => row.Count).DefaultIfEmpty(0).Max();
                for (var column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new(GridLength.Auto));
                for (var row = 0; row < rows.Length; row++)
                {
                    grid.RowDefinitions.Add(new(GridLength.Auto));
                    for (var column = 0; column < rows[row].Count; column++) Ui.Place(grid, TableCellView(rows[row], row, column), row, column);
                }
                return new ZoomableTable(tableZoom, tableCount++, grid, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto) { Margin = new Thickness(0, 12) };
            case AlertBlock alert:
                var kind = alert.Kind.ToString().ToLowerInvariant();
                var color = kind switch { "note" => Ui.Info, "tip" => Ui.Success, "warning" => Ui.Warning, "caution" => Ui.Danger, _ => Ui.Accent };
                var iconName = kind switch { "note" => "alertInfo", "tip" => "alertTip", "warning" => "alertWarning", "caution" => "alertCaution", _ => "alertImportant" };
                var callout = Container(alert);
                foreach (var paragraph in callout.Children) paragraph.Margin = new Thickness(0, 4);
                var alertTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 0, 4) };
                alertTitle.Children.Add(Ui.Icon(iconName, color, 16));
                var alertLabel = Typography.Apply(Ui.Text(char.ToUpperInvariant(kind[0]) + kind[1..], color), Typography.TitleDialog);
                alertTitle.Children.Add(alertLabel);
                callout.Children.Insert(0, alertTitle);
                callout.Children[^1].Margin = new Thickness(0, 4, 0, 0);
                return new Border
                {
                    Child = callout,
                    Name = "MarkdownAlert",
                    Tag = kind,
                    BorderBrush = color,
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Background = kind switch { "note" => Ui.InfoWash, "tip" => Ui.SuccessWash, "warning" => Ui.WarningWash, "caution" => Ui.DangerWash, _ => Ui.PrimarySubtle },
                    CornerRadius = new CornerRadius(0, 4, 4, 0),
                    Padding = new Thickness(12, 8),
                    Margin = new Thickness(0, 12)
                };
            case QuoteBlock quote:
                var contentsQuote = Container(quote);
                foreach (var paragraph in contentsQuote.GetLogicalDescendants().OfType<SelectableTextBlock>().Where(text => text.FontWeight != FontWeight.SemiBold))
                {
                    paragraph.Foreground = Ui.Muted;
                    foreach (var strong in paragraph.Inlines?.OfType<Run>().Where(run => run.FontWeight == FontWeight.Medium) ?? [])
                        strong.Foreground = Ui.TextBrush;
                }
                return new Border
                {
                    Child = contentsQuote,
                    BorderBrush = Ui.PrimaryMuted,
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(12, 0, 0, 0),
                    Margin = new Thickness(0, 12)
                };
            case HtmlBlock html:
                return Html(html.Lines.ToString());
            case ThematicBreakBlock:
                return new Border { Height = 1, Background = Ui.BorderBrush, Margin = new Thickness(0, 24) };
            case ContainerBlock container:
                return Container(container);
            default:
                return new Border();
        }
    }

    // One builder per item, each with the number it has in the whole list.
    private List<Func<Control>> ListRows(ListBlock list)
    {
        var rows = new List<Func<Control>>();
        var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var task = item.OfType<ParagraphBlock>().FirstOrDefault()?.Inline?.FirstChild as TaskList;
            var label = task is not null ? null : list.IsOrdered ? $"{number++}." : "•";
            rows.Add(() =>
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition(context.FontSize * 1.6, GridUnitType.Pixel));
                row.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                if (label is not null)
                {
                    var marker = Ui.Text(label, Ui.TextBrush, context.FontSize);
                    marker.VerticalAlignment = VerticalAlignment.Top;
                    marker.LineHeight = context.FontSize * 1.6;
                    marker.Margin = new Thickness(0, 2, 0, 0);
                    Ui.Place(row, marker);
                }
                var contents = Container(item); contents.Margin = new Thickness(0);
                foreach (var child in contents.Children) child.Margin = new Thickness(0, 2);
                Ui.Place(row, contents, 0, label is not null ? 1 : 0);
                if (label is null) Grid.SetColumnSpan(contents, 2);
                return row;
            });
        }
        return rows;
    }

    private StackPanel Container(ContainerBlock block)
    {
        var panel = new StackPanel();
        panel.Children.AddRange(RenderBlocks(block));
        CollapseMargins(panel);
        return panel;
    }

    private static void CollapseMargins(StackPanel panel)
    {
        var previousBottom = 0d;
        for (var index = 0; index < panel.Children.Count; index++)
        {
            var child = panel.Children[index];
            var margin = child.Margin;
            child.Margin = new(margin.Left, index == 0 ? 0 : Math.Max(0, margin.Top - previousBottom), margin.Right,
                index == panel.Children.Count - 1 ? 0 : margin.Bottom);
            previousBottom = margin.Bottom;
        }
    }

    private SelectableTextBlock Paragraph(ContainerInline? inline, double size, FontWeight? weight = null)
    {
        var text = new DocumentText
        {
            Foreground = Ui.TextBrush,
            FontSize = size,
            FontWeight = weight ?? Ui.InterfaceWeight,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = size * 1.6
        };
        diffMark = null;
        if (inline is not null)
        {
            if (inline.Descendants().Any(child => child is LinkInline ||
                child is HtmlInline html && HtmlTokens(html.Tag) is [{ Tag: "img", Closing: false }]))
                text.ClearValue(TextBlock.LineHeightProperty);
            AddInline(text.Inlines!, inline, weight ?? Ui.InterfaceWeight, FontStyle.Normal, false);
        }
        return text;
    }

    private void AddInline(InlineCollection target, ContainerInline container, FontWeight weight, FontStyle style, bool strike)
    {
        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(Mark(new Run(literal.Content.ToString())
                    {
                        FontWeight = weight,
                        FontStyle = style,
                        TextDecorations = strike ? TextDecorations.Strikethrough : null
                    }));
                    break;
                case HtmlInline html when DiffTag().Match(html.Tag) is { Success: true } tag:
                    diffMark = tag.Groups[1].Success ? null : tag.Groups[2].Value;
                    break;
                case HtmlInline html when HtmlTokens(html.Tag) is [{ Tag: "img", Closing: false } picture] && HtmlImage(picture, HorizontalAlignment.Left) is { } inlinePicture:
                    target.Add(new InlineUIContainer(inlinePicture));
                    break;
                case HtmlInline html when HtmlTokens(html.Tag) is [{ Tag: "br" }]:
                    target.Add(new Run("\n"));
                    break;
                case EmphasisInline emphasis:
                    AddInline(target, emphasis,
                        emphasis.DelimiterCount >= 2 && emphasis.DelimiterChar != '~' ? FontWeight.Medium : weight,
                        emphasis.DelimiterCount == 1 ? FontStyle.Italic : style, emphasis.DelimiterChar == '~' || strike);
                    break;
                case CodeInline code:
                    target.Add(Mark(new Run(code.Content) { FontFamily = Ui.CodeFont, Foreground = Ui.TextBrush, FontSize = context.FontSize - 1 }));
                    break;
                case LineBreakInline line:
                    target.Add(new Run(line.IsHard ? "\n" : " "));
                    break;
                case LinkInline link when link.IsImage:
                    var holder = new Border { Child = Ui.Text(Plain(link)), Margin = new Thickness(0, 8), MaxWidth = 800 };
                    target.Add(new InlineUIContainer(holder));
                    _ = LoadImageAsync(holder, link.Url ?? "");
                    break;
                case LinkInline link when ResolveLink(path, link.Url ?? "") is null:
                    // A target outside the worktree, or one that does not decode, is shown as the text it is.
                    AddInline(target, link, weight, style, strike);
                    break;
                case LinkInline link:
                    var url = link.Url ?? "";
                    var button = LinkButton(LinkLabel(link, weight, style));
                    ToolTip.SetTip(button, url);
                    button.Click += (_, _) => Follow(url);
                    button.CopyTarget = () => CopiedLink(url);
                    target.Add(new InlineUIContainer(MarkLink(button, strike)));
                    break;
                case AutolinkInline autolink:
                    var address = autolink.IsEmail && !autolink.Url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? "mailto:" + autolink.Url : autolink.Url;
                    var auto = LinkButton(LinkText(autolink.Url, weight, style));
                    ToolTip.SetTip(auto, address);
                    auto.Click += (_, _) => Follow(address);
                    auto.CopyTarget = () => CopiedLink(address);
                    target.Add(new InlineUIContainer(MarkLink(auto, strike)));
                    break;
                case TaskList task:
                    target.Add(new Run(task.Checked ? "☑ " : "☐ "));
                    break;
                case ContainerInline nested:
                    AddInline(target, nested, weight, style, strike);
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run(entity.Transcoded.ToString()));
                    break;
            }
        }
    }

    // A rendered diff marks removed and added words inside a link's label as it does in prose; a label without marks is plain text.
    private TextBlock LinkLabel(LinkInline link, FontWeight weight, FontStyle style)
    {
        if (!link.Descendants().OfType<HtmlInline>().Any(html => DiffTag().IsMatch(html.Tag))) return LinkText(Plain(link), weight, style);
        var label = LinkText("", weight, style);
        label.ClearValue(TextBlock.TextProperty);
        var outer = diffMark;
        AddInline(label.Inlines!, link, weight, style, false);
        diffMark = outer;
        // A link's label is a plain text block, which paints a run's background and not its fill. The selection
        // clears that background while the link is selected (DocumentText).
        foreach (var run in label.Inlines!.OfType<Run>()) run.Background = FilledTextBlock.GetFill(run);
        return label;
    }

    private MarkdownLink MarkLink(MarkdownLink link, bool strike)
    {
        var text = (TextBlock)link.Content!;
        if (strike || diffMark == "del") text.TextDecorations = TextDecorations.Strikethrough;
        if (diffMark is { } mark)
        {
            var color = mark == "ins" ? Ui.Success : Ui.Danger;
            text.Classes.Add(mark);
            text.Foreground = color;
            text.Background = mark == "ins" ? Ui.SuccessWash : Ui.DangerWash;
        }
        return link;
    }

    // Rendered diffs mark merged insertions and deletions the way the reference styles <ins> and <del>.
    private Run Mark(Run run)
    {
        if (diffMark is null) return run;
        run.Classes.Add(diffMark);
        run.Foreground = diffMark == "ins" ? Ui.Success : Ui.Danger;
        FilledTextBlock.SetFill(run, diffMark == "ins" ? Ui.SuccessWash : Ui.DangerWash);
        if (diffMark == "del") run.TextDecorations = TextDecorations.Strikethrough;
        return run;
    }

    [GeneratedRegex(@"^<(/)?(ins|del)>$", RegexOptions.IgnoreCase)]
    private static partial Regex DiffTag();

    private static string Plain(ContainerInline inline)
    {
        var text = new System.Text.StringBuilder();
        for (var child = inline.FirstChild; child is not null; child = child.NextSibling)
        {
            if (child is LiteralInline literal) text.Append(literal.Content);
            else if (child is CodeInline code) text.Append(code.Content);
            else if (child is ContainerInline nested) text.Append(Plain(nested));
        }
        return text.ToString();
    }

    private void Follow(string url)
    {
        if (url.StartsWith('#')) { ScrollToAnchor(url); return; }
        if (context.OpenLink?.Invoke(url) == true) return;
        // A leading slash is the worktree root, not a file URI.
        if (!url.StartsWith('/') && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is "https" or "http" or "mailto") Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return;
        }
        if (ResolveLink(path, url) is { } target) context.Navigate(target, url.Split('#', 2) is [_, var anchor] ? anchor : null);
    }

    /// <summary>
    /// What "Copy link" copies: a web or other absolute address as written; for a relative link the worktree-relative file
    /// the preview opens, with its anchor; for an anchor alone, this document's path and the anchor when the context says
    /// the path is a workspace file, else the anchor as written.
    /// </summary>
    internal string CopiedLink(string url)
    {
        if (url.StartsWith('#')) return context.DocumentIsWorkspaceFile && path.Length > 0 ? path + url : url;
        if (!url.StartsWith('/') && Uri.TryCreate(url, UriKind.Absolute, out _)) return url;
        if (ResolveLink(path, url) is not { } target) return url;
        return url.Split('#', 2) is [_, var anchor] ? target + "#" + anchor : target;
    }

    /// <summary>
    /// The worktree-relative file a relative link in <paramref name="document"/> names, or the link itself when
    /// it is an anchor or an absolute URI. Null means the link cannot be followed: it climbs out of the worktree
    /// or its percent-encoding is malformed.
    /// </summary>
    public static string? ResolveLink(string document, string url)
    {
        if (url.StartsWith('#') || !url.StartsWith('/') && Uri.TryCreate(url, UriKind.Absolute, out _)) return url;
        var file = url.Split('#', 2)[0];
        if (MalformedEscape().IsMatch(file)) return null;
        file = Uri.UnescapeDataString(file).Replace('\\', '/');
        if (file.Contains('\0')) return null;
        var segments = new List<string>();
        if (!file.StartsWith('/')) segments.AddRange((Path.GetDirectoryName(document) ?? "").Split('/', '\\').Where(part => part.Length > 0));
        foreach (var part in file.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") segments.Add(part);
            else if (segments.Count == 0) return null;
            else segments.RemoveAt(segments.Count - 1);
        }
        return string.Join('/', segments);
    }

    [GeneratedRegex("%(?![0-9A-Fa-f]{2})")]
    private static partial Regex MalformedEscape();

    private Border CodeFrame(string text)
    {
        var source = Code(text);
        var codeBody = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var copy = Ui.Button("Copy", () => _ = CopyAsync(text), "check");
        copy.VerticalAlignment = VerticalAlignment.Top;
        copy.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(copy, 1);
        codeBody.Children.Add(new ScrollViewer { Content = source, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        codeBody.Children.Add(copy);
        return new Border
        {
            Child = codeBody,
            Background = Ui.Elevated,
            Padding = new Thickness(12),
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new(4),
            Margin = new Thickness(0, 12)
        };
    }

    private Control Mermaid(string text)
    {
        var holder = new Border { Margin = new Thickness(0, 12), Child = Ui.Text("Rendering diagram…", Ui.Muted, 12) };
        diagrams.Add((holder, text));
        _ = FirstAsync();
        return holder;

        async Task FirstAsync()
        {
            drawing++;
            try { await LoadMermaidAsync(holder, text); }
            finally { if (--drawing == 0) DiagramsDrawn?.Invoke(); }
        }
    }

    private int drawing;

    /// <summary>Whether a Mermaid block still shows its placeholder.</summary>
    internal bool DrawsDiagrams => drawing > 0;

    /// <summary>Raised on the UI thread when the last Mermaid block has its diagram or its failure.</summary>
    internal event Action? DiagramsDrawn;

    private async Task LoadMermaidAsync(Border holder, string text)
    {
        var theme = diagramTheme = Ui.Theme;
        var options = MermaidRenderer.Options();
        MermaidRenderer.Result result;
        SvgSource? svg = null;
        DiagramText? diagramText = null;
        try
        {
            result = await MermaidRenderer.RenderAsync(text, options, lifetime.Token);
            if (result.Svg is { } sourceSvg)
            {
                (svg, diagramText) = await Task.Run(() =>
                {
                    var loaded = SvgSource.LoadFromSvg(sourceSvg);
                    return (loaded, DiagramText.From(loaded.Svg?.Model, MermaidRenderer.IsTreeView(sourceSvg)));
                }, lifetime.Token);
            }
        }
        catch (OperationCanceledException) { return; }
        if (lifetime.IsCancellationRequested || theme != diagramTheme) { svg?.Dispose(); return; }
        if (result.Error is { } error || svg?.Picture is not { } picture)
        {
            var failure = new StackPanel { Name = "MermaidError", Spacing = 4 };
            svg?.Dispose();
            var message = Ui.Text("Diagram failed to render: " + (result.Error ?? "the SVG could not be read."), Ui.Danger, 12);
            message.TextWrapping = TextWrapping.Wrap;
            var source = CodeFrame(text);
            source.Margin = new Thickness(0);
            failure.Children.Add(message); failure.Children.Add(source);
            holder.Child = failure;
            (Content as MarkdownBlockList)?.ContentChanged();
            selectionCatalog = null;
            return;
        }
        loadedImages.Add(svg);
        var fullscreen = new Button
        {
            Name = "MermaidFullscreen",
            Content = Ui.Icon("fullscreen", size: 16),
            Padding = new Thickness(4),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4)
        };
        AutomationProperties.SetName(fullscreen, "View diagram full screen");
        ToolTip.SetTip(fullscreen, "Full screen");
        fullscreen.Click += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner) MermaidDialog.Show(owner, svg, diagramText, text);
        };
        var diagram = MermaidDialog.Inline(svg, new Size(picture.CullRect.Width, picture.CullRect.Height), fullscreen, diagramText, text);
        holder.Child = diagram;
        (Content as MarkdownBlockList)?.ContentChanged();
    }

    private async Task LoadImageAsync(Border holder, string url, bool clicked = false)
    {
        if (!clicked && context.WebImagesOnClick && Uri.TryCreate(url, UriKind.Absolute, out var web) && web.Scheme is "https" or "http")
        {
            var load = Ui.Button("Load image from " + web.Host, () => _ = LoadImageAsync(holder, url, clicked: true));
            load.Name = "MarkdownWebImage";
            ToolTip.SetTip(load, url);
            holder.Child = load;
            return;
        }
        try
        {
            byte[] data;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                if (uri.Scheme is not ("https" or "http")) throw new IOException($"Images load from http(s) or workspace files, not {uri.Scheme}:.");
                using var response = await Images.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, lifetime.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > 8 * 1024 * 1024) throw new IOException("Image too large.");
                using var stream = await response.Content.ReadAsStreamAsync(lifetime.Token);
                using var memory = new MemoryStream();
                var buffer = new byte[8192];
                int count;
                while ((count = await stream.ReadAsync(buffer, lifetime.Token)) > 0)
                {
                    if (memory.Length + count > 8 * 1024 * 1024) throw new IOException("Image too large.");
                    memory.Write(buffer, 0, count);
                }
                data = memory.ToArray();
            }
            else
            {
                var relative = Path.GetFullPath(Path.Combine("/", Path.GetDirectoryName(path) ?? "", Uri.UnescapeDataString(url))).TrimStart('/');
                data = await context.ReadImage(relative, lifetime.Token) ?? throw new IOException("Not an image.");
            }
            lifetime.Token.ThrowIfCancellationRequested();
            using var bytes = new MemoryStream(data);
            var bitmap = new Bitmap(bytes);
            loadedImages.Add(bitmap);
            var image = new Image { Name = "MarkdownImage", Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 800 };
            IDisposable? width = null;
            image.AttachedToVisualTree += (_, _) => width = image.FindAncestorOfType<SelectableTextBlock>() is { } text
                ? image.Bind(Image.MaxWidthProperty, text.GetObservable(BoundsProperty, bounds => bounds.Width))
                : null;
            image.DetachedFromVisualTree += (_, _) => { width?.Dispose(); width = null; };
            holder.Child = image;
            (Content as MarkdownBlockList)?.ContentChanged();
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            if (lifetime.IsCancellationRequested) return;
            // Never a silent gap: say which image failed and why.
            var message = Ui.Text($"Image not shown: {url} ({error.Message})", Ui.Danger, 12);
            message.Name = "MarkdownImageError";
            holder.Child = message;
            (Content as MarkdownBlockList)?.ContentChanged();
        }
    }

    private async Task CopyAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null) await clipboard.SetTextAsync(text);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Ui.ThemeChanged += RethemeDiagrams;
        if (diagramTheme is not null && diagramTheme != Ui.Theme) RethemeDiagrams();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Ui.ThemeChanged -= RethemeDiagrams;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Mermaid bakes its colours into the SVG, so a theme swap renders each diagram again.</summary>
    private void RethemeDiagrams()
    {
        foreach (var (holder, text) in diagrams) _ = LoadMermaidAsync(holder, text);
    }

    public void Dispose()
    {
        Ui.ThemeChanged -= RethemeDiagrams;
        lifetime.Cancel();
        foreach (var image in loadedImages) image.Dispose();
        loadedImages.Clear();
    }

    public static SelectableTextBlock Code(string text)
    {
        var block = new DocumentText
        {
            FontFamily = Ui.CodeFont,
            FontSize = Typography.CodeDocument.FontSize,
            Foreground = Ui.TextBrush,
            TextWrapping = TextWrapping.NoWrap,
            LineHeight = Typography.CodeDocument.LineHeight
        };
        var lines = text.Split('\n');
        // Runs collect detached and attach once: every run added to an attached collection re-invalidates the block.
        var runs = new InlineCollection();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var cursor = 0;
            foreach (Match match in Regex.Matches(line, @"(""[^""]*""|'[^']*'|//.*$|\b(?:class|public|private|return|var|using|const|function|async|await|if|else|true|false|null)\b|\b\d+\b)"))
            {
                runs.Add(new Run(line[cursor..match.Index]));
                runs.Add(new Run(match.Value)
                {
                    Foreground = match.Value.StartsWith("//", StringComparison.Ordinal) ? Ui.Hint :
                    match.Value.StartsWith('"') || match.Value.StartsWith('\'') ? Ui.Success : Ui.Accent
                });
                cursor = match.Index + match.Length;
            }
            runs.Add(new Run(index < lines.Length - 1 ? line[cursor..] + "\n" : line[cursor..]));
        }
        block.Inlines = runs;
        return block;
    }
}