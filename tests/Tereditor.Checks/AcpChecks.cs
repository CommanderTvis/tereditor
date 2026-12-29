using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

// The ACP plugin. Protocol core: framing, version negotiation and a session flow against the in-process fake agent (AcpFakeAgent).
internal static class AcpChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("acp: " + message);
    }

    private sealed class Recorder : IAcpClientHandler
    {
        public readonly List<(string Session, JsonObject Update)> Updates = [];

        public void Update(string sessionId, JsonObject update)
        {
            lock (Updates) Updates.Add((sessionId, update));
        }

        public Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken) =>
            throw new AcpException(AcpException.MethodNotFound, method);

        public string[] Kinds()
        {
            lock (Updates) return [.. Updates.Select(update => update.Update["sessionUpdate"]!.GetValue<string>())];
        }
    }

    private static async Task Until(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("acp: " + message);
            await Task.Delay(10);
        }
    }

    internal static void Manifest()
    {
        var manifest = AcpManifest.Manifest;
        Require(manifest.Id == "acp" && !manifest.EnabledByDefault, "ACP is a builtin that is off by default.");
        Require(manifest.Support == PluginSupportLevels.Early && manifest.Label == "ACP" && manifest.Description == "Chats with any Agent Client Protocol agent.", "ACP is named ACP and carries the Early support level (the badge says it) and its short description.");
        Require(manifest.UnavailableOn.SequenceEqual([HostKind.PureWeb]), "A host without processes does not offer ACP.");
        Require(ChatContract.Methods.All(method => AcpContract.Contract.Methods.Contains(method)), "ACP serves every chat method.");
    }

    // The logomark: the glyph and the plugin's asset are one drawing, a square monochrome document that parses and draws something.
    // The list and pane control behind Settings > ACP: group headings that cannot be selected, a trailing action and a description on a row, and a width.
    private static void MasterList()
    {
        // The splitter needs a platform; the other modes have set one up by now.
        // Setting up the app makes the dispatcher's context current on this thread; the async cases that follow are waited on here, so they would never resume. Put the old context back.
        if (Avalonia.Application.Current is null)
        {
            var context = SynchronizationContext.Current;
            UiChecks.EnsureHeadlessApp();
            SynchronizationContext.SetSynchronizationContext(context);
        }
        var master = new Tereditor.Plugins.UI.Kit.MasterDetail("Check");
        Require(master.RailWidth == 280, "The list is 280 wide by default.");
        master.RailWidth = 320;
        Require(master.RailWidth == 320, "The list width can be set.");
        var button = new Avalonia.Controls.Button { Name = "CheckInstall", Content = "Install" };
        var rows = new List<Avalonia.Controls.Control>
        {
            Tereditor.Plugins.UI.Kit.MasterDetail.Group("Installed", "Installed"),
            Tereditor.Plugins.UI.Kit.MasterDetail.Row("a", null, "Alpha", "v1", "One line", null, null),
            Tereditor.Plugins.UI.Kit.MasterDetail.Group("Registry", "Registry"),
            Tereditor.Plugins.UI.Kit.MasterDetail.Row("registry:b", null, "Beta", "v2", "Another line", null, button)
        };
        var picked = new List<string?>();
        master.Selected += picked.Add;
        master.SetRows(rows, null);
        Require(master.SelectedId == "a" && rows[0].Tag is null && rows[0].Name == "MasterGroup_Installed", "Headings come first and are never the selected row.");
        master.Rail.SelectedItem = rows[2];
        Require(master.SelectedId == "a" && picked.Count == 0, "Choosing a heading keeps the selected row and says nothing.");
        master.Rail.SelectedItem = rows[3];
        Require(master.SelectedId == "registry:b" && picked.SequenceEqual(["registry:b"]), "Choosing a row reports its id.");
        master.SetRows(rows, "registry:b");
        Require(master.SelectedId == "registry:b" && picked.Count == 1, "Filling the list keeps the selection and says nothing.");
        var texts = rows[3].GetLogicalDescendants().OfType<Avalonia.Controls.TextBlock>().Select(text => text.Text).ToList();
        Require(texts.SequenceEqual(["Beta", "v2", "Another line"]) && rows[3].GetLogicalDescendants().Contains(button), "A row has name, note, description and its action.");
        // A heading is plain: its container takes no pointer, no focus and no tab stop, so it neither highlights nor is reached by arrow keys; a screen reader still reads it as a heading.
        var headingHost = new Avalonia.Controls.Window { Width = 700, Height = 400, Content = master };
        headingHost.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var headingBox = (Avalonia.Controls.ListBoxItem)master.Rail.ContainerFromIndex(0)!;
        var rowBox = (Avalonia.Controls.ListBoxItem)master.Rail.ContainerFromIndex(1)!;
        Require(!headingBox.IsHitTestVisible && !headingBox.Focusable && !headingBox.IsTabStop && rowBox.IsHitTestVisible && rowBox.Focusable, "A heading takes no pointer and no focus; a row does.");
        Require(Avalonia.Automation.AutomationProperties.GetHeadingLevel((Avalonia.Controls.TextBlock)rows[0]) > 0, "A heading is announced as a heading.");
        headingHost.Close();
        // The list scrolls on its own: with many rows in a window of fixed height, scrolling it moves neither the header nor the pane.
        var tall = new Tereditor.Plugins.UI.Kit.MasterDetail("Tall");
        tall.Header.Children.Add(new Avalonia.Controls.TextBlock { Name = "TallHeader", Text = "Header" });
        tall.Detail.Content = new Avalonia.Controls.TextBlock { Name = "TallPane", Text = "Pane" };
        tall.SetRows([.. Enumerable.Range(0, 80).Select(at => Tereditor.Plugins.UI.Kit.MasterDetail.Row("r" + at, null, "Row " + at, null, "Line", null, null))], null);
        var scrollHost = new Avalonia.Controls.Window { Width = 700, Height = 400, Content = tall };
        scrollHost.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var scroller = tall.Rail.GetVisualDescendants().OfType<Avalonia.Controls.ScrollViewer>().First();
        var headerAt = Avalonia.VisualExtensions.TranslatePoint(tall.Header.Children[0], default, scrollHost);
        var paneAt = Avalonia.VisualExtensions.TranslatePoint((Avalonia.Controls.Control)tall.Detail.Content!, default, scrollHost);
        Require(scroller.Extent.Height > scroller.Viewport.Height && scroller.Viewport.Height > 0, "The list is taller than its space, so it has a scroll bar.");
        scroller.Offset = new Avalonia.Vector(0, 500);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Require(scroller.Offset.Y > 0 && Avalonia.VisualExtensions.TranslatePoint(tall.Header.Children[0], default, scrollHost) == headerAt && Avalonia.VisualExtensions.TranslatePoint((Avalonia.Controls.Control)tall.Detail.Content!, default, scrollHost) == paneAt, "Scrolling the list moves neither the header nor the pane.");
        scrollHost.Close();
        // A narrow row with a long name: one version label, a badge, and no overlap between the version, the badge and the action.
        var install = new Avalonia.Controls.Button { Content = "Install ▷" };
        var narrow = Tereditor.Plugins.UI.Kit.MasterDetail.Row("registry:c", null, "A very long agent name that cannot fit", "v2026.11.13", "Description", null, install, "Not recommended", "Use the native chat.");
        // In a window, so the button has its template and its real width.
        var narrowHost = new Avalonia.Controls.Window { Width = 240, Height = 120, Content = narrow };
        narrowHost.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Avalonia.Rect Bounds(Avalonia.Controls.Control visual) => new(Avalonia.VisualExtensions.TranslatePoint(visual, default, narrow) ?? default, visual.Bounds.Size);
        var labels = narrow.GetLogicalDescendants().OfType<Avalonia.Controls.TextBlock>().ToList();
        var version = labels.Single(text => text.Text == "v2026.11.13");
        var badge = labels.Single(text => text.Text == "Not recommended");
        Require(labels.Count(text => text.Text?.Contains("2026.11.13", StringComparison.Ordinal) == true) == 1, "The version shows once.");
        Require(install.Bounds.Width > 0 && Bounds(install).Right <= 240 && !Bounds(version).Intersects(Bounds(install)) && !Bounds(badge).Intersects(Bounds(install)) && !Bounds(version).Intersects(Bounds(badge)) && Bounds(version).Right <= 240 && Bounds(badge).Right <= 240, "At a narrow width the version, the badge and the action do not overlap.");
        narrowHost.Close();
        var npxEntry = new AcpAgentEntry("pi-acp", "Pi", "npx") { Origin = "registry", Args = ["-y", "pi-acp@0.0.34"] };
        Require(Tereditor.Plugins.Acp.AcpEntryText.CommandLine(npxEntry) == "bunx pi-acp@0.0.34" && Tereditor.Plugins.Acp.AcpEntryText.Resolve(npxEntry, null) is { Command: "npx", UsesBun: false } && Tereditor.Plugins.Acp.AcpEntryText.Resolve(npxEntry, "/b/bun") is { Command: "/b/bun", UsesBun: true }, "The Runs line shows bunx exactly when the launcher runs Bun.");
        Require(Tereditor.Plugins.Acp.UI.AcpSettingsView.DefaultModePicker(npxEntry, _ => { }) is null && Tereditor.Plugins.Acp.UI.AcpSettingsView.DefaultModePicker(npxEntry with { KnownModes = [new("a", "A")] }, _ => { }) is null && Tereditor.Plugins.Acp.UI.AcpSettingsView.DefaultModePicker(npxEntry with { KnownModes = [new("a", "A"), new("b", "B")] }, _ => { }) is not null, "The mode choice shows only for an agent with two or more modes.");
        Require(Tereditor.Plugins.Acp.UI.AcpRows.Registry(AcpRegistry.View(System.Text.Json.Nodes.JsonNode.Parse("""{"agents":[{"id":"claude-acp","name":"Claude Agent","version":"1.0.0","description":"d","distribution":{"npx":{"package":"x"}}}]}""")!.AsObject(), "t", null, null, "darwin-aarch64"), [], null).Single() is { Title: "Claude Agent", Agent.NotRecommended: not null }, "The row title has no version and the Claude adapter is flagged.");
    }

    // The default mode: the host remembers the modes the agent lists, and a new chat switches to the chosen one (Copilot's mode ids are URLs).
    private static async Task DefaultMode()
    {
        var uri = "https://agentclientprotocol.com/protocol/session-modes";
        var seen = new List<ChatMode>();
        var agent = new AcpFakeAgent(offer: AcpOffer.Copilot);
        await using var session = new AcpChatSession("ws", "chat-default-mode", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(agent)), _ => { }, _ => { }, null, null, null, uri + "#plan", seen.AddRange);
        session.Begin();
        await session.StartAsync(null);
        Require(session.Header.PermissionMode == uri + "#plan" && agent.Methods.Contains("session/set_config_option"), "A new chat switches to the agent's default mode (Copilot lists its mode as a config option).");
        Require(seen.Select(mode => mode.Label).SequenceEqual(["Agent", "Plan", "Autopilot"]), "The host is told the modes the agent listed.");
        var plain = new AcpFakeAgent(offer: AcpOffer.Copilot);
        await using var untouched = new AcpChatSession("ws", "chat-no-default", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(plain)), _ => { }, _ => { }, null, null, null, "no-such-mode");
        untouched.Begin();
        await untouched.StartAsync(null);
        Require(untouched.Header.PermissionMode == uri + "#agent" && !plain.Methods.Contains("session/set_config_option"), "A default the agent does not list is left alone.");
    }

    // What tereditor gives a session follows what the agent advertised: an HTTP MCP server only to an agent that takes HTTP, the instruction text
    // only to one with a system prompt capability, on session/new and on session/load alike.
    private static async Task TereditorSetup()
    {
        var setup = new AcpSessionSetup("http://127.0.0.1:1/mcp/token", "# You are running inside tereditor");
        async Task<(AcpFakeAgent Agent, string Support)> Start(AcpFakeAgent agent, string? resume)
        {
            var support = "";
            await using var session = new AcpChatSession("ws", "chat-setup", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(agent)), _ => { }, _ => { }, link: new AcpSessionLink(_ => Task.FromResult(setup), seen => support = seen));
            session.Begin();
            await session.StartAsync(resume);
            Require(session.Header.Status == ChatStatus.Idle, "A session with tereditor's setup starts.");
            return (agent, support);
        }
        var (both, bothSupport) = await Start(new AcpFakeAgent { McpHttp = true, SystemPrompt = true }, null);
        var created = (JsonObject)both.Last["session/new"]!;
        Require(created["mcpServers"]!.AsArray().Single() is JsonObject { } server && server["type"]!.GetValue<string>() == "http" && server["name"]!.GetValue<string>() == "tereditor"
            && server["url"]!.GetValue<string>() == "http://127.0.0.1:1/mcp/token" && server["headers"] is JsonArray { Count: 0 }, "An agent that takes HTTP gets tereditor's server with the required headers list.");
        Require(created["systemPrompt"] is JsonObject { } prompt && prompt["mode"]!.GetValue<string>() == "append" && prompt["content"]!.AsArray().Single()!["type"]!.GetValue<string>() == "text"
            && prompt["content"]![0]!["text"]!.GetValue<string>() == "# You are running inside tereditor", "An agent with a system prompt capability gets the text in append mode.");
        Require(bothSupport == "both", "The host is told the agent takes both.");

        var (tools, toolsSupport) = await Start(new AcpFakeAgent { McpHttp = true }, null);
        Require(tools.Last["session/new"]!["mcpServers"]!.AsArray().Count == 1 && tools.Last["session/new"]!["systemPrompt"] is null && toolsSupport == "tools", "Without the capability no system prompt is sent and the support is tools only.");
        var (prompt2, promptSupport) = await Start(new AcpFakeAgent { SystemPrompt = true }, null);
        Require(prompt2.Last["session/new"]!["mcpServers"]!.AsArray().Count == 0 && prompt2.Last["session/new"]!["systemPrompt"] is not null && promptSupport == "instructions", "Without HTTP support no MCP server is sent and the support is instructions only.");
        var (neither, neitherSupport) = await Start(new AcpFakeAgent(), null);
        Require(neither.Last["session/new"]!["mcpServers"]!.AsArray().Count == 0 && neither.Last["session/new"]!["systemPrompt"] is null && neitherSupport == "none", "An agent with neither gets neither, and the support says none.");

        var (loaded, _) = await Start(new AcpFakeAgent { McpHttp = true, SystemPrompt = true }, "old");
        Require(loaded.Last["session/load"]!["mcpServers"]!.AsArray().Count == 1 && loaded.Last["session/load"]!["systemPrompt"] is not null && !loaded.Last.ContainsKey("session/new"), "A resumed session gets the server and the text again.");

        var withoutSetup = new AcpFakeAgent { McpHttp = true, SystemPrompt = true };
        await using (var plain = new AcpChatSession("ws", "chat-plain", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(withoutSetup)), _ => { }, _ => { }))
        {
            plain.Begin();
            await plain.StartAsync(null);
        }
        Require(withoutSetup.Last["session/new"]!["mcpServers"]!.AsArray().Count == 0 && withoutSetup.Last["session/new"]!["systemPrompt"] is null, "A chat the host gave no setup sends neither.");

        // An agent without HTTP gets the stdio form through the bridge: the address is in the environment entry, never in the arguments.
        var bridged = new AcpSessionSetup("http://127.0.0.1:1/mcp/token", "text", new AcpBridgeCommand("/app/tereditor", [AcpMcpBridge.Argument]));
        var stdioAgent = new AcpFakeAgent { SystemPrompt = true };
        await using (var viaBridge = new AcpChatSession("ws", "chat-stdio", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(stdioAgent)), _ => { }, _ => { }, link: new AcpSessionLink(_ => Task.FromResult(bridged), _ => { })))
        {
            viaBridge.Begin();
            await viaBridge.StartAsync(null);
        }
        Require(stdioAgent.Last["session/new"]!["mcpServers"]!.AsArray().Single() is JsonObject { } stdio && stdio["command"]!.GetValue<string>() == "/app/tereditor" && stdio["type"] is null
            && stdio["args"]!.AsArray().Single()!.GetValue<string>() == AcpMcpBridge.Argument && stdio["env"]!.AsArray().Single() is JsonObject { } entry
            && entry["name"]!.GetValue<string>() == AcpMcpBridge.UrlVariable && entry["value"]!.GetValue<string>() == "http://127.0.0.1:1/mcp/token", "An agent without HTTP gets a stdio server that runs the bridge with the address in its environment.");
        Require(bridged.Support(new AcpAgentInfo(1, false, false, false, false, [], null, null, false, new JsonObject())) == "tools", "Through the bridge every agent gets the tools.");
        await Bridge();

        var text = AcpSystemPrompt.Compose(["Use set_title."], ["## Section"]);
        Require(text.StartsWith("# You are running inside tereditor", StringComparison.Ordinal) && text.Contains("- Use set_title.", StringComparison.Ordinal) && text.Contains("## Section", StringComparison.Ordinal), "The text names tereditor, then the tool list, then the sections.");

        Require(AcpEntryText.SupportLine("both").Contains("tools and instructions", StringComparison.Ordinal) && AcpEntryText.SupportLine("none").Contains("neither", StringComparison.Ordinal)
            && AcpEntryText.SupportLine("").Contains("first chat", StringComparison.Ordinal), "The settings line says what the agent gets, and that it is not known before the first chat.");
        var json = System.Text.Json.JsonSerializer.Serialize(new AcpAgentEntry("a", "A", "a") { TereditorSupport = "tools" }, AcpHostJson.Default.AcpAgentEntry);
        Require(System.Text.Json.JsonSerializer.Deserialize(json, AcpHostJson.Default.AcpAgentEntry)!.TereditorSupport == "tools", "The recorded support survives the host's saved state.");
    }

    private sealed class StubHandler(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<string> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            return answer(body);
        }
    }

    private static async Task<(string[] Lines, StubHandler Handler)> Relay(string input, Func<string, HttpResponseMessage> answer)
    {
        var handler = new StubHandler(answer);
        using var client = new HttpClient(handler);
        using var output = new MemoryStream();
        await AcpMcpBridge.RelayAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input)), output, new Uri("http://127.0.0.1:1/mcp/token"), client);
        return (System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries), handler);
    }

    private static HttpResponseMessage Json(string body, int status = 200) => new((System.Net.HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    // The stdio bridge: one JSON-RPC message per line in, one line out per request, nothing for a notification.
    private static async Task Bridge()
    {
        var (lines, handler) = await Relay("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""" + "\n", body => Json("""{"jsonrpc":"2.0","id":7,"result":{"tools":[]}}"""));
        Require(lines.Length == 1 && JsonNode.Parse(lines[0])!["id"]!.GetValue<int>() == 7 && handler.Bodies.Single().Contains("tools/list", StringComparison.Ordinal), "The bridge posts a request and writes its answer as one line.");

        (lines, handler) = await Relay("""{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n", _ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Accepted));
        Require(lines.Length == 0 && handler.Bodies.Count == 1, "A notification is posted and nothing is written back.");

        (lines, _) = await Relay("""{"jsonrpc":"2.0","id":"a","method":"tools/call"}""" + "\n" + """{"jsonrpc":"2.0","method":"x"}""" + "\n", _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        Require(lines.Length == 1 && JsonNode.Parse(lines[0]) is JsonObject { } failed && failed["id"]!.GetValue<string>() == "a" && failed["error"]!["message"]!.GetValue<string>().Contains("404", StringComparison.Ordinal), "An error status answers the request with an error for its id, and a notification with an error status gets nothing.");

        var large = new string('x', 2_000_000);
        (lines, _) = await Relay(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "echo", ["params"] = large }.ToJsonString() + "\n",
            body => Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = JsonNode.Parse(body)!["params"]!.GetValue<string>() }.ToJsonString()));
        Require(lines.Length == 1 && JsonNode.Parse(lines[0])!["result"]!.GetValue<string>().Length == large.Length, "A message of two million characters goes through whole.");

        (lines, handler) = await Relay("", _ => Json("{}"));
        Require(lines.Length == 0 && handler.Bodies.Count == 0, "When stdin is closed the bridge ends having sent nothing.");

        (lines, _) = await Relay("""{"jsonrpc":"2.0","id":1,"method":"a"}""" + "\n" + """{"jsonrpc":"2.0","id":2,"method":"b"}""" + "\n", body => Json(body.Replace("\"method\"", "\"result\"", StringComparison.Ordinal)));
        Require(lines.Length == 2 && lines.All(line => !line.Contains('\n')), "Several requests each get their own answer line.");
    }

    internal static void Logo()
    {
        var svg = System.Text.Encoding.UTF8.GetString(Tereditor.Plugins.Acp.UI.AcpGlyph.Svg);
        Require(svg.Contains("viewBox=\"0 -178 576 576\"", StringComparison.Ordinal) && svg.Contains("currentColor", StringComparison.Ordinal) && !svg.Contains("<script", StringComparison.OrdinalIgnoreCase) && !svg.Contains("href", StringComparison.OrdinalIgnoreCase), "The ACP logomark is a square, currentColor SVG with no script or reference.");
        using var stream = new MemoryStream(Tereditor.Plugins.Acp.UI.AcpGlyph.Svg);
        using var source = Avalonia.Svg.Skia.SvgSource.LoadFromStream(stream);
        Require(source.Picture is { CullRect: { Width: > 0, Height: > 0 } }, "The ACP logomark parses and draws a non-empty picture.");
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var asset = Path.Combine(directory.FullName, "src", "Tereditor.Plugins.Acp", "assets", "acp.svg");
            if (!File.Exists(asset)) continue;
            Require(File.ReadAllText(asset).Trim() == svg.Trim(), "The plugin's acp.svg is the same drawing as the built-in glyph.");
            break;
        }
        // Agent icons: the generic mark is the ACP brand mark (white on dark when colored); a registry icon is drawn so that colors are kept when colored and follow the text color when plain (pixels: --file-icons).
        UiChecks.EnsureHeadlessApp();
        const string fixture = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><rect width="16" height="16" fill="#FF0000"/></svg>""";
        Require(((Tereditor.Plugins.UI.Kit.SvgAsset)((Avalonia.Controls.ContentControl)Tereditor.Plugins.Acp.UI.AcpGlyph.Create(16)).Content!).Agent == "acp", "The generic ACP glyph is the ACP brand mark.");
        Require(((Tereditor.Plugins.UI.Kit.SvgAsset)((Avalonia.Controls.ContentControl)Tereditor.Plugins.Acp.UI.AcpGlyph.For(fixture, 14)).Content!).Agent == "acp-registry", "A registry agent's icon is drawn as a registry icon: its fills stay while Agent icons is Colored.");
    }

    internal static async Task Protocol()
    {
        // Framing and the session flow.
        var handler = new Recorder();
        await using var agent = new AcpFakeAgent();
        await using var client = new AcpClient(agent.ClientInput, agent.ClientOutput, handler);
        var info = await client.InitializeAsync("tereditor", "0.1", CancellationToken.None);
        Require(info is { ProtocolVersion: 1, LoadSession: true, Image: true, EmbeddedContext: true, Audio: false, Name: "Fake agent", Version: "1.0.0" }, "initialize reports the agent's version, capabilities and identity.");
        Require(info.AuthMethods.Single() is { Id: "login", Name: "Log in" }, "Authentication methods are listed, never asked for here.");
        Require(agent.ClientCapabilities!["fs"]!["readTextFile"]!.GetValue<bool>() && agent.ClientCapabilities["terminal"]!.GetValue<bool>(), "The client advertises the file and terminal methods it serves.");

        var session = await client.NewSessionAsync("/work", CancellationToken.None);
        var sessionId = session["sessionId"]!.GetValue<string>();
        Require(sessionId == "sess-1" && session["modes"]!["currentModeId"]!.GetValue<string>() == "ask", "session/new returns the id and the modes.");

        var stop = await client.PromptAsync(sessionId, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hello" }), CancellationToken.None);
        await Until(() => handler.Kinds().Length >= 6, "The streamed updates arrive.");
        Require(stop == "end_turn", "The turn ends with its stop reason.");
        Require(handler.Kinds().SequenceEqual(["agent_thought_chunk", "agent_message_chunk", "agent_message_chunk", "tool_call", "tool_call_update", "plan"]), "Updates arrive in the order the agent sent them.");

        // A message with a line break inside a string is still one frame.
        var multi = await client.PromptAsync(sessionId, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "line one\nline two" }), CancellationToken.None);
        await Until(() => handler.Kinds().Length >= 7, "The multi-line echo arrives.");
        Require(multi == "end_turn" && handler.Updates[^1].Update["content"]!["text"]!.GetValue<string>() == "echo line one\nline two", "A line break inside a string does not split the frame.");

        // Cancel: a notification that ends the pending prompt with `cancelled`.
        var waiting = client.PromptAsync(sessionId, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "wait" }), CancellationToken.None);
        await Until(() => handler.Kinds().Length >= 8, "The long turn starts.");
        await client.CancelAsync(sessionId);
        Require(await waiting == "cancelled", "session/cancel ends the turn with the canceled stop reason.");

        // A request the client does not serve is answered with method-not-found rather than hanging the agent.
        var loaded = await client.LoadSessionAsync("old", "/work", CancellationToken.None);
        Require(loaded is not null && handler.Updates.Any(update => update.Session == "old" && update.Update["sessionUpdate"]!.GetValue<string>() == "user_message_chunk"), "session/load replays the stored conversation as updates.");

        // The agent dies: pending requests fail instead of hanging.
        var hung = client.PromptAsync(sessionId, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "wait" }), CancellationToken.None);
        await Until(() => handler.Kinds().Count(kind => kind == "agent_message_chunk") >= 6, "The second long turn starts.");
        await agent.KillAsync();
        var failed = false;
        try { await hung; } catch (AcpClosedException) { failed = true; }
        Require(failed, "A pending request fails when the agent's output ends.");
        await client.Closed;

        // Version negotiation.
        await using var future = new AcpFakeAgent(protocolVersion: 2);
        await using var other = new AcpClient(future.ClientInput, future.ClientOutput, new Recorder());
        AcpVersionException? mismatch = null;
        try { await other.InitializeAsync("tereditor", "0.1", CancellationToken.None); } catch (AcpVersionException error) { mismatch = error; }
        Require(mismatch is { AgentVersion: 2 }, "An agent on another protocol version is refused by name.");
    }

    private sealed class FakeTransport(AcpFakeAgent agent) : IAcpTransport
    {
        public Stream FromAgent => agent.ClientInput;
        public Stream ToAgent => agent.ClientOutput;
        public string ErrorTail => "";
        public ValueTask DisposeAsync() => agent.DisposeAsync();
    }

    private static ChatItem[] Items(AcpChatSession session) => [.. session.Snapshot().OfType<ChatItemPush>().Select(push => push.Item)];

    internal static async Task Session()
    {
        var agents = new List<AcpFakeAgent>();
        Func<Task<IAcpTransport>> connect = () =>
        {
            var agent = new AcpFakeAgent();
            agents.Add(agent);
            return Task.FromResult<IAcpTransport>(new FakeTransport(agent));
        };
        await using var session = new AcpChatSession("ws", "chat1", "/work", connect, _ => { }, _ => { });
        Require(session.Begin() is { Status: ChatStatus.Starting, Cwd: "/work" }, "Begin reports a starting chat in its directory.");
        await session.StartAsync(null);
        Require(session.Header is { Status: ChatStatus.Idle, SessionId: "sess-1", PermissionMode: "ask", Title: "Fake agent" } && session.Header.PermissionModes.Select(mode => mode.Key).SequenceEqual(["ask", "code"]), "The session starts idle with the agent's modes and identity.");

        await session.SendAsync("hello", null);
        await Until(() => session.Header.Status == ChatStatus.Idle && Items(session).OfType<ChatAssistantItem>().Any(item => item.Id == "plan"), "A prompt streams a reply and the chat returns to idle.");
        var items = Items(session);
        Require(items.Select(item => item.GetType()).SequenceEqual([typeof(ChatUserItem), typeof(ChatThinkingItem), typeof(ChatAssistantItem), typeof(ChatToolItem), typeof(ChatAssistantItem)]), "A turn folds to the prompt, thought, reply, tool call and plan in order.");
        Require(items.OfType<ChatAssistantItem>().First() is { Text: "Hi there.", Streaming: false }, "Message chunks meet in one finished reply.");
        Require(items.OfType<ChatToolItem>().Single() is { State: ChatToolState.Done, FilePath: "a.txt", Name: "Edit a.txt" } tool && tool.Output!.Contains("-old", StringComparison.Ordinal) && tool.Output.Contains("+new", StringComparison.Ordinal), "The tool card keeps its file and shows the diff.");
        Require(items.OfType<ChatAssistantItem>().Last().Text.Contains("[x] Step one", StringComparison.Ordinal), "The plan shows its entries and their status.");

        var delayed = new TaskCompletionSource<IAcpTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedAgent = new AcpFakeAgent();
        await using var starting = new AcpChatSession("ws", "chat-starting", "/work", _ => delayed.Task, _ => { }, _ => { });
        starting.Begin();
        var opening = starting.StartAsync(null);
        await starting.SendAsync("hello", null);
        await starting.SendAsync("hello", null);
        Require(starting.Header is { Status: ChatStatus.Starting, CanSendQueuedNow: true } && Items(starting).OfType<ChatUserItem>().Count(item => item is { Queued: true, Text: "hello" }) == 2, "Messages sent during a slow start are accepted and held in order.");
        delayed.SetResult(new FakeTransport(delayedAgent));
        await opening;
        await Until(() => starting.Header.Status == ChatStatus.Idle && Items(starting).OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 2, "Messages queued during startup are sent in order after the session opens.");

        await starting.SendAsync("wait", null);
        await Until(() => Items(starting).OfType<ChatAssistantItem>().Any(item => item.Text == "working"), "A long turn starts.");
        await starting.SendAsync("hello", null);
        await starting.SendAsync("hello second", null);
        var queued = Items(starting).OfType<ChatUserItem>().Where(item => item.Queued).ToArray();
        starting.EditQueued(queued[0].Id, "hello edited");
        starting.Dequeue(queued[1].Id);
        Require(Items(starting).OfType<ChatUserItem>().Single(item => item.Id == queued[0].Id) is { Queued: true, Text: "hello edited" } && Items(starting).All(item => item.Id != queued[1].Id), "A busy chat lets the user edit and remove queued messages.");
        await starting.InterruptAsync();
        await Until(() => starting.Header.Status == ChatStatus.Idle && Items(starting).OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 3, "The queued message runs after the active turn ends.");

        await starting.SendAsync("wait", null);
        await Until(() => Items(starting).OfType<ChatAssistantItem>().Count(item => item.Text == "working") == 2, "Another long turn starts.");
        await starting.SendAsync("read missing.txt", null);
        await starting.SendAsync("hello now", null);
        var now = Items(starting).OfType<ChatUserItem>().Single(item => item.Queued && item.Text == "hello now");
        await starting.SendQueuedNowAsync(now.Id);
        await Until(() => starting.Header.Status == ChatStatus.Idle && Items(starting).OfType<ChatAssistantItem>().Any(item => item.Text.StartsWith("error ", StringComparison.Ordinal)) && Items(starting).OfType<ChatAssistantItem>().Count(item => item.Text == "Hi there.") == 4, "Send now interrupts the active turn and runs the chosen queued message before the others.");

        await session.SendAsync("ask", null);
        await Until(() => session.Header.Status == ChatStatus.AwaitingPermission, "A permission request waits for the user.");
        var request = Items(session).OfType<ChatPermissionItem>().Single();
        Require(request is { Decision: ChatPermissionDecision.Pending, AlwaysLabel: "Always allow", Title: "Run rm" }, "The request is shown with the agent's own title and its always option.");
        session.Answer(request.RequestId, true, remember: false);
        await Until(() => session.Header.Status == ChatStatus.Idle && Items(session).OfType<ChatAssistantItem>().Any(item => item.Text == "outcome once"), "Allow once answers with the allow_once option.");
        Require(Items(session).OfType<ChatPermissionItem>().Single().Decision == ChatPermissionDecision.Allowed, "The card records the decision.");

        await session.SendAsync("ask", null);
        await Until(() => session.Header.Status == ChatStatus.AwaitingPermission, "A second request waits.");
        session.Answer(Items(session).OfType<ChatPermissionItem>().Last().RequestId, false, false);
        await Until(() => Items(session).OfType<ChatAssistantItem>().Any(item => item.Text == "outcome no"), "A rejection answers with the reject option.");
        await Until(() => session.Header.Status == ChatStatus.Idle, "The chat is idle after the rejection.");

        await session.SendAsync("ask", null);
        await Until(() => session.Header.Status == ChatStatus.AwaitingPermission, "A third request waits.");
        await session.InterruptAsync();
        await Until(() => Items(session).OfType<ChatAssistantItem>().Any(item => item.Text == "outcome cancelled"), "Canceling answers a waiting permission as canceled.");
        await Until(() => session.Header.Status == ChatStatus.Idle, "The chat is idle after canceling a request.");

        await session.SendAsync("wait", null);
        await Until(() => Items(session).OfType<ChatAssistantItem>().Any(item => item.Text == "working"), "A long turn starts.");
        await session.InterruptAsync();
        await Until(() => session.Header.Status == ChatStatus.Idle && Items(session).OfType<ChatNoticeItem>().Any(n => n.Category == ChatNoticeKinds.Interrupt), "Interrupt ends the turn with an interrupt marker.");

        // The agent echoing the user's own stop ("The request was cancelled by the client.", as a message or as an error) adds nothing to "Interrupted"; its real words and real errors stay.
        foreach (var script in new[] { "wait-say", "wait-error" })
        {
            var before = Items(session).Count();
            await session.SendAsync(script, null);
            await Until(() => Items(session).Skip(before).OfType<ChatAssistantItem>().Any(item => item.Text == "holding"), "The " + script + " turn starts.");
            await session.InterruptAsync();
            await Until(() => session.Header.Status == ChatStatus.Idle && Items(session).Skip(before).OfType<ChatNoticeItem>().Any(n => n.Category == ChatNoticeKinds.Interrupt), script + ": Interrupt ends the turn.");
            Require(!Items(session).Skip(before).Any(item => item is ChatAssistantItem assistant && assistant.Text.Contains("by the client", StringComparison.Ordinal) || item is ChatNoticeItem notice && notice.Text.Contains("by the client", StringComparison.Ordinal)),
                script + ": the echo of the user's stop is not shown next to \"Interrupted\".");
        }
        // Only this turn's "holding" counts: the turns above left theirs, and a stop sent before the agent has the message is a different case.
        var beforeReal = Items(session).Count();
        await session.SendAsync("wait-real", null);
        await Until(() => Items(session).Skip(beforeReal).OfType<ChatAssistantItem>().Any(item => item.Text == "holding"), "The real-words turn starts.");
        await session.InterruptAsync();
        await Until(() => Items(session).OfType<ChatAssistantItem>().Any(item => item.Text.Contains("Stopped before I edited a.txt.", StringComparison.Ordinal)), "The agent's real words after a stop stay.");
        await Until(() => session.Header.Status == ChatStatus.Idle, "The chat is idle again.");
        Require(AcpFolder.IsCancelEcho("The request was cancel" + "led by the client.") && AcpFolder.IsCancelEcho("Request canceled.") && !AcpFolder.IsCancelEcho("I cancel" + "led the request for a.txt and removed it.") && !AcpFolder.IsCancelEcho("Connection reset"), "Only a bare statement that the request was canceled counts as the echo.");

        // A message sent with Now while a turn runs stops that turn and runs first; messages queued earlier stay queued behind it, in order, and "Interrupted" shows once.
        {
            var before = Items(session).Count();
            await session.SendAsync("wait-say", null);
            await Until(() => Items(session).Skip(before).OfType<ChatAssistantItem>().Any(item => item.Text == "holding"), "A turn runs before the send-now check.");
            await session.SendAsync("queued one", null);
            await session.SendAsync("queued two", null);
            await session.SendAsync("press now", null, now: true);
            await Until(() => session.Header.Status == ChatStatus.Idle && Items(session).Skip(before).OfType<ChatAssistantItem>().Any(item => item.Text.Contains("echo queued two", StringComparison.Ordinal)), "The queued messages run after the immediate one.");
            var after = Items(session).Skip(before).ToList();
            Require(after.OfType<ChatUserItem>().Select(user => user.Text).SequenceEqual(["wait-say", "press now", "queued one", "queued two"]) && after.OfType<ChatUserItem>().All(user => !user.Queued),
                "A message sent now runs before the queued ones, which keep their order: " + string.Join(" | ", after.OfType<ChatUserItem>().Select(user => user.Text + (user.Queued ? "(q)" : ""))));
            Require(after.OfType<ChatNoticeItem>().Count(notice => notice.Category == ChatNoticeKinds.Interrupt) == 1 && !after.OfType<ChatNoticeItem>().Any(notice => notice.Category == ChatNoticeKinds.Failure), "The stopped turn shows one Interrupted and no error.");
        }

        // The agent crashes mid-turn: the chat shows it exited, and a new session starts a fresh agent.
        await session.SendAsync("wait", null);
        await Until(() => Items(session).OfType<ChatAssistantItem>().Count(item => item.Text == "working") == 2, "The second long turn starts.");
        await agents[0].KillAsync();
        await Until(() => session.Header.Status == ChatStatus.Exited, "An agent that ends shows the chat as exited.");
        Require(Items(session).OfType<ChatNoticeItem>().Any(n => n.Category == ChatNoticeKinds.Failure), "The exit is explained in a failure notice.");
        Require(!session.Active, "An exited session is not active, so opening the chat again restarts it.");
        await using var restarted = new AcpChatSession("ws", "chat1", "/work", connect, _ => { }, _ => { });
        restarted.Begin();
        await restarted.StartAsync("old-session");
        Require(restarted.Header.Status == ChatStatus.Idle && restarted.SessionId == "old-session" && Items(restarted).OfType<ChatUserItem>().Single().Text == "earlier question" && Items(restarted).OfType<ChatAssistantItem>().Single().Text == "earlier answer", "A restart resumes the stored session through session/load and shows the replayed conversation.");

        // An agent without loadSession starts a new session instead.
        await using var plain = new AcpChatSession("ws", "chat2", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(new AcpFakeAgent(loadSession: false))), _ => { }, _ => { });
        plain.Begin();
        await plain.StartAsync("old-session");
        Require(plain.SessionId == "sess-1", "Resume falls back to a new session when the agent cannot load one.");

        // An agent on another protocol version fails the chat with its reason.
        await using var future = new AcpChatSession("ws", "chat3", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(new AcpFakeAgent(protocolVersion: 2))), _ => { }, _ => { });
        future.Begin();
        await future.StartAsync(null);
        Require(future.Header is { Status: ChatStatus.Failed, Error: { } reason } && reason.Contains("version 2", StringComparison.Ordinal), "A protocol mismatch fails the chat and says which version the agent speaks.");
    }

    // The updates of every kind fold into the chat: commands lose a leading slash, a subagent's traffic hangs from its Task call, and a cancelled turn leaves no call running.
    internal static void Folding()
    {
        var folder = new AcpFolder();
        static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;
        folder.Apply(Json("""{"sessionUpdate":"available_commands_update","availableCommands":[{"name":"/web","description":"Search","input":{"hint":"query"}},{"name":"test","description":"Run tests"},{"name":""}]}"""));
        Require(folder.Header.Commands.Count == 2 && folder.Header.Commands[0] is { Name: "web", ArgumentHint: "query", Description: "Search" } && folder.Header.Commands[1].Name == "test", "Commands list by name with the hint and description, the slash is not part of the name.");
        folder.Apply(Json("""{"sessionUpdate":"available_commands_update","availableCommands":[{"name":"plan"}]}"""));
        Require(folder.Header.Commands.Count == 1 && folder.Header.Commands[0].Name == "plan", "A new list replaces the old one.");

        folder.Apply(Json("""{"sessionUpdate":"tool_call","toolCallId":"c1","title":"Investigate tests","kind":"other","status":"in_progress","rawInput":{"description":"Investigate tests","prompt":"Find why"},"_meta":{"claudeCode":{"toolName":"Task"}}}"""));
        folder.Apply(Json("""{"sessionUpdate":"tool_call","toolCallId":"c2","title":"Read a.txt","kind":"read","status":"in_progress","_meta":{"claudeCode":{"toolName":"Read","parentToolUseId":"c1"}}}"""));
        folder.Apply(Json("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Looking"},"_meta":{"claudeCode":{"parentToolUseId":"c1"}}}"""));
        folder.Apply(Json("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Main"}}"""));
        folder.Apply(Json("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":" words"}}"""));
        folder.Apply(Json("""{"sessionUpdate":"plan","entries":[{"content":"Check","status":"pending","priority":"high"}],"_meta":{"claudeCode":{"parentToolUseId":"c1"}}}"""));
        folder.Apply(Json("""{"sessionUpdate":"plan","entries":[{"content":"Main","status":"pending","priority":"high"}]}"""));
        var task = folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "tc1");
        Require(task is { Name: "Task", Summary: "Investigate tests", ParentId: null, State: ChatToolState.Running }, "A Task call keeps the Task name, takes its title as the summary and is no child.");
        Require(folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "tc2").ParentId == "tc1", "A call stamped with a parent hangs from the Task call.");
        Require(folder.Items.OfType<ChatAssistantItem>().Where(item => item.ParentId == "tc1").Select(item => item.Text).Count() == 2 && folder.Items.OfType<ChatAssistantItem>().Any(item => item.Id == "plan:tc1" && item.ParentId == "tc1"), "A subagent's message and checklist are its own items.");
        Require(folder.Items.OfType<ChatAssistantItem>().Single(item => item.Id.StartsWith('a') && item.ParentId is null).Text == "Main words", "The parent's chunks join into one message.");
        Require(folder.Items.OfType<ChatAssistantItem>().Single(item => item.Id == "plan").Text.Contains("Main", StringComparison.Ordinal), "A subagent's plan does not replace the parent's.");
        folder.Apply(Json("""{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"Report"}}]}"""));
        task = folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "tc1");
        Require(task is { Name: "Task", State: ChatToolState.Done, Output: "Report" }, "An update without a title keeps the Task name; its result is the output.");
        folder.SettleOpenTools();
        Require(folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "tc2").State == ChatToolState.Failed && folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "tc1").State == ChatToolState.Done, "A turn that ends leaves no call running and keeps the finished ones.");

        folder.Apply(Json("""{"sessionUpdate":"usage_update","used":53000,"size":200000.0,"cost":{"amount":0.5,"currency":"USD"}}"""));
        Require(folder.Header.Usage is { ContextTokens: 53000, ContextWindow: 200000, CostUsd: 0.5 }, "Usage reads integers and fractions.");
        Require(!folder.Apply(Json("""{"sessionUpdate":"something_new"}""")), "An unknown kind is reported as not folded and costs nothing.");
        Titles();
    }

    // A title that carries an argument as a JSON literal reads as plain text; commands, paths and patterns keep their quotes and backslashes.
    private static void Titles()
    {
        var folder = new AcpFolder();
        var calls = 0;
        ChatToolItem Call(string title, string kind, object? rawInput = null)
        {
            var update = new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "n" + ++calls, ["title"] = title, ["kind"] = kind };
            if (rawInput is JsonObject input) update["rawInput"] = input;
            folder.Apply(update);
            return folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "tn" + calls);
        }
        const string query = "\"human-timeline anchoring\" OR \"tool-call rounds\" SKILL.md github";
        var encoded = JsonValue.Create(query).ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Require(encoded.Contains("\\\"", StringComparison.Ordinal) && Call(encoded + " on Web", "search").Name == query + " on Web", "A title that starts with an encoded query shows the query.");
        Require(Call(JsonValue.Create(query).ToJsonString() + " on Web", "fetch").Name == query + " on Web", "Unicode escapes for quotes decode too.");
        Require(Call("Search " + encoded, "search", new JsonObject { ["query"] = query }).Name == "Search " + query, "A literal anywhere decodes when the input holds its text.");
        Require(Call("Find \"\\\\d+\\\\.cs\"", "search", new JsonObject { ["args"] = new JsonArray("\\d+\\.cs") }).Name == "Find \\d+\\.cs", "An encoded pattern keeps its own backslashes.");
        foreach (var (title, kind) in new[]
        {
            ("Read C:\\Users\\me\\new\\table.txt", "read"),
            ("\"C:\\temp\\new.txt\"", "read"),
            ("\"C:\\\\Program Files\\\\x\" on disk", "other"),
            ("grep \"\\bfoo\\b\" src", "search"),
            ("\"\\bfoo\\b\"", "search"),
            ("\"say \\\"hi\\\"\" | tee log", "execute"),
            ("echo \"say \\\"hi\\\"\"", "execute"),
            ("Replace \"a \\\"b\\\"\"", "edit"),
            ("\"a \\\"b\\\"", "other"),
            ("\"foo bar\" on Web", "search")
        })
            Require(Call(title, kind, new JsonObject { ["command"] = title }).Name == title, "A title that is not shown to be JSON stays as sent: " + title);
        Require(Call(encoded, "execute", new JsonObject { ["command"] = query }).Name == query, "A command title that is its own input, encoded, shows the command.");

        // The input, and an update without a title, may come later.
        Call("Search " + encoded, "search");
        var later = "n" + calls;
        folder.Apply(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = later, ["rawInput"] = new JsonObject { ["query"] = query } });
        folder.Apply(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = later, ["status"] = "completed" });
        Require(folder.Items.OfType<ChatToolItem>().Single(tool => tool.Id == "t" + later).Name == "Search " + query, "A later input decodes the title, and it stays decoded.");

        var card = folder.AddPermission("perm1", new JsonObject { ["toolCallId"] = later, ["title"] = "Search " + encoded }, []);
        Require(card.ToolName == "Search " + query && card.Title == card.ToolName && card.Prompt == $"Allow \"Search {query}\"?", "The permission card shows the same plain title, proven by the call's input.");
    }

    // What the agent receives for the editor's selection, a preview's selection, picked files and folders, images and the editor's context.
    internal static async Task Prompts(string root)
    {
        var workspace = Path.Combine(root, "workspace");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        Directory.CreateDirectory(Path.Combine(workspace, "docs"));
        Directory.CreateDirectory(Path.Combine(workspace, "secrets"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(workspace, "src", "a.txt"), "one\ntwo\nthree\nfour");
        File.WriteAllText(Path.Combine(workspace, "docs", "readme.md"), "# Title\n\nSome *rendered* text.");
        File.WriteAllText(Path.Combine(workspace, "big.log"), new string('x', 300_000));
        File.WriteAllText(Path.Combine(workspace, "secrets", "key.txt"), "hunter2");
        File.WriteAllText(Path.Combine(workspace, ".gitignore"), "secrets/\n");
        File.WriteAllText(Path.Combine(outside, "other.txt"), "elsewhere");
        using (var init = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", ["init", "-q", workspace]) { RedirectStandardError = true, UseShellExecute = false })!) await init.WaitForExitAsync();
        string Full(string relative) => Path.Combine(workspace, relative);
        string Uri(string path) => new Uri(path).AbsoluteUri;

        async Task<(JsonArray Prompt, ChatNoticeItem[] Notices, ChatUserItem User)> Send(AcpFakeAgent agent, string text, params ChatAttachment[] attachments)
        {
            await using var session = new AcpChatSession("ws", "prompts", workspace, () => Task.FromResult<IAcpTransport>(new FakeTransport(agent)), _ => { }, _ => { });
            session.Begin();
            await session.StartAsync(null);
            await session.SendAsync(text, attachments);
            await Until(() => session.Header.Status == ChatStatus.Idle && agent.Last.ContainsKey("session/prompt"), "The prompt reaches the agent and the turn ends.");
            var items = Items(session);
            JsonArray prompt;
            lock (agent.Last) prompt = (JsonArray)agent.Last["session/prompt"]!["prompt"]!;
            return (prompt, [.. items.OfType<ChatNoticeItem>()], items.OfType<ChatUserItem>().Single());
        }
        string Types(JsonArray prompt) => string.Join(",", prompt.Select(block => block!["type"]!.GetValue<string>()));
        var selection = new ChatAttachment("a.txt:2-3", "src/a.txt") { Kind = "selection", StartLine = 2, EndLine = 3 };

        // A selection in an editor is embedded text with its range in the label, when the agent takes embedded context.
        var (prompt, notices, user) = await Send(new AcpFakeAgent(), "explain", selection);
        Require(Types(prompt) == "text,resource" && prompt[0]!["text"]!.GetValue<string>() == "explain", "A selection follows the text as one embedded resource.");
        var resource = prompt[1]!["resource"]!;
        Require(resource["uri"]!.GetValue<string>() == Uri(Full("src/a.txt")) && resource["text"]!.GetValue<string>() == "src/a.txt:2-3\ntwo\nthree" && notices.Length == 0, $"The resource names the file by its host path and the range, and holds exactly those lines ({resource}).");
        Require(prompt[1]!["_meta"]!["tereditor"]!["startLine"]!.GetValue<int>() == 2 && prompt[1]!["_meta"]!["tereditor"]!["endLine"]!.GetValue<int>() == 3, "The range also rides in _meta.");
        Require(user.Attachments is [{ Name: "a.txt:2-3" }], "The sent message keeps the chip, so the bubble shows it.");

        // Without embedded context the selection is a link and the lines are a fenced block in the text: nothing is dropped.
        (prompt, _, _) = await Send(new AcpFakeAgent { EmbeddedContext = false }, "explain", selection);
        Require(Types(prompt) == "text,resource_link,text" && prompt[1]!["uri"]!.GetValue<string>() == Uri(Full("src/a.txt")) && prompt[1]!["name"]!.GetValue<string>() == "src/a.txt:2-3" && prompt[2]!["text"]!.GetValue<string>() == "src/a.txt:2-3\n```\ntwo\nthree\n```", $"Without embedded context the selection is a link plus a fenced block ({prompt}).");

        // Text selected in a rendered preview has no source lines: its text goes with the file.
        var quoted = new ChatAttachment("readme.md (selected text)", "docs/readme.md") { Kind = "selection", Quote = "Some rendered text." };
        (prompt, _, _) = await Send(new AcpFakeAgent(), "what is this", quoted);
        Require(Types(prompt) == "text,resource" && prompt[1]!["resource"]!["text"]!.GetValue<string>() == "docs/readme.md (selected text)\nSome rendered text." && prompt[1]!["resource"]!["uri"]!.GetValue<string>() == Uri(Full("docs/readme.md")), "A preview selection is the selected text under the source file.");
        (prompt, _, _) = await Send(new AcpFakeAgent { EmbeddedContext = false }, "what is this", quoted);
        Require(Types(prompt) == "text,resource_link,text" && prompt[2]!["text"]!.GetValue<string>().Contains("Some rendered text.", StringComparison.Ordinal), "A preview selection reaches an agent without embedded context as a fenced block.");

        // A picked file and a picked folder are links to their host paths; a large file is linked with its size, never embedded.
        (prompt, _, _) = await Send(new AcpFakeAgent(), "look", new ChatAttachment("a.txt", Full("src/a.txt")), new ChatAttachment("docs", Full("docs")), new ChatAttachment("big.log", Full("big.log")));
        Require(Types(prompt) == "text,resource_link,resource_link,resource_link", "Files and folders are resource links.");
        Require(prompt[1]!["uri"]!.GetValue<string>() == Uri(Full("src/a.txt")) && prompt[1]!["name"]!.GetValue<string>() == "a.txt", "A file link carries its URI and name.");
        Require(prompt[2]!["uri"]!.GetValue<string>() == Uri(Full("docs")) + "/" && prompt[2]!["name"]!.GetValue<string>() == "docs/", $"A folder link ends with a slash ({prompt[2]}).");
        Require(prompt[3]!["size"]!.GetValue<long>() == 300_000, "A large file is linked with its size.");

        // A typed @path is sent the way the agent takes it. With embedded context a small text file is embedded and a range is an excerpt;
        // a path outside the workspace is accepted too; "~" is the host's home and a path with spaces works in quotes.
        var spaced = Path.Combine(outside, "My Docs");
        Directory.CreateDirectory(spaced);
        File.WriteAllText(Path.Combine(spaced, "note one.txt"), "spaced");
        (prompt, notices, _) = await Send(new AcpFakeAgent(), $"see @src/a.txt and @src/a.txt#L1-2 and @\"{Path.Combine(outside, "other.txt")}\" and @\"{Path.Combine(spaced, "note one.txt")}\" and @docs/ now");
        Require(Types(prompt) == "text,resource,resource,resource,resource,resource_link" && prompt[1]!["resource"]!["text"]!.GetValue<string>() == "one\ntwo\nthree\nfour" && prompt[2]!["resource"]!["text"]!.GetValue<string>() == "src/a.txt:1-2\none\ntwo"
            && prompt[3]!["resource"]!["text"]!.GetValue<string>() == "elsewhere" && prompt[4]!["resource"]!["text"]!.GetValue<string>() == "spaced" && prompt[5]!["name"]!.GetValue<string>() == "docs/" && notices.Length == 0, $"Mentions are embedded text, an excerpt, a file outside the workspace, a file with spaces and a folder link ({prompt}; {string.Join(" | ", notices.Select(n => n.Text))}).");
        (prompt, notices, _) = await Send(new AcpFakeAgent { EmbeddedContext = false }, $"see @src/a.txt and @\"{Path.Combine(outside, "other.txt")}\" and @./nothing-here");
        Require(Types(prompt) == "text,resource_link,resource_link" && prompt[2]!["uri"]!.GetValue<string>() == Uri(Path.Combine(outside, "other.txt")) && notices.Count(n => n.Text.Contains("outside the workspace", StringComparison.Ordinal)) == 1
            && notices.Count(n => n.Text.Contains("was not found", StringComparison.Ordinal)) == 1, $"Without embedded context mentions are links, a path outside the workspace is flagged and a missing explicit path is said so ({prompt}; {string.Join(" | ", notices.Select(n => n.Text))}).");
        var realHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", outside);
            (prompt, _, _) = await Send(new AcpFakeAgent(), "see @~/other.txt");
            Require(Types(prompt) == "text,resource" && prompt[1]!["resource"]!["text"]!.GetValue<string>() == "elsewhere", $"~ is the host's home ({prompt}).");
        }
        finally { Environment.SetEnvironmentVariable("HOME", realHome); }

        // A file picked on the UI's machine that the host does not have (a remote host) is not sent as a link to nothing, and the chat says so.
        (prompt, notices, _) = await Send(new AcpFakeAgent(), "look", new ChatAttachment("far.txt", "/Users/someone/far.txt"));
        Require(Types(prompt) == "text" && notices.Single().Text == "far.txt was not sent: the machine that runs the agent has no file at that path.", $"A path the host lacks is explained ({string.Join(" | ", notices.Select(n => n.Text))}).");

        // An image goes inline only when the agent takes images; otherwise a file is linked and a paste is reported, and the prompt still goes.
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
        var picked = new ChatAttachment("p.png", Full("p.png")) { Kind = "image", Data = png, MediaType = "image/png" };
        var pasted = new ChatAttachment("pasted-1.png", "") { Kind = "image", Data = png, MediaType = "image/png" };
        File.WriteAllBytes(Full("p.png"), png);
        (prompt, notices, _) = await Send(new AcpFakeAgent(), "see", picked, pasted);
        Require(Types(prompt) == "text,image,image" && prompt[1]!["mimeType"]!.GetValue<string>() == "image/png" && prompt[1]!["data"]!.GetValue<string>() == Convert.ToBase64String(png) && notices.Length == 0, "Images are inline blocks for an agent that takes them.");
        (prompt, notices, _) = await Send(new AcpFakeAgent { Image = false }, "see", picked, pasted);
        Require(Types(prompt) == "text,resource_link" && prompt[1]!["uri"]!.GetValue<string>() == Uri(Full("p.png")), "Without image support a picked image is linked.");
        Require(notices.Length == 2 && notices[0].Level == ChatNoticeLevel.Warning && notices[0].Text.Contains("p.png", StringComparison.Ordinal) && notices[1].Text.Contains("pasted-1.png was not sent", StringComparison.Ordinal), $"Each image the agent cannot take is explained in the chat ({string.Join(" | ", notices.Select(n => n.Text))}).");

        // A selection larger than the cap is a link with its range and a note, not a silent cut.
        File.WriteAllText(Full("lines.txt"), string.Join('\n', Enumerable.Repeat(new string('y', 99), 2000)));
        (prompt, notices, _) = await Send(new AcpFakeAgent(), "big", new ChatAttachment("lines.txt:1-2000", "lines.txt") { Kind = "selection", StartLine = 1, EndLine = 2000 });
        Require(Types(prompt) == "text,resource_link" && prompt[1]!["name"]!.GetValue<string>() == "lines.txt:1-2000" && notices.Single().Text.Contains("too large", StringComparison.Ordinal), "A selection over the cap is linked with its range and the user is told.");

        // The editor's own context: the open file is a link; a file outside the workspace or one the project ignores is left out and said so.
        (prompt, notices, _) = await Send(new AcpFakeAgent(), "go", new ChatAttachment("a.txt", "src/a.txt") { Kind = "file" });
        Require(Types(prompt) == "text,resource_link" && prompt[1]!["uri"]!.GetValue<string>() == Uri(Full("src/a.txt")) && notices.Length == 0, "The open file is a link.");
        (prompt, notices, _) = await Send(new AcpFakeAgent(), "go", new ChatAttachment("other.txt", Path.Combine(outside, "other.txt")) { Kind = "file" }, new ChatAttachment("other.txt:1-1", Path.Combine(outside, "other.txt")) { Kind = "selection", StartLine = 1, EndLine = 1 });
        Require(Types(prompt) == "text" && notices.Length == 2 && notices.All(n => n.Text.Contains("outside the workspace", StringComparison.Ordinal)), "Editor context outside the workspace is not attached without a pick.");
        (prompt, notices, _) = await Send(new AcpFakeAgent(), "go", new ChatAttachment("key.txt", Full("secrets/key.txt")) { Kind = "file" });
        Require(Types(prompt) == "text" && notices.Single().Text.Contains("ignores", StringComparison.Ordinal), "A file the project ignores is not attached as editor context.");
        (prompt, _, _) = await Send(new AcpFakeAgent(), "go", new ChatAttachment("other.txt", Path.Combine(outside, "other.txt")), new ChatAttachment("key.txt", Full("secrets/key.txt")));
        Require(Types(prompt) == "text,resource_link,resource_link", "A file the user picks is attached even outside the workspace or under an ignore rule.");
    }

    private static async Task<(AcpChatSession Session, AcpFakeAgent Agent)> Started(AcpOffer offer)
    {
        var agent = new AcpFakeAgent(offer: offer);
        var session = new AcpChatSession("ws", "chat-" + offer, "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(agent)), _ => { }, _ => { });
        session.Begin();
        await session.StartAsync(null);
        return (session, agent);
    }

    // What the agent offers is what the header lists, set through the request that matches how it offered it, and kept in step with its own updates.
    internal static async Task Pickers()
    {
        // Only configOptions: grouped models, a mode, a thought level and a switch. set_mode does not exist, so the mode goes through set_config_option.
        var (config, configAgent) = await Started(AcpOffer.ConfigOptions);
        await using (config)
        {
            var header = config.Header;
            Require(header.Models.Select(model => model.Id).SequenceEqual(["m1", "m2"]) && header.Model == "m1" && header.Models[1] is { Label: "Max", Provider: "Smart", Description: "The best one" }, "Grouped model options are flattened into the model list with their group and description.");
            Require(header.PermissionModes.Select(mode => mode.Key).SequenceEqual(["auto", "review"]) && header.PermissionMode == "auto" && header.PermissionModes[0].Description == "Runs without asking", "A mode option fills the mode list with the agent's names and descriptions.");
            Require(header.Options.Select(option => option.Id).SequenceEqual(["thought", "verbose"]) && header.Options[0] is { Kind: "select", Category: "thought_level", Current: "high" } && header.Options[1] is { Kind: "boolean", Current: "false" }, "The other options are listed with their kind, category and value.");
            Require(configAgent.ClientCapabilities!["session"]!["configOptions"]!["boolean"] is JsonObject, "The client says it handles boolean options.");

            var after = await config.SetModeAsync("review");
            Require(after.PermissionMode == "review" && configAgent.Last["session/set_config_option"]!["configId"]!.GetValue<string>() == "mode" && configAgent.Last["session/set_config_option"]!["value"]!.GetValue<string>() == "review" && !configAgent.Last.ContainsKey("session/set_mode"), "A mode from config options is set with session/set_config_option, never session/set_mode.");
            await config.SetModelAsync("m2");
            Require(config.Header.Model == "m2" && configAgent.Last["session/set_config_option"]!["configId"]!.GetValue<string>() == "model" && !configAgent.Last.ContainsKey("session/set_model"), "A model from config options is set with session/set_config_option.");
            await config.SetOptionAsync("thought", "low");
            Require(config.Header.Options[0].Current == "low" && configAgent.Last["session/set_config_option"]!["configId"]!.GetValue<string>() == "thought", "A select option is set by its id and shows the value the agent answers with.");
            await config.SetOptionAsync("verbose", "true");
            Require(config.Header.Options[1].Current == "true" && configAgent.Last["session/set_config_option"]!["type"]!.GetValue<string>() == "boolean" && configAgent.Last["session/set_config_option"]!["value"]!.GetValue<bool>(), "A switch is set with a JSON boolean and type boolean.");
            await configAgent.ChangeOptionAsync("sess-1", "mode", "auto");
            await Until(() => config.Header.PermissionMode == "auto", "A config_option_update changes the shown mode.");
        }

        // Only modes: set_mode, and current_mode_update. No model, no option.
        var (modes, modesAgent) = await Started(AcpOffer.Modes);
        await using (modes)
        {
            Require(modes.Header.Models.Count == 0 && modes.Header.Model is null && modes.Header.Options.Count == 0, "An agent with only modes lists no model and no option.");
            await modes.SetModeAsync("code");
            Require(modes.Header.PermissionMode == "code" && modesAgent.Last["session/set_mode"]!["modeId"]!.GetValue<string>() == "code", "A mode from the modes list is set with session/set_mode.");
            await modesAgent.SetModeUpdateAsync("sess-1", "ask");
            await Until(() => modes.Header.PermissionMode == "ask", "A current_mode_update changes the shown mode.");
        }

        // Only models: set_model; no mode list.
        var (models, modelsAgent) = await Started(AcpOffer.Models);
        await using (models)
        {
            Require(models.Header.Models.Select(model => model.Label).SequenceEqual(["Mini", "Max"]) && models.Header.Model == "m1" && models.Header.PermissionModes.Count == 0, "An agent with only models lists them and no mode.");
            await models.SetModelAsync("m2");
            Require(models.Header.Model == "m2" && modelsAgent.Last["session/set_model"]!["modelId"]!.GetValue<string>() == "m2", "A model from the models list is set with session/set_model.");
        }

        // GitHub Copilot CLI 1.0.112, as it answered: URL-valued modes, a "permissions" select, no model of any kind, commands sent after the answer.
        const string Uri = "https://agentclientprotocol.com/protocol/session-modes";
        var (copilot, copilotAgent) = await Started(AcpOffer.Copilot);
        await using (copilot)
        {
            var header = copilot.Header;
            Require(copilot.Agent is { Name: "Copilot", Version: "1.0.112", AuthMethods.Count: 1 } && copilot.Agent.AuthMethods[0].Id == "copilot-login", "Copilot's initialize reads, though its sign-in method has no type.");
            Require(header.PermissionModes.Select(mode => mode.Label).SequenceEqual(["Agent", "Plan", "Autopilot"]) && header.PermissionMode == Uri + "#agent" && header.PermissionModes[1].Key == Uri + "#plan", "Copilot's modes show as Agent, Plan and Autopilot with Agent current.");
            Require(header.Models.Count == 0 && header.Model is null, "Copilot offers no model, so none is listed.");
            Require(header.Options.Count == 1 && header.Options[0] is { Id: "allow_all", Label: "Allow All", Category: "permissions", Current: "off" } && header.Options[0].Values.Select(value => value.Label).SequenceEqual(["On", "Off"]), "The permissions select is an option of its own, whatever its category: Allow All, Off.");
            await Until(() => copilot.Header.Commands.Count == 3, "The slash commands sent after the answer still arrive.");
            await copilot.SetModeAsync(Uri + "#plan");
            Require(copilotAgent.Last["session/set_config_option"]!["configId"]!.GetValue<string>() == "mode" && copilotAgent.Last["session/set_config_option"]!["value"]!.GetValue<string>() == Uri + "#plan" && !copilotAgent.Last.ContainsKey("session/set_mode") && copilot.Header.PermissionMode == Uri + "#plan", "Picking Plan sends set_config_option for mode with the whole URL.");
            await copilot.SetOptionAsync("allow_all", "on");
            Require(copilotAgent.Last["session/set_config_option"]!["configId"]!.GetValue<string>() == "allow_all" && copilotAgent.Last["session/set_config_option"]!["value"]!.GetValue<string>() == "on" && copilot.Header.Options[0].Current == "on", "Flipping Allow All sends configId allow_all with value on.");
            await copilotAgent.ChangeOptionAsync("sess-1", "allow_all", "off");
            await Until(() => copilot.Header.Options[0].Current == "off", "A config_option_update turns Allow All off again on the chip.");
            await copilotAgent.ChangeOptionAsync("sess-1", "mode", Uri + "#autopilot");
            await Until(() => copilot.Header.PermissionMode == Uri + "#autopilot", "A config_option_update moves the mode.");
        }

        var (nothing, _) = await Started(AcpOffer.Nothing);
        await using (nothing) Require(nothing.Header is { Models.Count: 0, PermissionModes.Count: 0, Options.Count: 0 }, "An agent that offers nothing gets nothing remembered for it.");
    }

    // A permission request shows what the agent said the call is, and its own answers go back by id.
    internal static async Task Approvals()
    {
        var (session, agent) = await Started(AcpOffer.Modes);
        await using (session)
        {
            await session.SendAsync("ask2", null);
            await Until(() => session.Header.Status == ChatStatus.AwaitingPermission, "The file request waits.");
            var request = Items(session).OfType<ChatPermissionItem>().Single();
            Require(request is { Title: "Create file", ToolKind: "edit", Prompt: "Allow \"Create file\"?" } && request.Locations.SequenceEqual(["/work/a.txt:3"]), "The request keeps the tool's title, kind and file with its line.");
            Require(request.Diffs.Single() is { Path: "/work/a.txt", OldText: null, NewText: "one\ntwo" }, "The request carries the diff of the file it would create.");
            Require(request.Options.Select(option => (option.Id, option.Label, option.Kind)).SequenceEqual([("once", "Yes, once", "allow_once"), ("always", "Yes, always", "allow_always"), ("no", "No", "reject_once"), ("never", "Never", "reject_always")]), "The request lists the agent's options in its order with its names and kinds.");
            Require(Tereditor.Plugins.Chat.UI.PermissionFacts.Of(request.Input).Select(fact => fact.Name + "=" + fact.Value).SequenceEqual(["Command=echo hi", "Path=/work/a.txt"]), "The raw input reads as a command line and a path.");
            session.AnswerOption(request.RequestId, "never");
            await Until(() => Items(session).OfType<ChatAssistantItem>().Any(item => item.Text == "outcome never"), "An answer by option id picks that option, even a reject_always the two-button answers never reach.");
            Require(Items(session).OfType<ChatPermissionItem>().Single().Decision == ChatPermissionDecision.Denied, "A reject kind settles the card as denied.");
            await Until(() => session.Header.Status == ChatStatus.Idle, "The turn ends.");
            await session.SendAsync("ask2", null);
            await Until(() => session.Header.Status == ChatStatus.AwaitingPermission, "A second file request waits.");
            var refused = false;
            try { session.AnswerOption(Items(session).OfType<ChatPermissionItem>().Last().RequestId, "made-up"); } catch (InvalidOperationException) { refused = true; }
            Require(refused, "An option id the agent did not offer is refused.");
            session.AnswerOption(Items(session).OfType<ChatPermissionItem>().Last().RequestId, "always");
            await Until(() => Items(session).OfType<ChatAssistantItem>().Any(item => item.Text == "outcome always"), "allow_always answers with its option.");
            // An agent that offers only lasting answers: Escape and a plain yes must not decide for good, so both answer as canceled.
            foreach (var allow in new[] { false, true })
            {
                await Until(() => session.Header.Status == ChatStatus.Idle, "The turn before ends.");
                var before = Items(session).OfType<ChatAssistantItem>().Count();
                await session.SendAsync("ask-always", null);
                await Until(() => session.Header.Status == ChatStatus.AwaitingPermission, "A request with only lasting answers waits.");
                session.Answer(Items(session).OfType<ChatPermissionItem>().Last().RequestId, allow, false);
                await Until(() => Items(session).OfType<ChatAssistantItem>().Count() > before, "The agent hears the answer.");
                Require(Items(session).OfType<ChatAssistantItem>().Last().Text == "outcome cancelled", $"allow={allow} without an option picked a lasting one: " + Items(session).OfType<ChatAssistantItem>().Last().Text);
            }
        }
        Require(Tereditor.Plugins.Chat.UI.PermissionFacts.Unified(null, "a\nb") == "+ a\n+ b" && Tereditor.Plugins.Chat.UI.PermissionFacts.Unified("a\nb\nc\nd", "a\nb\nX\nd") == "  a\n  b\n- c\n+ X\n  d", "A short diff shows only the changed lines and their neighbors.");
    }

    // The agent's file and terminal calls through a session whose workspace is a temporary directory: reads and writes stay inside it.
    internal static async Task ClientMethods(string root)
    {
        var workspace = Path.Combine(root, "workspace");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(workspace, "a.txt"), "one\ntwo\nthree");
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        var link = Path.Combine(workspace, "escape");
        if (!OperatingSystem.IsWindows() && !Directory.Exists(link)) Directory.CreateSymbolicLink(link, outside);

        var methods = new AcpClientMethods(workspace);
        await using var session = new AcpChatSession("ws", "chat1", workspace, () => Task.FromResult<IAcpTransport>(new FakeTransport(new AcpFakeAgent())), _ => { }, _ => { }, methods);
        session.Begin();
        await session.StartAsync(null);

        async Task<string> Ask(string prompt, string expected)
        {
            var before = Items(session).OfType<ChatAssistantItem>().Count();
            await session.SendAsync(prompt, null);
            await Until(() => session.Header.Status == ChatStatus.Idle && Items(session).OfType<ChatAssistantItem>().Count() > before, expected);
            return Items(session).OfType<ChatAssistantItem>().Last().Text;
        }

        Require(await Ask("read " + Path.Combine(workspace, "a.txt"), "The read answers.") == "content one\ntwo\nthree", "The agent reads a workspace file.");
        Require(await Ask("read a.txt", "The relative read answers.") == "content one\ntwo\nthree", "A relative path is taken against the workspace.");
        Require((await Ask("read " + Path.Combine(outside, "secret.txt"), "The outside read answers.")).StartsWith("error", StringComparison.Ordinal), "A file outside the workspace is refused.");
        Require((await Ask("read ../outside/secret.txt", "The dotdot read answers.")).Contains("outside the workspace", StringComparison.Ordinal), "A path that climbs out of the workspace is refused.");
        if (!OperatingSystem.IsWindows())
            Require((await Ask("read " + Path.Combine(link, "secret.txt"), "The link read answers.")).Contains("outside the workspace", StringComparison.Ordinal), "A symbolic link inside the workspace cannot lead out of it.");
        Require(await Ask("write " + Path.Combine(workspace, "new", "b.txt"), "The write answers.") == "written" && File.ReadAllText(Path.Combine(workspace, "new", "b.txt")) == "written", "The agent writes a file inside the workspace.");
        Require((await Ask("write " + Path.Combine(outside, "evil.txt"), "The outside write answers.")).StartsWith("error", StringComparison.Ordinal) && !File.Exists(Path.Combine(outside, "evil.txt")), "A write outside the workspace is refused and writes nothing.");
        if (!OperatingSystem.IsWindows())
            Require(await Ask("run", "The terminal answers.") == "exit 0 output hi", "A terminal runs the command and reports its exit and output.");

        var direct = new JsonObject { ["path"] = "a.txt", ["line"] = 2, ["limit"] = 1 };
        Require((await methods.HandleAsync("fs/read_text_file", direct, CancellationToken.None))!["content"]!.GetValue<string>() == "two", "line and limit select part of the file.");
        AcpException? refused = null;
        try { await methods.HandleAsync("terminal/create", new JsonObject { ["command"] = "echo", ["cwd"] = outside }, CancellationToken.None); } catch (AcpException error) { refused = error; }
        Require(refused is not null, "A terminal cannot start outside the workspace.");
        try { await methods.HandleAsync("session/unknown", new JsonObject(), CancellationToken.None); refused = null; } catch (AcpException error) { refused = error; }
        Require(refused is { Code: AcpException.MethodNotFound }, "An unknown client method is answered as not found.");

        // An unsaved editor buffer is what a read sees, with line and limit applied to it; other files come from disk.
        var edited = new AcpClientMethods(workspace, (path, _) => Task.FromResult<string?>(path == Path.GetFullPath(Path.Combine(workspace, "a.txt")) ? "x\ny\nz" : null));
        Require((await edited.HandleAsync("fs/read_text_file", new JsonObject { ["path"] = "a.txt" }, CancellationToken.None))!["content"]!.GetValue<string>() == "x\ny\nz", "A read returns the unsaved buffer instead of the disk text.");
        Require((await edited.HandleAsync("fs/read_text_file", new JsonObject { ["path"] = "a.txt", ["line"] = 2, ["limit"] = 1 }, CancellationToken.None))!["content"]!.GetValue<string>() == "y", "line and limit apply to the unsaved buffer.");
        Require((await edited.HandleAsync("fs/read_text_file", new JsonObject { ["path"] = "new/b.txt" }, CancellationToken.None))!["content"]!.GetValue<string>() == "written", "A file without an unsaved buffer is read from disk.");

        // Sensitive files: the sensitive-path list, and a write there needs the user's yes.
        Require(new[] { ".git/hooks/pre-commit", ".claude/settings.json", "pkg/.vscode/tasks.json", ".mcp.json", ".ZSHRC", ".config/fish/config.fish", ".tereditor\\workspace.toml" }.All(path => AcpSensitivePaths.Reason(path) is not null)
            && new[] { "src/a.cs", ".github/workflows/ci.yml", ".gitignore", "docs/hooks/readme.md" }.All(path => AcpSensitivePaths.Reason(path) is null), "Execution and approval files are on the sensitive list; ordinary files are not.");
        var asked = new List<string>();
        var answer = false;
        var guarded = new AcpClientMethods(workspace, null, (path, why, before, after, _) => { asked.Add(path + "|" + before + "|" + after); return Task.FromResult(answer); });
        async Task<AcpException?> Write(AcpClientMethods target, string path, string content, string? sessionId = null)
        {
            var parameters = new JsonObject { ["path"] = path, ["content"] = content };
            if (sessionId is not null) parameters["sessionId"] = sessionId;
            try { await target.HandleAsync("fs/write_text_file", parameters, CancellationToken.None); return null; } catch (AcpException error) { return error; }
        }
        Require(await Write(guarded, ".git/hooks/pre-commit", "#!/bin/sh") is { } denied && denied.Message.Contains("did not allow", StringComparison.Ordinal) && !File.Exists(Path.Combine(workspace, ".git", "hooks", "pre-commit")) && asked.Count == 1, "A denied write to a Git hook is refused with a clear error and writes nothing.");
        Require(await Write(new AcpClientMethods(workspace), ".mcp.json", "{}") is not null && !File.Exists(Path.Combine(workspace, ".mcp.json")), "Without a way to ask, a sensitive write is refused.");
        answer = true;
        Require(await Write(guarded, ".claude/settings.json", "{}") is null && File.ReadAllText(Path.Combine(workspace, ".claude", "settings.json")) == "{}", "An allowed write to a sensitive file goes through.");
        Require(await Write(guarded, "plain.txt", "p") is null && asked.Count == 2, "A write to an ordinary file does not ask.");
        Require(asked[0] == ".git/hooks/pre-commit||#!/bin/sh".Replace('/', Path.DirectorySeparatorChar), "The question carries the path, the old text (none for a new file) and the new text.");

        // The sessionId param picks that session's roots at the time of use.
        var sessions = new AcpClientMethods(workspace, null, null, id => id == "s1" ? [workspace] : id == "s2" ? [outside] : null);
        Require(await Write(sessions, "k.txt", "k", "s1") is null && File.Exists(Path.Combine(workspace, "k.txt")), "A known session writes inside its root.");
        Require(await Write(sessions, "k2.txt", "k", "s2") is null && File.Exists(Path.Combine(outside, "k2.txt")), "A session's own root is the one a relative path is taken against.");
        Require(await Write(sessions, Path.Combine(workspace, "k3.txt"), "k", "s2") is { } leaving && leaving.Message.Contains("outside", StringComparison.Ordinal), "A session cannot reach a root that is not its own.");
        Require(await Write(sessions, "k4.txt", "k", "nope") is { } unknown && unknown.Message.Contains("Unknown session", StringComparison.Ordinal), "An unknown session is refused.");

        async Task<string?> Terminal(string? sessionId, string? cwd = null)
        {
            var parameters = new JsonObject { ["command"] = "echo", ["args"] = new JsonArray("hi") };
            if (sessionId is not null) parameters["sessionId"] = sessionId;
            if (cwd is not null) parameters["cwd"] = cwd;
            try { await sessions.HandleAsync("terminal/create", parameters, CancellationToken.None); return null; } catch (AcpException error) { return error.Message; }
        }
        Require((await Terminal("nope"))?.Contains("Unknown session", StringComparison.Ordinal) == true, "A terminal of an unknown session is refused.");
        Require(await Terminal("s2", workspace) is { } stray && stray.Contains("outside", StringComparison.Ordinal), "A session's terminal cannot start in another session's folder.");
        if (!OperatingSystem.IsWindows()) Require(await Terminal("s2") is null && await Terminal("s2", outside) is null, "A known session starts a terminal inside its root.");

        // The question appears on the chat's permission card and the user's answer settles it.
        var card = session.AskAsync(".git/hooks/pre-commit", "Git hooks run commands on Git actions.", null, "#!/bin/sh", CancellationToken.None);
        await Until(() => Items(session).OfType<ChatPermissionItem>().Any(item => item.Decision == ChatPermissionDecision.Pending && item.Diffs.Count == 1), "The question is a permission card with the change as a diff.");
        session.Answer(Items(session).OfType<ChatPermissionItem>().Last().RequestId, false, false);
        Require(!await card, "Denying the card answers no.");
    }

    private static string FixtureText() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "acp-registry.json"));

    // The registry: the captured real JSON (trimmed), its cache with ETag revalidation and offline fallback, and the install confirmation.
    internal static async Task Registry(string root)
    {
        const string mac = "darwin-aarch64";
        Directory.CreateDirectory(root);
        var fixture = AcpRegistry.Parse(FixtureText()) ?? throw new InvalidOperationException("acp: The captured registry does not parse.");
        var view = AcpRegistry.View(fixture, "network", null, null, mac);
        Require(view.SchemaVersion == "1.0.0" && view.Agents.Select(agent => agent.Id).SequenceEqual(["codex-acp", "fast-agent", "goose", "claude-acp", "pi-acp"]), "The captured registry lists its agents by name.");
        var goose = view.Agents.Single(agent => agent.Id == "goose");
        Require(goose is { Kinds: ["binary"], Installable: true, Version: "1.57.0", License: "Apache-2.0" } && view.Agents.Single(agent => agent.Id == "pi-acp").Kinds.SequenceEqual(["npx"]) && view.Agents.Single(agent => agent.Id == "fast-agent").Kinds.SequenceEqual(["uvx"]), "Each agent shows its distribution kinds.");
        Require(view.Agents.Single(agent => agent.Id == "pi-acp").Icon!.EndsWith("pi-acp.svg", StringComparison.Ordinal), "The registry's icon url is kept.");
        Require(!AcpRegistry.View(fixture, "x", null, null, "plan9-riscv").Agents.Single(agent => agent.Id == "goose").Installable, "A binary-only agent is not installable on a platform it has no archive for.");

        Require(view.Agents.Where(agent => agent.NotRecommended is not null).Select(agent => agent.Id).SequenceEqual(["claude-acp", "pi-acp"]) && view.Agents.Single(agent => agent.Id == "goose").NotRecommended is null && view.Agents.Single(agent => agent.Id == "codex-acp").NotRecommended is null, "Only the Claude and Pi adapters are flagged, and they sort last.");
        Require(AcpRegistry.Plan(fixture, "claude-acp", null, mac)!.NotRecommended is { Length: > 0 } && AcpRegistry.Plan(fixture, "pi-acp", null, mac)!.NotRecommended!.StartsWith("Pi ", StringComparison.Ordinal) && AcpRegistry.Plan(fixture, "goose", null, mac)!.NotRecommended is null, "The install confirmation carries the not-recommended flag.");
        var custom = AcpRegistry.View(new JsonObject { ["agents"] = new JsonArray(new JsonObject { ["id"] = "my-claude", ["name"] = "Claude", ["version"] = "1", ["description"] = "mine", ["distribution"] = new JsonObject { ["npx"] = new JsonObject { ["package"] = "x" } } }) }, "x", null, null, mac);
        Require(custom.Agents.Single().NotRecommended is null, "Matching is by exact id, so another agent named Claude is not flagged.");
        var npx = AcpRegistry.Plan(fixture, "pi-acp", null, mac)!;
        Require(npx is { Kind: "npx", CommandLine: "bunx pi-acp@0.0.34", Version: "0.0.34" }, "An npx plan shows the exact command that will run.");
        var uvx = AcpRegistry.Plan(fixture, "fast-agent", null, mac)!;
        Require(uvx.CommandLine == "uvx fast-agent-acp==0.10.1 -x", "A uvx plan shows its package pin and arguments.");
        var binary = AcpRegistry.Plan(fixture, "goose", null, mac)!;
        Require(binary is { Kind: "binary", Sha256.Length: 64, CommandLine: "./goose acp" } && binary.Source.EndsWith("goose-aarch64-apple-darwin.tar.bz2", StringComparison.Ordinal), "A binary plan shows the archive url, checksum and command.");
        Require(AcpRegistry.Plan(fixture, "goose", null, "plan9-riscv") is null && AcpRegistry.Plan(fixture, "nope", null, mac) is null, "No plan for an agent or platform the registry does not have.");

        // Cache: first run fetches, a fresh copy is not refetched, a refresh revalidates with the ETag, offline falls back to the copy.
        var directory = Path.Combine(root, "registry-cache");
        var calls = new List<(string? ETag, string? Modified)>();
        var online = true;
        var clock = DateTimeOffset.Parse("2026-11-04T12:00:00Z");
        AcpFetch fetch = (url, etag, modified, _) =>
        {
            calls.Add((etag, modified));
            if (!online) throw new HttpRequestException("no network");
            return Task.FromResult(etag == "\"v1\"" ? new AcpFetchResult(304, null, etag, modified) : new AcpFetchResult(200, FixtureText(), "\"v1\"", "Wed, 04 Nov 2026 12:58:12 GMT"));
        };
        var cache = new AcpRegistryCache(directory, fetch, () => clock);
        var (_, first) = await cache.LoadAsync(false, CancellationToken.None);
        Require(first is { Source: "network", Note: null } && calls.Count == 1 && calls[0] == (null, null), "The first run fetches the registry without conditions.");
        clock = clock.AddMinutes(1);
        var (_, again) = await cache.LoadAsync(false, CancellationToken.None);
        Require(again.Source == "cache" && calls.Count == 1, "A copy younger than the registry's cache lifetime is not fetched again.");
        clock = clock.AddMinutes(10);
        var (_, revalidated) = await cache.LoadAsync(false, CancellationToken.None);
        Require(revalidated.Source == "network" && calls.Count == 2 && calls[1] == ("\"v1\"", "Wed, 04 Nov 2026 12:58:12 GMT"), "A stale copy is revalidated with If-None-Match and If-Modified-Since, and a 304 keeps it.");
        online = false;
        clock = clock.AddHours(1);
        var (_, offline) = await cache.LoadAsync(false, CancellationToken.None);
        Require(offline is { Source: "cache", Note: { } note } && note.Contains("earlier", StringComparison.Ordinal) && offline.Agents.Count == 5, "Offline, the cached copy is shown with a note.");
        var (_, seeded) = await new AcpRegistryCache(Path.Combine(root, "registry-empty"), fetch, () => clock).LoadAsync(false, CancellationToken.None);
        Require(seeded is { Source: "seed", Note: { } } && seeded.Agents.Count == 2, "With no copy and no network a built-in minimal list stands in, and says so.");
        online = true;
        var (_, garbage) = await new AcpRegistryCache(Path.Combine(root, "registry-bad"), (_, _, _, _) => Task.FromResult(new AcpFetchResult(200, "<html>captive portal</html>", null, null)), () => clock).LoadAsync(false, CancellationToken.None);
        Require(garbage.Source == "seed", "An answer that is not a registry is never cached or shown.");

        // Install: nothing happens without the confirmation of exactly this version; a bad checksum discards the download.
        var downloads = new List<string>();
        var archive = Path.Combine(root, "pkg.tar.gz");
        var source = Path.Combine(root, "pkg");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "goose"), "#!/bin/sh\nexit 0\n");
        System.Formats.Tar.TarFile.CreateFromDirectory(source, Path.Combine(root, "pkg.tar"), false);
        await using (var raw = File.OpenRead(Path.Combine(root, "pkg.tar")))
        await using (var zipped = File.Create(archive))
        await using (var gzip = new System.IO.Compression.GZipStream(zipped, System.IO.Compression.CompressionLevel.Fastest)) await raw.CopyToAsync(gzip);
        var bytes = File.ReadAllBytes(archive);
        var good = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var local = (JsonObject)fixture.DeepClone();
        var target = (JsonObject)local["agents"]!.AsArray().OfType<JsonObject>().First(agent => agent["id"]!.GetValue<string>() == "goose")["distribution"]!["binary"]![mac]!;
        target["archive"] = "https://example.invalid/goose.tar.gz";
        target["sha256"] = good;
        var installer = new AcpInstaller(Path.Combine(root, "agents"), (url, _) => { downloads.Add(url); return Task.FromResult(bytes); });

        async Task<string> Try(AcpInstallRequest request)
        {
            try { await installer.InstallAsync(local, request, mac, CancellationToken.None); return ""; }
            catch (InvalidOperationException error) { return error.Message; }
        }

        Require((await Try(new("goose", "binary", "1.57.0", false))).Contains("confirmation", StringComparison.Ordinal) && downloads.Count == 0, "Without a confirmation nothing is downloaded.");
        Require((await Try(new("goose", "binary", "1.0.0", true))).Contains("review", StringComparison.Ordinal) && downloads.Count == 0, "A confirmation for another version than the registry offers installs nothing.");
        target["sha256"] = new string('0', 64);
        Require((await Try(new("goose", "binary", "1.57.0", true))).Contains("checksum", StringComparison.Ordinal) && !Directory.Exists(Path.Combine(root, "agents", "goose", "1.57.0")), "A download that fails its checksum is discarded and nothing is unpacked.");
        target["sha256"] = good;
        if (!OperatingSystem.IsWindows())
        {
            var entry = await installer.InstallAsync(local, new("goose", "binary", "1.57.0", true), mac, CancellationToken.None);
            Require(entry is { Origin: "registry", Version: "1.57.0" } && File.Exists(entry.Command) && entry.Command.StartsWith(Path.Combine(root, "agents"), StringComparison.Ordinal) && entry.Args.SequenceEqual(["acp"]), "A confirmed, verified binary is unpacked under the agents directory and becomes an entry.");
        }
        var package = await installer.InstallAsync(local, new("pi-acp", "npx", "0.0.34", true), mac, CancellationToken.None);
        Require(package is { Command: "npx", Version: "0.0.34" } && package.Args.SequenceEqual(["-y", "pi-acp@0.0.34"]), "An npx install becomes an entry that runs the pinned package.");
    }

    // The settings page's plain-text forms for arguments and environment.
    internal static void EntryText()
    {
        Require(AcpEntryText.SplitArguments("--flag \"two words\" 'x y' plain").SequenceEqual(["--flag", "two words", "x y", "plain"]), "Quotes keep a space inside one argument.");
        var env = AcpEntryText.ParseEnvironment("A=1\n\nB=x=y\n=bad\n  C = 3 ");
        Require(env.Count == 3 && env["A"] == "1" && env["B"] == "x=y" && env["C"] == " 3", "Environment lines are NAME=value; the value keeps everything after the first equals sign.");
        Require(AcpEntryText.FormatEnvironment(env).Split('\n').Length == 3, "Environment round-trips to lines.");
        Require(AcpEntryText.CommandLine(new AcpAgentEntry("x", "X", "/a b/agent") { Args = ["--c", "d e"] }) == "\"/a b/agent\" --c \"d e\"", "The shown command line quotes parts with spaces.");
        Require(AcpEntryText.IdFor("My Agent!") == "custom-my-agent", "A custom agent gets a stable id from its name.");
    }

    // The Runs line of the Settings tab is the command the launcher starts: a registry npx agent as bunx (no -y), the user's own arguments, and an executable the user chose as written.
    // An edit of those reaches the open pane at once, so the line never goes stale.
    internal static void RunsLine()
    {
        UiChecks.EnsureHeadlessApp();
        var copilot = new AcpAgentEntry("github-copilot-cli", "GitHub Copilot", "npx") { Origin = "registry", Version = "1.0.121", Args = ["-y", "@github/copilot@1.0.121", "--acp"] };
        var context = AcpChildrenChecks.UiContext(new List<string>(), new Dictionary<string, Func<object>>());
        var window = new Window { Width = 320, Height = 700 };
        window.Show();
        try
        {
            var agents = new Tereditor.Plugins.Acp.UI.AcpAgents();
            agents.Take(context, new AcpAgentList([copilot]));
            var pane = new Tereditor.Plugins.Acp.UI.AcpAgentPane(context, agents, "/w");
            window.Content = pane;
            pane.Select(copilot.Id);
            pane.ShowTab(AgentPaneTab.Settings);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            string Runs() => pane.GetVisualDescendants().OfType<Tereditor.Plugins.UI.Kit.PathText>().Single(text => text.Name == "AcpAgentRuns").Path;

            Require(Runs() == "bunx @github/copilot@1.0.121 --acp", "A registry npx agent shows bunx without -y, the command the launcher runs: " + Runs());
            agents.Take(context, new AcpAgentList([copilot with { UseDefaultArgs = false, ArgsOverride = ["-y", "@github/copilot@1.0.121", "--acp", "--name", "my agent"] }]));
            Require(Runs() == "bunx @github/copilot@1.0.121 --acp --name \"my agent\"", "The user's own arguments are shown, and the open pane follows the edit: " + Runs());
            agents.Take(context, new AcpAgentList([copilot with { CommandOverride = "/opt/bin/copilot" }]));
            Require(Runs() == "/opt/bin/copilot -y @github/copilot@1.0.121 --acp", "An executable the user chose shows as the user wrote it, not as bunx: " + Runs());
        }
        finally { window.Close(); }
    }

    // The settings lists mirror Code Intelligence: one row model per registry entry, a search over name, description and id, and an install status per row.
    internal static void Rows()
    {
        var view = AcpRegistry.View(AcpRegistry.Parse(FixtureText())!, "network", null, null, "darwin-aarch64");
        var none = new List<AcpAgentEntry>();
        Require(Tereditor.Plugins.Acp.UI.AcpRows.Registry(view, none, null).Count == 5 && Tereditor.Plugins.Acp.UI.AcpRows.Registry(view, none, "  ").Count == 5, "A blank search lists every registry agent.");
        Require(Tereditor.Plugins.Acp.UI.AcpRows.Registry(view, none, "GOOSE").Select(row => row.Agent.Id).SequenceEqual(["goose"]) && Tereditor.Plugins.Acp.UI.AcpRows.Registry(view, none, "nothing like it").Count == 0, "The search matches name, description and id without case.");
        var rows = Tereditor.Plugins.Acp.UI.AcpRows.Registry(view, [new AcpAgentEntry("goose", "goose", "x") { Origin = "registry", Version = "1.57.0" }, new AcpAgentEntry("pi-acp", "Pi", "npx") { Origin = "registry", Version = "0.0.1" }, new AcpAgentEntry("codex-acp", "mine", "x")], null);
        Require(rows.Single(row => row.Agent.Id == "goose") is { Status: "installed", CanInstall: false, ActionLabel: "Installed" }, "An installed agent of the same version says Installed and offers no button.");
        Require(rows.Single(row => row.Agent.Id == "pi-acp") is { Status: "update", CanInstall: true, ActionLabel: "Update ▷" }, "Another installed version offers an update.");
        Require(rows.Single(row => row.Agent.Id == "codex-acp") is { Status: "available", ActionLabel: "Install ▷" }, "A custom agent with the same id is not the registry install.");
        var plan9 = AcpRegistry.View(AcpRegistry.Parse(FixtureText())!, "network", null, null, "plan9-riscv");
        Require(Tereditor.Plugins.Acp.UI.AcpRows.Registry(plan9, none, "goose").Single() is { Status: "unavailable", CanInstall: false }, "An agent with no distribution for this machine cannot be installed.");
    }

    // Settings > ACP shows one list: installed agents pinned on top, then the registry agents that are not installed.
    internal static void CombinedList()
    {
        var view = AcpRegistry.View(AcpRegistry.Parse(FixtureText())!, "network", null, null, "darwin-aarch64");
        var entries = new List<AcpAgentEntry>
        {
            new("pi-acp", "Pi", "npx") { Origin = "registry", Version = "0.0.1" },
            new("goose", "goose", "/x/goose") { Origin = "registry", Version = "1.57.0" },
            new("custom-zed", "Zed", "/bin/zed")
        };
        var none = new Dictionary<string, string>();
        var all = Tereditor.Plugins.Acp.UI.AcpRows.Combined(entries, view, none, "", null);
        Require(all.Installed.Select(row => row.Entry.Id).SequenceEqual(["goose", "pi-acp", "custom-zed"]), "Installed agents come first, by name, registry installs and custom ones together.");
        Require(all.Available.Count == 3 && all.Available.All(row => row.Agent.Id is not ("goose" or "pi-acp")), "An installed registry agent is not repeated in the registry group.");
        Require(all.Installed.Select(row => row.Entry.Id).Concat(all.Available.Select(row => row.Agent.Id)).Distinct().Count() == all.Installed.Count + all.Available.Count, "No agent appears twice in the list.");
        Require(all.Installed.Single(row => row.Entry.Id == "custom-zed").Tags[0] == "Custom", "A custom agent is marked Custom.");
        var filtered = Tereditor.Plugins.Acp.UI.AcpRows.Combined(entries, view, none, "", "GOOSE");
        Require(filtered.Installed.Select(row => row.Entry.Id).SequenceEqual(["goose"]) && filtered.Available.Count == 0, "The search filters the installed group and the registry group, without bringing an installed agent back below.");
        var zed = Tereditor.Plugins.Acp.UI.AcpRows.Combined(entries, view, none, "", "zed");
        Require(zed.Installed.Select(row => row.Entry.Id).SequenceEqual(["custom-zed"]), "The search matches a custom agent by name.");
        var offline = Tereditor.Plugins.Acp.UI.AcpRows.Combined(entries, null, none, "", null);
        Require(offline.Installed.Count == 3 && offline.Available.Count == 0, "Without the registry list the installed agents still show.");
    }

    // Settings > ACP is a list of every agent (registry installs and custom ones together) with a pane for the selected one.
    internal static void AgentList()
    {
        var view = AcpRegistry.View(AcpRegistry.Parse(FixtureText())!, "network", null, null, "darwin-aarch64");
        var entries = new List<AcpAgentEntry>
        {
            new("pi-acp", "Pi", "npx") { Origin = "registry", Version = "0.0.1", Args = ["-y", "pi-acp@0.0.1"], Description = "pi" },
            new("goose", "goose", "/x/goose") { Origin = "registry", Version = "1.57.0", Source = "https://example.invalid/goose.tar.bz2", License = "Apache-2.0", Website = "https://goose.example/" },
            new("custom-zed", "Zed", "/bin/zed") { Enabled = false },
            new("codex-acp", "Codex", "/x/codex") { Origin = "registry", Version = "2.5.0" }
        };
        var problems = new Dictionary<string, string> { ["goose"] = "The program is missing: /x/goose" };
        var rows = Tereditor.Plugins.Acp.UI.AcpRows.Agents(entries, view, problems, "goose");
        Require(rows.Select(row => row.Entry.Id).SequenceEqual(new[] { "codex-acp", "goose", "pi-acp", "custom-zed" }), "Registry installs and custom agents are listed together by name.");
        Require(rows.Single(row => row.Entry.Id == "pi-acp").Tags.SequenceEqual(["Registry", "Not recommended", "Update available"]), "A registry install shows Registry, Not recommended and Update available.");
        Require(rows.Single(row => row.Entry.Id == "custom-zed").Tags.SequenceEqual(["Custom", "Off"]) && rows.Single(row => row.Entry.Id == "goose").Tags.SequenceEqual(["Registry", "Default"]) && rows.Single(row => row.Entry.Id == "codex-acp").Tags.SequenceEqual(["Registry"]), "Custom agents say Custom, a turned-off agent says Off, the default says Default, a current install has no extra tag.");
        Require(rows.Where(row => row.HasDot).Select(row => row.Entry.Id).SequenceEqual(["goose"]) && rows.Single(row => row.HasDot).Problem!.Contains("missing", StringComparison.Ordinal), "Only an agent with a problem gets a status dot, and the problem is its tooltip.");
        Require(Tereditor.Plugins.Acp.UI.AcpRows.Agents(entries, null, problems, "").Single(row => row.Entry.Id == "pi-acp").Tags.SequenceEqual(["Registry"]), "Without the registry list there is no Not recommended or Update available tag.");

        var detail = new Tereditor.Plugins.Acp.UI.AcpAgentDetail(entries[1], Tereditor.Plugins.Acp.UI.AcpRows.RegistryAgent(entries[1], view), problems["goose"]);
        Require(detail is { IsRegistry: true, License: "Apache-2.0", Website: "https://goose.example/", CanReinstall: true, CanUpdate: false, UpdateTo: null } && detail.VersionLine == "Version 1.57.0" && detail.SourceLine.Contains("example.invalid", StringComparison.Ordinal) && detail.InstallStatus.Contains("missing", StringComparison.Ordinal) && detail.Location == "/x/goose", "The detail of a registry agent shows its version, source, links, license, status and where the program is.");
        var pi = new Tereditor.Plugins.Acp.UI.AcpAgentDetail(entries[0], Tereditor.Plugins.Acp.UI.AcpRows.RegistryAgent(entries[0], view), null);
        Require(pi is { CanUpdate: true, CanReinstall: false, UpdateTo: "0.0.34" } && pi.InstallStatus == "Installed 0.0.1. Version 0.0.34 is available." && pi.VersionLine == "Version 0.0.1" && pi.Location.StartsWith("bunx ", StringComparison.Ordinal), "An older install offers an update, and says both versions; an npx agent says what runs it.");
        var custom = new Tereditor.Plugins.Acp.UI.AcpAgentDetail(entries[2], null, null);
        Require(custom is { IsRegistry: false, CanUpdate: false, CanReinstall: false, InstallStatus: "Custom" } && custom.SourceLine == "Added by you" && custom.CommandLine == "/bin/zed" && custom.VersionLine == "Custom agent: you provide the program", "A custom agent has no update or reinstall.");
        // A registry install whose npm source names its version shows the version once, in the source line; a download with no versioned source keeps the Version line.
        var pinned = new Tereditor.Plugins.Acp.UI.AcpAgentDetail(new AcpAgentEntry("copilot", "GitHub Copilot", "npx") { Origin = "registry", Version = "1.0.121", Source = "@github/copilot@1.0.121" }, null, null);
        var unversioned = new Tereditor.Plugins.Acp.UI.AcpAgentDetail(new AcpAgentEntry("goose", "goose", "/x/goose") { Origin = "registry", Version = "1.0.121", Source = "https://example.invalid/goose/latest.tar.bz2" }, null, null);
        Require(pinned.VersionLine is null && pinned.SourceLine.Contains("@github/copilot@1.0.121", StringComparison.Ordinal) && unversioned.VersionLine == "Version 1.0.121", "A source that names the version replaces the Version line; a source without one keeps it.");
        Require(Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("@github/copilot@1.0.121", "1.0.121") && Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("foo-1.0.12.tar.gz", "1.0.12") && Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("npx -y pkg@1.0.12", "1.0.12")
            && !Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("@x/y@1.0.121", "1.0.12") && !Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("pkg@1.0.12.1", "1.0.12") && !Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("https://example.invalid/latest.tgz", "1.0.12") && !Tereditor.Plugins.Acp.UI.AcpRows.NamesVersion("pkg@1.0.1", ""),
            "A version counts only as a whole: 1.0.12 is not named by 1.0.121 or 1.0.12.1, and a missing version is never named.");

        var overridden = entries[1] with { CommandOverride = "/other/goose", UseDefaultArgs = false, ArgsOverride = ["acp", "--fast"], Args = ["acp"] };
        Require(overridden.LaunchCommand() == "/other/goose" && overridden.LaunchArgs().SequenceEqual(["acp", "--fast"]) && entries[1].LaunchCommand() == "/x/goose" && entries[1].LaunchArgs().Count == 0, "An executable override and own arguments replace the registry's; without them the registry's are used.");
        Require((entries[2] with { UseDefaultArgs = false, ArgsOverride = ["x"], Args = ["own"] }).LaunchArgs().SequenceEqual(["own"]), "A custom agent's own arguments are always used.");
        Require(AcpEntryText.ParseLines("a\r\n\n b c \n").SequenceEqual(["a", " b c "]), "Arguments are one per line, blank lines dropped.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("custom-zed", [entries[2], entries[3]]) is { Kind: "start", Agent.Id: "codex-acp" } && Tereditor.Plugins.Acp.UI.AcpLauncher.MenuEntries("", entries).All(entry => entry.Agent.Enabled), "A turned-off agent is not started from the button, even as the default.");
    }

    // The Add custom agent popup validates its form before anything is saved.
    internal static void CustomForm()
    {
        var existing = new List<AcpAgentEntry> { new("custom-mine", "Mine", "/bin/mine") };
        var ok = Tereditor.Plugins.Acp.UI.AcpCustomForm.Validate(" My Agent ", " /usr/bin/agent ", "--flag \"two words\"", "A=1\nB=x=y", "/work", existing);
        Require(ok.Entry is { Id: "custom-my-agent", Name: "My Agent", Command: "/usr/bin/agent", Cwd: "/work", Origin: "custom", Enabled: true } entry && entry.Args.SequenceEqual(["--flag", "two words"]) && entry.Env.Count == 2 && ok.Errors.Count == 0, "A valid form becomes a custom entry with the same fields as before.");
        var none = Tereditor.Plugins.Acp.UI.AcpCustomForm.Validate("", "  ", null, null, null, existing);
        Require(none.Entry is null && none.Errors.Count == 2, "A name and a command are needed.");
        Require(Tereditor.Plugins.Acp.UI.AcpCustomForm.Validate("mine", "x", "", "", "", existing).Errors.Single().Contains("already", StringComparison.Ordinal) && Tereditor.Plugins.Acp.UI.AcpCustomForm.Validate("MINE!", "x", "", "", "", existing).Errors.Count == 1, "A name already in the list is refused, so adding never replaces another agent.");
        var bad = Tereditor.Plugins.Acp.UI.AcpCustomForm.Validate("n", "x", "", "A=1\nnot a pair\n=x", "relative/dir", existing);
        Require(bad.Entry is null && bad.Errors.Count == 3 && bad.Errors[0].Contains("line 2", StringComparison.Ordinal) && bad.Errors[1].Contains("line 3", StringComparison.Ordinal), "Environment lines that are not NAME=value and a relative working directory are refused, each with its reason.");
        Require(Tereditor.Plugins.Acp.UI.AcpCustomForm.Validate("n", "x\ny", "", "", "", existing).Errors.Count == 1, "The command is one line.");
    }

    // What the registry ships to verify (checked against the live registry on 2026-11-06: an optional sha256 per binary target, no signature of any kind, every npx and uvx package pinned), and what is done with it.
    internal static async Task Verification(string root)
    {
        Directory.CreateDirectory(root);
        const string mac = "darwin-aarch64";
        Require(AcpRegistry.IsPinned("npx", "pi-acp@0.0.34") && AcpRegistry.IsPinned("npx", "@scope/name@1.2.3-beta.1") && AcpRegistry.IsPinned("uvx", "fast-agent-acp==0.10.1"), "Exact versions are pinned.");
        Require(!AcpRegistry.IsPinned("npx", "pi-acp") && !AcpRegistry.IsPinned("npx", "@scope/name") && !AcpRegistry.IsPinned("npx", "pi-acp@latest") && !AcpRegistry.IsPinned("npx", "pi-acp@^1.2.0") && !AcpRegistry.IsPinned("uvx", "x>=1") && !AcpRegistry.IsPinned("uvx", "x"), "A tag, a range or no version is not pinned.");
        Require(AcpRegistry.IsSha256(new string('a', 64)) && !AcpRegistry.IsSha256(new string('a', 63)) && !AcpRegistry.IsSha256(new string('g', 64)) && !AcpRegistry.IsSha256(null), "Only 64 hex digits are a SHA-256.");

        var fixture = AcpRegistry.Parse(FixtureText())!;
        Require(AcpRegistry.Plan(fixture, "goose", null, mac)!.Verification == AcpRegistry.Sha256Verified && AcpRegistry.Plan(fixture, "pi-acp", null, mac)!.Verification == AcpRegistry.Pinned && AcpRegistry.Plan(fixture, "fast-agent", null, mac)!.Verification == AcpRegistry.Pinned, "The plan says what will be verified: SHA-256, or a pinned version.");
        var runPlan = AcpRegistry.Plan(fixture, "pi-acp", null, mac)!;
        Require(runPlan.CommandLine.StartsWith("bunx pi-acp@0.0.34", StringComparison.Ordinal) && runPlan.Verification == AcpRegistry.Pinned && !runPlan.CommandLine.Contains("npx", StringComparison.Ordinal), "An npx agent's plan runs with Bun and keeps its pin verification.");
        var (runner, runnerArgs) = Tereditor.Plugins.Acp.Host.AcpRunner.Bun("/opt/bun", ["-y", "@scope/pi-acp@0.0.34", "--acp"]);
        Require(runner == "/opt/bun" && runnerArgs.SequenceEqual(["x", "@scope/pi-acp@0.0.34", "--acp"]) && Tereditor.Plugins.Acp.Host.AcpRunner.Bun("b", ["pi@1", "-y"]).Args.SequenceEqual(["x", "pi@1", "-y"]), "The npx arguments did not become the same package run by bun x.");
        var loose = (JsonObject)fixture.DeepClone();
        loose["agents"]!.AsArray().OfType<JsonObject>().First(agent => agent["id"]!.GetValue<string>() == "pi-acp")["distribution"]!["npx"]!["package"] = "pi-acp";
        var goose = (JsonObject)loose["agents"]!.AsArray().OfType<JsonObject>().First(agent => agent["id"]!.GetValue<string>() == "goose")["distribution"]!["binary"]![mac]!;
        Require(AcpRegistry.Plan(loose, "pi-acp", null, mac)!.Verification == AcpRegistry.NotPinned, "A package without an exact version says Not pinned.");
        var good = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([1, 2, 3])).ToLowerInvariant();
        goose["archive"] = "https://example.invalid/goose";
        goose["cmd"] = "goose";
        goose["sha256"] = new string('0', 64);
        var downloads = 0;
        var installer = new AcpInstaller(Path.Combine(root, "agents"), (_, _) => { downloads++; return Task.FromResult(new byte[] { 1, 2, 3 }); });
        async Task<string> Try()
        {
            try { await installer.InstallAsync(loose, new("goose", "binary", "1.57.0", true), mac, CancellationToken.None); return ""; }
            catch (InvalidOperationException error) { return error.Message; }
        }
        var mismatch = await Try();
        Require(mismatch.Contains("does not match", StringComparison.Ordinal) && mismatch.Contains("nothing was installed", StringComparison.Ordinal) && downloads == 1 && !Directory.Exists(Path.Combine(root, "agents", "goose")), "A checksum mismatch refuses the install after the download and before anything is written.");
        goose["sha256"] = "not-a-checksum";
        downloads = 0;
        Require((await Try()).Contains("not a valid SHA-256", StringComparison.Ordinal) && downloads == 0, "A checksum that is not a SHA-256 is refused before the download, not skipped.");
        goose["sha256"] = good.ToUpperInvariant();
        goose["archive"] = "http://example.invalid/goose";
        Require((await Try()).Contains("not https", StringComparison.Ordinal) && downloads == 0, "A download that is not https is refused.");
        goose["archive"] = "https://example.invalid/goose";
        var verified = await installer.InstallAsync(loose, new("goose", "binary", "1.57.0", true), mac, CancellationToken.None);
        Require(verified.Verification == AcpRegistry.Sha256Verified && verified.Source == "https://example.invalid/goose", "A matching checksum (in either letter case) installs and the entry records SHA-256 verified.");
        goose.Remove("sha256");
        var unchecked_ = await installer.InstallAsync(loose, new("goose", "binary", "1.57.0", true), mac, CancellationToken.None);
        Require(unchecked_.Verification == AcpRegistry.NoChecksum && AcpRegistry.Plan(loose, "goose", null, mac)!.Verification == AcpRegistry.NoChecksum, "With no checksum the install goes ahead as before and says so, in the plan and on the entry.");
        var pinned = await installer.InstallAsync(fixture, new("pi-acp", "npx", "0.0.34", true), mac, CancellationToken.None);
        Require(pinned.Verification == AcpRegistry.Pinned, "A pinned package records Version pinned.");

        var plan = AcpRegistry.Plan(fixture, "goose", null, mac)!;
        Require(Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Explanation(plan).Contains(AcpInstallPlan.TrustNote, StringComparison.Ordinal) && AcpInstallPlan.TrustNote.Contains("only install ones you trust", StringComparison.Ordinal) && Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Facts(plan).Single(fact => fact.Label == "Checked").Value == AcpRegistry.Sha256Verified, "The install confirmation carries the trust notice and what is verified.");
        Require(AcpInstallPlan.TrustNote.Contains("third-party programs", StringComparison.OrdinalIgnoreCase) && !AcpInstallPlan.TrustNote.Contains("checksum", StringComparison.OrdinalIgnoreCase) && !AcpInstallPlan.TrustNote.Contains('—'), "The trust notice says registry agents are third-party programs to trust, without explaining checksums.");
        var detail = new Tereditor.Plugins.Acp.UI.AcpAgentDetail(verified, null, null);
        Require(detail.Verification == AcpRegistry.Sha256Verified && new Tereditor.Plugins.Acp.UI.AcpAgentDetail(new AcpAgentEntry("a", "A", "x") { Origin = "registry" }, null, null).Verification.StartsWith("Not recorded", StringComparison.Ordinal), "The detail pane shows what was verified, or that an older install has no record.");
    }

    private const string GoodIcon = """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16" viewBox="0 0 16 16"><defs><linearGradient id="g"><stop offset="0" stop-color="#fff"/></linearGradient></defs><path fill="currentColor" d="M0 0h16v16H0z"/><circle r="3" fill="url(#g)" stroke="#123456"/></svg>""";

    // Registry icons: untrusted remote SVGs. Only the registry's own https origin is fetched, small plain documents are kept, anything active or external is refused, and a copy on disk is shown offline.
    internal static async Task Icons(string root)
    {
        Directory.CreateDirectory(root);
        const string registry = AcpRegistry.Url;
        const string own = "https://cdn.agentclientprotocol.com/registry/v1/latest/goose.svg";
        Require(AcpIconRules.IsAllowedUrl(own, registry) && AcpIconRules.IsAllowedUrl("https://cdn.agentclientprotocol.com/other/x.svg", registry), "An icon on the registry's own https host is allowed.");
        foreach (var url in new[] { "http://cdn.agentclientprotocol.com/x.svg", "https://evil.example/x.svg", "https://cdn.agentclientprotocol.com.evil.example/x.svg", "https://user:pw@cdn.agentclientprotocol.com/x.svg", "https://cdn.agentclientprotocol.com:8443/x.svg", "//cdn.agentclientprotocol.com/x.svg", "data:image/svg+xml,<svg/>", "goose.svg", "file:///etc/passwd" })
            Require(!AcpIconRules.IsAllowedUrl(url, registry), "The icon url " + url + " is refused.");
        Require(AcpIconRules.IsSafeId("goose") && AcpIconRules.IsSafeId("pi-acp") && !AcpIconRules.IsSafeId("../x") && !AcpIconRules.IsSafeId("a/b") && !AcpIconRules.IsSafeId("") && !AcpIconRules.IsSafeId(".hidden"), "An agent id becomes a file name only when it is plain.");

        Require(AcpIconRules.Reject(GoodIcon) is null, "A plain SVG with currentColor, a fixed color and a local gradient is accepted.");
        var unsafeIcons = new Dictionary<string, string>
        {
            ["script element"] = """<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>""",
            ["foreignObject"] = """<svg xmlns="http://www.w3.org/2000/svg"><foreignObject><div/></foreignObject></svg>""",
            ["image"] = """<svg xmlns="http://www.w3.org/2000/svg"><image href="https://evil.example/a.png"/></svg>""",
            ["href"] = """<svg xmlns="http://www.w3.org/2000/svg"><use href="https://evil.example/a.svg#x"/></svg>""",
            ["xlink href"] = """<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"><use xlink:href="data:image/svg+xml;base64,AAAA"/></svg>""",
            ["style url"] = """<svg xmlns="http://www.w3.org/2000/svg"><style>path{fill:url(https://evil.example/a.svg#x)}</style><path/></svg>""",
            ["style import"] = """<svg xmlns="http://www.w3.org/2000/svg"><style>@import 'https://evil.example/a.css';</style></svg>""",
            ["attribute url"] = """<svg xmlns="http://www.w3.org/2000/svg"><path style="fill:url( http://evil.example/a)"/></svg>""",
            ["event handler"] = """<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"/>""",
            ["doctype"] = """<!DOCTYPE svg [<!ENTITY x "y">]><svg xmlns="http://www.w3.org/2000/svg"/>""",
            ["not svg"] = """<html><body>captive portal</body></html>""",
            ["not xml"] = "<svg",
            ["too large"] = """<svg xmlns="http://www.w3.org/2000/svg"><!--""" + new string('x', AcpIconRules.MaxBytes) + """--></svg>"""
        };
        foreach (var (name, svg) in unsafeIcons) Require(AcpIconRules.Reject(svg) is not null, "The icon is refused: " + name + ".");

        var directory = Path.Combine(root, "icons");
        var calls = new List<(string Url, string? ETag)>();
        var online = true;
        var body = GoodIcon;
        var clock = DateTimeOffset.Parse("2026-11-04T12:00:00Z");
        AcpFetch fetch = (url, etag, modified, _) =>
        {
            calls.Add((url, etag));
            if (!online) throw new HttpRequestException("no network");
            return Task.FromResult(etag == "\"i1\"" ? new AcpFetchResult(304, null, etag, modified) : new AcpFetchResult(200, body, "\"i1\"", null));
        };
        var cache = new AcpIconCache(directory, fetch, () => clock);
        var wanted = new[] { ("goose", own), ("evil", "https://evil.example/e.svg"), ("../x", own) };
        var first = await cache.LoadAsync(wanted, false, false, CancellationToken.None);
        Require(first.Keys.Single() == "goose" && first["goose"] == GoodIcon && calls.Count == 1, "Only the icon on the registry's host is fetched, under a plain id.");
        Require((await cache.LoadAsync(wanted, false, true, CancellationToken.None)).ContainsKey("goose") && calls.Count == 1, "A cache-only read never touches the network.");
        clock = clock.AddHours(1);
        await cache.LoadAsync(wanted, false, false, CancellationToken.None);
        Require(calls.Count == 1, "A fresh icon is not fetched again.");
        clock = clock.AddDays(1);
        await cache.LoadAsync(wanted, false, false, CancellationToken.None);
        Require(calls.Count == 2 && calls[1].ETag == "\"i1\"", "A stale icon is revalidated with its ETag.");
        online = false;
        clock = clock.AddDays(3);
        var offline = await new AcpIconCache(directory, fetch, () => clock).LoadAsync(wanted, true, false, CancellationToken.None);
        Require(offline.ContainsKey("goose"), "Offline, the icon fetched before is still shown.");
        Require((await new AcpIconCache(Path.Combine(root, "icons-empty"), fetch, () => clock).LoadAsync(wanted, false, false, CancellationToken.None)).Count == 0, "Offline with no copy there is no icon, and the generic glyph stands in.");
        online = true;
        body = """<svg xmlns="http://www.w3.org/2000/svg"><script/></svg>""";
        clock = clock.AddDays(3);
        Require((await new AcpIconCache(directory, (u, _, m, c) => fetch(u, null, m, c), () => clock).LoadAsync(wanted, true, false, CancellationToken.None)).Count == 0 && !File.Exists(Path.Combine(directory, "goose.svg")), "An icon that turns unsafe is dropped with its old copy.");
        body = new string('x', AcpIconRules.MaxBytes + 1);
        Require((await new AcpIconCache(Path.Combine(root, "icons-big"), fetch, () => clock).LoadAsync(wanted, false, false, CancellationToken.None)).Count == 0, "An oversized answer is not kept.");

        const string mono = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 40 40"><rect width="10" height="10" fill="currentColor"/></svg>""";
        var junie = AcpBrandIcons.Apply("junie", mono);
        Require(!junie.Contains("currentColor") && junie.Contains("#21D789") && AcpIconRules.Reject(junie) is null, "Junie's monochrome registry icon gets its brand green, and stays a safe icon.");
        Require(AcpBrandIcons.Apply("goose", mono) == mono && AcpBrandIcons.Apply("junie", junie) == junie, "An agent with no known brand color, or an icon that already has colors, is left as it is.");

        Require(!Tereditor.Plugins.Acp.UI.AcpGlyph.HasIcon(null) && !Tereditor.Plugins.Acp.UI.AcpGlyph.HasIcon(" ") && Tereditor.Plugins.Acp.UI.AcpGlyph.HasIcon(GoodIcon), "Without an icon the generic glyph is drawn: custom agents, rejected, missing or not yet fetched icons.");
    }

    // Starting a chat for a registry agent fills that agent's icon once when the disk has none; custom agents and failures change nothing and never hold the chat up.
    internal static async Task ChatIcons(string root)
    {
        Directory.CreateDirectory(root);
        var fixture = AcpRegistry.Parse(FixtureText()) ?? throw new InvalidOperationException("acp: The captured registry does not parse.");
        var directory = Path.Combine(root, "icons");
        var calls = new List<string>();
        var logs = new List<string>();
        var online = true;
        var seenDuringFetch = new List<bool>();
        var gate = new TaskCompletionSource();
        var slow = false;
        AcpFetch fetch = async (url, _, _, _) =>
        {
            calls.Add(url);
            seenDuringFetch.Add(File.Exists(Path.Combine(directory, "goose.svg")));
            if (slow) await gate.Task;
            if (!online) throw new HttpRequestException("no network");
            return new AcpFetchResult(200, GoodIcon, "\"i1\"", null);
        };
        AcpAgentIcons make() => new(directory, fetch, _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(fixture), logs.Add);
        var registryAgent = new AcpAgentEntry("goose", "Goose", "goose") { Origin = "registry" };

        var icons = make();
        Require(await icons.EnsureAsync(new AcpAgentEntry("mine", "Mine", "x")) is null && calls.Count == 0, "A custom agent fetches nothing.");
        Require(await icons.EnsureAsync(registryAgent) == GoodIcon && calls.Count == 1 && calls[0].EndsWith("goose.svg", StringComparison.Ordinal), "A chat for a registry agent downloads its icon once, from the registry's url.");
        Require(seenDuringFetch.SequenceEqual([false]) && File.Exists(Path.Combine(directory, "goose.svg")) && File.Exists(Path.Combine(directory, "goose.json")) && !Directory.EnumerateFiles(directory, "*.tmp").Any(), "The icon is written atomically: nothing is visible before the download ends and no temporary file is left.");
        await icons.EnsureAsync(registryAgent);
        Require(calls.Count == 1, "Starting more chats of the same agent in this run does not download again.");
        Require(await make().EnsureAsync(registryAgent) == GoodIcon && calls.Count == 1, "An icon already on disk is not downloaded, even by a new host run.");

        File.Delete(Path.Combine(directory, "goose.svg"));
        online = false;
        var failing = make();
        Require(await failing.EnsureAsync(registryAgent) is null, "A failed download gives no icon.");
        var attempts = calls.Count;
        await failing.EnsureAsync(registryAgent);
        Require(calls.Count == attempts, "A failed download is not retried in the same run.");

        online = true;
        slow = true;
        var pending = make().EnsureAsync(registryAgent);
        Require(!pending.IsCompleted, "The download is still running; the caller got its task back at once, so a chat start that does not await it is never delayed.");
        gate.SetResult();
        Require(await pending == GoodIcon, "The icon arrives after the slow download.");

        var broken = new AcpAgentIcons(directory, fetch, _ => throw new InvalidOperationException("secret-token"), logs.Add);
        Require(await broken.EnsureAsync(new AcpAgentEntry("pi-acp", "Pi", "pi") { Origin = "registry" }) is null && logs.Count == 1 && !logs[0].Contains("secret-token", StringComparison.Ordinal), "An unexpected failure is logged without its message and does not escape.");

        var tabs = new Tereditor.Plugins.Acp.UI.AcpTabIcons();
        tabs.SetAgent("w", "c1", "goose");
        Require(tabs.AddIcons(new Dictionary<string, string> { ["goose"] = GoodIcon }) && tabs.SvgFor("w", "c1") == GoodIcon && !tabs.AddIcons(new Dictionary<string, string> { ["goose"] = GoodIcon }), "An icon fetched after the tab opened changes that tab once and keeps the other icons.");
    }

    // A chat tab wears the logo of its own agent from the icons already on disk; anything else keeps the generic ACP icon. No fetch is involved.
    internal static void TabIcons()
    {
        var goose = GoodIcon;
        var asked = new List<string>();
        var icons = new Tereditor.Plugins.Acp.UI.AcpTabIcons { AskAgents = asked.Add };
        static TabRef chat(string id) => new PluginDocumentTabRef("w", AcpContract.DocumentScheme, id);
        Require(icons.Decorate(chat("c1")) is null && asked.SequenceEqual(["w"]), "A restored tab with no known agent keeps the generic icon and asks the host once.");
        icons.Decorate(chat("c2"));
        Require(asked.Count == 1, "The host is asked once per workspace.");
        Require(icons.SetAgents("w", new Dictionary<string, string> { ["c1"] = "goose", ["c2"] = "mine" }) && !icons.SetAgents("w", new Dictionary<string, string> { ["c1"] = "goose" }),
            "Learning a chat's agent is a change (the Agent pane selects that agent's chip), even with no icon on disk; the same agent again is not.");
        Require(icons.SetIcons(new Dictionary<string, string> { ["goose"] = goose }), "Icons arriving for a chat's agent change its tab.");
        Require(icons.Decorate(chat("c1")) is { IconSvg: { } svg, Icon: null } && svg == goose, "A chat tab of a known agent carries that agent's SVG, drawn through currentColor in the tab's text color.");
        Require(icons.Decorate(chat("c2")) is null, "A custom agent, or one with no icon on disk, keeps the generic ACP icon.");
        Require(icons.Decorate(chat("unknown")) is null && icons.Decorate(new PluginDocumentTabRef("w", "other-scheme", "c1")) is null && icons.Decorate(new TerminalTabRef("w", "c1")) is null, "Other chats and other tabs are left alone.");
        Require(icons.SetIcons(new Dictionary<string, string> { ["goose"] = " " }) && icons.Decorate(chat("c1")) is null, "A blank icon is the generic one, never an empty slot.");
        Require(icons.SetAgent("w", "c3", "goose") && !icons.SetAgent("w", "c3", "goose"), "A new chat's agent is a change once, with or without a usable icon.");
        icons.SetIcons(new Dictionary<string, string> { ["goose"] = goose });
        Require(icons.SetAgent("w", "c1", "other") && icons.Decorate(chat("c1")) is null, "A chat moved to another agent follows that agent's icon.");
    }

    // The install confirmation shows the same facts as before in the overlay dialog: name and version, source, command, checksum, license, repository, the plain explanation and the not-recommended line.
    internal static void Confirmation()
    {
        var fixture = AcpRegistry.Parse(FixtureText())!;
        var goose = AcpRegistry.Plan(fixture, "goose", null, "darwin-aarch64")!;
        Require(Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Title(goose) == "Install goose 1.57.0?", "The dialog is titled with the agent and version.");
        var facts = Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Facts(goose);
        Require(facts.Select(fact => fact.Label).SequenceEqual(["Source", "Runs", "Checked", "SHA-256", "License", "Repository"]) && facts[1].Value == "./goose acp" && facts[2].Value == AcpRegistry.Sha256Verified, "A binary install lists source, command, checksum, license and repository.");
        Require(Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Facts(AcpRegistry.Plan(fixture, "pi-acp", null, "darwin-aarch64")!).Select(fact => fact.Label).SequenceEqual(["Source", "Runs", "Checked", "License", "Repository"]), "Facts the registry does not give are left out.");
        Require(Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Explanation(goose).Contains("SHA-256", StringComparison.Ordinal) && !Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Explanation(goose).Contains(AcpInstallPlan.NotRecommendedLine, StringComparison.Ordinal), "The explanation says what is verified, with no warning for a normal entry.");
        Require(Tereditor.Plugins.Acp.UI.AcpInstallConfirm.Explanation(AcpRegistry.Plan(fixture, "pi-acp", null, "darwin-aarch64")!).EndsWith(AcpInstallPlan.NotRecommendedLine, StringComparison.Ordinal), "A not-recommended agent adds the warning line.");
    }

    // The launcher: a left click starts the default agent, the right-click menu lists every agent with the default marked.
    internal static void Launcher()
    {
        var one = new AcpAgentEntry("a", "A", "a");
        var two = new AcpAgentEntry("b", "B", "b");
        var three = new AcpAgentEntry("c", "C", "c");
        var launcher = typeof(Tereditor.Plugins.Acp.UI.AcpLauncher);
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("b", [one, two, three]) is { Kind: "start", Agent.Id: "b" }, "A default that is configured starts at once, without the picker.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("", [one, two, three]) is { Kind: "ask", Agent: null }, "With no default and several agents the picker opens.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("", [one]) is { Kind: "start", Agent.Id: "a" }, "With no default the only agent starts.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("gone", [one, two]) is { Kind: "ask" } && Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("gone", [one]) is { Kind: "start", Agent.Id: "a" }, "A removed default falls back to today's behavior.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.Resolve("a", []) is { Kind: "none" }, "With no agent at all there is nothing to start.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.DefaultIsMissing("gone", [one]) && !Tereditor.Plugins.Acp.UI.AcpLauncher.DefaultIsMissing("a", [one]) && !Tereditor.Plugins.Acp.UI.AcpLauncher.DefaultIsMissing("", [one]), "Only a set default that no agent has counts as removed.");
        var menu = Tereditor.Plugins.Acp.UI.AcpLauncher.MenuEntries("b", [one, two, three]);
        Require(menu.Select(entry => entry.Agent.Id).SequenceEqual(["a", "b", "c"]) && menu.Where(entry => entry.IsDefault).Select(entry => entry.Agent.Id).SequenceEqual(["b"]), "The right-click menu lists every agent in order with the default marked.");
        Require(Tereditor.Plugins.Acp.UI.AcpLauncher.MenuEntries("gone", [one, two]).All(entry => !entry.IsDefault) && new Tereditor.Plugins.Acp.AcpSettings().DefaultAgent == "", "A removed default marks nothing, and no default is the empty string.");
        Require(launcher.IsSealed || launcher.IsAbstract, "The launcher decisions are static.");
    }

    private static string Dump(AcpSignInInfo info) =>
        string.Join('\n', info.Lines.Select(line => line.Kind + "|" + line.Display()).Concat([info.Why, info.AgentId]).Concat(info.Methods.Select(method => $"{method.Id}|{method.Name}|{method.Description}|{method.Label}|{method.CommandLine}")));

    private static void FakeGh(string directory, string body)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "gh");
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // Where an agent's sign-in can come from, found without reading a secret: names, existence of files, the GitHub CLI account and the agent's own answer.
    internal static async Task SignIn(string root)
    {
        const string Secret = "ghp_SENTINEL_do_not_leak_1234";
        var windows = OperatingSystem.IsWindows();
        var home = Path.Combine(root, "home");
        var logged = Path.Combine(root, "bin-logged");
        var stderrOnly = Path.Combine(root, "bin-old");
        var loggedOut = Path.Combine(root, "bin-out");
        var argsLog = Path.Combine(root, "gh-args.log");
        Directory.CreateDirectory(home);
        if (!windows)
        {
            // The fake gh records its arguments, prints the account line like gh does, and a token line that must never be read or shown.
            FakeGh(logged, $"echo \"$@\" >> '{argsLog}'\necho 'github.com'\necho '  ✓ Logged in to github.com account octocat (keyring)'\necho '  - Token: {Secret}'\n");
            FakeGh(stderrOnly, $"echo \"$@\" >> '{argsLog}'\necho 'github.com' >&2\necho '  ✓ Logged in to github.com as olduser (keyring)' >&2\necho '  - Token: {Secret}' >&2\n");
            FakeGh(loggedOut, $"echo \"$@\" >> '{argsLog}'\necho 'You are not logged into any GitHub hosts. To log in, run: gh auth login' >&2\nexit 1\n");
        }
        Func<string?, Func<string, string?>> shell = path => name => name switch { "GH_TOKEN" => Secret, "PATH" => path, _ => null };
        Func<string?, Func<string, string?>> clean = path => name => name == "PATH" ? path : null;
        var copilot = new AcpAgentEntry("github-copilot-cli", "GitHub Copilot", "copilot") { Origin = "registry" };
        var ct = CancellationToken.None;
        var secrets = new List<string>();

        // The shell's GH_TOKEN comes first; before the agent has answered, the keychain item is not even mentioned, and the reason says so.
        var info = await new AcpSignIn(shell(logged), home).ResolveAsync(copilot, null, false, ct);
        secrets.Add(Dump(info));
        Require(info.Lines[0] is { Kind: "env", Text: "GH_TOKEN in your shell", CheckedFirst: true } && info.Lines[0].Display() == "GH_TOKEN in your shell (checked first)", "A present variable shows by name, marked as checked first.");
        Require(info.Why.Contains("COPILOT_GITHUB_TOKEN, GITHUB_TOKEN are not set", StringComparison.Ordinal) && info.Why.Contains("not looked up", StringComparison.Ordinal) && info.Why.Contains("checks them in this order: COPILOT_GITHUB_TOKEN, GH_TOKEN, GITHUB_TOKEN, stored login, GitHub CLI", StringComparison.Ordinal) && info.Why.Contains("has not told us which one it used", StringComparison.Ordinal), "The reason lists what is not set, why the keychain is skipped and the agent's order, and does not claim a winner.");
        Require(!info.Lines.Any(line => line.Kind == "stored"), "No stored-login line before the agent has run.");
        if (!windows)
        {
            Require(info.Lines.Select(line => line.Display()).SequenceEqual(["GH_TOKEN in your shell (checked first)", "GitHub CLI account octocat"]), "The GitHub CLI account follows the variable, unmarked.");
            Require(info.Why.Contains("GitHub CLI account octocat is used by Copilot as the last fallback", StringComparison.Ordinal), "The reason says the CLI account is the last fallback.");
        }

        // A variable set in the agent's own settings is read before the shell's, and the order is the agent's.
        var own = copilot with { Env = new Dictionary<string, string> { ["COPILOT_GITHUB_TOKEN"] = Secret } };
        info = await new AcpSignIn(shell(logged), home).ResolveAsync(own, null, false, ct);
        secrets.Add(Dump(info));
        Require(info.Lines.Take(2).Select(line => line.Display()).SequenceEqual(["COPILOT_GITHUB_TOKEN in this agent's settings (checked first)", "GH_TOKEN in your shell"]), "The agent's own variable comes first in the order and is the one marked.");

        // Once the agent has answered, the stored login shows as maybe there; the line that may win is not marked after it.
        var (started, fake) = await Started(AcpOffer.Copilot);
        var answer = new AcpAnswer(started.Agent!.AuthMethods, []);
        await started.DisposeAsync();
        info = await new AcpSignIn(clean(logged), home).ResolveAsync(copilot, answer, false, ct);
        secrets.Add(Dump(info));
        Require(info.Lines[0] is { Kind: "stored", CheckedFirst: false } && info.Lines[0].Text == "A stored login, if you ran `copilot login`", "After the agent answered, the stored login shows as something that may be there, not as found.");
        Require(info.Lines.All(line => !line.CheckedFirst), "Nothing is marked when an earlier source may be the one in use.");
        Require(info.Lines[^1] is { Kind: "agent" } last && last.Text == "The agent offers this sign-in: Log in with Copilot CLI (Copilot Login)", "The agent's own sign-in is listed with its terminal label.");
        Require(info.Methods.Single() is { Id: "copilot-login", Label: "Copilot Login", CommandLine: "/path/copilot login" } && info.Terminal is not null, "Copilot's method has no type but carries a terminal login; its command line is the exact one.");
        info = await new AcpSignIn(clean(logged), home).ResolveAsync(copilot, null, true, ct);
        Require(info.Lines[0].Kind == "stored", "A failed start also makes the stored login show.");

        // The GitHub CLI: status on stdout or on stderr, a logged-out answer, and no gh at all. The account name is all that is read.
        if (!windows)
        {
            info = await new AcpSignIn(clean(stderrOnly), home).ResolveAsync(copilot, null, false, ct);
            secrets.Add(Dump(info));
            Require(info.Lines.Single() is { Kind: "gh", Text: "GitHub CLI account olduser", CheckedFirst: true }, "An older gh that prints on stderr is read the same way, and the CLI is first when nothing else is there.");
            info = await new AcpSignIn(clean(loggedOut), home).ResolveAsync(copilot, null, false, ct);
            Require(info.Lines.Single().Kind == "none" && info.Why.Contains("no GitHub CLI login was found", StringComparison.Ordinal), "A logged-out gh adds no line and says so.");
        }
        info = await new AcpSignIn(clean(Path.Combine(root, "nothing")), home).ResolveAsync(copilot, null, false, ct);
        Require(info.Lines.Single().Kind == "none" && info.Why.Contains("(gh) was not found", StringComparison.Ordinal), "Without gh on the path the reason says it was not found.");

        // Your own model provider needs no login; only the variable's name is shown.
        info = await new AcpSignIn(name => name switch { "COPILOT_PROVIDER_BASE_URL" => "http://provider.example/secret-path", "PATH" => Path.Combine(root, "nothing"), _ => null }, home).ResolveAsync(copilot, null, false, ct);
        secrets.Add(Dump(info));
        Require(info.Lines[0] is { Kind: "provider", Text: "Your own model provider (COPILOT_PROVIDER_BASE_URL): no account login is needed" } && !Dump(info).Contains("secret-path", StringComparison.Ordinal), "A provider variable shows by name and no GitHub login is asked.");

        // An unknown agent: only credential-like variables of its own entry, no order claimed, and the GitHub CLI is not asked.
        var asked = File.Exists(argsLog) ? File.ReadAllLines(argsLog).Length : 0;
        var custom = new AcpAgentEntry("custom-x", "X", "/bin/x") { Env = new Dictionary<string, string> { ["X_API_KEY"] = Secret, ["PLAIN"] = "1" } };
        info = await new AcpSignIn(shell(logged), home).ResolveAsync(custom, null, false, ct);
        secrets.Add(Dump(info));
        Require(info.Lines.Single() is { Kind: "env", Text: "X_API_KEY in this agent's settings", CheckedFirst: false } && (File.Exists(argsLog) ? File.ReadAllLines(argsLog).Length : 0) == asked, "An unknown agent shows only its own credential-like variables, unmarked, and does not start gh.");

        // A credential file: only whether it exists is read, never what is in it.
        var table = new Dictionary<string, AcpCredentialFacts> { ["fake"] = new("Fake") { EnvNames = ["FAKE_TOKEN"], CredentialFiles = [".fake/auth.json"], KnownOrder = true } };
        var fakeEntry = new AcpAgentEntry("fake", "Fake", "/bin/fake");
        info = await new AcpSignIn(clean(null), home, table).ResolveAsync(fakeEntry, null, false, ct);
        Require(info.Lines.Single().Kind == "none" && info.Why.Contains("no stored login file at ~/.fake/auth.json", StringComparison.Ordinal), "A missing credential file is said in the reason.");
        Directory.CreateDirectory(Path.Combine(home, ".fake"));
        File.WriteAllText(Path.Combine(home, ".fake", "auth.json"), "{\"token\":\"" + Secret + "\"}");
        info = await new AcpSignIn(clean(null), home, table).ResolveAsync(fakeEntry, null, false, ct);
        secrets.Add(Dump(info));
        Require(info.Lines.Single() is { Kind: "stored", Text: "A stored login file (~/.fake/auth.json)", CheckedFirst: true }, "An existing credential file shows by path and is checked first.");

        // authMethods: with a type, the agent program runs again with the method's arguments and variable; an agent-type method has no terminal line.
        var typed = new AcpFakeAgent { TerminalType = true, AuthStatus = true, AuthRequired = true };
        var captured = new List<string>();
        var noticeEntry = new AcpAgentEntry("custom-typed", "Typed", "/bin/fake-agent") { Args = ["acp"] };
        AcpAnswer? seen = null;
        var detector = new AcpSignIn(clean(null), home);
        await using var failing = new AcpChatSession("ws", "chat-auth", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(typed)), _ => { }, captured.Add, null,
            got => seen = got, () => detector.ResolveAsync(noticeEntry, seen, false, ct));
        failing.Begin();
        await failing.StartAsync(null);
        var expectedCommand = windows ? "/bin/fake-agent acp login --web" : "FAKE_LOGIN_MODE='it'\\''s web' /bin/fake-agent acp login --web";
        Require(failing.Header.Status == ChatStatus.Failed && typed.Methods.Contains("auth/status"), "A not signed-in agent fails the start, and auth/status is asked because the agent advertised it.");
        var notice = Items(failing).OfType<ChatNoticeItem>().Single(item => item.Category == ChatNoticeKinds.Failure);
        var terminalButton = notice.Requests.Select(request => AcpChatSignIn.Decode(request.Request)).Single(sign => sign?.Kind == AcpChatSignIn.TerminalKind)!;
        Require(notice.Requests.Any(request => request.Label == "Run in terminal") && terminalButton is { WorkspaceId: "ws", ChatId: "chat-auth", AgentId: "custom-typed" } && (windows || terminalButton.Value == expectedCommand) && notice.Text.Contains("Run in terminal opens a terminal tab with: ", StringComparison.Ordinal),
            "The failure card carries the exact terminal command as its button, and says it.");
        Require(notice.Text.Contains("Signs in with:", StringComparison.Ordinal) && notice.Text.Contains("- The agent offers this sign-in: Sign in in a terminal", StringComparison.Ordinal) && notice.Text.Contains("- The agent says it uses: octocat", StringComparison.Ordinal) && notice.Text.Contains("- The agent says it uses: second-account", StringComparison.Ordinal) && notice.Text.Contains("- The agent offers this sign-in: Let the agent do it", StringComparison.Ordinal) && notice.Text.Contains("Why:", StringComparison.Ordinal), "The failure card lists where the sign-in comes from, with the agent's own methods and accounts.");
        info = await detector.ResolveAsync(noticeEntry, seen, false, ct);
        Require(info.Methods.Count == 2 && info.Methods[1].CommandLine is null && info.Terminal!.Id == "term", "Only the terminal-type method has a command line.");
        secrets.Add(notice.Text + "\n" + terminalButton.Value + "\n" + string.Join('\n', captured));
        Require(typed.ClientCapabilities?["auth"]?["terminal"]?.GetValue<bool>() == true, "initialize says the client can run a terminal sign-in (clientCapabilities.auth.terminal).");

        // A sign-in the agent does itself gets its own button, on the card and in the settings; a terminal one does not (the protocol forbids sending it to authenticate).
        Require(info.Methods.Single(method => method.Id == "agent-login").Authenticate && !info.Methods.Single(method => method.Id == "term").Authenticate && info.Authenticable.Single().Id == "agent-login", "Only the agent-type method is offered as a Sign in button.");
        Require(notice.Requests.Select(request => request.Label).SequenceEqual(["Let the agent do it", "Run in terminal", "Try again"])
            && AcpChatSignIn.Decode(notice.Requests[0].Request) == new AcpChatSignIn(AcpChatSignIn.AuthenticateKind, "ws", "chat-auth", "custom-typed", "agent-login")
            && AcpChatSignIn.Decode(notice.Requests[2].Request) == new AcpChatSignIn(AcpChatSignIn.RetryKind, "ws", "chat-auth", "custom-typed", "")
            && notice.Text.Contains("Choose a sign-in below", StringComparison.Ordinal), "The failure card has a Sign in with button for the agent's own method (naming the chat and the method id), the terminal and Try again.");
        Require(AcpChatSignIn.Decode("acp-sign-in\nauthenticate\nws\nchat\nagent\n") is null && AcpChatSignIn.Decode("agent\nmethod") is null, "A card button without its method, or in another form, is not understood.");
        Require(AcpAuthenticateParams.Decode("nonsense") is null && AcpAuthenticateParams.Decode("a\nb\nc") is null, "A request that is not an agent and a method is not understood.");

        // authenticate sends exactly the method id of an offered agent-type method; a terminal method, an unknown id and an agent that fails are refused or reported.
        var signer = new AcpFakeAgent { TerminalType = true };
        await AcpAuthenticate.RunAsync(new FakeTransport(signer), "agent-login", ct);
        Require(signer.Methods.SequenceEqual(["initialize", "authenticate"]) && signer.Last["authenticate"]!.AsObject().Count == 1 && signer.Last["authenticate"]!["methodId"]!.GetValue<string>() == "agent-login", "authenticate carries only the methodId of the chosen method, after initialize and nothing else.");
        foreach (var refused in new[] { "term", "missing" })
        {
            var other = new AcpFakeAgent { TerminalType = true };
            string? refusal = null;
            try { await AcpAuthenticate.RunAsync(new FakeTransport(other), refused, ct); }
            catch (InvalidOperationException error) { refusal = error.Message; }
            Require(refusal is not null && !other.Methods.Contains("authenticate"), "A terminal method or an id the agent did not offer is never sent to authenticate: " + refused);
        }

        // An agent that refuses with another code but the words Junie uses still gets the card.
        var junie = new AcpFakeAgent { TerminalType = true, AuthRequired = true, AuthRequiredOtherCode = true };
        var junieEntry = new AcpAgentEntry("junie", "Junie", "/bin/junie");
        AcpAnswer? junieSeen = null;
        await using var junieSession = new AcpChatSession("ws", "chat-junie", "/work", () => Task.FromResult<IAcpTransport>(new FakeTransport(junie)), _ => { }, _ => { }, null,
            got => junieSeen = got, () => new AcpSignIn(clean(null), home).ResolveAsync(junieEntry, junieSeen, false, ct));
        junieSession.Begin();
        await junieSession.StartAsync(null);
        Require(Items(junieSession).OfType<ChatNoticeItem>().Single(item => item.Category == ChatNoticeKinds.Failure).Requests.Count(request => request.Label.Length > 0 && request.Request.Contains("authenticate", StringComparison.Ordinal)) == 1 && junieSession.Header.Status == ChatStatus.Failed, "An agent that refuses with other words than -32000 still gets the sign-in buttons.");

        // An agent that does not advertise auth/status is never asked it.
        Require(!fake.Methods.Contains("auth/status"), "Copilot's initialize does not advertise auth/status, so it is not asked.");

        if (!windows)
            Require(File.ReadAllLines(argsLog).Length > 0 && File.ReadAllLines(argsLog).All(argsLine => argsLine == "auth status --hostname github.com"), "gh was run only as auth status for github.com: never auth token, and no keychain tool at all.");
        Require(secrets.All(text => !text.Contains(Secret, StringComparison.Ordinal)), "No token value shows in a line, a reason, a method, the failure card, its command or the log.");
    }

    // Settings > ACP: the refresh mark on an installed row with a newer registry version is a real button. A press (through the pointer, as a user does it) asks the host to
    // plan and install that agent only, the row says Updating… while the host works and shows the new version after; a failure shows its reason on the row and the button returns.
    private class UpdateHost : System.Reflection.DispatchProxy
    {
        internal static List<string> Requests = [];
        internal static TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal static bool Fail;
        private static AcpAgentList current = new([]);
        // The page's subscription to children coming and going, and the child serving each agent in the list it reads.
        internal static Action<AcpNoParams>? ChildrenChanged;
        internal static Dictionary<string, (string Plugin, string Label)> Served = [];
        internal static IReadOnlyList<AcpChildRegistration> Registrations = [];

        // What the next registry read does: it waits for the gate when there is one, then returns or throws.
        internal static TaskCompletionSource? RegistryGate;
        internal static Exception? RegistryFailure;

        internal static Avalonia.Controls.Control Create(out AcpSettingsViewHandle handle)
        {
            Requests = [];
            (RegistryGate, RegistryFailure, Served, Registrations) = (null, null, [], []);
            Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            current = new([
                new AcpAgentEntry("junie", "Junie", "npx") { Origin = "registry", Version = "4020.10.0" },
                new AcpAgentEntry("github-copilot-cli", "GitHub Copilot", "npx") { Origin = "registry", Version = "1.0.112" }]);
            var view = new Tereditor.Plugins.Acp.UI.AcpSettingsView(Create<IPluginUIContext, UpdateHost>());
            handle = new(view);
            return view;
        }

        // A page over the given installs and registry, for the detail-page checks and renders.
        internal static Avalonia.Controls.Control CreateWith(IReadOnlyList<AcpAgentEntry> entries, AcpRegistryView registry)
        {
            Requests = [];
            Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            current = new([.. entries]);
            Served = [];
            Registrations = [];
            registryView = registry;
            return new Tereditor.Plugins.Acp.UI.AcpSettingsView(Create<IPluginUIContext, UpdateHost>());
        }

        private static AcpRegistryView registryView = new([
            new("junie", "Junie", "4100.8.0", "JetBrains agent") { Installable = true, Kinds = ["npx"] },
            new("github-copilot-cli", "GitHub Copilot", "1.0.112", "GitHub agent") { Installable = true, Kinds = ["npx"] }], "built-in");

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Id": return AcpManifest.Id;
                // No workspace is open: the sign-in section of a served agent says so and asks its child nothing.
                case "Host":
                    return new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>>(), null, null, null, null!,
                    new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), [], null);
                case "Settings": return new AcpSettings();
                case "OnSettings": return new Stop();
                case "Subscribe": ChildrenChanged = (Action<AcpNoParams>)args![1]!; return new Stop();
                case "OpenSettings": lock (Requests) Requests.Add("open " + (string)args![0]!); return null;
                case "Notify": throw new InvalidOperationException("acp: the page reported an error instead of showing it on the row: " + string.Join(" / ", args!.OfType<string>()));
                case "RequestAsync":
                    {
                        var name = ((PluginMethodSpec)args![0]!).Name;
                        object result;
                        switch (name)
                        {
                            case "agents":
                                result = current with
                                {
                                    Children = Served.ToDictionary(pair => pair.Key, pair => pair.Value.Label),
                                    ChildPlugins = Served.ToDictionary(pair => pair.Key, pair => pair.Value.Plugin),
                                    ChildRegistrations = Registrations
                                };
                                break;
                            case "registry":
                                lock (Requests) if (((AcpRegistryParams)args[1]!).Refresh) Requests.Add("registry");
                                if (RegistryGate is { } gate && !gate.Task.Wait(TimeSpan.FromSeconds(20))) throw new InvalidOperationException("acp: the check never released the registry read");
                                if (RegistryFailure is { } failure) throw failure;
                                result = registryView;
                                break;
                            case "installPlan":
                                {
                                    var id = ((AcpInstallPlanParams)args[1]!).AgentId;
                                    lock (Requests) Requests.Add("plan " + id);
                                    result = new AcpInstallPlan(id, id, id == "junie" ? "4100.8.0" : "1.0.112", "npx");
                                    break;
                                }
                            case "install":
                                {
                                    var request = (AcpInstallRequest)args[1]!;
                                    lock (Requests) Requests.Add($"install {request.AgentId} {request.Version} {request.Kind} {request.Confirmed}");
                                    if (!Gate.Task.Wait(TimeSpan.FromSeconds(20))) throw new InvalidOperationException("acp: the check never released the install of " + request.AgentId);
                                    if (Fail) throw new InvalidOperationException("The download failed.");
                                    current = new([.. current.Agents.Select(entry => entry.Id == request.AgentId ? entry with { Version = request.Version } : entry)]);
                                    result = current;
                                    break;
                                }
                            case "addAgent":
                                {
                                    var saved = (AcpAgentEntry)args[1]!;
                                    lock (Requests) Requests.Add($"save {saved.Id} {saved.Enabled}");
                                    result = current = new([.. current.Agents.Select(entry => entry.Id == saved.Id ? saved : entry)]);
                                    break;
                                }
                            case "removeAgent":
                                {
                                    var id = ((AcpChooseParams)args[1]!).AgentId;
                                    lock (Requests) Requests.Add("remove " + id);
                                    result = current = new([.. current.Agents.Where(entry => entry.Id != id)]);
                                    break;
                                }
                            default: throw new NotSupportedException(name);
                        }
                        return Activator.CreateInstance(method.ReturnType, result);
                    }
                default: throw new NotSupportedException(method.Name);
            }
        }

        private sealed class Stop : IDisposable { public void Dispose() { } }
    }

    private sealed record AcpSettingsViewHandle(Tereditor.Plugins.Acp.UI.AcpSettingsView View);

    // Settings > ACP detail pages, light and dark, one fixture each: a registry install whose source names its version shows that version once;
    // a source without a version keeps the Version line; an install behind the registry names both versions. Saves each window as a PNG
    // (printed as RENDER paths; kept with TEREDITOR_CHECKS_KEEP=1).
    internal static void DetailPages()
    {
        UiChecks.EnsureHeadlessApp();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
        var application = Avalonia.Application.Current!;
        var original = Ui.Theme;
        var variant = application.RequestedThemeVariant;
        var problems = new List<string>();
        try
        {
            var copilot = new AcpAgentEntry("github-copilot-cli", "GitHub Copilot", "npx") { Origin = "registry", Version = "1.0.121", Source = "@github/copilot@1.0.121", Args = ["-y", "@github/copilot@1.0.121"] };
            var goose = new AcpAgentEntry("goose", "goose", "/x/goose") { Origin = "registry", Version = "1.57.0", Source = "https://example.invalid/goose/latest/goose.tar.bz2" };
            var junie = new AcpAgentEntry("junie", "Junie", "npx") { Origin = "registry", Version = "4020.10.0", Source = "@jetbrains/junie@4020.10.0", Args = ["-y", "@jetbrains/junie@4020.10.0"] };
            var legacy = new AcpAgentEntry("pi-acp", "Pi", "npx") { Origin = "registry", Version = "0.0.1", Args = ["-y", "pi-acp@0.0.1"] };
            var registry = new AcpRegistryView([
                new("github-copilot-cli", "GitHub Copilot", "1.0.121", "GitHub agent") { Installable = true, Kinds = ["npx"] },
                new("goose", "goose", "1.57.0", "Goose agent") { Installable = true, Kinds = ["binary"] },
                new("junie", "Junie", "4100.8.0", "JetBrains agent") { Installable = true, Kinds = ["npx"] },
                new("pi-acp", "Pi", "0.0.1", "Pi agent") { Installable = true, Kinds = ["npx"] }], "built-in");
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                foreach (var (entry, expectation) in new (AcpAgentEntry Entry, Func<List<string>, string?> Check)[]
                {
                    (copilot, texts => !texts.Contains("Version 1.0.121") && texts.Any(text => text.Contains("Source: @github/copilot@1.0.121", StringComparison.Ordinal)) ? null : "the source names the version and there is no Version line"),
                    (goose, texts => texts.Contains("Version 1.57.0") && texts.Sum(text => text.Split("1.57.0").Length - 1) == 1 ? null : "a source without a version keeps the Version line"),
                    (junie, texts => texts.Any(text => text.Contains("Installed 4020.10.0. Version 4100.8.0 is available.", StringComparison.Ordinal)) ? null : "an update names the installed and the available version"),
                    (legacy, texts => texts.Contains("Version 0.0.1") ? null : "an install with no source to name the version keeps the Version line"),
                })
                {
                    var view = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.CreateWith([entry], registry);
                    var window = new Avalonia.Controls.Window { Width = 900, Height = 620, Background = Ui.Surface, Content = view };
                    window.Show();
                    void Settle() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
                    var pane = "AcpAgentDetail_" + entry.Id;
                    // The agent list arrives from the host on a pool thread and is applied on the dispatcher, so wait for the pane with a generous bound.
                    for (var tries = 0; tries < 3000 && view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().All(control => control.Name != pane); tries++) { Settle(); Thread.Sleep(10); }
                    Settle();
                    var panel = view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().FirstOrDefault(control => control.Name == pane);
                    var texts = panel?.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Select(text => text.Text ?? "").ToList() ?? [];
                    var picture = CheckRoot.Artifact("acp-detail", $"{entry.Id}-{theme}.png");
                    using (var frame = window.CaptureRenderedFrame()) frame?.Save(picture, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                    Console.WriteLine("RENDER " + picture);
                    window.Close();
                    var problem = panel is null
                        ? "the detail page is not shown; named: " + string.Join(",", view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Select(control => control.Name).Where(name => name?.StartsWith("Acp", StringComparison.Ordinal) == true))
                        : expectation(texts);
                    if (problem is not null) problems.Add($"{theme} {entry.Id}: {problem}. Texts: {string.Join(" | ", texts)}");
                }
            }
        }
        finally
        {
            application.RequestedThemeVariant = variant;
            Ui.Apply(original);
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
        Require(problems.Count == 0, "The ACP detail pages: " + string.Join(" / ", problems));
    }

    internal static void UpdateButton()
    {
        UiChecks.EnsureHeadlessApp();
        // As in the app, continuations of the page's async work return to the dispatcher; without this they run on the pool. The caller blocks on the
        // async checks that follow, so the previous context is restored before returning (a dispatcher context nobody pumps would deadlock them).
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
        try { UpdateRounds(); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static void UpdateRounds()
    {
        foreach (var fail in new[] { false, true })
        {
            var view = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.Create(out _);
            UpdateHost.Fail = fail;
            view.Confirm = _ => Task.FromResult(true);
            var window = new Avalonia.Controls.Window { Width = 900, Height = 600, Content = view };
            window.Show();
            void Settle() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            void Until(Func<bool> done, string what)
            {
                phase = "UpdateButton waiting for: " + what;
                for (var tries = 0; tries < 500 && !done(); tries++) { Settle(); Thread.Sleep(10); }
                Require(done(), what);
            }
            T? Named<T>(string name) where T : Avalonia.Controls.Control => view.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
            string[] Seen() { lock (UpdateHost.Requests) return [.. UpdateHost.Requests]; }
            try
            {
                Until(() => Named<Avalonia.Controls.Button>("AcpUpdate_junie") is not null, "an installed agent with a newer registry version shows the update button");
                Require(Named<Avalonia.Controls.Button>("AcpUpdate_github-copilot-cli") is null, "an agent without a newer version has no update button");
                Require(Seen().Length == 0, "nothing is requested before a press");
                var button = Named<Avalonia.Controls.Button>("AcpUpdate_junie")!;
                Require(Avalonia.Controls.ToolTip.GetTip(button) as string == "Update to 4100.8.0", "the update button's tooltip names the version");
                var at = Avalonia.VisualExtensions.TranslatePoint(button, new Avalonia.Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, Avalonia.Input.MouseButton.Left);
                window.MouseUp(at, Avalonia.Input.MouseButton.Left);
                Until(() => Named<Avalonia.Controls.TextBlock>("AcpUpdating_junie") is not null && Seen().Contains("install junie 4100.8.0 npx True"), "a press asks the host to install the update and the row says Updating…");
                Require(Named<Avalonia.Controls.Button>("AcpUpdate_junie") is null && Named<Avalonia.Controls.Button>("AcpUpdate_github-copilot-cli") is null, "the button is gone while updating");
                UpdateHost.Gate.SetResult();
                if (!fail)
                {
                    Until(() => Named<Avalonia.Controls.TextBlock>("MasterNote_junie")?.Text == "v4100.8.0" && Named<Avalonia.Controls.TextBlock>("AcpUpdating_junie") is null, "the row shows the new version when the update is done");
                    Require(Named<Avalonia.Controls.Button>("AcpUpdate_junie") is null, "no update is offered after the update");
                    Require(Seen().SequenceEqual(["plan junie", "install junie 4100.8.0 npx True"]), "exactly one plan and one install were requested, for that agent only: " + string.Join(", ", Seen()));
                }
                else
                {
                    Until(() => Named<Avalonia.Controls.TextBlock>("AcpUpdating_junie") is null && view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Any(text => text.Text == "Update failed: The download failed."), "a failed update shows its reason on the row");
                    Require(Named<Avalonia.Controls.TextBlock>("MasterNote_junie")?.Text == "v4020.10.0" && Named<Avalonia.Controls.Button>("AcpUpdate_junie") is not null && Named<Avalonia.Controls.Control>("MasterProblem_junie") is not null, "after a failure the old version stays, the problem dot shows and the update button is back");
                }
            }
            finally { window.Close(); }
        }
    }

    // Settings > ACP: the refresh button on the registry's status line turns while the registry is fetched, takes one press at a time, stops on
    // success, failure and cancel, and moves nothing while it turns. A failure says so in text.
    internal static void RegistryRefresh()
    {
        UiChecks.EnsureHeadlessApp();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
        try { RegistryRefreshRounds(); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static void RegistryRefreshRounds()
    {
        SettingsCardLayout.Check("acp", UpdateHost.Create(out _), "AcpAddCustom", "AcpAgentsRail", () => Avalonia.Threading.Dispatcher.UIThread.RunJobs());
        var view = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.Create(out _);
        var first = UpdateHost.RegistryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Avalonia.Controls.Window { Width = 900, Height = 600, Content = view };
        window.Show();
        T? Named<T>(string name) where T : Avalonia.Controls.Control => view.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
        void Until(Func<bool> done, string what)
        {
            phase = "RegistryRefresh waiting for: " + what;
            E2E.E2eWorkspace.Until(() => { window.UpdateLayout(); return done(); }, what);
        }
        int Reads() { lock (UpdateHost.Requests) return UpdateHost.Requests.Count(request => request == "registry"); }
        try
        {
            var button = Named<Tereditor.Plugins.Agent.UI.RefreshButton>("AcpRefresh")!;
            var status = Named<Avalonia.Controls.TextBlock>("AcpRegistryStatus")!;
            Require(button.Turning && button.Work is not null && status.Text == "Loading the registry…", "the first read turns the icon and, with nothing to show, says that it loads");
            first.SetResult();
            Until(() => !button.Turning && status.Text == "Built-in list" && Named<Avalonia.Controls.Control>("MasterRow_junie") is not null, "the icon stops when the registry is read");

            const string Tip = "Refresh the agent registry";
            Require(Avalonia.Controls.ToolTip.GetTip(button) as string == Tip && Avalonia.Automation.AutomationProperties.GetName(button) == Tip, "the idle button says what it refreshes");
            Avalonia.Rect Bounds(Avalonia.Controls.Control control) => new(Avalonia.VisualExtensions.TranslatePoint(control, new Avalonia.Point(0, 0), window)!.Value, control.Bounds.Size);
            string Layout() => string.Join(" ", new[] { "AcpRegistryStatus", "AcpRefresh", "AcpAgents", "AcpAgentsRail", "AcpSearch", "MasterRow_junie", "AcpAddCustom" }.Select(name => $"{name}={Bounds(Named<Avalonia.Controls.Control>(name)!)}"));
            window.UpdateLayout();
            var (still, line, row) = (Layout(), Bounds(status), Bounds(button));
            Require(row.Left >= line.Right && row.Center.Y > line.Top && row.Center.Y < line.Bottom, $"the button is on the status line's row, after its text: {line} {row}");
            void Press()
            {
                var at = Bounds(button).Center;
                window.MouseDown(at, Avalonia.Input.MouseButton.Left);
                window.MouseUp(at, Avalonia.Input.MouseButton.Left);
            }

            var rounds = new (string Name, Exception? Failure, string Status)[]
            {
                ("success", null, "Built-in list"),
                ("failure", new InvalidOperationException("The network is down."), "Built-in list. Couldn't refresh: The network is down."),
                ("cancel", new OperationCanceledException(), "Built-in list. Couldn't refresh: The network is down."),
                ("success after a failure", null, "Built-in list")
            };
            foreach (var (name, failure, after) in rounds)
            {
                var gate = UpdateHost.RegistryGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                UpdateHost.RegistryFailure = failure;
                var (asked, shown) = (Reads(), status.Text);
                Press();
                Until(() => Reads() == asked + 1, name + ": a press asks the host to fetch the registry");
                Press();
                Require(button.Turning && button.Work == "Refreshing the agent registry" && Avalonia.Automation.AutomationProperties.GetName(button) == button.Work && Avalonia.Controls.ToolTip.GetTip(button) as string == button.Work, name + ": the icon turns and says what it refreshes");
                Require(status.Text == shown && !view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Any(text => text.Text?.Contains("Refreshing", StringComparison.Ordinal) == true), name + ": no text repeats the icon");
                window.UpdateLayout();
                // After a failure the status line is longer, so its own width differs; every place stays.
                if (shown == "Built-in list") Require(Layout() == still, $"{name}: nothing moves while the icon turns: {still} / {Layout()}");
                Require(Bounds(button) == row, name + ": the button stays put");
                gate.SetResult();
                Until(() => button.Work is null && !button.Turning, name + ": the icon stops");
                Require(Reads() == asked + 1, name + ": the second press started nothing");
                Require(status.Text == after, $"{name}: the status line reads '{after}', not '{status.Text}'");
                Require(Bounds(button) == row, name + ": the button is where it was");
            }
        }
        finally { window.Close(); }
    }

    // Settings > ACP: an agent a child plugin serves cannot be removed, neither under the pane nor in the row's menu, and both say why. The page
    // links to the plugin and follows as soon as the plugin is off.
    internal static void ServedAgents()
    {
        UiChecks.EnsureHeadlessApp();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
        var opened = new List<Avalonia.Controls.ContextMenu>();
        using var watch = Avalonia.Controls.ContextMenu.IsOpenProperty.Changed.Subscribe(new Watch(opened));
        try { ServedAgentRounds(opened); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    // Settings > ACP: an agent a child plugin serves collapses to at most one handoff row that says where to configure it and links to that
    // plugin's own Settings page; turning the plugin off brings back the generic ACP settings and Remove… at once.
    private static void ServedAgentRounds(List<Avalonia.Controls.ContextMenu> opened)
    {
        var registry = new AcpRegistryView([
            new("antigravity-acp", "Google Antigravity", "1.6.4", "Antigravity agent") { Installable = true, Kinds = ["binary"] }
        ], "built-in");
        var view = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.CreateWith(
            [
                new AcpAgentEntry("freehand", "Freehand", "/x/freehand") { Args = ["acp"] },
                new AcpAgentEntry("agy-one", "Antigravity One", "/x/agy1") { Args = ["acp"] },
                new AcpAgentEntry("agy-two", "Antigravity Two", "/x/agy2") { Args = ["acp"] },
                new AcpAgentEntry("plain", "Plain", "/x/plain")
            ], registry);
        UpdateHost.Served = new()
        {
            ["freehand"] = ("freehand", "Freehand"),
            ["agy-one"] = (AntigravityManifest.Id, "Google Antigravity"),
            ["agy-two"] = (AntigravityManifest.Id, "Google Antigravity")
        };
        UpdateHost.Registrations =
        [
            new("freehand", "Freehand", ["freehand"]),
            new(AntigravityManifest.Id, "Google Antigravity", ["antigravity-acp"])
        ];
        var window = new Avalonia.Controls.Window { Width = 900, Height = 900, Content = view };
        window.Show();
        T? Named<T>(string name) where T : Avalonia.Controls.Control => view.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
        void Until(Func<bool> done, string what)
        {
            phase = "ServedAgents waiting for: " + what;
            E2E.E2eWorkspace.Until(() => { window.UpdateLayout(); return done(); }, what);
        }
        void Click(Avalonia.Controls.Control control, Avalonia.Input.MouseButton mouse = Avalonia.Input.MouseButton.Left)
        {
            control.BringIntoView();
            window.UpdateLayout();
            var at = Avalonia.VisualExtensions.TranslatePoint(control, new Avalonia.Point(Math.Min(40, control.Bounds.Width / 2), control.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, mouse);
            window.MouseUp(at, mouse);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        Avalonia.Controls.ContextMenu RowMenuOf(string rowId)
        {
            foreach (var menu in opened) menu.Close();
            opened.Clear();
            Click(Named<Avalonia.Controls.Control>("MasterRow_" + rowId)!, Avalonia.Input.MouseButton.Right);
            return opened.Single();
        }
        void Pane(string id) => Until(() => Named<Avalonia.Controls.Control>("AcpAgentDetail_" + id) is not null, "the pane of " + id);
        try
        {
            Until(() => Named<Avalonia.Controls.Control>("MasterRow_child:freehand") is not null && Named<Avalonia.Controls.Control>("MasterRow_child:antigravity") is not null, "active child plugins appear as handoff rows");
            // At most one row per child plugin, even with two configured entries AND an uninstalled registry entry.
            Require(Named<Avalonia.Controls.Control>("MasterRow_freehand") is null && Named<Avalonia.Controls.Control>("MasterRow_agy-one") is null
                && Named<Avalonia.Controls.Control>("MasterRow_agy-two") is null && Named<Avalonia.Controls.Control>("MasterRow_registry:antigravity-acp") is null,
                "child-served agents do not duplicate as generic installed or registry rows");
            Require(view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Count(control => control.Name == "MasterRow_child:antigravity") == 1,
                "Settings › ACP keeps at most one row for Antigravity");

            Click(Named<Avalonia.Controls.Control>("MasterRow_child:freehand")!);
            Until(() => Named<Avalonia.Controls.Control>("AcpChildSettingsPane_freehand") is not null, "the handoff pane of Freehand");
            Require(Named<Avalonia.Controls.Control>("AcpEnabled") is null && Named<Avalonia.Controls.Control>("AcpCommand") is null && Named<Avalonia.Controls.Control>("AcpRemove") is null,
                "Settings › ACP shows no generic configuration controls for a child-served agent");
            Click(Named<Avalonia.Controls.Button>("AcpOpenChildSettings")!);
            lock (UpdateHost.Requests) Require(UpdateHost.Requests.Contains("open plugin:freehand:freehand"), "the button opens Settings › Freehand: " + string.Join(", ", UpdateHost.Requests));
            Click(Named<Avalonia.Controls.Button>("AcpOpenPlugin")!);
            lock (UpdateHost.Requests) Require(UpdateHost.Requests.Contains("open Plugins/freehand"), "the link opens that plugin in Settings > Plugins: " + string.Join(", ", UpdateHost.Requests));
            var childMenu = RowMenuOf("child:freehand").Items.OfType<Avalonia.Controls.MenuItem>().Select(item => item.Name).ToArray();
            Require(childMenu.SequenceEqual(["AcpMenuOpenSettings", "AcpMenuOpenPlugin"]), "the child row's menu opens its settings or plugin card: " + string.Join(", ", childMenu));

            foreach (var menu in opened) menu.Close();
            Click(Named<Avalonia.Controls.Control>("MasterRow_plain")!);
            Pane("plain");
            Require(Named<Avalonia.Controls.Button>("AcpRemove")!.IsEnabled && RowMenuOf("plain").Items.OfType<Avalonia.Controls.MenuItem>().Single(item => item.Name == "AcpMenuRemove").IsEnabled, "an agent no plugin serves keeps full generic ACP settings and Remove…");
            foreach (var menu in opened) menu.Close();

            // Turning Freehand off returns its entry to generic ACP settings immediately.
            UpdateHost.Served.Remove("freehand");
            UpdateHost.Registrations = [new(AntigravityManifest.Id, "Google Antigravity", ["antigravity-acp"])];
            _ = Task.Run(() => UpdateHost.ChildrenChanged!(new AcpNoParams()));
            Until(() => Named<Avalonia.Controls.Control>("MasterRow_freehand") is not null && Named<Avalonia.Controls.Control>("MasterRow_child:freehand") is null, "turning the plugin off returns its agent to generic ACP");
            Click(Named<Avalonia.Controls.Control>("MasterRow_freehand")!);
            Pane("freehand");
            Require(Named<Avalonia.Controls.CheckBox>("AcpEnabled")!.IsEnabled && Named<Avalonia.Controls.TextBox>("AcpCommand")!.IsEnabled && Named<Avalonia.Controls.Button>("AcpRemove")!.IsEnabled,
                "with the plugin off, generic ACP settings and Remove… work as today");
            var free = RowMenuOf("freehand").Items.OfType<Avalonia.Controls.MenuItem>().Single(item => item.Name == "AcpMenuRemove");
            Require(free.IsEnabled && Avalonia.Controls.ToolTip.GetTip(free) is null, "the row's menu follows too");

            // An active child plugin with zero installed entries and an uninstalled registry agent still shows at most one handoff row in Registry (no Install button in Settings › ACP).
            foreach (var menu in opened) menu.Close();
            var regOnly = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.CreateWith([], registry);
            UpdateHost.Registrations = [new(AntigravityManifest.Id, "Google Antigravity", ["antigravity-acp"])];
            window.Content = regOnly;
            E2E.E2eWorkspace.Until(() => { window.UpdateLayout(); return regOnly.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Any(control => control.Name == "MasterRow_child:antigravity"); }, "uninstalled registry child appears as one handoff row");
            Require(regOnly.GetVisualDescendants().OfType<Avalonia.Controls.Control>().All(control => control.Name != "AcpInstall_antigravity-acp" && control.Name != "MasterRow_registry:antigravity-acp"),
                "Settings › ACP offers no generic Install row for a registry agent owned by an active child plugin");
        }
        finally
        {
            foreach (var menu in opened) menu.Close();
            window.Close();
        }
    }

    // The host refuses the removal of an agent a child plugin serves, for a registry install and a custom agent alike, and allows it once the
    // plugin is off. Run it off any dispatcher.
    internal static async Task ServedRemoval(string directory)
    {
        await using var fixture = await AcpChildrenChecks.StartAsync(directory);
        await fixture.Enable(AntigravityManifest.Id, true);
        Require(await fixture.Settles(AntigravityManifest.Id, status => status == PluginStatus.Active), "the child plugin starts");
        AcpAgentEntry[] served =
        [
            new(Tereditor.Plugins.Antigravity.Host.AntigravityProfile.AgentId, "Google Antigravity", "/x/agy") { Origin = "registry" },
            // A custom agent is served by the name it gave at its last start.
            new("mine", "My agy", "/x/mine") { AgentName = Tereditor.Plugins.Antigravity.Host.AntigravityProfile.Profile.AgentNames[0] },
        ];
        foreach (var entry in served.Append(new AcpAgentEntry("plain", "Plain", "/x/plain"))) await fixture.Call(AcpContract.AddAgent, entry);
        async Task<string[]> Ids() => [.. (await fixture.Call(AcpContract.Agents, new AcpNoParams())).Agents.Select(agent => agent.Id).Order(StringComparer.Ordinal)];
        Task<AcpAgentList> Remove(string id) => fixture.Call(AcpContract.RemoveAgent, new AcpChooseParams("", "", id));
        var list = await fixture.Call(AcpContract.Agents, new AcpNoParams());
        foreach (var entry in served)
        {
            var reason = AcpEntryText.RemoveRefusal(list.Children[entry.Id]);
            var refused = "";
            try { await Remove(entry.Id); }
            catch (Exception error) { refused = error.Message; }
            Require(refused.Contains(reason, StringComparison.Ordinal), $"the host refuses to remove {entry.Id} with the reason: '{refused}'");
        }
        Require((await Ids()).Length == served.Length + 1, "nothing was removed");
        await Remove("plain");
        Require(!(await Ids()).Contains("plain"), "an agent no plugin serves is removed");
        await fixture.Enable(AntigravityManifest.Id, false);
        foreach (var entry in served) await Remove(entry.Id);
        Require((await Ids()).Length == 0, "with the plugin off the agents are removed and stay removed");
    }

    // A right click on a row of Settings > ACP selects it and opens what the pane can do with that agent; so do the menu key, Shift+F10 and a long press.
    internal static void RowMenus()
    {
        UiChecks.EnsureHeadlessApp();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
        var opened = new List<Avalonia.Controls.ContextMenu>();
        using var watch = Avalonia.Controls.ContextMenu.IsOpenProperty.Changed.Subscribe(new Watch(opened));
        try { RowMenuRounds(opened); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private sealed class Watch(List<Avalonia.Controls.ContextMenu> opened) : IObserver<Avalonia.AvaloniaPropertyChangedEventArgs<bool>>
    {
        public void OnNext(Avalonia.AvaloniaPropertyChangedEventArgs<bool> change) { if (change.Sender is Avalonia.Controls.ContextMenu menu && change.NewValue.Value) opened.Add(menu); }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private static void RowMenuRounds(List<Avalonia.Controls.ContextMenu> opened)
    {
        var view = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.CreateWith(
            [
                new AcpAgentEntry("junie", "Junie", "npx") { Origin = "registry", Version = "4020.10.0" },
                new AcpAgentEntry("github-copilot-cli", "GitHub Copilot", "npx") { Origin = "registry", Version = "1.0.112" },
                new AcpAgentEntry("freehand", "Freehand", "/x/freehand") { Args = ["acp"], Description = "Set up by the Freehand plugin." }],
            new AcpRegistryView([
                new("junie", "Junie", "4100.8.0", "JetBrains agent") { Installable = true, Kinds = ["npx"] },
                new("github-copilot-cli", "GitHub Copilot", "1.0.112", "GitHub agent") { Installable = true, Kinds = ["npx"] },
                new("goose", "goose", "1.57.0", "Goose agent") { Installable = true, Kinds = ["binary"], Website = "https://example.invalid/", Repository = "https://example.invalid/goose" },
                new("elsewhere", "Elsewhere", "1.0.0", "Not for this machine") { Kinds = ["binary"] }], "built-in"));
        view.Confirm = _ => Task.FromResult(false);
        var window = new Avalonia.Controls.Window { Width = 900, Height = 900, Content = view };
        window.Show();
        void Settle() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        void Until(Func<bool> done, string what)
        {
            phase = "RowMenus waiting for: " + what;
            for (var tries = 0; tries < 500 && !done(); tries++) { Settle(); Thread.Sleep(10); }
            Require(done(), what);
        }
        T? Named<T>(string name) where T : Avalonia.Controls.Control => view.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
        string[] Seen() { lock (UpdateHost.Requests) return [.. UpdateHost.Requests]; }
        void Forget() { lock (UpdateHost.Requests) UpdateHost.Requests.Clear(); }
        Avalonia.Controls.ListBox Rail() => Named<Avalonia.Controls.ListBox>("AcpAgentsRail")!;
        Avalonia.Controls.Control Item(string id) => (Avalonia.Controls.Control)Named<Avalonia.Controls.Control>("MasterRow_" + id)!.GetVisualAncestors().OfType<Avalonia.Controls.ListBoxItem>().First();
        string Selected() => (Rail().SelectedItem as Avalonia.Controls.Control)?.Tag as string ?? "";
        void CloseMenus() { foreach (var menu in opened) menu.Close(); opened.Clear(); Settle(); }
        Avalonia.Controls.ContextMenu? RightClick(string id)
        {
            CloseMenus();
            var row = Named<Avalonia.Controls.Control>("MasterRow_" + id)!;
            row.BringIntoView();
            Settle();
            var at = Avalonia.VisualExtensions.TranslatePoint(row, new Avalonia.Point(40, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, Avalonia.Input.MouseButton.Right);
            window.MouseUp(at, Avalonia.Input.MouseButton.Right);
            Settle();
            Require(opened.Count <= 1, "one right click opens one menu");
            return opened.SingleOrDefault();
        }
        static string Shown(Avalonia.Controls.ContextMenu menu) => string.Join(" | ", menu.Items.Select(item => item is Avalonia.Controls.MenuItem entry ? entry.Header + (entry.IsEnabled ? "" : " (off)") : "-"));
        void Menu(string id, string expected)
        {
            var menu = RightClick(id);
            Require(menu is not null && Shown(menu) == expected, $"the menu of {id} is '{expected}', not '{(menu is null ? "none" : Shown(menu))}'");
            Require(Selected() == id && menu!.Placement == Avalonia.Controls.PlacementMode.Pointer, "a right click selects the row and opens at the pointer: " + id);
        }
        void Pick(string id, string item)
        {
            var menu = RightClick(id)!;
            var entry = menu.Items.OfType<Avalonia.Controls.MenuItem>().Single(entry => entry.Name == item);
            entry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.MenuItem.ClickEvent));
            CloseMenus();
        }
        try
        {
            Until(() => Named<Avalonia.Controls.Control>("MasterRow_registry:goose") is not null && Named<Avalonia.Controls.Control>("MasterRow_junie") is not null, "the page lists the agents");
            Menu("junie", "Update to 4100.8.0… | Stop offering this agent | Copy command | - | Remove…");
            string Words(string name) => (Named<Avalonia.Controls.Button>(name)?.Content as Avalonia.Controls.TextBlock)?.Text ?? "";
            Require(Words("AcpUpdatePane") == "Update to 4100.8.0…" && Words("AcpRemove") == "Remove…", "the pane's buttons say the same words");
            Menu("github-copilot-cli", "Reinstall… | Stop offering this agent | Copy command | - | Remove…");
            Menu("freehand", "Edit | Stop offering this agent | Copy command | - | Remove…");
            Menu("registry:goose", "Install… | Website ↗ | Source repository ↗");
            Require(RightClick("registry:elsewhere") is null && Selected() == "registry:elsewhere", "an agent with nothing to do has no menu, but is selected");
            var heading = Named<Avalonia.Controls.Control>("MasterGroup_Installed")!;
            heading.BringIntoView();
            Settle();
            CloseMenus();
            var beside = Avalonia.VisualExtensions.TranslatePoint(heading, new Avalonia.Point(5, heading.Bounds.Height / 2), window)!.Value;
            window.MouseDown(beside, Avalonia.Input.MouseButton.Right);
            window.MouseUp(beside, Avalonia.Input.MouseButton.Right);
            Settle();
            Require(opened.Count == 0, "a heading has no menu");
            Require(Seen().Length == 0, "opening a menu asks the host for nothing: " + string.Join(", ", Seen()));

            Pick("junie", "AcpMenuOffer");
            Until(() => Seen().Length > 0, "the menu turns the offer off");
            Until(() => Named<Avalonia.Controls.CheckBox>("AcpEnabled")?.IsChecked == false, "the pane's checkbox follows");
            Menu("junie", "Update to 4100.8.0… | Offer this agent | Copy command | - | Remove…");
            Require(Seen().SequenceEqual(["save junie False"]), "one save: " + string.Join(", ", Seen()));
            Forget();

            Pick("github-copilot-cli", "AcpMenuReinstall");
            Until(() => Seen().Length > 0, "Reinstall asks for the plan");
            CloseMenus();
            Require(Seen().SequenceEqual(["plan github-copilot-cli"]), "one plan: " + string.Join(", ", Seen()));
            Forget();
            // The install and update confirmations open in a window the check does not own, so each is closed or answered here.
            IReadOnlyList<Avalonia.Controls.Window> Dialogs() => DialogWindow.On(window);
            void Answer(string button)
            {
                Until(() => Dialogs().Count == 1, "a dialog asks first");
                var dialog = Dialogs()[0];
                Settle();
                dialog.GetLogicalDescendants().OfType<Avalonia.Controls.Button>().Single(entry => entry.Name == button).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                Until(() => Dialogs().Count == 0, "the dialog closes");
            }
            // Reinstall's confirmation is still open.
            Until(() => Dialogs().Count == 1, "Reinstall asks before it installs");
            Dialogs()[0].Close();
            Until(() => Dialogs().Count == 0, "the dialog closes");

            Pick("junie", "AcpMenuUpdate");
            Until(() => Seen().Length > 0 && Named<Avalonia.Controls.TextBlock>("AcpUpdating_junie") is null, "Update runs and ends when the plan is refused");
            Require(Seen().SequenceEqual(["plan junie"]), "one plan, no install: " + string.Join(", ", Seen()));
            Forget();

            Pick("registry:goose", "AcpMenuInstall");
            Until(() => Dialogs().Count == 1, "Install asks first");
            Require(Seen().SequenceEqual(["plan goose"]), "one plan: " + string.Join(", ", Seen()));
            Dialogs()[0].Close();
            Until(() => Dialogs().Count == 0, "the dialog closes");
            Forget();

            Pick("freehand", "AcpMenuCopy");
            var clipboard = window.Clipboard!;
            Until(() => clipboard.TryGetTextAsync() is { IsCompletedSuccessfully: true } read && read.Result == "/x/freehand acp", "Copy command copies the command line");
            Pick("freehand", "AcpMenuEdit");
            Until(() => Named<Avalonia.Controls.TextBox>("AcpDetailName")?.IsFocused == true, "Edit puts the caret in the agent's name");
            Require(Seen().Length == 0, "copying and editing ask the host for nothing: " + string.Join(", ", Seen()));

            Pick("freehand", "AcpMenuRemove");
            Answer("AcpRemoveCancel");
            Require(Seen().Length == 0, "Cancel removes nothing: " + string.Join(", ", Seen()));
            Pick("freehand", "AcpMenuRemove");
            Answer("AcpRemoveConfirm");
            Until(() => Named<Avalonia.Controls.Control>("MasterRow_freehand") is null, "the removed agent leaves the list");
            Require(Seen().SequenceEqual(["remove freehand"]), "one removal: " + string.Join(", ", Seen()));
            Forget();

            // The menu key and Shift+F10 open the selected row's menu under it; a long press opens the pressed row's.
            foreach (var (key, physical, modifiers) in new[] {
                (Avalonia.Input.Key.Apps, Avalonia.Input.PhysicalKey.ContextMenu, Avalonia.Input.RawInputModifiers.None),
                (Avalonia.Input.Key.F10, Avalonia.Input.PhysicalKey.F10, Avalonia.Input.RawInputModifiers.Shift) })
            {
                RightClick("junie");
                CloseMenus();
                Item("junie").Focus();
                Settle();
                window.KeyPress(key, modifiers, physical, null);
                Settle();
                window.KeyRelease(key, modifiers, physical, null);
                Settle();
                Require(opened.Count == 1 && opened[0].IsOpen && opened[0].PlacementTarget == Item("junie") && Shown(opened[0]).StartsWith("Update to", StringComparison.Ordinal), $"{key} opens the selected row's menu once, under it: {opened.Count} {opened.FirstOrDefault()?.IsOpen} {opened.FirstOrDefault()?.PlacementTarget} {opened.FirstOrDefault()?.Placement} {(opened.Count > 0 ? Shown(opened[0]) : "")}");
            }
            CloseMenus();
            var pressed = Named<Avalonia.Controls.Control>("MasterRow_github-copilot-cli")!;
            // A finger held still: the touch press goes through Avalonia's own holding recognizer and its timer.
            var finger = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), Avalonia.Input.PointerType.Touch, true);
            var spot = Avalonia.VisualExtensions.TranslatePoint(pressed, new Avalonia.Point(40, pressed.Bounds.Height / 2), window)!.Value;
            pressed.RaiseEvent(new Avalonia.Input.PointerPressedEventArgs(pressed, finger, window, spot, (ulong)Environment.TickCount64, new(Avalonia.Input.RawInputModifiers.LeftMouseButton, Avalonia.Input.PointerUpdateKind.LeftButtonPressed), Avalonia.Input.KeyModifiers.None));
            // The recognizer's timer needs a running dispatcher loop.
            var wait = new Avalonia.Threading.DispatcherFrame();
            Avalonia.Threading.DispatcherTimer.RunOnce(() => wait.Continue = false, TimeSpan.FromSeconds(2));
            Avalonia.Threading.Dispatcher.UIThread.PushFrame(wait);
            Settle();
            Until(() => opened.Count > 0, "a long press opens the pressed row's menu");
            Settle();
            for (var tries = 0; tries < 30; tries++) { Settle(); Thread.Sleep(10); }
            Require(opened.Count == 1 && opened[0].IsOpen && Selected() == "github-copilot-cli", "a long press opens the pressed row's menu once: " + opened.Count);
            Require(Seen().Length == 0 && Dialogs().Count == 0, "opening a menu from the keys or by touch runs nothing");
        }
        finally { window.Close(); }
    }

    // The safety warning is on Settings > ACP once: the banner above the list. Neither the intro nor an agent's pane repeats it.
    internal static void SettingsText()
    {
        UiChecks.EnsureHeadlessApp();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new Avalonia.Threading.AvaloniaSynchronizationContext(Avalonia.Threading.Dispatcher.UIThread, Avalonia.Threading.DispatcherPriority.Normal));
        try
        {
            var view = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.Create(out _);
            var window = new Avalonia.Controls.Window { Width = 900, Height = 600, Content = view };
            window.Show();
            void Settle() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            try
            {
                for (var tries = 0; tries < 500 && view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().All(control => control.Name != "AcpUpdate_junie"); tries++) { Settle(); Thread.Sleep(10); }
                Require(view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Any(control => control.Name == "AcpUpdate_junie"), "the page lists the installed agents");
                if (view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().All(control => control.Name?.StartsWith("AcpAgentDetail_", StringComparison.Ordinal) != true))
                {
                    var row = view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().First(control => control.Name == "MasterNote_junie");
                    var at = Avalonia.VisualExtensions.TranslatePoint(row, new Avalonia.Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(at, Avalonia.Input.MouseButton.Left);
                    window.MouseUp(at, Avalonia.Input.MouseButton.Left);
                    for (var tries = 0; tries < 200; tries++) { Settle(); Thread.Sleep(5); }
                }
                var texts = view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Select(text => text.Text ?? "").ToArray();
                Require(view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Any(control => control.Name?.StartsWith("AcpAgentDetail_", StringComparison.Ordinal) == true), "an agent's pane is showing while the warning is counted");
                Require(texts.Count(text => text.Contains("third-party programs", StringComparison.Ordinal)) == 1 && texts.Count(text => text == AcpInstallPlan.TrustNote) == 1, "the registry warning appears once on the page, with an agent's pane open");
                Require(view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Count(control => control.Name == "AcpBrowserTrust") == 1 && !view.GetVisualDescendants().OfType<Avalonia.Controls.Control>().Any(control => control.Name == "AcpTrustNote"), "the one warning is the banner above the list, not one in the pane");
                Require(!texts.Any(text => text.Contains("sandboxed", StringComparison.OrdinalIgnoreCase) || text.Contains("only use agents you trust", StringComparison.Ordinal)), "the intro does not repeat the warning");
            }
            finally { window.Close(); }

            // The search is pinned at the top of the agents rail: inside its bounds, above the list, and it does not move when the list scrolls.
            var small = (Tereditor.Plugins.Acp.UI.AcpSettingsView)UpdateHost.Create(out _);
            var shortWindow = new Avalonia.Controls.Window { Width = 900, Height = 230, Content = small };
            shortWindow.Show();
            try
            {
                void Fit() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); shortWindow.UpdateLayout(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
                T? Find<T>(string name) where T : Avalonia.Controls.Control => small.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name);
                for (var tries = 0; tries < 500 && Find<Avalonia.Controls.Control>("MasterRow_junie") is null; tries++) { Fit(); Thread.Sleep(10); }
                var rail = Find<Avalonia.Controls.ListBox>("AcpAgentsRail")!;
                var box = Find<Avalonia.Controls.TextBox>("AcpSearch")!;
                Avalonia.Rect Bounds(Avalonia.Controls.Control control) => new(Avalonia.VisualExtensions.TranslatePoint(control, new Avalonia.Point(0, 0), shortWindow)!.Value, control.Bounds.Size);
                var before = Bounds(box);
                var railBox = Bounds(rail);
                Require(box.GetVisualAncestors().Contains(rail.GetVisualParent()!) && before.Left >= railBox.Left - 1 && before.Right <= railBox.Right + 1 && before.Bottom <= railBox.Top + 1, "the search sits at the top of the agents rail, inside its width and above the list");
                Require(Find<Avalonia.Controls.Button>("AcpAddCustom") is not null && Bounds(Find<Avalonia.Controls.Button>("AcpAddCustom")!).Top >= railBox.Bottom - 1, "Add custom agent is under the list");
                var scroller = rail.GetVisualDescendants().OfType<Avalonia.Controls.ScrollViewer>().First();
                Require(scroller.Extent.Height > scroller.Viewport.Height, "the check's window is short enough for the list to scroll");
                scroller.Offset = new Avalonia.Vector(0, scroller.Extent.Height);
                for (var tries = 0; tries < 20; tries++) Fit();
                Require(scroller.Offset.Y > 0 && Bounds(box) == before, "the search stays put while the list scrolls under it");
            }
            finally { shortWindow.Close(); }
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static void RegistryTimes()
    {
        var now = DateTimeOffset.Parse("2026-11-24T12:00:00+00:00");
        Require(Tereditor.Plugins.Acp.UI.AcpSettingsView.Ago("2026-11-24T11:58:00.0000000+00:00", now) == "2 minutes ago" && Tereditor.Plugins.Acp.UI.AcpSettingsView.Ago("2026-11-24T11:59:30+00:00", now) == "just now" && Tereditor.Plugins.Acp.UI.AcpSettingsView.Ago("2026-11-24T11:00:00+00:00", now) == "1 hour ago" && Tereditor.Plugins.Acp.UI.AcpSettingsView.Ago("2026-11-21T12:00:00+00:00", now) == "3 days ago" && Tereditor.Plugins.Acp.UI.AcpSettingsView.Ago("garbage", now) == "garbage", "the registry time reads as a relative time, never a raw ISO stamp");
        Require(!Tereditor.Plugins.Acp.UI.AcpSettingsView.Ago("2026-11-24T11:24:05.5874740+00:00", now).Contains('T'), "no ISO stamp reaches the status line");
    }

    private static volatile string phase = "";

    internal static async Task Run(string root)
    {
        using var guard = new Timer(_ => { Console.Error.WriteLine("acp: no progress for 5 minutes, stuck in " + phase); Environment.Exit(1); }, null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
        phase = "Manifest";
        Manifest();
        phase = "UpdateButton";
        UpdateButton();
        RegistryTimes();
        phase = "Rows";
        Rows();
        phase = "MasterList";
        MasterList();
        phase = "CombinedList";
        CombinedList();
        phase = "AgentList";
        AgentList();
        phase = "CustomForm";
        CustomForm();
        phase = "Confirmation";
        Confirmation();
        phase = "Launcher";
        Launcher();
        phase = "EntryText";
        EntryText();
        phase = "Logo";
        Logo();
        // The UI cases above leave the headless dispatcher's context on this thread; the host cases below are async and nothing pumps that context while this thread blocks on them.
        SynchronizationContext.SetSynchronizationContext(null);
        phase = "DefaultMode";
        await DefaultMode();
        phase = "TereditorSetup";
        await TereditorSetup();
        phase = "Protocol";
        await Protocol();
        phase = "Session";
        await Session();
        Folding();
        Directory.CreateDirectory(root);
        phase = "Prompts";
        await Prompts(Path.Combine(root, "prompts"));
        phase = "Pickers";
        await Pickers();
        phase = "Approvals";
        await Approvals();
        Directory.CreateDirectory(root);
        phase = "ClientMethods";
        await ClientMethods(root);
        phase = "Registry";
        await Registry(Path.Combine(root, "registry"));
        phase = "Icons";
        await Icons(Path.Combine(root, "icons"));
        phase = "TabIcons";
        TabIcons();
        phase = "ChatIcons";
        await ChatIcons(Path.Combine(root, "chat-icons"));
        phase = "Verification";
        await Verification(Path.Combine(root, "verify"));
        phase = "SignIn";
        await SignIn(Path.Combine(root, "signin"));
        phase = "ReadyAfterSignIn";
        await AcpSignInChecks.Run(root);
    }
}