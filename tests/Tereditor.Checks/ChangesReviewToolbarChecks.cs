using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>The changes review's toolbar and file outline: layout at every width, navigation in a large virtualized review, and renders.</summary>
internal static class ChangesReviewToolbarChecks
{
    // A review whose files differ widely in size, so estimated and real card heights disagree; some start collapsed.
    internal static GitChange[] ManyFiles(int count) => [.. Enumerable.Range(0, count).Select(index =>
    {
        var folder = (index % 4) switch { 0 => "src/Tereditor.UI/", 1 => "src/Tereditor.Host.Core/Workspaces/", 2 => "docs/", _ => "" };
        var name = (index % 9) switch { 3 => $"generated-{index}.lock", 5 => $"Notes{index}.md", _ => $"File{index:000}.cs" };
        var (added, removed) = index % 50 == 17 ? (500, 20) : (index % 7) switch { 0 => (40, 3), 1 => (1, 0), 2 => (2, 12), 3 => (6, 6), 4 => (120, 80), 5 => (2, 1), _ => (9, 0) };
        return (index % 11) switch
        {
            2 => new GitChange(folder + name, "A", " ", null, added + removed, 0),
            6 => new GitChange(folder + name, " ", "D", null, 0, added + removed),
            8 => new GitChange(folder + name, "?", "?", null, added, 0),
            9 => new GitChange(folder + name, "R", " ", folder + "Old" + name, added, removed),
            _ => new GitChange(folder + name, " ", "M", null, added, removed)
        };
    })];

    internal static string Patch(GitChange file)
    {
        var lines = new List<string> { $"@@ -1,{file.Removed + 2} +1,{file.Added + 2} @@", " // " + file.Path };
        lines.AddRange(Enumerable.Range(1, file.Removed).Select(line => $"-    var before{line} = Compute({line});"));
        lines.AddRange(Enumerable.Range(1, file.Added).Select(line => $"+    var after{line} = Compute({line}) + {line};"));
        lines.Add(" }");
        return string.Join('\n', lines) + "\n";
    }

    internal static ChangesReviewPane Pane(GitChange[] files, ChangesReviewState state, Func<bool> single, Action<bool> setSingle,
        Func<bool>? outlineOpen = null, Action<bool>? setOutlineOpen = null, Func<bool>? outlineTreeChoice = null, Action<bool>? setOutlineTreeChoice = null)
    {
        var wrap = false;
        ChangesReviewPane? pane = null;
        pane = new("Changes · 21fdc9b", state, true,
            _ => Task.FromResult(new GitSnapshot(true, "main", files, [], [])),
            (file, natural, triage, _) => Task.FromResult(new DiffView(Patch(file), file.Path, 800, naturalHeight: natural, embedded: true, triage: triage, softWrap: wrap)),
            _ => { }, () => { }, () => { }, () => true, single, setSingle, () => wrap, value => { wrap = value; pane?.SetSoftWrap(value); },
            outlineOpen, setOutlineOpen, outlineTreeChoice, setOutlineTreeChoice);
        return pane;
    }

    private static T Named<T>(Control scope, string name) where T : Control =>
        scope.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Click(Window window, Control control)
    {
        Until(() => control.IsEffectivelyVisible && control.Bounds.Width > 0);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left);
        Settle(100);
    }

    private static void Key(Window window, Avalonia.Input.Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, null);
        window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        Settle(100);
    }

    /// <summary>The toolbar is one aligned row at every width; groups move to the More menu in a fixed order, the same way both ways.</summary>
    private static double Luminance(Avalonia.Media.Color color)
    {
        static double Linear(byte channel) { var value = channel / 255.0; return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4); }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }

    private static double Contrast(Avalonia.Media.Color a, Avalonia.Media.Color b)
    {
        var (light, dark) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (light + .05) / (dark + .05);
    }

    /// <summary>
    /// Each toolbar checkbox's drawn box (the template's NormalRectangle), not just the control: it lies wholly inside the
    /// row, its center is on the label's and the row's center line, and every one of its four edges shows in the rendered
    /// frame with at least 3:1 contrast against the toolbar, checked and unchecked, in dark and light.
    /// </summary>
    internal static void CheckBoxIndicators()
    {
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Themes.Resolve(theme));
                var files = ManyFiles(4);
                var state = new ChangesReviewState { ActivePath = files[0].Path };
                using var pane = Pane(files, state, () => false, _ => { });
                var window = new Window { Width = 1400, Height = 400, Content = pane, Background = Ui.Surface };
                window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                window.Show();
                try
                {
                    Until(() => pane.DiffFor(files[0].Path)?.Bounds.Height > 0 && pane.OverflowLevel == "None" && Named<Button>(pane, "ReviewWrap").IsEffectivelyVisible);
                    foreach (var on in new[] { false, true })
                    {
                        foreach (var name in new[] { "ReviewWhitespace", "ReviewWrap" })
                            if (((CheckBox)Named<Button>(pane, name)).IsChecked != on) Click(window, Named<Button>(pane, name));
                        var card = pane.GetLogicalDescendants().OfType<CheckBox>().First(check => check.Name == "ReviewViewed" && check.IsEffectivelyVisible);
                        if (card.IsChecked != on) Click(window, card);
                        // The pointer rests away from the boxes, so their resting colors are what is measured.
                        window.MouseMove(new Point(700, 380));
                        Settle(200);
                        window.UpdateLayout();
                        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame.");
                        var size = frame.PixelSize;
                        var pixels = new byte[size.Width * size.Height * 4];
                        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(pixels.Length);
                        try
                        {
                            frame.CopyPixels(new PixelRect(size), buffer, pixels.Length, size.Width * 4);
                            System.Runtime.InteropServices.Marshal.Copy(buffer, pixels, 0, pixels.Length);
                        }
                        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
                        var scale = size.Width / window.Bounds.Width;
                        Avalonia.Media.Color Pixel(double x, double y)
                        {
                            var (px, py) = ((int)Math.Floor(x * scale), (int)Math.Floor(y * scale));
                            var at = (py * size.Width + px) * 4;
                            return frame.Format == Avalonia.Platform.PixelFormat.Bgra8888 ? Avalonia.Media.Color.FromRgb(pixels[at + 2], pixels[at + 1], pixels[at]) : Avalonia.Media.Color.FromRgb(pixels[at], pixels[at + 1], pixels[at + 2]);
                        }
                        var toolbar = Named<Grid>(pane, "ReviewToolbar");
                        var row = toolbar.TranslatePoint(default, window)!.Value.Y + toolbar.Bounds.Height / 2;
                        // The toolbar's options, and a file card's Viewed box for comparison (it sits on the card header's center line).
                        foreach (var name in new[] { "ReviewWhitespace", "ReviewWrap", "ReviewViewed" })
                        {
                            var box = name == "ReviewViewed" ? pane.GetLogicalDescendants().OfType<CheckBox>().First(check => check.Name == name && check.IsEffectivelyVisible)
                                : (CheckBox)Named<Button>(pane, name);
                            if (name == "ReviewViewed") row = box.TranslatePoint(default, window)!.Value.Y + box.Bounds.Height / 2;
                            var indicator = box.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "NormalRectangle");
                            var label = box.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text is { Length: > 0 });
                            var drawn = new Rect(indicator.TranslatePoint(default, window)!.Value, indicator.Bounds.Size);
                            var text = new Rect(label.TranslatePoint(default, window)!.Value, label.Bounds.Size);
                            var control = new Rect(box.TranslatePoint(default, window)!.Value, box.Bounds.Size);
                            var where = $"{theme}, {(on ? "checked" : "unchecked")} {name}";
                            Require(control.Contains(drawn), $"{where}: the drawn box {drawn} must lie inside its control {control}, or the row clips it.");
                            Require(Math.Abs(drawn.Center.Y - text.Center.Y) <= 1 && Math.Abs(drawn.Center.Y - row) <= 1,
                                $"{where}: the box center ({drawn.Center.Y:0.#}) must share the label's ({text.Center.Y:0.#}) and the row's ({row:0.#}) center line.");
                            // Sample the middle of each edge (away from the rounded corners) against the toolbar just outside it.
                            var background = Pixel(drawn.X - 4, drawn.Center.Y);
                            foreach (var (edge, x, y) in new[] { ("top", drawn.Center.X, drawn.Top + .5), ("bottom", drawn.Center.X, drawn.Bottom - .5),
                                ("left", drawn.Left + .5, drawn.Center.Y), ("right", drawn.Right - .5, drawn.Center.Y) })
                            {
                                var contrast = Contrast(Pixel(x, y), background);
                                Require(contrast >= 3, $"{where}: the box's {edge} edge must show against the toolbar (contrast {contrast:0.00}:1 between {Pixel(x, y)} and {background}, needs 3:1).");
                            }
                        }
                    }
                }
                finally { window.Close(); }
            }
        }
        finally { Ui.Apply(original); }
        Console.WriteLine("PASS review checkboxes (toolbar options and a card's Viewed): whole drawn boxes on the row's center line, every edge at 3:1 or more, checked and unchecked, dark and light");
    }

    internal static void Toolbar()
    {
        var files = ManyFiles(4);
        var single = false;
        var state = new ChangesReviewState { ActivePath = files[0].Path };
        using var pane = Pane(files, state, () => single, value => single = value);
        var window = new Window { Width = 1400, Height = 500, Content = pane };
        window.Show();
        try
        {
            Until(() => pane.DiffFor(files[0].Path)?.Bounds.Height > 0 && pane.SourceControlsAvailable);
            var toolbar = Named<Grid>(pane, "ReviewToolbar");
            Control[] Shown() => [.. toolbar.GetLogicalDescendants().OfType<Control>()
                .Where(control => control is Button or TextBlock && control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.FindLogicalAncestorOfType<Button>() is null)];
            Until(() => pane.OverflowLevel == "None" && Named<Button>(pane, "ReviewWrap").IsEffectivelyVisible);
            Require(!Named<Button>(pane, "ReviewMore").IsVisible, "A wide review keeps every control in the row and has no More menu.");
            foreach (var name in new[] { "ReviewOutlineToggle", "ReviewStacked", "ReviewSingle", "ReviewSplit", "ReviewInline", "ReviewWhitespace", "ReviewWrap", "ReviewCollapse", "ReviewExpand" })
                Require(Named<Button>(pane, name).IsEffectivelyVisible, name + " must be in a wide toolbar.");
            Require(Named<Button>(pane, "ReviewWhitespace") is CheckBox && Named<Button>(pane, "ReviewWrap") is CheckBox,
                "On/off options must show their state as checkboxes.");
            var stacked = Named<Button>(pane, "ReviewStacked");
            var one = Named<Button>(pane, "ReviewSingle");
            Require(Math.Abs(stacked.Bounds.Height - one.Bounds.Height) < .5 &&
                Math.Abs(stacked.TranslatePoint(default, toolbar)!.Value.Y - one.TranslatePoint(default, toolbar)!.Value.Y) < .5,
                "A selected segment and its alternative must have the same height and top.");
            foreach (var button in toolbar.GetLogicalDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible))
                Require(!string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(button)) || button.Content is string,
                    $"{button.Name} must have an accessible name.");
            foreach (var name in new[] { "ReviewOutlineToggle", "ReviewCollapse", "ReviewExpand", "ReviewPrevious", "ReviewNext", "ReviewMore", "ReviewWhitespace", "ReviewWrap" })
                Require(ToolTip.GetTip(Named<Button>(pane, name)) is string { Length: > 0 }, name + " must have a tooltip.");
            Require(ToolTip.GetTip(Named<Button>(pane, "ReviewCollapse")) != ToolTip.GetTip(Named<Button>(pane, "ReviewWhitespace")),
                "Collapse all and Hide whitespace must be distinct controls.");

            // Sweep the width down and back up: the level only grows as the row narrows, matches at each width both ways,
            // and every shown control stays inside the row on one vertical center without overlapping its neighbor.
            var widths = Enumerable.Range(0, 26).Select(step => 1400 - step * 40).ToArray();
            var down = new Dictionary<int, string>();
            var order = new[] { "None", "Options", "Counts", "DiffLayout", "ReviewLayout" };
            var last = 0;
            foreach (var width in widths.Concat(widths.Reverse()))
            {
                window.Width = width;
                Until(() => Math.Abs(pane.Bounds.Width - width) < .5 && !pane.OverflowPending);
                window.UpdateLayout();
                var level = pane.OverflowLevel;
                if (!down.TryAdd(width, level)) Require(down[width] == level, $"At {width}px the toolbar must choose {down[width]} both ways, not {level}.");
                else { Require(Array.IndexOf(order, level) >= last, $"Narrowing to {width}px must not bring back a group ({level})."); last = Array.IndexOf(order, level); }
                var shown = Shown();
                var center = Named<Grid>(pane, "ReviewToolbar").Bounds.Height / 2;
                var boxes = shown.Select(control => (control, box: new Rect(control.TranslatePoint(default, toolbar)!.Value, control.Bounds.Size))).OrderBy(entry => entry.box.X).ToArray();
                foreach (var (control, box) in boxes)
                {
                    Require(Math.Abs(box.Center.Y - center) <= 1.5, $"At {width}px {control.Name ?? control.GetType().Name} sits off the row's center ({box.Center.Y:0.#} vs {center:0.#}).");
                    Require(box.Right <= toolbar.Bounds.Width + .5, $"At {width}px {control.Name ?? control.GetType().Name} runs past the row's end.");
                }
                foreach (var (left, right) in boxes.Zip(boxes.Skip(1)))
                    if (left.control.FindLogicalAncestorOfType<StackPanel>() != right.control.FindLogicalAncestorOfType<StackPanel>() || left.control is not TextBlock)
                        Require(left.box.Right <= right.box.X + .5, $"At {width}px {left.control.Name} overlaps {right.control.Name}.");
                Require(Named<Button>(pane, "ReviewMore").IsVisible == (level != "None"), $"At {width}px More must show exactly when something moved into it.");
                Require(Named<Button>(pane, "ReviewNext").IsVisible == false && Named<Button>(pane, "ReviewCollapse").IsEffectivelyVisible,
                    "Stacked mode keeps Collapse all and Expand all in the row at every width.");
            }
            Require(down[1400] == "None" && down[400] == "ReviewLayout", $"The row must hold everything at 1400px and move the layout choice at 400px ({down[1400]}, {down[400]}).");

            // What leaves the row is in the More menu and works from there.
            window.Width = 520; Settle();
            Require(pane.OverflowLevel is "Counts" or "DiffLayout" or "Options", "At 520px the options must have moved to the More menu: " + pane.OverflowLevel);
            Click(window, Named<Button>(pane, "ReviewMore"));
            var menu = Named<Button>(pane, "ReviewMore").ContextMenu!;
            Until(() => menu.IsOpen);
            var whitespace = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Hide whitespace"));
            Require(whitespace.IsChecked == false && menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Wrap lines")),
                "The More menu must offer the options that left the row, with their state.");
            whitespace.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Until(() => state.IgnoreWhitespace);
            window.Width = 1400; Settle();
            Require(((CheckBox)Named<Button>(pane, "ReviewWhitespace")).IsChecked == true, "The row's checkbox must show an option turned on from the menu.");

            // One file mode swaps Collapse/Expand for Previous/Next in the same place.
            Click(window, one);
            Until(() => single && Named<Button>(pane, "ReviewNext").IsEffectivelyVisible && !Named<Button>(pane, "ReviewCollapse").IsVisible);
            Require(((ToggleButton)one).IsChecked == true && ((ToggleButton)stacked).IsChecked == false, "The layout segments must show One file selected.");
            Console.WriteLine("PASS review toolbar: one aligned row, segments of equal size, checkbox options, named actions, width sweep both ways and the More menu");
        }
        finally { window.Close(); }
    }

    private static Border Frame(ChangesReviewPane pane, string path) =>
        pane.GetLogicalDescendants().OfType<Border>().Single(frame => frame.Name == "ReviewSection" && Equals(frame.Tag, path));

    /// <summary>The outline lists every file, jumps to cards the virtualized review has not realized, follows scrolling and works from the keyboard.</summary>
    /// <summary>The file tree's splitter: drag, keyboard, limits, double-click reset, host-state round trip, both modes, narrow and hidden.</summary>
    internal static void OutlineResize()
    {
        var files = ManyFiles(40);
        var single = false;
        var directory = Path.Combine(CheckRoot.Create("outline-resize"), "state");
        Directory.CreateDirectory(directory);
        var store = new HostStateStore(directory);
        var open = true;
        var changes = 0;
        ChangesReviewPane pane = null!;
        pane = new ChangesReviewPane("Changes", new ChangesReviewState { ActivePath = files[0].Path }, true,
            _ => Task.FromResult(new GitSnapshot(true, "main", files, [], [])),
            (file, natural, triage, _) => Task.FromResult(new DiffView(Patch(file), file.Path, 800, naturalHeight: natural, embedded: true, triage: triage)),
            _ => { }, () => { }, () => { }, () => true, () => single, value => single = value, null, null,
            () => open, value => open = value, null, null,
            () => store.Current.Settings.ChangesOutlineWidth,
            value => { changes++; StateWrites.Wait(() => store.ChangeAsync([HostStateChange.Setting("changes-outline-width", value.ToString(System.Globalization.CultureInfo.InvariantCulture))])); pane.UpdateOutlineWidth(); });
        var window = new Window { Width = 1200, Height = 700, Content = pane };
        window.Show();
        try
        {
            var splitter = pane.OutlineSplitter;
            var outline = Named<Border>(pane, "ReviewOutline");
            Until(() => outline.IsEffectivelyVisible && splitter.IsEffectivelyVisible && pane.OutlineReviewWidth > 0);
            Require(splitter.Cursor is { } && splitter.Bounds.Width >= 4 && splitter.ResizeDirection == GridResizeDirection.Columns, "The file tree has a visible splitter with a resize cursor.");
            Require(Math.Abs(pane.OutlineActualWidth - ChangesReviewPane.OutlineDefaultWidth) < 1, "The file tree starts at its default width.");
            var tree = ChangesReviewPane.OutlineDefaultWidth;

            void Drag(double dx)
            {
                var start = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, 100), window)!.Value;
                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(start + new Vector(dx / 2, 0));
                window.MouseMove(start + new Vector(dx, 0));
                window.MouseUp(start + new Vector(dx, 0), MouseButton.Left);
                Settle(150);
            }
            Drag(100);
            Require(Math.Abs(pane.OutlineActualWidth - (tree + 100)) < 3 && store.Current.Settings.ChangesOutlineWidth == (int)Math.Round(pane.OutlineActualWidth),
                $"Dragging the splitter widens the tree and stores the width in host state (tree {pane.OutlineActualWidth}, stored {store.Current.Settings.ChangesOutlineWidth}).");
            Drag(-2000);
            Require(Math.Abs(pane.OutlineActualWidth - ChangesReviewPane.OutlineMinimumWidth) < 1 && pane.OutlineActualWidth > 0, "The tree never narrows below its minimum.");
            Drag(5000);
            var maximum = ChangesReviewPane.OutlineMaximumWidth(pane.Bounds.Width);
            Require(Math.Abs(pane.OutlineActualWidth - maximum) < 2 && pane.OutlineReviewWidth >= ChangesReviewPane.OutlineReviewMinimum - 1,
                $"The review keeps its minimum width when the tree grows (tree {pane.OutlineActualWidth}, review {pane.OutlineReviewWidth}).");
            Drag(-(pane.OutlineActualWidth - 300));

            var width = pane.OutlineActualWidth;
            splitter.Focus(NavigationMethod.Tab);
            Settle(100);
            Key(window, Avalonia.Input.Key.Right);
            Require(pane.OutlineActualWidth > width + 1 && store.Current.Settings.ChangesOutlineWidth == (int)Math.Round(pane.OutlineActualWidth), "Right widens the tree from the keyboard and stores it.");
            var keyed = pane.OutlineActualWidth;
            Key(window, Avalonia.Input.Key.Left); Key(window, Avalonia.Input.Key.Left);
            Require(pane.OutlineActualWidth < keyed - 1, "Left narrows the tree from the keyboard.");

            // The width is the user's, in host state: a second host over the same directory and a new pane restore it.
            var stored = store.Current.Settings.ChangesOutlineWidth;
            Require(new HostStateStore(directory).Current.Settings.ChangesOutlineWidth == stored && stored > 0, "The width persists in the host's state file.");

            single = true; pane.UpdateMode(); Settle(200);
            Require(Math.Abs(pane.OutlineActualWidth - stored) < 2, "One file mode keeps the tree's width.");
            Drag(40);
            Require(store.Current.Settings.ChangesOutlineWidth == (int)Math.Round(pane.OutlineActualWidth) && pane.OutlineActualWidth > stored + 30, "The splitter also resizes in One file mode.");
            single = false; pane.UpdateMode(); Settle(200);

            var before = changes;
            // Headless pointer input counts every press as a first click, so the second press of a double click is raised with its count.
            var point = splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, 100), window)!.Value;
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var properties = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            splitter.RaiseEvent(new PointerPressedEventArgs(splitter, pointer, window, point, (ulong)Environment.TickCount64, properties, KeyModifiers.None, 2));
            Settle(200);
            Require(Math.Abs(pane.OutlineActualWidth - ChangesReviewPane.OutlineDefaultWidth) < 1 && store.Current.Settings.ChangesOutlineWidth == 0 && changes > before,
                $"A double click restores the default width and stores 0 (tree {pane.OutlineActualWidth}).");

            // Another window's change arrives by broadcast.
            StateWrites.Wait(() => store.ChangeAsync([HostStateChange.Setting("changes-outline-width", "420")]));
            pane.UpdateOutlineWidth(); Settle(150);
            Require(Math.Abs(pane.OutlineActualWidth - 420) < 2, "A width set elsewhere shows in this pane.");

            // Hidden and shown again.
            Click(window, Named<ToggleButton>(pane, "ReviewOutlineToggle"));
            Require(!outline.IsVisible && !splitter.IsVisible, "A hidden tree has no splitter.");
            Click(window, Named<ToggleButton>(pane, "ReviewOutlineToggle"));
            Until(() => outline.IsVisible && splitter.IsVisible);
            Require(Math.Abs(pane.OutlineActualWidth - 420) < 2, "Showing the tree again restores its width.");

            // A narrow pane gives the tree no column: the drawer has no splitter and the review keeps the whole width.
            window.Width = 600; Settle(300);
            Require(pane.OutlineNarrow && !splitter.IsVisible && pane.OutlineReviewWidth >= 590, "A narrow pane has no splitter.");
            window.Width = 760; Settle(300);
            Require(!pane.OutlineNarrow && splitter.IsVisible && pane.OutlineActualWidth <= ChangesReviewPane.OutlineMaximumWidth(pane.Bounds.Width) + 1 &&
                pane.OutlineReviewWidth >= ChangesReviewPane.OutlineReviewMinimum - 1, "A pane just wide enough clamps the stored width so the review keeps its minimum.");
            Console.WriteLine("PASS review file tree splitter: drag, keyboard, limits, reset, host state, modes, hidden and narrow");
        }
        finally { window.Close(); }
    }

    internal static void Outline()
    {
        var files = ManyFiles(300);
        var single = false;
        var preferred = true;
        var saved = new List<bool>();
        var state = new ChangesReviewState { ActivePath = files[0].Path };
        using var pane = Pane(files, state, () => single, value => single = value, () => preferred, value => { preferred = value; saved.Add(value); });
        var window = new Window { Width = 1200, Height = 700, Content = pane };
        window.Show();
        try
        {
            var list = Named<ListBox>(pane, "ReviewOutlineList");
            var outline = Named<Border>(pane, "ReviewOutline");
            Until(() => list.ItemCount == 300 && outline.IsEffectivelyVisible && pane.DiffFor(files[0].Path)?.Bounds.Height > 0);
            // Rebuilding the review (a collapsed file opening, a mode switch) makes a new scroller.
            ScrollViewer Scroll() => Named<ScrollViewer>(pane, "ReviewScroll");
            var scroll = Scroll();
            Require(outline.TranslatePoint(default, pane)!.Value.X + outline.Bounds.Width <= scroll.TranslatePoint(default, pane)!.Value.X + .5,
                "A wide review shows the outline as a column beside the files.");
            Require(list.GetLogicalDescendants().OfType<ListBoxItem>().Count() < 80, "The outline's rows must be virtualized.");
            string? Selected() => (list.SelectedItem as ReviewOutlineItem)?.Path;
            Require(Selected() == files[0].Path, "The outline must mark the file in view.");
            var first = (ReviewOutlineItem)list.Items[0]!;
            Require(first.Status == "M" && first.Added == "+40" && first.Removed == "−3" &&
                ((ReviewOutlineItem)list.Items[2]!).Status == "A" && ((ReviewOutlineItem)list.Items[6]!).Status == "D",
                "Outline rows show the file's status and its added and removed counts.");

            void Row(string path)
            {
                var item = list.Items.OfType<ReviewOutlineItem>().Single(entry => entry.Path == path);
                list.ScrollIntoView(item);
                Until(() => list.ContainerFromItem(item) is { Bounds.Height: > 0 } container && container.IsEffectivelyVisible);
                Click(window, list.ContainerFromItem(item)!);
            }
            double Top(string path) => Frame(pane, path).TranslatePoint(default, Scroll())?.Y ?? double.NaN;
            bool AtEnd() => Scroll() is var current && current.Offset.Y >= current.Extent.Height - current.Viewport.Height - 1;
            bool Placed(string path) => pane.DiffFor(path)?.Bounds.Height > 0 && (Math.Abs(Top(path)) <= 1 || AtEnd() && Top(path) >= 0);
            void Landed(string path, string what)
            {
                Until(() => Placed(path) && state.ActivePath == path && Selected() == path);
                Settle(600);
                Require(Placed(path) && state.ActivePath == path && Selected() == path,
                    $"Jumping to {what} must still show it at the top once the cards around it have loaded (top {Top(path):0.#}).");
            }
            // A file far down, never realized: estimated heights above it are wrong until the cards near it load.
            Row(files[250].Path); Landed(files[250].Path, "an unrealized file");
            Require(TopLevel.GetTopLevel(pane)!.FocusManager!.GetFocusedElement() is Visual focused && focused.FindAncestorOfType<ListBox>(includeSelf: true) == list,
                "Choosing a file in the outline keeps focus in the outline.");
            // A large file that starts collapsed opens when chosen.
            var large = files.First(file => file.Added + file.Removed > 400 && Array.IndexOf(files, file) > 60);
            Row(large.Path); Landed(large.Path, "a collapsed file");
            // The last file cannot reach the top: the review scrolls to its end and keeps the file chosen.
            Row(files[^1].Path); Landed(files[^1].Path, "the last file");
            // Back up past many unrealized cards.
            Row(files[40].Path); Landed(files[40].Path, "a file above");

            // Scrolling the review moves the outline's mark with the file in view.
            scroll = Scroll();
            var wheel = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), window)!.Value;
            for (var step = 0; step < 6; step++) { window.MouseWheel(wheel, new Vector(0, -4)); Settle(60); }
            Until(() => state.ActivePath != files[40].Path && Selected() == state.ActivePath);
            // Down from the outline continues from the row that scrolling marked, not the one last clicked.
            var marked = Array.FindIndex(files, file => file.Path == state.ActivePath);
            Key(window, Avalonia.Input.Key.Down);
            Landed(files[marked + 1].Path, "the file after the one scrolling marked");

            // Scrolling the outline itself leaves it where it was put; it does not snap back to the selected row.
            var rows = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            var listPoint = list.TranslatePoint(new Point(list.Bounds.Width / 2, list.Bounds.Height / 2), window)!.Value;
            var before = rows.Offset.Y;
            for (var step = 0; step < 4; step++) { window.MouseWheel(listPoint, new Vector(0, -3)); Settle(60); }
            Until(() => rows.Offset.Y > before + 100);
            var moved = rows.Offset.Y;
            Settle(600);
            Require(Math.Abs(rows.Offset.Y - moved) < 1 && Selected() == files[marked + 1].Path,
                "Wheeling the outline must keep its own position and leave the selection alone.");

            // Keyboard: Down in the outline shows the next file and keeps focus there; Enter moves focus to the file.
            Row(files[100].Path); Landed(files[100].Path, "a clicked file");
            Key(window, Avalonia.Input.Key.Down);
            Landed(files[101].Path, "the next file from the keyboard");
            Require(TopLevel.GetTopLevel(pane)!.FocusManager!.GetFocusedElement() is ListBoxItem { DataContext: ReviewOutlineItem { } row } && row.Path == files[101].Path,
                "Arrow keys keep focus on the outline's row.");
            Key(window, Avalonia.Input.Key.Enter);
            Until(() => TopLevel.GetTopLevel(pane)!.FocusManager!.GetFocusedElement() is Button { Name: "ReviewFile" } header && Equals(header.Tag, files[101].Path));

            // Viewed marks show in the outline.
            state.Viewed.Add(files[101].Path);
            Click(window, Named<Button>(pane, "ReviewMarkAll"));
            Until(() => list.Items.OfType<ReviewOutlineItem>().All(item => item.Viewed));

            // The toggle hides and shows the column and remembers the choice.
            Click(window, Named<Button>(pane, "ReviewOutlineToggle"));
            Until(() => !outline.IsVisible);
            Require(saved.SequenceEqual([false]) && !preferred, "Hiding the outline must be remembered.");
            Click(window, Named<Button>(pane, "ReviewOutlineToggle"));
            Until(() => outline.IsEffectivelyVisible && preferred);

            // One file mode: choosing a file shows it.
            Click(window, Named<Button>(pane, "ReviewSingle"));
            Until(() => single && pane.GetLogicalDescendants().OfType<Border>().Count(frame => frame.Name == "ReviewSection") == 1);
            Row(files[7].Path);
            Until(() => pane.GetLogicalDescendants().OfType<Border>().SingleOrDefault(frame => frame.Name == "ReviewSection")?.Tag is string shown && shown == files[7].Path
                && Selected() == files[7].Path);
            Click(window, Named<Button>(pane, "ReviewNext"));
            Until(() => Selected() == files[8].Path);

            // Narrow: the outline gives up its column and opens as a drawer over the review, without changing the remembered choice.
            window.Width = 600; Settle();
            Until(() => !outline.IsVisible);
            Click(window, Named<Button>(pane, "ReviewOutlineToggle"));
            Until(() => outline.IsEffectivelyVisible && outline.Classes.Contains("drawer"));
            Require(preferred && saved.Count == 2, "Opening the drawer must not change the remembered choice.");
            Key(window, Avalonia.Input.Key.Escape);
            Until(() => !outline.IsVisible);
            Click(window, Named<Button>(pane, "ReviewOutlineToggle"));
            Until(() => outline.IsEffectivelyVisible);
            Row(files[20].Path);
            Until(() => !outline.IsVisible && state.ActivePath == files[20].Path);
            window.Width = 1200; Settle();
            Until(() => outline.IsEffectivelyVisible && !outline.Classes.Contains("drawer"));
            Console.WriteLine("PASS review outline: 300 virtualized rows with status and counts, jumps to unrealized, collapsed and last files, follows scrolling, keyboard, remembered toggle, One file and narrow drawer");
        }
        finally { window.Close(); }

        // A review opened with the outline turned off starts without it.
        var closedState = new ChangesReviewState();
        using var closed = Pane(ManyFiles(3), closedState, () => false, _ => { }, () => false, _ => { });
        var second = new Window { Width = 1200, Height = 500, Content = closed };
        second.Show();
        try
        {
            Until(() => closed.DiffFor(ManyFiles(3)[0].Path)?.Bounds.Height > 0);
            Require(!Named<Border>(closed, "ReviewOutline").IsVisible && ((ToggleButton)Named<Button>(closed, "ReviewOutlineToggle")).IsChecked == false,
                "A review must open with the remembered closed outline.");
        }
        finally { second.Close(); }
    }

    /// <summary>Every row of the outline shows its whole counts, in List and in Tree, at any depth and width, beside the scroll bar.</summary>
    internal static void OutlineCounts()
    {
        var files = Enumerable.Range(0, 60).Select(index => new GitChange(
            string.Concat(Enumerable.Range(0, index % 7).Select(depth => $"folder-{index / 10}-{depth}-with-a-long-name/")) + $"a-file-with-a-long-name-{index}.cs",
            "M", " ", null, 12345 + index, 6789 + index)).ToArray();
        var tree = false;
        using var pane = Pane(files, new ChangesReviewState { ActivePath = files[0].Path }, () => true, _ => { }, () => true, _ => { }, () => tree, value => tree = value);
        var window = new Window { Width = 1200, Height = 500, Content = pane };
        window.Show();
        try
        {
            var outline = Named<Border>(pane, "ReviewOutline");
            Until(() => outline.IsEffectivelyVisible);
            foreach (var (mode, width, pointer) in new[] { ("List", 260.0, false), ("List", 200, true), ("Tree", 260, false), ("Tree", 200, true), ("Tree", 420, true) })
            {
                window.Width = 1200; pane.SetOutlineWidth(width);
                Click(window, Named<ToggleButton>(pane, "ReviewOutlineAs" + mode)); Settle(100);
                var rows = outline.GetVisualDescendants().OfType<ScrollViewer>().First(scroll => scroll.IsEffectivelyVisible);
                // The scroll bar widens while the pointer is over it.
                window.MouseMove(rows.TranslatePoint(new Point(pointer ? rows.Bounds.Width - 3 : 20, 60), window)!.Value); Settle(700);
                var bar = rows.GetVisualDescendants().OfType<ScrollBar>().Single(item => item.Orientation == Avalonia.Layout.Orientation.Vertical);
                var limit = bar.TranslatePoint(default, outline)!.Value.X;
                var counts = rows.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible && text.Text is ['+' or '−', _, ..]).ToArray();
                Require(counts.Length > 10, "The outline shows counts.");
                foreach (var count in counts)
                {
                    var right = count.TranslatePoint(new Point(count.TextLayout.Width, 0), outline)!.Value.X;
                    // A folder row cuts its content at its own edge.
                    if (count.FindAncestorOfType<Button>() is { } row) limit = Math.Min(limit, row.TranslatePoint(new Point(row.Bounds.Width, 0), outline)!.Value.X);
                    Require(right <= limit + .5 && count.Bounds.Width + .5 >= count.TextLayout.Width,
                        $"{mode} at {width}: the count {count.Text} is cut (ends at {right:0.#}, room to {limit:0.#}).");
                }
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS review file list: whole counts in List and Tree, at any depth and width");
    }

    /// <summary>The outline's Tree mode: folder counts, collapse, a click and the arrow keys moving the review, the remembered choice and a capped indent.</summary>
    internal static void OutlineTree()
    {
        var files = ManyFiles(40);
        var tree = false;
        var saved = new List<bool>();
        var state = new ChangesReviewState { ActivePath = files[0].Path };
        using var pane = Pane(files, state, () => false, _ => { }, () => true, _ => { }, () => tree, value => { tree = value; saved.Add(value); });
        var window = new Window { Width = 1200, Height = 700, Content = pane };
        window.Show();
        try
        {
            var list = Named<ListBox>(pane, "ReviewOutlineList");
            var view = Named<TreeView>(pane, "ReviewOutlineTree");
            var outline = Named<Border>(pane, "ReviewOutline");
            Until(() => list.IsEffectivelyVisible && pane.DiffFor(files[0].Path)?.Bounds.Height > 0);
            Require(!view.IsVisible && Named<ToggleButton>(pane, "ReviewOutlineAsList").IsChecked == true, "The outline starts as a list.");
            Click(window, Named<ToggleButton>(pane, "ReviewOutlineAsTree"));
            Until(() => view.IsEffectivelyVisible && !list.IsVisible);
            Require(saved.SequenceEqual([true]) && tree, "Choosing Tree must be remembered through the profile setting.");

            IEnumerable<TreeViewItem> Nodes() => view.GetLogicalDescendants().OfType<TreeViewItem>();
            TreeViewItem Folder(string path) => Nodes().Single(node => node.Tag is string tag && tag == path);
            TreeViewItem File(string path) => Nodes().Single(node => node.Tag is GitChange change && change.Path == path);
            // Folder counts are the totals of every file below, in the Files pane's own row.
            foreach (var folder in new[] { "docs", "src", "src/Tereditor.UI", "src/Tereditor.Host.Core/Workspaces" })
            {
                var below = files.Where(file => file.Path.StartsWith(folder + "/", StringComparison.Ordinal)).ToArray();
                var texts = Folder(folder).GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
                Require(texts.Contains("+" + below.Sum(file => file.Added)) && texts.Contains("−" + below.Sum(file => file.Removed)),
                    $"Folder {folder} must show the total +/− of its {below.Length} files: {string.Join(" ", texts)}.");
            }
            // The order is the Files pane's: folders first, then files by name.
            var order = ChangeTreeNodes.Paths(view.Items.OfType<TreeViewItem>()).ToArray();
            Require(order.Length == files.Length && order.ToHashSet().SetEquals(files.Select(file => file.Path)), "The tree lists every changed file once.");

            // Collapse and expand.
            var docs = Folder("docs");
            var docsFile = files.First(file => file.Path.StartsWith("docs/", StringComparison.Ordinal)).Path;
            docs.BringIntoView(); Settle(100);
            ((Button)docs.Header!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Until(() => !docs.IsExpanded && !File(docsFile).IsEffectivelyVisible);
            Require(state.TreeCollapsed.Contains("docs"), "A collapsed folder is remembered by the review.");
            docs.BringIntoView(); Settle(100);
            ((Button)docs.Header!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Until(() => docs.IsExpanded && File(docsFile).IsEffectivelyVisible);
            Require(!state.TreeCollapsed.Contains("docs"), "An expanded folder leaves the collapsed memory.");

            // A click scrolls the review to the file.
            double Top(string path) => Frame(pane, path).TranslatePoint(default, Named<ScrollViewer>(pane, "ReviewScroll"))?.Y ?? double.NaN;
            void Landed(string path, string what)
            {
                Until(() => state.ActivePath == path && pane.DiffFor(path)?.Bounds.Height > 0 && Math.Abs(Top(path)) <= 1);
                Settle(400);
                Require(state.ActivePath == path && Math.Abs(Top(path)) <= 1 && ReferenceEquals(view.SelectedItem, File(path)), $"{what} must scroll the review to {path}.");
            }
            var target = order[order.Length / 2];
            File(target).BringIntoView(); Settle(100);
            Click(window, (Control)File(target));
            Landed(target, "A click on a tree row");

            // Arrow keys walk the tree in its own order, through folder rows; each file reached shows in the review.
            for (var step = 0; step < 2; step++)
            {
                var current = Array.IndexOf(order, state.ActivePath);
                var expected = order[current + 1];
                for (var press = 0; press < 4 && state.ActivePath != expected; press++) Key(window, Avalonia.Input.Key.Down);
                Landed(expected, "Down in tree order");
            }
            // Up walks back the same way.
            var here = Array.IndexOf(order, state.ActivePath);
            for (var press = 0; press < 4 && state.ActivePath != order[here - 1]; press++) Key(window, Avalonia.Input.Key.Up);
            Landed(order[here - 1], "Up in tree order");
            Key(window, Avalonia.Input.Key.Enter);
            Until(() => TopLevel.GetTopLevel(pane)!.FocusManager!.GetFocusedElement() is Button { Name: "ReviewFile" } header && Equals(header.Tag, state.ActivePath));

            // Viewed marks show on tree rows too.
            state.Viewed.Add(order[0]);
            Click(window, Named<Button>(pane, "ReviewMarkAll"));
            Until(() => File(order[0]).GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ChangeViewed" && text.IsVisible));

            // Back to List keeps the review and the list's selection.
            Click(window, Named<ToggleButton>(pane, "ReviewOutlineAsList"));
            Until(() => list.IsEffectivelyVisible && !view.IsVisible && (list.SelectedItem as ReviewOutlineItem)?.Path == state.ActivePath);
            Require(saved.SequenceEqual([true, false]), "Choosing List must be remembered too.");
            Console.WriteLine("PASS review outline tree: folder counts, collapse, click scrolls, arrow keys in tree order, viewed marks, remembered List | Tree");
        }
        finally { window.Close(); }

        // A review opened with Tree remembered starts as a tree; folders deeper than the cap stop indenting.
        var deep = new[] { "a/f0.cs", "a/b/f1.cs", "a/b/c/f2.cs", "a/b/c/d/f3.cs", "a/b/c/d/e/f4.cs", "a/b/c/d/e/f/f5.cs", "a/b/c/d/e/f/g/f6.cs", "a/b/c/d/e/f/g/h/f7.cs" }
            .Select(path => new GitChange(path, " ", "M", null, 3, 1)).ToArray();
        var second = new ChangesReviewState { ActivePath = deep[0].Path };
        using var remembered = Pane(deep, second, () => false, _ => { }, () => true, _ => { }, () => true, _ => { });
        var narrow = new Window { Width = 560, Height = 500, Content = remembered };
        narrow.Show();
        try
        {
            var view = Named<TreeView>(remembered, "ReviewOutlineTree");
            Click(narrow, Named<Button>(remembered, "ReviewOutlineToggle"));
            Until(() => view.IsEffectivelyVisible && view.GetLogicalDescendants().OfType<TreeViewItem>().Count(node => node.Tag is GitChange && node.IsEffectivelyVisible) == deep.Length);
            double X(string path) => view.GetLogicalDescendants().OfType<TreeViewItem>().Single(node => node.Tag is GitChange change && change.Path == path)
                .Header is Control header ? header.TranslatePoint(default, view)!.Value.X : double.NaN;
            Require(X("a/b/c/f2.cs") > X("a/b/f1.cs") && X("a/b/c/d/e/f/f5.cs") - X("a/b/c/d/e/f/g/f6.cs") == 0 && X("a/b/c/d/e/f/g/h/f7.cs") == X("a/b/c/d/e/f/g/f6.cs"),
                $"Indent grows to the cap and stops: {X("a/b/f1.cs")} {X("a/b/c/f2.cs")} {X("a/b/c/d/e/f/f5.cs")} {X("a/b/c/d/e/f/g/f6.cs")} {X("a/b/c/d/e/f/g/h/f7.cs")}.");
            Console.WriteLine("PASS review outline tree: remembered Tree opens as a tree and a narrow outline caps the indent");
        }
        finally { narrow.Close(); }
    }

    /// <summary>The review with many files in both themes, wide and narrow, saved as RENDER paths (kept with TEREDITOR_CHECKS_KEEP=1).</summary>
    internal static void Renders(string label)
    {
        var original = Ui.Theme;
        var files = ManyFiles(60);
        try
        {
            foreach (var theme in new[] { "dark", "light" })
            {
                Ui.Apply(Themes.Resolve(theme));
                foreach (var (width, name, oneFile, drawer, options) in new[] { (1280, "wide", false, false, false), (1280, "wide-options-on", false, false, true),
                    (1280, "wide-one-file", true, false, false), (900, "medium", false, false, false), (560, "narrow", false, false, false), (560, "narrow-drawer", false, true, false),
                    (1280, "outline-list", false, false, false), (1280, "outline-tree", false, false, false), (560, "narrow-drawer-tree", false, true, false) })
                {
                    var single = oneFile;
                    var state = new ChangesReviewState { ActivePath = files[0].Path };
                    var asTree = name.EndsWith("tree", StringComparison.Ordinal);
                    using var pane = Pane(files, state, () => single, value => single = value, outlineTreeChoice: () => asTree, setOutlineTreeChoice: value => asTree = value);
                    var window = new Window { Width = width, Height = 560, Content = pane, Background = Ui.Surface };
                    window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                    window.Show();
                    try
                    {
                        Until(() => pane.DiffFor(files[0].Path)?.Bounds.Height > 0);
                        Settle();
                        if (pane.GetLogicalDescendants().OfType<Control>().FirstOrDefault(control => control.Name == "ReviewOutlineToggle") is Button toggle && drawer)
                        {
                            Click(window, toggle);
                            window.MouseMove(new Point(width - 20, 500));
                            Settle();
                        }
                        if (options)
                        {
                            foreach (var option in new[] { "ReviewWhitespace", "ReviewWrap" }) Click(window, Named<Button>(pane, option));
                            // The pointer rests away from the toolbar, so no hover state shows.
                            window.MouseMove(new Point(width / 2, 400));
                            Settle();
                        }
                        Save(window, label, $"{name}-{theme}");
                    }
                    finally { window.Close(); }
                }
            }
        }
        finally { Ui.Apply(original); }
    }

    private static void Save(Window window, string label, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        var path = CheckRoot.Artifact("changes-review-toolbar", label + "-" + name + ".png");
        frame?.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine("RENDER " + path);
    }
}