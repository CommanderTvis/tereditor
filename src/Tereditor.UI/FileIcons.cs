using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api.UI;
using Tereditor.UI.Plugins;
using Tereditor.UI.Rendering;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    /// <summary>The Hidden choice: no icon beside file and folder names at all, not even a plugin's or a generic glyph.</summary>
    private bool FileIconsHidden => state.Current.Settings is { FileTypeIconsEnabled: false, FileTypeIconStyle: "hidden" };

    private (string PluginId, string Icon)? FileIconAnswer(string path, bool directory = false)
    {
        if (FileIconsHidden) return null;
        if (Plugins.FileIcon(path, directory ? FileIconKind.Directory : FileIconKind.File) is { } custom) return custom;
        if (!state.Current.Settings.FileTypeIconsEnabled) return null;
        var key = FileTypeIcons.Key(state.Current.Settings.FileTypeIconStyle, path, directory);
        return key.Length > 0 ? ("", "file-type:" + key) : null;
    }

    private Control ResolveFileIcon((string PluginId, string Icon) icon, IBrush? color = null, double size = 14)
    {
        if (icon.PluginId.Length > 0) return PluginIcons.Resolve(icon.Icon, Plugins.Entry(icon.PluginId), color, size, "file");
        return CoreFileIcon(icon.Icon["file-type:".Length..], color, size);
    }

    /// <summary>The glyph a row draws when no file-type icon answers for it.</summary>
    private static Control GenericFileIcon(string glyph, IBrush? color = null)
    {
        var icon = Ui.Icon(glyph, color, 14);
        icon.Tag = glyph;
        return icon;
    }

    /// <summary>
    /// A row of sample icons as the file tree draws them in a File type icons choice, or null for Hidden, which draws none. Plugins' own
    /// icons are left out: they are the same in every choice. Reads only embedded resources, like the tree.
    /// </summary>
    internal static Control? FileIconSamples(string choice)
    {
        if (choice == "hidden") return null;
        var row = new StackPanel { Name = "FileIconSamples", Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 4, 0, 0) };
        foreach (var (path, directory) in new[] { ("src", true), ("Program.cs", false), ("notes.md", false), ("data.json", false), ("photo.png", false) })
        {
            var key = choice == "none" ? "" : FileTypeIcons.Key(choice, path, directory);
            row.Children.Add(key.Length > 0 ? CoreFileIcon(key) : GenericFileIcon(directory ? "folder" : "file"));
        }
        return row;
    }

    internal static Control CoreFileIcon(string name, IBrush? color = null, double size = 14)
    {
        var control = new AssetIcon("file-type:" + name, "file", color, size) { Name = "FileTypeIcon" };
        var (bytes, tint) = FileTypeIcons.Resolve(name);
        if (bytes is not null) control.Show(bytes, color ?? tint ?? Ui.TextBrush, size);
        return control;
    }
}