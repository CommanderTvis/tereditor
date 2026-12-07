using Avalonia;
using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Plugins;

/// <summary>
/// A plugin's view of a terminal tab's host session (<c>IPluginUIContext.EmbedTerminal</c>): a terminal view made when it
/// joins a workbench window and disposed when it leaves, which detaches from the session without ending it. It always
/// yields, so a tab holding the same session keeps it and this view watches.
/// </summary>
internal sealed class EmbeddedTerminal : ContentControl
{
    public string WorkspaceId { get; }
    public string TabKey { get; }

    public EmbeddedTerminal(string workspaceId, string tabKey)
    {
        WorkspaceId = workspaceId; TabKey = tabKey;
        Name = "EmbeddedTerminal_" + tabKey.Replace(':', '_');
    }

    /// <summary>The live view while shown.</summary>
    public Terminal.TerminalView? View => Content as Terminal.TerminalView;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Content is not null) return;
        Content = TopLevel.GetTopLevel(this) is WorkbenchWindow window ? window.EmbeddedTerminalView(WorkspaceId, TabKey)
            : Ui.Text("This terminal shows in a workbench window.", Ui.Muted, 12);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Content is Terminal.TerminalView view) { Content = null; view.Dispose(); }
        base.OnDetachedFromVisualTree(e);
    }
}