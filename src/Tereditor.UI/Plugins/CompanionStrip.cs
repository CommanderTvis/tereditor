using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The slim row at the top of a tab's body that stands for its companion: the icon, the drawing's title and a count, in
/// muted text on the tab's own background with a divider below. Pressing it opens or closes the companion pane; with
/// several items a chevron at the end lists them. The same row on terminal and chat tabs.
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

    public static Border Create(string name, Control icon, string title, string noun, IReadOnlyList<string> items, bool open, Action toggle, Action<int>? select)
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
        var dock = new DockPanel { LastChildFill = true };
        if (items.Count > 1)
        {
            var menu = new MenuFlyout();
            for (var index = 0; index < items.Count; index++)
            {
                var chosen = index;
                var item = new MenuItem { Header = items[index] };
                item.Click += (_, _) => select?.Invoke(chosen);
                menu.Items.Add(item);
            }
            var chevron = new Button
            {
                Name = name + "Items",
                Content = Ui.Icon("arrowDown", Ui.Muted, 14),
                Width = LayoutRoles.PanelHeaderRow,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(0),
                Flyout = menu
            };
            Above(Chips.Tip(chevron, "Choose a " + noun));
            DockPanel.SetDock(chevron, Dock.Right);
            dock.Children.Add(chevron);
        }
        dock.Children.Add(toggler);
        return new Border
        {
            Name = name,
            Height = Height,
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Ui.BorderBrush,
            Child = dock
        };
    }

    /// <summary>One entry of the selector: an item of a companion, or the companion itself when it lists none.</summary>
    public sealed record Entry(string Key, Func<Control> Icon, string Title, CompanionItemStatus Status, bool Current, Action Select);

    /// <summary>
    /// The row for a tab with several companion items, across every companion it offers: it reads as the single row does (the
    /// current title stays where it is, the count names the items), and pressing it or its chevron lists every item with its
    /// icon and live status. Up and Down on the focused row switch to the previous or next item.
    /// </summary>
    public static Border CreateSelector(string name, Control icon, string title, string noun, IReadOnlyList<Entry> entries, bool open, Action? close)
    {
        var summary = Ui.Text("· " + entries.Count + " " + noun + "s", Ui.Muted, 12);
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
            VerticalContentAlignment = VerticalAlignment.Center,
            Flyout = List(name, entries, open, close)
        };
        Above(Chips.Tip(toggler, "Choose a " + noun));
        var chevron = new Button
        {
            Name = name + "Items",
            Content = Ui.Icon("arrowDown", Ui.Muted, 14),
            Width = LayoutRoles.PanelHeaderRow,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(0),
            Flyout = List(name, entries, open, close)
        };
        Above(Chips.Tip(chevron, "Choose a " + noun));
        DockPanel.SetDock(chevron, Dock.Right);
        var dock = new DockPanel { LastChildFill = true };
        dock.Children.Add(chevron);
        dock.Children.Add(toggler);
        var strip = new Border
        {
            Name = name,
            Height = Height,
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Ui.BorderBrush,
            Child = dock
        };
        strip.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Up or Key.Down)) return;
            Step(entries, e.Key == Key.Down ? 1 : -1)?.Select();
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        return strip;
    }

    /// <summary>The entry Up or Down switches to from the current one, wrapping; the first or last when none is current.</summary>
    public static Entry? Step(IReadOnlyList<Entry> entries, int by)
    {
        if (entries.Count == 0) return null;
        var current = -1;
        for (var index = 0; index < entries.Count; index++) if (entries[index].Current) { current = index; break; }
        if (current < 0) return entries[by > 0 ? 0 : entries.Count - 1];
        return entries[((current + by) % entries.Count + entries.Count) % entries.Count];
    }

    private static MenuFlyout List(string name, IReadOnlyList<Entry> entries, bool open, Action? close)
    {
        var menu = new MenuFlyout();
        foreach (var entry in entries)
        {
            var title = Ui.Text(entry.Title, Ui.TextBrush, 13);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.FontWeight = entry.Current ? FontWeight.SemiBold : FontWeight.Normal;
            var header = new DockPanel { LastChildFill = true, MinWidth = 220 };
            if (StatusLabel(entry.Status) is { } state)
            {
                var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                badge.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Fill = StatusBrush(entry.Status), VerticalAlignment = VerticalAlignment.Center });
                badge.Children.Add(Ui.Text(state, Ui.Muted, 12));
                DockPanel.SetDock(badge, Dock.Right);
                header.Children.Add(badge);
            }
            header.Children.Add(title);
            var item = new MenuItem { Name = name + "Item_" + entry.Key, Header = header, Icon = entry.Icon() };
            item.Click += (_, _) => entry.Select();
            menu.Items.Add(item);
        }
        if (open && close is not null)
        {
            menu.Items.Add(new Separator());
            var hide = new MenuItem { Name = name + "Close", Header = "Close Pane" };
            hide.Click += (_, _) => close();
            menu.Items.Add(hide);
        }
        return menu;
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