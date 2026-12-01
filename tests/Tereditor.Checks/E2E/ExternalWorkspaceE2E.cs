using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks.E2E;

/// <summary>The registry-backed rail: attaching and forgetting an existing worktree, background project rows and removed-workspace cleanup.</summary>
internal static class ExternalWorkspaceE2E
{
    internal static void Run(string root)
    {
        using var git = new IsolatedGit(Path.Combine(root, "external-workspace-git"));
        AttachAndForget(Path.Combine(root, "external-attach"));
        BackgroundProjectRows(Path.Combine(root, "external-background"));
        Reveal(Path.Combine(root, "external-reveal"));
        ListingFollowsTheRecord(Path.Combine(root, "external-record"));
    }

    /// <summary>A host slow to record an opened project: it lists no folder it has not recorded, so the window must wait.</summary>
    private static void ListingFollowsTheRecord(string directory)
    {
        HeldOpens? state = null;
        using var app = new E2eWorkspace(Path.Combine(directory, "sample-project"), openFiles: false, state: service => state = new(service));
        var second = IsolatedGit.Repository(Path.Combine(directory, "second-project"));
        var listed = new System.Collections.Concurrent.ConcurrentQueue<(string Project, bool Recorded)>();
        app.Host.Listing = project => listed.Enqueue((project, !state!.Holding));
        state!.Hold();
        AddProject(app, "Open project…", second);
        // The Git read starts with the listing, so the branch shows only after the window had its chance to ask.
        Until(() => app.Window.ProjectRoot == second && app.Window.WorkspaceMounted && app.Find<TextBlock>("BranchLabel").Text == "main");
        Settle();
        Require(!listed.Any(entry => entry.Project == second), "The window listed a project's workspaces before the host had recorded the project.");
        state.Release();
        Until(() => app.State!.Current.WorkspacesOf(second).Any(workspace => workspace.Kind == WorkspaceKinds.Default));
        Require(listed.Where(entry => entry.Project == second).All(entry => entry.Recorded) && listed.Any(entry => entry.Project == second),
            "The listing must follow the host's record of the project.");
        Console.WriteLine("PASS external workspaces: a window lists an opened project's workspaces only after the host has recorded it");
    }

    private sealed class HeldOpens(IHostStateService inner) : IHostStateService
    {
        private TaskCompletionSource? held;
        internal bool Holding => held is { Task.IsCompleted: false };
        internal void Hold() => held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release() => held!.TrySetResult();
        public ValueTask<HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => inner.GetHandshakeAsync(cancellationToken);
        public ValueTask<HostState> GetStateAsync(CancellationToken cancellationToken = default) => inner.GetStateAsync(cancellationToken);
        public async ValueTask<HostState> ChangeAsync(IReadOnlyList<HostStateChange> changes, CancellationToken cancellationToken = default)
        {
            if (held is { } gate && changes.Any(change => change.Kind == HostStateChange.OpenProject("").Kind)) await gate.Task.WaitAsync(cancellationToken);
            return await inner.ChangeAsync(changes, cancellationToken);
        }
        public IAsyncEnumerable<HostState> WatchAsync(CancellationToken cancellationToken = default) => inner.WatchAsync(cancellationToken);
        public IAsyncEnumerable<LifecycleEvent> WatchLifecycleAsync(CancellationToken cancellationToken = default) => inner.WatchLifecycleAsync(cancellationToken);
    }

    private static WorkspaceRecord Record(E2eWorkspace app, string path) => app.State!.Current.Workspaces.Single(workspace => workspace.Path == path);

    private static Window OpenExistingDialog(E2eWorkspace app, string project)
    {
        // The rail is rebuilt by broadcasts, so the row and its menu are looked up afresh rather than held.
        ContextMenu Menu() => Controls(app).OfType<Grid>().Single(item => item.Name == "ProjectRow" && Equals(item.Tag, project)).ContextMenu!;
        Settle(600);
        app.Click(ProjectName(app, project), mouseButton: Avalonia.Input.MouseButton.Right);
        Until(() => Menu().IsOpen);
        Choose(app, Menu(), "ProjectMenuOpenExisting");
        return Dialog(app, "ExistingWorktreeDialog");
    }

    private static Button[] Candidates(Window dialog) =>
        dialog.GetLogicalDescendants().OfType<Button>().Where(button => button.Name == "ExistingWorktreeCandidate").ToArray();

    private static void AttachAndForget(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var project = app.Root;
        Until(() => app.State!.Current.WorkspacesOf(project).Any(workspace => workspace.Kind == WorkspaceKinds.Default));
        var outside = Path.Combine(directory, "outside");
        var loose = Path.Combine(directory, "loose");
        Git(project, "worktree", "add", outside, "-b", "outside-branch");
        Git(project, "worktree", "add", "--detach", loose);
        _ = app.Window.RefreshAsync();
        Settle(600);
        Require(!WorktreePaths(app).Any(), "A worktree made behind tereditor is not a workspace until it is attached.");

        // A checkout made in a terminal reaches the rail through the host's registry, without a reload.
        Git(project, "switch", "-c", "moved");
        Until(() => ItemText(app, project, "WorkspaceBranch") == "moved");

        var dialog = OpenExistingDialog(app, project);
        Until(() => Candidates(dialog).Length == 2);
        Require(Candidates(dialog).Single(row => Equals(row.Tag, loose)) is { IsEnabled: false } detached && Text(detached).Contains("Detached HEAD", StringComparison.Ordinal) &&
            Text(Candidates(dialog).Single(row => Equals(row.Tag, outside))).Contains("outside-branch", StringComparison.Ordinal),
            "The chooser lists unattached worktrees by branch and path and keeps detached ones disabled.");
        app.Click(Candidates(dialog).Single(row => Equals(row.Tag, outside)));
        Until(() => !Tereditor.Plugins.UI.Kit.DialogWindow.On(app.Window).Any() && Active(app, outside) && WorktreePaths(app).Contains(outside));
        Require(Record(app, outside).Kind == WorkspaceKinds.External && ItemText(app, outside, "WorkspaceBranch") == "outside-branch" &&
            ItemText(app, outside, "WorkspaceName") == "outside" && !Directory.Exists(Path.Combine(outside, ".tereditor")),
            "An attached worktree is an external workspace shown by its directory and branch, left untouched.");
        Until(() => app.Window.Layout.State.Workspaces.ContainsKey(outside));

        var menu = OpenWorkspaceMenu(app, outside);
        Require(MenuEntry(menu, "WorkspaceReveal") is { IsVisible: true } && MenuEntry(menu, "WorkspaceRename") is null &&
            Equals(MenuEntry(menu, "WorkspaceRemove")!.Header, "Remove from tereditor…"), "An external row can be revealed and removed from tereditor, never renamed.");
        Choose(app, menu, "WorkspaceRemove");
        var confirm = Dialog(app);
        Require(confirm.Title == "Remove outside from tereditor?" && Text(confirm).Contains("stay untouched", StringComparison.Ordinal),
            "Forgetting an external workspace promises to leave the checkout alone.");
        app.Click(confirm.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is TextBlock { Text: "Remove from tereditor" }));
        Until(() => !WorktreePaths(app).Any() && app.Window.AtProjectHome && HasWelcome(app));
        Require(Directory.Exists(outside) && Git(project, "worktree", "list").Contains(outside, StringComparison.Ordinal) &&
            Git(outside, "rev-parse", "--abbrev-ref", "HEAD") == "outside-branch", "Removing from tereditor keeps the worktree and its branch.");
        Until(() => !app.Window.Layout.State.Workspaces.ContainsKey(outside));
        Require(!app.Workbench.Profile.Data.GitSelections.ContainsKey(outside) && !app.Window.Slot.Layout.Workspaces.ContainsKey(outside),
            "A removed workspace leaves no view or selection behind, even though it was the one shown.");
        Console.WriteLine("PASS external workspaces: Open existing worktree attaches in place, Remove from tereditor forgets it and drops its view");
    }

    private static void BackgroundProjectRows(string directory)
    {
        using var app = OpenFixtureProject(directory);
        var first = app.Root;
        var workspace = CreateWorkspaceViaDialog(app);
        var second = IsolatedGit.Repository(Path.Combine(directory, "second-project"));
        AddProject(app, "Open project…", second);
        Until(() => app.Window.WorkspaceMounted && app.Window.ProjectRoot == second);
        Until(() => app.State!.Current.WorkspacesOf(second).Any());
        Require(ItemText(app, workspace, "WorkspaceBranch") == Path.GetFileName(workspace) && ItemText(app, first, "WorkspaceName") == "Default" &&
            ItemText(app, second, "WorkspaceName") == "Default", "Every open project lists its own workspaces, whichever one is shown.");

        var expand = Buttons(app).Single(button => button.Name == "ProjectExpand" && Equals(button.Tag, first));
        app.Click(expand);
        Until(() => !Controls(app).OfType<Grid>().Any(item => item.Name == "WorkspaceItem" && Equals(item.Tag, workspace) && item.IsEffectivelyVisible));
        var row = Controls(app).OfType<Grid>().Single(item => item.Name == "ProjectRow" && Equals(item.Tag, first));
        Require(row.GetLogicalDescendants().OfType<TextBlock>().Single(text => text.Name == "ProjectWorkspaceCount").Text == "1" &&
            !row.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "AddWorkspace"),
            "A collapsed background project shows its workspace count; only the shown project offers Add workspace.");
        app.Click(Buttons(app).Single(button => button.Name == "ProjectExpand" && Equals(button.Tag, first)));
        app.Click(Select(app, workspace));
        Until(() => Active(app, workspace) && app.Window.ProjectRoot == first);
        Until(() => app.Window.Layout.State.Workspaces.ContainsKey(workspace));

        // Removed by another client while this window shows a different project: the row, the view and the selection go.
        app.Click(Select(app, second));
        Until(() => Active(app, second) && app.Window.ProjectRoot == second);
        var id = Record(app, workspace).Id;
        // Off the UI thread, whose synchronisation context this call must not wait on.
        Task.Run(async () => await app.Host.ApplyWorkspaceActionAsync(WorkspaceAction.Remove(id))).GetAwaiter().GetResult();
        Until(() => !Controls(app).OfType<Grid>().Any(item => item.Name == "WorkspaceItem" && Equals(item.Tag, workspace)) &&
            !app.Window.Layout.State.Workspaces.ContainsKey(workspace));
        Require(Active(app, second) && !Directory.Exists(workspace), "Removing a background project's workspace leaves the shown one alone.");
        Console.WriteLine("PASS external workspaces: background projects list and open their own workspaces, and a removed one leaves the frame");
    }

    private static void Reveal(string directory)
    {
        if (OperatingSystem.IsWindows()) return;
        var bin = Path.Combine(directory, "bin");
        var log = Path.Combine(directory, "reveal.log");
        Directory.CreateDirectory(bin);
        var opener = Path.Combine(bin, OperatingSystem.IsMacOS() ? "open" : "xdg-open");
        File.WriteAllText(opener, $"#!/bin/sh\necho \"$@\" >> '{log}'\n");
        File.SetUnixFileMode(opener, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);
        try
        {
            using var app = OpenFixtureProject(directory);
            var workspace = CreateWorkspaceViaDialog(app);
            Choose(app, OpenWorkspaceMenu(app, workspace), "WorkspaceReveal");
            Until(() => File.Exists(log) && File.ReadAllText(log).Trim().Length > 0);
            Require(File.ReadAllText(log).Trim() == workspace, "Reveal must open the workspace folder in the host's file manager.");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
        Console.WriteLine("PASS external workspaces: Reveal in file manager opens the workspace folder");
    }
}