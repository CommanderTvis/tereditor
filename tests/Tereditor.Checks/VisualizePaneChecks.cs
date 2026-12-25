using System.Reflection;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Visualization;
using Tereditor.Plugins.Visualize;
using Tereditor.Plugins.Visualize.Host;
using Tereditor.Plugins.Visualize.UI;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The Visualize pane shows the live drawing and every surface of a tab in one column. One item fills the pane; several stack
/// whole, in the order they came. What the agent changes last is scrolled into sight unless the user types, an update keeps
/// the controls, focus, caret and scroll position of everything, and a selection in either kind is the agent's.
/// </summary>
internal static class VisualizePaneChecks
{
    private const string Workspace = "/work/pane", Terminal = "term-1";
    private static readonly TerminalRef Owner = new(Workspace, Terminal);
    private static readonly CompanionHost Host = new(Workspace, Terminal);

    internal static void Run()
    {
        Column();
        Snapshots();
        Selections();
        Presses();
        Console.WriteLine("PASS visualize pane: one item fills it, several share one column, changes come into sight, typing and scrolling stay, a press on a button's label reaches the host, selections of both kinds reach the agent");
    }

    /// <summary>Both host stores feeding one client's items, as the plugin's two channels do.</summary>
    internal sealed class Agent
    {
        private readonly VisualizationStore drawings;
        private readonly A2uiStore surfaces = new();

        /// <param name="items">The client's items, for a check that sets their clock or the agent's status.</param>
        /// <param name="verdict">How long the visualize tool waits for a pane's verdict.</param>
        public Agent(VisualizationFiles? files = null, bool watching = true, VisualizeItems? items = null, TimeSpan verdict = default)
        {
            Items = items ?? new();
            drawings = new(verdict);
            drawings.Connect(payload => { if (Watching) Items.Apply(payload); }, null, files: files);
            surfaces.Connect(payload => { if (Watching) Items.Apply(payload); });
            Watching = watching;
            if (watching) { Items.Apply(drawings.ForWorkspace(Workspace)); Items.Apply(surfaces.ForWorkspace(Workspace)); }
        }

        public bool Watching { get; set; }
        public VisualizeItems Items { get; }
        public VisualizationStore Drawings => drawings;
        public A2uiStore Surfaces => surfaces;

        public void Diagram(string title, string nodes = "A-->B;B-->C;C-->D;D-->E;E-->F") =>
            drawings.Record(Workspace, Terminal, new VisualizeParams(VisualizationType.Diagram) { Title = title, Mermaid = "graph TD;" + nodes });

        public void Compare(string title) =>
            drawings.Record(Workspace, Terminal, new VisualizeParams(VisualizationType.Comparison) { Title = title, Options = [new ComparisonOption("One"), new ComparisonOption("Two")] });

        public void Markdown(string text) => drawings.Record(Workspace, Terminal, new VisualizeParams(VisualizationType.Markdown) { Title = "Notes", Markdown = text });

        public void Send(string messages) =>
            surfaces.RunTool(Owner, null, new A2uiToolParams([.. JsonNode.Parse(messages)!.AsArray().Select(message => message!.DeepClone().AsObject())]), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        /// <summary>A form with a field and then some lines of text, so its height is known to be large or small.</summary>
        public void Form(string id, int lines, string word = "line") => Send(new JsonArray(
            new JsonObject { ["version"] = "1.0", ["createSurface"] = new JsonObject { ["surfaceId"] = id, ["catalogId"] = A2uiProtocol.BasicCatalogId } },
            Lines(id, lines, word)).ToJsonString());

        public void Update(string id, int lines, string word) => Send(new JsonArray(Lines(id, lines, word)).ToJsonString());

        private static JsonObject Lines(string id, int lines, string word) => new()
        {
            ["version"] = "1.0",
            ["updateComponents"] = new JsonObject
            {
                ["surfaceId"] = id,
                ["components"] = new JsonArray([
                    new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray([JsonValue.Create("field"), .. Enumerable.Range(0, lines).Select(index => (JsonNode)JsonValue.Create("t" + index))]) },
                    new JsonObject { ["id"] = "field", ["component"] = "TextField", ["label"] = "Name", ["value"] = new JsonObject { ["@path"] = "/name" } },
                    .. Enumerable.Range(0, lines).Select(index => (JsonNode)new JsonObject { ["id"] = "t" + index, ["component"] = "Text", ["text"] = word + " " + index })])
            }
        };
    }

    /// <summary>A plugin context that answers what the pane asks: transcripts through the real files, everything else with nothing.</summary>
    public class PaneContext : DispatchProxy
    {
        internal VisualizationFiles? Files;
        internal readonly List<SelectionReport> Selections = [];
        internal Action<object>? Requested;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<A2uiSendParams> Sends = [];
        internal readonly PluginDocumentSelection Current = new();
        private IPluginEditors? editors;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_Editors")
            {
                if (editors is null)
                {
                    editors = DispatchProxy.Create<IPluginEditors, PaneEditors>();
                    ((PaneEditors)(object)editors).Owner = this;
                }
                return editors;
            }
            if (method?.Name == "RequestAsync")
            {
                Requested?.Invoke(args![1]!);
                object answer = args![1] switch
                {
                    A2uiTranscriptParams transcript => new A2uiTranscriptResult(Files!.Write(transcript.WorkspaceId, transcript.TabKey, transcript.Text, transcript.SurfaceId)),
                    SelectionReport report => Note(report),
                    A2uiSendParams send => Sent(send),
                    _ => new Ack(true)
                };
                return Activator.CreateInstance(method.ReturnType, answer);
            }
            return null;

            A2uiSendResult Sent(A2uiSendParams send) { Sends.Enqueue(send); return new A2uiSendResult(true); }
            Ack Note(SelectionReport report) { Selections.Add(report); return new Ack(true); }
        }
    }

    public class PaneEditors : DispatchProxy
    {
        internal PaneContext? Owner;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "ReportSelection" && args is [EditorRef editor, var selection]) Owner!.Current.Observe(new EditorSelectionEvent(editor, (EditorSelection?)selection), _ => false);
            return null;
        }
    }

    internal static (VisualizationPane Pane, Window Window, PaneContext Context) Show(Agent agent, VisualizationFiles? files = null)
    {
        var context = DispatchProxy.Create<IPluginUIContext, PaneContext>();
        ((PaneContext)(object)context).Files = files;
        var pane = new VisualizationPane(context, agent.Items, new A2uiDelivery(), Host);
        var window = new Window { Width = 520, Height = 500, Content = new Tereditor.UI.Plugins.CompanionPane(pane, () => { }), Background = Ui.Surface };
        window.Show();
        Settle();
        return (pane, window, (PaneContext)(object)context);
    }

    internal static PaneItem Item(VisualizationPane pane, string surfaceId) => pane.Items.OfType<SurfaceItem>().Single(item => item.View!.SurfaceId == surfaceId);

    internal static double TopOf(VisualizationPane pane, PaneItem item) => item.Bounds.Top - pane.Scroll.Offset.Y;

    private static void Column()
    {
        var agent = new Agent();
        agent.Diagram("Flow");
        var (pane, window, context) = Show(agent);
        try
        {
            Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().Any());
            Settle();
            bool FrameClose() => window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CompanionClose").IsVisible;
            var drawing = pane.Items.Single();
            var zoom = pane.GetVisualDescendants().OfType<PanZoomView>().Single();
            Require(Math.Abs(drawing.Bounds.Height - pane.Scroll.Viewport.Height) < 1 && zoom.Bounds.Height > pane.Scroll.Viewport.Height - 40 && FrameClose(),
                $"A lone diagram fills the pane under the frame's ×: item {drawing.Bounds.Height}, diagram {zoom.Bounds.Height} of {pane.Scroll.Viewport.Height}.");

            // A form arrives: it joins below, comes into sight, and the diagram stays the same control in a box of its own.
            agent.Form("form", 6);
            Settle();
            var form = (SurfaceItem)Item(pane, "form");
            Require(pane.Items.Count == 2 && ReferenceEquals(pane.Items[0], drawing) && ReferenceEquals(pane.Items[1], form), "The form joins the diagram, which keeps its place and its control.");
            Require(ReferenceEquals(pane.GetVisualDescendants().OfType<PanZoomView>().Single(), zoom) && zoom.Bounds.Height <= Math.Max(200, pane.Scroll.Viewport.Height * 0.7) + 1 && FrameClose(),
                $"In the column the diagram is bounded ({zoom.Bounds.Height}) and the frame keeps its ×.");
            Require(form.Bounds.Bottom - pane.Scroll.Offset.Y <= pane.Scroll.Viewport.Height + 1 && pane.Scroll.Offset.Y > 0,
                $"The new form is in sight: offset {pane.Scroll.Offset.Y}, form {form.Bounds}, viewport {pane.Scroll.Viewport.Height}.");
            var titles = pane.GetVisualDescendants().OfType<TextBlock>().Where(block => block.Name is "DrawingTitle" or "A2uiTitle" && block.IsVisible).Select(block => block.Text);
            Require(titles.SequenceEqual(["Flow", "form"]), "Each item is named in the column: " + string.Join(", ", titles));

            // The diagram changes while it is out of sight: the column goes back to it. The form is untouched.
            agent.Form("long", 40);
            Settle();
            var tall = Item(pane, "long");
            Require(Math.Abs(TopOf(pane, tall)) < 1, $"A tall new surface starts at the top of the pane, got {TopOf(pane, tall)}.");
            agent.Diagram("Flow 2");
            Until(() => pane.GetVisualDescendants().OfType<PanZoomView>().SingleOrDefault() is { } again && !ReferenceEquals(again, zoom));
            Settle();
            Require(ReferenceEquals(pane.Items[0], drawing) && Math.Abs(TopOf(pane, drawing)) < 1 && ReferenceEquals(Item(pane, "form"), form), "A new revision replaces only the drawing and comes into sight.");

            // The user scrolls inside the tall surface: its own update leaves the position alone.
            agent.Update("long", 40, "word");
            Settle();
            pane.Scroll.Offset = pane.Scroll.Offset.WithY(tall.Bounds.Top + 300);
            Settle();
            agent.Update("long", 40, "other");
            Settle();
            Require(Math.Abs(TopOf(pane, tall) + 300) < 1, $"An update of the surface in sight keeps the scroll position, got {TopOf(pane, tall)}.");

            // The user types: updates of other items neither scroll nor take focus, and what they type stays put when an item above grows.
            var box = form.View!.GetVisualDescendants().OfType<TextBox>().Single();
            box.Focus();
            box.Text = "Ada";
            box.CaretIndex = 2;
            Settle();
            double BoxTop() => box.TranslatePoint(default, pane)!.Value.Y;
            var before = BoxTop();
            Require(before >= 0 && before < pane.Scroll.Viewport.Height, $"The focused field is in sight at {before}.");
            agent.Compare("Options");
            Settle();
            agent.Update("long", 44, "third");
            Settle();
            Require(box.IsFocused && box.Text == "Ada" && box.CaretIndex == 2 && Math.Abs(BoxTop() - before) < 1, $"While the user types, other updates keep focus, caret and position: {before} then {BoxTop()}, focused {box.IsFocused}, '{box.Text}'.");
            agent.Update("form", 6, "fresh");
            Settle();
            Require(ReferenceEquals(form.View!.GetVisualDescendants().OfType<TextBox>().Single(), box) && box.IsFocused && box.Text == "Ada" && box.CaretIndex == 2, "An update of the form itself keeps the typed value, focus and caret.");

            // Source shows in a box of its own in the column.
            form.ShowSource(true);
            Settle();
            Require(form.SourceBody is { Bounds.Height: >= 200 } && form.Bounds.Height < pane.Scroll.Viewport.Height, "In the column Source has a bounded height.");
            form.ShowSource(false);
            Settle();

            // A link question opens at its surface's top: it is brought into sight.
            window.FocusManager!.Focus(null);
            agent.Send("""[{"version":"1.0","updateComponents":{"surfaceId":"long","components":[{"id":"go","component":"Text","text":"Docs"},{"id":"t39","component":"Button","child":"go","action":{"functionCall":{"@call":"openUrl","args":{"url":"https://example.com/"}}}}]}}]""");
            Settle();
            var button = ((SurfaceItem)tall).View!.GetVisualDescendants().OfType<Button>().First(control => control.Classes.Contains("a2ui-button") && control.IsEffectivelyVisible && control.Content is not string);
            button.BringIntoView();
            Settle();
            // On its edge: the label is selectable text, which takes a press for itself.
            var press = button.TranslatePoint(new Point(5, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(press); window.MouseDown(press, MouseButton.Left); window.MouseUp(press, MouseButton.Left);
            Settle();
            Require(((SurfaceItem)tall).View!.PendingLink == "https://example.com/", $"The press asks about the link: {((SurfaceItem)tall).View!.PendingLink ?? "nothing"}, pressed at {press} in {button.Bounds}.");
            var bar = ((SurfaceItem)tall).View!.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("a2ui-link-bar"));
            Require(bar.TranslatePoint(default, pane)!.Value.Y is >= -20 and < 460, $"The link question is in sight, at {bar.TranslatePoint(default, pane)}.");

            // Clearing removes only the drawing; closing surfaces leaves the last one alone in the pane, with the one × in its header.
            Require(agent.Drawings.Clear(Workspace, Terminal), "The drawing is cleared.");
            Settle();
            Require(pane.Items.Count == 2 && pane.Items.All(item => item is SurfaceItem), "visualize_clear removes only the drawing.");
            context.Requested = request => { if (request is A2uiCloseParams close) Dispatcher.UIThread.Post(() => agent.Surfaces.Close(close.WorkspaceId, close.TabKey, close.SurfaceId)); };
            var cross = tall.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "A2uiClose");
            cross.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Until(() => pane.Items.Count == 1);
            Settle();
            Require(ReferenceEquals(pane.Items.Single(), form) && Math.Abs(form.Bounds.Height - pane.Scroll.Viewport.Height) < 1 && box.Text == "Ada" && !FrameClose(), $"The last surface fills the pane, keeps its field and holds the one ×: {ReferenceEquals(pane.Items.Single(), form)}, {form.Bounds.Height} of {pane.Scroll.Viewport.Height}, '{box.Text}', frame × {FrameClose()}.");
        }
        finally { window.Close(); }
    }

    // What the host held before the client looked: the drawing leads whichever channel answers first, and nothing counts as a change.
    private static void Snapshots()
    {
        foreach (var surfacesFirst in new[] { true, false })
        {
            var agent = new Agent(watching: false);
            agent.Form("a", 1);
            agent.Compare("Held");
            agent.Form("b", 1);
            if (surfacesFirst) agent.Items.Apply(agent.Surfaces.ForWorkspace(Workspace));
            agent.Items.Apply(agent.Drawings.ForWorkspace(Workspace));
            if (!surfacesFirst) agent.Items.Apply(agent.Surfaces.ForWorkspace(Workspace));
            Require(agent.Items.Keys(Host).SequenceEqual(["drawing", "surface:a", "surface:b"]) && agent.Items.Latest(Host).Changes == 0, "A first snapshot lists the drawing, then the surfaces: " + string.Join(", ", agent.Items.Keys(Host)));
            agent.Watching = true;
            agent.Compare("Again");
            Require(agent.Items.Latest(Host).Key == "drawing" && agent.Items.Title(Host, "drawing") == "Again", "The drawing changed last.");
            agent.Send("""[{"version":"1.0","deleteSurface":{"surfaceId":"a"}}]""");
            Require(agent.Items.Keys(Host).SequenceEqual(["drawing", "surface:b"]) && agent.Items.Latest(Host).Key == "drawing", "A deleted surface goes and nothing else changes.");
        }
    }

    // A press on a button's label in the pane reaches the host once, with mouse and touch.
    private static void Presses()
    {
        foreach (var touch in new[] { false, true })
        {
            var agent = new Agent();
            agent.Form("form", 1);
            agent.Send("""[{"version":"1.0","updateComponents":{"surfaceId":"form","components":[{"id":"t0","component":"Button","child":"label","action":{"event":{"name":"send"}}},{"id":"label","component":"Text","text":"Send it"}]}}]""");
            var (pane, window, context) = Show(agent);
            try
            {
                A2uiRenderChecks.Press(window, A2uiRenderChecks.Words(pane, "Send it"), touch);
                Until(() => !context.Sends.IsEmpty);
                Settle();
                Require(context.Sends.Count == 1 && context.Sends.TryPeek(out var sent) && sent.Messages.GetArrayLength() == 1 && sent.Messages[0].GetProperty("action").GetProperty("name").GetString() == "send",
                    $"A press on the label reaches the host once ({(touch ? "touch" : "mouse")}), got {context.Sends.Count}.");
            }
            finally { window.Close(); }
        }
    }

    // One selection at a time is the agent's: the last one made, in the drawing's file or the surface's.
    private static void Selections()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tereditor-visualize-pane-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = new VisualizationFiles(directory);
            var agent = new Agent(files);
            agent.Markdown("# Plan\n\nFirst paragraph.\n");
            agent.Form("one", 2, "alpha");
            agent.Form("two", 2, "beta");
            var (pane, window, context) = Show(agent, files);
            try
            {
                SelectableTextBlock Block(PaneItem item, string text) => item.GetVisualDescendants().OfType<SelectableTextBlock>().First(block => ((block.Inlines is { Count: > 0 } inlines ? inlines.Text : block.Text) ?? "").StartsWith(text, StringComparison.Ordinal));
                string? Current() => context.Current.For(Workspace)?.Selection.Text;
                void Select(SelectableTextBlock block) { block.Focus(); block.SelectAll(); pane.ReportSelection(); Settle(); }

                Select(Block(pane.Items[0], "First paragraph"));
                Require(Current() == "First paragraph." && context.Selections[^1].Text == "First paragraph.", "A selection in the drawing reaches the agent, got " + Current());
                var drawingFile = context.Current.For(Workspace)!.Value.Editor.Path;
                Select(Block(Item(pane, "one"), "alpha 0"));
                var held = context.Current.For(Workspace)!.Value;
                Require(held.Selection.Text == "alpha 0" && held.Editor.Path != drawingFile && Path.GetDirectoryName(held.Editor.Path) == directory && File.ReadAllLines(held.Editor.Path).Contains("alpha 0"),
                    "A selection in a surface takes over, in a file of its own beside the drawing's.");
                Select(Block(Item(pane, "two"), "beta 1"));
                Require(Current() == "beta 1", "A selection in another surface takes over, got " + Current());
                Select(Block(pane.Items[0], "First paragraph"));
                Require(Current() == "First paragraph.", "Going back to the drawing takes over again, got " + Current());
                agent.Update("one", 2, "gamma");
                Settle();
                Require(Current() == "First paragraph.", "An update of another item leaves the selection.");
                agent.Drawings.Clear(Workspace, Terminal);
                Settle();
                Require(Current() is null, "A cleared drawing takes its selection with it.");
            }
            finally { window.Close(); }

            // A surface's file goes alone, then a tab's files together.
            var first = files.Write(Workspace, Terminal, "x", "one")!;
            var second = files.Write(Workspace, Terminal, "y", "two")!;
            var source = files.Write(Workspace, Terminal, "z")!;
            files.Delete(Workspace, Terminal, "one");
            Require(!File.Exists(first) && File.Exists(second) && File.Exists(source), "Closing a surface removes its file alone.");
            files.Delete(Workspace, Terminal);
            Require(File.Exists(second) && !File.Exists(source), "Replacing the drawing leaves the surfaces' files.");
            files.DeleteTab(Workspace, Terminal);
            Require(!File.Exists(second), "Closing the tab removes every file of it.");
        }
        finally { try { Directory.Delete(directory, true); } catch (IOException) { } }
    }
}