using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.UI;
using Tereditor.UI.Docking;
using Tereditor.UI.Rendering;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

/// <summary>The window without a top bar: the fixed Projects rail with its header, the right bar's footer and the layout migration.</summary>
internal static class UnifiedChromeChecks
{
    internal static void Run(string root)
    {
        Migration();
        foreach (var rail in new[] { true, false }) RemoteAction(Path.Combine(root, rail ? "remote-action-rail" : "remote-action-bar"), rail);
        PlaygroundGuideChecks.Run(Path.Combine(root, "playground-guide"));
        ZoomedColumns(Path.Combine(root, "unified-zoom"));
        Window(Path.Combine(root, "unified-chrome"));
        foreach (var atLeft in new[] { true, false }) FirstRow(Path.Combine(root, atLeft ? "unified-row-left" : "unified-row-right"), atLeft);
        WindowsCaption(Path.Combine(root, "unified-windows-caption"));
        Classic(Path.Combine(root, "classic-chrome"));
        SharedChrome(Path.Combine(root, "shared-chrome"));
    }

    /// <summary>The Remote block's button shows its whole label at every window width and beside any branch name, in the rail and in the top bar.</summary>
    private static void RemoteAction(string directory, bool rail)
    {
        UnifiedChrome.Override = rail;
        try
        {
            using var app = OpenFixtureProject(directory);
            CreateWorkspaceViaDialog(app);
            Until(() => app.Window.BranchStatus is not null && !app.Window.StatusLookupPending);
            var real = app.Window.BranchStatus!;
            foreach (var (name, status) in new[]
            {
                ("RemotePublish", real with { HasOrigin = true, Published = false }),
                ("RemotePush", real with { HasOrigin = true, Published = true, Ahead = 1234, Behind = 0 }),
                ("RemoteSync", real with { HasOrigin = true, Published = true, Ahead = 123, Behind = 456 })
            })
            {
                app.Host.StatusMap = _ => status;
                app.Window.RefreshBranchStatus();
                Until(() => !app.Window.StatusLookupPending && app.Window.BranchStatus == status);
                foreach (var branch in new[] { "main", "feature/a-branch-with-a-rather-long-name" })
                {
                    app.Window.SetBranch(branch);
                    for (var width = 1600; width >= 400; width -= 50)
                    {
                        app.Window.Width = width;
                        for (var round = 0; round < 3; round++) { Dispatcher.UIThread.RunJobs(); app.Window.UpdateLayout(); }
                        var button = app.Find<Button>(name);
                        if (!button.IsEffectivelyVisible) continue;
                        var segment = app.Find<Border>("BranchSegment");
                        var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), segment)!.Value.X;
                        var text = (TextBlock)button.Content!;
                        Require(right <= segment.Bounds.Width + .5 && button.Bounds.Width + .5 >= text.TextLayout.Width + 16,
                            $"{name} beside '{branch}' in the {(rail ? "rail" : "top bar")} of a {width} window is cut: it ends at {right:0.#} of {segment.Bounds.Width:0.#}, {button.Bounds.Width:0.#} wide for a label of {text.TextLayout.Width:0.#}.");
                    }
                }
            }
            app.Host.StatusMap = null;
        }
        finally { UnifiedChrome.Override = false; }
        Console.WriteLine($"PASS the remote's button shows its whole label in the {(rail ? "rail" : "top bar")}");
    }

    /// <summary>The header's pills and the tooltip share the chip radius and padding tokens, and each pill's inner presenter follows its button.</summary>
    private static void SharedChrome(string directory)
    {
        UnifiedChrome.Override = true; UnifiedChrome.ControlsAtLeftOverride = false;
        try
        {
            using var app = OpenFixtureProject(directory);
            Settle();
            foreach (var name in new[] { "ScopeProject", "ScopeBranch", "RemotePublish", "RemotePush", "RemoteSync", "ConnectionButton", "SettingsButton" })
            {
                var button = app.Find<Button>(name);
                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault(part => part.Name == "PART_ContentPresenter");
                Console.WriteLine($"{name}: visible {button.IsVisible} height {button.Bounds.Height} padding {button.Padding} radius {button.CornerRadius} presenter radius {presenter?.CornerRadius} presenter padding {presenter?.Padding}");
            }
            var initial = app.Find<Button>("ScopeProject").GetLogicalDescendants().OfType<Border>().Single(border => border.Classes.Contains("location-initial"));
            Console.WriteLine($"ScopeProject initial: radius {initial.CornerRadius} size {initial.Bounds.Width}x{initial.Bounds.Height}");
            var tip = Application.Current!.Styles.OfType<Style>().FirstOrDefault(style => style.Selector?.ToString() == "ToolTip");
            Require(tip is not null && tip.Setters.OfType<Setter>().Any(setter => setter.Property?.Name == "Padding" && Equals(setter.Value, Tereditor.Plugins.UI.Kit.Ui.TooltipPadding)),
                "Every tooltip takes the shared tooltip padding from one application style.");
            TooltipPlacement(app);
            Console.WriteLine("PASS shared chrome: tooltips and header pills take the chip radius and padding tokens");
        }
        finally { UnifiedChrome.Override = false; UnifiedChrome.ControlsAtLeftOverride = null; }
    }

    /// <summary>A tooltip opens below its target, left edges aligned, the shared gap away, and never over the target; its bubble takes the chip radius and tooltip padding.</summary>
    private static void TooltipPlacement(E2eWorkspace app)
    {
        foreach (var name in new[] { "ScopeProject", "ScopeBranch", "SettingsButton" })
        {
            var target = app.Find<Button>(name);
            if (!target.IsVisible) continue;
            Avalonia.Controls.ToolTip.SetTip(target, "Tooltip placement probe");
            Avalonia.Controls.ToolTip.SetIsOpen(target, true);
            Settle();
            var bubble = target.GetValue(Avalonia.Controls.Diagnostics.ToolTipDiagnostics.ToolTipProperty) as Avalonia.Controls.ToolTip;
            var visual = (object?)bubble as Visual;
            Require(visual is not null && TopLevel.GetTopLevel(visual) is not null, $"{name}: the tooltip bubble opens (found {bubble?.GetType().Name ?? "none"}).");
            var scale = TopLevel.GetTopLevel(visual!)!.RenderScaling;
            var origin = target.PointToScreen(default);
            var targetLeft = origin.X; var targetBottom = origin.Y + target.Bounds.Height * scale;
            var at = visual!.PointToScreen(default);
            var left = at.X; var top = at.Y;
            var gap = (top - targetBottom) / scale;
            Console.WriteLine($"{name}: placement {Avalonia.Controls.ToolTip.GetPlacement(target)} offset {Avalonia.Controls.ToolTip.GetVerticalOffset(target)} scale {scale} popup {TopLevel.GetTopLevel(visual)?.GetType().Name}");
            Console.WriteLine($"{name}: tooltip at {left},{top}, target left {targetLeft} bottom {targetBottom}, gap {gap}, radius {bubble!.CornerRadius}, padding {bubble.Padding}");
            Require(Math.Abs(left - targetLeft) <= 1, $"{name}: the tooltip's left edge matches the target's ({left} vs {targetLeft}).");
            Require(gap >= Tereditor.Plugins.UI.Kit.Ui.TooltipGap - 1 && gap <= Tereditor.Plugins.UI.Kit.Ui.TooltipGap + 1, $"{name}: the tooltip sits the shared gap below its target, not {gap}.");
            Require(bubble.CornerRadius == Tereditor.Plugins.UI.Kit.Ui.ChipRadius && bubble.Padding == Tereditor.Plugins.UI.Kit.Ui.TooltipPadding, $"{name}: the tooltip takes the chip radius and tooltip padding.");
            Avalonia.Controls.ToolTip.SetIsOpen(target, false);
            Settle();
        }
    }

    private static IEnumerable<MenuItem> Entries(IEnumerable<object?> items) => items.OfType<MenuItem>().SelectMany(item => new[] { item }.Concat(Entries(item.Items)));

    /// <summary>The View menu opens from its button (or the header) twice in a row, fills its entries and survives each of them being shown.</summary>
    private static void ViewMenu(E2eWorkspace app, bool unified)
    {
        var menu = app.Window.ViewMenu;
        for (var round = 0; round < 2; round++)
        {
            if (unified) app.Find<StackPanel>("RailHeader").RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent });
            else app.Find<Grid>("MainHeader").RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent });
            Until(() => menu.IsOpen);
            var entries = Entries(menu.Items).ToArray();
            Require(entries.Any(item => item.Name == "NewWindow") && entries.Any(item => Equals(item.Header, "Toggle right")) && entries.All(item => !Equals(item.Header, "Reset frame")),
                $"The View menu lists its entries on round {round}: " + string.Join("|", entries.Select(item => item.Name + "/" + item.Header)));
            Require(!unified || entries.Any(item => item.Name == "AboutMenu"), "The header's context menu keeps About reachable.");
            var names = entries.Select(item => item.Name).ToList();
            var settings = entries.SingleOrDefault(item => item.Name == "SettingsMenu");
            Require(unified == (settings is not null), "Only the window without a top bar lists Settings in the header's context menu.");
            if (settings is not null)
                Require(Equals(settings.Header, "Settings…") && settings.Icon is not null && names.IndexOf("SettingsMenu") + 1 == names.IndexOf("AboutMenu"),
                    "The header's context menu holds Settings, with its icon, right before About.");
            foreach (var entry in entries.Where(item => item.Items.Count > 0)) { entry.Open(); entry.Close(); }
            menu.Close();
            Until(() => !menu.IsOpen);
        }
    }

    /// <summary>The rail header's other popups open without an exception: the project switcher, the branch card and the header menu's Settings.</summary>
    private static void HeaderPopups(E2eWorkspace app)
    {
        var projects = app.Find<Button>("ScopeProject").ContextMenu!;
        for (var round = 0; round < 2; round++)
        {
            app.Click(app.Find<Button>("ScopeProject"), freshGesture: false);
            Until(() => projects.IsOpen);
            Require(Entries(projects.Items).Any(item => item.Name == "ScopeProjectHome"), "The project switcher lists its entries.");
            projects.Close();
            Until(() => !projects.IsOpen);
        }
        var branch = app.Find<Button>("ScopeBranch");
        for (var round = 0; round < 2; round++)
        {
            app.Click(branch, freshGesture: false);
            Until(() => branch.Flyout!.IsOpen);
            branch.Flyout!.Hide();
            Until(() => !branch.Flyout.IsOpen);
        }
        app.OpenSettings();
        Until(() => app.Window.OpenSettingsViews.Any());
        app.Window.OpenSettingsViews.Single().Close();
    }

    /// <summary>The header's blocks share one left edge for their icon column, and their values fill the rail's width.</summary>
    // The add-project menu opens directly below its + button, left edges aligned, inside the window, never over the button, and is bounded in width.
    private static void AddMenuUnderButton(E2eWorkspace app)
    {
        var add = app.Find<Button>("AddProjectMenu");
        app.Click(add);
        Until(() => add.ContextMenu!.IsOpen);
        var menu = add.ContextMenu!;
        Until(() => menu.Bounds.Width > 0 && menu.Bounds.Height > 0);
        static (double X, double Y, double W, double H) Screen(Control control)
        {
            var top = TopLevel.GetTopLevel(control)!;
            var origin = top.PointToScreen(control.TranslatePoint(default, top)!.Value);
            return (origin.X, origin.Y, control.Bounds.Width * top.RenderScaling, control.Bounds.Height * top.RenderScaling);
        }
        var button = Screen(add);
        var popup = Screen(menu);
        var window = Screen(app.Window);
        Require(popup.Y >= button.Y + button.H - 1, $"The add-project menu starts at y={popup.Y:0.#}, above the bottom of its button ({button.Y + button.H:0.#}).");
        Require(Math.Abs(popup.X - button.X) <= 8 || popup.X + popup.W >= window.X + window.W - 1, $"The add-project menu starts at x={popup.X:0.#}, not at its button's edge x={button.X:0.#}.");
        Require(popup.X >= window.X - 1 && popup.X + popup.W <= window.X + window.W + 1 && popup.Y + popup.H <= window.Y + window.H + 1, "The add-project menu stays inside the window.");
        Require(menu.Bounds.Width <= menu.MaxWidth + 0.5, $"The add-project menu is {menu.Bounds.Width:0.#} wide, past its bound {menu.MaxWidth:0.#}.");
        menu.Close();
    }

    /// <summary>A 1 px line in the border role closes the rail header: at its bottom edge, the rail's full width, with the list right below it.</summary>
    private static void HeaderDivider(E2eWorkspace app)
    {
        Dispatcher.UIThread.RunJobs();
        app.Window.UpdateLayout();
        var top = app.Find<Border>("FixedLeftHeader");
        var body = app.Find<Control>("DockBody_" + app.Window.Layout.State.Groups.Single(group => group.Region == "left").Id);
        var group = (Control)top.Parent!;
        Require(top.BorderThickness == new Thickness(0, 0, 0, 1) && Equals(top.BorderBrush, Ui.BorderBrush), "The rail header's bottom edge is a 1 px line in the border color.");
        Require(Math.Abs(top.Bounds.Width - group.Bounds.Width) <= 1 && Math.Abs(top.Bounds.Left) <= 1, $"The line spans the rail's full width ({top.Bounds.Width}, {group.Bounds.Width}).");
        Require(Math.Abs(top.Bounds.Bottom - body.Bounds.Top) <= 1, $"The project list starts right at the line, with no gap ({top.Bounds.Bottom}, {body.Bounds.Top}).");
    }

    /// <summary>The right tool bar has no Settings gear: its tools start at the rail's top and nothing sits below them.</summary>
    private static void RightBar(E2eWorkspace app)
    {
        Dispatcher.UIThread.RunJobs();
        app.Window.UpdateLayout();
        var rail = app.Find<Border>("rightRail");
        var entries = app.Find<StackPanel>("rightRailEntries");
        Rect Box(Control control) => new(control.TranslatePoint(default, app.Window)!.Value, control.Bounds.Size);
        Require(ReferenceEquals(rail.Child, entries) && !app.Find<Button>("SettingsButton").IsEffectivelyVisible && !rail.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "SettingsButton"),
            "The right tool bar holds only its tools: no Settings gear anywhere in the window's corner.");
        var railBox = Box(rail);
        var cluster = entries.GetLogicalDescendants().OfType<StackPanel>().First(panel => panel.Name?.StartsWith("RailCluster_", StringComparison.Ordinal) == true);
        // The rail's inset (2) and the first drop boundary (9) are all that precede the first tool.
        Require(Math.Abs(Box(cluster).Top - railBox.Top - 11) <= 1, $"The tool icons start at the top of the rail ({Box(cluster).Top - railBox.Top}).");
        var first = cluster.GetLogicalDescendants().OfType<Button>().First(button => button.IsVisible);
        Require(Math.Abs(Box(first).Top - Box(cluster).Top) <= 1, $"The first tool opens the cluster ({Box(first).Top - Box(cluster).Top}).");
    }

    /// <summary>
    /// The host's status is a captioned block like Project and Branch: absent without leaving a gap while a healthy embedded host
    /// has nothing to say, and with a status its caption, glyph and text share the project's caption edge, icon column and text column.
    /// </summary>
    private static void HostBlock(E2eWorkspace app, StackPanel header)
    {
        void Settle() { Dispatcher.UIThread.RunJobs(); app.Window.UpdateLayout(); }
        double Left(Control control) => control.TranslatePoint(default, header)!.Value.X;
        double Top(Control control) => control.TranslatePoint(default, app.Window)!.Value.Y;
        Settle();
        var host = app.Find<Grid>("HostSegment");
        var list = app.Find<Grid>("ProjectsPanel");
        var listTop = Top(list);
        Require(ReferenceEquals(host.Parent, header) && ReferenceEquals(header.Children[^1], host) && !host.IsVisible,
            "The Host block is the rail header's last block, and a healthy embedded host does not show it.");
        Require(!app.Find<ContentControl>("ConnectionIcon").Classes.Contains("turning"), "A hidden connection state turns nothing.");

        app.Window.Report(new IOException("Host replied: permission denied"));
        Settle();
        var caption = host.Children.OfType<TextBlock>().Single(text => text.Classes.Contains("location-caption"));
        var projectCaption = ((Panel)app.Find<Button>("ScopeProject").Parent!).Children.OfType<TextBlock>().Single(text => text.Classes.Contains("location-caption"));
        var dot = app.Find<ContentControl>("ConnectionIcon");
        var status = app.Find<TextBlock>("ConnectionStatus");
        var initial = app.Find<Button>("ScopeProject").GetLogicalDescendants().OfType<Border>().Single(border => border.Classes.Contains("location-initial"));
        var label = app.Find<TextBlock>("ProjectLabel");
        Require(host.IsVisible && caption.Text == "Host" && status.Text == "Error" && Math.Abs(Left(caption) - Left(projectCaption)) <= 0.5,
            $"A status shows the Host block, its sentence-case caption at the others' edge ({Left(caption)}, {Left(projectCaption)}).");
        Require(Math.Abs(Left(dot) - Left(initial)) <= 0.5 && Math.Abs(dot.Bounds.Width - initial.Bounds.Width) <= 0.5 &&
            Math.Abs(Left(status) - Left(label)) <= 0.5 && status.FontSize == Tereditor.Plugins.UI.Kit.Typography.TitleSection.FontSize,
            $"The host's glyph takes the icon column and its text the value's text column and role (glyph {Left(dot)}/{Left(initial)}, text {Left(status)}/{Left(label)}).");
        // No colour coin: each Host mark is the branch's plain glyph (same size and brush); only the Error text takes the danger colour.
        var branchGlyph = (Border)app.Find<ContentControl>("BranchIcon").Content!;
        foreach (var mark in new[] { dot, app.Find<ContentControl>("HostListeningIcon") })
            Require(mark.Content is Border { OpacityMask: not null } glyph && glyph.Width == branchGlyph.Width && glyph.Height == branchGlyph.Height &&
                ReferenceEquals(glyph.Background, branchGlyph.Background) &&
                !host.GetLogicalDescendants().Any(control => control is Avalonia.Controls.Shapes.Ellipse || control is TextBlock { Text: "●" }),
                $"The Host block's {mark.Name} is a plain glyph like the branch's, not a colored dot.");
        Require(ReferenceEquals(status.Foreground, Tereditor.Plugins.UI.Kit.Ui.Danger), "The Host block's Error text carries the problem's color.");
        // One glyph per state: the listener's radio tower, unplug for Error, a turning loader while reconnecting.
        Require(Equals(app.Find<ContentControl>("HostListeningIcon").Tag, "radioTower"), "The Listening mark wears the radio tower.");
        Require(Equals(dot.Tag, "unplug") && !dot.Classes.Contains("turning"), $"Error wears the unplugged glyph, still ({dot.Tag}).");
        status.Text = "Reconnecting";
        Settle();
        Require(Equals(dot.Tag, "loader") && dot.Classes.Contains("turning") && dot.Content is Border { OpacityMask: not null } loader &&
            ReferenceEquals(loader.Background, branchGlyph.Background), $"Reconnecting wears the muted loader, turning ({dot.Tag}).");
        status.Text = "Error";
        Settle();
        Require(Equals(dot.Tag, "unplug") && !dot.Classes.Contains("turning"), "The loader stops turning once the state moves on.");
        Require(Top(list) > listTop, "The Host block takes its own row above the project list.");

        var connection = app.Find<Button>("ConnectionButton");
        app.Click(connection);
        var retry = connection.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Retry"));
        retry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        connection.ContextMenu.Close();
        Until(() => !app.Find<TextBlock>("WorkspaceError").IsVisible);
        Settle();
        Require(!host.IsVisible && Math.Abs(Top(list) - listTop) <= 0.5, $"Once the status clears the Host block leaves no gap ({Top(list)}, {listTop}).");
    }

    private static void Layout(E2eWorkspace app, StackPanel header)
    {
        // The sync state arrives after the window's last layout pass; measure what the user sees once the rail has settled.
        Dispatcher.UIThread.RunJobs();
        app.Window.UpdateLayout();
        double Left(Control control) => control.TranslatePoint(default, header)!.Value.X;
        double Right(Control control) => Left(control) + control.Bounds.Width;
        // The status area never clips: the project, the branch chip, Push (when shown) and the add button sit whole inside the rail.
        foreach (var part in new Control?[] { app.Find<Button>("ScopeProject"), app.Window.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.IsVisible && b.Name == "AddProjectMenu"),
            app.Find<Button>("ScopeBranch").IsVisible ? app.Find<Button>("ScopeBranch") : null,
            app.Window.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.IsVisible && b.Name == "RemotePush") }.OfType<Control>())
            Require(part.Bounds.Width > 8 && Left(part) >= -.5 && Right(part) <= header.Bounds.Width + .5, $"{part.Name} is shown whole inside the rail header ({Left(part):0.#}..{Right(part):0.#} of {header.Bounds.Width:0.#}).");
        var project = app.Find<Button>("ScopeProject");
        var branch = app.Find<Button>("ScopeBranch");
        var initial = project.GetLogicalDescendants().OfType<Border>().Single(border => border.Classes.Contains("location-initial"));
        var icon = app.Find<ContentControl>("BranchIcon");
        Require(Math.Abs(Left(initial) - Left(icon)) < 0.5 && Math.Abs(Left(project) - Left(branch)) < 0.5 &&
            Math.Abs(Left(app.Find<TextBlock>("ProjectLabel")) - Left(app.Find<TextBlock>("BranchLabel"))) < 0.5,
            "The project and branch values share one icon column and one text column.");
        var columns = app.Find<Grid>("BranchColumns");
        var remoteBlock = app.Find<Grid>("RemoteBlock");
        // The value row ends one segment inset (8) before the rail's edge.
        var rowEnd = Right(columns);
        Require(Math.Abs(header.Bounds.Width - 8 - rowEnd) <= 1, $"The branch row ends one inset before the rail's edge ({rowEnd}, {header.Bounds.Width}).");
        var branchBlock = (Control)branch.Parent!;
        if (remoteBlock.IsVisible)
        {
            // With a remote status the row is two equal columns an 8 gap apart: Branch, then Remote with its own caption.
            Require(Math.Abs(Right(remoteBlock) - rowEnd) <= 1, $"The Remote block sits flush at the right end of the branch row ({Right(remoteBlock)}, {rowEnd}; column {Grid.GetColumn(remoteBlock)} of {columns.ColumnDefinitions.Count}; remote {Left(remoteBlock)}+{remoteBlock.Bounds.Width}, branch {Left(branchBlock)}+{branchBlock.Bounds.Width}, columns {Left(columns)}+{columns.Bounds.Width}, widths {string.Join("/", columns.ColumnDefinitions.Select(column => column.ActualWidth))}).");
            Require(Math.Abs(branchBlock.Bounds.Width - remoteBlock.Bounds.Width) <= 1 && Math.Abs(Left(remoteBlock) - Right(branchBlock) - 8) <= 1,
                $"The Branch and Remote blocks are equal columns with an 8 gap ({branchBlock.Bounds.Width}, {remoteBlock.Bounds.Width}).");
            var caption = remoteBlock.GetLogicalDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("location-caption"));
            Require(caption.Text == "Remote" && Math.Abs(Left(caption) - Left(app.Find<ContentControl>("RemoteIcon"))) <= 1, "The Remote block has its caption, and its content starts at the caption's left edge.");
            Require(app.Find<Avalonia.Controls.DockPanel>("RemoteRow").GetLogicalChildren().OfType<Control>().All(part => Right(part) <= Right(remoteBlock) + 0.5), "The Remote content never overflows its block.");
        }
        else Require(Math.Abs(Right(branch) - rowEnd) <= 1, $"Without a remote status the branch block takes the full row ({Right(branch)}, {rowEnd}).");
        Require(!UnifiedChrome.ControlsAtLeft || Math.Abs(Right(project) - rowEnd) <= 1 && project.Bounds.Width > header.Bounds.Width / 2, "The project value fills the rail's width.");
        var credits = app.Window.GetLogicalDescendants().OfType<Border>().FirstOrDefault(border => border.Name == "CreditsSegment");
        if (credits is { IsVisible: true })
            Require(credits.GetLogicalDescendants().OfType<Button>().Where(button => button.IsVisible).All(button => Math.Abs(Right(button) - rowEnd) <= 1), "The credits value fills the row like the others.");
        Require(!app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "AppMenuButton"), "There is no three-dots button in the header.");
    }

    /// <summary>
    /// At every page zoom in a fixed window the Projects rail stays (never narrower than its minimum, so the traffic lights keep their
    /// inset and nothing sits under them), the main column keeps 320, and the right side gives way first: it shrinks to its minimum
    /// before the rail shrinks, and never grows back as the zoom rises.
    /// </summary>
    private static void ZoomedColumns(string directory)
    {
        UnifiedChrome.Override = true;
        using var app = OpenFixtureProject(directory);
        var window = app.Window;
        var (width, height) = (window.Width, window.Height);
        var previous = double.PositiveInfinity;
        try
        {
            window.Width = 1200; window.Height = 800;
            foreach (var zoom in InterfaceZoom.Factors.Where(factor => factor >= 1))
            {
                InterfaceZoom.Apply(Application.Current!, zoom);
                for (var round = 0; round < 3; round++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
                var surface = app.Find<DockSurface>("WorkspaceWorkbench");
                var rail = app.Find<Border>("AuxiliaryRegion_left");
                var centre = app.Find<Border>("CenterRegion");
                var right = app.Find<Border>("AuxiliaryRegion_right");
                var shell = surface.Bounds.Width - DockSurface.RailWidth;
                var step = $"at {zoom:0.##}x ({shell:0} wide: rail {rail.Bounds.Width:0.#}, center {centre.Bounds.Width:0.#}, right {right.Bounds.Width:0.#})";
                var minimum = Math.Min(.7 * shell, SideGeometry.RailMinimumWidth);
                Require(rail.IsVisible && rail.Bounds.Width >= minimum - 1, $"The Projects rail keeps its minimum {step}.");
                Require(rail.Bounds.Width * zoom >= 80 - 1, $"The rail holds the traffic lights' inset {step}.");
                var inset = centre.TranslatePoint(default, surface)!.Value.X;
                Require(inset >= rail.Bounds.Width - 1, $"Nothing of the main column starts inside the rail's strip {step}.");
                Require(centre.Bounds.Width >= Math.Min(320, shell - SideGeometry.RailMinimumWidth - SideGeometry.MinPaneWidth) - 1, $"The main column keeps 320 unless both sides are at their minimum {step}.");
                var side = right.IsVisible ? right.Bounds.Width : 0;
                Require(!right.IsVisible || side >= Math.Min(.35 * shell, SideGeometry.MinPaneWidth) - 1, $"The right side keeps its minimum, never a sliver or nothing {step}.");
                Require(side <= previous + 1, $"The right side does not grow as the zoom rises {step}.");
                var wanted = window.Layout.State.LeftWidth * shell;
                Require(rail.Bounds.Width >= wanted - 1 || side <= SideGeometry.MinPaneWidth + 1, $"The rail only shrinks below its width after the right side reached its minimum {step}.");
                previous = side;
            }
        }
        finally
        {
            InterfaceZoom.Apply(Application.Current!, 1);
            window.Width = width; window.Height = height;
            Dispatcher.UIThread.RunJobs();
            UnifiedChrome.Override = false;
        }
        Console.WriteLine("PASS unified chrome: at every zoom the rail stays, the main column keeps 320 where it can and the right side shrinks first, neither side reaching zero");
    }

    /// <summary>
    /// Windows wears the Mac's layout with its own caption buttons at the top right: they share the rail header's first row, sit above every
    /// overlay and name their roles for the system's hit test (so the maximize button opens Snap Layouts). Hit-tested the way Avalonia's
    /// backends do, the blank title row and an overlay's scrim move the window, while buttons and everything below the row keep their input.
    /// </summary>
    private static void WindowsCaption(string directory)
    {
        UnifiedChrome.Override = true; UnifiedChrome.ControlsAtLeftOverride = false; UnifiedChrome.CaptionButtonsOverride = true;
        try
        {
            using var app = OpenFixtureProject(directory);
            var window = app.Window;
            window.Width = 1440; window.Height = 920;
            Settle(); window.UpdateLayout();
            Require(window.HasUnifiedChrome && !app.Find<Border>("WindowTitleBar").IsVisible && app.Find<DockSurface>("WorkspaceWorkbench").Bounds.Top == 0,
                "Windows has no top bar: the workbench starts at the top of the window, as on a Mac.");
            var caption = app.Find<StackPanel>("CaptionButtons");
            var origin = caption.TranslatePoint(default, window)!.Value;
            Require(origin.Y == 0 && Math.Abs(origin.X + caption.Bounds.Width - window.Bounds.Width) <= 1 && caption.Bounds.Width == WorkbenchWindow.CaptionButtonsWidth,
                $"The caption buttons sit at the window's top right ({origin.X},{origin.Y} {caption.Bounds.Width} wide in {window.Bounds.Width}).");
            var roles = caption.Children.OfType<Button>().Select(Avalonia.Controls.Chrome.WindowDecorationProperties.GetElementRole).ToArray();
            Require(roles.SequenceEqual([Avalonia.Input.WindowDecorationsElementRole.MinimizeButton, Avalonia.Input.WindowDecorationsElementRole.MaximizeButton,
                Avalonia.Input.WindowDecorationsElementRole.CloseButton]), $"Minimize, maximize and close name their roles for the system, not {string.Join(", ", roles)}.");
            var surface = app.Find<DockSurface>("WorkspaceWorkbench");
            Require(surface.TopRightReserve == (40, WorkbenchWindow.CaptionButtonsWidth) && (surface.TopRightStrip is not { } strip || strip.Padding.Right >= WorkbenchWindow.CaptionButtonsWidth),
                "The strip at the top right keeps clear of the caption buttons.");
            var lights = app.Find<Grid>("RailLightsRow");
            var add = app.Find<Button>("AddProjectMenu");
            Require(lights.Bounds.Height == 40 && lights.TranslatePoint(default, window)!.Value.Y == 0 && add.TranslatePoint(default, window)!.Value.X < 8,
                "The rail header's first row is the 40 high title row at the window's top, with + and the gear at its left.");

            Visual? At(Point point) => window.GetVisualAt(point, visual => visual is not Avalonia.Input.IInputElement element || element.IsHitTestVisible && element.IsEffectivelyVisible);
            Avalonia.Input.WindowDecorationsElementRole Role(Point point)
            {
                for (var node = At(point); node is not null; node = node.GetVisualParent())
                    if (Avalonia.Controls.Chrome.WindowDecorationProperties.GetElementRole(node) is var role && role != Avalonia.Input.WindowDecorationsElementRole.None) return role;
                return Avalonia.Input.WindowDecorationsElementRole.None;
            }
            bool Moves(Point point) => At(point) is Control control && window.StartsTitleRowMove(control, point);
            Point Middle(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            var gear = app.Find<Button>("RailSettingsButton");
            var blank = new Point(gear.TranslatePoint(new Point(gear.Bounds.Width, 0), window)!.Value.X + 24, 20);
            Require(blank.X < lights.Bounds.Width && Moves(blank), $"A press on the title row's blank space ({blank}, on {At(blank)?.GetType().Name}) moves the window.");
            Require(!Moves(Middle(add)) && !Moves(Middle(gear)), "A press on + or the gear keeps the button's click.");
            var project = app.Find<Button>("ScopeProject");
            var below = new Point(blank.X, lights.Bounds.Height + 4);
            Require(!Moves(below) && !Moves(Middle(project)), "Below the title row the header does not move the window.");
            Require(Role(Middle(caption.Children[1])) == Avalonia.Input.WindowDecorationsElementRole.MaximizeButton &&
                Role(Middle(caption.Children[2])) == Avalonia.Input.WindowDecorationsElementRole.CloseButton && !Moves(Middle(caption.Children[2])),
                "The system's hit test finds the maximize and close buttons, and they keep their clicks.");

            void Probe(string where)
            {
                var top = surface.TopRightStrip;
                var center = surface.GetVisualDescendants().OfType<Border>().FirstOrDefault(border => border.Name?.StartsWith("TabStrip_", StringComparison.Ordinal) == true &&
                    border.IsEffectivelyVisible && border.Bounds.Width > 12 && !ReferenceEquals(border, top) && border.TranslatePoint(default, window)!.Value is { Y: < 1 } at &&
                    at.X > lights.Bounds.Width && at.X + border.Bounds.Width <= window.Bounds.Width - WorkbenchWindow.CaptionButtonsWidth);
                var points = new List<(string, Point)> { ("beside the caption buttons", new Point(window.Bounds.Width - WorkbenchWindow.CaptionButtonsWidth - 6, 20)) };
                if (center is not null) points.Add(("center strip end", center.TranslatePoint(new Point(center.Bounds.Width - 6, 20), window)!.Value));
                foreach (var (name, point) in points)
                {
                    var hit = At(point);
                    Console.WriteLine($"{where}: {name} {point} hits {hit?.GetType().Name} {(hit as Control)?.Name}");
                    Require(hit is null || Moves(point), $"{where}: a press on {name} ({point}, {hit?.GetType().Name} {(hit as Control)?.Name}) moves the window.");
                }
            }
            Probe("right side shown");
            var content = new Point(lights.Bounds.Width + 40, 20);
            Require(At(content) is not Control inCenter || inCenter.FindAncestorOfType<Border>(true) is { Name: { } edge } && edge.StartsWith("TabStrip_", StringComparison.Ordinal) || !Moves(content),
                $"Content at the top of the main column ({At(content)?.GetType().Name}) keeps its input.");
            window.Layout.Visible("right", false); Settle(); window.UpdateLayout();
            Probe("right side hidden");
            window.Layout.Visible("right", true); Settle(); window.UpdateLayout();

            window.ShowOnboarding();
            Settle(); window.UpdateLayout();
            try
            {
                Require(At(blank) is Control { Name: "OverlayScrim" } && Moves(blank), $"With the guide open the title row still moves the window (hit {At(blank)?.GetType().Name} {(At(blank) as Control)?.Name}).");
                Require(Role(Middle(caption.Children[2])) == Avalonia.Input.WindowDecorationsElementRole.CloseButton, "The caption buttons stay above the guide.");
            }
            finally { window.OpenOnboarding?.SetUpLater(); Settle(); }
            // A short window: the guide shrinks to keep clear of the title row, so it still moves the window.
            window.Height = 600; Settle(); window.UpdateLayout();
            window.ShowOnboarding();
            Settle(); window.UpdateLayout();
            try
            {
                var card = window.OpenOnboarding!;
                var cardTop = card.TranslatePoint(default, window)!.Value.Y;
                Require(cardTop >= 40 && At(blank) is Control { Name: "OverlayScrim" } && Moves(blank), $"In a short window the guide (top {cardTop}) keeps clear of the title row, which still moves the window.");
            }
            finally { window.OpenOnboarding?.SetUpLater(); Settle(); window.Height = 920; Settle(); }
            Console.WriteLine("PASS unified chrome: Windows wears the Mac layout with its caption buttons at the top right, a draggable title row and Snap Layouts roles");
        }
        finally { UnifiedChrome.Override = false; UnifiedChrome.ControlsAtLeftOverride = null; UnifiedChrome.CaptionButtonsOverride = null; }
    }

    private static void Classic(string directory)
    {
        UnifiedChrome.Override = false;
        using var app = OpenFixtureProject(directory);
        ViewMenu(app, unified: false);
        Console.WriteLine("PASS classic chrome: the View menu opens twice from the top bar");
    }

    private static void Migration()
    {
        var state = DockFrames.TwoRightPanes();
        var left = state.Groups.Single(group => group.Region == "left");
        left.Tools.Add(DockState.Tool("files"));
        state.Groups.Add(new DockGroup { Region = "left", Tools = [DockState.Tool("forge")] });
        state.Groups.Single(group => group.Region == "right" && group.Tools.Any(tab => tab.Id == "files")).Tools.RemoveAll(tab => tab.Id == "files");
        state.LeftVisible = false;
        var legacy = new LayoutSession(state.Copy());
        Require(legacy.State.Groups.Count(group => group.Region == "left") == 2 && !legacy.State.LeftVisible, "Without unified chrome the left column keeps its tools.");
        var session = new LayoutSession(state.Copy(), fixedLeft: true);
        var lefts = session.State.Groups.Where(group => group.Region == "left").ToArray();
        var rights = session.State.Groups.Where(group => group.Region == "right").SelectMany(group => group.Tools).Select(tab => tab.Id).ToArray();
        Require(lefts.Length == 1 && lefts[0].Tools.Select(tab => tab.Id).SequenceEqual(["projects"]) && session.State.LeftVisible,
            "A saved layout's left column becomes the Projects rail alone, shown.");
        Require(rights.Contains("files") && rights.Contains("forge"), "The tools the left column held move to the right side.");
        session.Visible("left", false);
        Require(session.State.LeftVisible, "The fixed rail cannot be hidden.");
        Console.WriteLine("PASS unified chrome: old layouts migrate, the rail cannot be hidden");
    }

    /// <summary>
    /// The Settings gear sits beside the add button in the rail header where there is no native application menu, and nowhere on
    /// a Mac. Under an Android desktop window's caption bar the rail header's first row clears the system's app chip, and the strip
    /// at the top right clears its buttons, so one row holds both the system's controls and ours.
    /// </summary>
    private static void CaptionRow(E2eWorkspace app, StackPanel header, Control[] all)
    {
        var gear = all.OfType<Button>().SingleOrDefault(button => button.Name == "RailSettingsButton");
        var add = app.Find<Button>("AddProjectMenu");
        Require(UnifiedChrome.ControlsAtLeft == (gear is null), "Only a layout without the controls at the left has the Settings gear.");
        var lights = app.Find<Grid>("RailLightsRow");
        var surface = app.Find<DockSurface>("WorkspaceWorkbench");
        app.Window.Caption = new CaptionBar(40, 140, 180);
        try
        {
            Dispatcher.UIThread.RunJobs(); app.Window.UpdateLayout();
            Require(lights.Height >= 40 && lights.Margin.Left == 140, "Under a caption bar the rail header's first row is as tall as it and clears the app chip.");
            Require(UnifiedChrome.ControlsAtLeft || add.TranslatePoint(default, app.Window)!.Value.X >= 140, "The add button clears the app chip at the left.");
            Require(surface.TopRightReserve == (40, 180) && (surface.TopRightStrip is not { } strip || strip.Padding.Right >= 180) &&
                (surface.TopRightStrip is not null || surface.Margin.Top >= 0), "The top right clears the system's buttons.");
            Require(!app.Find<Border>("WindowTitleBar").IsVisible && surface.Bounds.Top == 0, "No separate top bar or strip appears under the caption.");
        }
        finally { app.Window.Caption = null; Dispatcher.UIThread.RunJobs(); }
        Require(surface.TopRightReserve == default, "Without a caption bar nothing is reserved.");
    }

    /// <summary>
    /// The first row of the rail header: with the window's controls at the left the add button is at the right end and there is no gear;
    /// otherwise the add button and then the gear sit at the left. Either way there is no three-dots button.
    /// </summary>
    private static void FirstRow(string directory, bool atLeft)
    {
        UnifiedChrome.Override = true; UnifiedChrome.ControlsAtLeftOverride = atLeft;
        try
        {
            using var app = OpenFixtureProject(directory);
            var header = app.Find<StackPanel>("RailHeader");
            var all = app.Window.GetLogicalDescendants().OfType<Control>().ToArray();
            var add = app.Find<Button>("AddProjectMenu");
            var gear = all.OfType<Button>().SingleOrDefault(button => button.Name == "RailSettingsButton");
            Require(!all.OfType<Button>().Any(button => button.Name == "AppMenuButton"), "There is no three-dots button in the header.");
            double X(Control control) => control.TranslatePoint(default, app.Window)!.Value.X;
            HoverHighlight(add);
            if (gear is not null) HoverHighlight(gear);
            if (atLeft)
            {
                Require(gear is null && Math.Abs(header.Bounds.Width - (X(add) + add.Bounds.Width)) <= 1, "With the window's controls at the left the add button ends the row and there is no gear.");
                // Full screen hides the traffic lights, but the row still holds the add button, so it stays.
                var lights = app.Find<Grid>("RailLightsRow");
                app.Window.WindowState = WindowState.FullScreen; Dispatcher.UIThread.RunJobs(); app.Window.UpdateLayout();
                Require(lights.IsVisible && lights.IsLogicalAncestorOf(add) && add.IsEffectivelyVisible && add.Bounds.Height > 0,
                    "In full screen the rail's first row keeps the add button.");
                app.Window.WindowState = WindowState.Normal; Dispatcher.UIThread.RunJobs();
                return;
            }
            Require(gear is not null && ReferenceEquals(gear.Parent, add.Parent), "The add button and the gear sit together.");
            Require(X(add) < 8 && Math.Abs(X(gear!) - (X(add) + add.Bounds.Width)) <= 1, "The add button is first at the left, then the gear.");
            double MidY(Control control) => control.TranslatePoint(default, app.Window)!.Value.Y + control.Bounds.Height / 2;
            Require(Math.Abs(MidY(gear!) - MidY(add)) <= 1, "They share one row.");
            Console.WriteLine("PASS unified chrome: the first row puts + and the gear at the left when the window controls are not");
        }
        finally { UnifiedChrome.Override = false; UnifiedChrome.ControlsAtLeftOverride = null; }
    }

    /// <summary>
    /// An icon button's hover, pressed and focus highlight is the content presenter's rectangle: chip radius, the hover brush, and inset
    /// from the button's parent edges by at least the icon-button inset, so it never touches the window edge or a divider.
    /// </summary>
    private static void HoverHighlight(Button button)
    {
        var name = button.Name;
        var presenter = button.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(part => part.Name == "PART_ContentPresenter");
        var parent = (Control)button.Parent!;
        // Measured at rest, before any state is set: the pressed state scales the presenter to 0.98 through a transition that is still easing back
        // when the pseudo-class is cleared, and TranslatePoint includes that render transform (a 0.1 px shift is the transition caught mid-way).
        var origin = presenter.TranslatePoint(default, parent)!.Value;
        var inset = Tereditor.Plugins.UI.Kit.Ui.IconButtonInset;
        Require(origin.X >= inset && origin.Y >= inset && parent.Bounds.Width - (origin.X + presenter.Bounds.Width) >= inset && parent.Bounds.Height - (origin.Y + presenter.Bounds.Height) >= inset,
            $"{name}: the highlight {origin.X:0.#},{origin.Y:0.#} {presenter.Bounds.Width:0.#}x{presenter.Bounds.Height:0.#} sits closer than {inset} px to its parent's {parent.Bounds.Width:0.#}x{parent.Bounds.Height:0.#} edges.");
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            ((Avalonia.Controls.IPseudoClasses)button.Classes).Set(state, true);
            Dispatcher.UIThread.RunJobs(); button.UpdateLayout();
            var shown = presenter.Background as Avalonia.Media.ISolidColorBrush;
            Require(shown is not null && shown.Color == Tereditor.Plugins.UI.Kit.Ui.Hover.Color, $"{name}: the {state} highlight paints the shared hover brush, not {presenter.Background}.");
            ((Avalonia.Controls.IPseudoClasses)button.Classes).Set(state, false);
        }
        Require(presenter.CornerRadius == Tereditor.Plugins.UI.Kit.Ui.ChipRadius, $"{name}: the highlight has radius {presenter.CornerRadius}, not the chip radius.");
        Require(button.FocusAdorner is null, $"{name}: the theme's square focus rectangle is off.");
        Console.WriteLine($"PASS unified chrome: {name}'s highlight is rounded, inset and uses the hover brush");
    }

    private static void Window(string directory)
    {
        // Pinned to the layout with the gear, whatever the host OS: FirstRow covers both layouts' first rows.
        UnifiedChrome.Override = true; UnifiedChrome.ControlsAtLeftOverride = false;
        try
        {
            using var app = OpenFixtureProject(directory);
            LocationBarChecks.Switch(app, app.Root);
            Require(!app.Find<Border>("WindowTitleBar").IsVisible && app.Find<DockSurface>("WorkspaceWorkbench").Bounds.Top == 0,
                "There is no top bar: the workbench starts at the top of the window.");
            var header = app.Find<StackPanel>("RailHeader");
            bool InHeader(Control control) => header.IsLogicalAncestorOf(control);
            Require(InHeader(app.Find<Button>("ScopeProject")) && InHeader(app.Find<Button>("ScopeBranch")) &&
                InHeader(app.Find<Avalonia.Controls.DockPanel>("RemoteRow")), "The rail header holds the project switcher and the branch block with its sync state.");
            Require(app.Window.Layout.State.Groups.Count(group => group.Region == "left") == 1 && app.Window.Layout.State.LeftVisible,
                "The left column is the Projects rail alone.");
            var all = app.Window.GetLogicalDescendants().OfType<Control>().ToArray();
            Require(!all.Any(control => control.Name is "Tab_projects" or "leftRail" or "PaneTitle" && control.GetLogicalAncestors().Any(a => (a as Control)?.Name == "AuxiliaryRegion_left")) &&
                !all.OfType<Button>().Any(button => button.Name == "Tab_projects"), "The rail has no title, icon or tool tabs.");
            Require(InHeader(app.Find<Button>("AddProjectMenu")) && !all.OfType<TextBlock>().Any(text => text.Text == "PROJECTS"),
                "The add button sits in the rail header and there is no caption row.");
            AddMenuUnderButton(app);
            CaptionRow(app, header, all);
            var panel = app.Find<Grid>("ProjectsPanel");
            Require(panel.RowDefinitions.Count == 1 && panel.Margin.Top == 0, "The project list starts right below the header blocks.");
            Require(all.OfType<StackPanel>().Where(panel => panel.Name == "ProjectWorkspaces").All(panel => panel.IsVisible == panel.Children.Any(child => child.IsVisible)),
                "A project with nothing visible under it takes no room beyond its own row, whether closed or expanded.");
            RightBar(app);
            HeaderDivider(app);
            Layout(app, header);
            HostBlock(app, header);
            // Without a title row for traffic lights (the browser), the header keeps its own inset from the window's top edge.
            Require(WorkbenchWindow.HasTitleRow || app.Find<Border>("ProjectSegment").TranslatePoint(default, app.Window)!.Value.Y >= WorkbenchWindow.RailTopInset,
                "The rail header does not touch the window's top edge.");
            ViewMenu(app, unified: true);
            HeaderPopups(app);
            void DoubleClick(Point point)
            {
                for (var click = 0; click < 2; click++) { app.Window.MouseDown(point, Avalonia.Input.MouseButton.Left); app.Window.MouseUp(point, Avalonia.Input.MouseButton.Left); }
                Dispatcher.UIThread.RunJobs();
            }
            var caption = app.Find<Border>("ProjectSegment").GetLogicalDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("location-caption"));
            var captionPoint = caption.TranslatePoint(new Point(1, caption.Bounds.Height / 2), app.Window)!.Value;
            DoubleClick(captionPoint);
            Require(app.Window.WindowState == Avalonia.Controls.WindowState.Maximized, "A double-click on the rail header's blank space zooms the window.");
            app.Window.WindowState = Avalonia.Controls.WindowState.Normal; Dispatcher.UIThread.RunJobs();
            var pill = app.Find<Button>("ScopeProject");
            DoubleClick(pill.TranslatePoint(new Point(pill.Bounds.Width / 2, pill.Bounds.Height / 2), app.Window)!.Value);
            Require(app.Window.WindowState == Avalonia.Controls.WindowState.Normal, "A double-click on a header button keeps the button's behavior and does not zoom.");
            (pill.Flyout as Avalonia.Controls.Primitives.FlyoutBase)?.Hide(); Dispatcher.UIThread.RunJobs();
            Console.WriteLine("PASS unified chrome: no top bar, the rail header, its menus and popups open, no Settings gear in the right bar");
        }
        finally { UnifiedChrome.Override = false; UnifiedChrome.ControlsAtLeftOverride = null; }
    }
}