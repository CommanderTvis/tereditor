using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The chat an agent's pane describes: the one the user looks at (<see cref="Focus"/>), else the latest one on screen. It watches that
/// chat's header while started. UI thread only.
/// </summary>
/// <param name="client">The plugin's chat host.</param>
/// <param name="scheme">The agent's chat document.</param>
/// <param name="mine">Which chats count, by workspace and chat id, for a pane that describes one of several agents; null takes all.</param>
/// <param name="changed">Called when the chat, its title or its token count may have changed.</param>
internal sealed class AgentChatFollow(IChatClient client, string scheme, Func<string, string, bool>? mine, Action changed) : IDisposable
{
    private string? workspaceId;
    private string? focused;
    private IDisposable? subscription;

    /// <summary>The chat described now, or null when there is none.</summary>
    public string? ChatId { get; private set; }

    /// <summary>The described chat's header once the host sent one.</summary>
    public ChatHeader? Header { get; private set; }

    /// <summary>Whether the described chat is the one the user looks at, which then comes before any terminal.</summary>
    public bool Focused => ChatId is not null && ChatId == focused;

    public void Start(string workspace)
    {
        Stop();
        workspaceId = workspace;
        ChatDocuments.Changed += Update;
        Update();
    }

    /// <summary>Lets go of the chat; the focused one is remembered for the next <see cref="Start"/>.</summary>
    public void Stop()
    {
        if (workspaceId is null) return;
        ChatDocuments.Changed -= Update;
        workspaceId = null;
        Watch(null, "");
    }

    /// <summary>Forgets the old workspace's chat.</summary>
    public void Retarget(string workspace)
    {
        focused = null;
        if (workspaceId is not null) Start(workspace);
    }

    public void Focus(TabRef? tab)
    {
        focused = tab is PluginDocumentTabRef chat && chat.Scheme == scheme ? chat.Id : null;
        Update();
    }

    public void Dispose() => Stop();

    private void Update()
    {
        if (workspaceId is not { } workspace) return;
        var next = focused is { } id && !ChatDocuments.IsEnded(scheme, workspace, id)
            ? id
            : ChatDocuments.OnScreen(scheme, workspace).FirstOrDefault(chat => mine?.Invoke(workspace, chat) != false);
        if (next == ChatId) return;
        Watch(next, workspace);
        changed();
    }

    private void Watch(string? chat, string workspace)
    {
        subscription?.Dispose();
        subscription = null;
        ChatId = chat;
        Header = null;
        if (chat is null) return;
        subscription = client.Subscribe(new ChatKey(workspace, chat), push =>
        {
            if (push is not ChatHeaderPush header || header.ChatId != ChatId || header.WorkspaceId != workspaceId) return;
            Header = header.Header;
            changed();
        });
    }
}