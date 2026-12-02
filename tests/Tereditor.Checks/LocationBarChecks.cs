using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.UI.Rendering;
using Tereditor.UI.State;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

/// <summary>The header's captioned Project and Branch segments, after upstream's shell/locationBar unit tests.</summary>
internal static class LocationBarChecks
{
    internal static void Run(string root)
    {
        using var git = new IsolatedGit(Path.Combine(root, "location-bar-git"));
        Switchers(Path.Combine(root, "location-bar-switchers"));
        ProjectMenu(Path.Combine(root, "location-bar-project-menu"));
        SharedActions(Path.Combine(root, "location-bar-actions"));
        BranchCard(Path.Combine(root, "location-bar-branch"));
        Chrome(Path.Combine(root, "location-bar-chrome"));
    }

    private static ContextMenu OpenMenu(E2eWorkspace app, string pill)
    {
        var button = app.Find<Button>(pill);
        app.Click(button);
        Until(() => button.ContextMenu!.IsOpen && button.Classes.Contains("open"));
        return button.ContextMenu!;
    }

    private static bool Shown(E2eWorkspace app, string segment)
    {
        var border = app.Find<Border>(segment);
        return border.IsVisible && border.Bounds.Width > 0;
    }

    internal static void Switch(E2eWorkspace app, string workspace)
    {
        app.Click(Select(app, workspace));
        Until(() => Active(app, workspace) && Shown(app, "BranchSegment") && Label(app, "BranchLabel").Length > 0);
    }

    private static string Label(E2eWorkspace app, string name) => app.Find<TextBlock>(name).Text ?? "";

    private static void Switchers(string directory)
    {
        using var app = OpenFixtureProject(directory);
        Require(Shown(app, "ProjectSegment") && !Shown(app, "BranchSegment"),
            "Project Home shows the Project segment and no Branch segment.");
        Require(Label(app, "ProjectLabel") == "sample-project", "Project Home names the project.");
        var captions = app.Find<Tereditor.UI.LocationStrip>("LocationBar").GetLogicalDescendants().OfType<TextBlock>()
            .Where(text => text.Classes.Contains("location-caption") && text.Name is null).Select(text => text.Text);
        // The Remote block's caption names the branch it pushes to and reads "Remote" only while there is none to name.
        Require(captions.SequenceEqual(["Project", "Branch"]) && Label(app, "RemoteCaption") == "Remote",
            "Each segment, and the Branch segment's Remote block, carries its sentence-case caption.");
        // The host's status beside the location is a captioned block too, absent while a healthy embedded host has nothing to show.
        var host = app.Find<Grid>("HostSegment");
        Require(host.Children.OfType<TextBlock>().Single(text => text.Classes.Contains("location-caption")).Text == "Host" && !host.IsVisible &&
            !app.Find<Button>("ConnectionButton").IsVisible, "The Host block carries its caption and holds no place while it has nothing to show.");
        Require(new[] { "ProjectSegment", "BranchSegment" }.All(name => app.Find<Border>(name).BorderThickness == default),
            "Segments are separated by space alone, without hairlines.");
        Require(new[] { "ProjectChevron", "BranchChevron" }.All(name => app.Find<ContentControl>(name).Opacity == 0),
            "A pill's chevron is hidden at rest.");
        Require(Label(app, "ProjectInitial") == "S" && app.Find<Button>("ScopeProject").Foreground == Ui.Muted && app.Find<Button>("ScopeBranch").FontSize == Typography.TitleSection.FontSize,
            "The project tile shows the name's initial and every value rests muted in the section title style.");

        var projects = OpenMenu(app, "ScopeProject");
        var option = projects.Items.OfType<MenuItem>().Single(item => item.Name == "ScopeProjectOption");
        Require(option.IsChecked && Equals(option.Tag, app.Root) && MenuEntry(projects, "ScopeProjectHome") is { IsEnabled: false } &&
            MenuEntry(projects, "ScopeProjectAdd") is null,
            "The project switcher checks the current project, disables Project home there and has no Add project item.");
        CloseMenu(projects);

        Switch(app, app.Root);
        Until(() => Shown(app, "BranchSegment") && Label(app, "BranchLabel") == "main");
        Require(Label(app, "ScopeBase").Length == 0, "The Default workspace's branch caption is plain.");

        projects = OpenMenu(app, "ScopeProject");
        Require(MenuEntry(projects, "ScopeProjectHome") is { IsEnabled: true }, "Project home is reachable from a workspace.");
        Choose(app, projects, "ScopeProjectHome");
        Until(() => app.Window.AtProjectHome && !Shown(app, "BranchSegment"));
        Console.WriteLine("PASS location bar: the project switcher and the rail move between Project Home and workspaces");
    }

    /// <summary>Set to render the menus of the old layout without asserting the new one (the "before" pictures of a review).</summary>
    internal static bool RenderOnly => Environment.GetEnvironmentVariable("TEREDITOR_MENU_BEFORE") == "1";

    /// <summary>
    /// The project switcher is compact and aligned: every row (projects and Project home) uses the one icon column, no empty mark column is left
    /// in front of it, the heading starts on the icons' left edge, and the current project is a checked radio row with its name for screen readers.
    /// Also renders the menu in light and dark, and the Diff scope menu (a radio menu without icons, which keeps its mark column), to PNG.
    /// </summary>
    private static void ProjectMenu(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var second = IsolatedGit.Repository(Path.Combine(directory, "second-project"));
        WorkspaceFixture.AddProject(app, "Open project…", second);
        Until(() => app.Window.AtProjectHome && app.Window.ProjectRoot == second && app.Window.WorkspaceMounted);
        var label = RenderOnly ? "before" : "after";
        var application = Application.Current!;
        var device = application.RequestedThemeVariant;
        try
        {
            foreach (var id in new[] { "light", "dark" })
            {
                // The window follows the device appearance in system mode, so the picture's variant is the device's.
                application.RequestedThemeVariant = id == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                Until(() => Ui.Theme.IsLight == (id == "light") && app.Window.ActualThemeVariant == application.RequestedThemeVariant);
                Settle(100);
                var menu = OpenMenu(app, "ScopeProject");
                Settle(100);
                if (!RenderOnly && id == "light") VerifyProjectMenu(app, menu, second);
                Render(app, $"project-switcher-{label}-{id}.png");
                CloseMenu(menu);
                // Another menu with a mark column and no icons: it must look the same before and after.
                app.ShowTool("changes");
                Until(() => Buttons(app).Any(button => button.Name == "ChangesScope"));
                var scope = Buttons(app).First(button => button.Name == "ChangesScope");
                app.Click(scope);
                Until(() => scope.ContextMenu!.IsOpen);
                Settle(100);
                Render(app, $"diff-scope-{label}-{id}.png");
                CloseMenu(scope.ContextMenu!);
            }
        }
        finally { application.RequestedThemeVariant = device; }
        Console.WriteLine("PASS location bar: the project switcher menu is compact and aligned");
    }

    private static void Render(E2eWorkspace app, string name)
    {
        Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = app.Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render " + name + ".");
        var path = CheckRoot.Artifact("menus", name);
        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        Console.WriteLine("RENDER " + path);
    }

    private static void VerifyProjectMenu(E2eWorkspace app, ContextMenu menu, string current)
    {
        TopLevel.GetTopLevel(menu)!.UpdateLayout();
        var headingRow = menu.Items.OfType<MenuItem>().Single(item => item.Name == "ScopeMenuHeading");
        var rows = menu.Items.OfType<MenuItem>().Where(item => item != headingRow).ToArray();
        var projects = rows.Where(row => row.Name == "ScopeProjectOption").ToArray();
        Require(projects.Length == 2 && MenuEntry(menu, "ScopeProjectHome") is not null && rows.Length == 3, "The switcher lists both projects and Project home.");
        var heading = (TextBlock)headingRow.Header!;
        Require(heading.Text == "Projects", "The switcher has its Projects heading.");
        double X(Visual part) => part.TranslatePoint(default, menu)!.Value.X;
        var slots = new List<double>();
        foreach (var row in rows)
        {
            var name = row.Name!;
            var slot = row.GetVisualDescendants().OfType<ContentControl>().First(part => part.Name == "PART_IconPresenter");
            var text = row.GetVisualDescendants().OfType<ContentPresenter>().First(part => part.Name == "PART_HeaderPresenter");
            Require(row.Icon is Control && slot.Bounds.Width > 0, $"{name} has an icon in the icon column.");
            slots.Add(X(slot));
            // The icon sits one row padding in from the row's edge: nothing is reserved before it.
            Require(Math.Abs(X(slot) - X(row) - row.Padding.Left) <= 0.5, $"{name}: the icon starts {X(slot) - X(row):0.#} px in, not the row padding {row.Padding.Left}.");
            Require(Math.Abs(X(text) - (X(slot) + Tereditor.Plugins.UI.Kit.LayoutRoles.MenuIconSlot + Tereditor.UI.App.IconGap)) <= 0.5,
                $"{name}: the text starts {X(text) - X(slot):0.#} px after the icon: an empty column remains between them.");
            foreach (var mark in row.GetVisualDescendants().OfType<Control>().Where(part => part.Name == "PART_ToggleIconPresenter"))
                Require(!mark.IsEffectivelyVisible || mark.Bounds.Width == 0, $"{name} still draws a mark column.");
            var column = row.GetVisualDescendants().OfType<Grid>().SelectMany(grid => grid.ColumnDefinitions).FirstOrDefault(definition => definition.SharedSizeGroup == "ToggleIcon");
            Require(column is null || column.ActualWidth == 0, $"{name} reserves a {column?.ActualWidth:0.#} px mark column.");
            Require(row.Bounds.Height <= row.MinHeight + 1, $"{name} is {row.Bounds.Height:0.#} px high, taller than the menu rows' {row.MinHeight}.");
        }
        Require(slots.All(x => Math.Abs(x - slots[0]) <= 0.5), "Every row's icon shares one left edge.");
        Require(Math.Abs(heading.TranslatePoint(default, menu)!.Value.X - slots[0]) <= 0.5, $"The heading starts on the icons' left edge: heading {X(heading):0.#}, icons {slots[0]:0.#}, row {X(rows[0]):0.#}.");
        Require(projects.All(row => row.Icon is Border { Name: "ScopeProjectBadge", Child: TextBlock { Text: { Length: 1 } } }), "Each project wears its initial tile.");
        Require(((TextBlock)((Border)projects[0].Icon!).Child!).Text == "S", "The tile shows the project's initial.");
        var currentRow = projects.Single(row => Equals(row.Tag, current));
        Require(currentRow.IsChecked && currentRow.ToggleType == MenuItemToggleType.Radio && projects.Count(row => row.IsChecked) == 1, "Only the current project is checked, as a radio row.");
        Require(projects.All(row => Avalonia.Automation.AutomationProperties.GetName(row) == (string)row.Header!), "Every project row's accessible name is the project's name.");
        Border Root(MenuItem row) => row.GetVisualDescendants().OfType<Border>().First(part => part.Name == "PART_LayoutRoot");
        Require(Root(currentRow).Background is ISolidColorBrush { Color: var on } && on == Ui.Selected.Color && projects.Where(row => row != currentRow).All(row => Root(row).Background is not ISolidColorBrush { Color: var c } || c != Ui.Selected.Color),
            "The current project is the highlighted row, and only it.");
        // Keyboard: Down skips the heading and lands on the first project.
        TopLevel.GetTopLevel(menu)!.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        Until(() => TopLevel.GetTopLevel(menu)!.FocusManager?.GetFocusedElement() is MenuItem { Name: "ScopeProjectOption" });
    }

    private static void SharedActions(string directory)
    {
        var app = OpenFixtureProject(directory);
        var workspace = CreateWorkspaceViaDialog(app);
        var name = Path.GetFileName(workspace);
        var ready = app.Window.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "WorkspaceReadyBranch").Text!;
        var from = ready.Contains(" · from ", StringComparison.Ordinal) ? "· from " + ready[(ready.IndexOf(" · from ", StringComparison.Ordinal) + 8)..] : "";
        Require(Label(app, "ScopeBase") == from, "A managed workspace names what it was cut from.");

        var menu = OpenWorkspaceMenu(app, workspace);
        Require(MenuEntry(menu, "WorkspaceCopyLink") is { IsEnabled: true },
            $"The active workspace's menu offers Copy link, which moved there from the header: {MenuEntry(menu, "WorkspaceCopyLink")?.IsEnabled} home={app.Window.AtProjectHome} active={app.Window.WorkspaceRoot} vs {workspace}.");
        CloseMenu(menu);
        menu = OpenWorkspaceMenu(app, app.Root);
        Require(MenuEntry(menu, "WorkspaceCopyLink") is { IsEnabled: false }, "Copy link applies to the active workspace only.");
        CloseMenu(menu);

        Choose(app, OpenWorkspaceMenu(app, workspace), "WorkspaceRemove");
        var confirm = Dialog(app);
        Require(Text(confirm).Contains(workspace, StringComparison.Ordinal), "The Remove dialog names the workspace it was opened for.");
        _ = app.Window.OpenProjectHomeAsync(app.Root);
        Until(() => app.Window.AtProjectHome && Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Count == 0);
        Settle();
        Require(Directory.Exists(workspace) && WorktreePaths(app).Contains(workspace),
            "A Remove dialog dismissed by a workspace change removes nothing.");
        app.Dispose();
        Console.WriteLine("PASS location bar: the rail's workspace menu carries Copy link and removal bound to its workspace");
    }

    private static void BranchCard(string directory)
    {
        using var app = OpenFixtureProject(directory);
        Git(app.Root, "branch", "compare-target");
        Switch(app, app.Root);
        app.ShowTool("changes");
        Until(() => Buttons(app).Any(button => button.Name == "ChangesBranch"));
        // Upstream #771: Remote is present for a branch even without an origin; the status area carries no pull request segment at all.
        Until(() => app.Find<Avalonia.Controls.DockPanel>("RemoteRow").Children.Count > 0);
        Require(app.Find<Avalonia.Controls.DockPanel>("RemoteRow").GetVisualAncestors().Contains(app.Find<Border>("BranchSegment")), "The sync state lives in the Branch segment.");
        Require(app.Find<TextBlock>("RemoteState").Text == "No remote" && app.Window.GetLogicalDescendants().OfType<Control>().All(control => control.Name != "PullRequestSegment") &&
            !Buttons(app).Any(button => button.IsVisible && button.Name?.StartsWith("Remote", StringComparison.Ordinal) == true),
            "Without an origin the header says so and offers no push.");
        var pill = app.Find<Button>("ScopeBranch");
        var flyout = (Flyout)pill.Flyout!;
        app.Click(pill);
        Until(() => flyout.IsOpen && flyout.Content is Border { IsFocused: true });
        var card = (Border)flyout.Content!;
        Require(card.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == "main"), "The branch card names the branch.");
        var copy = Named<Button>(card, "ScopeBranchCopy");
        copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var copied = app.Window.Clipboard!.TryGetTextAsync();
        Until(() => copied.IsCompleted);
        Require(copied.Result == "main", "Copy copies the branch name.");

        MenuItem Target() => Named<Button>((Border)flyout.Content!, "ScopeDiffBase").ContextMenu!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, "Local")).Items.OfType<MenuItem>().Single(item => item.Tag is "compare-target");
        Target().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Until(() => Text(Buttons(app).Single(button => button.Name == "ChangesBranch")) == "vs compare-target");
        Require(Text(Named<Button>((Border)flyout.Content!, "ScopeDiffBase")) == "compare-target" && Target().IsChecked,
            "The card's picker and Changes show the one comparison target.");
        var changes = Buttons(app).Single(button => button.Name == "ChangesBranch").ContextMenu!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, "Local")).Items.OfType<MenuItem>().Single(item => item.Tag is "main");
        changes.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Until(() => flyout.Content is Border current && Text(Named<Button>(current, "ScopeDiffBase")) == "main");
        Console.WriteLine("PASS location bar: the branch card copies the branch and shares Changes' comparison target");
    }

    private static void Chrome(string directory)
    {
        using var app = OpenFixtureProject(directory);
        Switch(app, app.Root);
        void DoubleClick(Control target, double x)
        {
            var point = target.TranslatePoint(new Point(x, target.Bounds.Height / 2), app.Window)!.Value;
            app.Window.MouseDown(point, MouseButton.Left); app.Window.MouseUp(point, MouseButton.Left);
            app.Window.MouseDown(point, MouseButton.Left); app.Window.MouseUp(point, MouseButton.Left);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
        var segment = app.Find<Border>("BranchSegment");
        DoubleClick(segment, 1);
        Require(app.Window.WindowState == WindowState.Maximized, "A segment's hairline and caption stay part of the title bar's drag region.");
        app.Window.WindowState = WindowState.Normal;
        Settle();
        var pill = app.Find<Button>("ScopeBranch");
        DoubleClick(pill, pill.Bounds.Width / 2);
        Require(app.Window.WindowState == WindowState.Normal, "A pill must not act as title-bar chrome.");
        ((Flyout)pill.Flyout!).Hide();

        var widths = new List<(bool Project, bool Branch)>();
        for (var width = 900; width >= 390; width -= 30)
        {
            app.Window.Width = width; Settle(60);
            widths.Add((Shown(app, "ProjectSegment"), Shown(app, "BranchSegment")));
        }
        Require(widths[0] == (true, true) && widths.All(state => state.Project) && !widths.Any(state => state.Branch && !state.Project),
            "As the window narrows the project stays and the branch never outlives it: " + string.Join(" ", widths));
        var bar = app.Find<Control>("LocationBar");
        var settings = app.Find<Button>("SettingsButton");
        Require(bar.TranslatePoint(new Point(bar.Bounds.Width, 0), app.Window)!.Value.X <= settings.TranslatePoint(default, app.Window)!.Value.X,
            "The location bar never runs under the header's actions.");
        app.Window.Width = 1200; Settle(60);
        double Left(Control control) => control.TranslatePoint(default, app.Window)!.Value.X;
        var fields = new List<(string Segment, Control Icon)>
        {
            ("ProjectSegment", app.Window.GetLogicalDescendants().OfType<Border>().First(border => border.Classes.Contains("location-initial"))),
            ("BranchSegment", app.Find<ContentControl>("BranchIcon"))
        };
        foreach (var (segmentName, icon) in fields)
        {
            var caption = app.Find<Border>(segmentName).GetLogicalDescendants().OfType<TextBlock>().First(text => text.Classes.Contains("location-caption"));
            Require(Math.Abs(Left(caption) - Left(icon)) < 0.5 && Math.Abs(icon.Bounds.Width - LayoutRoles.LocationIconSlot) < 0.5,
                $"{segmentName}'s caption and its value's icon slot share one left edge and one width.");
        }
        Console.WriteLine("PASS location bar: pills opt out of window dragging and the segments stay in order as the header narrows");
    }
}