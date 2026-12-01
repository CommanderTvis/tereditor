using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The tree lines of an agent pane's rows: an <c>@</c>-import hangs under the file that pulled it in. A row at depth N gets a
/// rule per ancestor level, then a tee or an elbow into the row; the parent's glyph carries the stem the first child's rule
/// continues from.
/// </summary>
public static class AgentTree
{
    // Every tree row ends in a 1px separator; a rule stops above it, so no tree line pierces a separator.
    private const double RowRule = 1;

    /// <summary>The guides to the left of a row at <paramref name="depth"/>.</summary>
    /// <param name="depth">How many levels the row is under.</param>
    /// <param name="last">True for the last child of its parent, which ends in an elbow instead of a tee.</param>
    /// <param name="connectorName">The name of the guide into the row.</param>
    /// <param name="endedAbove">Per ancestor level, whether that level's last child already ended above, so its rule stops.</param>
    public static IEnumerable<Control> Guides(int depth, bool last, string connectorName = "ContextConnector", IReadOnlyList<bool>? endedAbove = null)
    {
        for (var level = 0; level < depth; level++)
        {
            var guide = new Grid { Width = 5, Margin = new Thickness(15, 0, 0, 0), RowDefinitions = new RowDefinitions("*,*") };
            if (level == depth - 1)
            {
                guide.Name = connectorName;
                guide.Tag = last ? "last" : "tee";
                var rule = new Border { Width = 1, Background = Ui.BorderBrush, HorizontalAlignment = HorizontalAlignment.Left };
                if (!last) { Grid.SetRowSpan(rule, 2); rule.Margin = new Thickness(0, 0, 0, RowRule); }
                guide.Children.Add(rule);
                var arm = new Border { Height = 1, Background = Ui.BorderBrush, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -8, 0) };
                guide.Children.Add(arm);
            }
            else if (endedAbove is not null && level < endedAbove.Count && endedAbove[level]) { }
            else guide.Children.Add(new Border { Width = 1, Background = Ui.BorderBrush, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, RowRule), [Grid.RowSpanProperty] = 2 });
            DockPanel.SetDock(guide, Dock.Left);
            yield return guide;
        }
    }

    /// <summary>A parent's glyph: <paramref name="icon"/> over two rows, with the stem under it when the row has children to hang from it.</summary>
    public static Grid Glyph(Control icon, bool hasChildren, string stemName = "ContextStem")
    {
        icon.VerticalAlignment = VerticalAlignment.Center;
        var glyph = new Grid { Margin = new Thickness(0, -4, 8, -4), RowDefinitions = new RowDefinitions("*,*") };
        Grid.SetRowSpan(icon, 2);
        glyph.Children.Add(icon);
        if (hasChildren)
            glyph.Children.Add(new Border
            {
                Name = stemName,
                Width = 1,
                Background = Ui.BorderBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(7, 7, 0, 0),
                [Grid.RowProperty] = 1
            });
        DockPanel.SetDock(glyph, Dock.Left);
        return glyph;
    }
}