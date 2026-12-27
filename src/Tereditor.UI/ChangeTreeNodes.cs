using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI;

/// <summary>
/// The folder tree of a changed-file list, shared by the Files pane's Changed tree and the changes review's outline:
/// single-child folder chains join into one row, a folder row shows its total +/− counts and a click on it
/// collapses or expands it. Each caller supplies its own file row and the memory of collapsed folders.
/// </summary>
internal static class ChangeTreeNodes
{
    /// <summary>Folders below this depth in a narrow outline stop indenting further, so names stay readable.</summary>
    internal const int IndentCap = 4;

    /// <summary>
    /// Builds the tree's top-level nodes. A folder node's <see cref="Control.Tag"/> is its path, a file node's is its change.
    /// </summary>
    /// <param name="fileRow">The header of a file node, from its change and its name within the folder.</param>
    /// <param name="trackFolder">Sets a new folder node's expansion from the caller's memory and records later toggles.</param>
    /// <param name="iconsHidden">Whether folder rows leave out their icon.</param>
    /// <param name="trailing">The room folder rows keep on the right, so their counts line up with file rows that have an actions button there.</param>
    internal static IEnumerable<TreeViewItem> Build(IEnumerable<GitChange> changes, bool iconsHidden,
        Func<GitChange, string, Control> fileRow, Action<TreeViewItem, string> trackFolder, double trailing) =>
        changes.GroupBy(change => change.Submodule).OrderBy(group => group.Key, StringComparer.CurrentCulture).SelectMany(group =>
        {
            var rows = group.Select(change => (Change: change, Parts: change.Path.Split('/'))).ToArray();
            // The files of a submodule sit under its name, after the project's own.
            return group.Key.Length == 0 ? Nodes(rows, 0, iconsHidden, fileRow, trackFolder, trailing)
                : [FolderNode(group.Key, group.Key, rows, group.Key.Count(value => value == '/') + 1, "box", iconsHidden, fileRow, trackFolder, trailing)];
        });

    /// <summary>The paths of the files in a built tree, top to bottom as the tree lists them.</summary>
    internal static IEnumerable<string> Paths(IEnumerable<TreeViewItem> nodes) =>
        nodes.SelectMany(node => node.Tag is GitChange change ? [change.Path] : Paths(node.Items.OfType<TreeViewItem>()));

    private static IEnumerable<TreeViewItem> Nodes((GitChange Change, string[] Parts)[] changes, int depth, bool iconsHidden,
        Func<GitChange, string, Control> fileRow, Action<TreeViewItem, string> trackFolder, double trailing)
    {
        var folders = changes.Where(change => change.Parts.Length > depth + 1)
            .GroupBy(change => change.Parts[depth]).OrderBy(group => group.Key, StringComparer.CurrentCulture);
        foreach (var folder in folders)
        {
            var descendants = folder.ToArray();
            var parts = descendants[0].Parts;
            var end = depth + 1;
            while (descendants.All(change => change.Parts.Length > end + 1 && change.Parts[end] == parts[end])) end++;
            var label = string.Join('/', parts.Skip(depth).Take(end - depth));
            yield return FolderNode(label, string.Join('/', parts.Take(end)), descendants, end, "folder", iconsHidden, fileRow, trackFolder, trailing);
        }
        foreach (var change in changes.Where(change => change.Parts.Length == depth + 1)
            .OrderBy(change => change.Parts[^1], StringComparer.CurrentCulture))
            yield return new TreeViewItem { Header = fileRow(change.Change, change.Parts[^1]), Tag = change.Change };
    }

    private static TreeViewItem FolderNode(string label, string path, (GitChange Change, string[] Parts)[] descendants, int end, string icon, bool iconsHidden,
        Func<GitChange, string, Control> fileRow, Action<TreeViewItem, string> trackFolder, double trailing)
    {
        var node = new TreeViewItem { Tag = path };
        trackFolder(node, path);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto"), Height = 28 };
        var folderLabel = new Grid { ColumnDefinitions = new ColumnDefinitions(iconsHidden ? "*" : "Auto,6,*"), ClipToBounds = true };
        if (iconsHidden) Ui.Place(folderLabel, Ui.Text(label));
        else
        {
            Ui.Place(folderLabel, Ui.Icon(icon));
            Ui.Place(folderLabel, Ui.Text(label), 0, 2);
        }
        Ui.Place(row, folderLabel);
        var stats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        stats.Children.Add(Ui.Text("+" + descendants.Sum(change => change.Change.Added), Ui.Success, 12));
        stats.Children.Add(Ui.Text("−" + descendants.Sum(change => change.Change.Removed), Ui.Danger, 12));
        Ui.Place(row, stats, 0, 2);
        var button = new Button
        {
            Content = row,
            Padding = new Thickness(4, 0),
            Margin = new Thickness(0, 0, trailing, 0),
            Background = Brushes.Transparent,
            BorderThickness = new(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => node.IsExpanded = !node.IsExpanded;
        node.Header = button;
        foreach (var child in Nodes(descendants, end, iconsHidden, fileRow, trackFolder, trailing)) node.Items.Add(child);
        return node;
    }

    /// <summary>Caps how far nested rows indent: a node deeper than <see cref="IndentCap"/> levels sits at the cap's indent.</summary>
    internal static void CapIndent(IEnumerable<TreeViewItem> nodes, double indent)
    {
        foreach (var node in nodes)
        {
            node.TemplateApplied += (_, e) =>
            {
                if (e.NameScope.Find<Control>("PART_Header") is not { } header) return;
                void Apply() => header.Margin = new Thickness(Math.Min(node.Level, IndentCap) * indent, 0, 0, 0);
                Apply();
                node.PropertyChanged += (_, change) => { if (change.Property == TreeViewItem.LevelProperty) Apply(); };
            };
            CapIndent(node.Items.OfType<TreeViewItem>(), indent);
        }
    }
}