using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Svg.Skia;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>
/// A Mermaid diagram drawn in place, for any document that holds Mermaid source (A2UI text; the Markdown preview draws its own the same
/// way): rendered locally off the UI thread in the app's theme colors, again when the theme changes while it shows, inline at its
/// natural width up to the width given (zoom, pan and full screen as <see cref="MermaidDialog.Inline"/>). A diagram that does not render
/// shows why and its source, drawn by <c>sourceView</c>. Nothing is fetched.
/// </summary>
public sealed class MermaidBlock : Border
{
    private readonly string source;
    private readonly Func<string, Control> sourceView;
    private CancellationTokenSource? rendering;
    private SvgSource? shown;
    private ThemeManifest? renderedTheme;

    public MermaidBlock(string source, Func<string, Control> sourceView)
    {
        this.source = source;
        this.sourceView = sourceView;
        Name = "MermaidBlock";
        Child = Ui.Text("Rendering diagram…", Ui.Muted, 12);
        AutomationProperties.SetName(this, "Diagram");
    }

    /// <summary>The Mermaid source this block draws.</summary>
    public string Source => source;

    /// <summary>Raised on the UI thread when the diagram or its failure has replaced what showed.</summary>
    public event Action? Rendered;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Ui.ThemeChanged += Rerender;
        // A block shown again (a list that reuses its rows) renders only when it never did or the theme changed meanwhile.
        if (renderedTheme != Ui.Theme) Rerender();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Ui.ThemeChanged -= Rerender;
        rendering?.Cancel();
        rendering = null;
        // A render canceled before it finished is done again when the block shows again.
        if (shown is null) renderedTheme = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void Rerender()
    {
        rendering?.Cancel();
        var mine = rendering = new CancellationTokenSource();
        renderedTheme = Ui.Theme;
        _ = RenderAsync(mine);
    }

    private async Task RenderAsync(CancellationTokenSource mine)
    {
        var options = MermaidRenderer.Options();
        MermaidRenderer.Result result;
        SvgSource? svg = null;
        DiagramText? diagramText = null;
        try
        {
            result = await MermaidRenderer.RenderAsync(source, options, mine.Token);
            if (result.Svg is { } text)
            {
                (svg, diagramText) = await Task.Run(() =>
                {
                    var loaded = SvgSource.LoadFromSvg(text);
                    return (loaded, DiagramText.From(loaded.Svg?.Model, MermaidRenderer.IsTreeView(text)));
                }, mine.Token);
            }
        }
        catch (OperationCanceledException) { return; }
        if (mine.IsCancellationRequested || !ReferenceEquals(mine, rendering)) { svg?.Dispose(); return; }
        var previous = shown;
        if (result.Error is { } error || svg?.Picture is not { } picture)
        {
            svg?.Dispose();
            shown = null;
            var failure = new StackPanel { Name = "MermaidError", Spacing = 4 };
            var message = Ui.Text("Diagram failed to render: " + (result.Error ?? "the SVG could not be read."), Ui.Danger, 12);
            message.TextWrapping = TextWrapping.Wrap;
            failure.Children.Add(message);
            failure.Children.Add(sourceView(source));
            Child = failure;
        }
        else
        {
            shown = svg;
            var current = svg;
            var currentText = diagramText;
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
                if (TopLevel.GetTopLevel(this) is Window owner) MermaidDialog.Show(owner, current!, currentText, source);
            };
            Child = MermaidDialog.Inline(svg!, new Size(picture.CullRect.Width, picture.CullRect.Height), fullscreen, currentText, source);
        }
        previous?.Dispose();
        Rendered?.Invoke();
    }
}