using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Capabilities tab of one ACP agent: what tereditor gives its sessions (the line the settings page shows); tereditor's tools as one
/// line with their count that opens a popup listing them by plugin (<see cref="AcpToolsPopup"/>), or a plain note when the agent cannot take
/// them; then the MCP servers the user added for this agent or for every ACP agent (<see cref="AcpMcpSection"/>). Both lists are read off
/// the UI thread when the tab is built and dropped when a newer tab replaced this one.
/// </summary>
internal sealed class AcpCapabilitiesView : StackPanel
{
    public const string Prefix = "AcpTool";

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
        list.Content = AgentToolsSection.Note("Reading the tools…", Prefix);
        _ = Task.Run(async () =>
        {
            AcpToolList read;
            try { read = await context.RequestAsync(AcpContract.Tools, new AcpToolsParams(workspaceId, entry.Id)) ?? new([], "tereditor sent no tool list."); }
            catch (Exception error) when (error is not OperationCanceledException) { read = new([], "The tools could not be read: " + error.Message); }
            Dispatcher.UIThread.Post(() => Show(entry, read));
        });
    }

    /// <summary>Stops a late answer from changing a tab that was replaced.</summary>
    public void Retire() => retired = true;

    /// <summary>The words of the tools line: how many tools from how many sources.</summary>
    public static string CountLine(IReadOnlyList<AgentToolGroup> groups)
    {
        var tools = groups.Sum(group => group.Tools.Count);
        var sources = groups.Count(group => group.Tools.Count > 0);
        return $"{tools} {(tools == 1 ? "tool" : "tools")} from {sources} {(sources == 1 ? "source" : "sources")}";
    }

    private static Control NoTools(AcpAgentEntry entry) =>
        AgentToolsSection.Note($"tereditor gives {entry.Name} no tools of its own. The agent takes no tereditor server, or this host has none to give it.", Prefix);

    private void Show(AcpAgentEntry entry, AcpToolList read)
    {
        if (retired) return;
        // A chat may have started since the pane read its agents: the host's answer says what the agent last took.
        if (read.Support is { } current && current != entry.TereditorSupport)
        {
            entry = entry with { TereditorSupport = current };
            support.Text = AcpEntryText.SupportLine(current);
        }
        if (entry.TereditorSupport is "instructions" or "none") { list.Content = NoTools(entry); return; }
        if (read.Error.Length > 0) { list.Content = AgentToolsSection.Note(read.Error, Prefix); return; }
        if (read.Groups.Count == 0) { list.Content = AgentToolsSection.Note("tereditor lists no tools for this project.", Prefix); return; }
        IReadOnlyList<AgentToolGroup> groups = [.. read.Groups.Select(group => new AgentToolGroup(group.Source, [.. group.Tools.Select(tool => new AgentTool(tool.Name, tool.Description))]))];
        // One line with the count; the list with descriptions is in its own popup, so the tab stays short.
        var section = new StackPanel { Name = Prefix + "Section", Spacing = 6 };
        var heading = AgentCapabilities.Heading("TEREDITOR TOOLS");
        heading.Name = Prefix + "Heading";
        section.Children.Add(heading);
        var open = Ui.Button(CountLine(groups), () => _ = OpenAsync(entry.Name, groups));
        open.Name = "AcpToolsOpen";
        open.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        ToolTip.SetTip(open, "Show the tools and what each does");
        section.Children.Add(open);
        // Before its first chat nobody knows whether the agent takes them; say so under the line, never instead of it.
        if (entry.TereditorSupport.Length == 0)
        {
            var unsure = Ui.Note($"tereditor offers these to every chat. Whether {entry.Name} takes them is known after its first chat.", Ui.Hint, 12);
            unsure.Name = Prefix + "Unconfirmed";
            section.Children.Add(unsure);
        }
        list.Content = section;
    }

    private async Task OpenAsync(string agentName, IReadOnlyList<AgentToolGroup> groups)
    {
        if (TopLevel.GetTopLevel(this) is Window owner) await AcpToolsPopup.ShowAsync(owner, agentName, groups);
    }
}