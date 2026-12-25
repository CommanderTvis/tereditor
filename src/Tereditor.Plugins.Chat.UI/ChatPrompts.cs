using Tereditor.Plugins.Agent.UI;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The chats mounted in this client, by workspace and chat id, so another plugin can put text in a chat's composer for
/// the user to send: the text joins the draft, which syncs to the host as typed text does. A mounted chat is also an
/// <see cref="AgentPrompts"/> target, through which a button press in an A2UI surface is sent. UI thread only.
/// </summary>
public static class ChatPrompts
{
    private static readonly Dictionary<(string Workspace, string Chat), ChatView> mounted = [];

    internal static void Mount(string workspaceId, string chatId, ChatView view) => mounted[(workspaceId, chatId)] = view;

    internal static void Unmount(string workspaceId, string chatId, ChatView view)
    {
        if (mounted.TryGetValue((workspaceId, chatId), out var current) && ReferenceEquals(current, view)) mounted.Remove((workspaceId, chatId));
    }

    /// <summary>What a chat's state means for sending it a prompt: a pending permission or question is a dialog.</summary>
    public static AgentInputStatus InputStatus(ChatStatus status, int pending) => pending > 0 || status == ChatStatus.AwaitingPermission ? AgentInputStatus.Dialog : status switch
    {
        ChatStatus.Idle => AgentInputStatus.Idle,
        ChatStatus.Running or ChatStatus.Starting => AgentInputStatus.Busy,
        _ => AgentInputStatus.Unknown
    };

    /// <summary>Appends text to a mounted chat's draft and focuses its composer; false when the chat is not open here.</summary>
    public static bool Insert(string workspaceId, string chatId, string text)
    {
        if (!mounted.TryGetValue((workspaceId, chatId), out var view)) return false;
        view.InsertPrompt(text);
        return true;
    }
}