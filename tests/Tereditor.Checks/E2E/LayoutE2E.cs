using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.UI.Docking;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

internal static class LayoutE2E
{
    internal static void Run(string root)
    {
        WindowGesturesE2E.Run(root);
        GestureCancellationE2E.Run(root);
        DropHintsE2E.Run(root);
        NarrowViewport(root);
        PointerSplit(root);
        SideSplitTargets(root);
        SideShortcuts(root);
        ZoomShortcuts(root);
        KeyboardTabsAndSeparators(root);
        OuterWidths(root);
        OverflowFades(root);
        LayoutFrameE2E.Run(root);
        NoSpecsOpensFiles(root);
        FoldKeepsCenter(root);
    }

    private static void FoldKeepsCenter(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-fold-keeps-center"));
        app.Open("README.md", true);
        var center = app.Center;
        var side = app.Window.Layout.State.Groups.First(group => group.Region == "right");
        // The main column holds one group, so the terminal sits in its own pane below the folded side group.
        app.Window.Layout.NewTerminal(side.Id);
        var terminalGroup = app.Window.Layout.State.Groups.Single(group => group.Region == "right" && app.Window.Layout.Tabs(group.Id).Any(tab => tab.Kind == "terminal"));
        Control? Terminal() => app.Window.GetLogicalDescendants().OfType<Border>().SingleOrDefault(panel => panel.Name == "DockBody_" + terminalGroup.Id)?.Child;
        var terminal = TerminalsE2E.View(app, app.Window.Layout.Tabs(terminalGroup.Id).Single(tab => tab.Kind == "terminal"));
        var body = app.Find<Border>("DockBody_" + center).Child;
        Require(body is not null && ReferenceEquals(Terminal(), terminal), "The fixture must mount a center document and a terminal.");
        foreach (var folded in new[] { true, false })
        {
            app.Window.Layout.Fold(side.Id); Settle();
            Require(app.Window.Layout.Group(side.Id).Folded == folded, "The side group must fold and unfold.");
            Require(ReferenceEquals(app.Find<Border>("DockBody_" + center).Child, body) && ReferenceEquals(Terminal(), terminal),
                "Folding a side group must keep the center editor and the terminal instead of rebuilding them.");
        }
        Console.WriteLine("PASS upstream fold-perf.spec.ts: folding a side group does not remount the center");
    }

    internal static void NoSpecsOpensFiles(string root)
    {
        var project = Path.Combine(root, "layout-no-specs");
        using var app = new E2eWorkspace(project, openFiles: false, prepare: _ =>
        {
            File.Delete(Path.Combine(project, "SPEC.md"));
            File.Delete(Path.Combine(project, "themes", "SPEC.md"));
        });
        var group = app.Window.Layout.State.Groups.Single(item => item.Tools.Any(tool => tool.Id == DockState.SpecsTool));
        Until(() => app.Window.Layout.Selected(group.Id)?.Id == "files");
        Require(app.Window.Layout.Tabs(group.Id).Any(tab => tab.Id == DockState.SpecsTool), "Specs must stay docked and one click away.");
        app.ShowTool("plugin:spec-dialect:specs"); Settle();
        Require(app.Window.Layout.Selected(group.Id)?.Id == DockState.SpecsTool, "A later choice of Specs must be the user's to keep.");
        Console.WriteLine("PASS upstream layout.spec.ts: a project with no specs opens its rail on Files, not on the empty Specs panel");
    }

    private static void SideSplitTargets(string root)
    {
        var directory = Path.Combine(root, "layout-side-splits");
        using var app = new E2eWorkspace(directory, prepare: _ => WorkspaceTabsE2E.Git(directory, "init", "-q", "-b", "main"));
        var files = app.Find<Button>("Tab_files");
        app.Click(files, mouseButton: MouseButton.Right); Until(() => files.ContextMenu!.IsOpen);
        // A move shows only where it can act: Move left needs a tab before this one, Move right one after it.
        var side = app.Window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == "files"));
        var sideOrder = app.Window.Layout.Tabs(side.Id).Select(tab => tab.Id).ToList();
        var at = sideOrder.IndexOf("files");
        var moves = new List<string>();
        if (at > 0) moves.Add("Move left");
        if (at < sideOrder.Count - 1) moves.Add("Move right");
        var entries = files.ContextMenu!.Items.OfType<MenuItem>()
            .Where(item => item.Header is string header && header != "Close group" && (!header.StartsWith("Move ", StringComparison.Ordinal) || item.IsVisible))
            .Select(item => (string)item.Header!).ToArray();
        Require(entries.SequenceEqual(["Close", .. moves, "Move to pane", "Split"]) &&
            files.ContextMenu.Items.OfType<MenuItem>().First().Icon is not null &&
            app.SplitItem(files, "Above") is not null && app.SplitItem(files, "Left") is not null &&
            ((MenuItem)files.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Split"))).Items.OfType<MenuItem>()
                .Select(item => (string)item.Header!).Take(2).SequenceEqual(["Above", "Below"]),
            "A side tab menu must read Close, then only the moves it can act on (Move left, Move right), Move to pane, Split (Above, Below, Left, Right), with Close group only where it can act.");
        foreach (var title in new[] { "Above", "Below" })
            Require(app.SplitItem(files, title).IsEnabled,
                "Side tabs must offer enabled above and below split actions.");
        files.ContextMenu!.Close();
        string[] Order() => app.Window.Layout.State.Groups.Where(group => group.Region == "right")
            .Select(group => app.Window.Layout.Tabs(group.Id).FirstOrDefault()?.Id ?? "empty").ToArray();
        void Drop(bool before)
        {
            Settle(550);
            var changes = app.Window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == DockState.ReviewTool));
            Point target;
            var targetHeight = 100d;
            if (changes.Folded)
            {
                // A folded pane lives on its rail: the cluster boundary before it creates a pane there.
                var index = app.Window.Layout.State.Groups.Where(group => group.Region == "right").ToList().IndexOf(changes);
                var zone = app.Find<Border>($"RailBoundary_right_{(before ? index : index + 1)}");
                target = zone.TranslatePoint(new Point(zone.Bounds.Width / 2, zone.Bounds.Height / 2), app.Window)!.Value;
            }
            else
            {
                var header = app.Find<Grid>("GroupHeader_" + changes.Id);
                var origin = header.TranslatePoint(default, app.Window)!.Value;
                var body = app.Find<Border>("DockBody_" + changes.Id);
                var panelHeight = body.TranslatePoint(new Point(0, body.Bounds.Height), app.Window)!.Value.Y - origin.Y;
                targetHeight = panelHeight / 2 - 4;
                target = new Point(origin.X + header.Bounds.Width / 2,
                    origin.Y + (before ? 4 + targetHeight / 2 : panelHeight / 2 + targetHeight / 2));
            }
            var tab = app.Find<Button>("Tab_files");
            var start = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), app.Window)!.Value;
            app.Window.MouseMove(start); app.Window.MouseDown(start, MouseButton.Left);
            app.Window.MouseMove(start + new Vector(-12, 8)); Settle();
            Require(app.Find<DockSurface>("WorkspaceWorkbench").IsDragging, "Side split input must start a drag.");
            if (!changes.Folded) Require(targetHeight > 40, "Unfolded side split destinations must span more than a narrow edge.");
            app.Window.MouseMove(target); Settle(); app.Window.MouseUp(target, MouseButton.Left); Settle();
        }
        Drop(true);
        Require(Order().SequenceEqual(new[] { DockState.SpecsTool, "files", DockState.ReviewTool }), "Dropping above Changes must insert Files between the existing groups.");
        Drop(false);
        Require(Order().SequenceEqual(new[] { DockState.SpecsTool, "empty", DockState.ReviewTool, "files" }), "Dropping below Changes must retain the emptied source group.");
        var changesId = app.Window.Layout.State.Groups.Single(group => group.Tools.Any(tab => tab.Id == DockState.ReviewTool)).Id;
        app.Find<Button>("HidePane_" + changesId).Focus();
        app.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Settle();
        Require(app.Window.Layout.Group(changesId).Folded, "Enter on Hide must fold the Changes group.");
        Drop(true);
        Require(Order().SequenceEqual(new[] { DockState.SpecsTool, "empty", "files", DockState.ReviewTool, "empty" }) && app.Window.Layout.Group(changesId).Folded,
            "A folded group's split destination must insert Files above it and preserve its folded state.");
        Console.WriteLine("PASS upstream layout.spec.ts: side groups expose broad per-panel above and below split targets");
    }

    private static void PointerSplit(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-pointer-split"));
        app.Open("README.md", true); app.Open("notes.txt", true);
        var surface = app.Find<DockSurface>("WorkspaceWorkbench");
        void Start(string path)
        {
            Settle(550);
            var tab = app.Tab(path);
            var point = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), app.Window)!.Value;
            app.Window.MouseMove(point); app.Window.MouseDown(point, MouseButton.Left);
            app.Window.MouseMove(point + new Vector(12, 8)); Settle();
            Require(surface.IsDragging, "Pointer movement must expose the drag destinations.");
        }
        Start("README.md");
        var notes = app.Tab("notes.txt");
        var after = notes.TranslatePoint(new Point(notes.Bounds.Width / 2, notes.Bounds.Height - 2), app.Window)!.Value;
        app.Window.MouseMove(after); Settle();
        Require(surface.Children.OfType<Canvas>().Single().Children.OfType<Border>().Any(hint => hint.Height == 2),
            "The hovered reorder destination must display an insertion marker.");
        app.Window.MouseUp(after, MouseButton.Left); Settle();
        Require(app.Tabs.Select(tab => tab.Path).SequenceEqual(new[] { "notes.txt", "README.md" }),
            "Dropping after notes.txt must reorder the two existing tabs.");

        Start("notes.txt");
        var body = app.Find<Border>("DockBody_" + app.Center);
        var origin = body.TranslatePoint(default, app.Window)!.Value;
        var area = new Rect(origin, body.Bounds.Size);
        var epoch = app.Window.Layout.Epoch;
        Require(!surface.Children.OfType<Canvas>().Single().Children.OfType<Border>().Any(hint =>
                new Rect(Canvas.GetLeft(hint), Canvas.GetTop(hint), hint.Width, hint.Height).Intersects(area)),
            "The main column must expose no split destination.");
        var target = new Point(area.Right - 8, area.Center.Y);
        app.Window.MouseMove(target); Settle();
        app.Window.MouseUp(target, MouseButton.Left); Settle();
        Require(app.Window.Layout.State.Center.IsLeaf && app.Window.Layout.Epoch == epoch && app.Tabs.Count == 2,
            "A drop on the main column's edge must not split it.");
        Require(app.Tab("notes.txt").ContextMenu!.Items.OfType<MenuItem>()
                .All(item => item.Header is not string header || !header.StartsWith("Split", StringComparison.Ordinal)),
            "The tab menu must offer no main column splits.");
        Console.WriteLine("PASS upstream layout.spec.ts: pointer drag reorders one tab and the main column offers no split targets");
    }

    private static void NarrowViewport(string root)
    {
        var directory = Path.Combine(root, "layout-narrow-viewport");
        string topology;
        using (var app = new E2eWorkspace(directory))
        {
            app.Open("README.md", true); app.Open("notes.txt", true);
            topology = System.Text.Json.JsonSerializer.Serialize(app.Window.Layout.State.Center);
            app.Window.Width = 390; app.Window.Height = 844; Settle();
            var workbench = app.Find<DockSurface>("WorkspaceWorkbench");
            var position = workbench.TranslatePoint(default, app.Window)!.Value;
            Require(app.Window.Bounds.Width == 390 && position.X >= 0 && position.X + workbench.Bounds.Width <= 390,
                "The workbench must fit a 390-pixel viewport.");
            Require(app.Window.Layout.State.Center.IsLeaf &&
                app.Window.Layout.State.Groups.All(group => group.Region != "bottom") &&
                System.Text.Json.JsonSerializer.Serialize(app.Window.Layout.State.Center) == topology,
                "Viewport compression must preserve recursive topology without a bottom zone.");
        }
        using (var app = new E2eWorkspace(directory, openFiles: false))
        {
            app.Window.Width = 390; app.Window.Height = 844; Settle();
            Require(app.Window.Layout.State.Center.IsLeaf &&
                System.Text.Json.JsonSerializer.Serialize(app.Window.Layout.State.Center) == topology,
                "Reloading must preserve recursive topology after viewport compression.");
        }
        Console.WriteLine("PASS upstream layout.spec.ts: a narrow viewport compresses locally without rewriting recursive topology");
    }

    private static void SideShortcuts(string root)
    {
        var directory = Path.Combine(root, "layout-side-shortcuts");
        var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        bool bottom;
        using (var app = new E2eWorkspace(directory))
        {
            bottom = app.Window.Layout.State.Groups.Any(legacyGroup => legacyGroup.Region == "bottom");
            app.Window.KeyPress(Key.D1, command, PhysicalKey.Digit1, null); Settle();
            Require(!app.Window.Layout.State.LeftVisible && app.Find<Border>("leftRail").IsVisible,
                "Mod+1 must hide the left side and keep its rail.");
            app.Window.KeyPress(Key.J, command, PhysicalKey.J, null); Settle();
            Require(!app.Window.Layout.State.RightVisible && app.Find<Border>("rightRail").IsVisible &&
                app.Window.Layout.State.Groups.Any(legacyGroup => legacyGroup.Region == "bottom") == bottom, "Mod+J must hide the right side without changing the bottom.");
        }
        using (var app = new E2eWorkspace(directory, openFiles: false))
        {
            Require(!app.Window.Layout.State.LeftVisible && !app.Window.Layout.State.RightVisible && app.Window.Layout.State.Groups.Any(legacyGroup => legacyGroup.Region == "bottom") == bottom,
                "Hidden sides must survive window recreation.");
            app.Window.KeyPress(Key.D1, command, PhysicalKey.Digit1, null);
            app.Window.KeyPress(Key.J, command, PhysicalKey.J, null); Settle();
            Require(app.Window.Layout.State.LeftVisible && app.Window.Layout.State.RightVisible && app.Window.Layout.State.Groups.Any(legacyGroup => legacyGroup.Region == "bottom") == bottom,
                "The same shortcuts must restore both sides and preserve the bottom.");
        }
        Console.WriteLine("PASS upstream layout.spec.ts: Mod+1 and Mod+J hide and restore local sides without affecting bottom");
    }

    private static void ZoomShortcuts(string root)
    {
        var directory = Path.Combine(root, "layout-zoom");
        var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        using (var app = new E2eWorkspace(directory))
        {
            var content = app.Find<Grid>("WorkbenchRoot");
            var width = content.Bounds.Width;
            app.Window.KeyPress(Key.OemPlus, command, PhysicalKey.Equal, null);
            app.Window.KeyPress(Key.OemPlus, command, PhysicalKey.Equal, null); Settle();
            Require(app.Window.Preferences.Zoom == 1.25, "Mod+= must step through the browser zoom factors.");
            Until(() => Math.Abs(content.Bounds.Width - width / 1.25) < 1);
            Require(app.Window.Preferences.FontSize == 14 && app.Window.FontSize == 14,
                "Zoom must scale the whole interface rather than the interface font size.");
            app.Window.KeyPress(Key.OemMinus, command, PhysicalKey.Minus, null); Settle();
            Require(app.Window.Preferences.Zoom == 1.1, "Mod+- must step the zoom down.");
        }
        using (var app = new E2eWorkspace(directory, openFiles: false))
        {
            Require(app.Window.Preferences.Zoom == 1.1 && InterfaceZoom.Current == 1.1, "The zoom must persist and apply on restore.");
            for (var i = 0; i < 20; i++) app.Window.KeyPress(Key.OemMinus, command, PhysicalKey.Minus, null);
            Require(app.Window.Preferences.Zoom == 0.5, "Zooming out must stop at 50%.");
            app.Window.KeyPress(Key.D0, command, PhysicalKey.Digit0, null); Settle();
            Require(app.Window.Preferences.Zoom == 1 && InterfaceZoom.Current == 1, "Mod+0 must reset the zoom.");
        }
        Console.WriteLine("PASS page zoom: Mod+=, Mod+- and Mod+0 scale the whole interface by bounded browser factors and persist");
    }

    private static void KeyboardTabsAndSeparators(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-keyboard"));
        app.Open("README.md", true); app.Open("notes.txt", true); app.Open("LINKS.md", true);
        app.Tab("LINKS.md").Focus();
        app.Window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
        Until(() => app.Tab("README.md").IsFocused);
        var readmePeer = (ISelectionItemProvider)ControlAutomationPeer.CreatePeerForElement(app.Tab("README.md"))!;
        Require(readmePeer.IsSelected && !app.Tab("notes.txt").IsTabStop, "Tabs must expose one selected item and roving keyboard focus.");
        var body = ControlAutomationPeer.CreatePeerForElement(app.Find<Border>("DockBody_" + app.Center))!;
        Require(body.GetAutomationControlType() == AutomationControlType.Pane &&
            ReferenceEquals(body.GetLabeledBy(), readmePeer), "The accessible pane must be labeled by its selected tab.");
        app.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Until(() => app.Tab("notes.txt").IsFocused);
        Require(((ISelectionItemProvider)ControlAutomationPeer.CreatePeerForElement(app.Tab("notes.txt"))!).IsSelected,
            "Arrow navigation must select the focused tab.");
        Require(body.GetLabeledBy()?.GetName() == "notes.txt", "The pane label must follow keyboard selection.");
        app.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        Until(() => app.Tab("LINKS.md").IsFocused);
        Require(app.Tabs.Count == 2 && ((ISelectionItemProvider)ControlAutomationPeer.CreatePeerForElement(app.Tab("LINKS.md"))!).IsSelected,
            "Closing the focused tab must focus and select its successor.");
        foreach (var name in new[] { "rightSeparator" })
        {
            var separator = app.Find<ResizeHandle>(name);
            var peer = ControlAutomationPeer.CreatePeerForElement(separator)!;
            var range = (IRangeValueProvider)peer;
            Require(peer.GetAutomationControlType() == AutomationControlType.Separator && double.IsFinite(range.Value) &&
                range.Minimum <= range.Value && range.Value <= range.Maximum && range.Maximum > range.Minimum &&
                peer.GetName() == (name == "rightSeparator" ? "Vertical pane separator" : "Horizontal pane separator"),
                "Separators must expose their direction and a valid accessible range.");
        }
        var right = app.Window.Layout.State.Groups.First(group => group.Region == "right").Id;
        var before = app.Find<Grid>("GroupHeader_" + right).Bounds.Width;
        app.Find<ResizeHandle>("rightSeparator").Focus();
        app.Window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null); Settle();
        Require(Math.Abs(app.Find<Grid>("GroupHeader_" + right).Bounds.Width - before) > .5, "Arrow input must resize the right pane.");
        Console.WriteLine("PASS upstream layout.spec.ts: ARIA tabs use roving keyboard focus, recover after close, and expose keyboard separators");
    }

    private static void OuterWidths(string root)
    {
        var directory = Path.Combine(root, "layout-outer-widths");
        double before, resized;
        using (var app = new E2eWorkspace(directory))
        {
            var right = app.Window.Layout.State.Groups.First(group => group.Region == "right").Id;
            before = app.Find<Grid>("GroupHeader_" + right).Bounds.Width;
            var separator = app.Find<ResizeHandle>("rightSeparator");
            var start = separator.TranslatePoint(new Point(separator.Bounds.Width / 2, separator.Bounds.Height / 2), app.Window)!.Value;
            var canonical = app.Window.Layout.State.RightWidth;
            app.Window.MouseDown(start, MouseButton.Left);
            app.Window.MouseMove(start + new Vector(-120, 0)); Settle();
            Require(app.Window.Layout.State.RightWidth == canonical, "Pointer movement must preview without publishing the outer width.");
            app.Window.MouseUp(start + new Vector(-120, 0), MouseButton.Left); Settle();
            resized = app.Find<Grid>("GroupHeader_" + right).Bounds.Width;
            Require(resized > before + 70, "Dragging the right separator left must enlarge the right side.");
        }
        using (var app = new E2eWorkspace(directory, openFiles: false))
        {
            var right = app.Window.Layout.State.Groups.First(group => group.Region == "right").Id;
            var restored = app.Find<Grid>("GroupHeader_" + right).Bounds.Width;
            Require(restored > before + 50 && Math.Abs(restored - resized) < 24, "The committed outer width must survive window recreation.");
        }
        Console.WriteLine("PASS upstream layout.spec.ts: outer side widths publish on pointer-up and restore after reload");
    }

    internal static void OverflowFades(string root)
    {
        using var app = new E2eWorkspace(Path.Combine(root, "layout-overflow"));
        app.Window.Width = 800; app.Window.Height = 720;
        // The terminal strip must fit one complete tab while still overflowing as a whole.
        app.Window.Layout.Geometry(state => state.RightWidth = .45);
        var tools = app.Window.Layout.State.Groups.First(item => item.Region == "right").Id;
        app.Window.Layout.NewTerminal(tools);
        var group = app.Window.Layout.View.FocusedGroup;
        for (var index = 1; index < 6; index++) app.Window.Layout.NewTerminal(group);
        Settle();
        var tabs = app.Window.Layout.Tabs(group).ToArray();
        Button Tab(int index) => app.Find<Button>("Tab_" + tabs[index].Id.Replace(':', '_'));
        var scroll = Tab(0).GetLogicalAncestors().OfType<ScrollViewer>().First();
        Require(scroll.Extent.Width > scroll.Viewport.Width && scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Hidden &&
            scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled, "Overflowing terminal tabs scroll horizontally without visible scrollbars.");
        Require(Math.Abs(app.Find<Border>("TabStrip_" + group).Bounds.Height - 32) < .1,
            "Overflow retains the terminal strip height.");
        scroll.Offset = new Vector(0, 0); Settle();
        Require(!app.Find<Border>("TabOverflowBefore_" + group).IsVisible && app.Find<Border>("TabOverflowAfter_" + group).IsVisible,
            "At the start only the trailing overflow fade may be visible.");
        scroll.Offset = new Vector((scroll.Extent.Width - scroll.Viewport.Width) / 2, 0); Settle();
        Require(app.Find<Border>("TabOverflowBefore_" + group).IsVisible && app.Find<Border>("TabOverflowAfter_" + group).IsVisible,
            "In the middle both overflow fades must be visible.");
        Tab(0).Focus();
        app.Window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
        Until(() => Tab(tabs.Length - 1).IsFocused); Settle();
        var last = Tab(tabs.Length - 1);
        var point = last.TranslatePoint(default, scroll)!.Value;
        Require(app.Find<Border>("TabOverflowBefore_" + group).IsVisible && !app.Find<Border>("TabOverflowAfter_" + group).IsVisible &&
            point.X >= 0 && point.X + last.Bounds.Width <= scroll.Viewport.Width + 1,
            $"Keyboard End reveals the last terminal tab and leaves only the leading fade: x={point.X}, width={last.Bounds.Width}, viewport={scroll.Viewport.Width}, offset={scroll.Offset.X}, extent={scroll.Extent.Width}, before={app.Find<Border>("TabOverflowBefore_" + group).IsVisible}, after={app.Find<Border>("TabOverflowAfter_" + group).IsVisible}.");
        Console.WriteLine("PASS terminal tab overflow: directional fades and keyboard reveal");
    }
}