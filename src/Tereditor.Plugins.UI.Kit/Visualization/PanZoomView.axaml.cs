using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;

namespace Tereditor.Plugins.UI.Kit.Visualization;

/// <summary>
/// A <see cref="ScrollViewer"/> that can leave unmodified wheel events alone so an inline picture or diagram does not
/// steal vertical scrolling from the enclosing document or A2UI surface.
/// </summary>
internal sealed class PanZoomScrollViewer : ScrollViewer
{
    internal bool PassPlainWheel { get; set; }

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (PassPlainWheel) return;
        base.OnPointerWheelChanged(e);
    }
}

/// <summary>
/// Shared zoom and pan view for vector diagrams, SVGs and raster pictures: Ctrl/Cmd+wheel, trackpad magnify and touch
/// pinch zoom at the pointer, drag pans, double-click toggles fit and zoomed, and the full-screen button opens a large
/// viewer. Inline views pass plain wheel through so the enclosing surface scrolls as before.
/// </summary>
public sealed partial class PanZoomView : Grid
{
    /// <summary>The zoom scale toggled by a double-click from fit.</summary>
    internal const double DoubleClickScale = 2;

    private readonly PanZoomScrollViewer viewer;
    private readonly Image image;
    private readonly DiagramSelection selection;
    private readonly TextBlock level;
    private readonly bool capped;
    private readonly Action<Window>? openFullscreen;
    private SvgSource? diagram;
    private Bitmap? bitmap;
    private Size natural;
    private bool allowUpscale;
    private string? source;
    private readonly string dialogTitle;
    private double heightCap;
    private double scale = 1;
    private double measuredWidth;
    private double? pinchStart;
    private DiagramText text = DiagramText.Empty;
    private Point? drag;
    private bool dragged;
    private Point? rightDown;
    private bool rightDragged;
    private int? anchor;

    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);

    // Compiled XAML never uses the runtime loader; this public constructor only makes Avalonia register the view (AVLN3001).
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Obsolete("Construct PanZoomView with its picture or diagram.", true)]
    public PanZoomView() => throw new NotSupportedException("PanZoomView needs its picture or diagram.");

    /// <summary>Creates a zoomable view for a decoded raster or vector picture.</summary>
    public PanZoomView(PictureContent picture, bool capped = true, double? heightCap = null, string? title = null, Action<Window>? openFullscreen = null)
        : this(capped, heightCap ?? MermaidDialog.InlineCap, title ?? "Image", viewerName: null, imageName: null, customFullscreen: null, openFullscreen)
    {
        Update(picture);
    }

    /// <summary>A navigable diagram; with its text it is selectable and copyable, and with its source it offers that too.</summary>
    internal PanZoomView(SvgSource diagram, bool capped, DiagramText? shown = null, string? source = null,
        double? heightCap = null, string? title = null, string? viewerName = null, string? imageName = null,
        Control? customFullscreen = null, Action<Window>? openFullscreen = null)
        : this(capped, heightCap ?? MermaidDialog.InlineCap, title ?? "Diagram", viewerName, imageName, customFullscreen, openFullscreen)
    {
        this.source = source;
        Update(diagram, shown);
    }

    /// <summary>A navigable raster image for the full-screen viewer.</summary>
    internal PanZoomView(Bitmap bitmap, bool capped, double? heightCap = null, string? title = null, Action<Window>? openFullscreen = null)
        : this(capped, heightCap ?? MermaidDialog.InlineCap, title ?? "Image", viewerName: null, imageName: null, customFullscreen: null, openFullscreen)
    {
        Update(bitmap);
    }

    private PanZoomView(bool capped, double heightCap, string title, string? viewerName, string? imageName, Control? customFullscreen, Action<Window>? openFullscreen)
    {
        this.capped = capped;
        this.heightCap = heightCap;
        dialogTitle = title;
        this.openFullscreen = openFullscreen;
        AvaloniaXamlLoader.Load(this);
        viewer = this.FindControl<PanZoomScrollViewer>("MermaidPanZoom")!;
        image = this.FindControl<Image>("DiagramImage")!;
        selection = this.FindControl<DiagramSelection>("DiagramSelection")!;
        level = this.FindControl<TextBlock>("MermaidZoomLevel")!;
        if (viewerName is not null) viewer.Name = viewerName;
        if (imageName is not null) image.Name = imageName;
        if (capped)
        {
            viewer.PassPlainWheel = true;
            viewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            viewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            viewer.MaxHeight = heightCap;
        }
        Wire("MermaidZoomOut", "subtract", () => Zoom(scale / ZoomGesture.ScaleStep));
        Wire("MermaidZoomIn", "add", () => Zoom(scale * ZoomGesture.ScaleStep));
        Wire("MermaidZoomReset", "arrowGoBack", ResetZoom);
        var buttons = this.FindControl<StackPanel>("DiagramControlButtons")!;
        var fullscreen = this.FindControl<Button>("MermaidFullscreen")!;
        if (customFullscreen is not null)
        {
            buttons.Children.Remove(fullscreen);
            if (customFullscreen is Control control)
            {
                control.Margin = default;
                control.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            }
            buttons.Children.Add(customFullscreen);
        }
        else
        {
            fullscreen.Content = Ui.Icon("fullscreen", size: 16);
            fullscreen.IsVisible = capped;
            AutomationProperties.SetName(fullscreen, dialogTitle == "Diagram" ? "View diagram full screen" : "View image full screen");
            fullscreen.Click += (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is not Window window) return;
                if (this.openFullscreen is not null) { this.openFullscreen(window); return; }
                if (diagram is not null) MermaidDialog.Show(window, diagram, text, source, dialogTitle);
                else if (bitmap is not null) MermaidDialog.Show(window, bitmap, dialogTitle);
            };
        }
        viewer.SizeChanged += (_, _) => Apply();
        viewer.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (!ZoomGesture.IsZoom(e.KeyModifiers)) return;
            Zoom(ZoomGesture.ForWheel(scale, e.Delta.Y), e.GetPosition(viewer));
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        viewer.AddHandler(InputElement.PointerTouchPadGestureMagnifyEvent, (_, e) =>
        {
            if (!double.IsFinite(e.Delta.X)) return;
            Zoom(scale * (1 + e.Delta.X), e.GetPosition(viewer));
            e.Handled = true;
        });
        // Two-finger touch pinch on Android, browser and touchscreens.
        viewer.GestureRecognizers.Add(new PinchGestureRecognizer());
        viewer.AddHandler(InputElement.PinchEvent, (_, e) =>
        {
            if (!double.IsFinite(e.Scale) || e.Scale <= 0) return;
            pinchStart ??= scale;
            var origin = double.IsFinite(e.ScaleOrigin.X) && double.IsFinite(e.ScaleOrigin.Y)
                ? e.ScaleOrigin
                : new Point(viewer.Viewport.Width / 2, viewer.Viewport.Height / 2);
            Zoom(pinchStart.Value * e.Scale, origin);
            e.Handled = true;
        });
        viewer.AddHandler(InputElement.PinchEndedEvent, (_, e) =>
        {
            pinchStart = null;
            e.Handled = true;
        });
        // Double-tap on touch toggles fit and zoomed; mouse double-click is handled in PointerPressed so it fires once.
        viewer.DoubleTapped += (_, e) =>
        {
            if (e.Pointer.Type == PointerType.Mouse) return;
            ToggleZoom(e.GetPosition(viewer));
            e.Handled = true;
        };
        // A press on a label selects its text, as in a document; anywhere else it pans the drawing. Double-click toggles zoom.
        viewer.PointerPressed += (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Mouse) return;
            var properties = e.GetCurrentPoint(viewer).Properties;
            if (properties.IsRightButtonPressed)
            {
                rightDown = e.GetPosition(viewer);
                rightDragged = false;
                return;
            }
            if (!properties.IsLeftButtonPressed) return;
            viewer.Focus();
            if (e.ClickCount == 2)
            {
                drag = null;
                anchor = null;
                ToggleZoom(e.GetPosition(viewer));
                e.Handled = true;
                return;
            }
            var point = selection.ToPicture(e.GetPosition(selection));
            if (text.RunAt(point, slop: 2) is not null)
            {
                var hit = text.HitTest(point);
                anchor = e.KeyModifiers.HasFlag(KeyModifiers.Shift) && selection.Start != selection.End
                    ? (hit < selection.End ? selection.End : selection.Start)
                    : hit;
                selection.Select(anchor.Value, hit);
            }
            else
            {
                drag = e.GetPosition(viewer);
                dragged = false;
            }
            e.Pointer.Capture(viewer);
            e.Handled = true;
        };
        viewer.PointerMoved += (_, e) =>
        {
            if (rightDown is { } startRight)
            {
                var delta = e.GetPosition(viewer) - startRight;
                if (delta.X * delta.X + delta.Y * delta.Y > 16) rightDragged = true;
            }
            if (anchor is { } start)
            {
                selection.Select(start, text.HitTest(selection.ToPicture(e.GetPosition(selection))));
                return;
            }
            if (drag is not { } from)
            {
                viewer.Cursor = text.Length > 0 && text.RunAt(selection.ToPicture(e.GetPosition(selection)), slop: 2) is not null ? TextCursor : PanCursor;
                return;
            }
            var position = e.GetPosition(viewer);
            viewer.Offset = new Vector(viewer.Offset.X - (position.X - from.X), viewer.Offset.Y - (position.Y - from.Y));
            dragged |= position != from;
            drag = position;
        };
        viewer.PointerReleased += (_, e) =>
        {
            // A plain click beside the labels clears the selection, as clicking a document's margin does.
            if (drag is not null && !dragged) selection.Select(0, 0);
            drag = null;
            anchor = null;
            e.Pointer.Capture(null);
        };
        viewer.PointerCaptureLost += (_, _) => { drag = null; anchor = null; rightDown = null; rightDragged = false; };
        viewer.KeyDown += (_, e) =>
        {
            var keys = Application.Current?.PlatformSettings?.HotkeyConfiguration;
            if (keys is null) return;
            // The platform's gestures, or its command key with the letter, as the app's own shortcuts treat it.
            bool Is(List<KeyGesture> gestures, Key key) => gestures.Any(gesture => gesture.Matches(e)) || e.Key == key && e.KeyModifiers == keys.CommandModifiers;
            if (Is(keys.Copy, Key.C) && selection.Start != selection.End) { _ = CopyAsync(SelectedText); e.Handled = true; }
            else if (Is(keys.SelectAll, Key.A)) { SelectAll(); e.Handled = true; }
        };
        viewer.ContextRequested += (_, e) =>
        {
            if (rightDragged)
            {
                rightDown = null;
                rightDragged = false;
                e.Handled = true;
                return;
            }
            rightDown = null;
            if (text.Length == 0 && source is null) return;
            var selected = SelectedText;
            var menu = new ContextMenu { Name = "MermaidDiagramActions", Placement = PlacementMode.Pointer };
            menu.Items.Add(Ui.Menu("Copy", () => _ = CopyAsync(selected), selected.Length > 0));
            menu.Items.Add(Ui.Menu("Select All", SelectAll, text.Length > 0));
            menu.Items.Add(Ui.Menu("Copy All Text", () => _ = CopyAsync(text.Text(0, text.Length)), text.Length > 0));
            if (source is { Length: > 0 } diagramSource) menu.Items.Add(Ui.Menu(diagramSource.TrimStart().StartsWith('<') ? "Copy SVG Source" : "Copy Mermaid Source", () => _ = CopyAsync(diagramSource)));
            viewer.ContextMenu = menu;
            menu.Open(viewer);
            e.Handled = true;
        };
    }

    /// <summary>The diagram's text runs, in picture coordinates.</summary>
    internal DiagramText Text => text;

    /// <summary>The drawing's bounds in picture coordinates.</summary>
    internal Rect Picture => diagram?.Picture?.CullRect is { } cull ? new Rect(cull.Left, cull.Top, cull.Width, cull.Height) : default;

    /// <summary>The selected diagram text, as it would be copied.</summary>
    internal string SelectedText => text.Text(selection.Start, selection.End);

    /// <summary>The zoom and where the viewport stands in the zoomed drawing.</summary>
    internal (double Scale, Vector Offset) Position => (scale, viewer.Offset);

    /// <summary>The maximum height of an inline viewport.</summary>
    public double HeightCap
    {
        get => heightCap;
        set
        {
            if (heightCap == value) return;
            heightCap = value;
            if (capped) viewer.MaxHeight = value;
            Apply();
        }
    }

    /// <summary>Updates the shown picture while keeping the current zoom and pan state.</summary>
    public void Update(PictureContent picture)
    {
        if (picture.Svg is { } svg)
        {
            source = picture.RawSvg;
            Update(svg, picture.Text);
        }
        else if (picture.Bitmap is { } raster)
        {
            source = null;
            Update(raster);
        }
    }

    /// <summary>Clears the shown image source so its underlying bitmap or SVG can be disposed safely.</summary>
    public void Clear()
    {
        diagram = null;
        bitmap = null;
        source = null;
        natural = default;
        text = DiagramText.Empty;
        image.Source = null;
        selection.Show(DiagramText.Empty, default);
    }

    /// <summary>Takes over the position of the drawing this one replaces, while the middle of the viewport still lies on it; a drawing too small for that is fitted.</summary>
    internal void Restore((double Scale, Vector Offset) held)
    {
        if (held.Scale == 1 && held.Offset == default) return;
        scale = held.Scale;
        Apply();
        UpdateLayout();
        var (extent, port) = (viewer.Extent, viewer.Viewport);
        if (Allows(held.Offset.X, port.Width, extent.Width) && Allows(held.Offset.Y, port.Height, extent.Height)) viewer.Offset = held.Offset;
        else { scale = 1; Apply(); }

        static bool Allows(double offset, double port, double extent) => offset < 1 || offset + port / 2 <= extent;
    }

    /// <summary>Gives the drawing the keyboard, as a press on it does.</summary>
    internal void FocusDrawing() => viewer.Focus();

    internal void SelectAll() => selection.Select(0, text.Length);

    internal void Update(SvgSource drawing, DiagramText? shown)
    {
        diagram = drawing;
        bitmap = null;
        allowUpscale = true;
        natural = drawing.Picture?.CullRect is { Width: > 0, Height: > 0 } cull ? new Size(cull.Width, cull.Height) : new Size(1, 1);
        text = shown ?? DiagramText.Empty;
        image.Source = new SvgImage { Source = drawing };
        selection.Show(text, Picture);
        Apply();
    }

    internal void Update(Bitmap raster)
    {
        diagram = null;
        bitmap = raster;
        allowUpscale = false;
        natural = new Size(Math.Max(1, raster.PixelSize.Width), Math.Max(1, raster.PixelSize.Height));
        text = DiagramText.Empty;
        image.Source = raster;
        selection.Show(DiagramText.Empty, default);
        Apply();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (capped && !double.IsInfinity(availableSize.Width) && availableSize.Width > 0 && Math.Abs(measuredWidth - availableSize.Width) > 0.5)
        {
            measuredWidth = availableSize.Width;
            Apply(availableSize.Width);
        }
        return base.MeasureOverride(availableSize);
    }

    private async Task CopyAsync(string copied)
    {
        if (copied.Length > 0 && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(copied);
    }

    private void Wire(string name, string icon, Action action)
    {
        var button = this.FindControl<Button>(name)!;
        button.Content = Ui.Icon(icon, size: 16);
        button.Click += (_, _) => action();
    }

    private void ResetZoom()
    {
        scale = 1;
        viewer.Offset = default;
        Apply();
    }

    private void ToggleZoom(Point at)
    {
        if (Math.Abs(scale - 1) < 0.01) Zoom(DoubleClickScale, at);
        else ResetZoom();
    }

    private void Zoom(double requested, Point? at = null)
    {
        var previous = scale;
        var next = ZoomGesture.Clamp(requested);
        if (Math.Abs(next - previous) < 1e-9) return;
        var oldOffset = viewer.Offset;
        scale = next;
        Apply();
        if (at is { } point && viewer.Viewport.Width > 0 && viewer.Viewport.Height > 0)
        {
            UpdateLayout();
            var ratio = next / previous;
            var x = (oldOffset.X + point.X) * ratio - point.X;
            var y = (oldOffset.Y + point.Y) * ratio - point.Y;
            var maxX = Math.Max(0, viewer.Extent.Width - viewer.Viewport.Width);
            var maxY = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
            viewer.Offset = new Vector(Math.Clamp(x, 0, maxX), Math.Clamp(y, 0, maxY));
        }
    }

    private void Apply(double? overrideWidth = null)
    {
        var viewport = overrideWidth is > 0 ? overrideWidth.Value
            : viewer.Viewport.Width > 0 ? viewer.Viewport.Width
            : viewer.Bounds.Width > 0 ? viewer.Bounds.Width
            : measuredWidth;
        var available = Math.Max(1, viewport > 0 ? viewport : (natural.Width > 0 ? natural.Width : 1));
        var baseWidth = allowUpscale || natural.Width <= 0 ? available : Math.Min(natural.Width, available);
        var ratio = natural.Width > 0 ? natural.Height / natural.Width : 1;
        var baseHeight = Math.Max(1, baseWidth * ratio);
        var nextWidth = Math.Max(1, baseWidth * scale);
        var nextHeight = Math.Max(1, baseHeight * scale);
        if (image.Width != nextWidth) image.Width = nextWidth;
        if (image.Height != nextHeight) image.Height = nextHeight;
        if (capped)
        {
            var windowCap = TopLevel.GetTopLevel(this)?.Bounds.Height is > 0 and var height ? height * 0.6 : heightCap;
            var cap = Math.Min(heightCap, windowCap);
            var nextViewerHeight = Math.Min(baseHeight, cap);
            if (viewer.Height != nextViewerHeight) viewer.Height = nextViewerHeight;
        }
        level.Text = $"{Math.Round(scale * 100)}%";
    }
}