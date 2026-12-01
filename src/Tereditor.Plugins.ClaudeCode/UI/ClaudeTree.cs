using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// The tree lines of the pane: an <c>@</c>-import hangs under the file that pulled it in, and a plugin hangs under the
/// marketplace it came from. A row at depth N gets a rule per ancestor level, then a tee or an elbow into the row; the
/// parent's glyph carries the stem the first child's rule continues from.
/// </summary>
internal static class ClaudeTree
{
    /// <summary>The guides to the left of a row at <paramref name="depth"/>; <paramref name="last"/> is true for the last child of its parent, which ends in an elbow instead of a tee. <paramref name="endedAbove"/> marks the ancestor levels whose last child is already behind, so they carry no rule.</summary>
    public static IEnumerable<Control> Guides(int depth, bool last, IReadOnlyList<bool>? endedAbove = null) =>
        AgentTree.Guides(depth, last, "ClaudeContextConnector", endedAbove);

    /// <summary>A parent's glyph: <paramref name="icon"/> over two rows, with the stem under it when the row has children to hang from it.</summary>
    public static Grid Glyph(Control icon, bool hasChildren) => AgentTree.Glyph(icon, hasChildren, "ClaudeContextStem");

    private static Geometry ChevronShape(bool open) => Geometry.Parse(open ? "M 3,5 L 7,9 L 11,5" : "M 5,3 L 9,7 L 5,11");

    /// <summary>The chevron after a parent's name: down while its children show, right while they are hidden.</summary>
    public static Avalonia.Controls.Shapes.Path Chevron(bool open) => new()
    {
        Name = "ClaudeCapabilityChevron",
        Data = ChevronShape(open),
        Width = 14,
        Height = 14,
        Stroke = Ui.Muted,
        StrokeThickness = 1.5,
        Margin = new Thickness(4, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    public static void SetChevron(Avalonia.Controls.Shapes.Path chevron, bool open) => chevron.Data = ChevronShape(open);
}