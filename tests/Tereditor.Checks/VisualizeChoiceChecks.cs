using System.Reflection;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Visualization;
using Tereditor.Plugins.Visualize;
using Tereditor.Plugins.Visualize.Host;
using Tereditor.Plugins.Visualize.UI;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.VisualizePaneChecks;

namespace Tereditor.Checks;

/// <summary>
/// What the user chose in the Visualize pane stays: other items' updates neither move it nor switch the companion, a
/// regenerated item keeps its place, its picture until the new one is drawn, and its zoom, pan and marked text, and an item
/// deleted and created again takes its old place. Frames are advanced by hand and the wait for a return runs on a clock of the check's own.
/// </summary>
internal static class VisualizeChoiceChecks
{
    private const string Workspace = "/work/pane", Terminal = "term-1";
    private static readonly CompanionHost Host = new(Workspace, Terminal);

    internal static void Run()
    {
        OthersUpdate();
        WaysToChoose();
        Regenerated();
        Refused();
        Returned();
        Alone();
        Turns();
        Companions();
        Marked();
        Pictures();
        Console.WriteLine("PASS visualize choice: the chosen item stays while others change and a button names them, a regenerated one keeps place, picture, zoom, pan and marked text, a deleted one is waited for, and a regenerated first does not take the pane");
    }

    /// <summary>Runs what is queued and draws a few frames; nothing here waits for time to pass.</summary>
    private static void Frames(int count = 4)
    {
        for (var frame = 0; frame < count; frame++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, Visual target, Point at)
    {
        var point = target.TranslatePoint(at, window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Frames();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Frames();
    }

    private static void ScrollTo(VisualizationPane pane, double top)
    {
        pane.Scroll.Offset = pane.Scroll.Offset.WithY(top);
        Frames();
    }

    private static PanZoomView Diagram(Visual within) => within.GetVisualDescendants().OfType<PanZoomView>().First(Shown);

    // A drawing that takes over next is in the tree, transparent, while it draws.
    private static bool Shown(Visual visual) => visual.GetVisualAncestors().All(ancestor => ancestor.Opacity > 0);

    private static Button Named(Visual within, string name) => within.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);

    private static void Same(double before, double after, string message) => Require(Math.Abs(before - after) < 1, $"{message}: {before} then {after}.");

    private static Agent Three(VisualizeItems? items = null)
    {
        var agent = new Agent(items: items);
        foreach (var id in new[] { "a", "b", "c" }) agent.Form(id, 30);
        return agent;
    }

    // a. The user looks at B; A and C change.
    private static void OthersUpdate()
    {
        var agent = Three();
        var (pane, window, _) = Show(agent);
        try
        {
            var (a, b, c) = (Item(pane, "a"), Item(pane, "b"), Item(pane, "c"));
            Require(pane.ChosenKey is null && Math.Abs(TopOf(pane, c)) < 1, "Without a choice the pane follows the latest item.");
            ScrollTo(pane, b.Bounds.Top + 20);
            Require(pane.ChosenKey == "surface:b", "Scrolling to an item chooses it, got " + pane.ChosenKey);
            var before = TopOf(pane, b);
            agent.Update("a", 34, "new");
            Frames();
            Same(before, TopOf(pane, b), "An update that makes the item above taller leaves the chosen one where it is");
            Require(pane.Updated is { VerticalAlignment: Avalonia.Layout.VerticalAlignment.Top } above && AutomationProperties.GetName(above) == "Updated: a", "A button at the top edge names the item above that changed.");
            agent.Update("c", 30, "new");
            Frames();
            Same(before, TopOf(pane, b), "An update of the item below leaves the chosen one where it is");
            Require(pane.Updated is { VerticalAlignment: Avalonia.Layout.VerticalAlignment.Bottom } below && AutomationProperties.GetName(below) == "Updated: c", "The last change is named, at its own edge.");
            agent.Update("b", 30, "own");
            Frames();
            Same(before, TopOf(pane, b), "The chosen item's own update leaves it where it is");

            Click(pane.Updated!);
            Require(Math.Abs(TopOf(pane, c)) < 1 && pane.ChosenKey == "surface:c", $"The button goes to what changed, which is chosen then: at {TopOf(pane, c)}, {pane.ChosenKey}.");
            Require(AutomationProperties.GetName(pane.Updated!) == "Updated: a", "What was not seen yet is still named.");
            ScrollTo(pane, a.Bounds.Top);
            Require(pane.Updated is null, "The button goes once the item is seen.");
            agent.Update("a", 30, "seen");
            Frames();
            Require(pane.Updated is null, "An item in sight needs no button.");

            // A new item is a change like any other.
            agent.Form("d", 5);
            Frames();
            Require(Math.Abs(TopOf(pane, a)) < 1 && AutomationProperties.GetName(pane.Updated!) == "Updated: d", "A new item does not move the view either.");
            agent.Send("""[{"version":"1.0","deleteSurface":{"surfaceId":"d"}}]""");
            Frames();
            Require(pane.Updated is null, "The button goes with the item it names.");
        }
        finally { window.Close(); }
    }

    // Each way to choose, on a form and a diagram.
    private static void WaysToChoose()
    {
        void With(string way, Action<Agent, VisualizationPane, Window> choose, string expected)
        {
            var agent = new Agent();
            agent.Diagram("Flow");
            agent.Form("form", 3);
            var (pane, window, _) = Show(agent);
            try
            {
                Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().Any());
                Frames();
                Require(pane.ChosenKey is null, "Nothing is chosen by itself.");
                choose(agent, pane, window);
                Frames();
                Require(pane.ChosenKey == expected && agent.Items.Chosen(Host) == expected, $"{way} chooses {expected}, got {pane.ChosenKey}.");
            }
            finally { window.Close(); }
        }

        Point In(Visual target, Window window, double x = 60, double y = 60) => target.TranslatePoint(new Point(x, y), window)!.Value;
        With("A press", (_, pane, window) => Press(window, pane.Items[1], new Point(200, 60)), "surface:form");
        With("Typing", (_, pane, window) =>
        {
            pane.Items[1].GetVisualDescendants().OfType<TextBox>().First().Focus();
            window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        }, "surface:form");
        With("Zooming with the wheel", (_, pane, window) => window.MouseWheel(In(pane.Items[0], window, 60, pane.Scroll.Offset.Y + 40), new Vector(0, 1), RawInputModifiers.Control), "drawing");
        With("The zoom button", (_, pane, window) =>
        {
            ScrollTo(pane, 0);
            var plus = Named(pane.Items[0], "MermaidZoomIn");
            Press(window, plus, new Point(8, 8));
        }, "drawing");
    }

    // b. The agent draws the chosen diagram again.
    private static void Regenerated()
    {
        foreach (var alone in new[] { true, false })
        {
            var agent = new Agent();
            if (!alone) agent.Form("a", 30);
            agent.Diagram("Flow");
            if (!alone) agent.Form("c", 5);
            var (pane, window, _) = Show(agent);
            try
            {
                Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().Any());
                Frames();
                var item = pane.Items.OfType<DrawingItem>().Single();
                if (!alone) ScrollTo(pane, item.Bounds.Top - 40);
                var zoom = Diagram(item);
                for (var step = 0; step < 4; step++) Click(Named(zoom, "MermaidZoomIn"));
                var viewer = zoom.GetVisualDescendants().OfType<ScrollViewer>().Single(control => control.Name == "MermaidPanZoom");
                viewer.Offset = new Vector(90, 120);
                Frames();
                Press(window, zoom, new Point(300, 90));
                Require(viewer.IsKeyboardFocusWithin, "A press gives the diagram the keyboard.");
                if (!alone) ScrollTo(pane, item.Bounds.Top + 60);
                var (position, top, height) = (zoom.Position, TopOf(pane, item), item.Bounds.Height);
                Require(position.Scale > 1.5 && position.Offset == new Vector(90, 120), $"The diagram is zoomed and panned: {position}.");

                // Every layout from the call to the new picture shows a drawn diagram in the same place.
                var moved = new List<string>();
                void Watch(object? sender, EventArgs args)
                {
                    if (Math.Abs(TopOf(pane, item) - top) >= 1 || Math.Abs(item.Bounds.Height - height) >= 1 || !item.GetVisualDescendants().OfType<PanZoomView>().Any(Shown))
                        moved.Add($"{TopOf(pane, item)} high {item.Bounds.Height}");
                }
                pane.LayoutUpdated += Watch;
                agent.Diagram("Flow", "A-->B;B-->C;C-->D;D-->E;E-->G");
                Frames();
                Until(() => !ReferenceEquals(Diagram(item), zoom));
                Frames();
                pane.LayoutUpdated -= Watch;
                Require(moved.Count == 0, $"The item keeps its picture, place and height while it is drawn again ({(alone ? "alone" : "in the column")}), from {top} high {height}: {string.Join("; ", moved)}.");
                Require(Diagram(item).Position == position, $"The new diagram has the old zoom and pan: {Diagram(item).Position} after {position}.");
                Require(item.GetVisualDescendants().OfType<PanZoomView>().Count() == 1 && Diagram(item).IsKeyboardFocusWithin, "The old diagram is gone and the new one has the keyboard.");

                // A drawing that ends before the place the user panned to is fitted.
                Diagram(item).GetVisualDescendants().OfType<ScrollViewer>().Single(control => control.Name == "MermaidPanZoom").Offset = new Vector(90, 100000);
                Frames();
                zoom = Diagram(item);
                agent.Drawings.Record(Workspace, Terminal, new VisualizeParams(VisualizationType.Diagram) { Title = "Flow", Mermaid = "graph LR;A-->B;B-->C;C-->D;D-->E;E-->F;F-->G;G-->H" });
                Until(() => !ReferenceEquals(Diagram(item), zoom));
                Frames();
                Require(Diagram(item).Position == (1, default(Vector)), $"A drawing with nothing at that place is fitted, got {Diagram(item).Position}.");
            }
            finally { window.Close(); }
        }
    }

    // b. A regeneration that does not render: the host takes it back, and the picture never left.
    private static void Refused()
    {
        var agent = new Agent(verdict: TimeSpan.FromSeconds(30));
        agent.Form("a", 30);
        agent.Diagram("Flow");
        var (pane, window, context) = Show(agent);
        try
        {
            Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().Any());
            Frames();
            context.Requested = request => { if (request is RenderReport report) agent.Drawings.ReportRender(report.WorkspaceId, report.TabKey, report.Revision, report.Error); };
            var zoom = Diagram(pane.Items[1]);
            Click(Named(zoom, "MermaidZoomIn"));
            var position = zoom.Position;
            var call = agent.Drawings.RunTool(new TerminalRef(Workspace, Terminal), new VisualizeParams(VisualizationType.Diagram) { Title = "Flow", Mermaid = "flowchart TD; Start --> --> broken" });
            Until(() => call.IsCompleted);
            Frames();
            Require(call.Result.IsError && ReferenceEquals(Diagram(pane.Items[1]), zoom) && zoom.Position == position && pane.Items[1].GetVisualDescendants().OfType<MermaidView>().Count() == 1,
                "A revision that does not render leaves the picture that shows, with its zoom, and nothing else.");
        }
        finally { window.Close(); }
    }

    // c. The chosen item is deleted and created again, or never comes back.
    private static void Returned()
    {
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        AgentInputStatus? status = null;
        var agent = Three(new VisualizeItems(() => time, _ => status));
        var (pane, window, _) = Show(agent);
        try
        {
            string Keys() => string.Join(",", agent.Items.Keys(Host));
            var b = (SurfaceItem)Item(pane, "b");
            ScrollTo(pane, b.Bounds.Top + 20);
            var (top, height) = (TopOf(pane, b), b.Bounds.Height);
            void Delete(string id) { agent.Send($$$"""[{"version":"1.0","deleteSurface":{"surfaceId":"{{{id}}}"}}]"""); Frames(); }
            string Words() => string.Join("|", b.View!.GetVisualDescendants().OfType<SelectableTextBlock>().Select(block => block.Inlines?.Text ?? block.Text));
            var words = Words();
            Delete("b");
            Require(Keys() == "surface:a,surface:b,surface:c" && pane.Items.Contains(b) && Words() == words && !b.View!.IsHitTestVisible, $"A deleted chosen item stays as it was for a while and takes no input: {Keys()}.");
            Same(top, TopOf(pane, b), "It stays where it is");
            Same(height, b.Bounds.Height, "It keeps its height");
            time += VisualizeItems.WaitForReturn / 2;
            agent.Items.Sweep();
            Frames();

            // The new one arrives in two steps: a surface without a root still shows the old picture.
            agent.Send("""[{"version":"1.0","createSurface":{"surfaceId":"b","catalogId":"CATALOG"}}]""".Replace("CATALOG", Tereditor.A2ui.A2uiProtocol.BasicCatalogId));
            Frames();
            Require(Words() == words, "A surface without a root yet shows no empty picture.");
            agent.Update("b", 30, "again");
            Frames();
            Require(Keys() == "surface:a,surface:b,surface:c" && ReferenceEquals(Item(pane, "b"), b) && Words().Contains("again 0", StringComparison.Ordinal) && b.View!.IsHitTestVisible && pane.ChosenKey == "surface:b", $"Created again it has its old place and is still chosen: {Keys()}, {pane.ChosenKey}.");
            Same(top, TopOf(pane, b), "Created again it stands where it stood");

            // Another item goes at once, and comes back to its place.
            Delete("a");
            Require(Keys() == "surface:b,surface:c", "An item the user did not choose goes at once: " + Keys());
            Same(top, TopOf(pane, b), "The chosen item stays when one above goes");
            agent.Form("a", 30);
            Frames();
            Require(Keys() == "surface:a,surface:b,surface:c", "It comes back to its old place: " + Keys());
            Same(top, TopOf(pane, b), "The chosen item stays when one above comes back");

            // Gone for good: the neighbor shows, not the newest.
            agent.Form("d", 30);
            Frames();
            Delete("b");
            time += VisualizeItems.WaitForReturn;
            agent.Items.Sweep();
            Frames();
            Require(Keys() == "surface:a,surface:c,surface:d" && pane.ChosenKey is null && agent.Items.Chosen(Host) is null, $"An item that does not come back goes and the choice ends: {Keys()}, {pane.ChosenKey}.");
            Require(TopOf(pane, Item(pane, "c")) < pane.Scroll.Viewport.Height / 2 && Item(pane, "c").Bounds.Bottom > pane.Scroll.Offset.Y && TopOf(pane, Item(pane, "d")) > pane.Scroll.Viewport.Height / 2, $"Its neighbor shows: c at {TopOf(pane, Item(pane, "c"))}, d at {TopOf(pane, Item(pane, "d"))}.");
            agent.Update("a", 30, "follow");
            Frames();
            Require(Math.Abs(TopOf(pane, Item(pane, "a"))) < 1, "Without a choice the pane follows the latest change again.");
            agent.Form("b", 5);
            Frames();
            Require(Keys() == "surface:a,surface:c,surface:d,surface:b", "Created again later it is a new item: " + Keys());
        }
        finally { window.Close(); }
    }

    // c. The only item of an open pane is cleared and drawn again: the pane does not close, and the revision that starts over is drawn.
    private static void Alone()
    {
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var agent = new Agent(items: new VisualizeItems(() => time, _ => null));
        agent.Compare("Pick");
        var (pane, window, context) = Show(agent);
        try
        {
            bool Shows(string text) => pane.GetVisualDescendants().OfType<SelectableTextBlock>().Any(block => block.Text == text);
            var one = pane.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Text == "One");
            one.Focus();
            one.SelectAll();
            pane.ReportSelection();
            Require(context.Selections[^1].Text == "One", "The selection reaches the agent.");
            agent.Drawings.Clear(Workspace, Terminal);
            Frames();
            Require(agent.Items.Keys(Host).SequenceEqual(["drawing"]) && Shows("One"), "The last item of an open pane keeps its picture while it may come back.");
            pane.ReportSelection();
            Require(!pane.Items.Single().HasSelection, "Text of a cleared drawing is not selected for the agent.");
            agent.Compare("Pick again");
            Frames();
            Require(Shows("Pick again") && !Shows("Pick") && agent.Drawings.Get(Workspace, Terminal)!.Revision == 1, "The drawing that starts over at revision 1 is drawn.");
            agent.Drawings.Clear(Workspace, Terminal);
            time += VisualizeItems.WaitForReturn;
            agent.Items.Sweep();
            Frames();
            Require(agent.Items.Keys(Host).Count == 0 && pane.Items.Count == 0, "One that does not come back goes.");
        }
        finally { window.Close(); }
    }

    // c. While the turn that deleted the item runs it is waited for, however long; the turn's end ends the wait.
    private static void Turns()
    {
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        AgentInputStatus? status = AgentInputStatus.Busy;
        var items = new VisualizeItems(() => time, _ => status);
        var agent = Three(items);
        bool Listed() => items.Keys(Host).Contains("surface:b");
        void Delete() => agent.Send("""[{"version":"1.0","deleteSurface":{"surfaceId":"b"}}]""");
        items.Enter(Host);
        items.Choose(Host, "surface:b");
        Delete();
        time += TimeSpan.FromMinutes(10);
        items.Sweep();
        status = AgentInputStatus.Dialog;
        time += TimeSpan.FromMinutes(10);
        items.Sweep();
        Require(Listed(), "A running turn is waited for.");
        status = AgentInputStatus.Idle;
        items.Sweep();
        Require(!Listed() && items.Chosen(Host) is null, "The end of the turn ends the wait.");

        agent.Form("b", 1);
        items.Choose(Host, "surface:b");
        status = AgentInputStatus.Busy;
        Delete();
        time += TimeSpan.FromMinutes(10);
        items.Sweep();
        status = null;
        time += VisualizeItems.WaitForReturn / 2;
        items.Sweep();
        Require(Listed(), "A turn that is no longer known leaves the short wait.");
        time += VisualizeItems.WaitForReturn / 2;
        items.Sweep();
        Require(!Listed(), "The short wait ends.");

        // A new drawing replaces the old one by itself, so a cleared one is not waited for until a long turn ends.
        agent.Compare("Pick");
        status = AgentInputStatus.Busy;
        agent.Drawings.Clear(Workspace, Terminal);
        items.Choose(Host, "drawing");
        time += VisualizeItems.WaitForReturn;
        items.Sweep();
        Require(!items.Keys(Host).Contains("drawing"), "A cleared drawing goes while the agent still works.");

        // The user's own close is no regeneration.
        agent.Form("b", 1);
        items.Choose(Host, "surface:b");
        items.Close(Host, "surface:b");
        Delete();
        Require(!Listed(), "An item the user closed goes at once.");
        items.Dispose();
    }

    // d. What takes the pane from another companion.
    private static void Companions()
    {
        var context = DispatchProxy.Create<IPluginUIContext, ActivationContext>();
        var fake = (ActivationContext)(object)context;
        var stop = new VisualizeUI().Activate(context);
        try
        {
            var drawings = new VisualizationStore(TimeSpan.Zero);
            var surfaces = new A2uiStore();
            drawings.Connect(payload => fake.Drawings!(payload), null);
            surfaces.Connect(payload => fake.Surfaces!(payload));
            fake.Drawings!(drawings.ForWorkspace(Workspace));
            fake.Surfaces!(surfaces.ForWorkspace(Workspace));
            void Draw() => drawings.Record(Workspace, Terminal, new VisualizeParams(VisualizationType.Comparison) { Title = "Pick", Options = [new ComparisonOption("One")] });
            void Send(string messages) => surfaces.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams([.. System.Text.Json.Nodes.JsonNode.Parse(messages.Replace("CATALOG", Tereditor.A2ui.A2uiProtocol.BasicCatalogId))!.AsArray().Select(message => message!.DeepClone().AsObject())]), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            const string Create = """[{"version":"1.0","createSurface":{"surfaceId":"form","catalogId":"CATALOG"}}]""", Delete = """[{"version":"1.0","deleteSurface":{"surfaceId":"form"}}]""";
            Draw();
            Draw();
            Require(fake.Focused == 1, $"A tab's first drawing opens the pane once, got {fake.Focused}.");
            drawings.Clear(Workspace, Terminal);
            Draw();
            Require(fake.Focused == 1, "A drawing cleared and drawn again is not the first.");
            Send(Create);
            Require(fake.Focused == 2, "A tab's first surface opens the pane.");
            Send(Delete);
            Send(Create);
            Require(fake.Focused == 2, "A surface deleted and created again is not the first.");

            // With an item chosen, even a first surface leaves the companion the user opened.
            Send(Delete);
            var pane = fake.Pane!.Create(Host);
            var window = new Window { Width = 520, Height = 500, Content = pane };
            window.Show();
            Frames();
            Press(window, ((VisualizationPane)pane).Items.Single(), new Point(100, 40));
            window.Content = null;
            window.Close();
            Send(Create.Replace("form", "other"));
            Require(fake.Focused == 2, "While an item is chosen nothing takes the pane.");
        }
        finally { stop?.Invoke(); }
    }

    // e. Marked text and an option's zoomed diagram in a comparison that is drawn again.
    private static void Marked()
    {
        var agent = new Agent();
        void Draw(params ComparisonOption[] options) => agent.Drawings.Record(Workspace, Terminal, new VisualizeParams(VisualizationType.Comparison) { Title = "Pick", Options = options });
        ComparisonOption Two(string description) => new("Two") { Description = description, Mermaid = "graph TD;A-->B;B-->C;C-->D;D-->E" };
        Draw(new ComparisonOption("One") { Description = "Same words" }, Two("Same words"));
        var (pane, window, context) = Show(agent);
        try
        {
            Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().Any());
            Frames();
            SelectableTextBlock Words() => pane.GetVisualDescendants().OfType<ComparisonOptionControl>().Single(option => option.OptionName == "Two" && Shown(option)).GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Name == "Description");
            var zoom = Diagram(pane);
            Click(Named(zoom, "MermaidZoomIn"));
            Click(Named(zoom, "MermaidZoomIn"));
            var position = zoom.Position;
            var marked = Words();
            marked.Focus();
            (marked.SelectionStart, marked.SelectionEnd) = (0, 4);
            pane.ReportSelection();
            Require(context.Selections[^1] is { Text: "Same", Revision: 1 }, "The marked text reaches the agent.");
            Draw(Two("Same words"), new ComparisonOption("Three"), new ComparisonOption("One") { Description = "Same words" });
            Until(() => !ReferenceEquals(Words(), marked));
            Frames();
            Require(Words() is { SelectedText: "Same", IsFocused: true } && context.Selections[^1] is { Text: "Same", Revision: 2 }, $"The same option keeps its marked text, for the new revision too: '{Words().SelectedText}', {context.Selections[^1]}.");
            Require(Diagram(pane).Position == position, $"Its diagram keeps its zoom: {Diagram(pane).Position} after {position}.");
            marked = Words();
            Draw(Two("Other words"));
            Until(() => !ReferenceEquals(Words(), marked));
            Frames();
            pane.ReportSelection();
            Require(Words().SelectedText.Length == 0 && !pane.Items.Single().HasSelection, "Marked text that is gone ends the selection.");
        }
        finally { window.Close(); }
    }

    // The button over a column, light and dark, at both edges.
    private static void Pictures()
    {
        var application = Application.Current!;
        var (original, variant) = (Ui.Theme, application.RequestedThemeVariant);
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                var agent = new Agent();
                agent.Form("Sign-up form", 12);
                agent.Diagram("Sign-up flow");
                agent.Form("A summary with a title that is much too long to fit on one line of the button", 12);
                var (pane, window, _) = Show(agent);
                try
                {
                    Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().Any());
                    Frames();
                    var drawing = pane.Items.OfType<DrawingItem>().Single();
                    ScrollTo(pane, drawing.Bounds.Top - 40);
                    foreach (var (edge, id) in new[] { ("top", "Sign-up form"), ("bottom", "A summary with a title that is much too long to fit on one line of the button") })
                    {
                        agent.Update(id, 12, "new");
                        Frames();
                        Require(pane.Updated is { } button && button.Bounds.Width <= 320 && button.Bounds.Height < 40, $"The button is small: {pane.Updated?.Bounds}.");
                        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
                        frame.Save(CheckRoot.Artifact("visualize-choice", $"{theme}-{edge}.png"), PngBitmapEncoderOptions.Default);
                    }
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(original); application.RequestedThemeVariant = variant; }
    }

    /// <summary>What the plugin's activation asks of the app: it hands over the two channels and the companion, and counts who takes the pane.</summary>
    public class ActivationContext : DispatchProxy
    {
        internal Action<VisualizationsChanged>? Drawings;
        internal Action<A2uiChanged>? Surfaces;
        internal CompanionRegistration? Pane;
        internal int Focused;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "Host":
                    return new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>> { ["p"] = [new(Workspace, "p", "pane", "main", Workspace, false)] }, Workspace, null, null, null!,
                        new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), [], null);
                case "Subscribe":
                    if (args![1] is Action<VisualizationsChanged> drawings) Drawings = drawings;
                    else Surfaces = (Action<A2uiChanged>)args[1]!;
                    return new Nothing();
                case "WatchHost": return new Nothing();
                case "Companion": Pane = (CompanionRegistration)args![0]!; return null;
                case "FocusCompanion": Focused++; return null;
                case "RequestAsync": return Activator.CreateInstance(method.ReturnType, new Ack(true));
                default: return method!.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
            }
        }
    }

    private sealed class Nothing : IDisposable { public void Dispose() { } }
}