using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Visualize.UI;

/// <summary>
/// The companion pane: everything the agent shows in this tab, the live drawing and every A2UI surface, in one scrollable
/// column. A single item fills the pane. Items keep their place and their controls. The item the user presses, scrolls to,
/// zooms, types or selects in is chosen and stays where it is while it is shown; a button at the edge then names what the
/// agent changed out of sight. Without a choice the column scrolls to what changed last. The note under the column says when a button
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
    private readonly Button updated;
    private readonly TextBlock updatedText;
    private readonly Dictionary<string, PaneItem> shown = new(StringComparer.Ordinal);
    private int? seen;
    // The item whose selection the agent was told last. A card keeps its highlight when the user selects in another item.
    private PaneItem? selected;
    // The item being brought into view: a diagram grows once it is drawn, so it is followed until the user takes over.
    private PaneItem? revealing;
    // What stays put when an item above it changes its height, and how far its top is from the viewport's.
    private (PaneItem Item, double Offset)? anchor;
    private PaneItem? chosen;
    // What changed out of sight while the view stayed with the user, the last one last.
    private readonly List<PaneItem> unseen = [];
    // Where the column stood when this pane last placed or read it: a scroll from there is the user's.
    private double stood;
    private double wheelFrom;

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
        updated = this.FindControl<Button>("VisualizationUpdated")!;
        updatedText = this.FindControl<TextBlock>("VisualizationUpdatedText")!;
        updated.Click += (_, _) => GoToUpdated();
        discard.Click += (_, _) => delivery.Discard(host.WorkspaceId, host.TabKey);
        // A selection ends with a pointer release or a key (Select All); read it once the control has handled either.
        AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(ReportSelection), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, _) => Dispatcher.UIThread.Post(ReportSelection), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, args) => { revealing = null; Choose(ItemAt(args.Source)); }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, args) => { revealing = null; Choose(ItemAt(args.Source)); }, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, (_, _) => { revealing = null; wheelFrom = scroll.Offset.Y; }, RoutingStrategies.Tunnel);
        // A wheel that moved the column chooses what it scrolled to; one that zoomed or panned an item chooses that item.
        AddHandler(PointerWheelChangedEvent, (_, args) => { if (scroll.Offset.Y == wheelFrom) Choose(ItemAt(args.Source)); }, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerTouchPadGestureMagnifyEvent, (_, args) => { revealing = null; Choose(ItemAt(args.Source)); }, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PinchEvent, (_, args) => { revealing = null; Choose(ItemAt(args.Source)); }, RoutingStrategies.Bubble, handledEventsToo: true);
        scroll.SizeChanged += (_, args) => { if (args.HeightChanged) PlaceItems(); };
        // The scrolling parts inside the items raise the same event through the column.
        scroll.ScrollChanged += (_, args) => { if (args.Source == scroll) Scrolled(args); };
    }

    /// <summary>The items the pane shows, top to bottom (for checks).</summary>
    internal IReadOnlyList<PaneItem> Items => [.. column.Children.Cast<PaneItem>()];

    /// <summary>The column's scroll position (for checks).</summary>
    internal ScrollViewer Scroll => scroll;

    /// <summary>The note under the column, or null when none shows (for checks).</summary>
    internal string? NoteText => noteRow.IsVisible ? note.Text : null;

    /// <summary>The key of the item the user chose, or null (for checks).</summary>
    internal string? ChosenKey => chosen?.Key;

    /// <summary>The button that names what changed out of sight, or null while it is hidden (for checks).</summary>
    internal Button? Updated => updated.IsVisible ? updated : null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        items.Enter(host);
        items.Changed += Refresh;
        delivery.Changed += ShowNote;
        Refresh();
        ShowNote();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        items.Leave(host);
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
        PaneItem? neighbor = null;
        foreach (var gone in shown.Keys.Except(keys).ToArray())
        {
            var item = shown[gone];
            shown.Remove(gone);
            var place = column.Children.IndexOf(item);
            column.Children.Remove(item);
            unseen.Remove(item);
            if (neighbor == item || chosen == item)
            {
                // What the user looked at is gone: the item that moved into its place, or the one above it.
                neighbor = Items.ElementAtOrDefault(Math.Min(place, column.Children.Count - 1));
                chosen = null;
            }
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
                    ? new SurfaceItem(context, items.Surfaces, host, surfaceId, viewHost, () => items.Close(host, item!.Key)) { Key = keys[index] }
                    : new DrawingItem(context, items.Drawings, host) { Key = keys[index] };
                column.Children.Insert(index, item);
            }
            item.Refresh();
        }
        empty.Text = emptyText;
        empty.IsVisible = keys.Count == 0 && emptyText is not null;
        PlaceItems();
        var latest = items.Latest(host);
        var news = seen != latest.Changes;
        var changed = news && latest.Key is { } key ? shown.GetValueOrDefault(key) : null;
        // A pane opened again starts at what the user chose before.
        if (seen is null && items.Chosen(host) is { } before && shown.TryGetValue(before, out var kept)) (chosen, changed) = (kept, kept);
        else if (changed is not null && changed != chosen && (chosen is not null || neighbor is not null || Typing is not null))
        {
            unseen.Remove(changed);
            unseen.Add(changed);
            changed = null;
        }
        else if (changed == chosen) changed = null;
        seen = latest.Changes;
        if ((neighbor ?? changed) is { } target) Reveal(target);
        else if (news && Typing is { } typing && ItemAt(typing) is { } typed && (chosen is null || typed == chosen)) Reveal(typed);
        // After the layout pass that places what changed: an item in sight needs no button.
        Dispatcher.UIThread.Post(ShowUpdated, DispatcherPriority.Loaded);
    }

    private static PaneItem? ItemAt(object? source) => (source as Visual)?.FindAncestorOfType<PaneItem>(includeSelf: true);

    private void Choose(PaneItem? item)
    {
        if (item is null || item == chosen || !Items.Contains(item)) return;
        chosen = item;
        items.Choose(host, item.Key);
    }

    private double Visible(PaneItem item) => Math.Min(item.Bounds.Bottom, scroll.Offset.Y + scroll.Viewport.Height) - Math.Max(item.Bounds.Top, scroll.Offset.Y);

    /// <summary>Whether half a pane of the item, or all of a smaller one, is in sight.</summary>
    private bool InSight(PaneItem item) => column.Children.Count < 2 || Visible(item) >= Math.Min(item.Bounds.Height, scroll.Viewport.Height / 2) - 1;

    private void ShowUpdated()
    {
        unseen.RemoveAll(InSight);
        updated.IsVisible = unseen.Count > 0;
        if (unseen.Count == 0) return;
        var item = unseen[^1];
        var text = "Updated: " + items.Title(host, item.Key);
        if (updatedText.Text != text)
        {
            updatedText.Text = text;
            AutomationProperties.SetName(updated, text);
        }
        // At the edge the item is beyond.
        updated.VerticalAlignment = item.Bounds.Top < scroll.Offset.Y ? VerticalAlignment.Top : VerticalAlignment.Bottom;
    }

    private void GoToUpdated()
    {
        if (unseen.Count == 0) return;
        var item = unseen[^1];
        unseen.Remove(item);
        Choose(item);
        revealing = item;
        FollowRevealing();
        ShowUpdated();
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
            else if (typing == Typing)
            {
                typing.BringIntoView();
                stood = scroll.Offset.Y;
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Scrolls the item being revealed to the top unless enough of it shows already; answers whether it scrolled.</summary>
    private bool FollowRevealing()
    {
        return revealing is { } item && !InSight(item) && ScrollTo(item.Bounds.Top);
    }

    private bool ScrollTo(double top)
    {
        top = Math.Clamp(top, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        if (Math.Abs(top - scroll.Offset.Y) < 0.5) return false;
        scroll.Offset = scroll.Offset.WithY(top);
        stood = scroll.Offset.Y;
        return true;
    }

    private void Scrolled(ScrollChangedEventArgs args)
    {
        if (column.Children.Count < 2) { anchor = null; stood = scroll.Offset.Y; ShowUpdated(); return; }
        var resized = args.ExtentDelta.Y != 0 || args.ViewportDelta.Y != 0;
        if (resized && !FollowRevealing() && anchor is { } held) ScrollTo(held.Item.Bounds.Top - held.Offset);
        var focused = Typing is { } typing && ItemAt(typing) is { } typed && Visible(typed) > 0 ? typed : null;
        if (!resized && Math.Abs(scroll.Offset.Y - stood) >= 0.5)
        {
            revealing = null;
            Choose(focused ?? Items.MaxBy(Visible));
        }
        var top = scroll.Offset.Y;
        stood = top;
        anchor = (focused ?? (chosen is not null && Visible(chosen) > 0 ? chosen : Items.FirstOrDefault(item => item.Bounds.Bottom > top))) is { } kept
            ? (kept, kept.Bounds.Top - top) : null;
        ShowUpdated();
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