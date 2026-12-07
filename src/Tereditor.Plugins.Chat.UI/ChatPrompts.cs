namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The chats mounted in this client, by workspace and chat id, so another plugin can put text in a chat's composer for
/// the user to send (an Agent UI action with no waiting tool call). Nothing is sent: the text joins the draft, which
/// syncs to the host as typed text does. UI thread only.
/// </summary>
public static class ChatPrompts
{
    private static readonly Dictionary<(string Workspace, string Chat), ChatView> mounted = [];

    internal static void Mount(string workspaceId, string chatId, ChatView view) => mounted[(workspaceId, chatId)] = view;

    internal static void Unmount(string workspaceId, string chatId, ChatView view)
    {
        if (mounted.TryGetValue((workspaceId, chatId), out var current) && ReferenceEquals(current, view)) mounted.Remove((workspaceId, chatId));
    }

    /// <summary>Appends text to a mounted chat's draft and focuses its composer; false when the chat is not open here.</summary>
    public static bool Insert(string workspaceId, string chatId, string text)
    {
        if (!mounted.TryGetValue((workspaceId, chatId), out var view)) return false;
        var input = view.Input;
        var current = input.Text ?? "";
        input.Text = current.Length == 0 ? text : current.TrimEnd() + " " + text;
        input.CaretIndex = input.Text.Length;
        input.Focus();
        return true;
    }
}