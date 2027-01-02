using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;


namespace Tereditor.UI.Docking;

public sealed partial class DockSurface
{
    private sealed record DragDraft(string Tab, string Source, Point Origin, long Epoch, PointerPressedEventArgs Trigger, long ReadyAt)
    {
        public IPointer Pointer => Trigger.Pointer;
        /// <summary>Whether <see cref="DragOut"/> was already asked about this drag.</summary>
        public bool OfferedOut { get; set; }
    }
    /// <summary>A drop: an insertion, a new group at an edge, a hidden region, or (with <see cref="PaneWith"/>) sharing a pane with that tab.</summary>
    private sealed record DropTarget(string Group, int Index, string Edge, Rect Bounds, string Region = "", string PaneWith = "", string Direction = "", int Boundary = -1);
    private sealed record DropSite(DropTarget Target, Action<bool> Paint, bool Priority = false);
    private readonly Dictionary<(string Group, int Index, string Edge), bool> dropValidity = [];
    private DragDraft? draft;
    private DropTarget? drop;
    private IPointer? capturedPointer;
    private WindowBase? dragWindow;
    private IPointer? lastPressed;
    private bool dragging;
    public bool IsDragging => dragging;
    /// <summary>Raised when a tab drag starts or ends.</summary>
    public event Action? DraggingChanged;
    /// <summary>
    /// A tab drag left the window. The handler may turn it into a platform drag: it calls the claim when it is ready,
    /// which ends the docking drag and returns false when that drag is already over.
    /// </summary>
    internal Action<DockTab, PointerPressedEventArgs, Func<bool>>? DragOut { get; set; }

    private bool IsWindowActive() => dragWindow is not { IsActive: false } && TopLevel.GetTopLevel(this) is not WindowBase { IsActive: false };

    private void OnWindowDeactivated(object? sender, EventArgs e) => CancelDrag();

    private void InstallPointerGestures()
    {
        AttachedToVisualTree += (_, _) =>
        {
            if (dragWindow is not null) dragWindow.Deactivated -= OnWindowDeactivated;
            dragWindow = TopLevel.GetTopLevel(this) as WindowBase;
            if (dragWindow is not null) dragWindow.Deactivated += OnWindowDeactivated;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            CancelDrag();
            if (dragWindow is not null) dragWindow.Deactivated -= OnWindowDeactivated;
            dragWindow = null;
        };
        AddHandler(PointerPressedEvent, (_, e) => lastPressed = e.Pointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (draft is null || draft.Epoch != Session.Epoch || draft.Pointer != e.Pointer) return;
            if (!IsWindowActive()) { CancelDrag(); return; }
            var position = e.GetPosition(this);
            if (!dragging)
            {
                if (Math.Abs(position.X - draft.Origin.X) + Math.Abs(position.Y - draft.Origin.Y) < 5) return;
                if (Environment.TickCount64 < draft.ReadyAt) { CancelDrag(); return; }
                dragging = true; capturedPointer = e.Pointer; e.Pointer.Capture(this);
                DraggingChanged?.Invoke();
            }
            PaintTargets(position);
            PaintPreview(position);
            e.Handled = true;
            OfferDragOut(e);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (draft is not null && draft.Pointer != e.Pointer) return;
            if (!dragging) { draft = null; FlushRefresh(); return; }
            var origin = draft; var destination = drop;
            var active = IsWindowActive();
            CancelDrag();
            if (active && origin is not null && destination is not null && origin.Epoch == Session.Epoch)
            {
                if (destination.Boundary >= 0) Session.MoveToNewGroupAt(origin.Tab, origin.Source, destination.Region, destination.Boundary);
                else if (destination.PaneWith.Length > 0) Session.GroupTabs(destination.Group, origin.Tab, destination.PaneWith, destination.Direction);
                else if (destination.Region.Length > 0) Session.MoveToRegion(origin.Tab, origin.Source, destination.Region);
                else Session.Move(origin.Tab, origin.Source, destination.Group, destination.Index, destination.Edge);
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerCaptureLost += (_, _) => { if (draft is not null || dragging) CancelDrag(); };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && draft is not null) { CancelDrag(); e.Handled = true; }
            else if (e.Key == Key.F6 && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                // A folded side pane is visited through its rail entry, its focus endpoint.
                var endpoints = new Dictionary<string, Control>(groupHeaders);
                foreach (var (group, entry) in railEntries)
                    if (Session.State.Groups.FirstOrDefault(item => item.Id == group) is { Folded: true }) endpoints[group] = entry;
                var visible = endpoints.Keys.OrderBy(id => RectOf(endpoints[id]).Top).ThenBy(id => RectOf(endpoints[id]).Left).ToArray();
                if (visible.Length == 0) return;
                var active = Array.IndexOf(visible, Session.View.FocusedGroup);
                var direction = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
                var next = visible[(active + direction + visible.Length) % visible.Length];
                var tab = Session.Selected(next);
                if (tab is not null) Session.Select(next, tab.Id);
                else Session.Focus(next);
                FocusGroup(next); e.Handled = true;
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void ArmDrag(PointerPressedEventArgs e, string tab, string source)
    {
        if (!IsWindowActive()) return;
        if (e.Pointer.Type == PointerType.Mouse && e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        dropValidity.Clear();
        // A touch must be held first: one that moves earlier drops the draft, so a finger can still scroll Projects.
        draft = new(tab, source, e.GetPosition(this), Session.Epoch, e,
            e.Pointer.Type == PointerType.Touch ? Environment.TickCount64 + 500 : 0);
    }

    private void OfferDragOut(PointerEventArgs e)
    {
        if (draft is not { OfferedOut: false } current || DragOut is null || TopLevel.GetTopLevel(this) is not { } top) return;
        if (new Rect(top.ClientSize).Contains(e.GetPosition(top))) return;
        if (Session.Tabs(current.Source).FirstOrDefault(item => item.Id == current.Tab) is not { } tab) return;
        current.OfferedOut = true;
        DragOut(tab, current.Trigger, () =>
        {
            if (!ReferenceEquals(draft, current) || !dragging) return false;
            CancelDrag();
            return true;
        });
    }

    private void CancelDrag()
    {
        var wasDragging = dragging;
        draft = null; drop = null; dragging = false; overlay.Children.Clear(); dropValidity.Clear(); Cursor = null;
        var pointer = capturedPointer; capturedPointer = null;
        pointer?.Capture(null);
        FlushRefresh();
        if (wasDragging) DraggingChanged?.Invoke();
    }

    // The dragged tab follows the pointer, as the browser's drag image does in the reference. It is a panel rather than a
    // border so it never reads as a drop hint.
    private void PaintPreview(Point point)
    {
        var tab = draft is null ? null : Session.Tabs(draft.Source).FirstOrDefault(item => item.Id == draft.Tab);
        if (tab is null) return;
        var preview = new Panel
        {
            Name = "DragPreview",
            Children =
            {
                new Border
                {
                    Background = Ui.Elevated,
                    BorderBrush = Ui.BorderBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(12, 4),
                    Child = Ui.Text(Session.ToolTitle(tab), Ui.TextBrush)
                }
            }
        };
        Canvas.SetLeft(preview, point.X + 12); Canvas.SetTop(preview, point.Y + 8);
        overlay.Children.Add(preview);
    }

    private Rect RectOf(Control control)
    {
        var position = control.TranslatePoint(default, this);
        return position is null ? default : new(position.Value, control.Bounds.Size);
    }

    private void PaintTargets(Point point)
    {
        overlay.Children.Clear(); drop = null;
        if (draft is null) return;
        var tab = Session.Tabs(draft.Source).FirstOrDefault(item => item.Id == draft.Tab);
        if (tab is null) return;
        // A terminal moves only within its own workspace: over another workspace's or project's row nothing is offered,
        // not even the destinations of the pane that lists them.
        if (tab.Kind == "terminal" && ForeignWorkspace is { } foreign && this.GetVisualAt(point, visual => visual is not InputElement { IsHitTestVisible: false }) is { } hit &&
            hit.GetSelfAndVisualAncestors().OfType<Control>().Any(foreign))
        {
            Cursor = NotAllowed;
            return;
        }
        var candidates = new List<DropSite>();
        bool Legal(string group, int index, string edge = "")
        {
            var key = (group, index, edge);
            if (!dropValidity.TryGetValue(key, out var valid))
            {
                valid = group.StartsWith("restore:", StringComparison.Ordinal)
                    ? Session.CanMoveToRegion(draft.Tab, draft.Source, group[8..])
                    : Session.CanMove(draft.Tab, draft.Source, group, index, edge);
                dropValidity[key] = valid;
            }
            return valid;
        }
        foreach (var site in sites.OrderByDescending(site => site.Header))
        {
            var bounds = RectOf(site.Control);
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            if (site.Group.StartsWith("restore:", StringComparison.Ordinal))
            {
                if (!Legal(site.Group, 0)) continue;
                candidates.Add(new(new("", 0, "", bounds, site.Group[8..]), active =>
                {
                    var hint = Hint(bounds, active);
                    hint.CornerRadius = new CornerRadius(0);
                    hint.BorderThickness = new Thickness(active ? 2 : 1);
                }));
                continue;
            }
            var group = Session.Group(site.Group);
            if (tab.Kind != "terminal" && tab.IsTool == (group.Region == "center")) continue;
            if (site.Header && stripLayouts.TryGetValue(site.Group, out var layout) && layout.Style != StripStyle.Horizontal)
            {
                ColumnTargets(site.Group, tab, layout.Scroller, Legal, candidates);
                continue;
            }
            if (site.Header)
            {
                var members = tabSites.GetValueOrDefault(site.Group) ?? [];
                var tabArea = new Rect(bounds.TopLeft, new Size(((Grid)site.Control).ColumnDefinitions[0].ActualWidth, bounds.Height));
                // Tabs are the only visible strip targets. The rest of the strip still appends, but it shows the
                // same insertion line after the last tab instead of a strip-wide frame; only an empty strip is framed.
                // A tool pane's plain header lists no tabs; it appends after the pane's tools.
                var append = members.Count > 0 ? members.Count : Session.Tabs(site.Group).Count;
                if (Legal(site.Group, append))
                {
                    var lastTab = members.Count > 0 ? RectOf(members[^1].Control) : default;
                    var endMarker = new Rect(lastTab.Right - 2, bounds.Top, 2, bounds.Height).Intersect(tabArea);
                    candidates.Add(new(new(site.Group, append, "", bounds), active =>
                    {
                        if (members.Count > 0)
                        {
                            if (!active || endMarker.Width <= 0) return;
                            var marker = Hint(endMarker, true);
                            marker.Background = Ui.Accent;
                            marker.BorderThickness = new Thickness(0);
                            marker.CornerRadius = new CornerRadius(0);
                            return;
                        }
                        var hint = Hint(bounds, active);
                        hint.CornerRadius = new CornerRadius(0);
                        hint.BorderThickness = new Thickness(active ? 2 : 1);
                        hint.Background = active ? Ui.PrimarySubtle : Brushes.Transparent;
                    }));
                }
                for (var i = 0; i < members.Count; i++)
                {
                    var member = RectOf(members[i].Control);
                    foreach (var after in new[] { false, true })
                    {
                        var index = i + (after ? 1 : 0);
                        if (!Legal(site.Group, index)) continue;
                        var half = new Rect(after ? member.Center.X : member.Left, member.Top, member.Width / 2, member.Height).Intersect(tabArea);
                        if (half.Width <= 0 || half.Height <= 0) continue;
                        var markerBounds = new Rect(after ? member.Right - 2 : member.Left, bounds.Top, 2, bounds.Height).Intersect(tabArea);
                        candidates.Add(new(new(site.Group, index, "", half), active =>
                        {
                            if (!active || markerBounds.Width <= 0) return;
                            var marker = Hint(markerBounds, true);
                            marker.Background = Ui.Accent;
                            marker.BorderThickness = new Thickness(0);
                            marker.CornerRadius = new CornerRadius(0);
                        }));
                    }
                }
                continue;
            }
            // The main column holds one group: tabs are arranged there as tab groups, never as custom splits.
            if (group.Region == "center") continue;
            var header = RectOf(groupHeaders[group.Id]);
            var section = group.Folded ? bounds : new Rect(bounds.Left, header.Top, bounds.Width, bounds.Bottom - header.Top);
            if (group.Folded && Legal(site.Group, Session.Tabs(site.Group).Count))
                candidates.Add(new(new(site.Group, Session.Tabs(site.Group).Count, "", bounds), active =>
                {
                    var hint = Hint(bounds, active);
                    hint.CornerRadius = new CornerRadius(0);
                    hint.BorderThickness = new Thickness(0);
                }));
            foreach (var edge in new[] { "before", "after" })
            {
                if (!Legal(site.Group, 0, edge)) continue;
                var direction = edge == "before" ? "top" : "bottom";
                var half = AuxiliaryTarget(section, direction);
                if (half.Width <= 0 || half.Height <= 0) continue;
                candidates.Add(new(new(site.Group, 0, edge, half), active => Hint(half, active)));
            }
        }
        // Rails: an entry's halves insert into its pane, and each cluster boundary creates a pane there.
        foreach (var site in railSites)
        {
            var bounds = RectOf(site.Control);
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            if (site.Boundary >= 0)
            {
                var key = ("boundary:" + site.Region, site.Boundary, "");
                if (!dropValidity.TryGetValue(key, out var valid))
                    dropValidity[key] = valid = Session.CanMoveToNewGroupAt(draft.Tab, draft.Source, site.Region, site.Boundary);
                if (!valid) continue;
                var line = new Rect(bounds.Left + 4, bounds.Center.Y - 1, Math.Max(0, bounds.Width - 8), 2);
                candidates.Add(new(new("", 0, "", bounds, site.Region, Boundary: site.Boundary), active =>
                {
                    var marker = Hint(active ? line : bounds, active);
                    marker.CornerRadius = new CornerRadius(0);
                    if (active) { marker.Background = Ui.Accent; marker.BorderThickness = new Thickness(0); }
                }));
                continue;
            }
            if (!Legal(site.Group, site.Index)) continue;
            if (!site.Half)
            {
                candidates.Add(new(new(site.Group, site.Index, "", bounds), active => Hint(bounds, active)));
                continue;
            }
            // An entry's halves insert before or after it in its pane, shown as the strip's 2px line turned sideways.
            var zone = new Rect(bounds.Left, site.After ? bounds.Center.Y : bounds.Top, bounds.Width, bounds.Height / 2);
            var insertion = new Rect(bounds.Left, site.After ? bounds.Bottom - 1 : bounds.Top - 1, bounds.Width, 2);
            candidates.Add(new(new(site.Group, site.Index, "", zone), active =>
            {
                if (!active) return;
                var marker = Hint(insertion, true);
                marker.Background = Ui.Accent; marker.BorderThickness = new Thickness(0); marker.CornerRadius = new CornerRadius(0);
            }));
        }
        var winner = candidates.Where(candidate => candidate.Target.Bounds.Contains(point))
            .OrderByDescending(candidate => candidate.Priority)
            .ThenBy(candidate => CornerDistance(candidate.Target.Bounds, point)).FirstOrDefault();
        drop = winner?.Target;
        foreach (var candidate in candidates) candidate.Paint(ReferenceEquals(candidate, winner));
        // A terminal stays in its workspace: over anything that is not one of its own workspace's destinations,
        // such as another workspace's row in Projects, the pointer says the drop is refused. Only the workspace_emigrate tool, with the user's approval, moves one across.
        Cursor = tab.Kind == "terminal" && drop is null ? NotAllowed : null;
    }

    private static readonly Cursor NotAllowed = new(StandardCursorType.No);

    // A column's rows: the top and bottom quarters insert before and after, and the band between them shows the dragged
    // tab together with that one, in the setting's arrangement or, over a pane member, the arrangement it joins.
    private void ColumnTargets(string group, DockTab tab, ScrollViewer scroller, Func<string, int, string, bool> legal, List<DropSite> candidates)
    {
        var members = tabSites.GetValueOrDefault(group) ?? [];
        var area = RectOf(scroller);
        if (area.Width <= 0 || area.Height <= 0) return;
        Action<bool> Line(Rect line) => active =>
        {
            if (!active || line.Width <= 0 || line.Height <= 0) return;
            var marker = Hint(line, true);
            marker.Background = Ui.Accent; marker.BorderThickness = new Thickness(0); marker.CornerRadius = new CornerRadius(0);
        };
        if (legal(group, members.Count, ""))
        {
            var last = members.Count > 0 ? RectOf(members[^1].Control) : new Rect(area.Left, area.Top, area.Width, 0);
            candidates.Add(new(new(group, members.Count, "", area), Line(new Rect(area.Left, last.Bottom - 2, area.Width, 2).Intersect(area))));
        }
        var sameGroup = Session.Tabs(group).Any(item => item.Id == tab.Id) && !tab.IsTool && Session.Group(group).Region == "center";
        var defaultDirection = CenterTabs?.Invoke().DefaultPaneDirection ?? "horizontal";
        for (var i = 0; i < members.Count; i++)
        {
            var row = RectOf(members[i].Control).Intersect(area);
            if (row.Height <= 0) continue;
            var quarter = row.Height / 4;
            foreach (var after in new[] { false, true })
            {
                var index = i + (after ? 1 : 0);
                if (!legal(group, index, "")) continue;
                var zone = new Rect(row.Left, after ? row.Bottom - quarter : row.Top, row.Width, quarter);
                candidates.Add(new(new(group, index, "", zone), Line(new Rect(row.Left, after ? row.Bottom - 2 : row.Top, row.Width, 2))));
            }
            var target = members[i].Tab;
            var pane = Session.PaneFor(group, target);
            if (!sameGroup || target == tab.Id || pane?.TabIds.Contains(tab.Id) == true) continue;
            var band = new Rect(row.Left, row.Top + quarter, row.Width, row.Height - 2 * quarter);
            var direction = pane?.Direction ?? defaultDirection;
            candidates.Add(new(new(group, 0, "", band, PaneWith: target, Direction: direction), active =>
            {
                var hint = Hint(band, active);
                hint.Tag = direction == "vertical" ? "DropShowUnder" : "DropShowBeside";
                hint.CornerRadius = new CornerRadius(0);
                hint.BorderThickness = new Thickness(active ? 2 : 0);
            }));
        }
    }

    private Border Hint(Rect rect, bool active)
    {
        var hint = new Border
        {
            Width = rect.Width,
            Height = rect.Height,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = active ? Ui.Accent : Ui.PrimarySoft,
            Background = active ? Ui.PrimarySoft : Ui.PrimarySubtle
        };
        Canvas.SetLeft(hint, rect.Left); Canvas.SetTop(hint, rect.Top); overlay.Children.Add(hint);
        return hint;
    }

    private static Rect AuxiliaryTarget(Rect bounds, string edge) => edge switch
    {
        "left" => new(bounds.Left + 4, bounds.Top + 4, bounds.Width / 2 - 4, bounds.Height - 8),
        "right" => new(bounds.Center.X, bounds.Top + 4, bounds.Width / 2 - 4, bounds.Height - 8),
        "top" => new(bounds.Left + 4, bounds.Top + 4, bounds.Width - 8, bounds.Height / 2 - 4),
        _ => new(bounds.Left + 4, bounds.Center.Y, bounds.Width - 8, bounds.Height / 2 - 4)
    };

    private static double CornerDistance(Rect bounds, Point point)
    {
        double Distance(Point corner) => Math.Sqrt(Math.Pow(corner.X - point.X, 2) + Math.Pow(corner.Y - point.Y, 2));
        return Math.Round((Distance(bounds.TopLeft) + Distance(bounds.TopRight) + Distance(bounds.BottomLeft) + Distance(bounds.BottomRight)) / 4, 4);
    }
}