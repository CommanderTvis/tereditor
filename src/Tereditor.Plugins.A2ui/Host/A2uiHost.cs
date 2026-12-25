using System.Text.Json.Serialization.Metadata;

using Tereditor.A2ui;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.A2ui.Host;

public sealed class A2uiHost : PluginHostModule
{
    internal A2uiStore Store { get; } = new();

    private readonly A2uiTranscriptFiles transcripts = new(A2uiTranscriptFiles.DefaultDirectory());

    /// <summary>The list item about <c>a2ui</c> in the instructions agent plugins give sessions.</summary>
    internal const string Guidance =
        "`a2ui`: an interactive A2UI 1.0 surface (form, card, choices, tabs, buttons) beside your tab when you need structured input " +
        "or want to show structured results. Later calls patch it in place; set `waitSeconds` (at most 600) to get the user's button " +
        "press back in the result, else it is sent to you as a prompt when you are idle. `a2ui_read` returns the surfaces and the " +
        "values the user entered. Text the user selects in a surface reaches you as your selection. " + A2uiStore.TextFeatures + " " +
        A2uiStore.MediaRules;

    public override PluginContract Contract => A2uiContract.Contract;

    public override IJsonTypeInfoResolver Json => A2uiHostJson.Default;

    public override ValueTask<PluginDisposer?> ActivateAsync(IPluginHostContext context)
    {
        transcripts.Sweep();
        context.Prompt(new PromptContribution { Id = "a2ui", Title = "Agent UI", Description = "Ask for structured input with an A2UI form beside the agent's tab.", Text = Guidance, Order = 11 });
        Store.Connect(
            payload => context.Publish(A2uiContract.Changed, payload),
            // Only a terminal running an agent gets text typed in: a bare shell would take it as a command line.
            (workspaceId, tabKey) => context.Terminals().Any(item => item.Terminal.WorkspaceId == workspaceId && item.Terminal.TabKey == tabKey)
                && context.AgentRecord(new TerminalRef(workspaceId, tabKey)) is not null,
            // The fallback when no client delivers it: no carriage return, the text waits in the agent's prompt.
            (terminal, text) => context.WriteTerminal(terminal, text),
            new Persistence(context));

        context.Method(A2uiContract.Get, (query, _, _) => ValueTask.FromResult(Store.ForWorkspace(query.WorkspaceId)));
        context.Method(A2uiContract.Send, (send, _, _) => ValueTask.FromResult(Store.Receive(send.WorkspaceId, send.TabKey, send.Messages, send.ClientDelivers)));
        context.Method(A2uiContract.Edit, (edit, _, _) => ValueTask.FromResult(Store.Edit(edit.WorkspaceId, edit.TabKey, edit.SurfaceId, edit.Path, edit.Value)));
        context.Method(A2uiContract.Close, (close, _, _) =>
        {
            transcripts.Delete(close.WorkspaceId, close.TabKey, close.SurfaceId);
            return ValueTask.FromResult(Store.Close(close.WorkspaceId, close.TabKey, close.SurfaceId));
        });
        context.Method(A2uiContract.Transcript, (transcript, _, _) =>
            ValueTask.FromResult(new A2uiTranscriptResult(transcripts.Write(transcript.WorkspaceId, transcript.TabKey, transcript.SurfaceId, transcript.Text))));
        context.Method(A2uiContract.Media, async (media, _, cancellationToken) =>
        {
            var roots = new List<string>();
            if (Store.Cwd(media.WorkspaceId, media.TabKey) is { } cwd) roots.Add(cwd);
            if (await context.WorkspaceAsync(media.WorkspaceId, cancellationToken) is { } workspace) roots.Add(workspace.Path);
            var file = await A2uiMediaLoader.LoadAsync(media.Url, roots, cancellationToken);
            return new A2uiMediaResult(file.Bytes is { } bytes ? Convert.ToBase64String(bytes) : null, file.MimeType) { Error = file.Error };
        });

        context.OnTerminal(change =>
        {
            if (change is not TerminalClosed closed) return;
            Store.TabClosed(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
            transcripts.Delete(closed.Terminal.WorkspaceId, closed.Terminal.TabKey);
        });
        context.OnWorkspace(change =>
        {
            if (change is WorkspaceRemoved removed) Store.Forget(removed.Id);
        });

        context.Tool(new PluginTool<A2uiToolParams>("a2ui", "Agent UI", A2uiStore.ToolDescription, async (arguments, call, cancellationToken) =>
            call.Terminal is { } terminal
                ? await Store.RunTool(terminal, call.Cwd, arguments, cancellationToken)
                : new PluginToolResult("a2ui is only available from a terminal or chat.") { IsError = true }));
        // Bound to the calling tab like a2ui, so no argument can name another tab's surfaces.
        context.Tool(new PluginTool<A2uiReadParams>("a2ui_read", "Read Agent UI", A2uiStore.ReadDescription, (_, call, _) =>
            ValueTask.FromResult(call.Terminal is { } terminal
                ? new PluginToolResult(Store.Read(terminal.WorkspaceId, terminal.TabKey).ToJsonString())
                : new PluginToolResult("a2ui_read is only available from a terminal or chat.") { IsError = true })));

        return ValueTask.FromResult<PluginDisposer?>(() =>
        {
            Store.Connect(null);
            return ValueTask.CompletedTask;
        });
    }

    private sealed class Persistence(IPluginHostContext context) : A2uiStore.IPersistence
    {
        public Dictionary<string, Dictionary<string, A2uiStoredTab>> Read() =>
            context.ReadState<Dictionary<string, Dictionary<string, A2uiStoredTab>>>(A2uiStore.StateName, []);

        public void Write(Dictionary<string, Dictionary<string, A2uiStoredTab>> value) => context.WriteState(A2uiStore.StateName, value);
    }
}