using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The slim row at the top of a tab's body that stands for its companion: the icon, the drawing's title and a count, in
/// muted text on the tab's own background with a divider below. Pressing it opens or closes the companion pane; with
/// several items the row holds a chip for each instead. The same row on terminal and chat tabs.
/// </summary>
internal static class CompanionStrip
{
    public const double Height = LayoutRoles.PaneHeaderStrip;

    /// <summary>
    /// The strip's tooltips open above it, over the tab row: below it sit the tab's own banners (a chat's failure line, a terminal's notices),
    /// which a tooltip there would cover while the pointer rests on the strip.
    /// </summary>
    internal static T Above<T>(T control) where T : Control
    {
        ToolTip.SetPlacement(control, PlacementMode.TopEdgeAlignedLeft);
        ToolTip.SetVerticalOffset(control, -Ui.TooltipGap);
        return control;
    }

    public static Border Create(string name, Control icon, string title, string noun, IReadOnlyList<string> items, bool open, Action toggle)
    {
        var count = Math.Max(items.Count, 1);
        var summary = Ui.Text("· " + count + " " + noun + (count == 1 ? "" : "s"), Ui.Muted, 12);
        var label = Ui.Text(title, Ui.Muted, 12);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(label);
        row.Children.Add(summary);
        var toggler = new Button
        {
            Name = name + "Toggle",
            Content = row,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(LayoutRoles.PanelInset, 0),
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Above(Chips.Tip(toggler, open ? "Close " + title : "Open " + title));
        toggler.Click += (_, _) => toggle();
        return Strip(name, toggler, open ? toggle : null);
    }

    /// <summary>One entry of the selector: an item of a companion, or the companion itself when it lists none.</summary>
    public sealed record Entry(string Key, Func<Control> Icon, string Title, CompanionItemStatus Status, bool Current, Action Select);

    /// <summary>The widest a chip grows before its name is cut with an ellipsis; the tooltip has it whole.</summary>
    public const double ChipMaxWidth = 200;

    private const double ChipHeight = 24;

    /// <summary>
    /// The row for a tab with several companion items, across every companion it offers: one chip per item with its icon, name
    /// and live status, the one the pane shows selected. A click switches at once. Chips that do not fit are behind a "+N" chip
    /// whose menu opens below it. Arrow keys on a chip switch to the neighboring item and stop at the ends.
    /// </summary>
    public static Border CreateSelector(string name, IReadOnlyList<Entry> entries, Action? close)
    {
        var chips = new List<ToggleButton>();
        foreach (var entry in entries)
        {
            var chip = AgentPane.Chip(name + "Chip_" + entry.Key, entry.Title, entry.Icon(), ChipHeight);
            chip.MaxWidth = ChipMaxWidth;
            chip.IsChecked = entry.Current;
            if (StatusLabel(entry.Status) is { } state)
            {
                var dot = StatusDot(entry.Status);
                dot.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(dot, Dock.Right);
                ((DockPanel)chip.Content!).Children.Insert(1, dot);
                ToolTip.SetTip(chip, entry.Title + " (" + state + ")");
                AutomationProperties.SetName(chip, entry.Title + " (" + state + ")");
            }
            Above(chip);
            chip.Click += (_, _) => entry.Select();
            chips.Add(chip);
        }
        var count = Ui.Text("", Ui.TextBrush, 11);
        count.HorizontalAlignment = HorizontalAlignment.Center;
        CompanionChipRow? row = null;
        Button overflow = null!;
        // Built on each press, so it lists what has no chip at this width. It opens below the pressed chip, left edges together.
        overflow = Chips.Button(name + "Items", count, "More", () =>
        {
            // Near the window's edge it slides in. Flipping sideways, a popup's default, would line up the right edges instead.
            var menu = new MenuFlyout
            {
                Placement = PlacementMode.BottomEdgeAlignedLeft,
                PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX | PopupPositionerConstraintAdjustment.SlideY | PopupPositionerConstraintAdjustment.FlipY
            };
            foreach (var index in row!.Hidden) menu.Items.Add(Item(name, entries[index]));
            overflow.Tag = menu;
            menu.ShowAt(overflow);
        });
        // A fixed width: the count can change during layout without moving anything.
        overflow.Width = 36;
        overflow.Height = ChipHeight;
        overflow.HorizontalContentAlignment = HorizontalAlignment.Center;
        // Popups take their opener's scale (page zoom), so the theme's shrink of a pressed button would stay on the menu.
        overflow.RenderTransform = TransformOperations.Identity;
        Above(overflow);
        row = new CompanionChipRow(chips, overflow, count) { Margin = new Thickness(LayoutRoles.PanelInset, 0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(row, "Companions");
        var strip = Strip(name, row, close);
        strip.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Up or Key.Right or Key.Down) ||
                e.Source is not ToggleButton chip || chips.IndexOf(chip) is not (>= 0 and var at)) return;
            e.Handled = true;
            var next = at + (e.Key is Key.Left or Key.Up ? -1 : 1);
            if (next < 0 || next >= chips.Count) return;
            // Focus first: the row keeps a focused chip in view, and a rebuilt header gives the keyboard back to it by name.
            chips[next].Focusable = true;
            chips[next].Focus(NavigationMethod.Directional);
            row.InvalidateMeasure();
            entries[next].Select();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        return strip;
    }

    private static MenuItem Item(string name, Entry entry)
    {
        var title = Ui.Text(entry.Title, Ui.TextBrush, 13);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.MaxWidth = 260;
        title.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(title, entry.Title);
        var header = new DockPanel { LastChildFill = true, MinWidth = 220 };
        if (StatusLabel(entry.Status) is { } state)
        {
            var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            badge.Children.Add(StatusDot(entry.Status));
            badge.Children.Add(Ui.Text(state, Ui.Muted, 12));
            DockPanel.SetDock(badge, Dock.Right);
            header.Children.Add(badge);
        }
        header.Children.Add(title);
        var item = new MenuItem { Name = name + "Item_" + entry.Key, Header = header, Icon = entry.Icon() };
        item.Click += (_, _) => entry.Select();
        return item;
    }

    private static Avalonia.Controls.Shapes.Ellipse StatusDot(CompanionItemStatus status) =>
        new() { Width = 7, Height = 7, Fill = StatusBrush(status), VerticalAlignment = VerticalAlignment.Center };

    // The strip's frame; while the pane is open, a right click anywhere on it offers to close it.
    private static Border Strip(string name, Control content, Action? close)
    {
        var strip = new Border
        {
            Name = name,
            Height = Height,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Ui.BorderBrush,
            Child = content
        };
        if (close is not null)
        {
            var hide = new MenuItem { Name = name + "Close", Header = "Close Pane" };
            hide.Click += (_, _) => close();
            strip.ContextMenu = new ContextMenu { Placement = PlacementMode.Pointer, Items = { hide } };
        }
        return strip;
    }

    /// <summary>The words for an item's status in the list; none for <see cref="CompanionItemStatus.None"/>.</summary>
    public static string? StatusLabel(CompanionItemStatus status) => status switch
    {
        CompanionItemStatus.Running => "Running",
        CompanionItemStatus.Waiting => "Waiting for input",
        CompanionItemStatus.Done => "Done",
        _ => null
    };

    private static IBrush StatusBrush(CompanionItemStatus status) => status switch
    {
        CompanionItemStatus.Running => Ui.Accent,
        CompanionItemStatus.Waiting => Ui.Warning,
        _ => Ui.Success
    };
}