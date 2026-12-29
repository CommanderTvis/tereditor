using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;


namespace Tereditor.UI.Docking;

/// <summary>The default arrangement when tabs in Projects are shown together.</summary>
public sealed record CenterTabsMode(string DefaultPaneDirection);

internal enum StripStyle
{
    Horizontal,
    Nested
}

public sealed partial class DockSurface : Grid
{
    public LayoutSession Session { get; }
    /// <summary>With <see cref="LayoutSession.FixedLeft"/>: the controls above the Projects rail in the left column.</summary>
    public Control? LeftHeader { get; set; }

    private (double Height, double Width) topRightReserve;
    private Border? topRightStrip;

    /// <summary>
    /// The room the system's window controls take at the top right (a caption bar's height and the controls' width): the
    /// top right strip keeps clear of them, or the main column starts below them while no side strip is there.
    /// </summary>
    public (double Height, double Width) TopRightReserve
    {
        get => topRightReserve;
        set
        {
            if (topRightReserve == value) return;
            topRightReserve = value;
            if (Children.Count > 0 && !Drawers) Rebuild();
        }
    }

    /// <summary>The tab strip that is the top right of the surface, whose controls share the row with the system's window controls; null when none.</summary>
    public Border? TopRightStrip => topRightStrip;
    public event Action? GestureCanceled;
    /// <summary>Requests a shared title change for a terminal tab.</summary>
    public Action<string, DockTab>? RenameTerminal { get; set; }
    /// <summary>Renames a plugin document's tab; the menu offers it only where <see cref="CanRenameDocument"/> allows.</summary>
    public Action<string, DockTab>? RenameDocument { get; set; }
    public Func<DockTab, bool>? CanRenameDocument { get; set; }
    /// <summary>The least width a document keeps beside another one (zero for none): a split or a pane stops there and the neighbor yields.</summary>
    public Func<DockTab, double>? DocumentMinWidth { get; set; }

    private double TabMinimum(DockTab? tab) => tab is null || Drawers ? 0 : Math.Max(0, DocumentMinWidth?.Invoke(tab) ?? 0);

    // A group shows its selected tab, or that tab's whole pane: side by side the members add up, stacked the widest counts.
    private double GroupMinimum(string groupId)
    {
        if (Session.Selected(groupId) is not { } selected) return 0;
        if (Session.PaneFor(groupId, selected.Id) is { } pane && pane.TabIds.Count >= DockPane.MinMembers)
        {
            var tabs = Session.Tabs(groupId);
            var minimums = pane.TabIds.Select(id => TabMinimum(tabs.FirstOrDefault(tab => tab.Id == id))).ToArray();
            return pane.Direction == "horizontal" ? minimums.Sum() : minimums.Max();
        }
        return TabMinimum(selected);
    }

    private double SideMinimum(CenterNode node) =>
        node.IsLeaf ? GroupMinimum(node.GroupId) : node.Axis == "horizontal" ? SideMinimum(node.First!) + SideMinimum(node.Second!) : Math.Max(SideMinimum(node.First!), SideMinimum(node.Second!));
    /// <summary>The active workspace's root on the host, which the tab menu's path copies resolve against.</summary>
    public Func<string>? WorkspaceRoot { get; set; }
    /// <summary>Shows a workspace-relative file in the Files tree; the tab menu offers it for files inside the workspace.</summary>
    public Action<string>? ShowInDirectory { get; set; }
    /// <summary>
    /// The platform's name for the file manager and how to show a file tab's path in it, for files inside and outside the
    /// workspace; null where the host's files are not on this computer.
    /// </summary>
    internal (string Label, Action<string> Reveal)? FileManager { get; set; }
    /// <summary>Whether a control under a dragged terminal belongs to another workspace or project, where it is never dropped.</summary>
    public Func<Control, bool>? ForeignWorkspace { get; set; }
    public Func<DockTab, bool>? IsModified { get; set; }
    /// <summary>Whether a document tab's file was deleted on disk; refreshed with <see cref="RefreshModified"/>.</summary>
    public Func<DockTab, bool>? IsDeleted { get; set; }
    /// <summary>Replaces a tab's icon, given the brush it is drawn in; null keeps the tab kind's own glyph.</summary>
    public Func<DockTab, IBrush, Control?>? TabIcon { get; set; }
    /// <summary>Whether a tab shows no icon at all, not even its kind's glyph, and its title starts where the icon would be.</summary>
    public Func<DockTab, bool>? TabIconHidden { get; set; }
    /// <summary>Extra content after a tab's title, such as a badge.</summary>
    public Func<DockTab, Control?>? TabAdornment { get; set; }
    /// <summary>Plugins' items for a terminal tab's context menu, read each time the menu opens.</summary>
    public Func<DockTab, IEnumerable<Control>>? TabMenuItems { get; set; }
    /// <summary>A live layer over the bottom edge of a tab or phone chip, such as a terminal's progress; it updates itself.</summary>
    public Func<DockTab, Control?>? TabOverlay { get; set; }
    /// <summary>The default arrangement for tabs shown together in Projects.</summary>
    public Func<CenterTabsMode>? CenterTabs { get; set; }
    /// <summary>Raised after a rebuild with the centre strips that belong in Projects, by centre group; empty otherwise.</summary>
    public event Action<IReadOnlyDictionary<string, Control>>? NestedStripsChanged;
    private readonly Dictionary<string, Control> nestedStrips = [];
    private readonly Dictionary<string, Action> activeTabUpdates = [];
    /// <summary>Whether strips offer New terminal; a host with no shells leaves it out.</summary>
    public bool NewTerminals { get; set; } = true;
    /// <summary>Extra strip actions after New terminal in a center group, given the group's id.</summary>
    public Func<string, IEnumerable<Control>>? CenterActions { get; set; }
    /// <summary>Recreates every center group's <see cref="CenterActions"/>, leaving tabs and the rest of the strip in place.</summary>
    public void RefreshCenterActions() { foreach (var update in centerActionUpdates) update(); }
    public void RefreshModified() { foreach (var update in modifiedUpdates) update(); }
    private readonly Func<DockTab?, Control> renderContent;
    private readonly List<(Control Control, string Group, bool Header)> sites = [];
    private readonly Grid shell = new();
    private readonly Border centerRegion = new() { Name = "CenterRegion" };
    // The main column: the global tabs' strip over the project's center, which the shown global tab covers. Both bodies live as long as
    // the surface, so neither a rebuild nor a project switch detaches what the global tab shows.
    private readonly Grid centerStack = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    private readonly Border globalStrip = new() { Name = "TabStrip_global", IsVisible = false };
    private readonly Border centerBody = new() { Name = "CenterBody" };
    private readonly DockPanel globalBody = new() { Name = "GlobalBody", IsVisible = false };
    private readonly Dictionary<string, Border> auxiliaryRegions = new[] { "left", "right" }
        .ToDictionary(region => region, region => new Border { Name = "AuxiliaryRegion_" + region });
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    /// <summary>A touch screen has no hover to reveal a tab's close button on, so it is always drawn.</summary>
    public bool CloseAlwaysShown { get; set; }
    internal bool ExplicitProjectTabOpen { get; set; }
    internal bool NestedHoverEnabled { get; set; } = true;
    /// <summary>Distance from the rail edge to the right edge of a nested tab row's trailing indicators; 0 leaves them at the row end.</summary>
    internal double NestedTrailingInset { get; set; }

    /// <summary>
    /// On a narrow screen the side regions are pages over the centre instead of columns beside it: a visible
    /// left side shows Projects alone, and a visible right side every other side tool as sections.
    /// </summary>
    public bool Drawers
    {
        get;
        set { if (field == value) return; field = value; if (!value) LeavePages(); Rebuild(); }
    }
    private bool refreshPending;
    private bool rebuildPending;
    private bool chromePending;
    private CenterTabsMode? renderedMode;
    private IReadOnlyList<DockToolInfo> renderedTools = [];
    // What the last rebuild drew, so a change that keeps the layout's structure, such as a workspace switch,
    // rebuilds only the groups whose tabs changed and leaves the rest of the chrome mounted.
    private string renderedStructure = "";
    private readonly Dictionary<string, BuiltGroup> builtGroups = [];

    private sealed record BuiltGroup(Control Control, string Signature, Border[] Hosts, (Control, string, bool)[] Sites,
        Action[] Modified, Action[] CenterActions, string Untitled, IReadOnlyDictionary<string, Action<string>>? Retitles);
    // Per group, what updates a terminal tab's title where the strip shows it (BuildStrip).
    private readonly Dictionary<string, Dictionary<string, Action<string>>> tabRetitles = [];
    private long previewGesture;
    internal void InvalidatePreviewKeep() => previewGesture++;
    /// <summary>Runs the keep that follows a click on the selected preview tab after its delay; checks replace it to fire the keep by hand.</summary>
    internal Func<Func<bool>, TimeSpan, IDisposable> ScheduleKeep { get; set; } = (action, delay) => DispatcherTimer.Run(action, delay);
    /// <param name="build">False leaves the first build to the window, once its callbacks are set; at startup the dock would otherwise be built twice.</param>
    public DockSurface(LayoutSession session, Func<DockTab?, Control> renderContent, bool build = true)
    {
        Name = "WorkspaceWorkbench"; Session = session; this.renderContent = renderContent;
        ColumnDefinitions = new ColumnDefinitions($"{RailWidth},*,{RailWidth}");
        Grid.SetColumn(shell, 1); Grid.SetColumnSpan(overlay, 3);
        Children.Add(shell); Children.Add(overlay);
        Ui.Place(centerStack, globalStrip); Ui.Place(centerStack, centerBody, 1); Ui.Place(centerStack, globalBody, 1);
        centerRegion.Child = centerStack;
        Grid.SetColumn(centerRegion, 2); shell.Children.Add(centerRegion);
        foreach (var region in auxiliaryRegions.Values) shell.Children.Add(region);
        InstallPointerGestures();
        SizeChanged += (_, _) =>
        {
            if (Drawers) return;
            if (!shell.GetLogicalDescendants().OfType<ResizeHandle>().Any(handle => handle.IsActive))
                PreviewSides(new SideGeometry(GeometryState(), ShellWidth, Session.FixedLeft).Project());
        };
        Session.Changed += () => { CancelForLayoutChange(); if (!Retarget()) Rebuild(); };
        Session.ToolsChanged += RefreshTools;
        Session.Focused += () => { foreach (var update in activeTabUpdates.Values) update(); };
        Session.SelectionChanged += group =>
        {
            var resizing = CancelForLayoutChange();
            if (!resizing && selectionUpdates.TryGetValue(group, out var update) && CenterTabs?.Invoke() == renderedMode) { update(); RebuildRails(); }
            // A phone's side pages draw no group of their own: only Tools' sections show what a side group selects.
            else if (Drawers && !resizing && Session.Group(group).Region != "center" && CenterTabs?.Invoke() == renderedMode) { RefreshSections(); RebuildRails(); }
            else Rebuild();
        };
        if (build) Rebuild();
    }

    /// <summary>The global tabs' strip on top of the main column; null when they are off.</summary>
    internal Control? GlobalStrip
    {
        get => globalStrip.Child;
        set
        {
            if (ReferenceEquals(globalStrip.Child, value)) return;
            globalStrip.Child = value; globalStrip.IsVisible = value is not null;
            if (topRightReserve.Width > 0 && Children.Count > 0 && !Drawers) Rebuild();
        }
    }

    /// <summary>Whether a global tab covers the project's center, whose tabs then do not take the keyboard.</summary>
    internal bool GlobalShown => globalBody.IsVisible;

    /// <summary>Shows a global tab's content over the project's center, or the project's center again (null). The side panels stay as they are.</summary>
    internal void ShowGlobal(Control? content)
    {
        if (content is not null) { globalBody.Background = Ui.Surface; globalBody.Mount(() => ReferenceEquals(content.Parent, globalBody) ? content : Adopt(content), keep: true); }
        else globalBody.Child = null;
        var shown = content is not null;
        if (globalBody.IsVisible == shown) return;
        globalBody.IsVisible = shown; centerBody.IsVisible = !shown;
        foreach (var update in activeTabUpdates.Values) update();
    }

    /// <summary>Whether the keyboard is in the shown global tab or its strip.</summary>
    internal bool GlobalFocused => globalBody.IsKeyboardFocusWithin || globalStrip.IsKeyboardFocusWithin;

    /// <summary>Whether a control sits in a side panel, so keys that act on tabs mean that panel's.</summary>
    internal bool InSidePanel(Visual control) => auxiliaryRegions.Values.Any(region => region.IsVisualAncestorOf(control));

    private bool CancelForLayoutChange()
    {
        var active = dragging;
        var resizing = false;
        CancelDrag();
        foreach (var handle in shell.GetLogicalDescendants().OfType<ResizeHandle>())
            resizing |= handle.AbortGesture();
        if (active || resizing) GestureCanceled?.Invoke();
        return resizing;
    }

    private void RefreshTools()
    {
        renderedTools = Session.Tools;
        if (!Retarget()) Rebuild();
        else RebuildRails(force: true);
    }

    public void Rebuild()
    {
        // A pressed tab or separator keeps its control until the pointer is released, or its click or drag is lost; FlushRefresh then rebuilds.
        if (draft is not null || shell.GetLogicalDescendants().OfType<ResizeHandle>().Any(handle => handle.IsActive))
        { rebuildPending = true; return; }
        // Everything is drawn anew, which detaches what the bodies show; focus goes back where it was (a terminal's cached view).
        var top = TopLevel.GetTopLevel(this);
        var focused = top?.FocusManager?.GetFocusedElement() as Control;
        if (focused is not null && TopLevel.GetTopLevel(focused) != top) focused = null;
        RebuildAll();
        if (focused is not null && top?.FocusManager?.GetFocusedElement() != focused) RestoreFocus(top, focused);
    }

    private void RestoreFocus(TopLevel? top, Control focused)
    {
        if (TopLevel.GetTopLevel(focused) == top && focused.IsEffectivelyVisible && focused.Focus()) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (top?.FocusManager?.GetFocusedElement() is Control now && now != top && TopLevel.GetTopLevel(now) == top) return;
            var target = TopLevel.GetTopLevel(focused) == top ? focused : focused.Name is { } name
                ? this.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name && Equals(control.Tag, focused.Tag)) : null;
            target?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void RebuildAll()
    {
        FullRebuilds++;
        rebuildPending = false;
        renderedTools = Session.Tools;
        refreshPending = false;
        CancelDrag();
        foreach (var host in contentHosts) host.Child = null;
        contentHosts.Clear(); builtGroups.Clear(); tabSites.Clear(); groupHeaders.Clear(); selectionUpdates.Clear(); tabRetitles.Clear();
        activeTabUpdates.Clear(); phonePanes.Clear();
        modifiedUpdates.Clear(); centerActionUpdates.Clear(); sites.Clear(); nestedStrips.Clear(); tabTails.Clear(); groupTails.Clear(); stripLayouts.Clear();
        renderedMode = CenterTabs?.Invoke();
        foreach (var control in shell.Children.Where(control => control != centerRegion && !auxiliaryRegions.Values.Contains(control)).ToArray())
            shell.Children.Remove(control);
        centerBody.Child = null;
        foreach (var region in auxiliaryRegions.Values)
        {
            region.Child = null; region.IsVisible = false;
            region.Width = double.NaN; region.HorizontalAlignment = HorizontalAlignment.Stretch; region.ZIndex = 0; region.Background = null;
            Grid.SetColumnSpan(region, 1);
        }
        shell.RowDefinitions.Clear(); shell.ColumnDefinitions.Clear();
        var state = Session.State;
        if (Drawers) { RebuildDrawers(state); RebuildRails(); return; }
        var geometry = GeometryState();
        var widths = new SideGeometry(geometry, ShellWidth, Session.FixedLeft).Project();
        var left = SideGeometry.Shown(geometry, "left");
        var right = SideGeometry.Shown(geometry, "right");
        shell.ColumnDefinitions.Add(new(left ? new GridLength(widths.Left, GridUnitType.Star) : new GridLength(0)));
        shell.ColumnDefinitions.Add(new(new GridLength(left ? 1 : 0)));
        shell.ColumnDefinitions.Add(new(new GridLength(Math.Max(double.Epsilon, widths.Center), GridUnitType.Star)));
        shell.ColumnDefinitions.Add(new(new GridLength(right ? 1 : 0)));
        shell.ColumnDefinitions.Add(new(right ? new GridLength(widths.Right, GridUnitType.Star) : new GridLength(0)));
        shell.RowDefinitions.Add(new(new GridLength(1, GridUnitType.Star)));
        centerBody.Child = BuildCenter(state.Center);
        if (left) PlaceAuxiliary(Home ? BuildHomePane() : BuildAuxiliary("left"), "left", 0, 1);
        if (right) PlaceAuxiliary(BuildAuxiliary("right"), "right", 4, 1);
        if (left) OuterSeparator("left", 1, 1);
        if (right) OuterSeparator("right", 3, 1);
        ReserveTopRight(right);
        RebuildRails();
        renderedStructure = Structure();
        NestedStripsChanged?.Invoke(nestedStrips);
    }

    // The strip at the top of the right column gets the system controls' width as padding; with no right column the centre starts below them.
    private void ReserveTopRight(bool right)
    {
        topRightStrip = null;
        centerRegion.Margin = default; globalStrip.MinHeight = 0; globalStrip.Padding = default;
        foreach (var region in auxiliaryRegions.Values) region.Margin = default;
        if (topRightReserve.Width <= 0) return;
        if (!right && globalStrip.Child is not null)
        {
            // The global strip is the top right then: it takes the row, and its controls stop before the window's.
            globalStrip.MinHeight = topRightReserve.Height; globalStrip.Padding = new Thickness(0, 0, topRightReserve.Width, 0);
            globalStrip.Background = Ui.Elevated;
            topRightStrip = globalStrip;
            return;
        }
        if (!right) { centerRegion.Margin = new Thickness(0, topRightReserve.Height, 0, 0); return; }
        var side = auxiliaryRegions["right"];
        if (side.GetLogicalDescendants().OfType<Border>().FirstOrDefault(border => border.Name?.StartsWith("TabStrip_", StringComparison.Ordinal) == true) is { } strip)
        {
            strip.Padding = new Thickness(strip.Padding.Left, strip.Padding.Top, strip.Padding.Right + topRightReserve.Width, strip.Padding.Bottom);
            topRightStrip = strip;
        }
        else side.Margin = new Thickness(0, topRightReserve.Height, 0, 0);
    }

    private bool Side(string region) => (region == "left" ? Session.State.LeftVisible : Session.State.RightVisible) &&
        Session.State.Groups.Any(group => group.Region == region);

    // On compact screens each side is a page over the whole workbench; only the pages on screen are built.
    private void RebuildDrawers(DockState state)
    {
        foreach (var width in new[] { 0d, 0, 1, 0, 0 }) shell.ColumnDefinitions.Add(new(new GridLength(width, width > 0 ? GridUnitType.Star : GridUnitType.Pixel)));
        shell.RowDefinitions.Add(new(new GridLength(1, GridUnitType.Star)));
        centerBody.Child = BuildCenter(state.Center);
        pageBodies.Clear();
        foreach (var frame in auxiliaryRegions.Values)
        {
            Grid.SetRow(frame, 0); Grid.SetColumn(frame, 0); Grid.SetRowSpan(frame, 1); Grid.SetColumnSpan(frame, 5);
            frame.ZIndex = 11; frame.Background = Ui.Sidebar;
        }
        renderedStructure = Structure();
        SwitchPage();
        NestedStripsChanged?.Invoke(nestedStrips);
    }

    /// <summary>
    /// Draws every tab strip again for a change outside the layout, such as a plugin's tab icon, keeping each group's
    /// body mounted; only a change the groups cannot take in place redraws the whole surface. The change comes whenever a
    /// program in some terminal is recognized, so it waits while a strip is in use: a redraw takes every strip control out of
    /// the tree, which loses the click (or right click) of a pressed one and closes the menu open on one.
    /// </summary>
    public void RefreshChrome()
    {
        // One wait at a time; it draws whatever is current when it ends.
        if (chromePending) return;
        var controls = groupHeaders.Values.SelectMany(header => header.GetSelfAndLogicalDescendants()).OfType<Control>().ToArray();
        // A press captures the pointer until its release, whichever button it is; the control also loses it when something else removes it.
        if (lastPressed?.Captured is InputElement held && groupHeaders.Values.Any(header => header.IsVisualAncestorOf(held)))
        {
            chromePending = true;
            held.PointerCaptureLost += Released;
            void Released(object? sender, PointerCaptureLostEventArgs change)
            {
                held.PointerCaptureLost -= Released;
                ResumeChrome();
            }
        }
        else if (controls.Select(control => control.ContextMenu).FirstOrDefault(menu => menu?.IsOpen == true) is { } open)
        {
            chromePending = true;
            open.Closed += Closed;
            void Closed(object? sender, EventArgs change)
            {
                open.Closed -= Closed;
                ResumeChrome();
            }
        }
        else if (!Retarget(chrome: true)) Rebuild();
    }

    // Posted, so the click or menu that ends the wait is handled before its control leaves the tree.
    private void ResumeChrome() => Dispatcher.UIThread.Post(() => { chromePending = false; RefreshChrome(); });

    private bool Retarget(bool chrome = false)
    {
        if (draft is not null || shell.GetLogicalDescendants().OfType<ResizeHandle>().Any(handle => handle.IsActive)) return false;
        if (!renderedTools.SequenceEqual(Session.Tools) || CenterTabs?.Invoke() != renderedMode || Structure() != renderedStructure) return false;
        foreach (var (id, built) in builtGroups.ToArray())
        {
            var signature = GroupSignature(id);
            if (!chrome && signature == built.Signature) selectionUpdates[id]();
            else if (chrome || !Retitle(id, built, signature)) RebuildGroup(Session.Group(id), built);
        }
        if (Drawers) { RefreshSections(); SwitchPage(); }
        RebuildRails(force: chrome);
        NestedStripsChanged?.Invoke(nestedStrips);
        return true;
    }

    private string Structure()
    {
        var structure = Session.State.Copy();
        structure.Workspaces = []; structure.ActiveWorkspace = "";
        // Per-project pane bookkeeping: what it changes on screen is already in the groups and visibility above.
        structure.ActiveProject = ""; structure.DefaultProjectPanes = null; structure.ProjectPanes = [];
        // A phone shows one side at a time as a page, which moves without redrawing the others.
        if (Drawers) { structure.LeftVisible = false; structure.RightVisible = false; }
        return (Home ? "home:" : "") + JsonSerializer.Serialize(structure, AppJson.Default.DockState);
    }

    // Selection is left out: an unchanged group applies it through its selection update.
    private string GroupSignature(string id, bool terminalTitles = true)
    {
        var tabs = Session.Tabs(id);
        IReadOnlyList<DockTab> shown = terminalTitles ? tabs : [.. tabs.Select(tab => tab.Kind == "terminal" ? tab with { Title = "" } : tab)];
        // The folder lines that tell same-named tabs apart depend on every title, so they are part of the shape.
        var subtitles = string.Join("\n", AmbiguousSubtitles(tabs).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
        return JsonSerializer.Serialize(new GroupSignature(shown, [.. tabs.Where(tab => tab.IsTool).Select(tab => Session.Tool(tab.Id))], Session.View.Panes.GetValueOrDefault(id)), AppJson.Default.GroupSignature)
            + (terminalTitles ? "" : "\n" + subtitles);
    }

    // A terminal's title follows the program in it and can change several times a second. Redrawing the group for that
    // would detach the terminal itself: a click in progress would be lost and an open flyout or menu in it would close.
    private bool Retitle(string id, BuiltGroup built, string signature)
    {
        if (built.Retitles is not { } retitles || GroupSignature(id, terminalTitles: false) != built.Untitled) return false;
        var tabs = Session.Tabs(id).Where(tab => tab.Kind == "terminal").ToArray();
        if (tabs.Any(tab => !retitles.ContainsKey(tab.Id))) return false;
        foreach (var tab in tabs) retitles[tab.Id](Session.ToolTitle(tab));
        builtGroups[id] = built with { Signature = signature };
        selectionUpdates[id]();
        return true;
    }

    private Control BuildTrackedGroup(DockGroup group, (Grid Panel, DockPanel Body)? kept = null)
    {
        activeTabUpdates.Remove(group.Id);
        ForgetTails(group.Id);
        int hosts = contentHosts.Count, placed = sites.Count, modified = modifiedUpdates.Count, actions = centerActionUpdates.Count;
        tabRetitles.Remove(group.Id);
        var control = BuildGroup(group, kept);
        builtGroups[group.Id] = new(control, GroupSignature(group.Id), [.. contentHosts.Skip(hosts)], [.. sites.Skip(placed)],
            [.. modifiedUpdates.Skip(modified)], [.. centerActionUpdates.Skip(actions)], GroupSignature(group.Id, terminalTitles: false), tabRetitles.GetValueOrDefault(group.Id));
        return control;
    }

    /// <summary>How often the surface redrew everything, and how often one group; checks read them.</summary>
    internal int FullRebuilds { get; private set; }
    internal int GroupRebuilds { get; private set; }

    // A group whose tabs changed gets a new strip around the body it already has: the panel and the body stay in the
    // tree, so a terminal shown in it is never detached and keeps keyboard focus (an agent's turn changes tabs often).
    private void RebuildGroup(DockGroup group, BuiltGroup built)
    {
        GroupRebuilds++;
        (Grid, DockPanel)? kept = !group.Folded && !(Session.FixedLeft && group.Region == "left") &&
            built.Control is Grid shown && built.Hosts is [DockPanel body] && body.Parent == shown ? (shown, body) : null;
        foreach (var host in built.Hosts) { if (kept?.Item2 != host) host.Child = null; contentHosts.Remove(host); }
        foreach (var site in built.Sites) sites.Remove(site);
        foreach (var update in built.Modified) modifiedUpdates.Remove(update);
        foreach (var update in built.CenterActions) centerActionUpdates.Remove(update);
        var old = built.Control;
        var parent = old.Parent;
        var control = BuildTrackedGroup(group, kept);
        if (ReferenceEquals(control, old)) return;
        control.ClipToBounds = old.ClipToBounds;
        Grid.SetRow(control, Grid.GetRow(old)); Grid.SetColumn(control, Grid.GetColumn(old));
        Grid.SetRowSpan(control, Grid.GetRowSpan(old)); Grid.SetColumnSpan(control, Grid.GetColumnSpan(old));
        if (parent is Panel panel) panel.Children[panel.Children.IndexOf(old)] = control;
        else if (parent is Decorator decorator) decorator.Child = control;
    }

    private void PlaceSide(Control control, int column, int span)
    {
        Ui.Place(shell, control, 0, column); Grid.SetRowSpan(control, span);
    }

    private void PlaceAuxiliary(Control control, string region, int column, int span)
    {
        var frame = auxiliaryRegions[region];
        frame.Child = control; frame.IsVisible = true;
        Grid.SetRow(frame, 0); Grid.SetColumn(frame, column); Grid.SetRowSpan(frame, span);
    }

    private void OuterSeparator(string region, int column, int span)
    {
        var direction = region == "left" ? 1 : -1;
        SideGeometry Geometry() => new(GeometryState(), ShellWidth);
        double Width((double Left, double Center, double Right) geometry) => region == "left" ? geometry.Left : geometry.Right;
        double Extent() => Math.Max(1, ShellWidth);
        var splitter = Separator(true,
            delta => PreviewSides(Geometry().Resize(region, delta / Extent())),
            delta => CommitSideWidth(region, Width(Geometry().Resize(region, delta / Extent()))), Rebuild);
        splitter.Name = region + "Separator";
        splitter.ConfigureRange(() =>
        {
            var value = Width(Geometry().Project());
            var opposite = region == "left" ? GeometryState().RightWidth : GeometryState().LeftWidth;
            var maximum = Math.Min(Math.Min(.7, 1 - opposite - 1e-6), Width(Geometry().Resize(region, direction)));
            var minimum = SideFloor(region);
            return maximum < minimum ? (value, value, value) : (value, minimum, maximum);
        }, value => CommitSideWidth(region, value));
        PlaceSide(splitter, column, span);
    }

    private double SideFloor(string region) =>
        region == "left" && Session.FixedLeft ? SideGeometry.FixedLeftMinimum(ShellWidth) : SideGeometry.SideMinimum(ShellWidth);

    private void CommitSideWidth(string region, double width)
    {
        // At Project Home the left side is its own Projects pane, whose width and visibility are its own.
        var home = Home && region == "left";
        var opposite = region == "left" ? GeometryState().RightWidth : GeometryState().LeftWidth;
        var available = Math.Max(double.Epsilon, 1 - opposite);
        var maximum = Math.Max(double.Epsilon, Math.Min(.7, available - Math.Min(1e-6, available / 2)));
        Session.Geometry(state =>
        {
            var value = Math.Clamp(width, Math.Min(SideFloor(region), maximum), maximum);
            if (home) state.HomeProjectsWidth = value;
            else if (region == "left") state.LeftWidth = value;
            else state.RightWidth = value;
        });
    }

    private void PreviewSides((double Left, double Center, double Right) widths)
    {
        if (shell.ColumnDefinitions.Count != 5 || Drawers) return;
        if (SideGeometry.Shown(GeometryState(), "left"))
            shell.ColumnDefinitions[0].Width = new(widths.Left, GridUnitType.Star);
        shell.ColumnDefinitions[2].Width = new(Math.Max(double.Epsilon, widths.Center), GridUnitType.Star);
        if (SideGeometry.Shown(GeometryState(), "right"))
            shell.ColumnDefinitions[4].Width = new(widths.Right, GridUnitType.Star);
    }

    private Control BuildCenter(CenterNode node)
    {
        if (node.IsLeaf) return BuildTrackedGroup(Session.Group(node.GroupId));
        var horizontal = node.Axis == "horizontal";
        var grid = new Grid();
        if (horizontal)
        {
            grid.ColumnDefinitions.Add(new(new GridLength(node.Ratio, GridUnitType.Star)));
            grid.ColumnDefinitions.Add(new(new GridLength(1)));
            grid.ColumnDefinitions.Add(new(new GridLength(1 - node.Ratio, GridUnitType.Star)));
        }
        else
        {
            grid.RowDefinitions.Add(new(new GridLength(node.Ratio, GridUnitType.Star)));
            grid.RowDefinitions.Add(new(new GridLength(1)));
            grid.RowDefinitions.Add(new(new GridLength(1 - node.Ratio, GridUnitType.Star)));
        }
        var first = BuildCenter(node.First!); var second = BuildCenter(node.Second!);
        // Side by side, a document that names a least width (a chat) keeps it: the splitter stops there and the neighbor yields.
        var firstMinimum = horizontal ? Math.Max(320, SideMinimum(node.First!)) : 180;
        var secondMinimum = horizontal ? Math.Max(320, SideMinimum(node.Second!)) : 180;
        if (horizontal) { grid.ColumnDefinitions[0].MinWidth = SideMinimum(node.First!); grid.ColumnDefinitions[2].MinWidth = SideMinimum(node.Second!); }
        Ui.Place(grid, first); Ui.Place(grid, second, horizontal ? 0 : 2, horizontal ? 2 : 0);
        var signature = node.First!.Leaves().First();
        var ratio = node.Ratio;
        double Value(double delta)
        {
            var extent = horizontal ? grid.Bounds.Width : grid.Bounds.Height;
            return extent < firstMinimum + secondMinimum ? ratio : Math.Clamp(ratio + delta / extent, firstMinimum / extent, 1 - secondMinimum / extent);
        }
        void Preview(double value)
        {
            if (horizontal) { grid.ColumnDefinitions[0].Width = new(value, GridUnitType.Star); grid.ColumnDefinitions[2].Width = new(1 - value, GridUnitType.Star); }
            else { grid.RowDefinitions[0].Height = new(value, GridUnitType.Star); grid.RowDefinitions[2].Height = new(1 - value, GridUnitType.Star); }
        }
        var splitter = Separator(horizontal, delta => Preview(Value(delta)),
            delta => Session.Geometry(state => FindSplit(state.Center, signature, node.Axis)!.Ratio = Value(delta)), Rebuild);
        splitter.Name = "CenterSeparator_" + signature + "_" + node.Second!.Leaves().First();
        splitter.ConfigureRange(() =>
        {
            var extent = horizontal ? grid.Bounds.Width : grid.Bounds.Height;
            var current = FindSplit(Session.State.Center, signature, node.Axis)!.Ratio;
            return extent < firstMinimum + secondMinimum ? (current, current, current) : (current, firstMinimum / extent, 1 - secondMinimum / extent);
        }, value => Session.Geometry(state => FindSplit(state.Center, signature, node.Axis)!.Ratio = value));
        grid.SizeChanged += (_, _) => splitter.IsEnabled = (horizontal ? grid.Bounds.Width : grid.Bounds.Height) >= firstMinimum + secondMinimum;
        Ui.Place(grid, splitter, horizontal ? 0 : 1, horizontal ? 1 : 0);
        return grid;
    }

    private static CenterNode? FindSplit(CenterNode node, string first, string axis)
    {
        if (node.IsLeaf) return null;
        if (node.Axis == axis && node.First!.Leaves().First() == first) return node;
        return FindSplit(node.First!, first, axis) ?? FindSplit(node.Second!, first, axis);
    }

    public void RefreshContents()
    {
        if (draft is not null || shell.GetLogicalDescendants().OfType<ResizeHandle>().Any(handle => handle.IsActive))
        { refreshPending = true; return; }
        refreshPending = false;
        RefreshContents(Array.Empty<string>());
    }

    private void FlushRefresh()
    {
        if (railsPending) Dispatcher.UIThread.Post(() => { if (railsPending) RebuildRails(force: true); });
        if (rebuildPending) Dispatcher.UIThread.Post(() =>
        {
            if (rebuildPending) Rebuild();
        });
        else if (refreshPending) Dispatcher.UIThread.Post(() => { if (refreshPending) RefreshContents(); });
    }

    private ResizeHandle Separator(bool horizontal, Action<double> preview, Action<double> commit, Action cancel)
    {
        var handle = new ResizeHandle(horizontal, preview, commit, cancel);
        handle.GestureEnded += FlushRefresh;
        return handle;
    }
}