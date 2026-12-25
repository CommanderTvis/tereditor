using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;

namespace Tereditor.UI.Plugins;

/// <summary>
/// The slim row that stands for a tab's companion: the icon, the drawing's title and a count, in muted text on the tab's own
/// background with a divider below. Pressing it opens or closes the companion pane; with several items the row holds a chip
/// for each instead. The same row on terminal and chat tabs; <see cref="CompanionSplit"/> places it. A change of its
/// companions updates the row in place (<see cref="Update"/>, <see cref="UpdateSelector"/>), so an open menu, the keyboard and a press survive it.
/// </summary>
internal static class CompanionStrip
{
    public const double Height = LayoutRoles.PaneHeaderStrip;

    /// <summary>
    /// The strip's tooltips open above it, over the tab row or, on a stacked companion, the body: below it sit the tab's own banners (a chat's failure line, a terminal's notices),
    /// which a tooltip there would cover while the pointer rests on the strip.
    /// </summary>
    internal static T Above<T>(T control) where T : Control
    {
        ToolTip.SetPlacement(control, PlacementMode.TopEdgeAlignedLeft);
        ToolTip.SetVerticalOffset(control, -Ui.TooltipGap);
        return control;
    }

    public static Row Create(string name, Control icon, string title, string noun, IReadOnlyList<string> items, bool open, Action toggle)
    {
        var row = new PlainRow(name);
        row.Show(icon, title, noun, items, open, toggle);
        return row;
    }

    /// <summary>Shows the companion in the row that is there when it is this companion's plain row, else in a new one.</summary>
    public static Row Update(Control? current, string name, Control icon, string title, string noun, IReadOnlyList<string> items, bool open, Action toggle)
    {
        if (current is not PlainRow row || row.Name != name) return Create(name, icon, title, noun, items, open, toggle);
        row.Show(icon, title, noun, items, open, toggle);
        return row;
    }

    /// <summary>One entry of the selector: an item of a companion, or the companion itself when it lists none.</summary>
    public sealed record Entry(string Key, Func<Control> Icon, string Title, CompanionItemStatus Status, bool Current, Action Select)
    {
        /// <summary>Names what <see cref="Icon"/> draws: a row in place draws the icon again only when this changes.</summary>
        public string? IconName { get; init; }
    }

    /// <summary>The widest a chip grows before its name is cut with an ellipsis; the tooltip has it whole.</summary>
    public const double ChipMaxWidth = 200;

    private const double ChipHeight = 24;

    /// <summary>
    /// The row for a tab with several companion items, across every companion it offers: one chip per item with its icon, name
    /// and live status, the one the pane shows selected. A click switches at once. Chips that do not fit are behind a "+N" chip
    /// whose menu opens below it. Arrow keys on a chip switch to the neighboring item and stop at the ends.
    /// </summary>
    public static Row CreateSelector(string name, IReadOnlyList<Entry> entries, Action? close) => new SelectorRow(name, entries, close);

    /// <summary>Shows the entries in the row that is there when it holds the same ones by key, else in a new one.</summary>
    public static Row UpdateSelector(Control? current, string name, IReadOnlyList<Entry> entries, Action? close)
    {
        if (current is not SelectorRow row || row.Name != name || !row.Holds(entries)) return CreateSelector(name, entries, close);
        row.Show(entries, close);
        return row;
    }

    private static MenuItem Item(string name, Entry entry, Action select)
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
        item.Click += (_, _) => select();
        return item;
    }

    private static Avalonia.Controls.Shapes.Ellipse StatusDot(CompanionItemStatus status) =>
        new() { Width = 7, Height = 7, Fill = StatusBrush(status), VerticalAlignment = VerticalAlignment.Center };

    /// <summary>The strip's frame; while the pane is open, a right click anywhere on it offers to close it.</summary>
    public abstract class Row : Border
    {
        private readonly ContextMenu menu;
        private Action? close;

        // Styled as the plain border it is.
        protected override Type StyleKeyOverride => typeof(Border);

        protected Row(string name)
        {
            Name = name;
            Height = CompanionStrip.Height;
            Background = Brushes.Transparent;
            BorderThickness = new Thickness(0, 0, 0, 1);
            BorderBrush = Ui.BorderBrush;
            var hide = new MenuItem { Name = name + "Close", Header = "Close Pane" };
            hide.Click += (_, _) => close?.Invoke();
            menu = new ContextMenu { Placement = PlacementMode.Pointer, Items = { hide } };
        }

        protected void OfferClose(Action? action)
        {
            close = action;
            ContextMenu = action is null ? null : menu;
        }
    }

    private sealed class PlainRow : Row
    {
        private readonly Button toggler;
        private readonly StackPanel content = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock label = Ui.Text("", Ui.Muted, 12), summary = Ui.Text("", Ui.Muted, 12);
        private Action? toggle;

        public PlainRow(string name) : base(name)
        {
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.AddRange([new Control(), label, summary]);
            toggler = new Button
            {
                Name = name + "Toggle",
                Content = content,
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
            Above(toggler);
            toggler.Click += (_, _) => toggle?.Invoke();
            Child = toggler;
        }

        public void Show(Control icon, string title, string noun, IReadOnlyList<string> items, bool open, Action action)
        {
            var count = Math.Max(items.Count, 1);
            // The icon takes no pointer, so replacing it under a press leaves the press on the button.
            icon.IsHitTestVisible = false;
            content.Children[0] = icon;
            label.Text = title;
            summary.Text = "· " + count + " " + noun + (count == 1 ? "" : "s");
            Chips.Tip(toggler, open ? "Close " + title : "Open " + title);
            toggle = action;
            OfferClose(open ? action : null);
        }
    }

    private sealed class SelectorRow : Row
    {
        private readonly List<Chip> chips = [];
        private readonly CompanionChipRow row;
        private readonly Button overflow;
        private IReadOnlyList<Entry> entries;

        public SelectorRow(string name, IReadOnlyList<Entry> entries, Action? close) : base(name)
        {
            this.entries = entries;
            for (var at = 0; at < entries.Count; at++)
            {
                var index = at;
                var chip = new Chip(name, entries[at]);
                chip.Button.Click += (_, _) =>
                {
                    // The press flips the button itself: it shows what the pane shows until the choice says otherwise.
                    chip.Button.IsChecked = this.entries[index].Current;
                    this.entries[index].Select();
                };
                chips.Add(chip);
            }
            var count = Ui.Text("", Ui.TextBrush, 11);
            count.HorizontalAlignment = HorizontalAlignment.Center;
            // Built on each press, so it lists what has no chip at this width. It opens below the pressed chip, left edges together.
            overflow = Chips.Button(name + "Items", count, "More", () =>
            {
                var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
                foreach (var index in row!.Hidden) menu.Items.Add(Item(name, this.entries[index], () => this.entries[index].Select()));
                overflow!.Tag = menu;
                menu.ShowAt(overflow);
            });
            // A fixed width: the count can change during layout without moving anything.
            overflow.Width = 36;
            overflow.Height = ChipHeight;
            overflow.HorizontalContentAlignment = HorizontalAlignment.Center;
            Above(overflow);
            row = new CompanionChipRow([.. chips.Select(chip => chip.Button)], overflow, count) { Margin = new Thickness(LayoutRoles.PanelInset, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(row, "Companions");
            Child = row;
            AddHandler(InputElement.KeyDownEvent, Walk, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            Show(entries, close);
        }

        public bool Holds(IReadOnlyList<Entry> next) => next.Select(entry => entry.Key).SequenceEqual(entries.Select(entry => entry.Key));

        public void Show(IReadOnlyList<Entry> next, Action? close)
        {
            entries = next;
            for (var index = 0; index < chips.Count; index++) chips[index].Show(next[index]);
            // Which chips fit depends on the current one, also when no chip changes its size.
            row.InvalidateMeasure();
            OfferClose(close);
        }

        private void Walk(object? sender, KeyEventArgs e)
        {
            if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Up or Key.Right or Key.Down) ||
                e.Source is not ToggleButton pressed || chips.FindIndex(chip => chip.Button == pressed) is not (>= 0 and var at)) return;
            e.Handled = true;
            var next = at + (e.Key is Key.Left or Key.Up ? -1 : 1);
            if (next < 0 || next >= chips.Count) return;
            // Focus first: the row keeps a focused chip in view, and a new header gives the keyboard back to it by name.
            chips[next].Button.Focusable = true;
            chips[next].Button.Focus(NavigationMethod.Directional);
            row.InvalidateMeasure();
            entries[next].Select();
        }
    }

    // One chip of the selector: its icon, name and status dot change in place.
    private sealed class Chip
    {
        private readonly DockPanel content;
        private readonly TextBlock text;
        private readonly Avalonia.Controls.Shapes.Ellipse dot = StatusDot(CompanionItemStatus.None);
        private string? iconName;

        public Chip(string name, Entry entry)
        {
            iconName = entry.IconName;
            Button = AgentPane.Chip(name + "Chip_" + entry.Key, entry.Title, entry.Icon(), ChipHeight);
            Button.MaxWidth = ChipMaxWidth;
            Above(Button);
            content = (DockPanel)Button.Content!;
            text = content.Children.OfType<TextBlock>().Single();
            dot.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(dot, Dock.Right);
            content.Children.Insert(1, dot);
        }

        public ToggleButton Button { get; }

        public void Show(Entry entry)
        {
            if (iconName != entry.IconName)
            {
                iconName = entry.IconName;
                var icon = entry.Icon();
                icon.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(icon, Dock.Left);
                content.Children[0] = icon;
            }
            text.Text = entry.Title;
            Button.IsChecked = entry.Current;
            var state = StatusLabel(entry.Status);
            dot.IsVisible = state is not null;
            dot.Fill = StatusBrush(entry.Status);
            var tip = state is null ? entry.Title : entry.Title + " (" + state + ")";
            ToolTip.SetTip(Button, tip);
            AutomationProperties.SetName(Button, tip);
        }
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