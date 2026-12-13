using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The tereditor tools row of an agent's Capabilities tab, with its list: the one place every agent (Claude Code, Codex, Pi, omp, and ACP with
/// its child plugins) reads the tools through the shared host call <see cref="AgentToolsContract.Tools"/>, so the count and the popup are the
/// same everywhere and are what the agent's sessions get (a disabled plugin's tools are not listed). It reads nothing at startup or while it is built:
/// the request goes out the first time the tab is shown, off the UI thread, and an answer for a workspace that is no longer the current one is dropped.
/// An agent that does not get the tools (<see cref="TereditorToolsState.Off"/> or <see cref="TereditorToolsState.Unavailable"/>) shows the row with no list.
/// </summary>
public sealed class TereditorToolsView : ContentControl
{
    private readonly IPluginUIContext context;
    private readonly Func<string?> workspaceId;
    private readonly TereditorToolsState state;
    private readonly string agentName;
    private string? loadedFor;
    private int version;

    /// <param name="context">The agent plugin's context; its host half serves <see cref="AgentToolsContract.Tools"/>.</param>
    /// <param name="workspaceId">The workspace the tab shows now; null while there is none. Read when the tab is shown and again when an answer arrives.</param>
    /// <param name="state">Whether the sessions get tereditor's server; only <see cref="TereditorToolsState.Provided"/> lists tools.</param>
    /// <param name="reason">Words that replace the provenance line when the agent does not get the tools.</param>
    /// <param name="agentName">The agent's name, for the popup's first line.</param>
    public TereditorToolsView(IPluginUIContext context, Func<string?> workspaceId, TereditorToolsState state, string reason = "", string agentName = "")
    {
        this.context = context; this.workspaceId = workspaceId; this.state = state; this.agentName = agentName;
        Content = state == TereditorToolsState.Provided
            ? TereditorToolsRow.Create(state, [], "Reading the tools…", agentName)
            : TereditorToolsRow.Create(state, [], reason, agentName);
    }

    /// <summary>Whether the list was asked for: false for an agent that does not get the tools, and before the tab was shown.</summary>
    public bool Requested => loadedFor is not null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Load();
    }

    /// <summary>Reads again when the workspace shown is not the one last read; does nothing while the view is not on screen or the workspace is the same.</summary>
    public void Refresh()
    {
        if (TopLevel.GetTopLevel(this) is not null) Load();
    }

    private void Load()
    {
        var id = workspaceId();
        if (state != TereditorToolsState.Provided || string.IsNullOrEmpty(id) || loadedFor == id) return;
        loadedFor = id;
        var mine = ++version;
        _ = Task.Run(async () =>
        {
            ListedTools read;
            try { read = await context.RequestAsync(AgentToolsContract.Tools, new AgentToolsParams(id)) ?? new([], "tereditor sent no tool list."); }
            catch (Exception error) when (error is not OperationCanceledException) { read = new([], "The tools could not be read: " + error.Message); }
            Dispatcher.UIThread.Post(() => Show(read, id, mine));
        });
    }

    private void Show(ListedTools read, string id, int mine)
    {
        // A newer request, or another workspace now shown, owns the row.
        if (mine != version || workspaceId() != id) return;
        if (read.Error.Length > 0 || read.Groups.Count == 0)
        {
            loadedFor = null;
            Content = TereditorToolsRow.Create(TereditorToolsState.Unavailable, [], read.Error.Length > 0 ? read.Error : "tereditor lists no tools for this project.", agentName);
            return;
        }
        IReadOnlyList<AgentToolGroup> groups = [.. read.Groups.Select(group => new AgentToolGroup(group.Source, [.. group.Tools.Select(tool => new AgentTool(tool.Name, tool.Description))]))];
        Content = TereditorToolsRow.Create(state, groups, agentName: agentName);
    }
}