using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.Plugins.UI.Kit.Markdown;

/// <summary>
/// The scale of each table of one preview, by the table's position in the document. A preview that replaces another
/// after an edit adopts the old scales, so a table keeps its zoom while the file stays open.
/// </summary>
internal sealed class TableZoomStore
{
    private readonly Dictionary<int, double> scales = [];
    private readonly Dictionary<int, List<ZoomableTable>> tables = [];

    internal double Scale(int ordinal) => scales.GetValueOrDefault(ordinal, 1);

    internal void Register(int ordinal, ZoomableTable table)
    {
        if (!tables.TryGetValue(ordinal, out var list)) tables[ordinal] = list = [];
        list.Add(table);
    }

    /// <summary>Sets one table's scale; every chunk of a split table follows.</summary>
    internal void Set(int ordinal, double scale)
    {
        scale = ZoomGesture.Clamp(scale);
        if (Math.Abs(scale - 1) < 0.005) scale = 1;
        if (scale == 1) scales.Remove(ordinal); else scales[ordinal] = scale;
        if (tables.TryGetValue(ordinal, out var list)) foreach (var table in list) table.Show(scale);
    }

    internal void Adopt(TableZoomStore previous)
    {
        foreach (var (ordinal, scale) in previous.scales) Set(ordinal, scale);
    }
}

/// <summary>
/// A table's horizontal scroller with its own zoom. Pinch, Ctrl or Command with the wheel over the table scale the table's
/// layout (text stays vector), as in a diagram; plain scrolling and everything outside the table are untouched.
/// </summary>
internal sealed class ZoomableTable : Panel
{
    private readonly TableZoomStore store;
    private readonly int ordinal;
    private readonly LayoutTransformControl zoomed;
    private readonly Button reset;
    private readonly TextBlock level;
    private readonly double estimate;
    private double? pinchStart;

    internal ZoomableTable(TableZoomStore store, int ordinal, Control table, ScrollBarVisibility horizontal, double estimate = double.NaN)
    {
        this.store = store; this.ordinal = ordinal; this.estimate = estimate;
        Name = "MarkdownTable";
        zoomed = new LayoutTransformControl { Child = table, HorizontalAlignment = HorizontalAlignment.Left };
        Scroll = new ScrollViewer
        {
            Content = zoomed,
            HorizontalScrollBarVisibility = horizontal,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        level = Ui.Text("100%", Ui.Muted, 12);
        reset = new Button
        {
            Name = "MarkdownTableZoomReset",
            Content = level,
            Padding = new Thickness(8, 4),
            Margin = new Thickness(0, 4, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Ui.Elevated,
            BorderBrush = Ui.BorderBrush,
            BorderThickness = new Thickness(1),
            IsVisible = false
        };
        ToolTip.SetTip(reset, "Reset table zoom");
        AutomationProperties.SetName(reset, "Reset table zoom");
        reset.Click += (_, _) => store.Set(ordinal, 1);
        Children.Add(Scroll);
        Children.Add(reset);
        store.Register(ordinal, this);
        Show(store.Scale(ordinal));

        // Tunnel: the wheel gesture is claimed before the table's text or the page's scroller sees it.
        AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (!ZoomGesture.IsZoom(e.KeyModifiers)) return;
            store.Set(ordinal, ZoomGesture.ForWheel(store.Scale(ordinal), e.Delta.Y));
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerTouchPadGestureMagnifyEvent, (_, e) =>
        {
            if (!double.IsFinite(e.Delta.X)) return;
            store.Set(ordinal, store.Scale(ordinal) * (1 + e.Delta.X));
            e.Handled = true;
        });
        // Two-finger pinch on touch screens.
        GestureRecognizers.Add(new PinchGestureRecognizer());
        AddHandler(PinchEvent, (_, e) =>
        {
            if (!double.IsFinite(e.Scale) || e.Scale <= 0) return;
            pinchStart ??= store.Scale(ordinal);
            store.Set(ordinal, pinchStart.Value * e.Scale);
            e.Handled = true;
        });
        AddHandler(PinchEndedEvent, (_, _) => pinchStart = null);
    }

    internal ScrollViewer Scroll { get; }

    /// <summary>The scale this table shows now.</summary>
    internal double Scale => store.Scale(ordinal);

    internal void Show(double scale)
    {
        zoomed.LayoutTransform = scale == 1 ? null : new ScaleTransform(scale, scale);
        level.Text = $"{Math.Round(scale * 100)}%";
        reset.IsVisible = scale != 1;
        if (!double.IsNaN(estimate)) SetValue(MarkdownBlockList.EstimateProperty, estimate * scale);
    }
}

public sealed partial class MarkdownPreview
{
    /// <summary>The zoom of the table at this position in the document (1 is natural size).</summary>
    internal double TableScale(int ordinal) => tableZoom.Scale(ordinal);

    /// <summary>Takes over the table scales of the preview this one replaces, so an edit keeps them.</summary>
    internal void AdoptTableZoom(MarkdownPreview previous) => tableZoom.Adopt(previous.tableZoom);
}