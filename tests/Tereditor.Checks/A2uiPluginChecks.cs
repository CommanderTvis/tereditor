using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.Visualize;
using Tereditor.Plugins.Visualize.Host;
using Tereditor.Plugins.Visualize.UI;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The surfaces half of the Visualize plugin: the a2ui tool validates and stores a tab's surfaces and answers with errors and what the user
/// did; an action reaches a waiting call, else goes back to a client that delivers it, else is typed into the terminal
/// unsent or handed back for the chat's composer; a2ui_read returns the user's edits; media stays inside the workspace and the agent's folder; and the
/// client applies each publish as a patch that keeps focus.
/// </summary>
internal static class A2uiPluginChecks
{
    private const string Workspace = "/work/a2ui", Terminal = "term-1", ChatTab = "chat-1";
    private const string Catalog = A2uiProtocol.BasicCatalogId;

    internal static void RunHost(string root)
    {
        Task.Run(async () =>
        {
            await ToolRoundTrip();
            Prompts();
            Hostile();
            Persistence();
            await Media(Path.Combine(root, "a2ui-media"));
            await Runtime(Path.Combine(root, "a2ui-runtime"));
        }).GetAwaiter().GetResult();
        Console.WriteLine("PASS a2ui plugin host");
    }

    private sealed class Typed
    {
        public List<(TerminalRef Terminal, string Text)> Lines { get; } = [];
    }

    private static (A2uiStore Store, Typed Typed, List<A2uiChanged> Published) Store()
    {
        var store = new A2uiStore();
        var typed = new Typed();
        var published = new List<A2uiChanged>();
        store.Connect(payload => { lock (published) published.Add(payload); }, (_, tab) => tab == Terminal, (terminal, text) => typed.Lines.Add((terminal, text)));
        return (store, typed, published);
    }

    private static List<JsonObject> Objects(string text) => [.. JsonNode.Parse(text)!.AsArray().Select(message => message!.AsObject().DeepClone().AsObject())];

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string Form(string surface = "form") => """
        [{"version":"1.0","createSurface":{"surfaceId":"SURFACE","catalogId":"CATALOG","sendDataModel":true}},
         {"version":"1.0","updateComponents":{"surfaceId":"SURFACE","components":[
           {"id":"root","component":"Column","children":["name","go"]},
           {"id":"name","component":"TextField","label":"Name","value":{"@path":"/name"}},
           {"id":"go","component":"Button","child":"goText","action":{"event":{"name":"submit","context":{"name":{"@path":"/name"}}}}},
           {"id":"goText","component":"Text","text":"Send"}]}},
         {"version":"1.0","updateDataModel":{"surfaceId":"SURFACE","path":"/name","value":"Ada"}}]
        """.Replace("SURFACE", surface).Replace("CATALOG", Catalog);

    private static JsonObject Action(string surface, string name = "submit") => new()
    {
        ["version"] = "1.0",
        ["action"] = new JsonObject { ["name"] = name, ["surfaceId"] = surface, ["sourceComponentId"] = "go", ["timestamp"] = "2026-01-01T00:00:00Z", ["context"] = new JsonObject { ["name"] = "Grace" } }
    };

    private static JsonElement Messages(params JsonObject[] messages) => Json(new JsonArray([.. messages]).ToJsonString());

    private static async Task ToolRoundTrip()
    {
        var (store, _, published) = Store();
        var first = JsonNode.Parse((await store.RunTool(new TerminalRef(Workspace, Terminal), "/work/a2ui", new A2uiToolParams(Objects(Form())), CancellationToken.None)).Text)!;
        Require(first["messages"]!.AsArray().Count == 0 && first["surfaces"]![0]!["surfaceId"]!.GetValue<string>() == "form", $"A valid form is stored without errors, got {first.ToJsonString()}.");
        Require(published.Count == 1 && published[0].Tabs[Terminal].Seq == 1 && published[0].Tabs[Terminal].Batch is { ValueKind: JsonValueKind.Array }, "The first call publishes the tab with its batch.");

        // Errors come back to the agent in the result, in the protocol's shape.
        var bad = JsonNode.Parse((await store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects("""[{"version":"0.9","createSurface":{"surfaceId":"x","catalogId":"c"}},{"version":"1.0","updateComponents":{"surfaceId":"form","components":[{"id":"oops","component":"Text"}]}}]""")), CancellationToken.None)).Text)!;
        var codes = bad["messages"]!.AsArray().Select(message => message!["error"]?["code"]?.GetValue<string>()).ToArray();
        Require(codes.Contains("VALIDATION_FAILED") && bad["messages"]!.AsArray().Any(message => message!["error"]!["message"]!.GetValue<string>().Contains("0.9.x is not accepted", StringComparison.Ordinal)),
            $"Version 0.9 and a missing required property are reported, got {bad.ToJsonString()}.");

        // A waiting call gets the user's action as its result.
        var waiting = store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects("[]")) { WaitSeconds = 30 }, CancellationToken.None).AsTask();
        Require(published.Count >= 3, "The waiting call published before it waits.");
        var delivery = store.Receive(Workspace, Terminal, Messages(Action("form")));
        Require(delivery is { Delivered: true, Prompt: null }, "The action goes to the waiting call.");
        var answered = JsonNode.Parse((await waiting).Text)!;
        Require(answered["action"]?["action"]?["name"]?.GetValue<string>() == "submit" && answered["action"]!["action"]!["context"]!["name"]!.GetValue<string>() == "Grace", $"The waiting call returns the action, got {answered.ToJsonString()}.");

        // A wait that sees no action ends at its bound and says so.
        var quiet = JsonNode.Parse((await store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects("[]")) { WaitSeconds = 1 }, CancellationToken.None)).Text)!;
        Require(quiet["waited"]?.GetValue<string>()?.Contains("No action", StringComparison.Ordinal) == true, "A quiet wait ends with a note.");

        // The user's edits reach the host's data model; a2ui_read shows them.
        Require(store.Edit(Workspace, Terminal, "form", "/name", Json("\"Grace\"")).Ok, "An edit applies.");
        var read = store.Read(Workspace, Terminal);
        Require(read["surfaces"]![0]!["dataModel"]!["name"]!.GetValue<string>() == "Grace", $"a2ui_read returns the edited value, got {read.ToJsonString()}.");
        store.Edit(Workspace, Terminal, "form", "/name/x/y", Json("1"));

        // Client errors wait for the agent's next call.
        store.Receive(Workspace, Terminal, Messages(new JsonObject { ["version"] = "1.0", ["error"] = new JsonObject { ["code"] = "EXPRESSION_ERROR", ["message"] = "x", ["surfaceId"] = "form" } }));
        Require(store.Read(Workspace, Terminal)["unseen"]!.AsArray().Count == 1, "a2ui_read lists unseen client messages.");
        var next = JsonNode.Parse((await store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects("[]")), CancellationToken.None)).Text)!;
        Require(next["sinceLastCall"]?.AsArray().Count == 1 && store.Read(Workspace, Terminal)["unseen"]!.AsArray().Count == 0, "The next call delivers the client's error once.");

        // The user closes a surface: it goes and the agent hears of it.
        Require(store.Close(Workspace, Terminal, "form").Ok && store.Read(Workspace, Terminal)["surfaces"]!.AsArray().Count == 0, "Closing deletes the surface.");
        var after = JsonNode.Parse((await store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects("[]")), CancellationToken.None)).Text)!;
        Require(after["sinceLastCall"]?.AsArray().Any(message => message!["surfaceClosed"] is not null) == true, "The agent learns the user closed the surface.");
    }

    private static void Prompts()
    {
        var (store, typed, _) = Store();
        store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects(Form())), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        store.RunTool(new TerminalRef(Workspace, ChatTab), null, new A2uiToolParams(Objects(Form("chat-form"))), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        // A client that delivers the press itself (it sees the agent's prompt) gets the text back; nothing is typed.
        var handed = store.Receive(Workspace, Terminal, Messages(Action("form")), clientDelivers: true);
        Require(!handed.Delivered && handed.Prompt?.StartsWith("[A2UI action \"submit\" on surface form]", StringComparison.Ordinal) == true && typed.Lines.Count == 0,
            "A terminal's action comes back to a client that delivers it, and the host types nothing.");

        // Without such a client, a terminal agent gets the action typed into its prompt, on one line, never with Enter.
        var action = Action("form");
        action["action"]!["context"]!["note"] = "line one\nline two\r";
        var terminal = store.Receive(Workspace, Terminal, Messages(action));
        Require(terminal.Delivered && terminal.Typed && typed.Lines.Count == 1 && typed.Lines[0].Terminal == new TerminalRef(Workspace, Terminal), "With no waiting call, a terminal's action is typed into it.");
        var line = typed.Lines[0].Text;
        Require(!line.Contains('\r') && !line.Contains('\n') && line.StartsWith("[A2UI action \"submit\" on surface form]", StringComparison.Ordinal), $"The typed action is one line without Enter, got '{line}'.");

        // A chat's action comes back for the client to put in the composer.
        var chat = store.Receive(Workspace, ChatTab, Messages(Action("chat-form")));
        Require(!chat.Delivered && chat.Prompt?.Contains("chat-form", StringComparison.Ordinal) == true && typed.Lines.Count == 1, "A chat's action is handed back as prompt text.");

        // An action for a surface the tab does not have, or in another protocol version, is dropped.
        var stray = Action("nope");
        Require(store.Receive(Workspace, Terminal, Messages(stray)) is { Delivered: false, Prompt: null } && typed.Lines.Count == 1, "An action on an unknown surface is dropped.");
        var old = Action("form");
        old["version"] = "0.9";
        Require(store.Receive(Workspace, Terminal, Messages(old)) is { Delivered: false, Prompt: null }, "An action in another version is dropped.");

        // A huge action is cut to a bounded prompt.
        var huge = Action("form");
        huge["action"]!["context"]!["blob"] = new string('x', 50_000);
        store.Receive(Workspace, Terminal, Messages(huge));
        Require(typed.Lines[^1].Text.Length <= A2uiStore.MaxPromptChars + 60 && typed.Lines[^1].Text.EndsWith("a2ui_read for the full data)", StringComparison.Ordinal), "A huge action is cut.");
    }

    private static void Hostile()
    {
        var (store, _, _) = Store();
        var big = new JsonArray([.. Enumerable.Range(0, 3).Select(index => (JsonNode)new JsonObject { ["version"] = "1.0", ["updateDataModel"] = new JsonObject { ["surfaceId"] = "x", ["value"] = new string('x', A2uiProtocol.MaxPayloadBytes / 2) } })]);
        var result = store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects(big.ToJsonString())), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Require(result.IsError && result.Text.Contains("larger than", StringComparison.Ordinal), "An oversized payload is refused.");
        var many = new JsonArray([.. Enumerable.Range(0, 40).Select(index => (JsonNode)JsonNode.Parse($$$"""{"version":"1.0","createSurface":{"surfaceId":"s{{{index}}}","catalogId":"{{{Catalog}}}"}}""")!)]);
        var surfaces = JsonNode.Parse(store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects(many.ToJsonString())), CancellationToken.None).AsTask().GetAwaiter().GetResult().Text)!;
        Require(surfaces["surfaces"]!.AsArray().Count == A2uiProtocol.MaxSurfaces && surfaces["messages"]!.AsArray().Count > 0, "Surfaces past the limit are refused with an error.");
    }

    private sealed class Memory : A2uiStore.IPersistence
    {
        public Dictionary<string, Dictionary<string, A2uiStoredTab>> Value { get; set; } = [];
        public Dictionary<string, Dictionary<string, A2uiStoredTab>> Read() => Value;
        public void Write(Dictionary<string, Dictionary<string, A2uiStoredTab>> value) => Value = value;
    }

    private static void Persistence()
    {
        var memory = new Memory();
        var store = new A2uiStore();
        store.Connect(_ => { }, persistence: memory);
        store.RunTool(new TerminalRef(Workspace, Terminal), "/work/a2ui", new A2uiToolParams(Objects(Form())), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var revived = new A2uiStore();
        revived.Connect(_ => { }, persistence: memory);
        var tab = revived.ForWorkspace(Workspace).Tabs[Terminal];
        Require(tab.Snapshot.GetProperty("surfaces")[0].GetProperty("surfaceId").GetString() == "form" && revived.Cwd(Workspace, Terminal) == "/work/a2ui", "Surfaces and the agent's folder survive a restart.");
        revived.TabClosed(Workspace, Terminal);
        Require(memory.Value.Count == 0 && revived.ForWorkspace(Workspace).Tabs.Count == 0, "A closed terminal's surfaces go.");
    }

    private static async Task Media(string root)
    {
        var workspace = Path.Combine(root, "workspace");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        await File.WriteAllBytesAsync(Path.Combine(workspace, "cat.png"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(outside, "secret.png"), [4, 5, 6]);
        File.CreateSymbolicLink(Path.Combine(workspace, "link.png"), Path.Combine(outside, "secret.png"));
        string[] roots = [workspace];
        var relative = await A2uiMediaLoader.LoadAsync("cat.png", roots, CancellationToken.None);
        Require(relative.Bytes is [1, 2, 3], "A relative path inside the workspace loads.");
        var absolute = await A2uiMediaLoader.LoadAsync("file://" + Path.Combine(workspace, "cat.png"), roots, CancellationToken.None);
        Require(absolute.Bytes is not null, "A file: URL inside the workspace loads.");
        foreach (var url in new[] { "../outside/secret.png", Path.Combine(outside, "secret.png"), "link.png", "javascript:alert(1)", "data:image/png;base64,AAAA", "//evil/x.png" })
            Require((await A2uiMediaLoader.LoadAsync(url, roots, CancellationToken.None)).Bytes is null, $"'{url}' does not load.");
        var huge = Path.Combine(workspace, "huge.png");
        await using (var stream = File.Create(huge)) stream.SetLength(A2uiMediaLoader.MaxBytes + 1);
        Require((await A2uiMediaLoader.LoadAsync("huge.png", roots, CancellationToken.None)).Error?.Contains("10 MB", StringComparison.Ordinal) == true, "A file over 10 MB is refused.");
    }

    // Through the real runtime: the tool's schema and strict arguments, the contract's JSON over get, send and edit, and a
    // waiting call answered by a client's action.
    private static async Task Runtime(string directory)
    {
        Directory.CreateDirectory(directory);
        await using var runtime = new Tereditor.Host.Core.Plugins.PluginRuntime(new Tereditor.Host.Core.Plugins.PluginHostSeams
        {
            StateDirectory = directory,
            State = new Tereditor.Host.Core.HostStateStore(directory),
            Builtins = [(VisualizeContract.Manifest, new VisualizeHost())]
        });
        await runtime.Start();
        Require((await runtime.ListAsync()).Single(entry => entry.Id == VisualizeContract.Id) is { Status: PluginStatus.Active, Label: "Visualize" }, "Visualize is a builtin, on by default.");
        var w1 = Path.Combine(directory, "w1");
        var tool = runtime.McpTools(new TerminalRef(w1, "t1"), w1).Single(tool => tool.Name == "a2ui");
        var messages = tool.InputSchema["properties"]?["messages"];
        Require(tool.InputSchema["required"]?.AsArray().Select(value => value!.GetValue<string>()).SequenceEqual(["messages"]) == true && messages?["description"] is not null && messages["type"]?.ToJsonString().Contains("array", StringComparison.Ordinal) == true
            && tool.InputSchema["properties"]?["waitSeconds"]?["type"] is not null, "The a2ui schema names its fields: " + tool.InputSchema.ToJsonString());
        var first = await tool.Call(JsonNode.Parse("{\"messages\":" + Form().Replace("\n", "", StringComparison.Ordinal) + "}")!.AsObject(), CancellationToken.None);
        Require(!first.Error && JsonNode.Parse(first.Text)!["surfaces"]![0]!["surfaceId"]!.GetValue<string>() == "form", "The tool runs through the runtime: " + first.Text);
        var payload = Tereditor.Plugins.Api.PluginJson.Convert<A2uiChanged>(await runtime.CallAsync(new(VisualizeContract.Id, "surfaces", new A2uiQuery(w1), "client")));
        Require(payload.Tabs["t1"].Seq == 1 && payload.Tabs["t1"].Snapshot.GetProperty("surfaces").GetArrayLength() == 1, "surfaces returns the tab over the contract's JSON.");
        Require(Tereditor.Plugins.Api.PluginJson.Convert<Ack>(await runtime.CallAsync(new(VisualizeContract.Id, "edit", new A2uiEditParams(w1, "t1", "form", "/name", Json("\"Lin\"")), "client"))).Ok, "edit applies over the contract.");
        var waiting = tool.Call(JsonNode.Parse("{\"messages\":[],\"waitSeconds\":30}")!.AsObject(), CancellationToken.None);
        var sent = Tereditor.Plugins.Api.PluginJson.Convert<A2uiSendResult>(await runtime.CallAsync(new(VisualizeContract.Id, "send", new A2uiSendParams(w1, "t1", Messages(Action("form"))), "client")));
        Require(sent.Delivered, "send hands the action to the waiting call.");
        var answered = JsonNode.Parse((await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Text)!;
        Require(answered["action"]?["action"]?["name"]?.GetValue<string>() == "submit", "The waiting call returns the action: " + answered.ToJsonString());
        var read = JsonNode.Parse((await runtime.McpTools(new TerminalRef(w1, "t1"), w1).Single(tool => tool.Name == "a2ui_read").Call([], CancellationToken.None)).Text)!;
        Require(read["surfaces"]![0]!["dataModel"]!["name"]!.GetValue<string>() == "Lin", "a2ui_read shows the edit: " + read.ToJsonString());
        var other = JsonNode.Parse((await runtime.McpTools(new TerminalRef(w1, "t2"), w1).Single(tool => tool.Name == "a2ui_read").Call([], CancellationToken.None)).Text)!;
        Require(other["surfaces"]!.AsArray().Count == 0, "Another tab cannot read t1's surfaces.");
        var nowhere = await runtime.McpTools(null, w1).Single(tool => tool.Name == "a2ui").Call(JsonNode.Parse("{\"messages\":[]}")!.AsObject(), CancellationToken.None);
        Require(nowhere.Error, "Outside a terminal or chat, a2ui refuses.");
        var strict = await tool.Call(JsonNode.Parse("{\"messages\":[],\"bogus\":1}")!.AsObject(), CancellationToken.None);
        Require(strict.Error, "Unknown arguments are refused by strict deserialization.");
    }

    // The pane's header is one row: the title, Preview and Source, and one small × (an icon button, not a bordered "Close"). Inside the companion
    // frame no second × is drawn, so the first thing in the pane is that row; a content without a header of its own gets a × in a slim row above it.
    private static void HeaderOneRow(VisualizeItems items, CompanionHost host)
    {
        var shown = new VisualizationPane(null!, items, new A2uiDelivery(), host);
        var framed = new Tereditor.UI.Plugins.CompanionPane(shown, () => { });
        var plain = new Tereditor.UI.Plugins.CompanionPane(new Border { Name = "Plain", Height = 100 }, () => { });
        var window = new Window { Width = 520, Height = 480, Content = new StackPanel { Children = { framed, plain } } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var buttons = framed.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible && (button.Name == "A2uiClose" || button.Name == "CompanionClose")).ToArray();
            Require(buttons.Length == 1 && buttons[0].Name == "A2uiClose", "The framed pane with one surface shows exactly one close control, the header's.");
            Require(buttons[0].Content is not string && buttons[0].Width <= 32 && buttons[0].Height <= 32, "The close control is the small × icon, not a bordered Close button.");
            var pane = (SurfaceItem)shown.Items.Single();
            var title = framed.GetVisualDescendants().OfType<TextBlock>().First(block => block.Name == "A2uiTitle");
            var top = buttons[0].TranslatePoint(default, framed)!.Value.Y;
            Require(title.TranslatePoint(default, framed)!.Value.Y < 40 && top < 40 && pane.Modes.Preview.TranslatePoint(default, framed)!.Value.Y < 40,
                "The title, Preview, Source and × share the pane's first row, with no row above them.");
            Require(Math.Abs(Mid(buttons[0], framed) - Mid(pane.Modes.Source, framed)) < 6 && Math.Abs(Mid(buttons[0], framed) - Mid(title, framed)) < 6, "The × sits on the same line as the title and the mode buttons.");
            var plainClose = plain.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CompanionClose");
            var content = plain.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "Plain");
            Require(plainClose.IsVisible && content.TranslatePoint(default, plain)!.Value.Y >= plainClose.Bounds.Bottom, "A pane without a header has one ×, in a row above its content.");
        }
        finally { window.Close(); }

        static double Mid(Control control, Visual to) => control.TranslatePoint(new Point(0, control.Bounds.Height / 2), to)!.Value.Y;
    }

    // The Source button shows the surface's component JSON and data model, highlighted, selectable and read-only; it follows the surface's
    // updates, and Preview brings the drawn surface back unchanged.
    private static void SourceView(VisualizeItems items, CompanionHost host, Action<string> run, List<A2uiChanged> published)
    {
        HeaderOneRow(items, host);
        var shown = new VisualizationPane(null!, items, new A2uiDelivery(), host);
        var window = new Window { Width = 520, Height = 480, Content = shown };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var pane = (SurfaceItem)shown.Items.Single();
            var drawn = pane.View;
            Require(drawn is not null && pane.SourceBody is null && pane.Modes.Source.IsEnabled, "The pane draws the surface and offers Source.");
            pane.Modes.Source.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var frame = pane.SourceBody as Tereditor.Plugins.UI.Kit.Editor.EditorFrame;
            Require(frame is not null && frame.Editor.IsReadOnly, "Source shows a read-only JSON editor.");
            Require(frame!.Editor.Text.Contains("\"components\"", StringComparison.Ordinal) && frame.Editor.Text.Contains("\"dataModel\"", StringComparison.Ordinal) && frame.Editor.Text.Contains("Lin", StringComparison.Ordinal),
                "The source holds the components and the data model as they stand.");
            frame.Editor.SelectAll();
            Require(frame.Editor.Selection.Text == frame.Editor.Text, "The source is selectable, so it can be copied.");
            run("""[{"version":"1.0","updateDataModel":{"surfaceId":"form","path":"/name","value":"Zed"}}]""");
            items.Apply(published[^1]);
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            Require(pane.SourceBody is Tereditor.Plugins.UI.Kit.Editor.EditorFrame later && later.Editor.Text.Contains("Zed", StringComparison.Ordinal) && !later.Editor.Text.Contains("Lin", StringComparison.Ordinal), "The source follows a later update of the surface.");
            pane.Modes.Preview.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Require(pane.SourceBody is null && ReferenceEquals(pane.View, drawn) && ReferenceEquals(window.GetVisualDescendants().OfType<A2uiSurfaceView>().FirstOrDefault(), drawn), "Preview brings back the same drawn surface.");
        }
        finally { window.Close(); }
    }

    /// <summary>The client applies each publish as a patch: a focused field keeps focus and caret while the agent streams.</summary>
    internal static void RunUi()
    {
        var (store, _, published) = Store();
        var items = new VisualizeItems();
        var clients = items.Surfaces;
        var host = new CompanionHost(Workspace, Terminal);
        void Run(string messages) => store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects(messages)), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Run(Form());
        items.Apply(published[^1]);
        var client = clients.Get(host)!;
        var view = new A2uiSurfaceView(client.Session, "form", new A2uiRenderChecks.FakeHost());
        var window = new Window { Width = 480, Height = 500, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var box = view.ControlFor("name")!.GetVisualDescendants().OfType<TextBox>().Single();
            box.Focus();
            box.CaretIndex = 1;
            Dispatcher.UIThread.RunJobs();
            var created = view.Created;
            for (var step = 0; step < 4; step++)
            {
                Run($$$"""[{"version":"1.0","updateComponents":{"surfaceId":"form","components":[{"id":"goText","component":"Text","text":"Send {{{step}}}"}]}}]""");
                items.Apply(published[^1]);
                Dispatcher.UIThread.RunJobs();
            }
            var same = view.ControlFor("name")!.GetVisualDescendants().OfType<TextBox>().Single();
            Require(ReferenceEquals(same, box) && box.IsFocused && box.CaretIndex == 1 && view.Created == created, "A published patch keeps the field, its focus and caret, and makes no controls.");

            // A publish that skips a step restores the snapshot; the view still patches by key.
            Run("""[{"version":"1.0","updateDataModel":{"surfaceId":"form","path":"/name","value":"Lin"}}]""");
            Run("""[{"version":"1.0","updateComponents":{"surfaceId":"form","components":[{"id":"goText","component":"Text","text":"Done"}]}}]""");
            items.Apply(published[^1]);
            Dispatcher.UIThread.RunJobs();
            Require(box.Text == "Lin" && ReferenceEquals(view.ControlFor("name")!.GetVisualDescendants().OfType<TextBox>().Single(), box), $"A restored snapshot shows the latest state in the same controls, got '{box.Text}'.");

            SourceView(items, host, Run, published);

            // A second surface joins the first and is the one changed last; a wait or a close changes none.
            Run(Form("second"));
            items.Apply(published[^1]);
            Require(items.Keys(host).SequenceEqual(["surface:form", "surface:second"]) && items.Latest(host).Key == "surface:second", "A new surface joins the first one below it and is the latest.");
            Run("""[{"version":"1.0","updateDataModel":{"surfaceId":"form","path":"/name","value":"Kay"}}]""");
            items.Apply(published[^1]);
            var latest = items.Latest(host);
            Require(latest.Key == "surface:form", "An update makes its surface the latest.");
            Run("[]");
            items.Apply(published[^1]);
            Require(items.Latest(host) == latest, "A call that only waits changes nothing.");

            // The tab's surfaces all closing removes the client.
            store.Close(Workspace, Terminal, "form");
            store.Close(Workspace, Terminal, "second");
            items.Apply(published[^1]);
            Require(clients.Get(host) is null && items.Keys(host).Count == 0, "A tab without surfaces has no pane.");
        }
        finally { window.Close(); }
        SelectionReports();
        Console.WriteLine("PASS a2ui plugin ui");
    }

    /// <summary>The editor events and host requests of a pane, answered by the real transcript file writer.</summary>
    public class SelectionContext : DispatchProxy
    {
        internal VisualizationFiles? Files;
        internal readonly List<(EditorRef Editor, EditorSelection? Selection)> Reports = [];
        internal readonly List<string> Transcripts = [];
        private object? editors;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method is null) return null;
            if (method.Name == "get_Editors")
            {
                if (editors is null)
                {
                    var proxy = DispatchProxy.Create<IPluginEditors, SelectionEditors>();
                    ((SelectionEditors)(object)proxy).Owner = this;
                    editors = proxy;
                }
                return editors;
            }
            if (method.Name == "RequestAsync" && args is [_, A2uiTranscriptParams transcript, ..])
            {
                Transcripts.Add(transcript.Text);
                return Activator.CreateInstance(method.ReturnType, new A2uiTranscriptResult(Files!.Write(transcript.WorkspaceId, transcript.TabKey, transcript.Text, transcript.SurfaceId)));
            }
            return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    public class SelectionEditors : DispatchProxy
    {
        internal SelectionContext? Owner;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "ReportSelection" && args is [EditorRef editor, var selection]) Owner!.Reports.Add((editor, (EditorSelection?)selection));
            return null;
        }
    }

    // Text the user selects in the drawn surface reaches the agents as a selection in a file: the host writes the surface's text to a
    // file, the editor event names it with the lines of the selected block (what the Claude Code bridge, Codex and omp read), collapsing
    // clears it, a patch that rewrites the selected text clears it, and the source view reports none.
    private static void SelectionReports()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tereditor-a2ui-selection-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (store, _, published) = Store();
            var items = new VisualizeItems();
            var host = new CompanionHost(Workspace, Terminal);
            void Run(string messages) { store.RunTool(new TerminalRef(Workspace, Terminal), null, new A2uiToolParams(Objects(messages)), CancellationToken.None).AsTask().GetAwaiter().GetResult(); items.Apply(published[^1]); }
            Run("""
                [{"version":"1.0","createSurface":{"surfaceId":"sel","catalogId":"CATALOG"}},
                 {"version":"1.0","updateComponents":{"surfaceId":"sel","components":[
                   {"id":"root","component":"Column","children":["first","second"]},
                   {"id":"first","component":"Text","text":"Intro line\nSecond intro line"},
                   {"id":"second","component":"Text","text":"| dir | merged |\n|---|---|\n| alpha | 12 |"}]}}]
                """.Replace("CATALOG", Catalog));
            var context = DispatchProxy.Create<IPluginUIContext, SelectionContext>();
            var fake = (SelectionContext)(object)context;
            fake.Files = new VisualizationFiles(directory);
            var shownPane = new VisualizationPane(context, items, new A2uiDelivery(), host);
            var window = new Window { Width = 520, Height = 480, Content = shownPane };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var pane = (SurfaceItem)shownPane.Items.Single();
                var blocks = pane.View!.GetVisualDescendants().OfType<SelectableTextBlock>().Where(block => block.Classes.Contains("a2ui-text")).ToArray();
                var cell = blocks.Single(block => block.Inlines?.Text == "alpha");
                cell.Focus();
                cell.SelectAll();
                pane.ReportSelection();
                var (editor, selection) = fake.Reports.Single();
                var path = editor.Path;
                Require(selection is { Mapped: true, Text: "alpha" } && Path.IsPathRooted(path) && editor.Kind == EditorKind.File, "A selected table cell is reported as a selection in a file with the text.");
                var lines = File.ReadAllLines(path);
                Require(lines[selection!.StartLine - 1] == "alpha" && selection.EndLine == selection.StartLine + 1 && lines.Length >= selection.StartLine, $"The file holds the surface's text and the lines point at the selected cell, got lines {selection.StartLine}-{selection.EndLine} of {string.Join("|", lines)}.");
                // What every agent integration reads: the plugin document's standing selection, with the selected text.
                var documents = new PluginDocumentSelection();
                documents.Observe(new EditorSelectionEvent(editor, selection), _ => false);
                Require(documents.For(Workspace) is { } held && held.Editor.Path == path && held.Selection.Text == "alpha", "The selection stands as the active document's selection for the agents.");
                pane.ReportSelection();
                Require(fake.Reports.Count == 1, "An unchanged selection is not reported again.");
                // A selection in prose: the block's lines.
                cell.ClearSelection();
                var intro = blocks.First();
                intro.Focus();
                intro.SelectAll();
                pane.ReportSelection();
                Require(fake.Reports[^1].Selection is { Text: "Intro line\nSecond intro line", StartLine: 1, EndLine: 3 }, "A selection in a text component reports that component's lines (the end is the start of the next line).");
                // A patch that rewrites the selected text clears it for the agent too.
                Run("""[{"version":"1.0","updateComponents":{"surfaceId":"sel","components":[{"id":"first","component":"Text","text":"Changed"}]}}]""");
                Dispatcher.UIThread.RunJobs();
                Require(fake.Reports[^1].Selection is null, "A patch that rewrote the selected text clears the selection.");
                // Collapsing clears it.
                var again = pane.View!.GetVisualDescendants().OfType<SelectableTextBlock>().First(block => block.Classes.Contains("a2ui-text"));
                again.SelectAll();
                pane.ReportSelection();
                var before = fake.Reports.Count;
                again.ClearSelection();
                pane.ReportSelection();
                Require(fake.Reports.Count == before + 1 && fake.Reports[^1].Selection is null, "Collapsing the selection clears it for the agent.");
                // The source view reports no selection.
                again.SelectAll();
                pane.ReportSelection();
                var shown = fake.Reports.Count;
                pane.ShowSource(true);
                Require(fake.Reports.Count == shown + 1 && fake.Reports[^1].Selection is null, "Switching to Source clears the selection.");
            }
            finally { window.Close(); }
        }
        finally { try { Directory.Delete(directory, true); } catch (IOException) { } }
    }
}