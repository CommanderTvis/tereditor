using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The MCP servers the user added in tereditor that reach an ACP agent (its own and those for every ACP agent), as rows of the Capabilities
/// tab's MCP SERVERS band, with Edit…, Turn off or Turn on and Remove… in each row's menu. Rows show env and header names, never their values.
/// Every change goes to the host off the UI thread; the list it returns is shown unless the tab was replaced.
/// </summary>
/// <param name="view">The tab, whose window the dialogs open over.</param>
/// <param name="retired">Whether the tab was replaced.</param>
/// <param name="changed">Draws the rows again.</param>
internal sealed class AcpMcpServers(IPluginUIContext context, AcpAgentEntry entry, Control view, Func<bool> retired, Action changed)
{
    public const string RowPrefix = "AcpMcpServer";

    private AcpAgentEntry entry = entry;
    private IReadOnlyList<AcpMcpServer> all = [];
    private bool busy;

    /// <summary>False until the host has answered once.</summary>
    public bool Loaded { get; private set; }
    /// <summary>Whether a server can be added now: the list is known and no change runs.</summary>
    public bool Ready => Loaded && !busy;
    /// <summary>Why the last request failed; empty when it did not.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>Asks the host for the servers.</summary>
    public void Read() => Run(() => context.RequestAsync(AcpContract.McpServers, new AcpMcpListParams(entry.Id)), "The servers could not be read: ");

    /// <summary>Opens the form that adds a server.</summary>
    public void Add() => _ = EditAsync(null);

    /// <summary>The servers that reach this agent, in the host's order.</summary>
    public static IEnumerable<AcpMcpServer> For(IEnumerable<AcpMcpServer> servers, string agentId) => servers.Where(server => server.Reaches(agentId));

    /// <summary>What a row says under the name: the command or URL, then the names (never the values) of its env and headers.</summary>
    public static string Describe(AcpMcpServer server)
    {
        var target = server.Transport == "stdio" ? string.Join(' ', new[] { server.Command }.Concat(server.Args)) : server.Url;
        var names = server.Transport == "stdio" ? server.Env.Keys : server.Headers.Keys;
        var label = server.Transport == "stdio" ? "Environment: " : "Headers: ";
        return names.Count() == 0 ? target : target + "\n" + label + string.Join(", ", names);
    }

    private void Take(AcpMcpServerList list)
    {
        // A chat may have started since the pane read its agents: the host's answer says which forms the agent took.
        if (list.Transports is { } taken && !taken.SequenceEqual(entry.McpTransports)) entry = entry with { McpTransports = taken };
        all = list.Servers;
        Loaded = true;
    }

    /// <summary>One shared row for each server that reaches this agent.</summary>
    public IEnumerable<Control> Rows() => For(all, entry.Id).Select(server =>
    {
        var takes = AcpMcpRules.Takes(entry.McpTransports, server.Transport);
        return AgentCapabilities.Row(new AgentCapabilityItem
        {
            Id = server.Name,
            Name = server.Name,
            Scope = server.AgentId.Length == 0 ? "all agents" : "this agent",
            Enabled = server.Enabled,
            Chips = [(server.Transport == "stdio" ? "command" : server.Transport, RowPrefix + "Transport"), .. takes ? Array.Empty<(string, string)>() : [("not taken", RowPrefix + "NotTaken")]],
            Detail = Describe(server),
            Description = takes ? "" : $"{entry.Name} takes no {server.Transport.ToUpperInvariant()} servers, so it does not get this one.",
            Edit = ("Edit…", () => _ = EditAsync(server), !busy),
            Toggle = (AgentCapabilities.ToggleLabel(server.Enabled), () => Save(server with { Enabled = !server.Enabled }, server.Name), !busy),
            Remove = ("Remove…", () => _ = RemoveAsync(server), !busy)
        }, RowPrefix);
    });

    private void Save(AcpMcpServer server, string previous) =>
        Run(() => context.RequestAsync(AcpContract.SaveMcpServer, new AcpMcpSaveParams(server, previous)), "The server could not be saved: ");

    private async Task EditAsync(AcpMcpServer? server)
    {
        if (!Ready || TopLevel.GetTopLevel(view) is not Window owner) return;
        if (await AcpMcpDialog.ShowAsync(owner, entry, server, all) is { } changed) Save(changed, server?.Name ?? "");
    }

    private async Task RemoveAsync(AcpMcpServer server)
    {
        if (busy || TopLevel.GetTopLevel(view) is not Window owner) return;
        var who = server.AgentId.Length == 0 ? "every ACP agent" : entry.Name;
        if (!await AgentConfirm.ShowAsync(owner, "Remove an MCP server", $"Chats of {who} that start or reopen afterward will not get it.", [("Server", server.Name)], "Remove", "AcpMcpRemoveConfirm")) return;
        Run(() => context.RequestAsync(AcpContract.RemoveMcpServer, new AcpMcpRemoveParams(server.Name)), "The server could not be removed: ");
    }

    // One request at a time, off the UI thread; the answer is applied only while this tab is still shown.
    private void Run(Func<ValueTask<AcpMcpServerList>> request, string failure)
    {
        busy = true;
        if (Loaded) changed();
        _ = Task.Run(async () =>
        {
            AcpMcpServerList? read = null;
            string error = "";
            try { read = await request(); }
            catch (Exception exception) when (exception is not OperationCanceledException) { error = failure + exception.Message; }
            Dispatcher.UIThread.Post(() =>
            {
                if (retired()) return;
                busy = false;
                Problem = error;
                Take(read ?? new(all));
                changed();
            });
        });
    }
}