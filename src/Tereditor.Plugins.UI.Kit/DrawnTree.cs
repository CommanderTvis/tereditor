using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Tereditor.Plugins.UI.Kit;

internal sealed class DrawnTreeEntry(string id, string text)
{
    internal string Id { get; } = id;
    internal string Text { get; set; } = text;
    internal object? Tag { get; set; }
    internal string? Help { get; set; }
    internal string? Tip { get; set; }
    internal bool Muted { get; set; }
    /// <summary>The title's colour when it carries a mark (a changed file or a folder containing changes); null keeps the default.</summary>
    internal Avalonia.Media.IBrush? Tint { get; set; }
    /// <summary>A short trailing letter drawn at the row's right edge in <see cref="Tint"/>, such as a Git status.</summary>
    internal string? Badge { get; set; }
    /// <summary>A small trailing dot in <see cref="Tint"/>, such as a folder that contains changes.</summary>
    internal bool Dot { get; set; }
    internal bool Italic { get; set; }
    internal bool Skeleton { get; set; }
    internal bool DropTarget { get; set; }
    internal bool CanExpand { get; set; }
    internal bool Expanded { get; set; }
    internal int Depth { get; set; }
    internal DrawnTreeEntry? Parent { get; set; }
    internal IReadOnlyList<DrawnTreeEntry> Children { get; set; } = [];
    /// <summary>The row's icon; when it answers null the title starts where the icon would be (an entry without it keeps the slot).</summary>
    internal Func<bool, Control?>? Icon { get; set; }
    internal Func<bool, object>? IconKey { get; set; }
    internal Action<bool>? ExpansionChanged { get; set; }
    internal Action<int>? Activate { get; set; }
    internal Func<ContextMenu>? Menu { get; set; }
}

/// <summary>
/// One in-flight tree drag, canceled if the window loses activation, pointer capture is lost before the native drag
/// starts, Escape is pressed, the button is released, or the tree detaches. Call <see cref="BeginNativeDrag"/> right
/// before entering <c>DragDrop.DoDragDropAsync</c> so pointer capture is handed off only while the gesture is still valid.
/// </summary>
internal sealed class DrawnTreeDrag
{
    private readonly DrawnTree tree;
    private readonly DrawnTreeLabel label;
    private readonly CancellationTokenSource cancellation = new();
    private bool canceled;
    private bool disposed;

    internal DrawnTreeDrag(DrawnTree tree, DrawnTreeLabel label, DrawnTreeEntry entry, PointerPressedEventArgs trigger)
    {
        this.tree = tree; this.label = label; Entry = entry; Trigger = trigger;
    }

    internal DrawnTreeEntry Entry { get; }
    internal PointerPressedEventArgs Trigger { get; }
    internal CancellationToken Token => cancellation.Token;
    internal bool InNativeDrag { get; private set; }
    internal bool IsCanceled => canceled;
    internal DrawnTreeLabel Label => label;

    internal bool BeginNativeDrag()
    {
        if (canceled || !tree.CanEnterNativeDrag(this)) { Cancel(); return false; }
        InNativeDrag = true;
        if (ReferenceEquals(Trigger.Pointer.Captured, label)) Trigger.Pointer.Capture(null);
        return true;
    }

    internal void Cancel()
    {
        if (canceled) return;
        canceled = true;
        if (!disposed) cancellation.Cancel();
    }

    internal void Finish()
    {
        if (disposed) return;
        disposed = true;
        if (!InNativeDrag && ReferenceEquals(Trigger.Pointer.Captured, label)) Trigger.Pointer.Capture(null);
        cancellation.Dispose();
    }
}

internal sealed class DrawnTree : ListBox
{
    private const double DragThreshold = 6;

    private sealed class PendingDrag(DrawnTreeLabel label, DrawnTreeEntry entry, PointerPressedEventArgs pressed, Point start)
    {
        internal DrawnTreeLabel Label { get; } = label;
        internal DrawnTreeEntry Entry { get; } = entry;
        internal PointerPressedEventArgs Pressed { get; } = pressed;
        internal Point Start { get; } = start;
        internal IPointer Pointer => Pressed.Pointer;
    }

    private readonly AvaloniaList<DrawnTreeEntry> rows = [];
    private PendingDrag? pending;
    private DrawnTreeDrag? activeDrag;
    private TopLevel? attachedTopLevel;
    private WindowBase? attachedWindow;

    internal IReadOnlyList<DrawnTreeEntry> Roots { get; private set; } = [];
    internal IReadOnlyList<DrawnTreeEntry> Rows => rows;
    internal Func<DrawnTreeDrag, Task>? Drag { get; set; }
    /// <summary>Called with the selected rows when the user presses the platform's remove key (see <see cref="IsRemoveKey"/>) while the tree has focus; null leaves the key alone.</summary>
    internal Action<IReadOnlyList<DrawnTreeEntry>>? Remove { get; set; }
    internal bool IsDragPending => pending is not null;
    internal bool IsDragging => activeDrag is not null;

    internal DrawnTree()
    {
        Classes.Add("drawn-tree");
        ItemsSource = rows;
        SelectionChanged += (_, _) => RefreshRows();
        GotFocus += (_, _) => RefreshRows();
        LostFocus += (_, _) => RefreshRows();
        AddHandler(KeyDownEvent, TreeKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UnhookTopLevel();
        attachedTopLevel = TopLevel.GetTopLevel(this);
        attachedTopLevel?.AddHandler(KeyDownEvent, TopLevelKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        attachedWindow = attachedTopLevel as WindowBase;
        if (attachedWindow is not null) attachedWindow.Deactivated += OnWindowDeactivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelDrag();
        UnhookTopLevel();
        base.OnDetachedFromVisualTree(e);
    }

    private void UnhookTopLevel()
    {
        attachedTopLevel?.RemoveHandler(KeyDownEvent, TopLevelKeyDown);
        if (attachedWindow is not null) attachedWindow.Deactivated -= OnWindowDeactivated;
        attachedTopLevel = null;
        attachedWindow = null;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => CancelDrag();

    private void TopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || (pending is null && activeDrag is null)) return;
        CancelDrag();
        e.Handled = true;
    }

    internal bool IsWindowActive() => attachedWindow is not { IsActive: false } && TopLevel.GetTopLevel(this) is not WindowBase { IsActive: false };

    internal bool IsGestureActive(DrawnTreeLabel label) => ReferenceEquals(pending?.Label, label) || ReferenceEquals(activeDrag?.Label, label);

    internal bool CanEnterNativeDrag(DrawnTreeDrag drag) =>
        ReferenceEquals(activeDrag, drag) && !drag.IsCanceled && IsWindowActive() &&
        ReferenceEquals(drag.Label.Entry, drag.Entry) && ReferenceEquals(drag.Trigger.Pointer.Captured, drag.Label) &&
        this.IsAttachedToVisualTree() && drag.Label.IsAttachedToVisualTree();

    internal void CancelDrag()
    {
        if (pending is { } current)
        {
            pending = null;
            if (ReferenceEquals(current.Pointer.Captured, current.Label)) current.Pointer.Capture(null);
        }
        if (activeDrag is { } inFlight)
        {
            inFlight.Cancel();
            if (!inFlight.InNativeDrag && ReferenceEquals(inFlight.Trigger.Pointer.Captured, inFlight.Label))
                inFlight.Trigger.Pointer.Capture(null);
        }
    }

    internal void LabelPressed(DrawnTreeLabel label, PointerPressedEventArgs e, double activationX)
    {
        if (pending is not null || activeDrag is { InNativeDrag: false }) CancelDrag();
        if (Drag is null || e.Pointer.Type == PointerType.Touch || !IsWindowActive() || activationX < label.Entry.Depth * 12 + 20) return;
        var properties = e.GetCurrentPoint(label).Properties;
        if (properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed || !properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(label);
        if (ReferenceEquals(e.Pointer.Captured, label))
            pending = new PendingDrag(label, label.Entry, e, e.GetPosition(label));
    }

    internal async Task LabelMovedAsync(DrawnTreeLabel label, PointerEventArgs e)
    {
        if (activeDrag is { InNativeDrag: false } inFlight && ReferenceEquals(inFlight.Label, label) && ReferenceEquals(inFlight.Trigger.Pointer, e.Pointer))
        {
            if (!IsWindowActive() || !ReferenceEquals(inFlight.Entry, label.Entry) ||
                !ReferenceEquals(e.Pointer.Captured, label) || !e.GetCurrentPoint(label).Properties.IsLeftButtonPressed)
                CancelDrag();
            return;
        }
        if (pending is not { } current || !ReferenceEquals(current.Label, label) || !ReferenceEquals(e.Pointer, current.Pointer)) return;
        if (Drag is null || !IsWindowActive() || !ReferenceEquals(current.Entry, label.Entry) ||
            !ReferenceEquals(e.Pointer.Captured, label) || !e.GetCurrentPoint(label).Properties.IsLeftButtonPressed)
        {
            CancelDrag();
            return;
        }
        var at = e.GetPosition(label);
        if (Math.Abs(at.X - current.Start.X) + Math.Abs(at.Y - current.Start.Y) < DragThreshold) return;
        pending = null;
        var drag = new DrawnTreeDrag(this, label, current.Entry, current.Pressed);
        activeDrag = drag;
        try { await Drag(drag); }
        finally
        {
            if (ReferenceEquals(activeDrag, drag)) activeDrag = null;
            drag.Finish();
        }
    }

    internal void LabelReleased(DrawnTreeLabel label, PointerReleasedEventArgs e)
    {
        if (pending is { } current && ReferenceEquals(current.Label, label) && ReferenceEquals(current.Pointer, e.Pointer))
        {
            pending = null;
            var activate = e.InitialPressMouseButton == MouseButton.Left && ReferenceEquals(current.Entry, label.Entry) && IsWindowActive();
            if (ReferenceEquals(e.Pointer.Captured, label)) e.Pointer.Capture(null);
            if (activate) current.Entry.Activate?.Invoke(current.Pressed.ClickCount);
            return;
        }
        if (activeDrag is { InNativeDrag: false } inFlight && ReferenceEquals(inFlight.Label, label) && ReferenceEquals(inFlight.Trigger.Pointer, e.Pointer))
            CancelDrag();
        if (ReferenceEquals(e.Pointer.Captured, label)) e.Pointer.Capture(null);
    }

    internal void LabelCaptureLost(DrawnTreeLabel label, PointerCaptureLostEventArgs e)
    {
        if (pending is { } current && ReferenceEquals(current.Label, label) && ReferenceEquals(current.Pointer, e.Pointer))
            CancelDrag();
        else if (activeDrag is { InNativeDrag: false } inFlight && ReferenceEquals(inFlight.Label, label) && ReferenceEquals(inFlight.Trigger.Pointer, e.Pointer))
            CancelDrag();
    }

    internal void LabelChanged(DrawnTreeLabel label)
    {
        if (pending is { } current && ReferenceEquals(current.Label, label)) CancelDrag();
        else if (activeDrag is { InNativeDrag: false } inFlight && ReferenceEquals(inFlight.Label, label)) CancelDrag();
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new TreeItem(this);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        if (container is TreeItem row) row.ContentTemplate = row.LabelTemplate;
        base.PrepareContainerForItemOverride(container, item, index);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TreePeer(this);

    private sealed class TreePeer(DrawnTree owner) : ListBoxAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;
    }

    private sealed class TreeItem : ListBoxItem
    {
        private readonly DrawnTree tree;
        private DrawnTreeLabel? label;
        internal IDataTemplate LabelTemplate { get; }

        internal TreeItem(DrawnTree tree)
        {
            this.tree = tree;
            LabelTemplate = new FuncDataTemplate<DrawnTreeEntry>((entry, _) => entry is null ? null : label ??= new DrawnTreeLabel(tree, entry), supportsRecycling: true);
        }

        protected override Type StyleKeyOverride => typeof(ListBoxItem);
        protected override AutomationPeer OnCreateAutomationPeer() => new ItemPeer(this, tree);
    }

    private sealed class ItemPeer(TreeItem owner, DrawnTree tree) : ListItemAutomationPeer(owner), IExpandCollapseProvider
    {
        private DrawnTreeEntry? Entry => owner.Content as DrawnTreeEntry;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TreeItem;
        protected override string? GetNameCore() => Entry?.Text;
        protected override string? GetHelpTextCore() => Entry?.Help;
        public ExpandCollapseState ExpandCollapseState => Entry is not { CanExpand: true } ? ExpandCollapseState.LeafNode
            : Entry.Expanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        public bool ShowsMenu => false;
        public void Expand() { if (Entry is { } entry) tree.Expand(entry, true); }
        public void Collapse() { if (Entry is { } entry) tree.Expand(entry, false); }
    }

    internal void SetRoots(IReadOnlyList<DrawnTreeEntry> roots)
    {
        Roots = roots;
        Rebuild();
    }

    internal void Expand(DrawnTreeEntry entry, bool expanded)
    {
        if (!entry.CanExpand || entry.Expanded == expanded) return;
        entry.Expanded = expanded;
        Rebuild();
        entry.ExpansionChanged?.Invoke(expanded);
    }

    private void Rebuild()
    {
        var desired = new List<DrawnTreeEntry>();
        void Visit(DrawnTreeEntry entry, DrawnTreeEntry? parent, int depth)
        {
            entry.Depth = depth; entry.Parent = parent;
            desired.Add(entry);
            if (entry.Expanded) foreach (var child in entry.Children) Visit(child, entry, depth + 1);
        }
        foreach (var root in Roots) Visit(root, null, 0);
        var selected = SelectedItem as DrawnTreeEntry;
        var focused = GetRealizedContainers().OfType<ListBoxItem>().FirstOrDefault(item => item.IsKeyboardFocusWithin)?.Content as DrawnTreeEntry;
        var changed = !rows.SequenceEqual(desired);
        var keep = desired.ToHashSet();
        if (pending is { } current && !keep.Contains(current.Entry) ||
            activeDrag is { InNativeDrag: false } inFlight && !keep.Contains(inFlight.Entry)) CancelDrag();
        for (var index = rows.Count - 1; index >= 0; index--)
            if (!keep.Contains(rows[index])) rows.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < rows.Count && ReferenceEquals(rows[index], desired[index])) continue;
            var old = rows.IndexOf(desired[index]);
            if (old < 0) rows.Insert(index, desired[index]);
            else rows.Move(old, index);
        }
        if (selected is not null && !keep.Contains(selected))
        {
            while (selected is not null && !keep.Contains(selected)) selected = selected.Parent;
            SelectedItem = selected;
        }
        RefreshRows();
        if (changed && focused is not null && keep.Contains(focused))
        {
            // Collection edits can recycle a focused container even while its entry remains visible.
            UpdateLayout();
            ContainerFromItem(focused)?.Focus();
        }
    }

    internal void RefreshRows(bool forceIcons = false)
    {
        foreach (var label in this.GetVisualDescendants().OfType<DrawnTreeLabel>()) label.Refresh(forceIcons);
        foreach (var container in GetRealizedContainers())
            if (container is ListBoxItem item && item.Content is DrawnTreeEntry entry)
            {
                Avalonia.Automation.AutomationProperties.SetName(item, entry.Text);
                Avalonia.Automation.AutomationProperties.SetHelpText(item, entry.Help ?? entry.Id);
            }
        InvalidateVisual();
    }

    /// <summary>Command+Backspace where the command key is Meta (macOS, as in Finder); Delete elsewhere.</summary>
    internal static bool IsRemoveKey(Key key, KeyModifiers modifiers) =>
        Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers == KeyModifiers.Meta
            ? key == Key.Back && modifiers == KeyModifiers.Meta
            : key == Key.Delete && modifiers == KeyModifiers.None;

    private void TreeKeyDown(object? sender, KeyEventArgs e)
    {
        // A text field inside a row owns the key: it deletes text, not rows.
        if (Remove is { } remove && IsRemoveKey(e.Key, e.KeyModifiers) && IsKeyboardFocusWithin && e.Source is not TextBox &&
            SelectedItems?.OfType<DrawnTreeEntry>().ToArray() is { Length: > 0 } selected)
        {
            remove(selected);
            e.Handled = true;
            return;
        }
        if (SelectedItem is DrawnTreeEntry entry)
        {
            if (e.Key == Key.Right)
            {
                if (!entry.Expanded) Expand(entry, true);
                else if (entry.Children.FirstOrDefault() is { } child) Reveal(child);
                e.Handled = true;
            }
            else if (e.Key == Key.Left)
            {
                if (entry.Expanded && entry.CanExpand) Expand(entry, false);
                else if (entry.Parent is { } parent) Reveal(parent);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                entry.Activate?.Invoke(2);
                e.Handled = true;
            }
            else if (e.Key == Key.Apps || e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift)
            {
                Reveal(entry);
                this.GetVisualDescendants().OfType<DrawnTreeLabel>().FirstOrDefault(label => ReferenceEquals(label.Entry, entry))?.OpenMenu();
                e.Handled = true;
            }
        }
    }

    internal void Reveal(DrawnTreeEntry entry)
    {
        SelectedItem = entry;
        ScrollIntoView(entry);
        UpdateLayout();
        (ContainerFromItem(entry) as Control)?.Focus();
    }
}