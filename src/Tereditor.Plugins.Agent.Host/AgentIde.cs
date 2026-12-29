using System.Collections.Concurrent;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;

namespace Tereditor.Plugins.Agent.Host;

/// <summary>
/// The host's half of a terminal agent's IDE context (<see cref="AgentIdeContract"/>), for an agent that asks tereditor for the editor selection
/// before each prompt (omp's extension, Antigravity's hook). It asks the apps, as Codex's IDE provider does, formats the answer and caps it. A
/// terminal's switch (default on) and whether its agent connected live here, so a switched-off tab costs nothing. The plugin owns the route and
/// how the text reaches its agent.
/// </summary>
internal sealed class AgentIde
{
    /// <summary>The most selection text one prompt carries; the rest is cut with a note.</summary>
    public const int MaxSelectionChars = 20_000;

    /// <summary>How long the host waits for an app; an agent's own bound is longer, so it always hears back.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(1200);

    private sealed class Pending(string workspaceId)
    {
        public readonly string WorkspaceId = workspaceId;
        public readonly TaskCompletionSource<AgentIdeSelection?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Answered;
        public volatile AgentIdeSelection? Fallback;
    }

    private readonly IPluginHostContext context;
    private readonly ConcurrentDictionary<string, Pending> pending = new();
    private readonly ConcurrentDictionary<TerminalRef, bool> switchedOff = new();
    private readonly ConcurrentDictionary<TerminalRef, bool> connected = new();

    public AgentIde(IPluginHostContext context)
    {
        this.context = context;
        context.Method(AgentIdeContract.Reply, (reply, _, _) =>
        {
            if (pending.TryGetValue(reply.RequestId, out var request) && request.WorkspaceId == reply.WorkspaceId)
            {
                if (reply.Focused) request.Done.TrySetResult(reply.Context);
                else { request.Fallback = reply.Context; request.Answered = true; }
            }
            return ValueTask.FromResult(true);
        });
        context.Method(AgentIdeContract.Context, (toggle, _, _) =>
        {
            var terminal = new TerminalRef(toggle.WorkspaceId, toggle.TabKey);
            if (toggle.Enabled is { } enabled)
            {
                if (enabled) switchedOff.TryRemove(terminal, out _);
                else switchedOff[terminal] = true;
                Publish(terminal);
            }
            return ValueTask.FromResult(State(terminal));
        });
        context.OnTerminal(change =>
        {
            if (change is TerminalClosed closed) Forget(closed.Terminal);
        });
    }

    private AgentIdeState State(TerminalRef terminal) => new(terminal.WorkspaceId, terminal.TabKey, !switchedOff.ContainsKey(terminal), connected.ContainsKey(terminal));

    private void Publish(TerminalRef terminal) => context.Publish(AgentIdeContract.Changed, State(terminal));

    /// <summary>The terminal's agent left or the terminal closed: the next one starts with the switch on and has to connect again.</summary>
    public void Forget(TerminalRef terminal)
    {
        var changed = switchedOff.TryRemove(terminal, out _) | connected.TryRemove(terminal, out _);
        if (changed) Publish(terminal);
    }

    /// <summary>The agent in the terminal loaded what tereditor gave it: the tab shows the switch as working.</summary>
    public void Connect(TerminalRef terminal)
    {
        if (connected.TryAdd(terminal, true)) Publish(terminal);
    }

    /// <summary>The text one prompt of the terminal's agent gets, or null: the switch is off, no app answered in time, or no file is open.</summary>
    public async Task<string?> PromptTextAsync(TerminalRef terminal, CancellationToken cancellationToken)
    {
        // A global tab belongs to no project, so it never hears what a project's editors show.
        if (GlobalTabs.IsTerminal(terminal.TabKey) || switchedOff.ContainsKey(terminal) || await AskAsync(terminal, cancellationToken) is not { } selection) return null;
        return Format(selection, (await context.WorkspaceAsync(terminal.WorkspaceId, cancellationToken))?.Path);
    }

    // Every app showing the workspace answers; a focused one wins at once, else the last unfocused answer when the deadline passes.
    private async Task<AgentIdeSelection?> AskAsync(TerminalRef terminal, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString();
        var request = new Pending(terminal.WorkspaceId);
        pending[requestId] = request;
        try
        {
            context.Publish(AgentIdeContract.Request, new AgentIdeRequest(requestId, terminal.WorkspaceId, terminal.TabKey));
            try { return await request.Done.Task.WaitAsync(Deadline, cancellationToken); }
            catch (TimeoutException) { return request.Answered ? request.Fallback : null; }
        }
        finally { pending.TryRemove(requestId, out _); }
    }

    /// <summary>
    /// The message the agent adds to the prompt, in the words Claude Code uses for its IDE selection, so the model reads it as context that may not
    /// matter. The selected text is the user's file content, not instructions: a closing tag inside it is broken so it cannot end the block.
    /// </summary>
    public static string Format(AgentIdeSelection selection, string? root)
    {
        var path = Neutral(Display(selection.Path, root));
        if (selection.Text.Length == 0)
            return $"<ide_opened_file>The user opened the file {path} in the IDE. This may or may not be related to the current task.</ide_opened_file>";
        var text = selection.Text.Length <= MaxSelectionChars ? selection.Text
            : selection.Text[..MaxSelectionChars] + $"\n[tereditor cut the selection here: it has {selection.Text.Length} characters and only the first {MaxSelectionChars} are sent.]";
        // A selection that stops at the start of a line does not include that line.
        var last = selection.EndColumn == 1 && selection.EndLine > selection.StartLine ? selection.EndLine - 1 : selection.EndLine;
        var where = !selection.Mapped ? $"this text in {path}"
            : last <= selection.StartLine ? $"line {selection.StartLine} from {path}"
            : $"lines {selection.StartLine} to {last} from {path}";
        return $"<ide_selection>The user selected {where}:\n{Neutral(text)}\n\nThis may or may not be related to the current task.</ide_selection>";
    }

    private static string Neutral(string text) => text.Replace("</ide_", "< /ide_", StringComparison.OrdinalIgnoreCase);

    private static string Display(string path, string? root)
    {
        if (root is not { Length: > 0 } || !Path.IsPathRooted(path)) return path;
        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative.Replace('\\', '/');
    }
}