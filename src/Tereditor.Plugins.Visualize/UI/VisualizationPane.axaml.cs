using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>
/// The companion pane: everything the agent shows in this tab, the live drawing and every A2UI surface, in one scrollable
/// column. A single item fills the pane. Items keep their place and their controls; when the agent changes one that is out
/// of sight the column scrolls to it, unless the user is typing in the pane. The note under the column says when a button
/// press waits for the agent or went in unsent.
/// </summary>
internal sealed partial class VisualizationPane : Border
{
    /// <summary>The least height a diagram or a source view gets in the column, however low the pane is.</summary>
    private const double MinItemHeight = 200;

    private readonly IPluginUIContext context;
    private readonly VisualizeItems items;
    private readonly A2uiDelivery delivery;
    private readonly CompanionHost host;
    private readonly SurfaceViewHost viewHost;
    private readonly string? emptyText;
    private readonly ScrollViewer scroll;
    private readonly ItemColumn column;
    private readonly TextBlock empty;
    private readonly DockPanel noteRow;
    private readonly TextBlock note;
    private readonly Button discard;
    private readonly Dictionary<string, PaneItem> shown = new(StringComparer.Ordinal);
    private int? seen;
    // The item whose selection the agent was told last. A card keeps its highlight when the user selects in another item.
    private PaneItem? selected;
    // The item being brought into view: a diagram grows once it is drawn, so it is followed until the user takes over.
    private PaneItem? revealing;
    // What stays put when an item above it changes its height, and how far its top is from the viewport's.
    private (PaneItem Item, double Offset)? anchor;

    /// <param name="emptyText">What a document tab says while there is nothing to show for its key; a companion never shows without an item.</param>
    public VisualizationPane(IPluginUIContext context, VisualizeItems items, A2uiDelivery delivery, CompanionHost host, string? emptyText = null)
    {
        this.context = context; this.items = items; this.delivery = delivery; this.host = host; this.emptyText = emptyText;
        viewHost = new SurfaceViewHost(context, host, delivery, this);
        AvaloniaXamlLoader.Load(this);
        scroll = this.FindControl<ScrollViewer>("VisualizationScroll")!;
        column = this.FindControl<ItemColumn>("VisualizationItems")!;
        empty = this.FindControl<TextBlock>("VisualizationEmpty")!;
        noteRow = this.FindControl<DockPanel>("VisualizationNoteRow")!;
        note = this.FindControl<TextBlock>("VisualizationNote")!;
        discard = this.FindControl<Button>("VisualizationDiscard")!;
        discard.Click += (_, _) => delivery.Discard(host.WorkspaceId, host.TabKey);
        // A selection ends with a pointer release or a key (Select All); read it once the control has handled either.
        AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(ReportSelection), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, _) => Dispatcher.UIThread.Post(ReportSelection), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, _) => revealing = null, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, (_, _) => revealing = null, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => revealing = null, RoutingStrategies.Tunnel);
        scroll.SizeChanged += (_, args) => { if (args.HeightChanged) PlaceItems(); };
        scroll.ScrollChanged += (_, args) => Scrolled(args);
    }

    /// <summary>The items the pane shows, top to bottom (for checks).</summary>
    internal IReadOnlyList<PaneItem> Items => [.. column.Children.Cast<PaneItem>()];

    /// <summary>The column's scroll position (for checks).</summary>
    internal ScrollViewer Scroll => scroll;

    /// <summary>The note under the column, or null when none shows (for checks).</summary>
    internal string? NoteText => noteRow.IsVisible ? note.Text : null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        items.Changed += Refresh;
        delivery.Changed += ShowNote;
        Refresh();
        ShowNote();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        items.Changed -= Refresh;
        delivery.Changed -= ShowNote;
    }

    private void ShowNote()
    {
        var text = delivery.Note(host.WorkspaceId, host.TabKey);
        note.Text = text;
        noteRow.IsVisible = text is not null;
        // Discard drops presses that wait; with none waiting the same button only hides the note.
        var waiting = delivery.Held(host.WorkspaceId, host.TabKey) > 0;
        discard.Content = waiting ? "Discard" : "Dismiss";
        AutomationProperties.SetName(discard, waiting ? "Discard the button presses that wait" : "Dismiss this note");
    }

    private void Refresh()
    {
        var keys = items.Keys(host);
        foreach (var gone in shown.Keys.Except(keys).ToArray())
        {
            var item = shown[gone];
            shown.Remove(gone);
            column.Children.Remove(item);
            item.Close();
            if (revealing == item) revealing = null;
            if (anchor?.Item == item) anchor = null;
            if (selected == item) selected = null;
        }
        for (var index = 0; index < keys.Count; index++)
        {
            if (!shown.TryGetValue(keys[index], out var item))
            {
                shown[keys[index]] = item = VisualizeItems.SurfaceId(keys[index]) is { } surfaceId
                    ? new SurfaceItem(context, items.Surfaces, host, surfaceId, viewHost) : new DrawingItem(context, items.Drawings, host);
                column.Children.Insert(index, item);
            }
            item.Refresh();
        }
        empty.Text = emptyText;
        empty.IsVisible = keys.Count == 0 && emptyText is not null;
        PlaceItems();
        var latest = items.Latest(host);
        if (seen == latest.Changes) return;
        seen = latest.Changes;
        if (latest.Key is { } key && shown.TryGetValue(key, out var changed)) Reveal(changed);
    }

    private void PlaceItems()
    {
        var children = Items;
        var alone = children.Count == 1;
        scroll.VerticalScrollBarVisibility = children.Count > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        // A diagram leaves part of its neighbor in sight, so the column shows that there is more.
        var limit = Math.Max(MinItemHeight, scroll.Bounds.Height * 0.7);
        for (var index = 0; index < children.Count; index++) children[index].Place(alone, index == 0, limit);
        // A lone surface's header holds the one close control; the frame draws it for a drawing and above a column.
        CompanionChrome.SetOwnsClose(this, children is [SurfaceItem]);
    }

    private TextBox? Typing => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox box && this.IsVisualAncestorOf(box) ? box : null;

    private void Reveal(PaneItem item)
    {
        // Decided before the layout pass: that pass already follows the item being revealed.
        var typing = Typing;
        revealing = typing is null ? item : null;
        // After the layout pass that places what just changed.
        Dispatcher.UIThread.Post(() =>
        {
            if (typing is null) FollowRevealing();
            else if (typing == Typing) typing.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Scrolls the item being revealed to the top unless enough of it shows already; answers whether it scrolled.</summary>
    private bool FollowRevealing()
    {
        if (revealing is not { } item || column.Children.Count < 2) return false;
        var (top, view) = (scroll.Offset.Y, scroll.Viewport.Height);
        var visible = Math.Min(item.Bounds.Bottom, top + view) - Math.Max(item.Bounds.Top, top);
        if (visible >= Math.Min(item.Bounds.Height, view / 2) - 1) return false;
        return ScrollTo(item.Bounds.Top);
    }

    private bool ScrollTo(double top)
    {
        top = Math.Clamp(top, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        if (Math.Abs(top - scroll.Offset.Y) < 0.5) return false;
        scroll.Offset = scroll.Offset.WithY(top);
        return true;
    }

    private void Scrolled(ScrollChangedEventArgs args)
    {
        if (column.Children.Count < 2) { anchor = null; return; }
        if ((args.ExtentDelta.Y != 0 || args.ViewportDelta.Y != 0) && !FollowRevealing() && anchor is { } held)
            ScrollTo(held.Item.Bounds.Top - held.Offset);
        var focused = Typing?.FindAncestorOfType<PaneItem>();
        var top = scroll.Offset.Y;
        anchor = (focused is not null && focused.Bounds.Bottom > top && focused.Bounds.Top < top + scroll.Viewport.Height ? focused
            : Items.FirstOrDefault(item => item.Bounds.Bottom > top)) is { } kept ? (kept, kept.Bounds.Top - top) : null;
    }

    /// <summary>Reports each item's selection. One that ended goes first, so the one the user just made stands, also when they went back to one they made before.</summary>
    internal void ReportSelection()
    {
        if (Items.FirstOrDefault(item => item.IsKeyboardFocusWithin && item.HasSelection) is { } active && active != selected)
        {
            selected = active;
            active.ForgetSelection();
        }
        foreach (var item in Items.OrderBy(item => item.HasSelection).ToArray()) item.ReportSelection();
    }
}
