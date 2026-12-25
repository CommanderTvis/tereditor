using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The companion header of a terminal or chat tab: one companion item keeps the plain row; several are chips, with the ones that
/// do not fit behind a "+N" chip whose menu opens at that chip. Real headless input, two widths, light and dark renders.
/// </summary>
internal static class CompanionHeaderChecks
{
    private const string Name = "CheckSelector";

    internal static void Run()
    {
        // The app's bundled font, as in the workbench window: the machine's default font would move the chips.
        var window = new Window { Width = 900, Height = 420, FontFamily = Ui.InterfaceFont };
        var host = new StackPanel();
        window.Content = host;
        window.Show();
        try
        {
            One(window, host);
            Two(window, host);
            Many(window, host);
            Console.WriteLine("PASS companion header: plain row for one item; chips for several, selected, switched by click and arrows; overflow keeps the current chip and opens its menu below the +N chip; close by right click");
        }
        finally { window.Close(); }
    }

    private static void One(Window window, StackPanel host)
    {
        foreach (var width in new[] { 900, 260 })
        {
            var presses = 0;
            window.Width = width;
            var row = CompanionStrip.Create("CheckStrip", Ui.Icon("layout"), "Task board", "visualization", ["Task board"], true, () => presses++);
            Show(host, row);
            Require(!row.GetLogicalDescendants().OfType<ToggleButton>().Any(), "One companion has no chip to choose.");
            var toggle = row.GetLogicalDescendants().OfType<Button>().Single();
            Click(window, toggle);
            Require(presses == 1, "Pressing the one-item row toggles the pane.");
            Close(window, row, "CheckStripClose");
            Require(presses == 2, "Close Pane in the row's right-click menu closes the pane.");
        }
    }

    private static void Two(Window window, StackPanel host)
    {
        foreach (var width in new[] { 900, 420 })
        {
            window.Width = width;
            var closed = 0;
            var state = new State(host, ["Blueprint", "board"], 1, () => closed++);
            state.Build();
            Require(state.Chips.Select(state.Reachable).SequenceEqual([true, true]) && !state.Reachable(state.Overflow), $"Two chips fit at {width}.");
            Require(state.Chips.Select(chip => chip.IsChecked).SequenceEqual([false, true]), "The shown companion's chip is selected.");
            Require(state.Chips.Select(AutomationProperties.GetName).SequenceEqual(["Blueprint", "board"]), "Chips are named after their companions.");
            Require(state.Chips[0].Bounds.Right < state.Chips[1].Bounds.Left && Math.Abs(state.Chips[0].TranslatePoint(default, state.Strip)!.Value.X - LayoutRoles.PanelInset) < 1,
                "The chips start at the header's inset, in order.");
            Click(window, state.Chips[0]);
            Require(state.Current == 0 && state.Chips[0].IsChecked == true && state.Chips[1].IsChecked == false, "A click switches at once.");
            Click(window, state.Chips[0]);
            Require(state.Picks == 1 && state.Chips[0].IsChecked == true, "A click on the selected chip changes nothing.");
            Close(window, state.Strip, Name + "Close");
            Require(closed == 1, "Close Pane in the header's right-click menu closes the pane.");
        }
        var shut = new State(host, ["Blueprint", "board"], -1, null);
        shut.Build();
        Require(shut.Chips.All(chip => chip.IsChecked == false) && shut.Strip.ContextMenu is null, "A closed pane selects no chip and has nothing to close.");
    }

    private static void Many(Window window, StackPanel host)
    {
        const string longName = "A very long drawing title that no header could ever hold in full";
        string[] titles = ["Blueprint", "board", "researcher", "tester", longName, "reviewer", "writer"];
        window.Width = 1400;
        var state = new State(host, titles, 5, () => { });
        state.Build();
        Require(state.Chips.All(state.Reachable) && !state.Reachable(state.Overflow), "Every chip fits a wide header.");
        var trimmed = state.Chips[4];
        var text = trimmed.GetVisualDescendants().OfType<TextBlock>().Single();
        Require(trimmed.Bounds.Width <= CompanionStrip.ChipMaxWidth && text.TextLayout.TextLines[0].HasCollapsed && Equals(ToolTip.GetTip(trimmed), longName + " (Running)"),
            $"A long name is cut with an ellipsis and whole in the tooltip: {trimmed.Bounds.Width}, {ToolTip.GetTip(trimmed)}.");
        var natural = state.Chips.Select(chip => chip.Bounds.Width).ToArray();
        Renders(window, state, "wide");

        // Narrow, by resizing the same header: the current chip stays, the rest go behind the count.
        window.Width = 420;
        Settle();
        var visible = state.Visible();
        var hidden = titles.Length - visible.Length;
        Require(visible.Contains(5) && visible.Contains(0) && hidden > 0 && state.Reachable(state.Overflow) && state.OverflowText == "+" + hidden,
            $"A narrow header keeps the current chip and counts the rest: {string.Join(",", visible)}, {state.OverflowText}.");
        var shownChips = visible.Select(index => (Control)state.Chips[index]).Append(state.Overflow).ToArray();
        Require(shownChips.Zip(shownChips.Skip(1)).All(pair => pair.First.Bounds.Right <= pair.Second.Bounds.Left) &&
            state.Overflow.TranslatePoint(new Point(state.Overflow.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width,
            "Shown chips and the count lie in one line inside the window.");
        Require(state.Chips.Where((_, index) => !visible.Contains(index)).All(chip => !chip.Focusable && !chip.IsHitTestVisible), "A hidden chip takes no input.");
        Require(visible.All(index => Math.Abs(state.Chips[index].Bounds.Width - natural[index]) < 0.5), "A chip that is shown keeps its whole width.");
        Renders(window, state, "narrow");
        foreach (var theme in new[] { "light", "dark" }) Menu(window, state, theme, titles);
        // Here the menu would also fit with its right edge at the chip's: it still slides in from the window's edge.
        window.Width = 480;
        Settle();
        Menu(window, state, "light", titles, fitsBeforeChip: true);
        window.Width = 420;
        Settle();

        // The menu picks a hidden item, which then has its chip.
        var pick = Enumerable.Range(0, titles.Length).First(index => !visible.Contains(index));
        var menu = Open(window, state);
        var item = menu.Items.OfType<MenuItem>().First();
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Hide();
        Settle();
        Require(state.Current == pick && state.Reachable(state.Chips[pick]) && state.Chips[pick].IsChecked == true, "An item picked from the menu becomes the selected chip.");

        // Arrows walk every item, hidden ones included, keep the keyboard on the selected chip and stop at the ends.
        state.Chips[pick].Focus(NavigationMethod.Tab);
        for (var index = pick - 1; index >= 0; index--) Arrow(window, state, Key.Left, index);
        Arrow(window, state, Key.Left, 0);
        for (var index = 1; index < titles.Length; index++) Arrow(window, state, Key.Right, index);
        Arrow(window, state, Key.Right, titles.Length - 1);

        // Narrower than the current chip: it shrinks and stays beside the count.
        window.Width = 120;
        state.Current = 4;
        state.Build();
        var current = state.Chips[4];
        Require(state.Visible().SequenceEqual([4]) && state.OverflowText == "+6" && current.Bounds.Width < CompanionStrip.ChipMaxWidth &&
            state.Overflow.TranslatePoint(new Point(state.Overflow.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width + 0.5,
            $"In a very narrow header the current chip shrinks beside the count: {current.Bounds}, {state.Overflow.Bounds}.");

        window.Width = 1400;
        Settle();
        Require(state.Chips.All(state.Reachable) && !state.Reachable(state.Overflow), "Widening brings every chip back.");
    }

    // The menu opens directly below the +N chip, left edges together, and stays inside the window.
    private static void Menu(Window window, State state, string theme, string[] titles, bool fitsBeforeChip = false)
    {
        var original = Ui.Theme;
        var variant = Application.Current!.RequestedThemeVariant;
        try
        {
            Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
            Application.Current.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
            Settle();
            var menu = Open(window, state);
            Require(menu.Items.OfType<MenuItem>().Count() == titles.Length - state.Visible().Length, "The menu lists the items that have no chip.");
            var presenter = menu.Items.OfType<MenuItem>().First().GetVisualAncestors().OfType<MenuFlyoutPresenter>().First();
            // The popup's host is the frame the positioner places and the window draws.
            var titlesLeft = menu.Items.OfType<MenuItem>().Select(item => ((Control)item.Header!).GetVisualDescendants().OfType<TextBlock>()
                .First(text => titles.Contains(text.Text)).TranslatePoint(default, window)!.Value.X).ToArray();
            Require(titlesLeft.Max() - titlesLeft.Min() < 0.5, "Every name in the menu starts on one edge: " + string.Join(", ", titlesLeft));
            var frame = presenter.GetVisualAncestors().OfType<Control>().First(control => control is Avalonia.Controls.Primitives.OverlayPopupHost);
            var corner = frame.TranslatePoint(default, window)!.Value;
            var button = state.Overflow.TranslatePoint(new Point(0, state.Overflow.Bounds.Height), window)!.Value;
            var scale = presenter.TransformToVisual(window)!.Value;
            Require(scale.M11 == 1 && scale.M22 == 1, $"The menu has its full size, not the pressed chip's: scale {scale.M11}, {scale.M22}.");
            Require(button.X + state.Overflow.Bounds.Width >= frame.Bounds.Width == fitsBeforeChip, $"The case's width decides whether the menu fits left of the chip's right edge: chip {button.X}, menu {frame.Bounds.Width}.");
            var left = Math.Min(button.X, window.Bounds.Width - frame.Bounds.Width);
            Require(Math.Abs(corner.X - left) < 1.5 && corner.Y >= button.Y - 1 && corner.Y - button.Y < 8 && corner.X >= 0 && corner.X + frame.Bounds.Width <= window.Bounds.Width + 0.5,
                $"The menu opens below its chip, left aligned unless the window's edge pushes it in: menu {corner} {frame.Bounds.Size}, chip bottom left {button}, window {window.Bounds.Width}.");
            Render(window, null, "menu-" + theme + (fitsBeforeChip ? "-wider" : ""));
            menu.Hide();
            Settle();
        }
        finally
        {
            Ui.Apply(original);
            Application.Current.RequestedThemeVariant = variant;
            Settle();
        }
    }

    private static void Renders(Window window, State state, string width)
    {
        var original = Ui.Theme;
        var variant = Application.Current!.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                Application.Current.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                Render(window, state.Strip, "header-" + width + "-" + theme);
            }
        }
        finally
        {
            Ui.Apply(original);
            Application.Current.RequestedThemeVariant = variant;
            Settle();
        }
    }

    private static MenuFlyout Open(Window window, State state)
    {
        Click(window, state.Overflow);
        var menu = (MenuFlyout)state.Overflow.Tag!;
        Until(() => menu.IsOpen && menu.Items.OfType<MenuItem>().FirstOrDefault() is { } first && first.Bounds.Width > 0);
        Settle();
        return menu;
    }

    private static void Arrow(Window window, State state, Key key, int expected)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
        Settle(50);
        Require(state.Current == expected && state.Chips[expected].IsFocused && state.Reachable(state.Chips[expected]),
            $"{key} selects chip {expected} and keeps the keyboard on it: current {state.Current}.");
    }

    private static void Close(Window window, Border strip, string name)
    {
        var menu = strip.ContextMenu!;
        var at = strip.TranslatePoint(new Point(strip.Bounds.Width - 4, strip.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Right);
        window.MouseUp(at, MouseButton.Right);
        Until(() => menu.IsOpen);
        var item = menu.Items.OfType<MenuItem>().Single();
        Require(item.Name == name && Equals(item.Header, "Close Pane"), "The right-click menu offers Close Pane.");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        Settle();
    }

    private static void Click(Window window, Control control)
    {
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Settle(50);
    }

    private static void Show(StackPanel host, Control row)
    {
        host.Children.Clear();
        host.Children.Add(row);
        Settle();
    }

    // The window, cropped to the header when one is named, into the checks root's artifacts.
    private static void Render(Window window, Control? strip, string name)
    {
        Settle();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
        var path = CheckRoot.Artifact("companion-header", name + ".png");
        if (strip is null) { frame.Save(path, PngBitmapEncoderOptions.Default); return; }
        var scale = frame.PixelSize.Width / window.Bounds.Width;
        var area = new PixelRect(0, 0, frame.PixelSize.Width, (int)(strip.Bounds.Height * scale));
        using var cropped = new RenderTargetBitmap(area.Size, frame.Dpi);
        using (var context = cropped.CreateDrawingContext())
            context.DrawImage(frame, new Rect(0, 0, area.Width, area.Height), new Rect(0, 0, area.Width, area.Height));
        cropped.Save(path, PngBitmapEncoderOptions.Default);
    }

    // The header as the workbench drives it: a pick rebuilds it, and the keyboard goes back to the control of the same name.
    private sealed class State(StackPanel host, string[] titles, int current, Action? close)
    {
        internal int Current = current;
        internal int Picks;
        internal Border Strip = null!;
        internal ToggleButton[] Chips => [.. Strip.GetLogicalDescendants().OfType<ToggleButton>()];
        internal Button Overflow => Strip.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == Name + "Items");
        internal string? OverflowText => (Overflow.Content as TextBlock)?.Text;
        internal bool Reachable(Control control) => control.Opacity > 0 && control.IsHitTestVisible && control.Bounds.Width > 0;
        internal int[] Visible() => [.. Enumerable.Range(0, titles.Length).Where(index => Reachable(Chips[index]))];

        internal void Build()
        {
            var focused = Strip is { IsKeyboardFocusWithin: true } && TopLevel.GetTopLevel(Strip)?.FocusManager?.GetFocusedElement() is Control control ? control.Name : null;
            var entries = titles.Select((title, index) => new CompanionStrip.Entry("item" + index, () => Ui.Icon("layout", Ui.Muted, 14), title,
                index == 4 ? CompanionItemStatus.Running : CompanionItemStatus.None, index == Current, () => { Current = index; Picks++; Build(); })).ToArray();
            Strip = CompanionStrip.CreateSelector(Name, entries, close);
            host.Children.Clear();
            host.Children.Add(Strip);
            if (focused is not null) Strip.GetLogicalDescendants().OfType<Button>().Cast<Control>().Concat(Chips).FirstOrDefault(item => item.Name == focused)?.Focus(NavigationMethod.Directional);
            Settle(50);
        }
    }
}