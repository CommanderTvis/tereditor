using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;

using Ghostty.Avalonia;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;
using Tereditor.UI.Terminal;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// Where a tab's parts sit around its companion, for a terminal and for a chat: narrow, the terminal's chips stay with the
/// terminal and the companion's selector with the companion; closed and wide, the selector is the top row. Real headless input.
/// </summary>
internal static class CompanionLayoutChecks
{
    private const double Wide = 900, Narrow = 420, Tall = 900;

    internal static void Run()
    {
        foreach (var chat in new[] { false, true })
            foreach (var items in new[] { 1, 4 })
            {
                using var tab = new Tab(chat, items);
                Places(tab);
                Opens(tab);
                Notices(tab);
                Drags(tab);
                Crosses(tab);
                Wraps(tab);
                OneClose(tab);
                Short(tab);
            }
        OverflowMenu();
        ScrollStays();
        Renders();
        Console.WriteLine("PASS companion layout: narrow, chips under the terminal and the selector on the pane; closed and wide, the selector on top; one ×, one resize at the limit, splitter, focus, double click, short tabs, scroll position, terminal and chat");
    }

    private static void Places(Tab tab)
    {
        foreach (var width in new[] { Wide, Narrow })
        {
            tab.Size(width, Tall);
            tab.Set(open: false);
            Require(Near(tab.Box(tab.Strips).Top, 0) && Near(tab.Box(tab.Strips).Width, width) && Near(tab.Box(tab.Strips).Bottom, tab.Box(tab.Surface).Top) && Near(tab.LowestOfBody, Tall),
                $"{tab}: closed at {width}, the selector is the top row and the body takes the rest: {tab.Describe()}.");
            Require(tab.Closes().Length == 0, $"{tab}: a closed companion has no ×.");
        }
        tab.Size(Wide, Tall);
        tab.Set(open: true);
        var pane = tab.Box(tab.Pane);
        Require(!tab.Stacked && Near(tab.Box(tab.Strips).Top, 0) && Near(tab.Box(tab.Strips).Width, Wide) && Near(pane.Top, tab.Box(tab.Strips).Bottom) && Near(pane.Bottom, Tall) &&
            Near(tab.Box(tab.Surface).Top, pane.Top) && Near(tab.LowestOfBody, Tall) && pane.Left - tab.Box(tab.Surface).Right is > 0 and < 8 && Near(pane.Right, Wide),
            $"{tab}: wide, the selector is above both and the companion runs beside the body to the bottom: {tab.Describe()}.");
        Require(tab.Closes() is [{ Name: "CompanionClose" }], $"{tab}: wide, the pane has its own ×.");
        tab.Size(Narrow, Tall);
        Stacked(tab, "narrow");
        Require(tab.Closes() is [{ Name: "CompanionSelectorClose" } close] && Near(tab.Box(close).Center.Y, tab.Box(tab.Strips).Center.Y, 1) && tab.Box(close).Right > Narrow - 8,
            $"{tab}: stacked, the one × is at the right end of the selector's row.");
    }

    // Notices, terminal, its chips, splitter, selector, companion: each directly under the one before.
    private static void Stacked(Tab tab, string when)
    {
        var surface = tab.Box(tab.Surface);
        var strips = tab.Box(tab.Strips);
        var content = tab.Box(tab.Content);
        var splitter = tab.Box(tab.Splitter);
        Require(tab.Stacked && Near(surface.Top, 0) && Near(surface.Width, tab.Frame.Width) && Near(tab.LowestOfBody, splitter.Top) && Near(splitter.Bottom, strips.Top) &&
            Near(strips.Bottom, content.Top) && Near(content.Bottom, tab.Frame.Height), $"{tab}, {when}: the parts follow each other: {tab.Describe()}.");
        if (tab.Chips is { } chips)
            Require(Near(tab.Box(chips).Top, surface.Bottom) && Near(tab.Box(chips).Bottom, splitter.Top) && tab.Box(chips).Height > 30, $"{tab}, {when}: the chips are directly under the terminal: {tab.Describe()}.");
    }

    // The terminal's offer stays above it and its exit line between it and the chips; both add to the box, not to the companion's.
    private static void Notices(Tab tab)
    {
        if (tab.Chips is not { } chips) return;
        tab.Size(Narrow, Tall);
        tab.Set(open: true);
        var offer = tab.Named("TerminalResumeOffer");
        var exited = tab.Named("TerminalExited");
        ((TextBlock)exited).Text = "The shell exited.";
        offer.IsVisible = exited.IsVisible = true;
        Settle(50);
        Require(Near(tab.Box(offer).Top, 0) && Near(tab.Box(offer).Bottom, tab.Box(tab.Surface).Top) && tab.Box(exited).Top >= tab.Box(tab.Surface).Bottom - 0.6 && tab.Box(exited).Bottom <= tab.Box(chips).Top + 0.6 &&
            Near(tab.Box(chips).Bottom, tab.Box(tab.Splitter).Top) && Near(tab.Box(tab.Splitter).Bottom, tab.Box(tab.Strips).Top), $"{tab}: the offer, the terminal, its exit line, its chips, the splitter, the selector: offer {tab.Box(offer)}, exit {tab.Box(exited)}, {tab.Describe()}.");
        tab.Set(open: false);
        Require(Near(tab.Box(tab.Strips).Top, 0) && Near(tab.Box(offer).Top, tab.Box(tab.Strips).Bottom), $"{tab}: closed, the selector is above the offer.");
        offer.IsVisible = exited.IsVisible = false;
        Settle(50);
    }

    // A click opens the companion: the same row moves to the pane with the keyboard on it, and a double click's second press hits nothing.
    private static void Opens(Tab tab)
    {
        tab.Size(Narrow, Tall);
        tab.Set(open: false);
        var row = tab.Strips.Children.Single();
        var button = tab.SelectorButton;
        var at = tab.Center(button);
        var surfacePresses = 0;
        void Count(object? sender, PointerPressedEventArgs e) => surfacePresses++;
        tab.Surface.AddHandler(InputElement.PointerPressedEvent, Count, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: false);
        tab.Window.MouseMove(at);
        tab.Window.MouseDown(at, MouseButton.Left);
        // A change of the companions while the button is down does not take the press away.
        tab.Set(open: false);
        tab.Window.MouseUp(at, MouseButton.Left);
        tab.Window.UpdateLayout();
        Require(tab.Open, $"{tab}: the click opens the companion.");
        tab.Window.MouseDown(at, MouseButton.Left);
        tab.Window.MouseUp(at, MouseButton.Left);
        Settle(50);
        Require(tab.Open && surfacePresses == 0, $"{tab}: the second press of a double click does not reach what is under the pointer after the move ({surfacePresses}).");
        Require(ReferenceEquals(row, tab.Strips.Children.Single()) && ReferenceEquals(button, tab.SelectorButton) && button.IsFocused, $"{tab}: the row and its buttons are kept and the keyboard stays.");
        Stacked(tab, "opened by a click");
        // A later click there is the body's own.
        Settle(700);
        tab.Window.MouseDown(at, MouseButton.Left);
        tab.Window.MouseUp(at, MouseButton.Left);
        Require(surfacePresses == 1, $"{tab}: a new click reaches the body.");
        tab.Surface.RemoveHandler(InputElement.PointerPressedEvent, Count);

        // From the keyboard, then back by the row's ×.
        tab.Set(open: false);
        tab.SelectorButton.Focus(NavigationMethod.Tab);
        tab.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        tab.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        Settle(50);
        Require(tab.Open && tab.Stacked && tab.SelectorButton.IsFocused, $"{tab}: Enter opens the companion and the keyboard stays on the row.");
        tab.Window.MouseMove(tab.Center(tab.Closes().Single()));
        tab.Window.MouseDown(tab.Center(tab.Closes().Single()), MouseButton.Left);
        tab.Window.MouseUp(tab.Center(tab.Closes().Single()), MouseButton.Left);
        Settle(50);
        Require(!tab.Open && Near(tab.Box(tab.Strips).Top, 0), $"{tab}: the × in the row closes the companion and the row returns to the top.");
    }

    private static void Drags(Tab tab)
    {
        tab.Size(Narrow, Tall);
        tab.Set(open: true);
        var chips = tab.Chips is { } strip ? tab.Box(strip).Height : 0;
        var before = tab.Box(tab.Surface).Height;
        foreach (var (delta, name) in new[] { (60.0, "down"), (-2000.0, "far up"), (2000.0, "far down"), (-120.0, "back") })
        {
            var start = tab.Center(tab.Splitter);
            var end = new Point(start.X, Math.Clamp(start.Y + delta, 1, Tall - 1));
            tab.Window.MouseMove(start);
            tab.Window.MouseDown(start, MouseButton.Left);
            tab.Window.MouseMove(end);
            tab.Window.MouseUp(end, MouseButton.Left);
            Settle(50);
            Stacked(tab, "splitter " + name);
            var surface = tab.Box(tab.Surface).Height;
            var content = tab.Box(tab.Content).Height;
            Require(Near(tab.Box(tab.Strips).Height, CompanionStrip.Height) && (tab.Chips is null || Near(tab.Box(tab.Chips).Height, chips)), $"{tab}: the rows keep their height, splitter {name}.");
            if (name == "down") Require(Near(surface, before + 60, 1), $"{tab}: the terminal takes what the splitter gives: {before} to {surface}.");
            if (name == "far up") Require(Near(surface, Tall * (1 - TerminalView.CompanionStackMaxShare), 1), $"{tab}: the surface itself keeps its minimum: {surface}.");
            if (name == "far down") Require(Near(content, TerminalView.StackedCompanionMinHeight, 1), $"{tab}: the pane's content itself keeps its minimum: {content}.");
        }
    }

    // Across the limit and back: one new size for the surface each way, in one layout, with the row and the keyboard kept.
    private static void Crosses(Tab tab)
    {
        tab.Size(Wide, Tall);
        tab.Set(open: true);
        var row = tab.Strips.Children.Single();
        tab.SelectorButton.Focus(NavigationMethod.Tab);
        foreach (var width in new[] { TerminalView.CompanionStackBelow - 1, TerminalView.CompanionStackBelow, Narrow, Wide, Narrow })
        {
            tab.Sizes.Clear();
            tab.Frame.Width = width;
            tab.Window.UpdateLayout();
            Require(tab.Sizes.Count <= 1, $"{tab}: at {width} the surface gets one size, not {string.Join(" then ", tab.Sizes)}.");
            if (width < TerminalView.CompanionStackBelow) Stacked(tab, "crossed to " + width);
            else Require(!tab.Stacked && Near(tab.Box(tab.Strips).Top, 0) && Near(tab.Box(tab.Pane).Bottom, Tall), $"{tab}: at {width} the companion is beside: {tab.Describe()}.");
            Settle(50);
            Require(tab.Sizes.Count <= 1, $"{tab}: nothing resizes the surface after the layout at {width}: {string.Join(" then ", tab.Sizes)}.");
            Require(ReferenceEquals(row, tab.Strips.Children.Single()) && tab.SelectorButton.IsFocused && tab.Closes().Length == 1, $"{tab}: at {width} the row, the keyboard and the one × are kept.");
        }
    }

    // The chips and their gear wrap differently at each width: their height is final in the layout that takes the width.
    private static void Wraps(Tab tab)
    {
        tab.Size(Wide, Tall);
        tab.Set(open: true);
        foreach (var width in Enumerable.Range(0, 24).SelectMany(step => new[] { 300.0 + step * 12, 600.0 + step * 12 }))
        {
            tab.Sizes.Clear();
            tab.Frame.Width = width;
            Settle(20);
            Require(tab.Sizes.Count == 1, $"{tab}: at {width} the surface gets one size: {string.Join(" then ", tab.Sizes)}.");
        }
    }

    // A content with a header of its own draws the ×; it may gain or lose that header while it shows.
    private static void OneClose(Tab tab)
    {
        foreach (var width in new[] { Wide, Narrow })
        {
            tab.Size(width, Tall);
            tab.Set(open: true);
            CompanionChrome.SetOwnsClose(tab.Content, true);
            Settle(50);
            Require(tab.Closes().Length == 0 && Near(tab.Box(tab.Content).Top, tab.Box(tab.Strips).Bottom), $"{tab}: at {width} a content that draws its own × leaves none to the frame and no row for it.");
            CompanionChrome.SetOwnsClose(tab.Content, false);
            Settle(50);
            Require(tab.Closes().Length == 1, $"{tab}: at {width} the frame's × returns with the content's header gone.");
        }
        Stacked(tab, "after the content's header went");
    }

    // Too short for every minimum: nothing is pushed out of the tab, the pane gives way first.
    private static void Short(Tab tab)
    {
        tab.Size(Narrow, 330);
        tab.Set(open: true);
        Stacked(tab, "short");
        Require(tab.Box(tab.Content).Height < TerminalView.StackedCompanionMinHeight + 1 || tab.Chips is null, $"{tab}: in a short tab the pane gives way first: {tab.Describe()}.");
        tab.Size(Narrow, Tall);
    }

    // The "+N" menu from the row's place in the middle of the tab, and with the row near the window's bottom.
    private static void OverflowMenu()
    {
        using var tab = new Tab(chat: false, items: 9);
        tab.Size(Narrow, Tall);
        tab.Set(open: true);
        foreach (var low in new[] { false, true })
        {
            if (low)
            {
                var start = tab.Center(tab.Splitter);
                tab.Window.MouseMove(start);
                tab.Window.MouseDown(start, MouseButton.Left);
                tab.Window.MouseMove(new Point(start.X, Tall - 1));
                tab.Window.MouseUp(new Point(start.X, Tall - 1), MouseButton.Left);
                Settle(50);
            }
            var more = tab.Strips.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == Tab.Selector + "Items");
            var at = tab.Center(more);
            tab.Window.MouseMove(at);
            tab.Window.MouseDown(at, MouseButton.Left);
            tab.Window.MouseUp(at, MouseButton.Left);
            var menu = (MenuFlyout)more.Tag!;
            Until(() => menu.IsOpen && menu.Items.OfType<MenuItem>().First().Bounds.Width > 0);
            Settle(300);
            var frame = menu.Items.OfType<MenuItem>().First().GetVisualAncestors().OfType<OverlayPopupHost>().First();
            var box = tab.Box(frame);
            var button = tab.Box(more);
            Require(box.Left >= 0 && box.Right <= Narrow + 0.5 && box.Top >= 0 && box.Bottom <= Tall + 0.5 && (Near(box.Top, button.Bottom, 8) || Near(box.Bottom, button.Top, 8)),
                $"The +N menu opens at its chip inside the window: menu {box}, chip {button}, low {low}.");
            // The companions change while the menu is open: the row is updated in place, so the menu stays.
            tab.Set(open: true);
            Require(menu.IsOpen, "An update of the row leaves its menu open.");
            menu.Hide();
            Settle(50);
        }
    }

    // A terminal scrolled into its history shows the same lines after the limit was crossed both ways.
    private static void ScrollStays()
    {
        GhosttySkiaView surface;
        try { surface = new GhosttySkiaView { Typeface = EditorChecks.Font, FontSize = 14, ResizeQuiet = TimeSpan.FromMilliseconds(50) }; }
        catch (DllNotFoundException) { Console.WriteLine("SKIP companion layout scroll position: libghostty-vt is unavailable on this platform."); return; }
        using (surface)
        using (var tab = new Tab(chat: false, items: 1, surface))
        {
            var resizes = new List<TerminalSize>();
            tab.Size(Wide, Tall);
            tab.Set(open: true);
            surface.Write(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 400).Select(line => $"line-{line:000}\r\n"))));
            Settle();
            var at = tab.Center(surface);
            tab.Window.MouseMove(at);
            for (var turn = 0; turn < 20; turn++) tab.Window.MouseWheel(at, new Vector(0, 3));
            Settle();
            Require(!surface.IsAtBottom, "The wheel scrolls the terminal into its history.");
            var top = Top();
            surface.GridResized += (_, size) => resizes.Add(size);
            foreach (var width in new[] { Narrow, Wide })
            {
                resizes.Clear();
                tab.Frame.Width = width;
                Settle(400);
                Require(resizes.Count == 1, $"At {width} the process is told one size: {string.Join(", ", resizes)}.");
                Require(!surface.IsAtBottom && Top() == top, $"At {width} the terminal still starts at {top}: {Top()}.");
            }

            string Top() => surface.ReadViewport(false).Split('\n').First(line => line.Contains("line-", StringComparison.Ordinal)).Trim();
        }
    }

    private static void Renders()
    {
        var original = Ui.Theme;
        var variant = Application.Current!.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                Application.Current.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                foreach (var chat in new[] { false, true })
                    foreach (var items in new[] { 1, 4 })
                    {
                        using var tab = new Tab(chat, items);
                        foreach (var (width, open) in new[] { (Narrow, true), (Narrow, false), (Wide, true) })
                        {
                            tab.Size(width, 700);
                            tab.Set(open);
                            Settle();
                            using var frame = tab.Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
                            frame.Save(CheckRoot.Artifact("companion-layout", $"{(chat ? "chat" : "terminal")}-{items}-{(width == Wide ? "wide" : "narrow")}-{(open ? "open" : "closed")}-{theme}.png"), PngBitmapEncoderOptions.Default);
                        }
                    }
            }
        }
        finally
        {
            Ui.Apply(original);
            Application.Current.RequestedThemeVariant = variant;
            Settle();
        }
    }

    private static bool Near(double a, double b, double by = 0.6) => Math.Abs(a - b) <= by;

    /// <summary>A terminal or chat tab with a companion, driven as the workbench drives it: every change updates the row and sets the pane.</summary>
    private sealed class Tab : IDisposable
    {
        internal const string Selector = "CheckSelector";
        private readonly TerminalView? terminal;
        private readonly CompanionDocument? document;
        private readonly int items;
        private int current;

        internal Tab(bool chat, int items, Control? surface = null)
        {
            this.items = items;
            Control view;
            if (chat)
            {
                Surface = ClaudeChatUiChecks.PlainChat();
                view = document = new CompanionDocument("claude-code", new CompanionHost("ws", "chat-1"), Surface);
                Strips = document.Strips;
            }
            else
            {
                var backend = new Backend(surface ?? new Border { Background = Ui.Terminal, Focusable = true });
                view = terminal = new TerminalView(_ => backend, new("/tmp", "layout-probe", "", "layout-client"));
                Strips = terminal.CompanionStrips;
                Surface = terminal.GetLogicalDescendants().OfType<ContentControl>().Single(control => control.Name == "TerminalBody");
                Chips = terminal.GetLogicalDescendants().OfType<Border>().Single(control => control.Name == "TerminalAccessoriesStrip");
                var agent = new WrapPanel { Margin = new Thickness(8, 0) };
                agent.SetValue(TerminalChips.KindsProperty, TerminalFacts.Kinds("cwd", "model", "effort", "ide", "attach"));
                foreach (var (id, label) in new[] { ("cwd", "~/projects/software-factory"), ("model", "opus-5-6"), ("effort", "medium effort"), ("ide", "IDE context on"), ("attach", "attach file") })
                {
                    var chip = TerminalChips.Tag(TerminalFacts.FactChip(id, label, label), id);
                    chip.Margin = Plugins.UI.Kit.Chips.Gap;
                    agent.Children.Add(chip);
                }
                terminal.Accessories.Children.Add(new ContentControl { Content = agent });
                terminal.ShowChips([]);
            }
            Frame.Child = view;
            Surface.SizeChanged += (_, e) => Sizes.Add(e.NewSize);
            Window = new Window { Width = Wide, Height = Tall, Content = Frame, Background = Ui.Surface, FontFamily = Ui.InterfaceFont };
            Window.Show();
            Settle();
        }

        internal Window Window { get; }
        /// <summary>The tab's own box. Its width changes in one layout, where a headless window first measures and later takes a new size.</summary>
        internal Border Frame { get; } = new() { Width = Wide, Height = Tall, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        internal Control Surface { get; }
        internal Control? Chips { get; }
        internal StackPanel Strips { get; }
        internal List<Size> Sizes { get; } = [];
        internal bool Open { get; private set; }
        internal bool Stacked => terminal?.CompanionStacked ?? document!.Stacked;
        internal Border Content { get; } = new() { Name = "CheckContent", Child = new TextBlock { Text = "The companion’s own content", Margin = new Thickness(16) } };
        internal Control Pane => terminal?.Companion ?? document!.Companion!;
        internal Control Splitter => Window.GetLogicalDescendants().OfType<GridSplitter>().Single(control => control.Name is "TerminalCompanionStackSplitter" or "DocumentCompanionStackSplitter");
        internal Button SelectorButton => Strips.GetLogicalDescendants().OfType<Button>().First();
        internal double LowestOfBody => Chips is null ? Box(Surface).Bottom : Box(Chips).Bottom;

        internal void Size(double width, double height)
        {
            Window.Width = Frame.Width = width;
            Window.Height = Frame.Height = height;
            Settle(50);
        }

        internal void Set(bool open)
        {
            Fill(open);
            Settle(50);
        }

        private void Fill(bool open)
        {
            Open = open;
            Action toggle = () => Fill(!Open);
            var old = Strips.Children.FirstOrDefault();
            var entries = Enumerable.Range(0, items).Select(index => new CompanionStrip.Entry("item" + index, () => Ui.Icon("layout", Ui.Muted, 14), index == 0 ? "Blueprint" : "teammate " + index,
                index == 1 ? CompanionItemStatus.Running : CompanionItemStatus.None, open && index == current, () => { current = index; Fill(true); })).ToArray();
            Control row = items == 1
                ? CompanionStrip.Update(old, "CheckStrip", Ui.Icon("layout", Ui.Muted, 14), "Blueprint", "item", ["one", "two"], open, toggle)
                : CompanionStrip.UpdateSelector(old, Selector, entries, open ? toggle : null);
            if (row != old)
            {
                Strips.Children.Clear();
                Strips.Children.Add(row);
            }
            if (!open) Show(null);
            else if ((terminal?.Companion ?? document?.Companion) is null)
            {
                if (Content.Parent is ContentControl holder) holder.Content = null;
                Show(new CompanionPane(Content, () => Fill(false)));
            }

            void Show(Control? pane)
            {
                if (terminal is not null) terminal.Companion = pane;
                else document!.Companion = pane;
            }
        }

        internal Button[] Closes() => [.. Window.GetVisualDescendants().OfType<Button>().Where(button => button.Name is "CompanionClose" or "CompanionSelectorClose" && button.IsEffectivelyVisible)];
        internal Rect Box(Control control) => new(control.TranslatePoint(default, Window)!.Value, control.Bounds.Size);
        internal Control Named(string name) => Window.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == name);
        internal Point Center(Control control) => Box(control).Center;
        internal string Describe() => $"surface {Box(Surface)}, chips {(Chips is null ? "none" : Box(Chips).ToString())}, splitter {Box(Splitter)}, selector {Box(Strips)}, content {(Open ? Box(Content).ToString() : "closed")}, window {Window.Bounds.Size}";
        public override string ToString() => $"{(terminal is null ? "chat" : "terminal")} with {items} item(s)";

        public void Dispose()
        {
            Window.Close();
            terminal?.Dispose();
        }
    }

    private sealed class Backend(Control view) : ITerminalBackend
    {
        public Control View { get; } = view;
        public bool Watching => false;
        public bool Yielded => false;
        public Task Started => Task.CompletedTask;
        public Task<int> Exited { get; } = new TaskCompletionSource<int>().Task;
        public Task Detached { get; } = new TaskCompletionSource().Task;
        public ValueTask<bool> IsBusyAsync() => ValueTask.FromResult(false);
        public ValueTask CloseAsync() => ValueTask.CompletedTask;
        public void FocusTerminal() => View.Focus();
        public void Write(string data) { }
        public string ReadScreen() => "";
        public void SetAgentNewline(bool enabled) { }
        public void Dispose() { }
    }
}