using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// The Capabilities tab of one ACP agent: what tereditor gives its sessions (the line the settings page shows), then the tools the MCP server
/// lists, grouped by plugin, or a plain note when the agent cannot take them. The list is read off the UI thread when the tab is built and
/// dropped when a newer tab replaced this one.
/// </summary>
internal sealed class AcpCapabilitiesView : StackPanel
{
    public const string Prefix = "AcpTool";

    private readonly ContentControl list = new() { Name = "AcpToolsList" };
    private readonly TextBlock support;
    private bool retired;

    public AcpCapabilitiesView(IPluginUIContext context, AcpAgentEntry entry, string workspaceId)
    {
        Name = "AcpCapabilities";
        Spacing = 8;
        support = Ui.Note(AcpEntryText.SupportLine(entry.TereditorSupport), Ui.Muted, 13);
        support.Name = "AcpAgentSupport";
        Children.Add(support);
        Children.Add(list);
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

    private static Control NoTools(AcpAgentEntry entry) =>
        AgentToolsSection.Note($"tereditor gives {entry.Name} no tools. The agent takes no MCP servers, or this host has none to give it.", Prefix);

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
        var section = (StackPanel)AgentToolsSection.Create([.. read.Groups.Select(group => new AgentToolGroup(group.Source, [.. group.Tools.Select(tool => new AgentTool(tool.Name, tool.Description))]))], Prefix);
        // Before its first chat nobody knows whether the agent takes them; say so under the list, never instead of it.
        if (entry.TereditorSupport.Length == 0)
        {
            var unsure = Ui.Note($"tereditor offers these to every chat. Whether {entry.Name} takes them is known after its first chat.", Ui.Hint, 12);
            unsure.Name = Prefix + "Unconfirmed";
            section.Children.Insert(1, unsure);
        }
        list.Content = section;
    }
}