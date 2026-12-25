using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit.Markdown;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>Renders a visualize tool's diagram, SVG, Markdown or comparison arguments and reports the renderer's verdict.</summary>
public static class VisualizationCard
{
    /// <summary>Creates a drawing; interactive diagrams fill their pane with pan and zoom controls.</summary>
    public static Control Create(JsonElement args, bool interactive = false, Action<string?>? onRender = null)
    {
        if (VisualizationArgs.String(args, "type") == "comparison")
        {
            var options = VisualizationArgs.ComparisonOptions(args.ValueKind == JsonValueKind.Object && args.TryGetProperty("options", out var value) ? value : default);
            var comparison = new VisualizationCardFrame(options.Count == 0 ? null : new ComparisonView(args), interactive, options.Count == 0 ? "(no options)" : null);
            onRender?.Invoke(null);
            return comparison;
        }
        if (VisualizationArgs.String(args, "type") == "markdown")
        {
            var text = VisualizationArgs.String(args, "markdown");
            var title = VisualizationArgs.String(args, "title");
            if (title.Length > 0 && !interactive) text = "# " + title + "\n\n" + text;
            var markdown = new VisualizationCardFrame(text.Length == 0 ? null : new MarkdownPreview(text, "visualize.md",
                new(static (_, _) => ValueTask.FromResult<byte[]?>(null), static (_, _) => { }, Ui.FontSize, 100, false)), false, text.Length == 0 ? "(no markdown)" : null);
            onRender?.Invoke(null);
            return markdown;
        }
        return new VisualizationCardFrame(new DiagramView(args, interactive, onRender), false);
    }

    /// <summary>Runs <paramref name="drawn"/> once every diagram in the card shows, or its failure does: at once when there is none to wait for. A diagram draws only while it is in the tree.</summary>
    public static void WhenDrawn(Control card, Action drawn)
    {
        var done = false;
        var views = card.GetLogicalDescendants().OfType<MermaidView>().ToArray();
        var documents = card.GetLogicalDescendants().OfType<MarkdownPreview>().ToArray();
        foreach (var view in views) view.Rendered += Look;
        foreach (var document in documents) document.DiagramsDrawn += Look;
        Look();

        void Look()
        {
            if (done || views.Any(view => !view.Settled) || documents.Any(document => document.DrawsDiagrams)) return;
            done = true;
            foreach (var view in views) view.Rendered -= Look;
            foreach (var document in documents) document.DiagramsDrawn -= Look;
            drawn();
        }
    }

    /// <summary>
    /// Reads what the user set in a drawing about to be replaced: a diagram's zoom and pan, the scroll position, and the text
    /// marked in a comparison. The result puts it into the new drawing where that still has it: a comparison's options are
    /// matched by name, and marked text must read the same. Call it with the new drawing laid out in the tree; it may still be transparent.
    /// </summary>
    public static Action<Control> Keep(Control card)
    {
        var offset = Scroller(card)?.Offset ?? default;
        var diagram = Diagram(card);
        var position = diagram?.Position;
        var focused = diagram?.IsKeyboardFocusWithin == true;
        var options = Options(card).Select(option => (option.OptionName, Position: Zoomed(option)?.Position)).ToArray();
        var marked = card.GetVisualDescendants().OfType<ComparisonView>().SelectMany(view => view.GetVisualDescendants().OfType<SelectableTextBlock>())
            .FirstOrDefault(block => block.SelectedText.Length > 0);
        var mark = marked is null ? default : (marked.Text, marked.SelectionStart, marked.SelectionEnd, marked.IsFocused, Option: OptionOf(marked));
        return fresh =>
        {
            fresh.UpdateLayout();
            // The keyboard moves over without scrolling anything around the drawing.
            fresh.AddHandler(Control.RequestBringIntoViewEvent, Stay);
            if (position is { } held && Diagram(fresh) is { } drawing)
            {
                drawing.Restore(held);
                if (focused) drawing.FocusDrawing();
            }
            foreach (var (name, zoom) in options)
                if (zoom is { } kept && Options(fresh).FirstOrDefault(option => option.OptionName == name) is { } same) Zoomed(same)?.Restore(kept);
            if (marked is not null && fresh.GetVisualDescendants().OfType<ComparisonView>().SelectMany(view => view.GetVisualDescendants().OfType<SelectableTextBlock>())
                .FirstOrDefault(block => block.Text == mark.Text && OptionOf(block) == mark.Option) is { } again)
            {
                // Focus first: a text block that loses the keyboard drops its selection.
                if (mark.IsFocused) again.Focus();
                (again.SelectionStart, again.SelectionEnd) = (mark.SelectionStart, mark.SelectionEnd);
            }
            if (offset != default && Scroller(fresh) is { } scroller) scroller.Offset = offset;
            fresh.RemoveHandler(Control.RequestBringIntoViewEvent, Stay);
            fresh.UpdateLayout();
        };

        static void Stay(object? sender, RequestBringIntoViewEventArgs args) => args.Handled = true;

        static PanZoomView? Zoomed(Control within) => within.GetVisualDescendants().OfType<PanZoomView>().FirstOrDefault();
        static PanZoomView? Diagram(Control card) => card.GetVisualDescendants().OfType<DiagramView>().FirstOrDefault() is { } view ? Zoomed(view) : null;
        static IEnumerable<ComparisonOptionControl> Options(Control card) => card.GetVisualDescendants().OfType<ComparisonOptionControl>();
        static string? OptionOf(Visual block) => block.FindAncestorOfType<ComparisonOptionControl>()?.OptionName;
        static ScrollViewer? Scroller(Control card) => card.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(viewer => viewer is MarkdownPreview || viewer.Name == "CardScroll" && viewer.IsVisible);
    }

    /// <summary>The one-based source lines of the Markdown blocks a drawing's selection touches, as the Markdown preview of a file reports them; null for other kinds or no mapping.</summary>
    public static (int Start, int End)? SelectedLines(Control card) =>
        card.GetVisualDescendants().OfType<MarkdownPreview>().FirstOrDefault()?.SelectedLines;

    /// <summary>The text the user has selected in a drawing: diagram labels or card text, empty when none.</summary>
    public static string SelectedText(Control card) =>
        card.GetVisualDescendants().Select(control => control switch
        {
            MarkdownPreview preview => preview.SelectedText,
            PanZoomView diagram => diagram.SelectedText,
            SelectableTextBlock block => block.SelectedText,
            _ => ""
        }).FirstOrDefault(text => text.Length > 0) ?? "";
}

internal sealed partial class DiagramView : DockPanel
{
    internal DiagramView(JsonElement args, bool interactive, Action<string?>? onRender)
    {
        AvaloniaXamlLoader.Load(this);
        var heading = this.FindControl<TextBlock>("Heading")!;
        heading.Text = VisualizationArgs.String(args, "title");
        heading.IsVisible = !interactive && heading.Text.Length > 0;
        var svg = VisualizationArgs.String(args, "type") == "svg";
        var source = VisualizationArgs.String(args, svg ? "svg" : "mermaid");
        this.FindControl<ContentControl>("Drawing")!.Content = source.Length == 0
            ? new VisualizationCardFrame(null, false, "(no diagram)")
            : svg ? MermaidView.FromSvg(source, interactive, onRender) : new MermaidView(source, interactive, onRender);
    }
}

internal sealed partial class VisualizationCardFrame : Border
{
    internal VisualizationCardFrame(Control? body, bool scroll, string? note = null)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ContentControl>(scroll ? "ScrolledContent" : "CardContent")!.Content = body;
        this.FindControl<ScrollViewer>("CardScroll")!.IsVisible = scroll && body is not null;
        this.FindControl<ContentControl>("CardContent")!.IsVisible = !scroll && body is not null;
        var empty = this.FindControl<TextBlock>("Empty")!;
        empty.Text = note;
        empty.IsVisible = note is not null;
    }
}