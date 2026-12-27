using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// Away notifications for every ACP agent, from the chat activity the host already pushes: a chat that was working and now waits for the
/// user is blocked, one that was working and is now quiet finished. Only a change seen live counts: a chat already waiting when its
/// workspace was first watched raises nothing. The activity cannot tell a failed or canceled turn from a finished one, so both read finished. The workbench shows it only while the app is not focused and the chat's tab is still open.
/// </summary>
internal static class AcpAttention
{
    /// <summary>Why a change of activity wants the user, or null when it does not.</summary>
    public static AgentAttentionReason? Reason(ChatActivity before, ChatActivity after) => (before, after) switch
    {
        (ChatActivity.Working, ChatActivity.Attention) => AgentAttentionReason.Blocked,
        (ChatActivity.Working, ChatActivity.Idle) => AgentAttentionReason.Done,
        _ => null
    };

    /// <summary>The notification for a change, named after the chat's agent as the UI knows it; null when the change wants nothing.</summary>
    public static AttentionNotification? For(ChatActivityPush push, ChatActivity before, string agent, Func<ChatActivity> now)
    {
        if (Reason(before, push.Activity) is not { } reason) return null;
        return new(push.WorkspaceId, AttentionNotification.DocumentTabKey(AcpContract.DocumentScheme, push.ChatId), AgentAttention.Title(agent, reason),
            reason == AgentAttentionReason.Blocked ? "It is waiting for your answer in the chat." : "Open the chat to see its reply.")
        {
            // Attention the user already gave, or a chat that moved on, raises nothing.
            StillNeeded = () => now() == push.Activity,
            Reason = reason == AgentAttentionReason.Blocked ? "blocked" : "done"
        };
    }
}