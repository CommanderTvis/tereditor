using System.Runtime.CompilerServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>App-wide behaviour of every <see cref="ScrollViewer"/> behind the quiet scrollbar look in ControlStyles:
/// the scrolling-intent class with its grace period, and directional edge curtains that fade content on clipped edges.</summary>
internal static class QuietScroll
{
    public const string IntentClass = "quiet-scroll-intent";
    public const double Curtain = 16;
    private const double Epsilon = 1;
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(700);
    private static readonly ConditionalWeakTable<ScrollViewer, State> States = [];
    private static bool installed;

    /// <summary>Draws curtains as a gradient in the background's color over the content instead of an opacity mask, where the
    /// background behind the content is one opaque color; elsewhere the mask stays. A mask is a Skia layer the size of the whole
    /// viewport, so this saves GPU scratch memory. Off by default: the desktop app sets it from
    /// <c>TEREDITOR_MEMORY_CURTAIN_OVERLAYS</c> before the first window (performance/memory-budget.md).</summary>
    internal static bool OverlayCurtains { get; set; }

    private sealed class State
    {
        public DispatcherTimer? Timer;
        public (bool Top, bool Bottom, bool Left, bool Right, Rect Bounds) Edges;
        public CurtainOverlay? Overlay;
    }

    public static void Install()
    {
        if (installed) return;
        installed = true;
        ScrollViewer.ScrollChangedEvent.AddClassHandler<ScrollViewer>((viewer, args) =>
        {
            if (args.OffsetDelta != default) MarkScrolling(viewer);
            UpdateCurtains(viewer);
        });
        Visual.BoundsProperty.Changed.AddClassHandler<ScrollContentPresenter>((presenter, _) =>
        {
            if (presenter.TemplatedParent is ScrollViewer viewer) UpdateCurtains(viewer);
        });
        // A theme changes background colors in place: overlays take the new color once the styles have it.
        Ui.ThemeChanged += () => Dispatcher.UIThread.Post(RefreshOverlays, DispatcherPriority.Background);
    }

    private static void RefreshOverlays()
    {
        foreach (var (viewer, state) in States)
        {
            if (state.Overlay is null) continue;
            state.Edges = default;
            UpdateCurtains(viewer);
        }
    }

    private static void MarkScrolling(ScrollViewer viewer)
    {
        var state = States.GetOrCreateValue(viewer);
        viewer.Classes.Add(IntentClass);
        if (state.Timer is null)
        {
            state.Timer = new DispatcherTimer { Interval = Grace };
            state.Timer.Tick += (_, _) =>
            {
                state.Timer.Stop();
                viewer.Classes.Remove(IntentClass);
            };
        }
        state.Timer.Stop();
        state.Timer.Start();
    }

    /// <summary>Curtains are an opacity mask on the content presenter, so they reveal whatever surface lies beneath and never
    /// take pointer input. Only the clipped directions fade; with both axes clipped the vertical edges win. With
    /// <see cref="OverlayCurtains"/> on and one opaque color behind the content, a <see cref="CurtainOverlay"/> draws the same fade instead.</summary>
    private static void UpdateCurtains(ScrollViewer viewer)
    {
        if (viewer.Presenter is not ScrollContentPresenter presenter) return;
        var (offset, viewport, extent) = (viewer.Offset, viewer.Viewport, viewer.Extent);
        var size = presenter.Bounds.Size;
        // The position counts too: an overlay draws at the content's bounds.
        var edges = (offset.Y > Epsilon, offset.Y + viewport.Height < extent.Height - Epsilon,
            offset.X > Epsilon, offset.X + viewport.Width < extent.Width - Epsilon, presenter.Bounds);
        var state = States.GetOrCreateValue(viewer);
        if (state.Edges == edges) return;
        state.Edges = edges;
        var (top, bottom, left, right, _) = edges;
        var vertical = top || bottom;
        var (start, end, length) = vertical ? (top, bottom, size.Height) : (left, right, size.Width);
        var fades = (start || end) && length > 2 * Curtain;
        if (OverlayCurtains && fades && SolidBehind(presenter) is { } color &&
            presenter.Parent is Panel panel && (panel is Grid || panel.GetType() == typeof(Panel)))
        {
            presenter.OpacityMask = null;
            var overlay = state.Overlay;
            if (overlay is null || overlay.Parent != panel)
            {
                if (overlay?.Parent is Panel old) old.Children.Remove(overlay);
                overlay = state.Overlay = new CurtainOverlay(presenter);
                if (panel is Grid grid)
                {
                    Grid.SetRowSpan(overlay, Math.Max(1, grid.RowDefinitions.Count));
                    Grid.SetColumnSpan(overlay, Math.Max(1, grid.ColumnDefinitions.Count));
                }
                // Right above the content and below the scroll bars, as the mask was.
                panel.Children.Insert(panel.Children.IndexOf(presenter) + 1, overlay);
            }
            overlay.Show(color, start, end, vertical);
            return;
        }
        state.Overlay?.Show(null, false, false, vertical);
        presenter.OpacityMask = fades ? Mask(start, end, length, vertical) : null;
    }

    /// <summary>Whether this control is a curtain overlay (for the memory counters).</summary>
    internal static bool IsOverlay(Visual visual) => visual is CurtainOverlay { Shown: true };

    /// <summary>The one opaque color the mask would reveal under <paramref name="presenter"/>: the first painted background above
    /// it. The presenter's own background (a viewer's Background reaches it through the template) fades with the content, so it
    /// does not count. Null when that background is a gradient, an image or translucent, so the caller keeps the mask.</summary>
    internal static Color? SolidBehind(Visual presenter)
    {
        for (var visual = presenter.GetVisualParent(); visual is not null; visual = visual.GetVisualParent())
        {
            var brush = visual switch
            {
                Panel panel => panel.Background,
                Border border => border.Background,
                ContentPresenter content => content.Background,
                _ => null
            };
            if (brush is null || brush is ISolidColorBrush { Color.A: 0 } || brush.Opacity == 0) continue;
            return brush is ISolidColorBrush { Color.A: 255 } solid && brush.Opacity >= 1 ? solid.Color : null;
        }
        return null;
    }

    /// <summary>Two gradient strips in the background's color laid over the content's clipped edges. It covers the whole template
    /// panel and draws at the content presenter's bounds, so it needs no layer of its own and takes no pointer input.</summary>
    private sealed class CurtainOverlay : Control
    {
        private readonly ScrollContentPresenter presenter;
        private Color? color;
        private bool start, end, vertical;

        public CurtainOverlay(ScrollContentPresenter presenter)
        {
            this.presenter = presenter;
            IsHitTestVisible = false;
            Focusable = false;
        }

        public bool Shown => color is not null && (start || end);

        /// <summary>Called whenever the edges or the content's size change; it draws at the content's bounds, so it redraws each time.</summary>
        public void Show(Color? next, bool fadeStart, bool fadeEnd, bool fadeVertical)
        {
            if (color is null && next is null) return;
            (color, start, end, vertical) = (next, fadeStart, fadeEnd, fadeVertical);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            if (color is not { } solid || !presenter.IsVisible) return;
            var area = presenter.Bounds;
            var clear = Color.FromArgb(0, solid.R, solid.G, solid.B);
            if (start) context.FillRectangle(Strip(solid, clear, vertical),
                vertical ? new Rect(area.X, area.Y, area.Width, Curtain) : new Rect(area.X, area.Y, Curtain, area.Height));
            if (end) context.FillRectangle(Strip(clear, solid, vertical),
                vertical ? new Rect(area.X, area.Bottom - Curtain, area.Width, Curtain) : new Rect(area.Right - Curtain, area.Y, Curtain, area.Height));
        }

        private static ImmutableLinearGradientBrush Strip(Color from, Color to, bool vertical) => new(
            [new ImmutableGradientStop(0, from), new ImmutableGradientStop(1, to)],
            startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
            endPoint: vertical ? new RelativePoint(0, 1, RelativeUnit.Relative) : new RelativePoint(1, 0, RelativeUnit.Relative));
    }

    private static LinearGradientBrush? Mask(bool start, bool end, double length, bool vertical)
    {
        if (length <= 2 * Curtain) return null;
        var fraction = Curtain / length;
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = vertical ? new RelativePoint(0, 1, RelativeUnit.Relative) : new RelativePoint(1, 0, RelativeUnit.Relative)
        };
        brush.GradientStops.Add(new GradientStop(start ? Colors.Transparent : Colors.Black, 0));
        brush.GradientStops.Add(new GradientStop(Colors.Black, start ? fraction : 0));
        brush.GradientStops.Add(new GradientStop(Colors.Black, end ? 1 - fraction : 1));
        brush.GradientStops.Add(new GradientStop(end ? Colors.Transparent : Colors.Black, 1));
        return brush;
    }
}