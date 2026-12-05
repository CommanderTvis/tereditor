using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Blueprint;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

/// <summary>A project without Git starts Blueprint from its empty Default workspace, and the screen names no branch, change or worktree it lacks.</summary>
internal static class BlueprintWithoutGitChecks
{
    internal static void Run(string root)
    {
        var directory = Path.Combine(root, "blueprint-without-git");
        EmptyFolder(Path.Combine(directory, "empty"));
        FolderWithFiles(Path.Combine(directory, "files"));
        UnbornRepository(Path.Combine(directory, "unborn"));
        GitProject(Path.Combine(directory, "git"));
    }

    private static string Center(E2eWorkspace app) => Text(app.Find<StackPanel>("WorkspacePlaceholder"));

    private static bool Has(E2eWorkspace app, string name) =>
        app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == name && control.IsVisible);

    private static void RequireTexts(string center, string label)
    {
        Require(center.Contains("DEFAULT WORKSPACE", StringComparison.Ordinal) && center.Contains("Open file", StringComparison.Ordinal), label + ": the center names the workspace and offers Open file.");
        Require(!center.Contains("worktree", StringComparison.OrdinalIgnoreCase) && !center.Contains("changes", StringComparison.OrdinalIgnoreCase) && !center.Contains("branch", StringComparison.OrdinalIgnoreCase),
            label + ": no words about changes, branches or worktrees.");
        Require(!center.Split('\n').Any(line => line.Trim() is "on" || line.StartsWith("on ", StringComparison.Ordinal)), label + ": no dangling \"on\" line.");
        Require(center.Contains("Files and terminals run directly in your project folder.", StringComparison.Ordinal), label + ": the center says where work runs.");
    }

    private static void NoGit(string project, string label)
    {
        using var app = new E2eWorkspace(project, openFiles: false);
        Until(() => app.Workbench.PluginRegistry.Active.Contains("blueprint") && app.Window.WorkspaceMounted);
        var launches = new List<LauncherCommandOptions>();
        app.Workbench.PluginRegistry.AddLauncher("fixture", new("claude", "Fixture author", "terminal", options => { launches.Add(options); return ":"; }, () => new(true)));
        Until(() => Has(app, "ProjectDraftBlueprint"));
        Require(!Has(app, "WorkspaceReadyBranch"), label + ": the branch line is hidden.");
        var center = Center(app);
        RequireTexts(center, label);
        Require(center.Contains("Draft a blueprint", StringComparison.Ordinal), label + ": the button is labeled.");
        Require(!app.Find<Border>("BranchSegment").IsVisible && !Controls(app).Any(control => control.Name == "WorkspaceItem" && control.IsVisible),
            label + ": no branch segment in the top bar and no Default row in the rail.");
        app.Click(ProjectName(app, project));
        Settle(300);
        Require(!app.Window.AtProjectHome && app.Window.WorkspaceRoot == project,
            label + ": the project's row opens its Default workspace, not Project Home, so the center is where work starts.");
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginEnabled("blueprint", false)]));
        Until(() => !Has(app, "ProjectDraftBlueprint") && !Has(app, "WorkspaceReadyActions"));
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginEnabled("blueprint", true)]));
        Until(() => Has(app, "ProjectDraftBlueprint") && Has(app, "WorkspaceReadyActions"));
        var worktrees = app.Window.Layout.State.Workspaces.Count;
        string[] Siblings() => [.. Directory.GetDirectories(Path.GetDirectoryName(project)!).Order()];
        var before = Siblings();
        app.Click(app.Find<Button>("ProjectDraftBlueprint"));
        var dialog = Dialog(app, "BlueprintStart");
        T Find<T>(string name) where T : Control => dialog.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
        Find<TextBox>("Brief").Text = "A tool without Git.";
        app.Click(Find<Button>("BlueprintStart"));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Contains(dialog) && launches.Count == 1 &&
            app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "Blueprint"));
        var pending = app.Workbench.Plugins!.CallAsync(new("blueprint", BlueprintContract.Get.Name, new BlueprintScope(project), "no-git-check")).AsTask();
        Until(() => pending.IsCompleted);
        var state = PluginJson.Convert<BlueprintChangedPayload>(pending.GetAwaiter().GetResult()).State;
        Require(state is { Source: BlueprintIdea { Brief: "A tool without Git." }, Author: BlueprintTerminalAuthor { TabKey: "blueprint-author" } } && app.Window.WorkspaceRoot == project && !app.Window.AtProjectHome,
            label + ": starting records the idea and a visible author in the Default workspace.");
        Require(!Directory.Exists(Path.Combine(project, ".git")) && !File.Exists(Path.Combine(project, ".git")), label + ": starting creates no repository.");
        Require(app.Window.Layout.State.Workspaces.Count == worktrees && Siblings().SequenceEqual(before),
            label + ": starting creates no worktree or sibling folder.");
        Console.WriteLine($"PASS Blueprint without Git ({label}): a labeled button in the empty Default workspace starts it with no repository, branch or worktree");

        // Project Home keeps its card and stops promising changes.
        var opening = app.Window.OpenProjectHomeAsync(project);
        Until(() => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        Until(() => Has(app, "ProjectDraftBlueprint") && HasWelcome(app));
        string Home() => string.Join("\n", app.Find<WrapPanel>("WelcomeCards").Children.Where(card => card.IsVisible)
            .SelectMany(card => card.GetLogicalDescendants().OfType<TextBlock>().Select(text => text.Text)));
        Until(() => Home().Contains("Files and terminals run directly in your project folder.", StringComparison.Ordinal));
        var home = Home();
        Require(home.Contains("Draft a blueprint", StringComparison.Ordinal) && !home.Contains("Changes", StringComparison.Ordinal) && !home.Contains("Create workspace", StringComparison.Ordinal),
            label + ": Project Home offers the same card and no wording about changes: " + home);

        // Blueprint off: no button in either place.
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginEnabled("blueprint", false)]));
        Until(() => !Has(app, "ProjectDraftBlueprint") && !Has(app, "WorkspaceDraftBlueprint"));
        Console.WriteLine($"PASS Blueprint without Git ({label}): Project Home matches and Blueprint off removes the button");
    }

    private static void EmptyFolder(string project)
    {
        Directory.CreateDirectory(project);
        NoGit(project, "empty folder");
    }

    private static void FolderWithFiles(string project)
    {
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "notes.md"), "# Notes\n");
        File.WriteAllText(Path.Combine(project, "main.py"), "print('hi')\n");
        NoGit(project, "folder with files");
    }

    private static void UnbornRepository(string project)
    {
        Directory.CreateDirectory(project);
        IsolatedGit.Run(project, "init", "-b", "main");
        using var app = new E2eWorkspace(project, openFiles: false);
        Until(() => app.Workbench.PluginRegistry.Active.Contains("blueprint") && app.Window.WorkspaceMounted);
        Until(() => Has(app, "WorkspaceReadyNote") && Text(app.Find<StackPanel>("WorkspacePlaceholder")).Contains("worktrees", StringComparison.Ordinal));
        var center = Center(app);
        Require(!center.Split('\n').Any(line => line.Trim() == "on"), "Git repository without a commit: no dangling \"on\" line.");
        Require(!Has(app, "WorkspaceReadyActions"), "Git repository without a commit: the center keeps its Git layout.");
        var launches = new List<LauncherCommandOptions>();
        app.Workbench.PluginRegistry.AddLauncher("fixture", new("claude", "Fixture author", "terminal", options => { launches.Add(options); return ":"; }, () => new(true)));
        var opening = app.Window.OpenProjectHomeAsync(project);
        Until(() => opening.IsCompleted);
        opening.GetAwaiter().GetResult();
        Until(() => Has(app, "ProjectDraftBlueprint") && HasWelcome(app));
        app.Click(app.Find<Button>("ProjectDraftBlueprint"));
        var dialog = Dialog(app, "BlueprintStart");
        dialog.GetLogicalDescendants().OfType<TextBox>().Single(box => box.Name == "Brief").Text = "An idea in a new repository.";
        app.Click(dialog.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "BlueprintStart"));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Contains(dialog) && launches.Count == 1);
        Require(Directory.GetFiles(Path.Combine(project, ".git", "refs", "heads")).Length == 0 && !Directory.Exists(Path.Combine(project, ".git", "worktrees")),
            "Git repository without a commit: starting Blueprint makes no commit, branch or worktree.");
        Console.WriteLine("PASS Blueprint without Git (repository without a commit): the center keeps its Git wording and shows no empty branch line");
    }

    private static void GitProject(string project)
    {
        IsolatedGit.Repository(project);
        using var app = new E2eWorkspace(project, openFiles: false);
        Until(() => app.Window.WorkspaceMounted && app.Find<TextBlock>("BranchLabel").Text == "main");
        Until(() => Center(app).Contains("on main", StringComparison.Ordinal));
        var center = Center(app);
        Require(center.Contains("Files, changes, and worktrees run directly in your project folder.", StringComparison.Ordinal) && !Has(app, "WorkspaceReadyActions"),
            "Git project: the center is unchanged and gets no start card.");
        GoProjectHome(app);
        Until(() => Has(app, "ProjectDraftBlueprint"));
        Console.WriteLine("PASS Blueprint without Git (Git project): the center is unchanged and Project Home keeps its Blueprint card");
    }
}