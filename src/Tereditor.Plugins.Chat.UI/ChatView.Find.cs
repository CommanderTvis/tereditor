using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// Find in Chat: the kit's find bar over the transcript, top right, opened by the Find in Chat keymap command (Mod+F) while the keyboard
/// focus is in this chat, so an editor or terminal keeps its own Mod+F. Enter and Shift+Enter (or Mod+G and Mod+Shift+G) step with wrap,
/// Escape closes it and clears the highlights. The bar is made the first time it opens; a chat that is never searched has none.
/// </summary>
internal sealed partial class ChatView : IFindScope
{
    private Grid findHost = null!;
    private FindBar? findBar;
    private ChatFind? find;

    internal FindBar? FindBar => findBar;

    internal ChatFind? Find => find;

    private void InitFind(Grid body) => findHost = body;

    public void OpenFind()
    {
        if (findBar is null)
        {
            find = new ChatFind(list, transcript.Toggle);
            findBar = new FindBar(find) { Name = "ChatFindBar", ZIndex = 1 };
            findBar.Attach(this, open: false);
            findHost.Children.Add(findBar);
        }
        findBar.Open();
    }
}