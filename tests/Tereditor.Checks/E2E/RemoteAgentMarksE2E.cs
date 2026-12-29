using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Plugins;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.TerminalsE2E;
using static Tereditor.Checks.E2E.TerminalSessionsE2E;

namespace Tereditor.Checks.E2E;

/// <summary>
/// A remote client's rail marks an agent's terminal with the agent's icon as the host's own window does, also for
/// terminals the client never placed (a phone's Projects page lists the desktop's), in the wide frame and on phone pages.
/// A client whose agent plugins speak other wire versions than the host's (a phone behind the desktop) keeps those
/// UI halves off and still marks each terminal, from the host's roster.
/// </summary>
internal static class RemoteAgentMarksE2E
{
    private const string AntigravityAgent = "antigravity-acp";

    // Claude Code's record names its launcher; every other agent's names its plugin.
    private static readonly (string Plugin, string Kind, string Asset)[] Agents =
    [
        ("claude-code", "claude", "asset:claude.svg"), ("codex", "codex", "asset:codex.svg"), ("pi", "pi", "asset:pi.svg"),
        ("omp", "omp", "asset:omp.svg"), ("antigravity", "antigravity", "svg")
    ];

    internal static void Run(string root)
    {
        var project = IsolatedGit.Repository(Path.Combine(root, "remote-agent-marks"));
        var acp = project + "-acp";
        SeedAntigravityIcon(acp);
        using var host = new RemoteHost(project, stateDirectory: project + "-host-state", plugins: seams => seams with
        {
            Builtins = [.. Tereditor.Host.Core.Plugins.BuiltinPlugins.All.Select(plugin => plugin.Manifest.Id != AcpManifest.Id ? plugin
                : (plugin.Manifest, new AcpHost { DataDirectory = acp, EnvironmentVariable = _ => null, Home = acp, SystemPrograms = [] }))]
        });
        // Codex and Claude Code take the program to run; the others are turned on and keep their defaults.
        StateWrites.Wait(() => host.State.ChangeAsync([.. new[] { "claude-code", "codex" }.Select(plugin => HostStateChange.PluginSettings(plugin, "{\"enabled\":true,\"command\":\"/usr/bin/false\"}")),
            .. new[] { AcpManifest.Id, "pi", "omp", "antigravity" }.Select(plugin => HostStateChange.PluginEnabled(plugin, true))]));
        AddAntigravityAgent(host.Address);
        var workspace = "";
        (string Id, string Kind, string Asset)[] marks = [];
        // Closed before the other clients open: AgentChats is one registry for the process, and a client still open would answer for theirs.
        using (var desk = new E2eWorkspace(host.Address, Token, project, project + "-desk-profile", project, terminals: host.Client()))
        {
            Until(() => desk.Window.WorkspaceMounted);
            foreach (var (plugin, _, _) in Agents) Until(() => desk.Workbench.PluginRegistry.Active.Contains(plugin), $"The {plugin} plugin must start.");
            workspace = CreateTerminalWorkspace(desk, "workspace-1");
            for (var index = 1; index < Agents.Length; index++) desk.Window.Layout.NewTerminal(desk.Center);
            Until(() => TerminalTabs(desk).Length == Agents.Length && (host.Host.HostService!.Catalog.Workspaces.GetValueOrDefault(workspace)?.Count ?? 0) == Agents.Length);
            marks = TerminalTabs(desk).Zip(Agents, (tab, agent) => (tab.Id, agent.Kind, agent.Asset)).ToArray();
            foreach (var (tab, kind, _) in marks)
            {
                host.State.SetTerminalAgent(new TerminalRef(workspace, tab), new(kind, "/usr/bin/false"));
                Until(() => desk.Workbench.State.Current.TerminalAgents.Any(agent => agent.Terminal == new TerminalRef(workspace, tab) && agent.Record.Kind == kind));
            }
            foreach (var (tab, kind, asset) in marks)
                Until(() => desk.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "Tab_" + tab.Replace(':', '_').Replace('/', '_') && Drawn(button, asset)),
                    $"The desktop client's own {kind} tab must wear its agent's icon.");
            FailedReadIsNotKept(desk.Workbench.PluginRegistry.Entry("codex")!);
        }

        foreach (var behind in new[] { false, true })
            foreach (var compact in new[] { false, true })
            {
                var profile = project + (behind ? "-behind" : "") + (compact ? "-phone" : "-wide") + "-profile";
                using var client = new E2eWorkspace(host.Address, Token, project, profile, project, terminals: host.Client(), compact: compact,
                    prepare: compact ? DockFrames.HideSides : null, uiPlugins: behind ? Behind() : null);
                Until(() => client.Window.WorkspaceMounted);
                if (compact) client.Click(client.Find<Button>("PageProjects"));
                var frame = (compact ? "phone pages" : "wide frame") + (behind ? " of a client behind its host" : "");
                Until(() => Listed(client, workspace).Length == Agents.Length, $"The {frame} lists the workspace's terminals it never opened.");
                Require(client.Window.Layout.State.Workspaces.GetValueOrDefault(workspace) is null, $"The {frame} client must not have placed the listed terminals.");
                foreach (var (tab, kind, asset) in marks)
                    // Antigravity's own mark comes through ACP's UI half. Behind the host that half is off, and the plugin's glyph stands in.
                    Until(() => Listed(client, workspace).Any(row => Equals(row.Tag, tab) && (behind && kind == "antigravity" ? Glyph(row, "code") : Drawn(row, asset))),
                        $"The {frame} rail must mark the unplaced {kind} terminal with the agent's icon.");
                if (behind)
                    Require(Agents.Where(agent => agent.Plugin != "antigravity").All(agent => !client.Workbench.PluginRegistry.Active.Contains(agent.Plugin)),
                        "The client behind its host must keep the agent plugins' UI halves off.");
                Console.WriteLine($"PASS remote agent marks: the {frame} rail draws the agents' icons on host terminals it never placed");
            }
    }

    // The app's UI halves as an older build has them: every agent's (and ACP's) speaks the wire version before the host's.
    private static IReadOnlyList<(PluginManifest, Func<PluginUIModule>)> Behind() =>
    [
        .. Tereditor.UI.Plugins.BuiltinPlugins.All.Select(plugin =>
            plugin.Manifest.Id != "antigravity" && (plugin.Manifest.Id == AcpManifest.Id || Agents.Any(agent => agent.Plugin == plugin.Manifest.Id))
                ? (plugin.Manifest with { WireVersion = plugin.Manifest.WireVersion - 1 }, plugin.Load) : plugin)
    ];

    // The registry copy and Antigravity's icon as ACP's host half keeps them, written by its own caches with no network.
    private static void SeedAntigravityIcon(string acp) => Task.Run(async () =>
    {
        const string icon = "https://cdn.agentclientprotocol.com/registry/v1/latest/antigravity-acp.svg";
        var registry = $$"""{"version":"1.0.0","agents":[{"id":"{{AntigravityAgent}}","name":"Google Antigravity","version":"1.0.0","description":"d","icon":"{{icon}}","distribution":{"npx":{"package":"x@1.0.0"} } }]}""";
        await new AcpRegistryCache(Path.Combine(acp, "registry"), (_, _, _, _) => Task.FromResult(new AcpFetchResult(200, registry, null, null))).LoadAsync(false, CancellationToken.None);
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path fill="currentColor" d="M4 4h16v16H4z"/></svg>""";
        var icons = new AcpIconCache(Path.Combine(acp, "registry", "icons"), (_, _, _, _) => Task.FromResult(new AcpFetchResult(200, svg, null, null)));
        Require((await icons.LoadAsync([(AntigravityAgent, icon)], false, false, CancellationToken.None)).Count == 1, "The fixture icon is cached.");
    }).GetAwaiter().GetResult();

    private static void AddAntigravityAgent(Uri address)
    {
        using var plugins = new RemotePluginAdapter(address, Token);
        foreach (var json in AcpContract.Contract.Json) PluginJson.Register(json);
        var entry = new AcpAgentEntry(AntigravityAgent, "Google Antigravity", "/usr/bin/false") { Origin = "registry" };
        var refusal = "";
        Until(() =>
        {
            try { Task.Run(async () => await plugins.CallAsync(new(AcpManifest.Id, AcpContract.AddAgent.Name, entry, "check"))).GetAwaiter().GetResult(); return true; }
            // The plugin refuses calls until its host half has started.
            catch (PluginCallException error)
            {
                if (error.Message != refusal) Console.WriteLine("ACP is not ready: " + (refusal = error.Message));
                return false;
            }
        }, "ACP must take the Antigravity agent.");
    }

    // A remote host's asset read that fails with the connection must not leave the fallback glyph for the rest of the run.
    private static void FailedReadIsNotKept(PluginRosterEntry codex)
    {
        var entry = codex with { Id = "codex-asset-check" };
        var read = PluginIcons.ReadAsset;
        var reads = 0;
        try
        {
            PluginIcons.ReadAsset = (_, _, _) => ++reads == 1 ? Task.FromException<byte[]?>(new IOException("The connection dropped.")) : Task.FromResult<byte[]?>(null);
            for (var draw = 0; draw < 3; draw++)
            {
                PluginIcons.Resolve("asset:codex.svg", entry);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            Require(reads == 2, $"A failed asset read is read again and an answered one is kept: {reads} reads.");
        }
        finally { PluginIcons.ReadAsset = read; }
        Console.WriteLine("PASS remote agent marks: a failed icon read is not kept");
    }

    private static Button[] Listed(E2eWorkspace app, string workspace) => [.. app.Window.GetLogicalDescendants().OfType<ContentControl>()
        .Where(host => host.Name == "WorkspaceTabs" && Equals(host.Tag, workspace))
        .SelectMany(host => host.GetLogicalDescendants().OfType<Button>()).Where(button => button.Name == "WorkspaceTabPreview")];

    // The mark is there and its drawing arrived: a remote client reads the asset over the plugin RPC.
    private static bool Drawn(Control row, string asset) => row.GetLogicalDescendants().OfType<AssetIcon>()
        .Any(icon => Equals(icon.Tag, asset) && icon.FindControl<ContentControl>("Image")?.Content is Image);

    // A bundled glyph is its mask, which every drawing of the same name shares.
    private static bool Glyph(Control row, string name)
    {
        var mask = ((Border)Tereditor.Plugins.UI.Kit.Ui.Icon(name)).OpacityMask;
        return row.GetLogicalDescendants().OfType<Border>().Any(border => ReferenceEquals(border.OpacityMask, mask));
    }
}