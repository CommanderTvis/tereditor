using Avalonia;
using Avalonia.Controls;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The words above an agent's Context list: the session the pane describes (the focused chat or terminal, else a shown one), with a
/// chat's title and token count, or that no session is open. It follows while it is on screen; the owner keeps one instance and tells it
/// the focus and the workspace.
/// </summary>
internal sealed class AgentSessionHeading : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly string agent, wouldLoad, hint;
    private readonly Func<TerminalTabInfo, bool> runs;
    private readonly AgentChatFollow? chats;
    private string workspaceId;
    private string? terminal;
    private IDisposable? watch;
    private bool attached;
    private (string, string?, string)? drawn;

    /// <param name="context">The plugin's context.</param>
    /// <param name="workspaceId">The pane's workspace.</param>
    /// <param name="name">The control's name.</param>
    /// <param name="agent">The agent's name in words.</param>
    /// <param name="wouldLoad">The line under "No session is open".</param>
    /// <param name="hint">The last line, such as how to open a file.</param>
    /// <param name="runs">Whether a terminal tab runs this agent.</param>
    /// <param name="client">The agent's chat host; null for an agent without chats.</param>
    /// <param name="scheme">The agent's chat document.</param>
    /// <param name="mine">As <see cref="AgentChatFollow"/> takes it.</param>
    public AgentSessionHeading(IPluginUIContext context, string workspaceId, string name, string agent, string wouldLoad, string hint,
        Func<TerminalTabInfo, bool> runs, IChatClient? client = null, string? scheme = null, Func<string, string, bool>? mine = null)
    {
        this.context = context; this.workspaceId = workspaceId; this.agent = agent; this.wouldLoad = wouldLoad; this.hint = hint; this.runs = runs;
        Name = name;
        Margin = new Thickness(8, 4);
        if (client is not null && scheme is not null) chats = new AgentChatFollow(client, scheme, mine, Render);
        AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            watch ??= context.WatchHost(host => Shown(host) is { } tab ? tab.TabKey + "\n" + tab.Title : "", (_, _) => Render());
            chats?.Start(this.workspaceId);
            Render();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            watch?.Dispose(); watch = null;
            chats?.Stop();
        };
    }

    public void Focus(TabRef? tab)
    {
        terminal = (tab as TerminalTabRef)?.TabKey;
        chats?.Focus(tab);
        Render();
    }

    public void Retarget(string next)
    {
        if (next == workspaceId) return;
        workspaceId = next;
        terminal = null;
        chats?.Retarget(next);
        Render();
    }

    // The focused terminal while it is on screen, else the first shown one that runs the agent.
    private TerminalTabInfo? Shown(PluginHostProjection host)
    {
        var tabs = host.Terminals.GetValueOrDefault(workspaceId) ?? [];
        var shown = (host.ShownTerminalTabKeys.GetValueOrDefault(workspaceId) ?? [])
            .Select(key => tabs.FirstOrDefault(tab => tab.TabKey == key)).OfType<TerminalTabInfo>().Where(runs).ToArray();
        return shown.FirstOrDefault(tab => tab.TabKey == terminal) ?? shown.FirstOrDefault();
    }

    // The host view is read only on screen: a panel that is only built reads nothing.
    private void Render()
    {
        if (!attached) return;
        var session = Shown(context.Host());
        var (title, tokens, detail) = chats is { ChatId: not null } chat && (chat.Focused || session is null)
            ? (AgentSessionWords.Chat(agent, chat.Header?.Title), AgentSessionWords.ChatTokens(chat.Header?.Usage.ContextTokens, chat.Header?.Usage.ContextWindow), hint)
            : session is not null ? (AgentSessionWords.Tab(agent, session.Title), null, hint)
            : (AgentSessionWords.NoSession, wouldLoad, hint);
        if (drawn == (title, tokens, detail)) return;
        drawn = (title, tokens, detail);
        Children.Clear();
        Children.Add(Ui.Note(title, Ui.Muted, 13));
        if (tokens is not null) Children.Add(Ui.Note(tokens, Ui.Muted, 12));
        Children.Add(Ui.Note(detail, Ui.Hint, 12));
    }
}