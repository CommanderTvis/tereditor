using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Client;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

// Translates the fork's e2e/plugins/visualize/visualize.spec.ts terminal scenario. The fork drives the terminal's
// MCP address with curl; the remote case uses the HTTP address emitted by its real host PTY. The local case
// calls the embedded tool table, while both render the companion with real headless input.
internal static class VisualizeE2E
{
    internal static void Run(string root)
    {
        foreach (var remote in new[] { false, true })
        {
            var workspace = Path.Combine(root, "visualize", remote ? "remote" : "local");
            Directory.CreateDirectory(workspace);
            var server = remote ? RemoteServer.Create(workspace, IPAddress.Loopback, 0, "visualize-ui", workspace + "-state") : null;
            try
            {
                if (server is not null) Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
                var endpoint = server is null ? null : new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
                using var terminalAdapter = endpoint is null ? null : new RemoteTerminalAdapter(endpoint, "visualize-ui");
                using var app = server is null ? new E2eWorkspace(workspace, pluginTerminals: true)
                    : new E2eWorkspace(endpoint!, "visualize-ui", workspace, workspace + "-profile", workspace, terminals: new E2eTerminals(terminalAdapter!));
                Until(() => app.Window.WorkspaceMounted);
                Scenario(app, server?.Services.GetRequiredService<PluginRuntime>() ?? app.PluginRuntime!, remote);
                Console.WriteLine($"PASS visualize {(remote ? "remote" : "local")} companion: diagram, comparison contents and columns, toolbar, wheel and drag navigation, title, remount, rollback, second terminal, disable/re-enable and chat tabs");
            }
            finally
            {
                if (server is not null) Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
            }
        }
    }

    private static void Scenario(E2eWorkspace app, PluginRuntime runtime, bool remote)
    {
        var window = app.Window;
        // The terminal keeps its minimum beside a companion, so the 680 wide pane below needs a wider window than the fixture's.
        window.Width = 2200;
        Until(() => app.Workbench.PluginLoader.Registry.Active.Contains("visualize"));
        var before = TerminalsE2E.TerminalTabs(app).Select(tab => tab.Id).ToHashSet();
        window.Layout.NewTerminal(window.Layout.View.FocusedCenter);
        Until(() => TerminalsE2E.TerminalTabs(app).Any(tab => !before.Contains(tab.Id)));
        var tab = TerminalsE2E.TerminalTabs(app).Single(tab => !before.Contains(tab.Id));
        var terminals = before.Count + 1;
        var terminal = TerminalsE2E.View(app, tab);
        var owner = new TerminalRef(terminal.Launch.WorkspaceRoot, terminal.Launch.TabKey);
        // The host tells a terminal from a chat by its live terminal list, so the shell must be up before it calls.
        var shell = app.Terminals.Views.Last(view => view.SessionId == terminal.Launch.SessionId);
        Until(() => shell.Started.IsCompletedSuccessfully);
        using var http = new HttpClient();
        string? mcpUrl = null;
        if (remote)
        {
            var backend = app.Terminals.Views.Last(view => view.SessionId == terminal.Launch.SessionId);
            Until(() => backend.Started.IsCompletedSuccessfully);
            terminal.Write("printf 'VISUALIZE_MCP_%s_\\n' \"$TEREDITOR_MCP_URL\"\r");
            const string pattern = @"VISUALIZE_MCP_(http://127\.0\.0\.1:\d+/mcp/[0-9a-f]+)_";
            Until(() => Regex.IsMatch(backend.Text, pattern));
            mcpUrl = Regex.Match(backend.Text, pattern).Groups[1].Value;
            var listed = Task.Run(() => Mcp("tools/list"));
            Until(() => listed.IsCompleted);
            Require(listed.Result["result"]!["tools"]!.AsArray().Any(tool => tool!["name"]!.GetValue<string>() == "visualize"), "The terminal's HTTP MCP table lists visualize.");
            var unknown = Task.Run(() => http.PostAsync(mcpUrl[..(mcpUrl.LastIndexOf('/') + 1)] + "unknown-token", new StringContent("{}", Encoding.UTF8, "application/json")));
            Until(() => unknown.IsCompleted);
            using var unknownReply = unknown.Result;
            Require(unknownReply.StatusCode == HttpStatusCode.NotFound, "An unknown terminal MCP token is refused.");
        }

        async Task<JsonNode> Mcp(string method, object? parameters = null)
        {
            using var reply = await http.PostAsync(mcpUrl, new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            return JsonNode.Parse(await reply.Content.ReadAsStringAsync())!;
        }

        string Call(string arguments, bool error = false)
        {
            var answer = Task.Run(async () =>
            {
                if (mcpUrl is not null)
                {
                    var result = (await Mcp("tools/call", new { name = "visualize", arguments = JsonNode.Parse(arguments) }))["result"]!;
                    return (Text: result["content"]![0]!["text"]!.GetValue<string>(), Error: result["isError"]?.GetValue<bool>() ?? false);
                }
                var tool = runtime.McpTools(owner, owner.WorkspaceId).Single(tool => tool.Name == "visualize");
                var called = await tool.Call(JsonNode.Parse(arguments)!.AsObject(), CancellationToken.None);
                return (called.Text, called.Error);
            });
            Until(() => answer.IsCompleted);
            Require(answer.Result.Error == error, $"The visualize tool answered {(answer.Result.Error ? "an error" : "success")}: {answer.Result.Text}");
            return answer.Result.Text;
        }
        Control? Pane() => terminal.Companion;
        const string StripName = "TerminalCompanion_visualize_visualization";
        Border? Strip() => terminal.GetLogicalDescendants().OfType<Border>().SingleOrDefault(control => control.Name == StripName);
        Button Chip() => app.Find<Button>(StripName + "Toggle");
        string? Title() => Strip()?.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault()?.Text;
        string Texts(Control control) => string.Join(" ", control.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));
        Control Named(Control scope, string name) => scope.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == name);
        bool Has(Control scope, string name) => scope.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == name);

        Require(Strip() is null && Math.Abs(terminal.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "TerminalBody").TranslatePoint(default, terminal)!.Value.Y) < 0.5,
            "A tab without a visualization has no strip and no gap above its surface.");
        // The tool draws a live view keyed to this very terminal: an embedded pane in the terminal's own body, not a tab.
        var drawn = Call("""{"type":"diagram","title":"Wired graph","mermaid":"graph TD;A-->B;"}""");
        Require(drawn.Contains("Rendered \"Wired graph\" in tereditor (revision 1)", StringComparison.Ordinal), "The tool reports the drawing: " + drawn);
        Until(() => Pane() is { IsEffectivelyVisible: true } pane && Has(pane, "VisualizationPane"));
        var pane = Pane()!;
        Require(TerminalsE2E.TerminalTabs(app).Length == terminals, "The pane must not cost the terminal its tab.");
        Require(Title() == "Wired graph", "The companion reports the drawing's own title: " + Title());
        Require(Texts(Strip()!).EndsWith("· 1 visualization", StringComparison.Ordinal), "The strip counts the tab's visualizations: " + Texts(Strip()!));
        var strip = Strip()!;
        var stripTop = strip.TranslatePoint(new Point(0, 0), terminal);
        var surface = terminal.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "TerminalBody");
        Require(stripTop is { } origin && Math.Abs(origin.X) < 0.5 && Math.Abs(origin.Y) < 0.5 && Math.Abs(strip.Bounds.Width - terminal.Bounds.Width) < 0.5 &&
            Math.Abs(strip.Bounds.Height - Tereditor.Plugins.UI.Kit.LayoutRoles.PaneHeaderStrip) < 0.5 && strip.BorderThickness.Bottom == 1 && Equals(strip.BorderBrush, Tereditor.Plugins.UI.Kit.Ui.BorderBrush) &&
            Math.Abs(surface.TranslatePoint(default, terminal)!.Value.Y - strip.Bounds.Height) < 0.5,
            $"The strip is the tab's top row, full width, one slim row high with a divider below: {stripTop}, {strip.Bounds}, surface at {surface.TranslatePoint(default, terminal)}.");
        var filesGroup = app.Window.Layout.State.Groups.First(group => group.Tools.Any(tab => tab.Id == "files")).Id;
        var paneHeader = app.Find<Border>("TabStrip_" + filesGroup);
        double BottomOf(Control control) => control.TranslatePoint(new Point(0, control.Bounds.Height), app.Window)!.Value.Y;
        Require(Math.Abs(strip.Bounds.Height - paneHeader.Bounds.Height) < 0.01 && Math.Abs(BottomOf(strip) - BottomOf(paneHeader)) < 0.01,
            $"The strip ends on the Files pane header's bottom line: strip {BottomOf(strip)} (height {strip.Bounds.Height}), header {BottomOf(paneHeader)} (height {paneHeader.Bounds.Height}).");
        Require(!strip.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == StripName + "Items"), "One visualization has no list to choose from.");

        // The diagram is navigable in place.
        Until(() => Has(pane, "MermaidPanZoom"));
        TextBlock Level() => (TextBlock)Named(pane, "MermaidZoomLevel");
        Require(Level().Text == "100%", "The pane's diagram opens at 100%.");
        app.Click((Button)Named(pane, "MermaidZoomIn"));
        Until(() => Level().Text == "115%");
        var mounted = Named(pane, "MermaidPanZoom");
        var image = (Image)Named(pane, "DiagramImage");
        var beforeTheme = image.Source;
        var theme = Ui.Theme;
        Ui.Apply(theme with { Id = theme.Id + "-visualize-check" });
        Until(() => !ReferenceEquals(image.Source, beforeTheme));
        Require(ReferenceEquals(Named(pane, "MermaidPanZoom"), mounted) && Level().Text == "115%", "A completed theme rerender preserves diagram navigation and zoom.");
        beforeTheme = image.Source;
        Ui.Apply(theme);
        Until(() => !ReferenceEquals(image.Source, beforeTheme));
        app.Click((Button)Named(pane, "MermaidZoomReset"));
        Until(() => Level().Text == "100%");

        var viewer = (ScrollViewer)Named(pane, "MermaidPanZoom");
        var splitter = terminal.GetLogicalDescendants().OfType<GridSplitter>().Single(control => control.Name == "TerminalCompanionSplitter");
        void ResizeCompanion(double delta)
        {
            var start = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2), window)!.Value;
            var end = start + new Point(delta, 0);
            window.MouseMove(start); window.MouseDown(start, MouseButton.Left); window.MouseMove(end); window.MouseUp(end, MouseButton.Left);
            Settle();
        }
        var initialCompanion = terminal.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "TerminalCompanion").Bounds.Width;
        Require(Math.Abs(initialCompanion - (terminal.Bounds.Width - splitter.Bounds.Width) * 0.45) < 1,
            $"The companion first opens at the fork's 45% share of the terminal: {initialCompanion} of {terminal.Bounds.Width}.");
        var widest = Tereditor.UI.Terminal.TerminalView.CompanionMaxWidth(terminal.Bounds.Width);
        Require(widest >= 680, $"The terminal is too narrow for the drags below: at {terminal.Bounds.Width} wide its companion stops at {widest}.");
        var initialWidth = viewer.Bounds.Width;
        ResizeCompanion(-120);
        Require(Math.Abs(viewer.Bounds.Width - initialWidth - 120) < 1,
            $"Dragging the companion splitter gives the diagram all the added width: before {initialWidth}, after {viewer.Bounds.Width}.");
        Require(Math.Abs(image.Bounds.Width - viewer.Viewport.Width) < 1, "At 100%, the diagram fits the resized viewport.");
        ResizeCompanion(120);
        var wheelLocal = new Point(viewer.Bounds.Width / 2, 80);
        var wheel = viewer.TranslatePoint(wheelLocal, window)!.Value;
        window.MouseWheel(wheel, new Vector(0, -1));
        Require(Level().Text == "100%", "An unmodified wheel scrolls without zooming.");
        var offset = viewer.Offset;
        window.MouseWheel(wheel, new Vector(0, 1), RawInputModifiers.Control);
        Require(Level().Text == "113%" && viewer.Offset.X > offset.X, $"Control-wheel zooms at the pointer by the shared bounded gesture: level={Level().Text}, offset={viewer.Offset}.");
        window.MouseWheel(wheel, new Vector(0, -1), RawInputModifiers.Meta);
        Require(Level().Text == "100%" && viewer.Offset == default, "Command-wheel reverses the same gesture.");
        // Touch pinch zooms at the pointer and ends cleanly.
        var pinchEvent = new PinchEventArgs(1.5, wheelLocal);
        viewer.RaiseEvent(pinchEvent);
        Require(pinchEvent.Handled && Level().Text == "150%" && viewer.Offset.X > 0, $"Touch pinch zooms at the pointer: handled={pinchEvent.Handled}, level={Level().Text}, offset={viewer.Offset}.");
        viewer.RaiseEvent(new PinchEndedEventArgs());
        // Double-click toggles back to fit, and from fit toggles to 200% at the pointer.
        viewer.RaiseEvent(new PointerPressedEventArgs(viewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, wheel, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
        Require(Level().Text == "100%" && viewer.Offset == default, "Double-click while zoomed resets to fit.");
        viewer.RaiseEvent(new PointerPressedEventArgs(viewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, wheel, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
        Require(Level().Text == "200%" && viewer.Offset.X > 0, $"Double-click from fit zooms to 200% at the pointer: level={Level().Text}, offset={viewer.Offset}.");
        app.Click((Button)Named(pane, "MermaidZoomReset"));
        Until(() => Level().Text == "100%");
        for (var index = 0; index < 20; index++) app.Click((Button)Named(pane, "MermaidZoomIn"), freshGesture: false);
        Require(Level().Text == "600%", "Diagram zoom is capped at 600%.");
        for (var index = 0; index < 45; index++) app.Click((Button)Named(pane, "MermaidZoomOut"), freshGesture: false);
        Require(Level().Text == "25%", "Diagram zoom is bounded at 25%.");
        app.Click((Button)Named(pane, "MermaidZoomReset"));
        Until(() => Level().Text == "100%");

        // A zoomed diagram pans by dragging with the primary button.
        for (var index = 0; index < 8; index++) app.Click((Button)Named(pane, "MermaidZoomIn"), freshGesture: false);
        Until(() => viewer.Extent.Width > viewer.Viewport.Width && viewer.Extent.Height > viewer.Viewport.Height);
        viewer.Offset = default;
        var grab = viewer.TranslatePoint(new Point(viewer.Bounds.Width / 2, viewer.Bounds.Height / 2), window)!.Value;
        var release = grab - new Point(40, 30);
        window.MouseMove(grab); window.MouseDown(grab, MouseButton.Left); window.MouseMove(release); window.MouseUp(release, MouseButton.Left);
        Require(Math.Abs(viewer.Offset.X - 40) < 1 && Math.Abs(viewer.Offset.Y - 30) < 1, $"Dragging pans the zoomed diagram by the pointer's travel: {viewer.Offset}");
        byte[] BesideDiagram()
        {
            Settle();
            using var frame = window.CaptureRenderedFrame()!;
            var origin = pane.TranslatePoint(default, window)!.Value * window.RenderScaling;
            var bandWidth = Math.Min(64, (int)origin.X);
            var bandHeight = Math.Min((int)(viewer.Bounds.Height * window.RenderScaling), frame.PixelSize.Height - (int)origin.Y);
            var pixels = new byte[bandWidth * bandHeight * 4];
            var pinned = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
            try { frame.CopyPixels(new PixelRect((int)origin.X - bandWidth, (int)origin.Y, bandWidth, bandHeight), pinned.AddrOfPinnedObject(), pixels.Length, bandWidth * 4); }
            finally { pinned.Free(); }
            return pixels;
        }
        var beside = BesideDiagram();
        image.Opacity = 0;
        var withoutDiagram = BesideDiagram();
        image.Opacity = 1;
        Require(beside.SequenceEqual(withoutDiagram), "A zoomed, panned diagram must not paint over the adjacent terminal.");
        app.Click((Button)Named(pane, "MermaidZoomReset"));

        // Calling again updates the same view in place, with every option's description, pros and cons.
        Call("""{"type":"comparison","title":"Wired graph","options":[{"name":"OptA","recommended":true,"description":"First path","pros":["Fast"],"cons":["Costly"]},{"name":"OptB","pros":["Cheap"]}]}""");
        Until(() => Texts(pane).Contains("OptA", StringComparison.Ordinal) && Has(pane, "ComparisonRecommended"));
        foreach (var text in new[] { "OptB", "First path", "Fast", "Costly", "Cheap" })
            Require(Texts(pane).Contains(text, StringComparison.Ordinal), $"The comparison shows {text}: {Texts(pane)}");
        Require(pane.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "ComparisonRecommended" && control.IsVisible) == 1, "Only the recommended option carries the badge.");
        Require(ReferenceEquals(Pane(), pane) && TerminalsE2E.TerminalTabs(app).Length == terminals, "An update redraws the open pane in place.");

        // Options sit side by side once the pane is at least 640 wide and stack below that; the splitter sets the width.
        var options = (Avalonia.Controls.Primitives.UniformGrid)Named(pane, "Options");
        var companion = terminal.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "TerminalCompanion");
        var companionColumn = ((Grid)companion.Parent!).ColumnDefinitions[2];
        var width = companionColumn.Width;
        foreach (var size in new[] { 680.0, 400.0 })
        {
            ResizeCompanion(companion.Bounds.Width - size);
            Require(options.Columns == (options.Bounds.Width >= 640 ? 2 : 1) && (size > 640) == (options.Columns == 2),
                $"Comparison columns follow the pane width: pane {size}, options {options.Bounds.Width}, columns {options.Columns}");
        }
        var resizedWidth = companion.Bounds.Width;

        // The close button folds it back into the chip on the terminal; the chip reopens it.
        app.Click((Button)Named(pane, "CompanionClose"));
        Until(() => Pane() is null);
        Settle();
        var terminalBody = terminal.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "TerminalBody");
        Require(Math.Abs(terminalBody.Bounds.Width - terminal.Bounds.Width) < 1, "Closing a resized companion returns its full width to the terminal.");
        Require(TerminalsE2E.TerminalTabs(app).Length == terminals, "Closing the pane keeps the terminal.");
        app.Click(Chip());
        Until(() => Pane() is { IsEffectivelyVisible: true });
        Settle();
        Require(Math.Abs(companion.Bounds.Width - resizedWidth) < 1, "Reopening the companion restores its resized width.");
        companionColumn.Width = width;

        // Narrow, the row sits on the stacked pane; closing takes it to the tab's top edge and opening back, always the same row with the keyboard on it.
        terminal.Width = 480;
        Settle();
        var row = Strip()!;
        double TopIn(Control control) => control.TranslatePoint(default, terminal)!.Value.Y;
        double PaneTop() => TopIn(Named(Pane()!, "VisualizationPane"));
        Require(terminal.CompanionStacked && TopIn(row) > TopIn(terminalBody) + terminalBody.Bounds.Height && Math.Abs(PaneTop() - TopIn(row) - row.Bounds.Height) < 1,
            $"In a narrow tab the row sits directly on the pane below the terminal: row {TopIn(row)}, pane {PaneTop()}, terminal to {TopIn(terminalBody) + terminalBody.Bounds.Height}.");
        app.Click(Chip());
        Until(() => Pane() is null);
        Settle();
        Require(ReferenceEquals(Strip(), row) && Math.Abs(TopIn(row)) < 0.5 && Chip().IsFocused, "Closing takes the same row to the top edge and leaves the keyboard on it.");
        app.Click(Chip());
        Until(() => Pane() is { IsEffectivelyVisible: true });
        Settle();
        Require(ReferenceEquals(Strip(), row) && Chip().IsFocused && terminal.CompanionStacked && Math.Abs(PaneTop() - TopIn(row) - row.Bounds.Height) < 1, "Opening takes the same row back to the pane with the keyboard on it.");
        terminal.Width = double.NaN;
        Settle();

        // A diagram the renderer refuses comes back to the agent as a tool error, and the pane keeps the last drawing that worked.
        var refused = Call("""{"type":"diagram","title":"Broken","mermaid":"flowchart TD; Start --> --> broken"}""", error: true);
        Require(refused.Contains("The diagram did not render", StringComparison.Ordinal) && refused.Contains("call visualize again", StringComparison.Ordinal),
            "A refused diagram reaches the agent: " + refused);
        Until(() => Title() == "Wired graph" && Texts(Pane()!).Contains("OptA", StringComparison.Ordinal));

        app.Click(Chip());
        Until(() => Pane() is null);
        using var peer = app.NewWindow();
        peer.Window.Activate();
        Until(() => ReferenceEquals(app.Workbench.ActiveWindow, peer.Window));
        Call("""{"type":"comparison","title":"Background drawing","options":[{"name":"Owner only"}]}""");
        Until(() => Title() == "Background drawing");
        Require(Texts(Strip()!).EndsWith("· 1 visualization", StringComparison.Ordinal), "A revision replaces the tab's drawing: " + Texts(Strip()!));
        Require(Pane() is null, "A later revision does not reopen a pane the user closed.");
        app.Click(Chip());
        Until(() => Pane() is not null && Texts(Pane()!).Contains("Owner only", StringComparison.Ordinal));
        Require(ReferenceEquals(app.Workbench.ActiveWindow, peer.Window), "A background drawing must not activate the terminal's window.");
        Require(!peer.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "VisualizationPane"), "The unrelated window must not receive the terminal's drawing.");
        peer.Window.Close();

        // A Markdown drawing is backed by a file on the host, and a selection in its pane is an editor selection of that file with the
        // source lines the file preview names, which is how an agent's IDE integration learns what "this" is.
        const string Notes = "# Plan\n\nFirst paragraph\ncontinues here.\n\nLast paragraph.\n";
        var selections = new List<EditorSelectionEvent>();
        using var selectionEvents = app.Workbench.PluginLoader.Editors.On(change => { if (change is EditorSelectionEvent selected) selections.Add(selected); });
        Call(JsonSerializer.Serialize(new { type = "markdown", title = "Notes", markdown = Notes }));
        Until(() => Pane() is { } markdownPane && markdownPane.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Markdown.MarkdownPreview>().Any());
        var preview = Pane()!.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.Markdown.MarkdownPreview>().Single();
        var first = preview.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(block => (block.Inlines?.Text ?? block.Text ?? "").StartsWith("First paragraph", StringComparison.Ordinal));
        first.SelectAll();
        Named(Pane()!, "VisualizationPane").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.A });
        Until(() => selections.Count > 0 && selections[^1].Selection is not null);
        var markdownSelection = selections[^1];
        Require(Path.IsPathRooted(markdownSelection.Editor.Path) && File.ReadAllText(markdownSelection.Editor.Path) == Notes
            && markdownSelection.Selection is { StartLine: 3, StartColumn: 1, EndLine: 5, EndColumn: 1 } && markdownSelection.Selection.Text.StartsWith("First paragraph", StringComparison.Ordinal),
            $"A selection in a Markdown drawing is an editor selection of its source file with the source lines: {markdownSelection.Editor.Path} {markdownSelection.Selection}");
        if (!OperatingSystem.IsWindows())
            Require(File.GetUnixFileMode(markdownSelection.Editor.Path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "The source file is private to its owner.");
        first.ClearSelection();
        Named(Pane()!, "VisualizationPane").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Right });
        Until(() => selections[^1].Selection is null);
        Call("""{"type":"comparison","title":"Background drawing","options":[{"name":"Owner only"}]}""");
        Until(() => Pane() is not null && Texts(Pane()!).Contains("Owner only", StringComparison.Ordinal));
        Until(() => !File.Exists(markdownSelection.Editor.Path));

        // Disabling the plugin unmounts its panes and chips; enabling it again resubscribes from scratch.
        void SetEnabled(bool enabled)
        {
            window.ShowSettings("Plugins");
            Until(() => window.OpenSettingsViews.Any());
            var settings = window.OpenSettingsViews.Single();
            var row = settings.GetLogicalDescendants().OfType<Tereditor.UI.Panels.PluginsSettings>().Single().Card("visualize")!;
            row.GetLogicalDescendants().OfType<Switch>().Single(control => control.Name == "PluginToggle").Request(enabled);
            Until(() => app.Workbench.PluginLoader.Registry.Active.Contains("visualize") == enabled);
            settings.Close();
        }
        SetEnabled(false);
        Until(() => Pane() is null && !window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "TerminalCompanion_visualize_visualization"));
        SetEnabled(true);
        Call("""{"type":"comparison","title":"Remounted","options":[{"name":"After enable"}]}""");
        Until(() => Pane() is not null && Texts(Pane()!).Contains("After enable", StringComparison.Ordinal));
        Require(Title() == "Remounted", "The re-enabled plugin's fresh subscription titles the companion: " + Title());
        // A second terminal of the same workspace keeps its own lifetime: its drawing opens beside it alone.
        var others = TerminalsE2E.TerminalTabs(app).Select(next => next.Id).ToHashSet();
        window.Layout.NewTerminal(window.Layout.View.FocusedCenter);
        Until(() => TerminalsE2E.TerminalTabs(app).Any(next => !others.Contains(next.Id)));
        var second = TerminalsE2E.View(app, TerminalsE2E.TerminalTabs(app).Single(next => !others.Contains(next.Id)));
        var secondOwner = new TerminalRef(second.Launch.WorkspaceRoot, second.Launch.TabKey);
        var secondBackend = app.Terminals.Views.Last(view => view.SessionId == second.Launch.SessionId);
        Until(() => secondBackend.Started.IsCompletedSuccessfully);
        var secondCall = Task.Run(async () =>
        {
            var tool = runtime.McpTools(secondOwner, secondOwner.WorkspaceId).Single(tool => tool.Name == "visualize");
            return await tool.Call(JsonNode.Parse("""{"type":"comparison","title":"Second","options":[{"name":"Second only"}]}""")!.AsObject(), CancellationToken.None);
        });
        Until(() => secondCall.IsCompleted && second.Companion is not null && Texts(second.Companion).Contains("Second only", StringComparison.Ordinal));
        Require(!secondCall.Result.Error && !Texts(second.Companion!).Contains("After enable", StringComparison.Ordinal), "Each terminal keeps its own drawing.");

        // A chat's child holds a terminal token but no terminal: its drawings open as editor tabs, one per key, never beside a terminal.
        string ChatCall(string key, string arguments)
        {
            var chat = new TerminalRef(owner.WorkspaceId, key);
            var answer = Task.Run(async () =>
            {
                var tool = runtime.McpTools(chat, chat.WorkspaceId).Single(tool => tool.Name == "visualize");
                return await tool.Call(JsonNode.Parse(arguments)!.AsObject(), CancellationToken.None);
            });
            Until(() => answer.IsCompleted);
            Require(!answer.Result.Error, "A chat's visualize call succeeds: " + answer.Result.Text);
            return answer.Result.Text;
        }
        (string Group, string Tab)[] VizTabs() => [.. window.Layout.View.Documents.SelectMany(group => group.Value.Select(item => (Group: group.Key, Item: item)))
            .Where(entry => entry.Item.Kind == "plugin" && entry.Item.Path.StartsWith("visualization:", StringComparison.Ordinal)).Select(entry => (entry.Group, entry.Item.Id))];
        Control? ChatPane(string text) => window.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == "VisualizationPane" && Texts(control).Contains(text, StringComparison.Ordinal));
        var terminalsBefore = TerminalsE2E.TerminalTabs(app).Length;
        Require(VizTabs().Length == 0, "Terminal callers open no visualization document.");
        var chatAnswer = ChatCall("chat-viz-a", """{"type":"comparison","title":"Chat plan","options":[{"name":"Chat A one"}]}""");
        Require(chatAnswer.Contains("Rendered \"Chat plan\" in a Visualization tab (revision 1)", StringComparison.Ordinal), "A chat is told where it was drawn: " + chatAnswer);
        Until(() => VizTabs().Length == 1 && ChatPane("Chat A one") is not null);
        var chatPane = ChatPane("Chat A one")!;
        ChatCall("chat-viz-a", """{"type":"comparison","title":"Chat plan","options":[{"name":"Chat A two"}]}""");
        Until(() => Texts(chatPane).Contains("Chat A two", StringComparison.Ordinal));
        Require(VizTabs().Length == 1 && ReferenceEquals(ChatPane("Chat A two"), chatPane), "A second call with the same key updates the open tab in place.");
        ChatCall("chat-viz-b", """{"type":"comparison","title":"Other chat","options":[{"name":"Chat B only"}]}""");
        Until(() => VizTabs().Length == 2 && ChatPane("Chat B only") is not null);
        Require(TerminalsE2E.TerminalTabs(app).Length == terminalsBefore, "A chat's drawing costs no terminal tab and opens no companion.");
        Require(!Texts(ChatPane("Chat B only")!).Contains("Chat A", StringComparison.Ordinal), "Each key keeps its own drawing.");

        // The tabs restore with their layout: turning the plugin off and on remounts them from the host's stored drawing.
        SetEnabled(false);
        Until(() => ChatPane("Chat B only") is null);
        SetEnabled(true);
        Until(() => ChatPane("Chat B only") is not null);
        window.Layout.Open(new("plugin:visualization:chat-viz-none", "Empty", "plugin", "visualization:chat-viz-none"), true);
        Until(() => window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "VisualizationEmpty" && control.IsEffectivelyVisible));
        foreach (var (group, id) in VizTabs().Where(entry => entry.Tab.EndsWith("chat-viz-none", StringComparison.Ordinal))) window.Layout.Close(group, id);

        // Closing a tab ends its bookkeeping, so the next revision opens one again.
        foreach (var (group, id) in VizTabs().Where(entry => entry.Tab.EndsWith("chat-viz-b", StringComparison.Ordinal))) window.Layout.Close(group, id);
        Until(() => VizTabs().All(entry => !entry.Tab.EndsWith("chat-viz-b", StringComparison.Ordinal)));
        ChatCall("chat-viz-b", """{"type":"comparison","title":"Other chat","options":[{"name":"Chat B again"}]}""");
        Until(() => VizTabs().Any(entry => entry.Tab.EndsWith("chat-viz-b", StringComparison.Ordinal)) && ChatPane("Chat B again") is not null);

    }
}