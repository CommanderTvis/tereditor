using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The MCP SERVERS part of an ACP agent's Capabilities tab: the servers the user added that reach this agent (its own and those for every ACP
/// agent), in the shared capability rows, with Edit…, Disable or Enable and Remove…, then Add an MCP server…. Rows show env and header names,
/// never their values. Every change goes to the host off the UI thread; the list it returns is shown unless the tab was replaced.
/// </summary>
internal sealed class AcpMcpSection : StackPanel
{
    public const string RowPrefix = "AcpMcpServer";

    private readonly IPluginUIContext context;
    private AcpAgentEntry entry;
    private readonly Func<bool> retired;
    private readonly StackPanel rows = new() { Name = "AcpMcpRows", Spacing = 2 };
    private readonly TextBlock status;
    private readonly Button add;
    private IReadOnlyList<AcpMcpServer> all = [];
    private bool loaded, busy;

    public AcpMcpSection(IPluginUIContext context, AcpAgentEntry entry, Func<bool> retired)
    {
        this.context = context; this.entry = entry; this.retired = retired;
        Name = "AcpMcpSection";
        Spacing = 6;
        var heading = AgentCapabilities.Heading("MCP SERVERS");
        heading.Name = "AcpMcpHeading";
        Children.Add(heading);
        var intro = Ui.Note($"Servers you add here are passed to {entry.Name} when a chat starts.", Ui.Muted, 13);
        intro.Name = "AcpMcpIntro";
        Children.Add(intro);
        Children.Add(rows);
        add = Ui.Button("Add an MCP server…", () => _ = EditAsync(null));
        add.Name = "AcpMcpAdd";
        add.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        add.IsEnabled = false;
        Children.Add(add);
        var applies = Ui.Note(AcpMcpDialog.AppliesNote, Ui.Hint, 12);
        applies.Name = "AcpMcpApplies";
        Children.Add(applies);
        status = Ui.Note("", Ui.Danger, 12);
        status.Name = "AcpMcpStatus";
        status.IsVisible = false;
        Children.Add(status);
        AgentCapabilities.Fill(rows, [], RowPrefix, "Reading the servers…");
        Run(() => context.RequestAsync(AcpContract.McpServers, new AcpMcpListParams(entry.Id)), "The servers could not be read: ");
    }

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

    private void Show(AcpMcpServerList list)
    {
        // A chat may have started since the pane read its agents: the host's answer says which forms the agent took.
        if (list.Transports is { } taken && !taken.SequenceEqual(entry.McpTransports)) entry = entry with { McpTransports = taken };
        all = list.Servers;
        loaded = true;
        var items = For(all, entry.Id).Select(server => new AgentCapabilityItem
        {
            Id = server.Name,
            Name = server.Name,
            Scope = server.AgentId.Length == 0 ? "all agents" : "this agent",
            Enabled = server.Enabled,
            Chips = [(server.Transport == "stdio" ? "command" : server.Transport, RowPrefix + "Transport"),
                .. AcpMcpRules.Takes(entry.McpTransports, server.Transport) ? Array.Empty<(string, string)>() : [("not taken", RowPrefix + "NotTaken")]],
            Description = Describe(server) + (AcpMcpRules.Takes(entry.McpTransports, server.Transport) ? "" : $"\n{entry.Name} takes no {server.Transport.ToUpperInvariant()} servers, so it does not get this one."),
            Edit = ("Edit…", () => _ = EditAsync(server), !busy),
            Toggle = (server.Enabled ? "Disable" : "Enable", () => Save(server with { Enabled = !server.Enabled }, server.Name), !busy),
            Remove = ("Remove…", () => _ = RemoveAsync(server), !busy),
            ActionsBelow = true
        });
        AgentCapabilities.Fill(rows, items, RowPrefix, $"No MCP servers are added for {entry.Name}.");
        add.IsEnabled = !busy;
    }

    private void Save(AcpMcpServer server, string previous) =>
        Run(() => context.RequestAsync(AcpContract.SaveMcpServer, new AcpMcpSaveParams(server, previous)), "The server could not be saved: ");

    private async Task EditAsync(AcpMcpServer? server)
    {
        if (!loaded || busy || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (await AcpMcpDialog.ShowAsync(owner, entry, server, all) is { } changed) Save(changed, server?.Name ?? "");
    }

    private async Task RemoveAsync(AcpMcpServer server)
    {
        if (busy || TopLevel.GetTopLevel(this) is not Window owner) return;
        var who = server.AgentId.Length == 0 ? "every ACP agent" : entry.Name;
        if (!await AgentConfirm.ShowAsync(owner, "Remove an MCP server", $"Chats of {who} that start or reopen afterward will not get it.", [("Server", server.Name)], "Remove", "AcpMcpRemoveConfirm")) return;
        Run(() => context.RequestAsync(AcpContract.RemoveMcpServer, new AcpMcpRemoveParams(server.Name)), "The server could not be removed: ");
    }

    // One request at a time, off the UI thread; the answer is applied only while this tab is still shown.
    private void Run(Func<ValueTask<AcpMcpServerList>> request, string failure)
    {
        busy = true;
        if (loaded) Show(new(all));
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
                status.Text = error;
                status.IsVisible = error.Length > 0;
                Show(read ?? new(all));
            });
        });
    }
}