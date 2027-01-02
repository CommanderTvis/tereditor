using Avalonia.Controls;
using Avalonia.Media;

namespace Tereditor.Plugins.UI.Kit;

/// <summary>
/// What a menu action means. A meaning has exactly one icon (<see cref="ActionIcons"/>) and no two meanings share one, so neighboring rows
/// such as the two Copy path items never look the same. A mark that says who acts (an agent, a plugin) is no meaning and stays out.
/// </summary>
public enum ActionIcon
{
    Delete, NewFile, NewFolder, CopyPath, Add, Close, OpenFolder, Home, Branch, Check, Continue, Resume, EnterPath, Clone, CopyAbsolutePath, Settings, Pin, Unpin, OpenWorktree, Search
}

/// <summary>The single registry from a menu action's meaning to its icon asset, so no menu picks its own variant.</summary>
public static class ActionIcons
{
    private static readonly (ActionIcon Icon, string Asset)[] Table =
    [
        (ActionIcon.Delete, "trash"),
        (ActionIcon.NewFile, "fileAdd"),
        (ActionIcon.NewFolder, "folderAdd"),
        (ActionIcon.CopyPath, "route"),
        (ActionIcon.Add, "add"),
        (ActionIcon.Close, "close"),
        (ActionIcon.OpenFolder, "folderOpen"),
        (ActionIcon.Home, "homeFill"),
        (ActionIcon.Branch, "gitBranch"),
        (ActionIcon.Check, "check"),
        (ActionIcon.Continue, "play"),
        (ActionIcon.Resume, "history"),
        (ActionIcon.EnterPath, "inputCursor"),
        (ActionIcon.Clone, "gitFork"),
        (ActionIcon.CopyAbsolutePath, "mapPin"),
        (ActionIcon.Settings, "settings"),
        (ActionIcon.Pin, "pushpin"),
        (ActionIcon.Unpin, "pushpinFill"),
        (ActionIcon.OpenWorktree, "folderTab"),
        (ActionIcon.Search, "search")
    ];

    /// <summary>Every semantic with its asset name, for checks and documentation.</summary>
    public static IReadOnlyList<(ActionIcon Icon, string Asset)> All => Table;

    public static string Asset(ActionIcon icon) => Table.First(entry => entry.Icon == icon).Asset;

    /// <summary>The icon a menu item shows for <paramref name="icon"/>, at the menu icon size.</summary>
    public static Control Create(ActionIcon icon, IBrush? color = null, double size = 14) => Ui.Icon(Asset(icon), color, size);
}