using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;

using Tereditor.Plugins.Api.UI;
using Tereditor.UI.State;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks.E2E;

internal static class NewWorkspaceE2E
{
    internal static void Run(string root)
    {
        using var git = new IsolatedGit(Path.Combine(root, "new-workspace-git"));
        ListsAndCreates(Path.Combine(root, "new-workspace-dialog"));
        StartingPrompt(Path.Combine(root, "new-workspace-prompt"), false);
        StartingPrompt(Path.Combine(root, "folder-prompt"), true);
        TerminalCommand(Path.Combine(root, "new-workspace-command"));
        EditedName(Path.Combine(root, "new-workspace-name"));
        FolderMode(Path.Combine(root, "new-workspace-folder"));
        EnterCreates(Path.Combine(root, "new-workspace-enter"));
        FetchFailure(Path.Combine(root, "new-workspace-fetch-failure"));
        RemoteGroups(Path.Combine(root, "new-workspace-remotes"));
        StalePrefetch(Path.Combine(root, "new-workspace-stale"));
        MissingPrefetch(Path.Combine(root, "new-workspace-missing"));
        MissingUnavailableBase(Path.Combine(root, "new-workspace-missing-unavailable"));
    }

    private static void TerminalCommand(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var dialog = OpenNewWorkspaceDialog(app);
        app.Click(Named<ToggleButton>(dialog, "WsLauncherTerminal"), freshGesture: false);
        var command = Named<TextBox>(dialog, "WsCommand");
        Require(command.IsVisible && !Named<TextBox>(dialog, "WsPrompt").IsEnabled, "Terminal offers a shell command without an agent prompt.");
        command.Text = "echo start-command-check";
        app.Click(Named<ToggleButton>(dialog, "WsLauncherNone"), freshGesture: false);
        app.Click(Named<ToggleButton>(dialog, "WsLauncherTerminal"), freshGesture: false);
        Require(command.Text == "echo start-command-check", "Switching launchers preserves the shell command draft.");
        app.Click(Create(dialog), freshGesture: false);
        Until(() => app.Terminals.Views.Any(terminal => terminal.Text.Contains("start-command-check", StringComparison.Ordinal)));
        Console.WriteLine("PASS Start work custom terminal command and preserved draft");
    }

    private static void StartingPrompt(string directory, bool inFolder)
    {
        using var app = OpenFixtureProject(directory);
        var launches = new List<LauncherCommandOptions>();
        app.Workbench.PluginRegistry.AddLauncher("prompt-fixture", new("prompt-check", "Test agent", "terminal", options =>
        {
            launches.Add(options); return "echo prompt-fixture" + (options.InitialPrompt is { } text ? " " + Tereditor.Plugins.Codex.CodexLaunch.ShellQuote(text) : "")
            + string.Concat(options.Images.Select(image => " " + Tereditor.Plugins.Codex.CodexLaunch.ShellQuote(image)));
        }, () => new(true)));
        var dialog = OpenNewWorkspaceDialog(app);
        var prompt = Named<TextBox>(dialog, "WsPrompt");
        Require(!prompt.IsEnabled && prompt.PlaceholderText == "What do you want to work on?",
            "Nothing must disable the starting prompt.");
        app.Click(Named<ToggleButton>(dialog, "WsLauncher_prompt-check"), freshGesture: false);
        Require(prompt.IsEnabled && prompt.IsFocused, "Selecting an agent enables and focuses the prompt.");
        var imageFields = dialog.GetLogicalDescendants().OfType<Tereditor.UI.Panels.WorkspacePromptFields>().Single();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGP4DwQACfsD/fteaysAAAAASUVORK5CYII=");
        using var bitmap = new Bitmap(new MemoryStream(png));
        var clipboardWrite = dialog.Clipboard!.SetBitmapAsync(bitmap);
        Until(() => clipboardWrite.IsCompleted);
        Press(prompt, Key.V, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        Until(() => imageFields.Images.Count == 1 && !imageFields.IsPasting);
        Require(imageFields.Images.Count == 1, "Pasted images are held in the dialog draft.");
        app.Click(Named<WrapPanel>(dialog, "WsImages").GetLogicalDescendants().OfType<Button>().Single(), freshGesture: false);
        Require(imageFields.Images.Count == 0, "Removing an image discards its draft attachment.");
        imageFields.AddImage(png);
        prompt.Text = "  Fix 'quoted' paths & $variables";
        Require(Named<TextBox>(dialog, "WsName").Text!.StartsWith("workspace-", StringComparison.Ordinal), "The task must not be copied into the workspace name.");
        prompt.CaretIndex = prompt.Text.Length;
        Press(prompt, Key.Enter, RawInputModifiers.Shift);
        Require(dialog.IsShown() && prompt.Text!.Contains('\n'), "Shift+Enter inserts a newline without submitting.");
        prompt.Text += "and preserve Unicode: café  ";
        var expected = prompt.Text.Trim();
        app.Click(Named<ToggleButton>(dialog, "WsLauncherNone"), freshGesture: false);
        Require(!prompt.IsEnabled && prompt.Text.Trim() == expected, "Nothing preserves the disabled draft.");
        app.Click(Named<ToggleButton>(dialog, "WsLauncher_prompt-check"), freshGesture: false);
        app.Click(Named<ToggleButton>(dialog, "WsTargetDefault"), freshGesture: false);
        if (!inFolder) app.Click(Named<ToggleButton>(dialog, "WsTargetWorktree"), freshGesture: false);
        Require(prompt.Text.Trim() == expected, "Changing targets preserves the prompt.");
        Named<TextBox>(dialog, "WsCommand").Text = "echo edited-agent-command";
        launches.Clear();
        prompt.Focus();
        Press(prompt, Key.Enter);
        Until(() => launches.Count == 1);
        Until(() => app.Terminals.Views.Any(terminal => terminal.Text.Contains("edited-agent-command", StringComparison.Ordinal)));
        Require(launches[0].Images.Count == 1 && File.ReadAllBytes(launches[0].Images[0]).SequenceEqual(png), "The launched agent receives host-stored images.");
        // A generated workspace's opening prompt also asks the agent to title it; a project-folder launch passes the prompt as typed.
        Require(inFolder ? launches[0].InitialPrompt == expected
            : launches[0].InitialPrompt is { } opening && opening.StartsWith(expected + "\n\n", StringComparison.Ordinal) && opening.Contains("`set_title`", StringComparison.Ordinal),
            "The selected agent must receive the trimmed multiline prompt.");
        Require(inFolder ? app.Window.WorkspaceRoot == app.Window.ProjectRoot : app.Window.WorkspaceRoot != app.Window.ProjectRoot,
            "The agent must start in the selected workspace target.");
        if (!inFolder)
        {
            Require(Git(app.Window.WorkspaceRoot, "branch", "--show-current").StartsWith("workspace-", StringComparison.Ordinal),
                "An untouched workspace keeps its generated name until the agent titles it.");
        }
        dialog = OpenNewWorkspaceDialog(app);
        Require(string.IsNullOrEmpty(Named<TextBox>(dialog, "WsPrompt").Text), "A new dialog starts with an empty prompt.");
        app.Click(Named<ToggleButton>(dialog, "WsLauncher_prompt-check"), freshGesture: false);
        var nextPrompt = Named<TextBox>(dialog, "WsPrompt");
        var nextName = Named<TextBox>(dialog, "WsName");
        var fallback = nextName.Text;
        nextPrompt.Text = "\n  Fix   another task\nwith details";
        Require(nextName.Text == fallback, "The prompt does not substitute for AI naming.");
        nextPrompt.Text = string.Concat(Enumerable.Repeat("😀", 70));
        Require(nextName.Text == fallback, "Long prompts do not become workspace names.");
        nextPrompt.Text = "  ";
        Require(nextName.Text == fallback, "An empty prompt restores the host's suggested name.");
        nextName.Text = "My chosen name";
        nextPrompt.Text = "Another task";
        Require(nextName.Text == "My chosen name", "A manual name wins over the prompt.");
        nextPrompt.Text = "  ";
        app.Click(Named<ToggleButton>(dialog, "WsTargetDefault"), freshGesture: false);
        launches.Clear();
        app.Click(Create(dialog), freshGesture: false);
        Until(() => launches.Count == 1);
        Require(launches[0].InitialPrompt is null, "Blank prompts are omitted from launcher options.");
        Console.WriteLine($"PASS starting prompt: {(inFolder ? "folder" : "worktree")}, launcher options, draft preservation and keyboard submission");
    }

    private static (string Root, string Repo, string Origin) SeedRemoteProject(string directory, bool withUpstream = false)
    {
        var repo = Path.Combine(directory, "repo");
        var origin = Path.Combine(directory, "origin.git");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "base\n");
        Git(repo, "add", "README.md");
        Git(repo, "commit", "-m", "base");
        Git(directory, "init", "--bare", "-b", "main", origin);
        Git(repo, "remote", "add", "origin", origin);
        Git(repo, "push", "origin", "main");
        Git(repo, "fetch", "origin");
        Git(repo, "remote", "set-head", "origin", "main");
        if (withUpstream)
        {
            var upstream = Path.Combine(directory, "upstream.git");
            Git(directory, "init", "--bare", "-b", "trunk", upstream);
            Git(repo, "remote", "add", "upstream", upstream);
            Git(repo, "push", "upstream", "main:trunk");
            Git(repo, "fetch", "upstream");
            Git(repo, "remote", "set-head", "upstream", "trunk");
        }
        return (directory, repo, origin);
    }

    private static Window OpenPickedProjectWorkspaceDialog(E2eWorkspace app, string repo)
    {
        AddProject(app, "Open project…", repo);
        Until(() => app.Window.AtProjectHome && app.Window.ProjectRoot == repo && Buttons(app).Any(button => button.Name == "ProjectName"));
        return OpenNewWorkspaceDialog(app);
    }

    private static string? RefOid(string repo, string reference)
    {
        try { return Git(repo, "rev-parse", "--verify", reference); }
        catch (InvalidOperationException) { return null; }
    }

    private static string Heading(Window dialog) => Named<TextBlock>(dialog, "DialogHeading").Text!;
    private static string Description(Window dialog) => Named<TextBlock>(dialog, "DialogExplanation").Text!;
    private static Button Create(Window dialog) => Named<Button>(dialog, "WsCreate");
    private static Button Picker(Window dialog) => Named<Button>(dialog, "WsBranchPicker");

    private static StackPanel OpenBranchPicker(E2eWorkspace app, Window dialog)
    {
        var picker = Picker(dialog);
        app.Click(picker, freshGesture: false);
        Until(() => picker.Flyout is Flyout { IsOpen: true });
        var presenter = Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<FlyoutPresenter>((Control)((Flyout)picker.Flyout!).Content!);
        Require(Equals(presenter?.Background, Tereditor.Plugins.UI.Kit.Ui.Elevated),
            $"The branch picker's popup takes the app theme's surface, not Fluent's system variant (was {presenter?.Background}).");
        return (StackPanel)((StackPanel)((Flyout)picker.Flyout!).Content!).Children.OfType<ScrollViewer>().Single().Content!;
    }

    private static TextBox Search(E2eWorkspace app, Window dialog) =>
        ((StackPanel)((Flyout)Picker(dialog).Flyout!).Content!).Children.OfType<TextBox>().Single();

    private static Button[] Options(StackPanel options) => options.Children.OfType<Button>().Where(button => button.Name == "BranchOption").ToArray();

    private static void ListsAndCreates(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var dialog = OpenNewWorkspaceDialog(app);
        Require(Heading(dialog) == "Start work" && Description(dialog).Contains("A separate git worktree on its own new branch", StringComparison.Ordinal),
            "The dialog must explain a worktree workspace under its constant title.");
        Require(Named<ToggleButton>(dialog, "WsTargetWorktree").IsChecked == true, "The worktree target is the default.");
        var presenter = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(Named<ToggleButton>(dialog, "WsTargetWorktree"))
            .OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(item => item.Name == "PART_ContentPresenter");
        Require(Equals(presenter.Background, Tereditor.Plugins.UI.Kit.Ui.PrimaryMuted) &&
            Equals(presenter.BorderBrush, Tereditor.Plugins.UI.Kit.Ui.Accent),
            "The selected target must have an accent outline and its own fill, distinct from hover.");
        app.Click(Named<ToggleButton>(dialog, "WsTargetDefault"), freshGesture: false);
        Require(Heading(dialog) == "Start work" && Description(dialog).Contains("No isolation", StringComparison.Ordinal) &&
            !Picker(dialog).IsVisible && Text(Create(dialog)).Contains("Start", StringComparison.Ordinal),
            "The project-folder target has no branch picker and starts in place.");
        var current = Named<TextBlock>(dialog, "WsCurrentBranch");
        Require(current.IsVisible && current.Text == "On main", "Folder mode must say which branch the work lands on.");
        app.Click(Named<ToggleButton>(dialog, "WsTargetWorktree"), freshGesture: false);
        Require(Heading(dialog) == "Start work" && Description(dialog).Contains("A separate git worktree on its own new branch", StringComparison.Ordinal) &&
            Picker(dialog).IsVisible && !current.IsVisible && Text(Create(dialog)).Contains("Create", StringComparison.Ordinal),
            "Returning to the worktree target restores the branch picker.");
        Require(Text(Named<StackPanel>(dialog, "WsProjectPicker")).Contains("sample-project", StringComparison.Ordinal), "The dialog names its project.");
        Require(Named<TextBox>(dialog, "WsName").Text == "workspace-1", "The name field shows the host's next free name.");
        Require(Text(Picker(dialog)).Contains("From", StringComparison.Ordinal) && Text(Picker(dialog)).Contains("main", StringComparison.Ordinal),
            "The branch picker starts from main.");

        var options = OpenBranchPicker(app, dialog);
        var main = Options(options).SingleOrDefault(option => Equals(option.Tag, "main"));
        Require(main is not null && Text(main).Contains("default", StringComparison.Ordinal), "main is listed as the default branch.");
        Require(!Options(options).Any(option => Equals(option.Tag, "origin")), "No stray origin entry may be listed.");
        var search = Search(app, dialog);
        Require(search.PlaceholderText == "Search branches…", "The branch search must be labeled.");
        Settle(100);
        var popup = (StackPanel)search.Parent!;
        Require(Math.Abs(search.Bounds.Width - popup.Bounds.Width) < 1 && Math.Abs(search.Bounds.X) < 1,
            "Branch search must fill the popup and align with its left edge.");
        search.Text = "zzz-no-such-branch";
        Until(() => Options(options).Length == 0 && Text(options).Contains("No branches found.", StringComparison.Ordinal));
        search.Text = "main";
        Until(() => Options(options).Any(option => Equals(option.Tag, "main")));
        Press(search, Avalonia.Input.Key.Escape);
        Until(() => Picker(dialog).Flyout is Flyout { IsOpen: false });
        Require(dialog.IsShown(), "Escape in the branch picker closes only the picker.");
        Press(dialog, Avalonia.Input.Key.Escape);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any());
        Require(!WorktreePaths(app).Any(), "Canceling must not create a workspace.");

        dialog = OpenNewWorkspaceDialog(app);
        app.Click(Create(dialog));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && WorktreePaths(app).Count() == 1);
        var workspace = WorktreePaths(app).Single();
        Until(() => Active(app, workspace));
        Require(app.Find<TextBlock>("ProjectLabel").Text == "sample-project",
            "The scope context names the project.");
        Until(() => Text(app.Find<StackPanel>("WorkspacePlaceholder")).Contains("from main", StringComparison.Ordinal));
        var tip = ToolTip.GetTip(app.Find<TextBlock>("WorkspaceReadyBranch")) as string ?? "";
        Require(tip.Contains("cut from main", StringComparison.Ordinal) && tip.Contains("measured against it", StringComparison.Ordinal),
            "Hovering \"from main\" must say what it means.");
        Console.WriteLine("PASS upstream new-workspace.spec.ts: the dialog lists local branches (no stray origin) and creates a worktree");
    }

    private static void EditedName(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var dialog = OpenNewWorkspaceDialog(app);
        var name = Named<TextBox>(dialog, "WsName");
        Require(name.Text == "workspace-1", "The name field starts on the suggestion.");
        name.Text = "Login Rework";
        app.Click(Create(dialog), freshGesture: false);
        try { Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && WorktreePaths(app).Count() == 1); }
        catch (InvalidOperationException error)
        {
            var windows = string.Join(", ", Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Select(window => window.Title));
            var paths = string.Join(", ", WorktreePaths(app));
            var toast = app.Window.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(control => control.Name == "GestureToastMessage")?.Text;
            throw new InvalidOperationException($"Edited workspace did not settle: owned windows [{windows}], rail worktrees [{paths}], active workspace {app.Window.WorkspaceRoot}, notice {toast}.", error);
        }
        Until(() => ItemText(app, app.Window.WorkspaceRoot, "WorkspaceName") == "Login Rework");
        Require(Git(WorktreePaths(app).Single(), "branch", "--show-current") == "login-rework",
            "The entered workspace name must also name its Git branch.");
        dialog = OpenNewWorkspaceDialog(app);
        Require(Named<TextBox>(dialog, "WsName").Text == "workspace-2", "The next dialog suggests the next free name.");
        Named<TextBox>(dialog, "WsName").Text = "Login Rework!";
        app.Click(Create(dialog), freshGesture: false);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && WorktreePaths(app).Count() == 2);
        Until(() => ItemText(app, app.Window.WorkspaceRoot, "WorkspaceName") == "Login Rework!");
        Require(Git(app.Window.WorkspaceRoot, "branch", "--show-current") == "login-rework-2",
            "Names that normalize to an existing branch must receive a unique suffix.");
        Console.WriteLine("PASS upstream new-workspace.spec.ts: an edited name names the worktree, and the placeholder leaves naming to the host");
    }

    private static void FolderMode(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var dialog = OpenNewWorkspaceDialog(app);
        app.Click(Named<ToggleButton>(dialog, "WsTargetDefault"), freshGesture: false);
        Require(Text(Create(dialog)).Contains("Start", StringComparison.Ordinal), "The folder target starts in place.");
        app.Click(Create(dialog), freshGesture: false);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && Active(app, app.Root) && !HasWelcome(app));
        Require(!WorktreePaths(app).Any(), "Starting in the project folder must not create a worktree.");
        Console.WriteLine("PASS upstream new-workspace.spec.ts: folder-mode Start with an empty prompt lands in a fresh chat in the Default workspace");
    }

    private static void EnterCreates(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var dialog = OpenNewWorkspaceDialog(app);
        Press(dialog, Avalonia.Input.Key.Enter);
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && WorktreePaths(app).Count() == 1);
        Until(() => Active(app, WorktreePaths(app).Single()));
        Console.WriteLine("PASS upstream new-workspace.spec.ts: Enter in the prompt creates; Shift+Enter inserts a newline");
    }

    private static void FetchFailure(string directory)
    {
        var source = IsolatedGit.Repository(Path.Combine(directory, "source"));
        var remote = Path.Combine(directory, "dangling-head-remote.git");
        var repo = Path.Combine(directory, "dangling-head-fixture");
        Directory.CreateDirectory(remote);
        Git(remote, "init", "--bare", "-b", "main");
        Git(source, "push", remote, "main");
        Git(directory, "clone", remote, repo);
        Git(repo, "remote", "set-head", "origin", "main");
        Directory.Delete(remote, true);
        using var app = OpenFresh(directory);
        var dialog = OpenPickedProjectWorkspaceDialog(app, repo);
        Require(Text(Picker(dialog)).Contains("origin/main", StringComparison.Ordinal), "The default base is the remote default branch.");
        var cached = Git(repo, "rev-parse", "refs/remotes/origin/main");
        app.Click(Create(dialog));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && WorktreePaths(app).Count() == 1);
        var workspace = WorktreePaths(app).Single();
        Until(() => Active(app, workspace));
        Require(Git(workspace, "rev-parse", "HEAD") == cached,
            "A failed fetch must still create from a tracking ref already present locally.");
        Console.WriteLine("PASS workspace creation uses the cached remote base after a failed fetch");
    }

    private static void RemoteGroups(string directory)
    {
        var (_, repo, _) = SeedRemoteProject(directory, true);
        Git(repo, "branch", "feature/" + new string('w', 70));
        var app = OpenFresh(directory);
        var dialog = OpenPickedProjectWorkspaceDialog(app, repo);
        var options = OpenBranchPicker(app, dialog);
        Settle(100);
        var search = Search(app, dialog);
        var popup = (StackPanel)search.Parent!;
        Require(popup.Bounds.Width > 400 && Math.Abs(search.Bounds.Width - popup.Bounds.Width) < 1 && Math.Abs(search.Bounds.X) < 1,
            "Long branches must widen the search field without introducing a centered offset.");
        var headings = options.Children.OfType<TextBlock>().Where(text => text.Name == "BranchGroup").Select(text => text.Text).ToArray();
        Button RemoteToggle(string remote) => options.Children.OfType<Button>().Single(button => button.Name == "RemoteGroupToggle" && Equals(button.Tag, remote));
        Require(headings.Contains("Remote") && headings.Contains("Local") && RemoteToggle("origin") is not null && RemoteToggle("upstream") is not null,
            "The picker groups branches under Local, Remote and each host-supplied remote: " + string.Join(",", headings));
        app.Click(RemoteToggle("upstream"), freshGesture: false);
        Until(() => !Options(options).Any(option => Equals(option.Tag, "upstream/trunk")));
        Picker(dialog).Flyout!.Hide();
        options = OpenBranchPicker(app, dialog);
        Require(!Options(options).Any(option => Equals(option.Tag, "upstream/trunk")) && Options(options).Any(option => Equals(option.Tag, "origin/main")),
            "A collapsed remote stays collapsed when the picker reopens, and only that remote collapses.");
        app.Click(RemoteToggle("upstream"), freshGesture: false);
        Until(() => Options(options).Any(option => Equals(option.Tag, "upstream/trunk")));
        app.Click(RemoteToggle("origin"), freshGesture: false);
        Until(() => !Options(options).Any(option => Equals(option.Tag, "origin/main")));
        Require(app.Workbench.Profile.Data.CollapsedRemotes.SetEquals(["origin"]), "The collapsed remotes are remembered in the profile.");
        app.Click(RemoteToggle("origin"), freshGesture: false);
        Until(() => Options(options).Any(option => Equals(option.Tag, "origin/main")));
        var origin = Options(options).Single(option => Equals(option.Tag, "origin/main"));
        Require(Text(origin).Contains("main", StringComparison.Ordinal) && !Text(origin).Contains("origin/", StringComparison.Ordinal),
            "Remote options show the branch name under their remote.");
        var upstream = Options(options).Single(option => Equals(option.Tag, "upstream/trunk"));
        Require(Text(upstream).Contains("trunk", StringComparison.Ordinal) && !Text(upstream).Contains("upstream/", StringComparison.Ordinal),
            "Remote options show the branch name under their remote.");
        Search(app, dialog).Text = "upstream/trunk";
        Until(() => Options(options).Length == 1);
        app.Click(Options(options).Single(), freshGesture: false);
        Until(() => Picker(dialog).Flyout is Flyout { IsOpen: false } && Text(Picker(dialog)).Contains("upstream/trunk", StringComparison.Ordinal));
        var workspace = CreateWorkspaceViaDialog(app);
        Require(Git(workspace, "rev-parse", "HEAD") == Git(repo, "rev-parse", "refs/remotes/upstream/trunk"),
            "The workspace must start from the selected ref.");
        app.Dispose();
        Require(new ProfileStore(Path.Combine(directory, "scratch") + "-profile").Data.GitSelections[workspace].Target == "upstream/trunk",
            "The workspace must record its base.");
        Console.WriteLine("PASS upstream new-workspace.spec.ts: the branch picker groups by host-supplied remotes and creates from the selected ref; branch-list.spec.ts: a remote group collapses and stays collapsed");
    }

    private static void StalePrefetch(string directory)
    {
        var (root, repo, origin) = SeedRemoteProject(directory);
        var oldSha = Git(repo, "rev-parse", "refs/remotes/origin/main");
        var writer = Path.Combine(root, "writer");
        Git(root, "clone", origin, writer);
        File.WriteAllText(Path.Combine(writer, "README.md"), "new\n");
        Git(writer, "add", "README.md");
        Git(writer, "commit", "-m", "new");
        Git(writer, "push", "origin", "main");
        var newSha = Git(writer, "rev-parse", "HEAD");
        Require(newSha != oldSha, "The writer must advance origin.");
        using var app = OpenFresh(directory);
        var dialog = OpenPickedProjectWorkspaceDialog(app, repo);
        Require(Text(Picker(dialog)).Contains("origin/main", StringComparison.Ordinal), "The default base is origin/main.");
        Until(() => RefOid(repo, "refs/remotes/origin/main") == newSha);
        Press(dialog, Avalonia.Input.Key.Escape);
        Console.WriteLine("PASS upstream new-workspace.spec.ts: opening New Workspace prefetches a stale default before create");
    }

    private static void MissingPrefetch(string directory)
    {
        var (_, repo, _) = SeedRemoteProject(directory);
        var expected = Git(repo, "rev-parse", "HEAD");
        Git(repo, "update-ref", "-d", "refs/remotes/origin/main");
        using var app = OpenFresh(directory);
        var dialog = OpenPickedProjectWorkspaceDialog(app, repo);
        Require(RefOid(repo, "refs/remotes/origin/main") is not null || !Text(Picker(dialog)).Contains("origin/main", StringComparison.Ordinal),
            "A dangling origin/HEAD must not select a nonexistent branch.");
        Until(() => RefOid(repo, "refs/remotes/origin/main") == expected && Text(Picker(dialog)).Contains("origin/main", StringComparison.Ordinal));
        Press(dialog, Avalonia.Input.Key.Escape);
        Console.WriteLine("PASS upstream new-workspace.spec.ts: opening New Workspace prefetches a missing default tracking ref");
    }

    private static void MissingUnavailableBase(string directory)
    {
        var (_, repo, _) = SeedRemoteProject(directory);
        Git(repo, "update-ref", "-d", "refs/remotes/origin/main");
        Git(repo, "remote", "set-url", "origin", Path.Combine(directory, "missing.git"));
        using var app = OpenFresh(directory);
        var dialog = OpenPickedProjectWorkspaceDialog(app, repo);
        Settle(300);
        Require(!Text(Picker(dialog)).Contains("origin/main", StringComparison.Ordinal),
            "A missing remote default must fall back to the existing local branch even if prefetch fails.");
        var workspace = CreateWorkspaceViaDialog(app);
        Require(Git(workspace, "rev-parse", "HEAD") == Git(repo, "rev-parse", "main"),
            "The local fallback must create a usable worktree without the missing remote.");
        Require(Path.GetDirectoryName(Path.GetDirectoryName(workspace)) == Path.Combine(app.Window.Workbench.Profile.DirectoryPath, "worktrees"),
            "New worktrees belong under the host state directory.");
        Console.WriteLine("PASS a missing remote base falls back to a local branch and creates under host state");
    }
}