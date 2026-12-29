using System.Reflection;
using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Tereditor.Host.Core;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The ACP Capabilities tab: the host reads the tool list from the MCP server's own <c>tools/list</c> (the real server code over a fixture
/// table, with each tool's source in <c>_meta</c>) through the probe address, groups it by source and says so plainly when it cannot be
/// read; the tab shows those groups, one name and one short description per tool, the support line, and for an agent that cannot take MCP
/// servers a plain note and no request. Renders the tab narrow in both themes under the checks root's <c>artifacts/acp-capabilities</c>.
/// </summary>
internal static class AcpCapabilitiesChecks
{
    private const string Probe = "http://127.0.0.1:9/plugin/acp/../mcp/probe";

    private static McpServer.McpTool Tool(string name, string description, string source) =>
        new(name, name, description, new JsonObject { ["type"] = "object" }, (_, _) => Task.FromResult(("", false)), source);

    private static readonly McpServer.McpTool[] Table =
    [
        Tool("workspace_create", "Creates a workspace for a branch. Use it before parallel work. It copies the ignored paths the project lists.", "Workspaces"),
        Tool("set_title", "Titles this terminal once the task is clear.", "Workspaces"),
        Tool("processes_status", "Lists the processes tereditor owns and the machine's memory.", "Processes"),
        Tool("visualize", "Shows a diagram or a table in the editor, from Mermaid or JSON text, so the user sees it beside the chat without leaving the task at hand and without any file being written.", "Visualize"),
        Tool("lsp_status", "Reports each language server's state.", "Code intelligence"),
        Tool("stray", "A tool whose server named no source.", ""),
    ];

    private static IPluginHostContext HostContext(List<string> posted)
    {
        var context = DispatchProxy.Create<IPluginHostContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IPluginHostContext.PublicBaseUrl): return "http://127.0.0.1:9/plugin/acp";
                case nameof(IPluginHostContext.TerminalToken): return "probe-" + ((TerminalRef)args![0]!).WorkspaceId + "-" + ((TerminalRef)args![0]!).TabKey;
                case nameof(IPluginHostContext.ReadState): return (string)args![0]! == "agents" ? new List<AcpAgentEntry> { new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "tools" } } : args![1];
                case "get_Id": return AcpManifest.Id;
                case "get_Log": return DispatchProxy.Create<IPluginLogger, PiChecks.Stub>().Also(log => ((PiChecks.Stub)(object)log).Handle = (_, _) => null);
            }
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        return context;
    }

    private static T Also<T>(this T value, Action<T> action) { action(value); return value; }

    internal static async Task RunHost()
    {
        var posted = new List<string>();
        var host = new AcpChatHost(HostContext(posted))
        {
            PostMcp = async (url, body, token) =>
            {
                posted.Add(url);
                var (_, reply) = await McpServer.HandleAsync(JsonNode.Parse(body), Table, token);
                return reply!.ToJsonString();
            }
        };
        var list = await host.ToolsAsync("/w", "", CancellationToken.None);
        Require(list.Error.Length == 0 && posted.Single().EndsWith("/mcp/probe-/w-" + Tereditor.Plugins.Agent.Host.AgentToolsReader.ProbeKey, StringComparison.Ordinal), "The list is read through a probe address keyed to the workspace, never a real chat: " + string.Join(",", posted));
        Require(list.Groups.Select(group => group.Source).SequenceEqual(["Workspaces", "Processes", "Visualize", "Code intelligence", "Other"]), "The tools are grouped by the source the server names, in listed order: " + string.Join(",", list.Groups.Select(group => group.Source)));
        Require(list.Groups.SelectMany(group => group.Tools.Select(tool => tool.Name)).SequenceEqual(Table.Select(tool => tool.Name)), "Every tool the server lists is in the groups, once.");
        Require(list.Groups[0].Tools.Select(tool => tool.Name).SequenceEqual(["workspace_create", "set_title"]) && list.Groups[0].Tools[1].Description == "Titles this terminal once the task is clear.", "A group holds its tools with the description the server lists.");
        Require(list.Groups[^1].Tools.Single().Name == "stray", "A tool with no source goes to Other.");

        Require((await host.ToolsAsync("/w", "copilot", CancellationToken.None)).Support == "tools" && (await host.ToolsAsync("/w", "nobody", CancellationToken.None)).Support is null, "The answer carries the agent's recorded support, and none for an agent the host does not know.");

        var broken = new AcpChatHost(HostContext([])) { PostMcp = (_, _, _) => Task.FromResult("not json") };
        var failed = await broken.ToolsAsync("/w", "", CancellationToken.None);
        Require(failed.Groups.Count == 0 && failed.Error.Length > 0, "A reply that is not a tool list is an error sentence, not an empty list.");
        var down = new AcpChatHost(HostContext([])) { PostMcp = (_, _, _) => throw new HttpRequestException("refused") };
        Require((await down.ToolsAsync("/w", "", CancellationToken.None)).Error.Length > 0, "A server that does not answer is an error sentence.");
        Console.WriteLine("PASS ACP tools list: read from the server's own tools/list through a probe address, grouped by source, errors said plainly");
    }

    /// <summary>The servers the stand-in host keeps, and the saves and removals the tab sent.</summary>
    private sealed class Servers
    {
        public List<AcpMcpServer> All = [];
        /// <summary>What the host says the agent took; null leaves the pane's entry as it is.</summary>
        public IReadOnlyList<string>? Transports;
        public readonly List<AcpMcpSaveParams> Saved = [];
        public readonly List<string> Removed = [];
    }

    private static IPluginUIContext UiContext(List<string> requests, Func<ListedTools> answer, Servers? servers = null)
    {
        servers ??= new();
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == nameof(IPluginUIContext.RequestAsync))
            {
                var name = ((PluginMethodSpec)args![0]!).Name;
                lock (requests) requests.Add(name);
                object reply;
                lock (servers)
                {
                    switch (args[1])
                    {
                        case AcpMcpSaveParams save:
                            servers.Saved.Add(save);
                            var at = servers.All.FindIndex(server => server.Name == save.Previous);
                            if (at >= 0) servers.All[at] = save.Server; else servers.All.Add(save.Server);
                            break;
                        case AcpMcpRemoveParams remove:
                            servers.Removed.Add(remove.Name);
                            servers.All.RemoveAll(server => server.Name == remove.Name);
                            break;
                    }
                    reply = name == "tools" ? answer() : new AcpMcpServerList([.. servers.All], servers.Transports);
                }
                return Activator.CreateInstance(method.ReturnType, reply);
            }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        return context;
    }

    private static ListedTools Listed() => new([
        new("Workspaces", [new("workspace_create", Table[0].Description), new("set_title", Table[1].Description)]),
        new("Processes", [new("processes_status", Table[2].Description)]),
        new("Visualize", [new("visualize", Table[3].Description)]),
        new("Code intelligence", [new("lsp_status", Table[4].Description)])]);

    private static AcpAgentPane Pane(IPluginUIContext context, AcpAgentEntry entry)
    {
        var agents = new AcpAgents();
        agents.Take(context, new AcpAgentList([entry]));
        var pane = new AcpAgentPane(context, agents, "/w");
        pane.Select(entry.Id);
        pane.ShowTab(AgentPaneTab.Capabilities);
        return pane;
    }

    private static List<string> Texts(Control root, string name) => [.. root.GetLogicalDescendants().OfType<TextBlock>().Where(text => text.Name == name).Select(text => text.Text ?? "")];

    private static void Press(Control root, string name) =>
        root.GetLogicalDescendants().OfType<Button>().First(button => button.Name == name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static T Named<T>(Control root, string name) where T : Control => root.GetLogicalDescendants().OfType<T>().First(control => control.Name == name);

    private static string Label(Button button) => string.Join(" ", button.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));

    private static Window Dialog(Window owner, string tag)
    {
        Until(() => DialogWindow.On(owner).Any(window => Equals(window.Tag, tag)));
        return DialogWindow.On(owner).Last(window => Equals(window.Tag, tag));
    }

    private static void Closed(Window owner, string tag) => Until(() => !DialogWindow.On(owner).Any(window => Equals(window.Tag, tag)));

    internal static void RunUi(string root)
    {
        var requests = new List<string>();
        var window = new Window { Width = 320, Height = 700 };
        window.Show();
        try
        {
            AcpAgentPane Show(AcpAgentEntry entry, Func<ListedTools>? answer = null, Servers? servers = null)
            {
                lock (requests) requests.Clear();
                var pane = Pane(UiContext(requests, answer ?? Listed, servers), entry);
                window.Content = pane;
                Dispatcher.UIThread.RunJobs();
                return pane;
            }
            bool Opened(Control pane) => pane.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == TereditorToolsRow.OpenName);

            var both = Show(new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "both" });
            Until(() => Opened(both));
            Require(!both.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("Gets tereditor's tools and instructions", StringComparison.Ordinal) == true)
                && Texts(both, "AcpAgentSupport").All(text => text.Length == 0), "The Capabilities tab does not repeat the line the tools row above gives.");
            Require(Label(Named<Button>(both, TereditorToolsRow.OpenName)) == "5 tools…" && Texts(both, "TereditorToolsName").Single() == TereditorToolsRow.Title && Texts(both, "TereditorToolsList").Count == 0, "The tab shows the shared tereditor tools row with the count line: " + Label(Named<Button>(both, TereditorToolsRow.OpenName)));
            Require(both.GetLogicalDescendants().OfType<Border>().Count(row => row.Classes.Contains(TereditorToolsRow.RowClass)) == 1, "The tab has the one shared tereditor tools row.");
            Require(Texts(both, "TereditorToolToolName").Count == 0 && Texts(both, "TereditorToolToolText").Count == 0, "The tab itself lists no tool and no description.");
            Require(Texts(both, "TereditorToolsProvenance").Single() == TereditorToolsRow.Provenance(TereditorToolsState.Provided), "A known agent shows the shared provenance line.");
            Until(() => { lock (requests) return requests.Count > 1; });
            lock (requests) Require(requests.Order().SequenceEqual(["mcpServers", "tools"]), "The tab asks the host once for the tools and once for the user's servers: " + string.Join(",", requests));

            // The line opens a popup with the tools grouped by plugin, each with its name and a short description.
            Press(both, TereditorToolsRow.OpenName);
            var popup = Dialog(window, TereditorToolsPopup.Tag);
            var groups = popup.GetLogicalDescendants().OfType<StackPanel>().Where(panel => panel.Name == "TereditorToolGroup").Select(panel => (string)panel.Tag!).ToArray();
            Require(groups.SequenceEqual(["Workspaces", "Processes", "Visualize", "Code intelligence"]), "The popup groups the tools by plugin: " + string.Join(",", groups));
            Require(Texts(popup, "TereditorToolToolName").SequenceEqual(["workspace_create", "set_title", "processes_status", "visualize", "lsp_status"]), "Each tool shows its name.");
            var visualize = Texts(popup, "TereditorToolToolText")[3];
            Require(Texts(popup, "TereditorToolToolText")[1] == "Titles this terminal once the task is clear." && visualize.Length <= AgentToolsSection.ShortLength && visualize.EndsWith('…'), "A description is one short line, cut at a word with an ellipsis: " + visualize);
            Require(Texts(popup, "TereditorToolHeading").Single() == "TEREDITOR TOOLS (5)", "The popup's heading counts the tools.");
            Require(AgentToolsSection.ShortDescription("Runs a tool, e.g. a build. Then stops.") == "Runs a tool, e.g. a build.", "A period after e.g. does not end the description.");
            Press(popup, "TereditorToolsClose");
            Closed(window, TereditorToolsPopup.Tag);
            Require(TereditorToolsRow.CountLine([new("A", [new("one", "")])]) == "1 tool from 1 source", "One tool from one source reads in the singular.");

            var fresh = Show(new("junie", "Junie", "/opt/junie"));
            Until(() => Opened(fresh));
            Require(Texts(fresh, "TereditorToolsProvenance").Single().Contains("first chat", StringComparison.Ordinal) && Texts(fresh, "AcpAgentSupport").Single() == AcpEntryText.SupportLine(""), "Before its first chat the tools line has a note that support is not known yet.");

            // A chat that started after the pane read its agents: the host's answer carries what the agent took, so a stale entry is corrected.
            var stale = Show(new("copilot", "GitHub Copilot", "/opt/copilot"), () => Listed() with { Support = "tools" });
            Until(() => Opened(stale));
            Require(Texts(stale, "AcpAgentSupport").Single() == AcpEntryText.SupportLine("tools") && !Texts(stale, "TereditorToolsProvenance").Single().Contains("first chat", StringComparison.Ordinal), "A stale blank entry shows what the host last recorded, with no unconfirmed note.");
            var staleNone = Show(new("copilot", "GitHub Copilot", "/opt/copilot"), () => new([], "", "none"));
            Until(() => Texts(staleNone, "TereditorToolsProvenance").Count > 0 && !Texts(staleNone, "TereditorToolsProvenance").Single().Contains("first chat", StringComparison.Ordinal) && Texts(staleNone, "AcpAgentSupport").Single() == AcpEntryText.SupportLine("none"));
            Require(!Opened(staleNone), "A chat that found the agent takes no tereditor server turns the line into the plain note.");

            foreach (var support in new[] { "none", "instructions" })
            {
                var without = Show(new("old", "Old Agent", "/opt/old") { TereditorSupport = support });
                Until(() => Texts(without, "AcpCapabilitiesNothing").SingleOrDefault() == AgentCapabilities.NothingText);
                Require(Texts(without, "TereditorToolsProvenance").Single() == "tereditor gives Old Agent no tools of its own. The agent takes no tereditor server, or this host has none to give it." && !Opened(without), $"An agent with support '{support}' gets a plain note and no tools line.");
                lock (requests) Require(requests.SequenceEqual(["mcpServers"]), "An agent that takes no tereditor server asks only for the user's servers, which it can still get: " + string.Join(",", requests));
                Require(AgentConsistencyChecks.Entry(without, "AcpAdd", "AcpAdd_mcp") is { IsEnabled: true, Header: "MCP server…" }, "The user can add a server for it.");
            }

            var failing = Show(new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "tools" }, () => new([], "The tools could not be read from tereditor's server."));
            Until(() => Texts(failing, "TereditorToolsProvenance").Any(text => text.StartsWith("The tools could not", StringComparison.Ordinal)));
            Console.WriteLine("PASS ACP Capabilities tab: tools as one counted line that opens a popup grouped by plugin, the unconfirmed note, a plain note for an agent without a tereditor server, errors said plainly");

            McpServers(window, Show);

            if (Environment.GetEnvironmentVariable("TEREDITOR_CHECKS_KEEP") == "1") Capture(window, root, Show);
        }
        finally
        {
            foreach (var dialog in DialogWindow.On(window).ToArray()) dialog.Close();
            window.Content = null;
            window.Close();
        }
    }

    // The MCP SERVERS section: rows for this agent's servers and every agent's, names but never values, the form an agent does not take marked,
    // Turn off, Remove… with its confirmation, Edit… and the add button's MCP server… through the shared form, each sent to the host.
    private static void McpServers(Window window, Func<AcpAgentEntry, Func<ListedTools>?, Servers?, AcpAgentPane> show)
    {
        const string Secret = "sk-secret-in-row";
        var servers = new Servers
        {
            All =
            [
                new("files") { Command = "files-mcp", Args = ["--root", "."], Env = new Dictionary<string, string> { ["FILES_TOKEN"] = Secret } },
                new("remote") { Transport = "http", Url = "https://mcp.example.com/mcp", Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Secret }, AgentId = "copilot" },
                new("stream") { Transport = "sse", Url = "https://mcp.example.com/sse", Enabled = false },
                new("elsewhere") { Command = "other-mcp", AgentId = "junie" }
            ]
        };
        var entry = new AcpAgentEntry("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "tools", McpTransports = ["stdio", "http"] };
        var pane = show(entry, null, servers);
        List<string> Rows() => [.. pane.GetLogicalDescendants().OfType<Border>().Where(row => row.Name == AcpMcpServers.RowPrefix + "Row").Select(row => (string)row.Tag!)];
        Control Row(string name) => pane.GetLogicalDescendants().OfType<Border>().First(row => row.Name == AcpMcpServers.RowPrefix + "Row" && (string)row.Tag! == name);
        Until(() => Rows().Count > 0);
        Require(Rows().SequenceEqual(["files", "remote", "stream"]), "The section lists this agent's servers and every agent's, not another agent's: " + string.Join(",", Rows()));
        // A chip is a border named for its kind and tagged with its word.
        List<string> Chips(Control row, string kind) => [.. row.GetLogicalDescendants().OfType<Border>().Where(chip => chip.Name == AcpMcpServers.RowPrefix + kind).Select(chip => (string)chip.Tag!)];
        Require(Chips(Row("files"), "Scope").Single() == "all agents" && Chips(Row("remote"), "Scope").Single() == "this agent", "Each row says whether it is for this agent or all agents.");
        Require(Chips(Row("files"), "Transport").Single() == "command" && Chips(Row("remote"), "Transport").Single() == "http", "Each row names how the server runs.");
        Require(Texts(Row("stream"), AcpMcpServers.RowPrefix + "Off").SequenceEqual(["OFF"]) && Chips(Row("stream"), "NotTaken").Count == 1 && Chips(Row("remote"), "NotTaken").Count == 0,
            "A disabled server is marked off; an SSE server the agent did not declare is marked not taken, an HTTP one it declared is not.");
        var shown = string.Join("\n", pane.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text));
        Require(shown.Contains("Environment: FILES_TOKEN", StringComparison.Ordinal) && shown.Contains("Headers: Authorization", StringComparison.Ordinal) && !shown.Contains(Secret, StringComparison.Ordinal),
            "Rows name the environment variables and headers but never show their values.");
        Require(Texts(pane, "AcpMcpApplies").Single() == AcpMcpDialog.AppliesNote, "The tab says when a change takes effect: " + Texts(pane, "AcpMcpApplies").Single());

        AgentConsistencyChecks.Choose(Row("files"), AcpMcpServers.RowPrefix + "Menu", AcpMcpServers.RowPrefix + "Toggle");
        Until(() => { lock (servers) return servers.Saved.Count == 1; });
        lock (servers) Require(servers.Saved[0] is { Previous: "files", Server: { Name: "files", Enabled: false, Command: "files-mcp" } } && servers.Saved[0].Server.Env["FILES_TOKEN"] == Secret, "Disable saves the same server turned off, keeping its values.");
        Until(() => Texts(Row("files"), AcpMcpServers.RowPrefix + "Off").Count == 1);

        AgentConsistencyChecks.Choose(Row("remote"), AcpMcpServers.RowPrefix + "Menu", AcpMcpServers.RowPrefix + "Remove");
        var confirm = Dialog(window, "AcpMcpRemoveConfirm");
        Press(confirm, AgentConfirm.AcceptName);
        Until(() => { lock (servers) return servers.Removed.SequenceEqual(["remote"]); });
        Until(() => !Rows().Contains("remote"));

        // MCP server… in the add menu opens the shared form; For: All ACP agents; Save sends it.
        AgentConsistencyChecks.Choose(pane, "AcpAdd", "AcpAdd_mcp");
        var add = Dialog(window, AcpMcpDialog.Tag);
        var save = Named<Button>(add, "AcpMcpSave");
        Require(!save.IsEnabled && Texts(add, "AcpMcpProblem").Single() == "A name is needed.", "An empty form cannot be added and says why.");
        Named<TextBox>(add, "AcpMcpName").Text = "tereditor";
        Named<TextBox>(add, "AcpMcpCommand").Text = "git-mcp";
        Dispatcher.UIThread.RunJobs();
        Require(!save.IsEnabled && Texts(add, "AcpMcpProblem").Single().Contains("tereditor's own server", StringComparison.Ordinal), "The form refuses the name of tereditor's own server, with the host's rule.");
        Named<TextBox>(add, "AcpMcpName").Text = "git";
        Named<TextBox>(add, "AcpMcpArgs").Text = "--repository\n.";
        Named<TextBox>(add, "AcpMcpEnv").Text = "GIT_TOKEN=abc";
        Named<Avalonia.Controls.Primitives.ToggleButton>(add, "AcpMcpTransport_sse").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Require(Named<TextBlock>(add, "AcpMcpTransportWarning").IsVisible && !Named<TextBox>(add, "AcpMcpEnv").IsEffectivelyVisible, "Choosing SSE for an agent that did not declare it warns, and a remote server has no environment field.");
        Named<Avalonia.Controls.Primitives.ToggleButton>(add, "AcpMcpTransport_stdio").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Named<Avalonia.Controls.Primitives.ToggleButton>(add, "AcpMcpScope_all").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Require(save.IsEnabled && !Named<TextBlock>(add, "AcpMcpTransportWarning").IsVisible, "A valid command server can be added.");
        Require(Texts(add, "AcpMcpStorage").Single() == AcpMcpDialog.StorageNote && Texts(add, "AcpMcpApplies").Single() == AcpMcpDialog.AppliesNote, "The popup says where the server is kept and when it applies.");
        Press(add, "AcpMcpSave");
        Closed(window, AcpMcpDialog.Tag);
        Until(() => { lock (servers) return servers.Saved.Count == 2; });
        lock (servers) Require(servers.Saved[1] is { Previous: "", Server: { Name: "git", Transport: "stdio", Command: "git-mcp", AgentId: "", Enabled: true } } && servers.Saved[1].Server.Args.SequenceEqual(["--repository", "."]) && servers.Saved[1].Server.Env["GIT_TOKEN"] == "abc",
            "Add sends the server for every agent, with its arguments and environment.");
        Until(() => Rows().Contains("git"));

        // Edit… opens the form filled in; renaming and choosing this agent only replaces it in place.
        AgentConsistencyChecks.Choose(Row("stream"), AcpMcpServers.RowPrefix + "Menu", AcpMcpServers.RowPrefix + "Edit");
        var edit = Dialog(window, AcpMcpDialog.Tag);
        Require(Named<TextBox>(edit, "AcpMcpUrl").Text == "https://mcp.example.com/sse" && Named<Avalonia.Controls.Primitives.ToggleButton>(edit, "AcpMcpTransport_sse").IsChecked == true
            && Named<Avalonia.Controls.Primitives.ToggleButton>(edit, "AcpMcpScope_all").IsChecked == true, "Edit opens the form with the server's values and scope.");
        Named<TextBox>(edit, "AcpMcpName").Text = "events";
        Named<Avalonia.Controls.Primitives.ToggleButton>(edit, "AcpMcpTransport_http").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Named<Avalonia.Controls.Primitives.ToggleButton>(edit, "AcpMcpScope_agent").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Press(edit, "AcpMcpSave");
        Closed(window, AcpMcpDialog.Tag);
        Until(() => { lock (servers) return servers.Saved.Count == 3; });
        lock (servers) Require(servers.Saved[2] is { Previous: "stream", Server: { Name: "events", Transport: "http", AgentId: "copilot", Enabled: false } }, "Edit replaces the server it opened, keeping whether it is on.");
        Until(() => Rows().SequenceEqual(["files", "events", "git"]));
        // A pane read before the agent's first chat: the host's answer says it took only stdio, so the HTTP row is marked.
        var staleServers = new Servers { All = [new("remote") { Transport = "http", Url = "https://mcp.example.com/mcp" }], Transports = ["stdio"] };
        var stale = show(new AcpAgentEntry("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "tools" }, null, staleServers);
        Until(() => stale.GetLogicalDescendants().OfType<Border>().Any(chip => chip.Name == AcpMcpServers.RowPrefix + "NotTaken"));
        Console.WriteLine("PASS ACP Capabilities tab: MCP servers for this agent or all agents, names but no values, a stale entry corrected, disable, remove, add and edit through the shared form");
        SharedForm();
    }

    // The form Claude Code's Add an MCP server dialog uses too: its control names keep Claude's prefix, environment goes with remote servers there,
    // and a malformed header or environment line is named instead of dropped.
    private static void SharedForm()
    {
        var form = new AgentMcpForm("ClaudeMcp");
        var host = new StackPanel();
        foreach (var field in form.Fields) host.Children.Add(field);
        TextBox Box(string name) => host.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == name);
        Require(new[] { "ClaudeMcpName", "ClaudeMcpCommand", "ClaudeMcpArgs", "ClaudeMcpUrl", "ClaudeMcpHeaders", "ClaudeMcpEnv" }.All(name => host.GetLogicalDescendants().OfType<TextBox>().Any(box => box.Name == name)), "Claude Code's fields keep their names.");
        Box("ClaudeMcpName").Text = "notes";
        host.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(button => button.Name == "ClaudeMcpTransport_http").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Require(form.Problem() == "A URL is needed.", "A remote server needs a URL.");
        Box("ClaudeMcpUrl").Text = "https://notes.example.com/mcp";
        Box("ClaudeMcpHeaders").Text = "Authorization: Bearer x\nbroken";
        Require(form.Problem() == "Header line 2 is not Name: value.", "A malformed header line is named: " + form.Problem());
        Box("ClaudeMcpHeaders").Text = "Authorization: Bearer x";
        Box("ClaudeMcpEnv").Text = "REGION=eu";
        var draft = form.Draft();
        Require(form.Problem() is null && draft is { Name: "notes", Transport: "http", Url: "https://notes.example.com/mcp", Command: "" } && draft.Headers["Authorization"] == "Bearer x" && draft.Env["REGION"] == "eu",
            "Claude Code's remote server keeps its headers and its environment.");
        Console.WriteLine("PASS shared MCP form: Claude Code's names, remote environment, malformed lines named");
    }

    private static void Capture(Window window, string root, Func<AcpAgentEntry, Func<ListedTools>?, Servers?, AcpAgentPane> show)
    {
        var original = Ui.Theme;
        var application = Application.Current!;
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
                foreach (var (label, width) in new[] { ("wide", 380.0), ("narrow", 220.0) })
                {
                    Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                    application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                    window.Width = width;
                    window.Background = Ui.Surface;
                    var pane = show(new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "both", McpTransports = ["stdio"] }, null, new Servers
                    {
                        All = [new("files") { Command = "files-mcp", Env = new Dictionary<string, string> { ["FILES_TOKEN"] = "x" } }, new("remote") { Transport = "http", Url = "https://mcp.example.com/mcp", AgentId = "copilot" }]
                    });
                    Until(() => pane.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == TereditorToolsRow.OpenName) && pane.GetLogicalDescendants().OfType<Border>().Any(row => row.Name == AcpMcpServers.RowPrefix + "Row"));
                    using (var frame = window.CaptureRenderedFrame()) frame?.Save(CheckRoot.Artifact("acp-capabilities", $"acp-capabilities-{label}-{theme}.png"), PngBitmapEncoderOptions.Default);
                    var plain = show(new("old", "Old Agent", "/opt/old") { TereditorSupport = "none" }, null, null);
                    Dispatcher.UIThread.RunJobs();
                    using (var frame = window.CaptureRenderedFrame()) frame?.Save(CheckRoot.Artifact("acp-capabilities", $"acp-capabilities-no-mcp-{label}-{theme}.png"), PngBitmapEncoderOptions.Default);
                }
        }
        finally
        {
            Ui.Apply(original);
            application.RequestedThemeVariant = variant;
        }
    }
}