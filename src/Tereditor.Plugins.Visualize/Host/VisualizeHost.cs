using System.Text.Json.Serialization.Metadata;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Visualize.Host;

public sealed class VisualizeHost : PluginHostModule
{
    internal VisualizationStore Store { get; } = new();

    internal A2uiStore Surfaces { get; } = new();

    // Lives as long as the stores, across activations; what it remembers is written through the activation of the moment.
    private VisualizationFiles? files;
    private IPluginHostContext? active;

    /// <summary>The one list item about this plugin's tools in the instructions agent plugins give sessions (H20): when to draw, when to send a surface.</summary>
    internal const string Guidance =
        "`visualize` and `a2ui` show things in one pane beside your tab. Use them instead of ASCII art/tables when clearer. " +
        "A picture to look at is `visualize`: Mermaid diagrams, hand-written SVG (theme colors via currentColor/var(--fg|--bg|--accent)), " +
        "Markdown or option comparisons. Each call replaces the live view; `visualize_read` returns what it shows and what the user selected; " +
        "`visualize_clear` removes the view. Something to fill in or press, or structured results, is `a2ui`: an interactive A2UI 1.0 surface " +
        "(form, card, choices, tabs, buttons), also when you need structured input. Later calls patch it in place; set `waitSeconds` (at most 600) to get the user's button " +
        "press back in the result, else it is sent to you as a prompt when you are idle. `a2ui_read` returns the surfaces and the " +
        "values the user entered. The live view and the surfaces show together; neither replaces the other. Text the user selects in a surface reaches you as your selection. " +
        A2uiStore.TextFeatures + " " + A2uiStore.MediaRules;

    public override PluginContract Contract => VisualizeContract.Contract;

    public override IJsonTypeInfoResolver Json => VisualizeHostJson.Default;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        active = context;
        // A host with no state directory has nowhere to remember the files, so everything stays in memory only.
        if (context.StateDirectory is not null)
            files ??= new VisualizationFiles(VisualizationFiles.DefaultDirectory(), context.ReadState<string[]>(VisualizationStore.FilesStateName, []),
                paths => active?.WriteState(VisualizationStore.FilesStateName, paths.ToArray()));
        context.Prompt(new PromptContribution { Id = "visualize", Title = "Visualize", Description = "Show diagrams and comparisons, and ask for input with forms, in the pane beside the agent's tab.", Text = Guidance, Order = 10 });
        Store.Connect(
            payload => context.Publish(VisualizeContract.Changed, payload),
            (workspaceId, tabKey) => context.AgentRecord(new TerminalRef(workspaceId, tabKey))?.SessionId,
            new Persistence(context),
            // A chat's child holds a token but runs no terminal: its drawings open as a tab of their own unless its chat tab hosts a pane.
            (workspaceId, tabKey) => context.Terminals().Any(item => item.Terminal.WorkspaceId == workspaceId && item.Terminal.TabKey == tabKey),
            files);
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

        ActivateSurfaces(context);

        context.OnTerminal(change =>
        {
            if (change is TerminalClosed closed)
            {
                Store.TerminalClosed(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
                Surfaces.TabClosed(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
                files?.DeleteTab(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
            }
            if (change is TerminalAgentChanged { Record.SessionId: { Length: > 0 } sessionId } agent)
                Store.AdoptForSession(agent.Terminal.WorkspaceId, agent.Terminal.TabKey, sessionId);
        });
        context.OnWorkspace(change =>
        {
            if (change is not WorkspaceRemoved removed) return;
            Store.Forget(removed.Id);
            Surfaces.Forget(removed.Id);
            files?.DeleteWorkspace(removed.Id);
        });

        context.Tool(new PluginTool<VisualizeParams>("visualize", "Visualize", VisualizationStore.ToolDescription, async (arguments, call, cancellationToken) =>
            call.Terminal is { } terminal
                ? await Store.RunTool(terminal, arguments, cancellationToken)
                : new PluginToolResult("visualize is only available from a terminal.") { IsError = true }));
        // Bound to the calling terminal like visualize, so no argument can name another terminal's view. Reading and clearing are tools of
        // their own, not actions of visualize, because its schema requires a type.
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
            Surfaces.Connect(null);
            return ValueTask.CompletedTask;
        });
    }

    private void ActivateSurfaces(IPluginHostContext context)
    {
        Surfaces.Connect(
            payload => context.Publish(VisualizeContract.SurfacesChanged, payload),
            // Only a terminal running an agent gets text typed in: a bare shell would take it as a command line.
            (workspaceId, tabKey) => context.Terminals().Any(item => item.Terminal.WorkspaceId == workspaceId && item.Terminal.TabKey == tabKey)
                && context.AgentRecord(new TerminalRef(workspaceId, tabKey)) is not null,
            // The fallback when no client delivers it: no carriage return, the text waits in the agent's prompt.
            (terminal, text) => context.WriteTerminal(terminal, text),
            new SurfacePersistence(context));

        context.Method(VisualizeContract.Surfaces, (query, _, _) => ValueTask.FromResult(Surfaces.ForWorkspace(query.WorkspaceId)));
        context.Method(VisualizeContract.Send, (send, _, _) => ValueTask.FromResult(Surfaces.Receive(send.WorkspaceId, send.TabKey, send.Messages, send.ClientDelivers)));
        context.Method(VisualizeContract.Edit, (edit, _, _) => ValueTask.FromResult(Surfaces.Edit(edit.WorkspaceId, edit.TabKey, edit.SurfaceId, edit.Path, edit.Value)));
        context.Method(VisualizeContract.Close, (close, _, _) =>
        {
            files?.Delete(close.WorkspaceId, close.TabKey, close.SurfaceId);
            return ValueTask.FromResult(Surfaces.Close(close.WorkspaceId, close.TabKey, close.SurfaceId));
        });
        context.Method(VisualizeContract.Transcript, (transcript, _, _) =>
            ValueTask.FromResult(new A2uiTranscriptResult(files?.Write(transcript.WorkspaceId, transcript.TabKey, transcript.Text, transcript.SurfaceId))));
        context.Method(VisualizeContract.Media, async (media, _, cancellationToken) =>
        {
            var roots = new List<string>();
            if (Surfaces.Cwd(media.WorkspaceId, media.TabKey) is { } cwd) roots.Add(cwd);
            if (await context.WorkspaceAsync(media.WorkspaceId, cancellationToken) is { } workspace) roots.Add(workspace.Path);
            var file = await A2uiMediaLoader.LoadAsync(media.Url, roots, cancellationToken);
            return new A2uiMediaResult(file.Bytes is { } bytes ? Convert.ToBase64String(bytes) : null, file.MimeType) { Error = file.Error };
        });

        context.Tool(new PluginTool<A2uiToolParams>("a2ui", "Show Surface", A2uiStore.ToolDescription, async (arguments, call, cancellationToken) =>
            call.Terminal is { } terminal
                ? await Surfaces.RunTool(terminal, call.Cwd, arguments, cancellationToken)
                : new PluginToolResult("a2ui is only available from a terminal or chat.") { IsError = true }));
        // Bound to the calling tab like a2ui, so no argument can name another tab's surfaces.
        context.Tool(new PluginTool<A2uiReadParams>("a2ui_read", "Read Surfaces", A2uiStore.ReadDescription, (_, call, _) =>
            ValueTask.FromResult(call.Terminal is { } terminal
                ? new PluginToolResult(Surfaces.Read(terminal.WorkspaceId, terminal.TabKey).ToJsonString())
                : new PluginToolResult("a2ui_read is only available from a terminal or chat.") { IsError = true })));
    }

    private sealed class SurfacePersistence(IPluginHostContext context) : A2uiStore.IPersistence
    {
        public Dictionary<string, Dictionary<string, A2uiStoredTab>> Read() =>
            context.ReadState<Dictionary<string, Dictionary<string, A2uiStoredTab>>>(A2uiStore.StateName, []);

        public void Write(Dictionary<string, Dictionary<string, A2uiStoredTab>> value) => context.WriteState(A2uiStore.StateName, value);
    }

    private sealed class Persistence(IPluginHostContext context) : VisualizationStore.IPersistence
    {
        public Dictionary<string, Dictionary<string, TerminalVisualization>> Read() =>
            context.ReadState<Dictionary<string, Dictionary<string, TerminalVisualization>>>(VisualizationStore.StateName, []);

        public void Write(Dictionary<string, Dictionary<string, TerminalVisualization>> value) => context.WriteState(VisualizationStore.StateName, value);
    }
}