using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks.E2E;

internal static class ProjectContextE2E
{
    internal static void Run(string root)
    {
        using var git = new IsolatedGit(Path.Combine(root, "project-context-git"));
        var directory = Path.Combine(root, "project-context");
        using var app = OpenFixtureProject(directory);
        // tereditor regression: the selected project is highlighted as one rounded row, chevron and add button included.
        var highlight = Controls(app).OfType<Border>().Single(border => border.Name == "ProjectHighlight" && Equals(border.Tag, app.Root));
        Require(highlight.Child is Grid { Name: "ProjectRow" } && highlight.Background is Avalonia.Media.ISolidColorBrush { Color: var fill } &&
            fill == Ui.Hover.Color && highlight.CornerRadius.TopLeft > 0 &&
            ProjectName(app, app.Root).Background is Avalonia.Media.ISolidColorBrush { Color.A: 0 },
            "The selected project must highlight its whole row, not only its name.");
        var workspace = CreateWorkspaceViaDialog(app);
        app.Window.Layout.NewTerminal(app.Center);
        Until(() => app.Terminals.StartedIn(workspace) > 0);
        var terminalViews = Controls(app).OfType<Tereditor.UI.Terminal.TerminalView>().ToArray();
        Require(terminalViews.Length > 0, "The workspace has a live terminal view before closing its project.");
        var started = app.Terminals.StartedIn(workspace);
        var fixture = app.Root;

        Grid Row(string project) => Controls(app).OfType<Grid>().Single(row => row.Name == "ProjectRow" && Equals(row.Tag, project));
        Button Name(string project) => ProjectName(app, project);
        ContextMenu Menu(string project) => Row(project).ContextMenu!;
        MenuItem Entry(string project, string name) => Menu(project).Items.OfType<MenuItem>().Single(item => item.Name == name);

        var fixtureRow = Row(fixture);
        Require(fixtureRow.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ProjectExpand" && button.IsVisible && button.Opacity == 1) &&
            fixtureRow.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "AddWorkspace" && button.IsVisible && button.Opacity == 1),
            "Expand and add-workspace controls stay visible.");
        Require(!fixtureRow.GetLogicalDescendants().OfType<Button>().Any(button => button.Name is "CloseProject" or "ProjectActionsButton"),
            "Project rows keep close and actions in the context menu.");
        app.Click(fixtureRow.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ProjectExpand"));
        Until(() => Controls(app).OfType<TextBlock>().Any(text => text.Name == "ProjectWorkspaceCount" && text.IsEffectivelyVisible));
        var count = Controls(app).OfType<TextBlock>().Single(text => text.Name == "ProjectWorkspaceCount");
        var trailing = (Grid)count.Parent!;
        Require(count.Text == "1" && trailing.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "AddWorkspace") is { } workspaceAdd &&
            Grid.GetColumn(count) < Grid.GetColumn((Control)workspaceAdd.Parent!), "A collapsed project shows its workspace count beside Add workspace.");
        Require(ToolTip.GetTip(count) as string == "1 workspace", "The count's tooltip says it counts workspaces.");
        app.Click(Row(fixture).GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "ProjectExpand"));
        Until(() => WorktreePaths(app).Contains(workspace));

        foreach (var (key, modifiers) in new[] { (Avalonia.Input.Key.F10, RawInputModifiers.Shift), (Avalonia.Input.Key.Apps, RawInputModifiers.None) })
        {
            Name(fixture).Focus();
            Press(Name(fixture), key, modifiers);
            Until(() => Menu(fixture).IsOpen);
            CloseMenu(Menu(fixture));
            Until(() => Name(fixture).IsFocused);
        }

        var name = Name(fixture);
        var pointer = name.TranslatePoint(new Point(52, name.Bounds.Height / 2), app.Window)!.Value;
        app.Window.MouseMove(pointer);
        app.Window.MouseDown(pointer, MouseButton.Right); app.Window.MouseUp(pointer, MouseButton.Right);
        Until(() => Menu(fixture).IsOpen);
        Require(app.Window.AtProjectHome == false && Active(app, workspace), "Opening the project menu must not navigate.");
        var menuOrigin = Menu(fixture).TranslatePoint(default, app.Window)!.Value;
        Require(Math.Abs(menuOrigin.X - pointer.X) < 8 && Math.Abs(menuOrigin.Y - pointer.Y) < 8, $"The project menu opens at the pointer ({menuOrigin} vs {pointer}).");
        var parts = Menu(fixture).Items.Cast<object>().ToArray();
        Require(parts.Length == 7 && parts[0] is MenuItem { Header: "Copy absolute path", Icon: not null } && parts[1] is MenuItem { Header: "Start work…", Icon: not null } &&
            parts[2] is MenuItem { Header: "Open existing worktree…", Icon: not null } && parts[3] is MenuItem { Header: "Pin", Icon: not null } && parts[4] is Separator &&
            parts[5] is MenuItem { Header: "Rename…", Icon: null } && parts[6] is MenuItem { Header: "Close project…", Icon: not null },
            "Project actions stay compact: Copy absolute path, Start work, Open existing worktree, Pin, separator, Rename, Close project.");
        MenuIconAudit.Audit("project row menu", Menu(fixture));
        Press(Entry(fixture, "ProjectMenuCopyPath"), Avalonia.Input.Key.Down);
        Until(() => Entry(fixture, "ProjectMenuCopyPath").IsFocused);
        Press(Entry(fixture, "ProjectMenuCopyPath"), Avalonia.Input.Key.Down);
        Until(() => Entry(fixture, "ProjectMenuCreateWorkspace").IsFocused);
        Press(Entry(fixture, "ProjectMenuCreateWorkspace"), Avalonia.Input.Key.Down);
        Until(() => Entry(fixture, "ProjectMenuOpenExisting").IsFocused);
        Press(Entry(fixture, "ProjectMenuOpenExisting"), Avalonia.Input.Key.Down);
        Until(() => Entry(fixture, "ProjectMenuPin").IsFocused);
        Press(Entry(fixture, "ProjectMenuPin"), Avalonia.Input.Key.Down);
        Until(() => Entry(fixture, "ProjectMenuRename").IsFocused);
        Press(Entry(fixture, "ProjectMenuRename"), Avalonia.Input.Key.Down);
        Until(() => Entry(fixture, "ProjectMenuClose").IsFocused);
        CloseMenu(Menu(fixture));
        Until(() => Name(fixture).IsFocused);

        app.Click(Name(fixture), mouseButton: MouseButton.Right);
        Until(() => Menu(fixture).IsOpen);
        app.Click(Entry(fixture, "ProjectMenuCopyPath"), freshGesture: false);
        var copied = app.Window.Clipboard!.TryGetTextAsync();
        Until(() => copied.IsCompleted && !Menu(fixture).IsOpen);
        Require(copied.Result == fixture && !app.Window.AtProjectHome && Active(app, workspace),
            "Copy absolute path copies the project's path without changing the active workspace.");
        Console.WriteLine("PASS fork projects.spec.ts: project context menu copies its absolute path without changing the active workspace");
        app.Click(Name(fixture), mouseButton: MouseButton.Right);
        Until(() => Menu(fixture).IsOpen);
        CloseMenu(Menu(fixture));
        Until(() => Name(fixture).IsFocused);

        app.Click(Name(fixture), mouseButton: MouseButton.Right);
        Until(() => Menu(fixture).IsOpen);
        app.Click(Entry(fixture, "ProjectMenuCreateWorkspace"), freshGesture: false);
        var dialog = Dialog(app, "NewWorkspaceDialog");
        Press(dialog, Avalonia.Input.Key.Escape);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && Name(fixture).IsFocused);

        var second = IsolatedGit.Repository(Path.Combine(directory, "second-project"));
        AddProject(app, "Open project…", second);
        Until(() => app.Window.AtProjectHome && app.Window.ProjectRoot == second && HasWelcome(app) && WelcomeTitle(app) == "second-project");

        void CloseChoice(string project)
        {
            app.Click(Name(project), mouseButton: MouseButton.Right);
            Until(() => Menu(project).IsOpen);
            app.Click(Entry(project, "ProjectMenuClose"), freshGesture: false);
        }
        CloseChoice(second);
        var confirm = Dialog(app);
        Require(confirm.Title == "Close second-project?" && Text(confirm).Contains(
            "Removes this project from the open projects list and stops its terminals and running processes. Its repository and workspaces are kept. Reopen it from Add project → Recents.", StringComparison.Ordinal),
            "Closing a project asks for confirmation.");
        var cancel = confirm.GetLogicalDescendants().OfType<Button>().Single(button => Text(button) == "Cancel");
        Until(() => cancel.IsFocused);
        app.Click(cancel);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && Name(second).IsFocused);
        CloseChoice(second);
        Press(Dialog(app), Avalonia.Input.Key.Escape);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && Name(second).IsFocused);
        // A second window of the app observes the shared project list.
        using var observer = app.NewWindow();
        Until(() => observer.Window.AtProjectHome && HasWelcome(observer) && WelcomeTitle(observer) == "second-project");
        bool Listed(E2eWorkspace client, string project) => Controls(client).OfType<Grid>().Any(row => row.Name == "ProjectRow" && Equals(row.Tag, project));
        Require(Listed(observer, fixture) && Listed(observer, second), "The observer lists both open projects.");
        app.Window.Activate();
        // Upstream #764: Rename changes only the shown name, through the host, so every window follows it.
        app.Click(Name(second), mouseButton: MouseButton.Right);
        Until(() => Menu(second).IsOpen);
        app.Click(Entry(second, "ProjectMenuRename"), freshGesture: false);
        var rename = Dialog(app);
        var renameInput = rename.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "PathNameInput");
        Require(renameInput.Text == "second-project", "Rename starts from the shown name.");
        renameInput.Text = "Second   project";
        Until(() => renameInput.IsFocused);
        Press(renameInput, Avalonia.Input.Key.Enter);
        try { Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any()); }
        catch (InvalidOperationException) { throw new InvalidOperationException("Rename dialog stayed: " + string.Join(" | ", rename.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text))); }
        bool Shown(E2eWorkspace client, string text) => Controls(client).OfType<Button>()
            .Any(button => button.Name == "ProjectName" && Equals(button.Tag, second) && AutomationProperties.GetName(button) == text);
        Until(() => Shown(app, "Second project") && Shown(observer, "Second project") && app.Workbench.State.Current.ProjectName(second) == "Second project");
        Require(Directory.Exists(second) && app.Workbench.State.Current.Projects.Contains(second), "Renaming keeps the project's path and identity.");
        Console.WriteLine("PASS upstream projects.spec.ts (#764): renaming a project from its context menu updates every window and keeps its path");
        CloseChoice(second);
        confirm = Dialog(app);
        app.Click(confirm.GetLogicalDescendants().OfType<Button>().Single(button => Text(button) == "Close project"));
        Until(() => !Controls(app).OfType<Grid>().Any(row => row.Name == "ProjectRow" && Equals(row.Tag, second)));
        Until(() => app.Window.AtProjectHome && app.Window.ProjectRoot == fixture && HasWelcome(app) && WelcomeTitle(app) == "sample-project");
        Require(app.Tabs.Count == 0, "Closing the active project shows the next project's home.");
        Until(() => Name(fixture).IsFocused);
        Until(() => !Listed(observer, second) && observer.Window.AtProjectHome && observer.Window.ProjectRoot == fixture &&
            HasWelcome(observer) && WelcomeTitle(observer) == "sample-project");

        CloseChoice(fixture);
        confirm = Dialog(app);
        app.Click(confirm.GetLogicalDescendants().OfType<Button>().Single(button => Text(button) == "Close project"));
        Until(() => !Controls(app).OfType<Grid>().Any(row => row.Name == "ProjectRow") && HasWelcome(app) && WelcomeTitle(app) == "tereditor");
        Until(() => app.Find<Button>("AddProjectMenu").IsFocused);
        Until(() => !Controls(observer).OfType<Grid>().Any(row => row.Name == "ProjectRow") && HasWelcome(observer) && WelcomeTitle(observer) == "tereditor");
        Require(terminalViews.All(view => view.Backend is null), "Closing a project disposes its cached terminal views in inactive workspaces.");

        var add = app.Find<Button>("AddProjectMenu");
        app.Click(add);
        Until(() => add.ContextMenu!.IsOpen);
        var recents = add.ContextMenu!.Items.OfType<MenuItem>().Where(item => item.Name == "RecentProject").ToArray();
        Require(recents.Any(item => Equals(item.Tag, fixture)) && recents.Any(item => Equals(item.Tag, second)), "Closed projects appear under Recents.");
        app.Click(recents.Single(item => Equals(item.Tag, fixture)), freshGesture: false);
        Until(() => app.Window.AtProjectHome && app.Window.ProjectRoot == fixture && HasWelcome(app) && WelcomeTitle(app) == "sample-project");
        Require(app.Tabs.Count == 0, "Reopening lands on Project Home.");
        Until(() => WorktreePaths(app).Contains(workspace));
        Until(() => Listed(observer, fixture) && !Listed(observer, second));
        var reopen = app.Window.OpenProjectAsync(workspace);
        Until(() => reopen.IsCompleted && app.Terminals.StartedIn(workspace) == started + 1);
        reopen.GetAwaiter().GetResult();
        GoProjectHome(app);

        // tereditor regression: a project whose folder was deleted leaves the rail on the next re-sync (window activation), unasked.
        var deleted = IsolatedGit.Repository(Path.Combine(directory, "deleted-project"));
        AddProject(app, "Open project…", deleted);
        Until(() => app.Window.ProjectRoot == deleted && Listed(app, deleted));
        Directory.Delete(deleted, recursive: true);
        app.Window.Activate();
        Until(() => !Listed(app, deleted));
        Require(!Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any(), "A project whose folder is gone leaves the rail without asking.");
        Console.WriteLine("PASS project context actions: close/reopen retains repositories and saved tabs across clients and releases terminals");
    }
}