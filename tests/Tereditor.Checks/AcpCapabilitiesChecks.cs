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
        Require(list.Error.Length == 0 && posted.Single().EndsWith("/mcp/probe-/w-" + AcpToolListing.ProbeChatId, StringComparison.Ordinal), "The list is read through a probe address keyed to the workspace, never a real chat: " + string.Join(",", posted));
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

    private static IPluginUIContext UiContext(List<string> requests, Func<AcpToolList> answer)
    {
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == nameof(IPluginUIContext.RequestAsync))
            {
                lock (requests) requests.Add(((PluginMethodSpec)args![0]!).Name);
                return Activator.CreateInstance(method.ReturnType, answer());
            }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        return context;
    }

    private static AcpToolList Listed() => new([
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

    internal static void RunUi(string root)
    {
        var requests = new List<string>();
        var window = new Window { Width = 320, Height = 700 };
        window.Show();
        try
        {
            AcpAgentPane Show(AcpAgentEntry entry, Func<AcpToolList>? answer = null)
            {
                lock (requests) requests.Clear();
                var pane = Pane(UiContext(requests, answer ?? Listed), entry);
                window.Content = pane;
                Dispatcher.UIThread.RunJobs();
                return pane;
            }

            var both = Show(new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "both" });
            Until(() => Texts(both, "AcpToolToolName").Count > 0);
            Require(Texts(both, "AcpAgentSupport").Single() == AcpEntryText.SupportLine("both"), "The tab opens with the line the settings page shows.");
            var groups = both.GetLogicalDescendants().OfType<StackPanel>().Where(panel => panel.Name == "AcpToolGroup").Select(panel => (string)panel.Tag!).ToArray();
            Require(groups.SequenceEqual(["Workspaces", "Processes", "Visualize", "Code intelligence"]), "The tools are grouped by plugin: " + string.Join(",", groups));
            Require(Texts(both, "AcpToolToolName").SequenceEqual(["workspace_create", "set_title", "processes_status", "visualize", "lsp_status"]), "Each tool shows its name.");
            var visualize = Texts(both, "AcpToolToolText")[3];
            Require(Texts(both, "AcpToolToolText")[1] == "Titles this terminal once the task is clear." && visualize.Length <= AgentToolsSection.ShortLength && visualize.EndsWith('…'), "A description is one short line, cut at a word with an ellipsis: " + visualize);
            Require(Texts(both, "AcpToolHeading").Single() == "TEREDITOR TOOLS (5)" && Texts(both, "AcpToolUnconfirmed").Count == 0, "The heading counts the tools; a known agent has no unconfirmed note.");
            Require(AgentToolsSection.ShortDescription("Runs a tool, e.g. a build. Then stops.") == "Runs a tool, e.g. a build.", "A period after e.g. does not end the description.");
            lock (requests) Require(requests.SequenceEqual(["tools"]), "The tab asks the host once, for the tools: " + string.Join(",", requests));

            var fresh = Show(new("junie", "Junie", "/opt/junie"));
            Until(() => Texts(fresh, "AcpToolToolName").Count > 0);
            Require(Texts(fresh, "AcpToolUnconfirmed").Single().Contains("first chat", StringComparison.Ordinal) && Texts(fresh, "AcpAgentSupport").Single() == AcpEntryText.SupportLine(""), "Before its first chat the tools are listed with a note that support is not known yet.");

            // A chat that started after the pane read its agents: the host's answer carries what the agent took, so a stale entry is corrected.
            var stale = Show(new("copilot", "GitHub Copilot", "/opt/copilot"), () => Listed() with { Support = "tools" });
            Until(() => Texts(stale, "AcpToolToolName").Count > 0);
            Require(Texts(stale, "AcpAgentSupport").Single() == AcpEntryText.SupportLine("tools") && Texts(stale, "AcpToolUnconfirmed").Count == 0, "A stale blank entry shows what the host last recorded, with no unconfirmed note.");
            var staleNone = Show(new("copilot", "GitHub Copilot", "/opt/copilot"), () => new([], "", "none"));
            Until(() => Texts(staleNone, "AcpToolNote").Count > 0 && Texts(staleNone, "AcpAgentSupport").Single() == AcpEntryText.SupportLine("none"));
            Require(Texts(staleNone, "AcpToolToolName").Count == 0, "A chat that found the agent takes no MCP turns the list into the plain note.");

            foreach (var support in new[] { "none", "instructions" })
            {
                var without = Show(new("old", "Old Agent", "/opt/old") { TereditorSupport = support });
                Dispatcher.UIThread.RunJobs();
                Require(Texts(without, "AcpToolNote").Single() == "tereditor gives Old Agent no tools. The agent takes no MCP servers, or this host has none to give it." && Texts(without, "AcpToolToolName").Count == 0, $"An agent with support '{support}' gets a plain note and no tool rows.");
                lock (requests) Require(requests.Count == 0, "An agent that takes no MCP servers makes no request.");
            }

            var failing = Show(new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "tools" }, () => new([], "The tools could not be read from tereditor's server."));
            Until(() => Texts(failing, "AcpToolNote").Any(text => text.StartsWith("The tools could not", StringComparison.Ordinal)));
            Console.WriteLine("PASS ACP Capabilities tab: tools grouped by plugin with short descriptions, the unconfirmed note, a plain note for an agent without MCP, errors said plainly");

            if (Environment.GetEnvironmentVariable("TEREDITOR_CHECKS_KEEP") == "1") Capture(window, root, Show);
        }
        finally { window.Content = null; window.Close(); }
    }

    private static void Capture(Window window, string root, Func<AcpAgentEntry, Func<AcpToolList>?, AcpAgentPane> show)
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
                    var pane = show(new("copilot", "GitHub Copilot", "/opt/copilot") { TereditorSupport = "both" }, null);
                    Until(() => Texts(pane, "AcpToolToolName").Count > 0);
                    using (var frame = window.CaptureRenderedFrame()) frame?.Save(CheckRoot.Artifact("acp-capabilities", $"acp-capabilities-{label}-{theme}.png"), PngBitmapEncoderOptions.Default);
                    var plain = show(new("old", "Old Agent", "/opt/old") { TereditorSupport = "none" }, null);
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