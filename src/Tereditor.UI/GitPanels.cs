using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.LogicalTree;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Docking;
using Tereditor.UI.Rendering;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private string comparison = "";
    private string changeScope = "All changes";
    private GitCommit? selectedCommit;
    // What the scope menu last read for this workspace and comparison; null until its first open.
    private IReadOnlyList<GitCommit>? scopeCommits;
    private bool changeTree;
    private readonly List<(Border Frame, GitChange Change)> changeFrames = [];

    // The Git-only toolbar (scope, comparison, List | Tree) is shown while Git loads, fails or has a repository; a plain folder shows none of it.
    private bool ChangesGitControlsShown => gitLoading || gitError is not null || git.IsRepository;

    private Control ChangesPanel()
    {
        changesProjection = CurrentGitProjection();
        changeFrames.Clear();
        changesSignature = ChangesSignature();
        var panel = new Grid { Name = "ChangesPanel", RowDefinitions = new RowDefinitions("Auto,*") };
        var toolbar = new ChangesToolbarLayout { Name = "ChangesToolbar", Margin = new Thickness(12, 0), ClipToBounds = true };
        var scope = ChangesDropdown("ChangesScope", "Diff scope", selectedCommit?.ShortSha ?? changeScope, "fileDiff");
        if (selectedCommit is not null) ToolTip.SetTip(scope, selectedCommit.Subject);
        foreach (var label in new[] { "All changes", "Uncommitted", "Staged", "Branch" })
        {
            var item = Ui.Menu(label, () =>
            {
                changeScope = label;
                selectedCommit = null;
                if (label == "Branch" && comparison.Length == 0)
                {
                    comparison = git.Branches.FirstOrDefault(branch => branch != git.Branch) ?? "HEAD"; scopeCommits = null;
                    ShareDiffBase(comparison);
                }
                SaveGitSelection();
                _ = RefreshAsync();
            });
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = changeScope == label;
            scope.ContextMenu!.Items.Add(item);
        }
        scope.ContextMenu!.Items.Add(new Separator());
        var scopeMenu = scope.ContextMenu;
        var fixedItems = scopeMenu.Items.Count;
        var uncommitted = scopeMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Uncommitted"));
        void Note(string name, string text)
        {
            var note = Ui.Menu(text, () => { }, false);
            note.Name = name;
            scopeMenu.Items.Add(note);
        }
        void ShowCommits(IReadOnlyList<GitCommit>? commits)
        {
            while (scopeMenu.Items.Count > fixedItems) scopeMenu.Items.RemoveAt(fixedItems);
            if (commits is null) Note("ChangesCommitsError", "Commits could not be loaded");
            else if (commits.Count == 0) Note("ChangesNoCommits", "No commits on this branch");
            foreach (var commit in commits ?? [])
            {
                var item = Ui.Menu(commit.Subject, () =>
                {
                    selectedCommit = commit; changeScope = "Commit";
                    SaveGitSelection();
                    _ = RefreshAsync();
                });
                item.Name = "ChangesCommit_" + commit.Sha;
                var when = DateTimeOffset.TryParse(commit.CommittedAt, System.Globalization.CultureInfo.InvariantCulture, out var committed)
                    ? " · " + Ui.RelativeTime(committed, DateTimeOffset.UtcNow) : "";
                item.Header = new StackPanel
                {
                    Children = { Ui.Text(commit.Subject.Length > 0 ? commit.Subject : commit.ShortSha),
                        Ui.Text(commit.ShortSha + " · " + commit.Author + when, Ui.Muted, 12) }
                };
                ToolTip.SetTip(item, commit.Subject);
                item.ToggleType = MenuItemToggleType.Radio;
                item.IsChecked = selectedCommit?.Sha == commit.Sha;
                scopeMenu.Items.Add(item);
            }
        }
        // The rows of the last open stay while this open's read runs, so a reopened menu does not flash empty.
        if (scopeCommits is null) Note("ChangesCommitsLoading", "Loading commits…"); else ShowCommits(scopeCommits);
        LoadScopeMenu(scope, scopeMenu, uncommitted, ShowCommits);
        toolbar.Children.Add(scope);
        toolbar.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { ChangesViewToggle("List", false), ChangesViewToggle("Tree", true) }
        });
        if (git.IsRepository) toolbar.Children.Add(ComparisonPicker("ChangesBranch", "vs "));
        // A folder that is not a repository has no scope, comparison or commits to pick, so its toolbar is not shown.
        var toolbarFrame = Ui.Frame(toolbar);
        toolbarFrame.IsVisible = ChangesGitControlsShown;
        Ui.Place(panel, toolbarFrame);
        var changes = ScopedChanges();
        // Not answered yet, failed and answered are three states: only a snapshot that arrived may say the working tree is clean.
        if (gitLoading || gitError is not null)
        {
            var message = Ui.Note(gitError ?? "Loading Git…", Ui.Hint, 12);
            message.Name = gitError is null ? "ChangesLoading" : "ChangesError";
            var notice = new StackPanel { Spacing = 4, Margin = new Thickness(12, 4), Children = { message } };
            if (gitError is not null)
            {
                var retry = Ui.Button("Retry", () =>
                {
                    gitError = null; gitLoading = true; RefreshGitPanels();
                    _ = RefreshGitAsync(projectRequest);
                });
                retry.Name = "ChangesRetry";
                retry.HorizontalAlignment = HorizontalAlignment.Left;
                notice.Children.Add(retry);
            }
            Ui.Place(panel, notice, 1); return panel;
        }
        if (!git.IsRepository)
        {
            var message = Ui.Note("This folder is not a Git repository.", Ui.Hint, 12);
            message.Name = "ChangesNotRepository";
            Ui.Place(panel, new StackPanel { Margin = new Thickness(12, 4), Children = { message } }, 1); return panel;
        }
        if (changeTree)
        {
            Ui.Place(panel, ChangesTree(changes), 1);
        }
        else
        {
            // A branch target can differ by thousands of files: rows are built, styled and measured only near the viewport.
            var canStage = selectedCommit is null && (comparison.Length == 0 || changeScope is "Uncommitted" or "Staged");
            var items = new AvaloniaList<object>();
            foreach (var group in changes.GroupBy(change => change.Submodule).OrderBy(group => group.Key, StringComparer.CurrentCulture))
            {
                var prefix = group.Key.Length == 0 ? 0 : group.Key.Length + 1;
                if (prefix > 0) items.Add(new ChangeGroupKey(group.Key, group.Sum(change => change.Added), group.Sum(change => change.Removed)));
                items.AddRange(group.Select(change => new ChangeFrameKey(change, change.Path[prefix..], canStage, FileIconAnswer(change.Path))));
            }
            if (changes.Length == 0) items.Add("Working tree clean");
            var rows = new ItemsControl
            {
                Name = "ChangesRows",
                Margin = new Thickness(12, 12),
                ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
                ItemsSource = items,
                ItemTemplate = new FuncDataTemplate<object>((item, _) => item is ChangeFrameKey key ? ListRow(key) : item is ChangeGroupKey group ? new Panels.ChangeGroupHeader(group.Submodule, group.Added, group.Removed) : Ui.Text((string)item, Ui.Hint, 12))
            };
            Ui.Place(panel, new ScrollViewer { Content = rows }, 1);
        }
        return panel;
    }

    // The menu's commit rows and its uncommitted probe are read on each open, never when the panel mounts, and
    // each degrades on its own. The menu opens once both are in, so its native popup is measured with them.
    private void LoadScopeMenu(Button scope, ContextMenu scopeMenu, MenuItem uncommitted, Action<IReadOnlyList<GitCommit>?> showCommits)
    {
        // The menu reads on the pool, where the window's session cannot be asked for: it keeps the panel's.
        var request = projectRequest; var session = host;
        MenuFill.FillBeforeOpening(scopeMenu, scope, async token =>
        {
            var target = comparison;
            var commits = Task.Run(async () => await session.ListCommitsAsync(target, token), token);
            var probe = Task.Run(async () => await session.GetGitAsync("", token, "uncommitted"), token);
            IReadOnlyList<GitCommit>? listed = null; Exception? listError = null; GitSnapshot? status = null;
            try { listed = await commits; }
            catch (Exception error) when (error is not OperationCanceledException) { listError = error; Console.Error.WriteLine(error); }
            try { status = await probe; }
            catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine(error); }
            return (Target: target, Commits: listed, ListFailed: listError is not null, Status: status);
        }, read =>
        {
            if (request != projectRequest || read.Target != comparison) return;
            if (read.Commits is not null) { scopeCommits = read.Commits; showCommits(read.Commits); }
            else if (read.ListFailed && scopeCommits is null) showCommits(null);
            if (read.Status is not { } status) return;
            var none = status.IsRepository && status.Changes.Count == 0;
            uncommitted.Header = none ? "No uncommitted changes" : "Uncommitted";
            uncommitted.IsEnabled = !none;
        }, lifetime: lifetime.Token, busy: SetMenuBusy);
    }

    // The pill answers a click at once: it dims and shows a wait cursor while its menu reads, and the menu opens when that ends.
    private static void SetMenuBusy(Control holder, bool busy)
    {
        holder.Opacity = busy ? 0.6 : 1;
        holder.Cursor = busy ? new Cursor(StandardCursorType.Wait) : null;
        AutomationProperties.SetHelpText(holder, busy ? "Loading…" : "");
        holder.Classes.Set("busy", busy);
    }

    /// <summary>The comparison target picker of Changes and of the header's branch card: one selection, one handler.</summary>
    private Button ComparisonPicker(string name, string prefix)
    {
        var branches = ChangesDropdown(name, "Comparison branch", prefix + (comparison.Length > 0 ? comparison : git.Branch), "gitBranch");
        var local = new MenuItem { Header = "Local" };
        var remote = new MenuItem { Header = "Remote" };
        void AddBranch(MenuItem parent, string name, string branch)
        {
            var parts = name.Split('/');
            foreach (var folder in parts[..^1])
            {
                var group = parent.Items.OfType<MenuItem>().FirstOrDefault(item => item.Tag is null && Equals(item.Header, folder));
                if (group is null)
                {
                    group = new MenuItem { Header = folder };
                    parent.Items.Add(group);
                }
                parent = group;
            }
            var item = Ui.Menu(parts[^1], () =>
            {
                changeScope = "All changes"; selectedCommit = null; comparison = branch; scopeCommits = null;
                RetargetDiffTabs();
                SaveGitSelection(); _ = RefreshAsync();
                ShareDiffBase(branch);
                RefreshBranchCard();
            });
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = comparison == branch;
            item.Tag = branch;
            ToolTip.SetTip(item, branch);
            parent.Items.Add(item);
        }
        void Fill(BranchCatalog catalog)
        {
            branches.ContextMenu!.Items.Clear(); local.Items.Clear(); remote.Items.Clear();
            if (catalog.Local.Count > 0) branches.ContextMenu.Items.Add(local);
            if (catalog.Remote.Count > 0) branches.ContextMenu.Items.Add(remote);
            foreach (var branch in catalog.Local) AddBranch(local, branch, branch);
            foreach (var group in catalog.Remote.GroupBy(branch => branch.Remote))
            {
                var owner = new MenuItem { Header = group.Key };
                remote.Items.Add(owner);
                foreach (var branch in group) AddBranch(owner, branch.Name, branch.Ref);
            }
            branches.ContextMenu.Items.Add(new Separator());
            branches.ContextMenu.Items.Add(Ui.Menu("Refresh git", () => _ = RefreshAsync()));
        }
        Fill(gitBranches);
        var request = projectRequest;
        var branchSession = host;
        MenuFill.FillBeforeOpening(branches.ContextMenu!, branches, async token => await branchSession.ListBranchesAsync(false, token), catalog =>
        {
            if (request == projectRequest) Fill(catalog);
        }, error => Console.Error.WriteLine(error), lifetime.Token);
        return branches;
    }

    private static Button ChangesDropdown(string name, string description, string label, string icon)
    {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("14,4,*,4,16") };
        Ui.Place(content, Ui.Icon(icon, size: 14));
        var text = Ui.Text(label, size: 12);
        text.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        Ui.Place(content, text, 0, 2);
        Ui.Place(content, Ui.Icon("arrowDown"), 0, 4);
        var button = new Button
        {
            Name = name,
            ClipToBounds = true,
            Content = content,
            Height = 24,
            Padding = new Thickness(4, 0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = Avalonia.Media.Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            ContextMenu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft }
        };
        AutomationProperties.SetName(button, description);
        ToolTip.SetTip(button, label);
        button.Click += (_, _) => MenuFill.Open(button.ContextMenu, button);
        return button;
    }

    private ToggleButton ChangesViewToggle(string label, bool tree)
    {
        var selected = changeTree == tree;
        var button = new SegmentToggle
        {
            Name = "Changes" + label,
            Content = Ui.Text(label, selected ? Ui.TextBrush : Ui.Muted, 12),
            IsChecked = selected,
            Height = 20,
            Padding = new Thickness(8, 2),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Background = selected ? Ui.Selected : Avalonia.Media.Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(button, label + " view");
        button.Click += (_, _) =>
        {
            changeTree = tree;
            ReconcileChangesPanel();
            UpdateFilesHeader();
        };
        return button;
    }

    private Control ChangeRow(GitChange change, string label)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto"), Height = 28 };
        var color = change.IndexStatus is "?" or "A" || change.WorktreeStatus is "?" or "A" ? Ui.Success :
            change.IndexStatus == "D" || change.WorktreeStatus == "D" ? Ui.Danger : Ui.Muted;
        var separator = label.LastIndexOf('/');
        var path = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
        var directory = Ui.Text(separator < 0 ? "" : label[..(separator + 1)], Ui.Muted);
        directory.Classes.Add("change-path-dir");
        Ui.Place(path, directory);
        var filename = Ui.Text(label[(separator + 1)..], color);
        filename.Classes.Add("change-path-base");
        Ui.Place(path, filename, 0, 1);
        Control? leadingIcon = null;
        if (FileIconAnswer(change.Path) is not null || change.Pointer is not null)
        {
            path.ColumnDefinitions.Insert(0, new ColumnDefinition(GridLength.Auto));
            Grid.SetColumn(directory, 1); Grid.SetColumn(filename, 2);
            var icon = leadingIcon = change.Pointer is null ? FileIcon(change.Path, false, "fileText", color)! : Ui.Icon("box", color, 14);
            icon.Margin = new Thickness(0, 0, 4, 0);
            Ui.Place(path, icon);
        }
        Ui.Place(row, path);
        // The room on the right belongs to the actions button, which shows on hover, so the counts line up with a folder row's.
        var numbers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, ChangeActionsSize, 0) };
        numbers.Children.Add(new TextBlock { Name = "ChangeViewed", Text = "✓", Foreground = Ui.Muted, IsVisible = IsChangeViewed(change) });
        if (change.Pointer is { } pointer)
        {
            var move = pointer.Conflict ? Ui.Text("conflict", Ui.Danger, 12) : Ui.Text(SubmoduleDiffCard.Move(pointer.OldCommit, pointer.NewCommit), Ui.Muted, 12);
            move.Name = "ChangeCommits";
            numbers.Children.Add(move);
        }
        else
        {
            numbers.Children.Add(Ui.Text("+" + change.Added, Ui.Success, 12));
            numbers.Children.Add(Ui.Text("−" + change.Removed, Ui.Danger, 12));
        }
        Ui.Place(row, numbers, 0, 2);
        // The directory column gives way completely before the file name loses a pixel; the path ends 8 px before the counts.
        row.SizeChanged += (_, _) =>
        {
            path.MaxWidth = Math.Max(0, row.Bounds.Width - numbers.DesiredSize.Width - 8);
            filename.MaxWidth = Math.Max(0, path.MaxWidth - (leadingIcon?.DesiredSize.Width ?? 0));
        };
        var button = new Button
        {
            Content = row,
            Padding = new Thickness(LayoutRoles.RowInset, 0),
            Background = Avalonia.Media.Brushes.Transparent,
            BorderThickness = new(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        button.Classes.Add("quiet");
        AutomationProperties.SetName(button, change.Path);
        ToolTip.SetTip(button, change.OriginalPath is null ? $"{change.Path}  [{change.IndexStatus}{change.WorktreeStatus}]" : $"{change.OriginalPath} → {change.Path}");
        if (change.Pointer is { } moved) ToolTip.SetTip(button, $"{change.Path}\n{(moved.Conflict ? "Submodule conflict: both branches changed its commit" : "Submodule commit " + SubmoduleDiffCard.Move(moved.OldCommit, moved.NewCommit))}");
        var skipClick = false;
        var claimReviewPreview = false;
        button.Click += (_, _) =>
        {
            if (skipClick) { skipClick = false; return; }
            OpenChanges(change);
            claimReviewPreview = Layout.Selected(Layout.View.FocusedCenter) is { Kind: "changes", Preview: true };
        };
        button.DoubleTapped += (_, e) => { skipClick = true; _ = OpenDiffAsync(change, claimPreview: claimReviewPreview); e.Handled = true; };
        button.PointerReleased += (_, _) => skipClick = false;
        var actions = new Button
        {
            Content = Ui.Icon("arrowDown"),
            Width = ChangeActionsSize,
            Height = ChangeActionsSize,
            Padding = new(0),
            Margin = new(0, 0, LayoutRoles.RowInset, 0),
            BorderThickness = new(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Classes.Add("change-actions");
        AutomationProperties.SetName(actions, "Actions for " + change.Path);
        button.ContextMenu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight, PlacementTarget = actions };
        // A row can outlive a workspace switch, so the menu's actions take the workspace shown as it opens.
        ActionTarget? opened = null;
        button.ContextMenu.Opening += (_, _) => opened = Target();
        button.ContextMenu.Items.Add(Ui.Menu("View", () => OpenChanges(change)));
        button.ContextMenu.Items.Add(Ui.Menu("Open as tab", () => _ = OpenDiffAsync(change)));
        if (change.Pointer is null) button.ContextMenu.Items.Add(Ui.Menu("Jump to file", () => _ = BrowseDocumentAsync(change.Path, true)));
        button.ContextMenu.Items.Add(Ui.IconMenu("Copy relative path", () => _ = CopyChangePathAsync(change.Path), ActionIcon.CopyPath));
        var canStage = selectedCommit is null && (comparison.Length == 0 || changeScope is "Uncommitted" or "Staged");
        button.ContextMenu.Items.Add(Ui.Menu(change.Pointer is null ? "Stage file" : "Stage submodule commit", () => _ = GitActionAsync(opened ?? Target(), new("stage", change.Path)), canStage && change.WorktreeStatus != " "));
        button.ContextMenu.Items.Add(Ui.Menu(change.Pointer is null ? "Unstage file" : "Unstage submodule commit", () => _ = GitActionAsync(opened ?? Target(), new("unstage", change.Path)), canStage && change.IndexStatus is not (" " or "?")));
        if (change.Pointer is { Conflict: false, OldCommit.Length: > 0, NewCommit.Length: > 0 } && canStage)
            button.ContextMenu.Items.Add(Ui.Menu("Go back to recorded commit", () => _ = GitActionAsync(opened ?? Target(), new("restore-submodule", change.Path), "Couldn't go back to the recorded commit")));
        if (CanExcludeTereditor(change))
        {
            button.ContextMenu.Items.Add(new Separator());
            button.ContextMenu.Items.Add(Ui.Menu("Exclude locally (.git/info/exclude)", () => _ = ExcludeTereditorAsync(projectRequest)));
        }
        var wrapper = new Grid();
        wrapper.Children.Add(button); wrapper.Children.Add(actions);
        var frame = new Border { Child = wrapper, Tag = new ChangeFrameKey(change, label, canStage, FileIconAnswer(change.Path)) };
        frame.Classes.Add("change-row");
        changeFrames.Add((frame, change));
        frame.Classes.Set("active", IsActiveDiff(change));
        actions.Click += (_, _) => button.ContextMenu.Open(button);
        button.ContextMenu.Opened += (_, _) => frame.Classes.Add("menu-open");
        button.ContextMenu.Closed += (_, _) => frame.Classes.Remove("menu-open");
        return frame;
    }

    private Border ListRow(ChangeFrameKey key)
    {
        var row = (Border)ChangeRow(key.Change, key.Label);
        row.Margin = new Thickness(0, 0, 0, 2);
        // A row scrolled out of the list is dropped, so the active-row pass does not keep visiting it.
        row.DetachedFromLogicalTree += (_, _) => changeFrames.RemoveAll(entry => ReferenceEquals(entry.Frame, row));
        return row;
    }

    private async Task CopyChangePathAsync(string path)
    {
        if (Clipboard is not null) await Clipboard.SetTextAsync(path);
    }

    private DockTab DiffTab(GitChange change)
    {
        var reference = selectedCommit?.Sha ?? comparison;
        var scope = selectedCommit is not null ? "commit" : changeScope == "Uncommitted" ? "uncommitted" : comparison.Length > 0 && changeScope != "Staged" ? "branch" :
            change.IndexStatus == "?" ? "untracked" : changeScope == "Staged" ? "staged" : "all";
        var identity = scope == "branch" ? "" : reference;
        return new($"diff:{scope}:{identity}:{change.Path}", Path.GetFileName(change.Path) + " · Diff", "diff", change.Path, Scope: scope, Comparison: reference);
    }

    private bool IsChangeViewed(GitChange change) => reviewStates.GetValueOrDefault(workspaceRoot + ":" + ChangesTab().Id)?.Viewed.Contains(change.Path) == true;

    private bool IsActiveDiff(GitChange change) => Layout.Selected(Layout.View.FocusedCenter) is { } selected &&
        (selected.Kind == "diff" && selected.Id == DiffTab(change).Id || selected.Kind == "changes" && selected.Id == ChangesTab().Id &&
            reviewStates.GetValueOrDefault(workspaceRoot + ":" + selected.Id)?.ActivePath == change.Path);

    private void UpdateActiveChangeRows()
    {
        foreach (var (frame, change) in changeFrames)
        {
            frame.Classes.Set("active", IsActiveDiff(change));
            var viewed = IsChangeViewed(change);
            foreach (var text in frame.GetLogicalDescendants().OfType<TextBlock>())
                if (text.Name == "ChangeViewed") text.IsVisible = viewed;
                else if (text.Classes.Contains("change-path-dir") || text.Classes.Contains("change-path-base")) text.Opacity = viewed ? .6 : 1;
        }
    }

    private void RetargetDiffTabs() => Layout.Geometry(state =>
    {
        if (!state.Workspaces.TryGetValue(workspaceRoot, out var view)) return;
        foreach (var tabs in view.Documents.Values)
            for (var index = 0; index < tabs.Count; index++)
                if (tabs[index] is { Scope: "branch" } tab && tab.Kind is "diff" or "changes" && tab.Comparison != comparison) tabs[index] = tab with { Comparison = comparison };
    });

    private async Task OpenDiffAsync(GitChange change, DockTab? scopeTab = null, bool claimPreview = false)
    {
        var request = BeginNavigation();
        var tab = scopeTab is null ? DiffTab(change) : scopeTab with
        {
            Id = $"diff:{scopeTab.Scope}:{(scopeTab.Scope == "branch" ? "" : scopeTab.Comparison)}:{change.Path}",
            Title = Path.GetFileName(change.Path) + " · Diff",
            Kind = "diff",
            Path = change.Path
        };
        try
        {
            var diff = await host.GetDiffAsync(change.Path, tab.Scope, tab.Comparison, lifetime.Token);
            var destination = AcceptNavigation(request);
            if (destination is null) return;
            var key = workspaceRoot + ":" + tab.Id;
            documents[key] = new(change.Path, diff); DropDocumentContent(key);
            Layout.Open(tab, true, destination, claimPreview: claimPreview);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
    }

    /// <summary>
    /// Applies a Git action in the workspace it was prepared for and refreshes the panels; false when it failed (already
    /// reported) or that workspace is no longer the one shown.
    /// </summary>
    /// <summary>For checks: marks Git as loading, as a mount does, so a Git action can be tried against that state.</summary>
    internal void BeginGitLoadingForCheck() { gitLoading = true; gitError = null; RefreshGitPanels(); }

    /// <summary>For checks: whether the Git load is still shown as running.</summary>
    internal bool GitLoadingForCheck => gitLoading;

    /// <summary>For checks: applies a Git action to the shown workspace.</summary>
    internal Task<bool> GitActionForCheckAsync(GitAction action) => GitActionAsync(Target(), action);

    private async Task<bool> GitActionAsync(ActionTarget at, GitAction action, string? failure = null)
    {
        // A menu opened in a workspace that was removed since acts nowhere: its session names a folder that is gone.
        if (at.Removed.IsCancellationRequested) return false;
        var request = projectRequest;
        var sameWorkspace = at.Workspace == workspaceRoot;
        if (sameWorkspace) gitRefresh?.Cancel();
        var settled = false;
        try
        {
            var snapshot = await at.Host.ApplyGitActionAsync(action, lifetime.Token);
            if (request != projectRequest || at.Workspace != workspaceRoot) return false;
            gitRefresh?.Cancel();
            ClearError();
            if (changeScope == "Staged" || selectedCommit is not null || comparison.Length > 0) { settled = true; await RefreshGitAsync(request); }
            else
            {
                git = snapshot; gitLoading = false; gitError = null; settled = true;
                RefreshGitPanels();
            }
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (failure is null) Report(error); else ReportDialogFailure(failure, error);
            return false;
        }
        finally
        {
            // The action cancelled a refresh that was loading; if it failed or left early, nothing else clears the loading
            // state, and the panel stays unclickable. Read again so it ends.
            if (!settled && sameWorkspace && gitLoading && request == projectRequest && at.Workspace == workspaceRoot && WorkspaceMounted && !lifetime.IsCancellationRequested)
                _ = RefreshGitAsync(request);
        }
    }

}

/// <summary>
/// The Changes toolbar: scope picker, comparison target, then the List | Tree toggle at the right, on one 32 px row
/// when everything fits at its natural width; otherwise the comparison target moves to a second row of its own,
/// so it is never clipped while a full row could show it. Children: scope, toggle, then the optional comparison.
/// </summary>
internal sealed class ChangesToolbarLayout : Panel
{
    private const double Row = 32, Gap = 4;

    /// <summary>Whether the last measure put the comparison target on its own row.</summary>
    internal bool Wrapped { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(Size.Infinity);
        var width = Children.Sum(child => child.DesiredSize.Width) + Gap * Math.Max(0, Children.Count - 1);
        Wrapped = Children.Count > 2 && width > availableSize.Width;
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), Wrapped ? Row * 2 : Row);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2) return finalSize;
        var scope = Children[0];
        var toggle = Children[1];
        Control? compare = Children.Count > 2 ? Children[2] : null;
        static Rect Centered(Control child, double x, double top, double width) =>
            new(x, top + Math.Max(0, (Row - child.DesiredSize.Height) / 2), Math.Max(0, width), child.DesiredSize.Height);
        var toggleWidth = Math.Min(toggle.DesiredSize.Width, finalSize.Width);
        var toggleLeft = finalSize.Width - toggleWidth;
        toggle.Arrange(Centered(toggle, toggleLeft, 0, toggleWidth));
        var scopeWidth = Math.Min(scope.DesiredSize.Width, toggleLeft - Gap);
        scope.Arrange(Centered(scope, 0, 0, scopeWidth));
        if (compare is null) return finalSize;
        if (Wrapped) compare.Arrange(Centered(compare, 0, Row, Math.Min(compare.DesiredSize.Width, finalSize.Width)));
        else
        {
            var left = scopeWidth + Gap;
            compare.Arrange(Centered(compare, left, 0, Math.Min(compare.DesiredSize.Width, toggleLeft - Gap - left)));
        }
        return finalSize;
    }
}