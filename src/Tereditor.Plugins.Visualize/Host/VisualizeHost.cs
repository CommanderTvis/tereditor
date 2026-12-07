using System.Text.Json.Serialization.Metadata;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Visualize.Host;

public sealed class VisualizeHost : PluginHostModule
{
    internal VisualizationStore Store { get; } = new();

    /// <summary>The list item about <c>visualize</c> in the instructions agent plugins give sessions (H20).</summary>
    internal const string Guidance = "`visualize`: Mermaid diagrams, hand-written SVG (theme colors via currentColor/var(--fg|--bg|--accent)) or option comparisons instead of ASCII art/tables when clearer. Each call replaces the live view; `visualize_read` returns what it shows and what the user selected; `visualize_clear` removes the view.";

    public override PluginContract Contract => VisualizeContract.Contract;

    public override IJsonTypeInfoResolver Json => VisualizeHostJson.Default;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        context.Prompt(new PromptContribution { Id = "visualize", Title = "Visualize", Description = "Draw Mermaid diagrams and option comparisons with visualize instead of ASCII art.", Text = Guidance, Order = 10 });
        Store.Connect(
            payload => context.Publish(VisualizeContract.Changed, payload),
            (workspaceId, tabKey) => context.AgentRecord(new TerminalRef(workspaceId, tabKey))?.SessionId,
            new Persistence(context),
            // A chat's child holds a token but runs no terminal: its drawings open as a tab of their own unless its chat tab hosts a pane.
            (workspaceId, tabKey) => context.Terminals().Any(item => item.Terminal.WorkspaceId == workspaceId && item.Terminal.TabKey == tabKey),
            // A host with no state directory has nowhere to remember the files, so drawings stay in memory only.
            context.StateDirectory is null ? null : new VisualizationSourceFiles(VisualizationSourceFiles.DefaultDirectory(), context.ReadState<string[]>(VisualizationStore.FilesStateName, []),
                paths => context.WriteState(VisualizationStore.FilesStateName, paths.ToArray())));
        Store.SweepSourceFiles();

        context.Method(VisualizeContract.Report, (report, _, _) =>
        {
            Store.ReportRender(report.WorkspaceId, report.TabKey, report.Revision, report.Error);
            return ValueTask.FromResult(new Ack(true));
        });
        context.Method(VisualizeContract.Select, (report, _, _) =>
        {
            Store.ReportSelection(report.WorkspaceId, report.TabKey, report.Revision, report.Text);
            return ValueTask.FromResult(new Ack(true));
        });
        context.Method(VisualizeContract.Hosting, (report, _, _) =>
        {
            Store.SetHosting(report.WorkspaceId, report.TabKey, report.Present);
            return ValueTask.FromResult(new Ack(true));
        });
        context.Method(VisualizeContract.Get, (query, _, _) => ValueTask.FromResult(Store.ForWorkspace(query.WorkspaceId)));

        context.OnTerminal(change =>
        {
            if (change is TerminalClosed closed) Store.TerminalClosed(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
            if (change is TerminalAgentChanged { Record.SessionId: { Length: > 0 } sessionId } agent)
                Store.AdoptForSession(agent.Terminal.WorkspaceId, agent.Terminal.TabKey, sessionId);
        });
        context.OnWorkspace(change =>
        {
            if (change is WorkspaceRemoved removed) Store.Forget(removed.Id);
        });

        context.Tool(new PluginTool<VisualizeParams>("visualize", "Visualize", VisualizationStore.ToolDescription, async (arguments, call, cancellationToken) =>
            call.Terminal is { } terminal
                ? await Store.RunTool(terminal, arguments, cancellationToken)
                : new PluginToolResult("visualize is only available from a terminal.") { IsError = true }));
        // Bound to the calling terminal like visualize, so no argument can name another terminal's view.
        context.Tool(new PluginTool<VisualizeReadParams>("visualize_read", "Read Visualization", VisualizationStore.ReadDescription, (_, call, _) =>
            ValueTask.FromResult(call.Terminal is { } terminal
                ? new PluginToolResult(Store.Read(terminal.WorkspaceId, terminal.TabKey).ToJsonString())
                : new PluginToolResult("visualize_read is only available from a terminal.") { IsError = true })));

        context.Tool(new PluginTool<VisualizeClearParams>("visualize_clear", "Clear Visualization", VisualizationStore.ClearDescription, (_, call, _) =>
            ValueTask.FromResult(call.Terminal is { } terminal
                ? new PluginToolResult(Store.Clear(terminal.WorkspaceId, terminal.TabKey) ? "Cleared the visualization. Call visualize to draw a new one." : "Nothing was shown.")
                : new PluginToolResult("visualize_clear is only available from a terminal.") { IsError = true })));

        return ValueTask.FromResult<PluginDisposer?>(() =>
        {
            Store.Connect(null, null);
            return ValueTask.CompletedTask;
        });
    }

    private sealed class Persistence(IPluginHostContext context) : VisualizationStore.IPersistence
    {
        public Dictionary<string, Dictionary<string, TerminalVisualization>> Read() =>
            context.ReadState<Dictionary<string, Dictionary<string, TerminalVisualization>>>(VisualizationStore.StateName, []);

        public void Write(Dictionary<string, Dictionary<string, TerminalVisualization>> value) => context.WriteState(VisualizationStore.StateName, value);
    }
}