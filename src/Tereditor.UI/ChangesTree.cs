using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    /// <summary>The side of a change row's actions button; file and folder rows keep this much room right of their counts.</summary>
    private const double ChangeActionsSize = 20;

    private TreeView ChangesTree(GitChange[] changes)
    {
        var tree = new TreeView { Name = "ChangesTree", Background = Ui.Sidebar, Margin = new Thickness(4) };
        foreach (var node in ChangeTreeNodes.Build(changes, FileIconsHidden, ChangeRow, TrackChangedFolder, trailing: ChangeActionsSize)) tree.Items.Add(node);
        return tree;
    }
}