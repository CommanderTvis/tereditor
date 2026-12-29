using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.A2ui.Avalonia;

/// <summary>
/// One A2UI surface drawn with Avalonia controls. Every refresh rebuilds the node tree from the session and patches the
/// controls made last time, matched by node key (component id plus template path): a control is created only for a new
/// key or a changed component type, and a property is set only when its value changed. So streaming updates keep
/// focus, caret, selection, scroll and input state. Reads in-memory state only; media loads run off the UI thread.
/// </summary>
public sealed partial class A2uiSurfaceView : Grid
{
    private readonly A2uiSession session;
    private readonly IA2uiViewHost host;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> visited = new(StringComparer.Ordinal);
    private readonly ScrollViewer scroll;
    private readonly Border overlay;
    private readonly Border modalCard;
    private readonly ContentControl modalContent = new();
    private readonly TextBlock status = new() { Classes = { "a2ui-status" }, TextWrapping = TextWrapping.Wrap };
    private readonly Border linkBar;
    private readonly SelectableTextBlock linkAddress = new() { Classes = { "a2ui-link-address" }, TextWrapping = TextWrapping.Wrap };
    private string? openModal;
    private string? pendingLink;
    private bool scheduled;
    private bool attached;
    /// <summary>How many clickable controls (a Button, a Modal's trigger) hold the node being rendered.</summary>
    private int clickable;

    public A2uiSurfaceView(A2uiSession session, string surfaceId, IA2uiViewHost host, bool scrolls = true, string rootId = "root")
    {
        this.session = session;
        this.host = host;
        SurfaceId = surfaceId;
        RootId = rootId;
        A2uiStyles.Ensure();
        Classes.Add("a2ui-surface");
        scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = scrolls ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        Children.Add(scroll);
        // An agent's openUrl never opens a page by itself: the address shows here first and the user opens it.
        var open = new Button { Content = "Open", Classes = { "a2ui-button", "a2ui-variant-primary" } };
        open.Click += (_, _) => FollowLink(true);
        var cancel = new Button { Content = "Cancel", Classes = { "a2ui-button" } };
        cancel.Click += (_, _) => FollowLink(false);
        var linkGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        linkGrid.Children.Add(new StackPanel { Children = { new TextBlock { Text = "Open this link?", Classes = { "a2ui-link-title" } }, linkAddress } });
        Grid.SetColumn(open, 1);
        Grid.SetColumn(cancel, 2);
        linkGrid.Children.Add(open);
        linkGrid.Children.Add(cancel);
        linkBar = new Border { Classes = { "a2ui-link-bar" }, Child = linkGrid, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
        AutomationProperties.SetLiveSetting(linkBar, AutomationLiveSetting.Polite);
        var close = new Button { Content = new A2uiGlyph { Geometry = A2uiIcons.Get("close"), Width = 16, Height = 16 }, Classes = { "a2ui-modal-close" }, HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => CloseModal();
        var modalGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        modalGrid.Children.Add(close);
        Grid.SetRow(modalContent, 1);
        modalGrid.Children.Add(modalContent);
        modalCard = new Border { Classes = { "a2ui-modal" }, Child = new ScrollViewer { Content = modalGrid }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        overlay = new Border { Classes = { "a2ui-modal-backdrop" }, Child = modalCard, IsVisible = false };
        overlay.PointerPressed += (_, args) =>
        {
            if (ReferenceEquals(args.Source, overlay)) CloseModal();
        };
        Children.Add(overlay);
        Children.Add(linkBar);
        WireSelection();
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && openModal is not null) { CloseModal(); args.Handled = true; }
        };
        Refresh();
    }

    public string SurfaceId { get; }

    /// <summary>The component this view draws with its children: "root" for a whole surface, another id for a part of one.</summary>
    public string RootId { get; }

    /// <summary>The control a node key shows now (for checks and focus tests).</summary>
    internal Control? ControlFor(string key) => entries.TryGetValue(key, out var entry) ? entry.Root : null;

    /// <summary>The number of controls created since the view was made (a patch creates none).</summary>
    internal int Created { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (attached) return;
        attached = true;
        session.Changed += Schedule;
        foreach (var entry in entries.Values) entry.Media?.Attach();
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (!attached) return;
        attached = false;
        session.Changed -= Schedule;
        foreach (var entry in entries.Values) entry.Media?.Cancel();
    }

    private void Schedule()
    {
        if (scheduled) return;
        scheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            scheduled = false;
            Refresh();
        });
    }

    /// <summary>Brings the controls up to date with the session. Called on every session change.</summary>
    public void Refresh()
    {
        var surface = session.Surface(SurfaceId);
        var tree = surface is null ? null : A2uiTree.Build(session, surface, RootId);
        HoldsLast = KeepsLast && tree is null && entries.Count > 0;
        // What it holds stands for nothing the agent has now, so it takes no input.
        IsHitTestVisible = !HoldsLast;
        if (HoldsLast)
        {
            Flush(userAction: false);
            Refreshed?.Invoke();
            return;
        }
        visited.Clear();
        Control content;
        if (surface is null)
        {
            status.Text = "This surface was closed.";
            content = status;
        }
        else if (tree is { } root)
            content = Render(root);
        else
        {
            status.Text = RootId == "root" ? "Waiting for the surface's root component…" : $"Waiting for “{RootId}”";
            content = status;
        }
        if (!ReferenceEquals(scroll.Content, content))
        {
            Detach(content);
            scroll.Content = content;
        }
        RefreshModal();
        foreach (var stale in entries.Keys.Where(key => !visited.Contains(key)).ToArray())
        {
            entries[stale].Media?.Dispose();
            entries.Remove(stale);
        }
        Flush(userAction: false);
        Refreshed?.Invoke();
    }

    /// <summary>
    /// Whether the view keeps its last picture while its surface is gone or has no root yet. An agent that draws a surface anew
    /// deletes it and creates it again; the new one then patches the same controls, with nothing empty in between.
    /// </summary>
    public bool KeepsLast { get; init; }

    /// <summary>Whether the picture is one <see cref="KeepsLast"/> kept, not what the session holds now.</summary>
    public bool HoldsLast { get; private set; }

    /// <summary>Raised after every refresh, so an owner can check that what the user selected is still there.</summary>
    public event Action? Refreshed;

    private void Flush(bool userAction)
    {
        var outbox = session.TakeOutbox();
        if (outbox.Count > 0) host.Send(outbox, userAction);
    }

    /// <summary>The control for a node: the one made for its key last time, patched, or a new one.</summary>
    private Control Render(A2uiNode node)
    {
        // The same component can be referenced twice in one scope; each place gets its own control.
        var key = node.Key;
        for (var copy = 2; !visited.Add(key); copy++) key = node.Key + "#" + copy;
        var type = node.State == A2uiNodeState.Ok ? node.Type : "#placeholder";
        if (!entries.TryGetValue(key, out var entry) || entry.Type != type)
        {
            entry?.Media?.Dispose();
            entry = Create(type, key);
            entries[key] = entry;
            Created++;
        }
        entry.Node = node;
        if (type == "#placeholder")
        {
            ((TextBlock)entry.Root).Text = node.Placeholder;
            return entry.Root;
        }
        node.Context.State.Errors.Clear();
        entry.Updating = true;
        try { Update(entry, node); }
        finally { entry.Updating = false; }
        Common(entry, node);
        foreach (var error in node.Context.State.Errors.Take(1))
            session.ReportError(error.Code, $"{node.ComponentId}: {error.Message}", SurfaceId);
        return entry.Root;
    }

    /// <summary>The control for a node inside a clickable control: its texts leave every press to that control.</summary>
    private Control RenderClickable(A2uiNode node)
    {
        clickable++;
        try { return Render(node); }
        finally { clickable--; }
    }

    /// <summary>Whether a tap landed on a button in the holder, enabled or not (a disabled button takes no pointer events itself).</summary>
    private static bool OnButton(Control holder, TappedEventArgs args) =>
        holder.GetVisualDescendants().OfType<Button>().Any(button => button.IsEffectivelyVisible && new Rect(button.Bounds.Size).Contains(args.GetPosition(button)));

    /// <summary>Weight, accessibility and the shared leaf margin.</summary>
    private void Common(Entry entry, A2uiNode node)
    {
        var weight = session.Evaluator.Number(node["weight"], node.Context) ?? 0;
        if (A2uiFlexPanel.GetWeight(entry.Root) != weight) A2uiFlexPanel.SetWeight(entry.Root, Math.Max(0, weight));
        var (label, description, live, hidden) = A2uiTree.Accessibility(session, node);
        var target = entry.Focus ?? entry.Root;
        var name = label ?? entry.DefaultName;
        if (AutomationProperties.GetName(target) != name) AutomationProperties.SetName(target, name);
        if (AutomationProperties.GetHelpText(target) != description) AutomationProperties.SetHelpText(target, description);
        var setting = live switch { "polite" => AutomationLiveSetting.Polite, "assertive" => AutomationLiveSetting.Assertive, _ => AutomationLiveSetting.Off };
        if (AutomationProperties.GetLiveSetting(entry.Root) != setting) AutomationProperties.SetLiveSetting(entry.Root, setting);
        var view = hidden ? AccessibilityView.Raw : AccessibilityView.Default;
        if (AutomationProperties.GetAccessibilityView(entry.Root) != view) AutomationProperties.SetAccessibilityView(entry.Root, view);
    }

    /// <summary>Takes a control out of whatever holds it, so it can move to a new parent.</summary>
    private static void Detach(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel: panel.Children.Remove(control); break;
            case Decorator decorator: decorator.Child = null; break;
            case ContentControl owner: owner.Content = null; break;
            case ContentPresenter presenter: presenter.Content = null; break;
        }
    }

    private static void Single(Decorator holder, Control? child)
    {
        if (ReferenceEquals(holder.Child, child)) return;
        if (child is not null) Detach(child);
        holder.Child = child;
    }

    private static void Single(ContentControl holder, Control? child)
    {
        if (ReferenceEquals(holder.Content, child)) return;
        if (child is not null) Detach(child);
        holder.Content = child;
    }

    /// <summary>Makes a panel hold exactly these controls in this order, moving only what changed.</summary>
    private static void SetChildren(Panel panel, IReadOnlyList<Control> wanted)
    {
        if (panel.Children.Count == wanted.Count && panel.Children.Select((child, index) => ReferenceEquals(child, wanted[index])).All(same => same)) return;
        var keep = new HashSet<Control>(wanted);
        for (var index = panel.Children.Count - 1; index >= 0; index--)
            if (!keep.Contains(panel.Children[index])) panel.Children.RemoveAt(index);
        for (var index = 0; index < wanted.Count; index++)
        {
            if (index < panel.Children.Count && ReferenceEquals(panel.Children[index], wanted[index])) continue;
            var at = panel.Children.IndexOf(wanted[index]);
            if (at >= 0) panel.Children.Move(at, index);
            else
            {
                Detach(wanted[index]);
                panel.Children.Insert(index, wanted[index]);
            }
        }
    }

    private void Act(Entry entry)
    {
        // The keyboard still reaches a held picture; it stands for a surface the agent no longer has.
        if (HoldsLast) return;
        // The action runs now, from this view's click, so an openUrl it calls asks here.
        var previous = session.OpenUrlHandler;
        session.OpenUrlHandler = AskToOpen;
        try { A2uiTree.Act(session, entry.Node, DateTimeOffset.UtcNow); }
        finally { session.OpenUrlHandler = previous; }
        Flush(userAction: true);
    }

    /// <summary>
    /// The address a button's action opens when it is a plain openUrl call, or null. A right click on such a button (a link)
    /// offers "Copy link" and "Open link"; the button's own text would otherwise answer with its text menu.
    /// </summary>
    private string? LinkOf(A2uiNode node)
    {
        if (node.Definition?["action"]?["functionCall"] is not JsonObject call || call["@call"]?.GetValue<string>() != "openUrl") return null;
        try { return A2uiUrls.Link(session.Evaluator.String(call["args"]?["url"], node.Context)); }
        catch (A2uiException) { return null; }
    }

    private void OfferLinkMenu(Button button, Entry entry, ContextRequestedEventArgs args)
    {
        if (LinkOf(entry.Node) is { } url) OfferLinkMenu(button, url, args);
    }

    /// <summary>The menu of the last right-clicked link, for checks.</summary>
    internal ContextMenu? LinkMenu { get; private set; }

    /// <summary>Opens "Copy link" and "Open link" for an address; Open link asks first, like a click does.</summary>
    private void OfferLinkMenu(Control owner, string url, ContextRequestedEventArgs args)
    {
        var menu = LinkMenu = new ContextMenu { Name = "A2uiLinkMenu", Placement = PlacementMode.Pointer };
        menu.Items.Add(Ui.Menu("Copy link", () => _ = CopyLinkAsync(url)));
        menu.Items.Add(Ui.Menu("Open link", () => AskToOpen(url), owner.IsEnabled));
        menu.Open(owner);
        args.Handled = true;
    }

    /// <summary>
    /// Makes the links in a Text component's Markdown real: a click without a drag asks to open the address, a right click offers
    /// Copy link and Open link, and the pointer is a hand over a link. Selection keeps working because the events are only watched.
    /// Text inside a clickable control never gets here: it takes no pointer input.
    /// </summary>
    private void WireTextLinks(SelectableTextBlock block)
    {
        string? pressed = null;
        block.AddHandler(PointerPressedEvent, (_, args) =>
        {
            pressed = args.GetCurrentPoint(block).Properties.IsLeftButtonPressed ? A2uiText.LinkAt(block, args.GetPosition(block)) : null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        block.AddHandler(PointerReleasedEvent, (_, args) =>
        {
            var url = pressed;
            pressed = null;
            if (url is not null && block.SelectionStart == block.SelectionEnd && A2uiText.LinkAt(block, args.GetPosition(block)) == url) AskToOpen(url);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        block.AddHandler(PointerMovedEvent, (_, args) =>
            block.Cursor = A2uiText.LinkAt(block, args.GetPosition(block)) is not null ? new Cursor(StandardCursorType.Hand) : null,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        block.AddHandler(ContextRequestedEvent, (_, args) =>
        {
            if (args.TryGetPosition(block, out var at) && A2uiText.LinkAt(block, at) is { } url) OfferLinkMenu(block, url, args);
        }, RoutingStrategies.Tunnel);
    }

    private async Task CopyLinkAsync(string url)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(url);
    }

    /// <summary>The address an action asked to open and now waits for the user, or null (for checks).</summary>
    internal string? PendingLink => pendingLink;

    private void AskToOpen(string url)
    {
        pendingLink = url;
        linkAddress.Text = url;
        ToolTip.SetTip(linkAddress, url);
        linkBar.IsVisible = true;
    }

    internal void FollowLink(bool open)
    {
        var url = pendingLink;
        pendingLink = null;
        linkBar.IsVisible = false;
        if (open && url is not null) host.OpenUrl(url);
    }

    /// <summary>Writes a two-way bound value: into the local session (the view refreshes) and to the host.</summary>
    private void Write(Entry entry, string property, JsonNode? value)
    {
        if (entry.Updating || HoldsLast || entry.Node[property] is not JsonObject binding || binding["@path"]?.GetValue<string>() is not { } path) return;
        string absolute;
        try { absolute = JsonPointer.Resolve(path, entry.Node.Context.Scope); }
        catch (A2uiException) { return; }
        try
        {
            if (!session.Write(SurfaceId, absolute, value)) return;
        }
        catch (A2uiException error)
        {
            session.ReportError(error.Code, error.Message, SurfaceId);
            Flush(userAction: false);
            return;
        }
        host.Edited(SurfaceId, absolute, value?.DeepClone());
    }

    // Modal

    private void OpenModal(Entry entry)
    {
        openModal = FindKey(entry);
        Refresh();
        Dispatcher.UIThread.Post(() => modalContent.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
    }

    private string? FindKey(Entry entry) => entries.FirstOrDefault(pair => ReferenceEquals(pair.Value, entry)).Key;

    private void CloseModal()
    {
        if (openModal is null) return;
        var trigger = entries.GetValueOrDefault(openModal)?.Root;
        openModal = null;
        Refresh();
        trigger?.Focus(NavigationMethod.Tab);
    }

    private void RefreshModal()
    {
        if (openModal is not null && entries.TryGetValue(openModal, out var modal) && visited.Contains(openModal) && modal.Node.Slots.TryGetValue("content", out var content))
        {
            Single(modalContent, Render(content));
            overlay.IsVisible = true;
            return;
        }
        openModal = null;
        overlay.IsVisible = false;
        modalContent.Content = null;
    }

    private sealed class Entry(string type, Control root)
    {
        public string Type { get; } = type;
        public Control Root { get; } = root;
        public A2uiNode Node { get; set; } = null!;
        public bool Updating { get; set; }
        /// <summary>The control that takes focus and carries the accessible name, when it is not the root.</summary>
        public Control? Focus { get; init; }
        public string? DefaultName { get; set; }
        public TextBlock? Label { get; init; }
        public TextBlock? Message { get; init; }
        public Panel? Items { get; set; }
        public string? Text { get; set; }
        public MediaState? Media { get; init; }
        public object? State { get; set; }
    }
}