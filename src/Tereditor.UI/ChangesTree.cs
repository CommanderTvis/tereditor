using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private TreeView ChangesTree(GitChange[] changes)
    {
        var tree = new TreeView { Name = "ChangesTree", Background = Ui.Sidebar, Margin = new Thickness(4) };
        foreach (var node in ChangeTreeNodes.Build(changes, FileIconsHidden, ChangeRow, TrackChangedFolder, trailing: 24)) tree.Items.Add(node);
        return tree;
    }
}