using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Capabilities tab of one ACP agent: what tereditor gives its sessions (the line the settings page shows); tereditor's tools as the
/// shared row whose count button opens a popup listing them by plugin (<see cref="TereditorToolsPopup"/>), or a plain note when the agent cannot take
/// them; then the MCP servers the user added for this agent or for every ACP agent (<see cref="AcpMcpSection"/>). Both lists are read off
/// the UI thread when the tab is built and dropped when a newer tab replaced this one.
/// </summary>
internal sealed class AcpCapabilitiesView : StackPanel
{
    private readonly ContentControl list = new() { Name = "AcpToolsList" };
    private readonly TextBlock support;
    private readonly AcpMcpSection servers;
    private bool retired;

    public AcpCapabilitiesView(IPluginUIContext context, AcpAgentEntry entry, string workspaceId)
    {
        Name = "AcpCapabilities";
        Spacing = 8;
        support = Ui.Note(AcpEntryText.SupportLine(entry.TereditorSupport), Ui.Muted, 13);
        support.Name = "AcpAgentSupport";
        Children.Add(support);
        Children.Add(list);
        servers = new AcpMcpSection(context, entry, () => retired);
        servers.Margin = new Thickness(0, 6, 0, 0);
        Children.Add(servers);
        // An agent that takes neither server form gets no tools from tereditor: no request, only the plain note.
        if (entry.TereditorSupport is "instructions" or "none")
        {
            list.Content = NoTools(entry);
            return;
        }
        list.Content = TereditorToolsRow.Create(TereditorToolsState.Unconfirmed, [], "Reading the tools…");
        _ = Task.Run(async () =>
        {
            ListedTools read;
            try { read = await context.RequestAsync(AgentToolsContract.Tools, new AgentToolsParams(workspaceId, entry.Id)) ?? new([], "tereditor sent no tool list."); }
            catch (Exception error) when (error is not OperationCanceledException) { read = new([], "The tools could not be read: " + error.Message); }
            Dispatcher.UIThread.Post(() => Show(entry, read));
        });
    }

    /// <summary>Stops a late answer from changing a tab that was replaced.</summary>
    public void Retire() => retired = true;

    private static Control NoTools(AcpAgentEntry entry) =>
        TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], $"tereditor gives {entry.Name} no tools of its own. The agent takes no tereditor server, or this host has none to give it.");

    private void Show(AcpAgentEntry entry, ListedTools read)
    {
        if (retired) return;
        // A chat may have started since the pane read its agents: the host's answer says what the agent last took.
        if (read.Support is { } current && current != entry.TereditorSupport)
        {
            entry = entry with { TereditorSupport = current };
            support.Text = AcpEntryText.SupportLine(current);
        }
        if (entry.TereditorSupport is "instructions" or "none") { list.Content = NoTools(entry); return; }
        if (read.Error.Length > 0) { list.Content = TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], read.Error); return; }
        if (read.Groups.Count == 0) { list.Content = TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], "tereditor lists no tools for this project."); return; }
        IReadOnlyList<AgentToolGroup> groups = [.. read.Groups.Select(group => new AgentToolGroup(group.Source, [.. group.Tools.Select(tool => new AgentTool(tool.Name, tool.Description))]))];
        // The shared row shows the count button; the list with descriptions is in its popup, so the tab stays short. Before the first chat
        // nobody knows whether the agent takes the tools, and the row says so.
        var state = entry.TereditorSupport.Length == 0 ? TereditorToolsState.Unconfirmed : TereditorToolsState.Provided;
        list.Content = TereditorToolsRow.Create(state, groups, agentName: entry.Name);
    }
}