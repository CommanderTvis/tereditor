using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>Full-screen diagram and image viewer: 100% fits the viewer width (never upscaling rasters beyond natural size), with drag panning, pinch, double-click and 25–600% zoom.</summary>
public static class MermaidDialog
{
    public const double InlineCap = 480;

    public static void Show(Window owner, SvgSource diagram) => Show(owner, diagram, null, null);

    /// <summary>Shows a decoded raster or vector picture in the full-screen viewer; <paramref name="onClosed"/> runs when the viewer closes.</summary>
    public static void Show(Window owner, PictureContent picture, string? title = null, Action? onClosed = null)
    {
        if (picture.Svg is { } svg) Show(owner, svg, picture.Text, picture.RawSvg, title ?? "Image", onClosed);
        else if (picture.Bitmap is { } bitmap) Show(owner, bitmap, title ?? "Image", onClosed);
    }

    /// <summary>The full-screen viewer, with the diagram's text selectable when it is given and its source copyable.</summary>
    internal static void Show(Window owner, SvgSource diagram, DiagramText? text, string? source, string title = "Diagram", Action? onClosed = null) =>
        ShowStage(owner, new PanZoomView(diagram, capped: false, text, source, title: title) { Height = 120 }, title, onClosed);

    /// <summary>The full-screen viewer for a raster picture.</summary>
    internal static void Show(Window owner, Bitmap bitmap, string title = "Image", Action? onClosed = null) =>
        ShowStage(owner, new PanZoomView(bitmap, capped: false, title: title) { Height = 120 }, title, onClosed);

    private static void ShowStage(Window owner, PanZoomView stage, string title, Action? onClosed)
    {
        var window = DialogWindow.Create(string.IsNullOrWhiteSpace(title) ? "Image" : title, Math.Max(480, owner.Bounds.Width * 0.95));
        // The viewer fills a fixed fraction of the owner rather than sizing the dialog to its content.
        window.SizeToContent = SizeToContent.Manual;
        window.Height = Math.Max(360, owner.Bounds.Height * 0.9);
        window.CanResize = true;
        // On desktop it stays a resizable owned window; on Android and browser it opens in the window overlay.
        window.InWindow = OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser();
        window.FindControl<StackPanel>("DialogFields")!.Children.Add(stage);
        // Exactly the room the heading leaves: a taller viewer makes the dialog scroll under a drag.
        var body = window.FindControl<ScrollViewer>("DialogFieldsScroll")!;
        body.SizeChanged += (_, _) => stage.Height = Math.Max(120, body.Bounds.Height);
        window.Closed += (_, _) =>
        {
            stage.Clear();
            onClosed?.Invoke();
        };
        _ = window.ShowDialog(owner);
    }

    /// <summary>
    /// The diagram inline in a document: fills the available width, in a box that stops at
    /// <see cref="InlineCap"/> and clips. Zoom scales the drawing at the pointer, never the box; drag pans inside it,
    /// double-click toggles fit and zoomed, and a plain wheel carries on scrolling the document.
    /// </summary>
    public static Control Inline(SvgSource diagram, Size natural, Control fullscreen) =>
        Inline(diagram, natural, fullscreen, null, null);

    internal static Control Inline(SvgSource diagram, Size natural, Control fullscreen, DiagramText? text, string? source) =>
        new PanZoomView(diagram, capped: true, text, source, heightCap: InlineCap, title: "Diagram",
            viewerName: "MermaidInline", imageName: "MermaidDiagram", customFullscreen: fullscreen);
}