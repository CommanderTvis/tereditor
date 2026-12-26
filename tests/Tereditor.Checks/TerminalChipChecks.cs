using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>The gear chip after the last chip of a terminal's chip strip and the popup that chooses which chips show.</summary>
internal static class TerminalChipChecks
{
    // The most the open menu may stand off its gear, and how far edges meant to line up may differ.
    private const double Reach = 8, InLine = 1.5;

    // Where the chip menu opens, measured in the window: by its gear and inside the window, at any interface zoom, in a narrow and a wide pane, with
    // the chips on one row or two, the gear at either edge and little room above; and it does not move while chips come and go.
    private static void MenuByGear()
    {
        foreach (var zoom in new[] { 1, 0.8, 1.25, 2 })
            foreach (var (width, height) in new[] { (300.0, 620.0), (900.0, 620.0) })
                foreach (var rows in new[] { 1, 2 })
                    foreach (var right in new[] { false, true })
                        Place(zoom, width, height, rows, right, top: false);
        // Too little room above for the whole menu, the gear at the bottom of a short window; and a gear near the window's top.
        foreach (var zoom in new[] { 1, 1.25 })
        {
            Place(zoom, 300, 170, 2, false, top: false);
            Place(zoom, 900, 170, 1, true, top: false);
            Place(zoom, 300, 620, 1, false, top: true);
        }
        Console.WriteLine("PASS terminal chip menu: opens by its gear and inside the window at every zoom, narrow and wide, one row and two, gear left and right, little room above, and stays put while chips are toggled");
    }

    private static void Place(double zoom, double width, double height, int rows, bool right, bool top)
    {
        var what = $"zoom {zoom}, {width}x{height}, {rows} row(s), gear {(right ? "right" : "left")}{(top ? ", at the top" : "")}";
        using var terminal = new TerminalView(_ => new FileDropChecks.RecordingTerminal(), new("/tmp", "chip-place", "", "chip-client"));
        // A terminal under something else, so its own top is not the window's. At the top the terminal is only its strip.
        var below = new DockPanel();
        var above = new Border { Height = top || height < 300 ? 0 : 60 };
        DockPanel.SetDock(above, Dock.Top);
        below.Children.Add(above);
        if (top) { terminal.VerticalAlignment = VerticalAlignment.Top; terminal.Height = 70; }
        below.Children.Add(terminal);
        var window = new Window { Width = width, Height = height, Content = new LayoutTransformControl { Child = below, LayoutTransform = new ScaleTransform(zoom, zoom) } };
        window.Show();
        try
        {
            var row = new WrapPanel { Margin = new Thickness(8, 0) };
            row.SetValue(TerminalChips.KindsProperty, TerminalFacts.Kinds("model", "effort", "usage", "attach"));
            Control Chip(string id, double chipWidth)
            {
                var chip = TerminalChips.Tag(TerminalFacts.FactChip(id, id, id), id);
                chip.Margin = Chips.Gap;
                chip.MaxWidth = double.PositiveInfinity;
                chip.Width = chipWidth;
                row.Children.Add(chip);
                return chip;
            }
            terminal.Accessories.Children.Add(new ContentControl { Content = row });
            terminal.ShowChips([]);
            var flow = terminal.FindControl<Control>("TerminalChipStrip")!;
            void Frames()
            {
                for (var pass = 0; pass < 4; pass++)
                {
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
            }
            Frames();
            var gear = terminal.ChipSettings;
            var line = flow.Bounds.Width - 16;
            var gearWidth = gear.Bounds.Width;
            // The line the gear shares: a chip that leaves it at the right end, or a short one.
            var last = right ? line - gearWidth - 2 * LayoutRoles.ChipGap - 2 : 60;
            var first = rows == 2 ? Chip("model", line - 2) : null;
            var second = Chip("effort", last);
            Frames();
            Rect InWindow(Visual control)
            {
                var low = control.TranslatePoint(default, window)!.Value;
                return new(low, control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), window)!.Value);
            }
            var at = InWindow(gear);
            Require(!right || InWindow(terminal).Right - at.Right < 24 * zoom, $"{what}: the gear is at the right edge ({at}).");
            Require(first is null || InWindow(first).Bottom <= at.Top + 1, $"{what}: the chips take two rows.");

            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Frames();
            var list = (Control)terminal.ChipMenu!.Content!;
            var presenter = list.FindAncestorOfType<FlyoutPresenter>()!;
            var menu = InWindow(presenter);
            var bounds = new Rect(window.ClientSize);
            string Where() => $"{what}: menu {menu}, gear {at}";
            Require(menu.Left >= -1 && menu.Top >= -1 && menu.Right <= bounds.Right + 1 && menu.Bottom <= bounds.Bottom + 1, $"The menu stays inside the window. {Where()}");
            var over = at.Top - menu.Bottom;
            var under = menu.Top - at.Bottom;
            Require(top ? under >= -0.5 && under <= Reach : over >= -0.5 && over <= Reach, $"The menu opens {(top ? "under" : "over")} its gear, at most {Reach} px off. {Where()}");
            // Left edges in line; right edges when the menu would pass the window's right edge; against that edge when the window is too narrow for either.
            var (edge, expected) = at.Left + menu.Width <= bounds.Right ? ("left", at.Left)
                : at.Right >= menu.Width ? ("right", at.Right - menu.Width) : ("window's right", bounds.Right - menu.Width);
            Require(Math.Abs(menu.Left - expected) <= InLine, $"The menu's {edge} edge is in line. {Where()}");
            var toggle = list.GetLogicalDescendants().OfType<CheckBox>().First();
            Require(toggle.Bounds.Height > 0, $"{what}: the menu has rows.");

            // Chips hidden and shown again move the gear; the open menu keeps its place.
            foreach (var id in new[] { "effort", "model", "effort", "model" })
            {
                var box = list.GetLogicalDescendants().OfType<CheckBox>().Single(item => item.Name == "TerminalChipToggle_" + id);
                box.IsChecked = box.IsChecked != true;
                Frames();
                var now = InWindow(presenter);
                Require(terminal.ChipMenu.IsOpen && Point.Distance(now.TopLeft, menu.TopLeft) <= 1 && Point.Distance(now.BottomRight, menu.BottomRight) <= 1,
                    $"The open menu stays put while chips are toggled. {what}: {menu} against {now}");
            }
            // Opened again from where the gear is now.
            terminal.ChipMenu.Hide();
            terminal.ShowChips(["effort", "model"]);
            Frames();
            at = InWindow(gear);
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Frames();
            menu = InWindow(((Control)terminal.ChipMenu!.Content!).FindAncestorOfType<FlyoutPresenter>()!);
            var gapNow = top ? menu.Top - at.Bottom : at.Top - menu.Bottom;
            Require(gapNow >= -0.5 && gapNow <= Reach && menu.Right <= bounds.Right + 1 && menu.Top >= -1, $"Opened again, the menu is by the moved gear. {Where()}");
        }
        finally { window.Close(); }
    }

    internal static void Run()
    {
        MenuByGear();
        using var terminal = new TerminalView(_ => new FileDropChecks.RecordingTerminal(), new("/tmp", "chip-probe", "", "chip-client"));
        var window = new Window { Width = 900, Height = 400, Content = terminal };
        window.Show();
        try
        {
            var saved = new List<IReadOnlyList<string>>();
            terminal.SaveHiddenChips = saved.Add;
            var strip = terminal.FindControl<Border>("TerminalAccessoriesStrip")!;
            // Positions are read in the chip flow's own box, inside the strip's padding.
            var flow = terminal.FindControl<Control>("TerminalChipStrip")!;
            Settle(); window.UpdateLayout();
            Require(!terminal.ChipSettings.IsVisible && strip.Bounds.Height < 0.5, "A terminal with no chip kinds (a plain shell) shows no gear and no strip.");

            // An agent row and an environment row, built the way the plugins build theirs: tagged chips and declared kinds.
            var agent = new WrapPanel { Margin = new Thickness(8, 0) };
            agent.SetValue(TerminalChips.KindsProperty, TerminalFacts.Kinds("model", "effort", "usage", "attach"));
            static Control Chip(Panel row, string id, string label)
            {
                var chip = TerminalChips.Tag(TerminalFacts.FactChip(id, label, label), id);
                chip.Margin = Chips.Gap;
                row.Children.Add(chip);
                return chip;
            }
            var model = Chip(agent, "model", "opus-5-5");
            var effort = Chip(agent, "effort", "medium effort");
            var env = new WrapPanel { Margin = new Thickness(8, 0) };
            env.SetValue(TerminalChips.KindsProperty, [new TerminalChipKind("env/env-mise", "mise")]);
            var mise = Chip(env, "env/env-mise", "mise");
            terminal.Accessories.Children.Add(new ContentControl { Content = agent });
            terminal.Accessories.Children.Add(new ContentControl { Content = env });
            terminal.ShowChips([]);
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            var gear = terminal.ChipSettings;
            var twoRows = strip.Bounds.Height;
            Require(gear.IsVisible && ToolTip.GetTip(gear) as string == "Choose chips", "The gear shows once a row declares chips, and its tooltip says what it does.");
            Require(Math.Abs(gear.Bounds.Height - model.Bounds.Height) < 2.5, $"The gear is a chip of the strip's height ({gear.Bounds.Height} against {model.Bounds.Height}).");
            RequireGearAfter(mise, "The gear sits right after the last chip, on its line");

            // The gear's popup: every kind the rows can show, present now or not, the plugin's own chip included, all checked.
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(); window.UpdateLayout();
            var popup = terminal.ChipMenu;
            Require(popup is { IsOpen: true } && popup.Content is Panel, "The gear opens its popup.");
            var list = (Panel)popup!.Content!;
            var toggles = list.Children.OfType<CheckBox>().ToList();
            CheckBox Toggle(string id) => toggles.Single(box => box.Name == "TerminalChipToggle_" + id);
            var showAll = list.Children.OfType<Button>().Single(button => button.Name == "TerminalChipShowAll");
            Require(toggles.Select(box => box.Content as string).SequenceEqual(["Model", "Effort", "Token usage", "Attach file", "mise"]) &&
                toggles.All(box => box.IsChecked == true) && !showAll.IsEnabled,
                "The popup lists every kind the rows can show, all checked; Show all is idle while none is hidden.");

            Require(!list.Children.OfType<Button>().Any(button => button.Name == "TerminalChipSettingsLink"), "A terminal with no agent row has no Settings link in the chip menu.");

            // Two toggles in a row: the popup stays open, keeps its rows and applies both; it stays put while the gear moves.
            var popupAt = TopLevel.GetTopLevel(list)!.PointToScreen(new Point(0, 0));
            var gearBefore = gear.TranslatePoint(new Point(0, 0), flow)!.Value;
            Toggle("env/env-mise").IsChecked = false;
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            var popupNow = TopLevel.GetTopLevel(list)!.PointToScreen(new Point(0, 0));
            Require(Point.Distance(gearBefore, gear.TranslatePoint(new Point(0, 0), flow)!.Value) > 5 && Math.Abs(popupNow.X - popupAt.X) <= 1 && Math.Abs(popupNow.Y - popupAt.Y) <= 1,
                $"The row reflows and the gear moves, but the open popup stays where it opened ({popupAt} against {popupNow}).");
            Require(popup.IsOpen && !mise.IsVisible && model.IsVisible && saved[^1].SequenceEqual(["env/env-mise"]), "Unchecking a plugin chip hides it at once, saves its id and leaves the popup open.");
            Require(Math.Abs(strip.Bounds.Height - twoRows) > 1 && gear.IsVisible, $"The hidden chip's row folds away and the gear stays ({strip.Bounds.Height} against {twoRows}).");
            RequireGearAfter(effort, "With the last row gone the gear moves up after the chip that is now last");
            var oneRow = strip.Bounds.Height;
            Toggle("model").IsChecked = false;
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            Require(popup.IsOpen && ReferenceEquals(terminal.ChipMenu, popup) && list.Children.OfType<CheckBox>().SequenceEqual(toggles) &&
                !model.IsVisible && !mise.IsVisible && saved[^1].SequenceEqual(["env/env-mise", "model"]) && Toggle("model").IsChecked == false && Toggle("env/env-mise").IsChecked == false && showAll.IsEnabled,
                "A second toggle in the same popup applies too: both chips hidden and saved, the same rows still open, Show all offered.");
            Toggle("effort").IsChecked = false;
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            var gearAt = gear.TranslatePoint(new Point(0, 0), flow)!.Value;
            Require(popup.IsOpen && !model.IsVisible && !effort.IsVisible && gear.IsVisible && Math.Abs(strip.Bounds.Height - oneRow) < 1 && Math.Abs(gearAt.X - 8) < 1 && gearAt.Y < 1,
                $"With every chip hidden the gear is the strip's only chip, where the first chip would be, and the strip keeps one row ({strip.Bounds.Height} against {oneRow}, gear at {gearAt}).");

            // A chip kind nobody has hidden yet, such as one a newer plugin adds, shows; a change from elsewhere updates the open popup in place.
            terminal.ShowChips(["env/env-mise", "future/other"]);
            var fresh = Chip(agent, "future/new", "new");
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            Require(fresh.IsVisible && model.IsVisible && !mise.IsVisible && terminal.ChipKinds().Any(kind => kind.Id == "future/new"), "A chip whose id is not in the hidden set shows, and the gear lists it.");
            Require(popup.IsOpen && Toggle("model").IsChecked == true && Toggle("effort").IsChecked == true && Toggle("env/env-mise").IsChecked == false && saved[^1].SequenceEqual(["env/env-mise", "model", "effort"]),
                "A hidden set that arrives from the host updates the open popup's checks in place and saves nothing.");
            RequireGearAfter(fresh, "A chip added to the row puts the gear after it");

            showAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            Require(popup.IsOpen && mise.IsVisible && model.IsVisible && effort.IsVisible && saved[^1].Count == 0 && toggles.All(box => box.IsChecked == true) && !showAll.IsEnabled,
                "Show all brings every chip back, saves an empty set and leaves the popup open.");
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            Require(!popup.IsOpen, "The gear closes its own popup.");

            // A last line with no room left: the gear wraps to a line of its own at the row's start.
            var before = strip.Bounds.Height;
            var wide = Chip(env, "future/wide", "wide");
            wide.MaxWidth = double.PositiveInfinity; // fact chips cap at 256; this one has to fill the line
            wide.Width = flow.Bounds.Width - 16 - LayoutRoles.ChipGap - gear.Bounds.Width / 2;
            Settle(); window.UpdateLayout(); window.UpdateLayout();
            gearAt = gear.TranslatePoint(new Point(0, 0), flow)!.Value;
            var wideBottom = wide.TranslatePoint(new Point(0, wide.Bounds.Height), flow)!.Value.Y;
            Require(Math.Abs(gearAt.X - 8) < 1 && gearAt.Y >= wideBottom - 0.5 && strip.Bounds.Height > before + gear.Bounds.Height - 1,
                $"With no room after the last chip the gear wraps to its own line at the row's start and the strip grows by it (gear at {gearAt}, chip bottom {wideBottom}, {strip.Bounds.Height} against {before}).");

            // A row that shows an agent adds its Settings link under Show all; clicking it runs the row's action and closes the popup.
            var opened = 0;
            agent.SetValue(TerminalChips.LinkProperty, new TerminalChipLink("Open Test settings", () => opened++));
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(); window.UpdateLayout();
            var linked = (Panel)terminal.ChipMenu!.Content!;
            var link = linked.Children.OfType<Button>().Single(button => button.Name == "TerminalChipSettingsLink");
            var showAllNow = linked.Children.OfType<Button>().Single(button => button.Name == "TerminalChipShowAll");
            Require(linked.Children.IndexOf(link) > linked.Children.IndexOf(showAllNow) && link.HorizontalAlignment == HorizontalAlignment.Stretch &&
                link.Padding == showAllNow.Padding && link.BorderThickness == default, "The agent's link sits below Show all, as wide and padded like it, without its border.");
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle();
            Require(opened == 1 && !terminal.ChipMenu.IsOpen, "Clicking the link runs the agent's open action once and closes the popup.");
            agent.SetValue(TerminalChips.LinkProperty, null);

            // The stored setting's form: comma-separated ids, empty for none.
            Require(TerminalView.HiddenChipIds("env/env-mise,model").SequenceEqual(["env/env-mise", "model"]) && TerminalView.HiddenChipIds("").Count == 0, "The stored setting reads back as its ids.");
            Console.WriteLine("PASS terminal chips: the gear is the last chip of the flow and wraps with it, its popup lists every kind incl. a plugin chip and stays open across toggles, hides and restores at once, keeps one row when all are hidden, new ids show");

            // The gear's box starts right after the chip's (its gap included), on that chip's line, and after every visible chip.
            void RequireGearAfter(Control last, string what)
            {
                var at = gear.TranslatePoint(new Point(0, 0), flow)!.Value;
                var end = last.TranslatePoint(new Point(last.Bounds.Width, 0), flow)!.Value;
                var chips = flow.GetVisualDescendants().OfType<Control>().Where(chip => chip.GetValue(TerminalChips.IdProperty) is not null && chip.IsEffectivelyVisible).ToList();
                Require(Math.Abs(at.X - (end.X + LayoutRoles.ChipGap)) < 1 && Math.Abs(at.Y - end.Y) < 1 &&
                    chips.All(chip => chip.TranslatePoint(new Point(chip.Bounds.Width, chip.Bounds.Height), flow)!.Value is var corner && (corner.Y <= at.Y + gear.Bounds.Height + 1 && (corner.X <= at.X + 0.5 || corner.Y <= at.Y + 0.5))),
                    $"{what} (gear at {at}, chip ends at {end}).");
            }
        }
        finally { window.Close(); }
    }
}