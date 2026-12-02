using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.UI.Panels;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private readonly List<string> selectionHistory = [];
    private bool atHome;
    private bool cleanWelcome;
    private bool creatingWorkspace;
    private TextBlock? readyBranch;
    private string? renaming;
    private string renameDraft = "";
    private string renameOriginal = "";
    private bool renameCommitting;
    private bool renameCommitPending;
    private TextBox? renameBox;
    private IReadOnlyList<EditorInfo>? editors;

    public bool AtProjectHome => atHome;
    public bool ShowsWelcome => atHome || cleanWelcome;
    public string ProjectRoot => projectRoot;

    private static string HomeKey(string project) => "home:" + project;

    private static string DirectoryName(string path) => new DirectoryInfo(path).Name;

    private string WorkspaceName(string path) => path == projectRoot || state.Current.Projects.Contains(path) ? "Default" :
        state.Current.WorkspaceLabels.GetValueOrDefault(path) ?? DirectoryName(path);

    // No branch, no line: a folder without Git, or a repository that has no named branch yet, has nothing to say here.
    private string ReadyBranchText() => (branchLabel.Text ?? "").Length == 0 ? "" :
        workspaceRoot == projectRoot ? "on " + branchLabel.Text :
        branchLabel.Text + (comparison.Length > 0 ? " · from " + comparison : "");

    /// <summary>Whether the git read is done and found no repository here; until then the screen cannot say.</summary>
    private bool KnownWithoutGit => !gitLoading && gitError is null && !git.IsRepository;

    private TextBlock? readyNote;
    private WrapPanel? readyActions;
    private bool readyActionsWithoutGit;

    // A repository seen before (kept across a switch inside its project, or a branch last shown) keeps its wording while
    // the read is out, so only a project's first open can show the neutral line before the repository answers.
    private string ReadyNoteText() => workspaceRoot != projectRoot ? "Files, changes, and terminals are scoped to this workspace." :
        gitError is not null || git.IsRepository || gitLoading && lastBranches.GetValueOrDefault(workspaceRoot, "").Length > 0
            ? "Files, changes, and worktrees run directly in your project folder."
            : "Files and terminals run directly in your project folder.";

    /// <summary>"from main" is a word and a branch with nothing joining them; hovering says both things it means.</summary>
    private void UpdateReadyBranch()
    {
        if (readyBranch is null) return;
        readyBranch.Text = ReadyBranchText();
        readyBranch.IsVisible = readyBranch.Text.Length > 0;
        if (readyNote is not null) readyNote.Text = ReadyNoteText();
        FillReadyActions();
        ToolTip.SetTip(readyBranch, workspaceRoot != projectRoot && comparison.Length > 0
            ? $"This workspace was cut from {comparison}, and its changes are measured against it."
            : null);
    }

    // A project without Git has no Project Home route the user would think to take, so the start actions plugins offer
    // sit in its empty Default workspace too. They are not offered while the git read is out: it may find a repository.
    private void FillReadyActions()
    {
        if (readyActions is null) return;
        var show = workspaceRoot == projectRoot && KnownWithoutGit;
        if (show && readyActionsWithoutGit && readyActions.Children.Count > 0) return;
        readyActionsWithoutGit = show;
        readyActions.Children.Clear();
        if (show) AddProjectActions(readyActions);
        readyActions.IsVisible = readyActions.Children.Count > 0;
    }

    private async Task StartAsync()
    {
        var data = slot;
        // A failed restore keeps the remembered location and retries when the host reconnects.
        restorePending = false;
        restoring = true;
        try
        {
            if (initialRoot.Length > 0 && (remote || Directory.Exists(initialRoot)))
            {
                if (data.LastAtHome && initialRoot == data.LastProjectRoot) await OpenProjectHomeAsync(initialRoot);
                else await OpenProjectAsync(initialRoot);
            }
            else if (data.LastProjectRoot.Length > 0 && (remote || Directory.Exists(data.LastProjectRoot))) await OpenProjectHomeAsync(data.LastProjectRoot);
            else ShowWelcome();
        }
        finally { restoring = false; }
        restorePending = !WorkspaceMounted && !cleanWelcome;
        if (StartLink is { } link && !restorePending) { StartLink = null; await NavigateAsync(link); }
        WatchOnboardingOffer();
    }

    public Task OpenProjectHomeAsync(string project) => OpenWorkspaceAsync(project, true, home: true);

    private void ShowWelcome()
    {
        RememberGitSelection(); RememberFilesTree();
        projectRequest++; switching.Cancel(); gitRefresh?.Cancel(); StopWatching();
        switchingWorkspace = false;
        WorkspaceMounted = false; atHome = false; cleanWelcome = true;
        projectRoot = ""; workspaceRoot = "";
        git = new(false, "", [], [], []); gitLoading = false; gitError = null;
        folderCache.Clear(); expandedFolders.Clear(); changedCollapsed.Clear(); toolContent.Clear(); selectionHistory.Clear();
        slot.LastProject = ""; slot.LastProjectRoot = ""; slot.LastAtHome = false; restorePending = false; syncedProject = "";
        SaveProfile();
        UpdateScopeLabels();
        SetBranch("");
        status.Text = remote ? workbench.HostLabel : "Connected";
        ShowReady();
        Layout.SwitchWorkspace("", "");
        surface.RefreshCenterActions();
        surface.RefreshContents();
        LocationChanged?.Invoke();
    }

    private void UpdateScopeLabels()
    {
        projectLabel.Text = projectRoot.Length == 0 ? "tereditor" : state.Current.ProjectName(projectRoot);
        this.FindControl<TextBlock>("ProjectInitial")!.Text = InitialOf(projectLabel.Text);
        ToolTip.SetTip(projectLabel, projectLabel.Text);
        this.FindControl<Button>("ScopeProject")!.SetValue(AutomationProperties.NameProperty, "Project " + projectLabel.Text);
        UpdateBranchSegment();
    }

    private Control Welcome()
    {
        var panel = new StackPanel
        {
            Name = "Welcome",
            Spacing = 12,
            MaxWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var clean = !atHome;
        if (!clean)
        {
            var scope = Ui.Text("PROJECT HOME", size: 12);
            scope.Name = "WelcomeScope";
            panel.Children.Add(scope);
        }
        var title = Ui.Text(clean ? "tereditor" : state.Current.ProjectName(projectRoot), Ui.TextBrush, 24);
        title.Name = "WelcomeTitle";
        panel.Children.Add(title);
        // The reference's screen is heading, then one to three cards; no pitch prose.
        var buttons = new WrapPanel { Name = "WelcomeCards", Orientation = Orientation.Horizontal, ItemSpacing = 12, LineSpacing = 12 };
        welcomeCards = buttons;
        FillWelcomeCards(buttons);
        panel.Children.Add(buttons);
        if (workbench.PlaygroundGuide) panel.Children.Add(Panels.PlaygroundGuide.Create(CloneProject, () => ShowSettings(Tereditor.Plugins.Api.UI.UiPages.PluginSection("providers")), url => OpenLink(url)));
        foreach (var child in panel.Children) child.HorizontalAlignment = HorizontalAlignment.Center;
        return panel;
    }

    private WrapPanel? welcomeCards;
    private bool welcomeGitReady;
    private bool welcomeGitKnown;

    private void FillWelcomeCards(WrapPanel buttons)
    {
        welcomeGitReady = !gitLoading && gitError is null && git.IsRepository;
        welcomeGitKnown = !gitLoading && gitError is null;
        buttons.Children.Clear();
        if (!atHome)
        {
            var open = new Panels.WelcomeCard("folderFill", "Open project", "Choose a local folder to work in.", primary: true) { Name = "WelcomeCta" };
            open.ContextMenu = ProjectMenu();
            open.Click += (_, _) => { FillProjectMenu(open.ContextMenu); open.ContextMenu.Open(open); };
            buttons.Children.Add(open);
        }
        else if (!projectSpecs.TryGetValue(projectRoot, out var hasSpecs))
        {
            // Which card leads depends on whether the project has specs; the cards wait for that answer.
            if (WorkspaceMounted) _ = ProbeSpecsAsync();
        }
        else
        {
            if (!hasSpecs && welcomeGitReady)
            {
                var setUp = new Panels.WelcomeCard("bookFill", "Set up project", "Draft the project's specs, starting from its goal, in an isolated workspace.", primary: true)
                { Name = "WelcomeCta" };
                setUp.Click += (_, _) => _ = CreateWorkspaceDialogAsync();
                buttons.Children.Add(setUp);
            }
            var create = new Panels.WelcomeCard("add", "Create workspace", $"An isolated worktree on its own branch ({Shortcut(Tereditor.Host.Abstractions.KeymapActions.NewWorkspace)}).", primary: hasSpecs)
            { Name = hasSpecs ? "WelcomeCta" : "WelcomeAction", IsVisible = welcomeGitReady };
            create.Click += (_, _) => _ = CreateWorkspaceDialogAsync();
            var folder = new Panels.WelcomeCard("homeFill", "Work in project folder", KnownWithoutGit ? "Files and terminals run directly in your project folder." : "Changes and terminals run directly in your project folder — no isolation.",
                primary: false)
            { Name = "WelcomeAction" };
            folder.Click += (_, _) => _ = OpenWorkspaceAsync(projectRoot, false);
            buttons.Children.Add(create); buttons.Children.Add(folder);
            AddProjectActions(buttons);
        }
    }

    // Whether each project shown at its home has durable specs; absent while the first answer is on its way.
    private readonly Dictionary<string, bool> projectSpecs = [];
    private readonly HashSet<string> specProbes = [];

    /// <summary>Asks the host once per change whether the project at home has specs, then refills the Welcome cards if the answer moved.</summary>
    private async Task ProbeSpecsAsync()
    {
        var project = projectRoot;
        if (!atHome || !specProbes.Add(project)) return;
        bool has;
        var session = host;
        try { has = await Task.Run(async () => await session.HasDurableSpecsAsync(lifetime.Token), lifetime.Token); }
        catch (OperationCanceledException) { return; }
        // Without an answer Welcome offers the ordinary fork rather than a suggestion it cannot justify.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException || RemoteErrors.IsTransport(error)) { has = true; }
        finally { specProbes.Remove(project); }
        // The session may have moved to a workspace or another project meanwhile; its answer would be about that root.
        if (!atHome || projectRoot != project || lifetime.IsCancellationRequested) return;
        if (projectSpecs.TryGetValue(project, out var known) && known == has) return;
        projectSpecs[project] = has;
        // The empty center is not a tab the surface re-renders, so the cards are refilled in place. Cards that are not
        // attached now (the center showed something else meanwhile) are refilled too: when they come back no later
        // answer refills them, and they would stay empty.
        if (welcomeCards is { } cards) FillWelcomeCards(cards);
    }

    private static string Shortcut(string action) =>
        ActiveKeymap.Chords(action) is [var chord, ..] ? chord.Display(ActiveKeymap.Platform) : "no shortcut";

    private void UpdateProjectHomeActions()
    {
        if (atHome && welcomeCards is { } cards && (welcomeGitReady != (!gitLoading && gitError is null && git.IsRepository) || welcomeGitKnown != (!gitLoading && gitError is null)))
            FillWelcomeCards(cards);
    }

    private ContextMenu ProjectMenu()
    {
        var menu = new ContextMenu();
        FillProjectMenu(menu);
        menu.Opening += (_, _) => FillProjectMenu(menu);
        return menu;
    }

    private void FillProjectMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var create = Ui.IconMenu("Create project…", CreateProject, ActionIcon.NewFolder);
        create.Name = "CreateProjectMenu";
        menu.Items.Add(create);
        menu.Items.Add(Ui.IconMenu("Open project…", () => _ = PickProjectAsync(), ActionIcon.OpenFolder));
        menu.Items.Add(Ui.Menu(remote ? "Enter host path…" : "Enter path…", () => _ = EnterHostPathAsync(null)));
        var clone = Ui.IconMenu("Clone repository…", CloneProject, ActionIcon.Clone);
        clone.Name = "CloneProjectMenu";
        menu.Items.Add(clone);
        var recents = RecentProjects();
        if (recents.Length == 0) return;
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Recent", IsEnabled = false });
        foreach (var path in recents)
        {
            var item = Ui.Menu("", () => OpenRecentProject(path));
            item.Name = "RecentProject";
            item.Tag = path;
            item.Header = RecentLabel(path);
            ToolTip.SetTip(item, path);
            menu.Items.Add(item);
        }
    }

    // A recent project reads as its folder name with the parent directory muted beside it; long parts are cut in the middle so the menu stays narrow.
    internal static StackPanel RecentLabel(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        var name = cut < 0 ? trimmed : trimmed[(cut + 1)..];
        var parent = cut <= 0 ? "" : trimmed[..cut];
        var label = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(new TextBlock { Text = MiddleEllipsis(name.Length == 0 ? path : name, 32), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        if (parent.Length > 0) label.Children.Add(Ui.Text(MiddleEllipsis(parent, 28), Ui.Hint, 11));
        return label;
    }

    private static string MiddleEllipsis(string text, int max) =>
        text.Length <= max ? text : text[..((max - 1) / 2)] + "…" + text[^(max - 1 - (max - 1) / 2)..];

    /// <summary>The host's recent projects that are not open, as the add-project menu lists them.</summary>
    internal string[] RecentProjects() => state.Current.RecentProjects.Where(path => !state.Current.Projects.Contains(path)).ToArray();

    /// <summary>Raised after a host broadcast changed the project rail: open projects, recents or labels.</summary>
    internal event Action? ProjectsChanged;

    // The add-project menu's commands, which the macOS menu bar reaches too.
    internal void OpenRecentProject(string path) => _ = OpenPickedProjectAsync(path);
    internal void CreateProject() => _ = CreateProjectAsync();
    internal void CloneProject() => _ = CloneProjectAsync();

    private ContextMenu ProjectActions(string project)
    {
        var menu = new ContextMenu { Name = "ProjectActions" };
        var create = Ui.IconMenu("Start work…", () => _ = CreateWorkspaceForAsync(project), ActionIcon.Add);
        create.Name = "ProjectMenuCreateWorkspace";
        // Copying neither selects the project nor activates a workspace.
        var copy = Ui.IconMenu("Copy absolute path", () => _ = CopyTextAsync(project), ActionIcon.CopyAbsolutePath);
        copy.Name = "ProjectMenuCopyPath";
        var close = Ui.IconMenu("Close project…", () => _ = CloseProjectAsync(project), ActionIcon.Close);
        close.Name = "ProjectMenuClose";
        var existing = Ui.IconMenu("Open existing worktree…", () => _ = OpenExistingWorktreeAsync(project), ActionIcon.OpenWorktree);
        existing.Name = "ProjectMenuOpenExisting";
        menu.Items.Add(copy);
        menu.Items.Add(create);
        menu.Items.Add(existing);
        // One entry whose meaning follows the project's pin state each time the menu opens.
        var pin = Ui.IconMenu("Pin", () => SetPinned(project, !IsPinned(project)), ActionIcon.Pin);
        pin.Name = "ProjectMenuPin";
        void ShowPin()
        {
            var pinned = IsPinned(project);
            pin.Header = pinned ? "Unpin" : "Pin";
            pin.Icon = ActionIcons.Create(pinned ? ActionIcon.Unpin : ActionIcon.Pin);
        }
        ShowPin();
        menu.Opening += (_, _) => ShowPin();
        menu.Items.Add(pin);
        menu.Items.Add(new Separator());
        var rename = Ui.Menu("Rename…", () => _ = RenameProjectAsync(project));
        rename.Name = "ProjectMenuRename";
        menu.Items.Add(rename);
        menu.Items.Add(close);
        menu.Closed += (_, _) => { if (!creatingWorkspace) FocusProject(project); };
        return menu;
    }

    private void FocusProject(string? project) => Dispatcher.UIThread.Post(() =>
    {
        Control? target = project is null ? null : this.GetLogicalDescendants().OfType<Button>()
            .FirstOrDefault(button => button.Name == "ProjectName" && Equals(button.Tag, project));
        (target ?? this.GetLogicalDescendants().OfType<Button>().FirstOrDefault(button => button.Name == "AddProjectMenu"))?.Focus();
    });

    private async Task CreateWorkspaceForAsync(string project)
    {
        if (project != projectRoot || !WorkspaceMounted) await OpenProjectHomeAsync(project);
        await CreateWorkspaceDialogAsync();
        FocusProject(project);
    }

    /// <summary>Attaches a worktree Git already lists and enters it; the dialog stays open while the host answers.</summary>
    private async Task OpenExistingWorktreeAsync(string project)
    {
        creatingWorkspace = true;
        try
        {
            var dialog = new ExistingWorktreeDialog(
                async () => (await host.ListWorkspacesAsync(project, lifetime.Token)).Existing,
                async path => (await host.ApplyWorkspaceActionAsync(WorkspaceAction.Attach(project, path), lifetime.Token))!);
            if (await dialog.ShowAsync(this) is not { } attached) { FocusProject(project); return; }
            if (profile.Data.CollapsedProjects.Remove(project)) SaveProfile();
            removedWorkspaces.Remove(attached.Path);
            await OpenWorkspaceAsync(attached.Path, project != projectRoot);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
        finally { creatingWorkspace = false; }
    }

    /// <summary>
    /// Renames a project for display through the host (ThinkRail #764); the rail and header follow the broadcast,
    /// and a rejection stays in the dialog. Its path, workspaces and worktrees are untouched.
    /// </summary>
    private async Task RenameProjectAsync(string project)
    {
        await Dialogs.PathName(this, "Rename project", state.Current.ProjectName(project), "Rename", _ => false,
            async name => await Task.Run(async () => await state.ChangeAsync(HostStateChange.RenameProject(project, name))),
            explanation: "The name shown for this project. Its folder and workspaces keep their paths.", selectStem: false, pathLike: false);
        FocusProject(project);
    }

    private async Task CloseProjectAsync(string project)
    {
        var name = state.Current.ProjectName(project);
        // A project whose folder is gone has nothing left to lose, so it closes without asking.
        var missing = !remote && !Directory.Exists(project);
        if (!missing && !await Dialogs.Confirm(this, $"Close {name}?",
            "Removes this project from the open projects list and stops its terminals and running processes. Its repository and workspaces are kept. Reopen it from Add project → Recents.",
            "Close project"))
        {
            FocusProject(project);
            return;
        }
        closingProject = project;
        try
        {
            if (!await ShareAsync(HostStateChange.CloseProject(project))) { FocusProject(project); return; }
            if (profile.Data.PinnedProjects.RemoveAll(item => item == project) > 0) SaveProfile();
            var next = state.Current.Projects.Where(item => item != project).FirstOrDefault();
            if (project == projectRoot)
            {
                if (next is null) ShowWelcome();
                else await OpenProjectHomeAsync(next);
            }
            else UpdateRailSelection();
            FocusProject(next);
        }
        finally { closingProject = null; }
    }

    private async Task CreateWorkspaceDialogAsync()
    {
        if (creatingWorkspace || projectRoot.Length == 0 || !WorkspaceMounted) return;
        creatingWorkspace = true;
        // Another project's branches are read through a session of its own, so picking never moves this window.
        IProjectServices? probe = null;
        try
        {
            var request = projectRequest;
            var project = projectRoot;
            var shown = host;
            BranchCatalog catalog;
            bool hasGit;
            try
            {
                hasGit = !gitLoading && gitError is null ? git.IsRepository
                    : (await Task.Run(async () => await shown.GetGitAsync("", lifetime.Token), lifetime.Token)).IsRepository;
                if (request != projectRequest) return;
                catalog = hasGit
                    ? await Task.Run(async () => await shown.ListBranchesAsync(false, lifetime.Token), lifetime.Token)
                    : new([], [], "");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                ReportDialogFailure("Couldn't create workspace", error);
                return;
            }
            if (request != projectRequest) return;
            var projects = workbench.CanOpenWindows ? state.Current.Projects : [project];
            var preferred = Plugins.Launchers.FirstOrDefault(row => row.PluginId == state.Current.Settings.DefaultAgent && state.Current.Settings.DefaultAgent.Length > 0)?.Value.Id;
            var dialog = new NewWorkspaceDialog(projects.Contains(project) ? projects : [project], project, catalog, profile.Data.CollapsedRemotes, SaveProfile, Plugins.LauncherList, hasGit, preferred);
            dialog.LoadProject = async picked =>
            {
                try
                {
                    if (picked == project) return await shown.ListBranchesAsync(false, lifetime.Token);
                    probe ??= workbench.NewSession();
                    if (probe is null) return null;
                    await probe.OpenProjectAsync(picked, lifetime.Token);
                    return await probe.ListBranchesAsync(false, lifetime.Token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Report(new IOException("Couldn't create workspace. " + error.Message));
                    return null;
                }
            };
            if (hasGit) _ = PrefetchDefaultAsync(shown, dialog, project);
            var choice = await dialog.ShowAsync(this);
            if (choice is null || request != projectRequest) return;
            if (choice.Project != project)
            {
                await OpenProjectHomeAsync(choice.Project);
                if (!WorkspaceMounted || projectRoot != choice.Project) return;
            }
            if (choice.InProjectFolder) await OpenWorkspaceAsync(choice.Project, false);
            else await CreateWorktreeAsync(choice);
            if (choice.OpenTerminal && WorkspaceMounted && !atHome && workspaceRoot == (choice.InProjectFolder ? choice.Project : choice.Path))
            {
                var launchWorkspace = workspaceRoot;
                var launchRequest = projectRequest;
                var images = new List<string>();
                foreach (var image in choice.Images ?? []) images.Add(await host.SavePromptImageAsync(image, lifetime.Token));
                var command = choice.Command ?? "";
                if (choice.Launcher is { } launcher)
                {
                    var baseline = choice.DefaultCommand ?? "";
                    // Agents often skip the system prompt's titling rule on a first task; the opening prompt states it so the generated workspace gets named.
                    var opening = !choice.InProjectFolder && !string.IsNullOrWhiteSpace(choice.InitialPrompt)
                        ? choice.InitialPrompt + "\n\nFirst, if the task is clear, call the tereditor `set_title` MCP tool (load it with ToolSearch if it is deferred) with a 3-6 word title; this names the workspace."
                        : choice.InitialPrompt;
                    var unedited = string.IsNullOrWhiteSpace(command) || command == baseline;
                    // A launcher that presents its agent without a terminal takes the start over unless the command was edited.
                    if (unedited && launcher.Open is { } open && launchRequest == projectRequest && workspaceRoot == launchWorkspace && !atHome &&
                        await open(launchWorkspace, new() { InitialPrompt = opening, Images = images })) return;
                    var generated = launcher.TerminalCommand(new() { InitialPrompt = opening, Images = images });
                    command = string.IsNullOrWhiteSpace(command) || command == baseline ? generated : command + (generated.StartsWith(baseline, StringComparison.Ordinal)
                        ? generated[baseline.Length..] : throw new InvalidOperationException("This launcher cannot attach a prompt to an edited command."));
                }
                if (launchRequest != projectRequest || workspaceRoot != launchWorkspace || atHome) return;
                await OpenPluginTerminalAsync(launchWorkspace, new() { Command = command });
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
        finally { (probe as IDisposable)?.Dispose(); creatingWorkspace = false; }
    }

    // A rejected dialog action has no dialog left to report in, so it is a toast rather than the window's error line.
    private void ReportDialogFailure(string title, Exception error)
    {
        Toasts.Push(State.ToastVariant.Error, error.Message, title);
        Console.Error.WriteLine(error);
    }

    private async Task PrefetchDefaultAsync(IProjectServices shown, NewWorkspaceDialog dialog, string project)
    {
        try
        {
            var fresh = await shown.ListBranchesAsync(true, lifetime.Token);
            if (dialog.Window.IsVisible) dialog.Update(fresh, project);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine(error.Message); }
    }

    private async Task CreateWorktreeAsync(NewWorkspaceChoice choice)
    {
        gitRefresh?.Cancel();
        try
        {
            var request = projectRequest;
            var snapshot = await host.ApplyGitActionAsync(new("create-worktree", choice.Path, choice.Branch, choice.Base), lifetime.Token);
            // The snapshot describes the project the creation started in; a window that moved on meanwhile keeps its own.
            if (request == projectRequest) git = snapshot;
            removedWorkspaces.Remove(choice.Path);
            if (choice.Base.Length > 0 && choice.Base != "HEAD") profile.Data.GitSelections[choice.Path] = new(choice.Base, "All changes", null);
            if (choice.Name is { } name) await state.ChangeAsync(HostStateChange.Label(choice.Path, name));
            await OpenWorkspaceAsync(choice.Path, false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ReportDialogFailure("Couldn't create workspace", error);
            RefreshGitPanels();
        }
    }

    /// <summary>An attached worktree is only forgotten; one tereditor created is removed from disk unless Git refuses.</summary>
    private async Task RemoveWorkspaceAsync(WorkspaceRecord worktree)
    {
        var external = worktree.Kind == WorkspaceKinds.External;
        // The dialog names the workspace it was opened for; leaving that workspace first dismisses it.
        using var dismiss = new CancellationTokenSource();
        void Left() { if (atHome || workspaceRoot != worktree.Path) dismiss.Cancel(); }
        if (!atHome && worktree.Path == workspaceRoot) LocationChanged += Left;
        try
        {
            if (!(external
                ? await Dialogs.Confirm(this, $"Remove {WorkspaceName(worktree.Path)} from tereditor?",
                    $"tereditor stops listing {worktree.Path}. The checkout and its branch stay untouched; reopen it from Open existing worktree…", "Remove from tereditor", dismiss: dismiss.Token)
                : await Dialogs.Confirm(this, "Remove worktree?", $"Remove {worktree.Path}? Git will refuse if it has uncommitted changes. The branch will be retained.",
                    dismiss: dismiss.Token))) return;
        }
        finally { LocationChanged -= Left; }
        if (!removingWorkspaces.Add(worktree.Path)) return;
        removeSizes?.Forget(worktree.Path);
        UpdateRailSelection();
        var removed = false;
        try
        {
            if (!atHome && worktree.Path == workspaceRoot)
            {
                var previous = selectionHistory.LastOrDefault(path => path != worktree.Path &&
                    (path.Length == 0 || path == projectRoot || state.Current.WorkspacesOf(projectRoot).Any(workspace => workspace.Path == path)));
                if (string.IsNullOrEmpty(previous)) await OpenProjectHomeAsync(projectRoot);
                else await OpenWorkspaceAsync(previous, false);
                if (!atHome && workspaceRoot == worktree.Path) return;
            }
            selectionHistory.Remove(worktree.Path);
            // The row may predate a re-registration of its path, so the id is read when it is used.
            var id = state.Current.Workspaces.FirstOrDefault(workspace => workspace.Path == worktree.Path)?.Id ?? worktree.Id;
            try
            {
                await host.ApplyWorkspaceActionAsync(external ? WorkspaceAction.Forget(id) : WorkspaceAction.Remove(id), lifetime.Token);
            }
            catch (Exception error) when (!external && error.Message.Contains("contains modified or untracked files", StringComparison.Ordinal) &&
                error.Message.Contains("use --force to delete it", StringComparison.Ordinal))
            {
                if (!await Dialogs.Confirm(this, "Delete uncommitted changes?",
                    $"{worktree.Path} contains modified or untracked files. Deleting this worktree permanently loses those uncommitted changes. The branch will be retained.",
                    "Delete anyway", "WorkspaceForceRemove", lifetime.Token)) return;
                await host.ApplyWorkspaceActionAsync(WorkspaceAction.ForceRemove(id), lifetime.Token);
            }
            removed = true;
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
        finally
        {
            // A removed row stays marked until the broadcast drops it, so it never looks usable in between.
            if (!removed || !state.Current.Workspaces.Any(workspace => workspace.Path == worktree.Path)) removingWorkspaces.Remove(worktree.Path);
            UpdateRailSelection();
        }
    }

    private async Task RevealWorkspaceAsync(string path)
    {
        try { await host.ApplyWorkspaceActionAsync(WorkspaceAction.Reveal(path), lifetime.Token); }
        catch (Exception error) when (error is not OperationCanceledException) { Report(new IOException("Couldn't reveal the workspace. " + error.Message)); }
    }

    private const string RemoveWorktreeHeader = RemoveSizeLabels.Plain;

    private RemoveSizeLabels? removeSizes;
    private RemoveSizeLabels RemoveSizes => removeSizes ??= new((location, token) => host.GetWorkspaceSizeAsync(location, token));

    /// <summary>Hovering a worktree row for a moment starts the measurement, so the menu usually opens with the size; the host keeps it for later.</summary>
    private void PrefetchRemoveSizeOnHover(Control row, string path)
    {
        CancellationTokenSource? hover = null;
        row.PointerEntered += (_, _) =>
        {
            hover?.Cancel();
            hover = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            _ = RemoveSizes.PrefetchAsync(path, TimeSpan.FromMilliseconds(250), hover.Token);
        };
        row.PointerExited += (_, _) => hover?.Cancel();
    }

    /// <summary>GiB with one decimal from 1 GiB, else whole MiB, and "&lt;1 MiB" below one.</summary>
    internal static string WorkspaceSizeText(long bytes) =>
        bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GiB"
        : bytes >= 1L << 20 ? (bytes >> 20).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MiB"
        : "<1 MiB";

    private ContextMenu WorkspaceActions(WorkspaceRecord worktree, Control row)
    {
        var menu = new ContextMenu
        {
            Name = "WorkspaceActions",
            // A menu wider than the room beside the pointer slides along the screen edge instead of flipping over the row.
            PlacementConstraintAdjustment = Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.SlideX | Avalonia.Controls.Primitives.PopupPositioning.PopupPositionerConstraintAdjustment.FlipY
        };
        var openIn = AddWorkspaceActions(menu, worktree);
        if (worktree.Kind == WorkspaceKinds.Managed) PrefetchRemoveSizeOnHover(row, worktree.Path);
        // The Open in submenu lists the host's editors; the menu opens once they are read.
        // The menu reads on the pool, where the window's session cannot be asked for.
        var session = host;
        MenuFill.FillBeforeOpening(menu, row, async token => editors ?? await session.ListEditorsAsync(token), found =>
        {
            editors = found;
            FillEditors(openIn, worktree.Path);
            ScopeWorkspaceActions(menu, worktree);
        }, Report, lifetime.Token);
        return menu;
    }

    /// <summary>The one set of workspace actions, shown by a Projects row.</summary>
    internal MenuItem AddWorkspaceActions(ContextMenu menu, WorkspaceRecord worktree)
    {
        var copy = Ui.IconMenu("Copy absolute path", () => _ = CopyTextAsync(worktree.Path), ActionIcon.CopyAbsolutePath);
        copy.Name = "WorkspaceCopyPath";
        menu.Items.Add(copy);
        // The link names the window's current location, so it applies to the active workspace only.
        var link = Ui.Menu("Copy link", () => _ = CopyTextAsync(Location.Serialize()));
        link.Name = "WorkspaceCopyLink";
        void ScopeLink() => link.IsEnabled = !atHome && worktree.Path == workspaceRoot;
        ScopeLink(); menu.Opening += (_, _) => ScopeLink(); menu.Opened += (_, _) => ScopeLink();
        menu.Items.Add(link);
        var openIn = new MenuItem { Header = "Open in", Name = "WorkspaceOpenIn" };
        FillEditors(openIn, worktree.Path);
        menu.Items.Add(openIn);
        // The rail's change totals tell every workspace's changes; the open one also counts files Git does not track yet.
        var changes = Ui.Menu("Open changes", () => _ = OpenWorkspaceChangesAsync(worktree));
        changes.Name = "WorkspaceOpenChanges";
        void ScopeChanges() => changes.IsEnabled = workspaceStats.GetValueOrDefault(worktree.Path) is { Added: > 0 } or { Removed: > 0 } ||
            !atHome && worktree.Path == workspaceRoot && git.Changes.Count > 0;
        ScopeChanges(); menu.Opening += (_, _) => ScopeChanges(); menu.Opened += (_, _) => ScopeChanges();
        menu.Items.Add(changes);
        var copyName = Ui.Menu("Copy name", () => _ = CopyTextAsync(WorkspaceName(worktree.Path)));
        copyName.Name = "WorkspaceCopyName";
        menu.Items.Add(copyName);
        if (!remote)
        {
            var reveal = Ui.Menu("Reveal in file manager", () => _ = RevealWorkspaceAsync(worktree.Path));
            reveal.Name = "WorkspaceReveal";
            menu.Items.Add(reveal);
        }
        menu.Items.Add(UnreadMenuItem(menu, worktree));
        if (worktree.Kind == WorkspaceKinds.Default) return openIn;
        // An attached worktree is the user's: tereditor neither renames nor removes it, it only stops listing it.
        if (worktree.Kind == WorkspaceKinds.Managed)
        {
            var rename = Ui.Menu("Rename", () => StartRename(worktree.Path));
            rename.Name = "WorkspaceRename";
            menu.Items.Add(rename);
        }
        menu.Items.Add(new Separator());
        var remove = Ui.IconMenu(worktree.Kind == WorkspaceKinds.External ? "Remove from tereditor…" : RemoveWorktreeHeader, () => _ = RemoveWorkspaceAsync(worktree),
            ActionIcon.Delete, !WorktreeLocked(worktree.Path));
        remove.Name = "WorkspaceRemove";
        menu.Items.Add(remove);
        if (worktree.Kind == WorkspaceKinds.Managed)
        {
            // The label shows at once; the disk space it would free joins it when the host has measured it, and goes with the menu.
            CancellationTokenSource? sizing = null;
            menu.Opening += (_, _) =>
            {
                sizing?.Cancel();
                sizing = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                _ = RemoveSizes.ShowAsync(text => remove.Header = text, worktree.Path, sizing.Token);
            };
            menu.Closed += (_, _) => { sizing?.Cancel(); remove.Header = RemoveWorktreeHeader; };
        }
        ScopeWorkspaceActions(menu, worktree);
        menu.Opening += (_, _) => ScopeWorkspaceActions(menu, worktree);
        return openIn;
    }

    // Renaming and removal stay with the workspace's own project; set before the menu opens, never while it is open.
    private void ScopeWorkspaceActions(ContextMenu menu, WorkspaceRecord worktree)
    {
        foreach (var item in menu.Items.OfType<Control>().Where(item => item.Name is "WorkspaceRename" or "WorkspaceRemove" || item is Separator))
            item.IsVisible = worktree.ProjectRoot == projectRoot;
    }

    private async Task LoadEditorsAsync(MenuItem openIn, string path)
    {
        if (editors is not null) return;
        try { editors = await host.ListEditorsAsync(lifetime.Token); }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); return; }
        FillEditors(openIn, path);
    }

    private void FillEditors(MenuItem openIn, string path)
    {
        openIn.Items.Clear();
        if (editors is null) { openIn.Items.Add(new MenuItem { Header = "Looking for editors…", IsEnabled = false }); return; }
        if (editors.Count == 0) { openIn.Items.Add(new MenuItem { Header = "No editors found", IsEnabled = false }); return; }
        foreach (var editor in editors)
        {
            var item = Ui.Menu(editor.Label, () => _ = OpenInEditorAsync(editor.Id, path));
            item.Name = "WorkspaceOpenInEditor";
            openIn.Items.Add(item);
        }
    }

    private async Task OpenInEditorAsync(string editorId, string path)
    {
        try { await host.OpenInEditorAsync(editorId, path, lifetime.Token); }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
    }

    private async Task CopyTextAsync(string text)
    {
        if (Clipboard is not null) await Clipboard.SetTextAsync(text);
    }

    private void StartRename(string path)
    {
        renaming = path; renameDraft = renameOriginal = WorkspaceName(path); renameCommitPending = false;
        renameBox = null;
        RefreshRailWorkspace(path);
    }

    private Control RenameBox(Thickness margin, double height)
    {
        var box = new TextBox { Name = "WorkspaceRenameInput", Text = renameDraft, MinHeight = height, Margin = margin };
        if (height < 28) { box.Height = height; box.Padding = new Thickness(8, 2); box.MinWidth = 160; }
        AutomationProperties.SetName(box, "Workspace name");
        renameBox = box;
        box.TextChanged += (_, _) => { if (ReferenceEquals(renameBox, box)) renameDraft = box.Text ?? ""; };
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitRename(); e.Handled = true; }
            else if (e.Key == Key.Escape) { EndRename(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        // Leaving the box within this window commits. Focus moving to another window keeps the rename
        // open; the check is deferred until focus settles.
        box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            var focused = FocusManager?.GetFocusedElement() as Visual;
            if (ReferenceEquals(renameBox, box) && box.IsAttachedToVisualTree() && !box.IsKeyboardFocusWithin &&
                (focused is null || TopLevel.GetTopLevel(focused) == this)) CommitRename();
        });
        box.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(renameBox, box)) return;
            box.Focus(); box.SelectAll();
        });
        return box;
    }

    /// <summary>
    /// Commits the draft through the host. An unchanged draft leaves a label another client set meanwhile;
    /// while the host is unreachable the input stays open and commits after reconnecting.
    /// </summary>
    private async void CommitRename()
    {
        if (renaming is not { } path || renameCommitting) return;
        var label = renameDraft.Trim();
        if (label.Length == 0 || label == renameOriginal) { EndRename(); return; }
        renameCommitting = true;
        try { await state.ChangeAsync(HostStateChange.Label(path, label)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!state.Connected) { renameCommitPending = true; return; }
            Report(new IOException("The host could not save this change: " + error.Message));
            EndRename(); return;
        }
        finally { renameCommitting = false; }
        if (renaming == path) EndRename();
    }

    private void EndRename()
    {
        var path = renaming;
        renaming = null; renameBox = null; renameCommitPending = false;
        if (path is not null) RefreshRailWorkspace(path);
        else UpdateRailSelection();
    }
}