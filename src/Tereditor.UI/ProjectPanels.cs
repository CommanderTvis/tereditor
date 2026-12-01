using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Panels;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private readonly Dictionary<string, IReadOnlyList<ProjectFile>> folderCache = [];
    private readonly HashSet<string> expandedFolders = [];

    public Func<Task<string?>>? FolderPicker { get; set; }
    private int projectPicker;

    private async Task PickProjectAsync()
    {
        var picker = ++projectPicker;
        if (remote) { await EnterHostPathAsync(null); return; }
        string? path;
        try
        {
            path = FolderPicker is { } custom ? await custom() : (await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = "Open project", AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (picker == projectPicker) await EnterHostPathAsync(error.Message);
            return;
        }
        if (picker == projectPicker && path is not null) await OpenPickedProjectAsync(path);
    }

    private async Task EnterHostPathAsync(string? pickerError)
    {
        var picker = ++projectPicker;
        var path = await Dialogs.HostPath(this, workspaceRoot, pickerError, remote);
        if (path is null || picker != projectPicker) return;
        projectPicker++;
        await OpenPickedProjectAsync(path);
    }

    private async Task CreateProjectAsync()
    {
        var parent = Path.GetDirectoryName(projectRoot.Length > 0 ? projectRoot : workspaceRoot) ?? "";
        Func<Task<string?>>? pick = remote ? null : async () => FolderPicker is { } custom ? await custom()
            : (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Create project in", AllowMultiple = false }))
                .FirstOrDefault()?.TryGetLocalPath();
        var path = await Dialogs.CreateProject(this, parent, pick,
            (into, name) =>
            {
                var session = host;
                return Task.Run(async () => await session.CreateProjectAsync(into, name, lifetime.Token), lifetime.Token);
            });
        if (path is not null) await OpenPickedProjectAsync(path);
    }

    private async Task CloneProjectAsync()
    {
        var parent = Path.GetDirectoryName(projectRoot.Length > 0 ? projectRoot : workspaceRoot) ?? "";
        if (parent.Length == 0) parent = workbench.CloneFolder;
        Func<Task<string?>>? pick = remote ? null : async () => FolderPicker is { } custom ? await custom()
            : (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Clone into", AllowMultiple = false }))
                .FirstOrDefault()?.TryGetLocalPath();
        // The clone runs git for up to ten minutes; it never runs on the dispatcher.
        var path = await Dialogs.CloneProject(this, parent, pick,
            (url, into, name, depth) =>
            {
                var session = host;
                return Task.Run(async () => await session.CloneProjectAsync(url, into, name, depth, lifetime.Token), lifetime.Token);
            });
        if (path is not null) await OpenPickedProjectAsync(path);
    }

    private async Task OpenPickedProjectAsync(string path)
    {
        try
        {
            var picker = projectPicker;
            var kind = await host.InspectProjectPathAsync(path, lifetime.Token);
            if (picker != projectPicker) return;
            // An open the user asked for by path has no surface of its own to fail on, so it says so in a notice.
            Exception? failure = kind switch
            {
                ProjectPathKind.Missing => new IOException("No such folder: " + path),
                ProjectPathKind.NotDirectory => new IOException("Not a folder: " + path),
                _ => null
            };
            if (failure is null) await OpenWorkspaceAsync(path, true, home: true, failed: error => failure = error);
            if (failure is not null)
            {
                Console.Error.WriteLine(failure);
                await Dialogs.Notice(this, "Couldn't open project", failure.Message);
                return;
            }
            if (!WorkspaceMounted) return;
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
    }

    private Control FilesPanel()
    {
        var panel = new FilesPaneFrame { Name = "FilesPanel", IsHitTestVisible = WorkspaceMounted && !switchingWorkspace };
        var tree = new DrawnTree { Name = "FilesTree", Background = Ui.Sidebar, Margin = new Thickness(4, 12, 12, 12) };
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, ScrollBarVisibility.Auto);
        var directoryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        directoryTimer.Tick += (_, _) =>
        {
            if (panel.IsEffectivelyVisible && WorkspaceMounted && fileProjectRefresh is null)
                _ = RefreshFileProjectsAsync(projectRequest, false);
        };
        panel.AttachedToVisualTree += (_, _) => directoryTimer.Start();
        panel.DetachedFromVisualTree += (_, _) => directoryTimer.Stop();
        WireFileDragging(tree, panel);
        tree.SetRoots(FileEntries([], folderCache.GetValueOrDefault("") ?? [], tree));
        Ui.Place(panel, FilesHeader(), 1);
        Ui.Place(panel, tree, 3);
        WireFilesFind(panel);
        // The panel is registered by the caller; mode and marks look it up there once it is.
        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(toolContent.GetValueOrDefault("files"), panel)) ApplyFilesMode(panel); });
        return panel;
    }

    private DrawnTreeEntry FileNode(ProjectFile file, DrawnTree tree, bool ignoredParent = false)
    {
        var entry = new DrawnTreeEntry(file.Path, file.Name)
        {
            Tag = file,
            Help = file.Path,
            Tip = ProjectFileTip(file),
            Muted = file.GitIgnored || ignoredParent,
            Italic = file.GitIgnored || ignoredParent,
            CanExpand = file.IsDirectory,
            IconKey = _ => ProjectFileIconKey(file),
            Icon = _ => ProjectFileIcon(file)
        };
        entry.Menu = () => FileActions(file, () => tree.Expand(entry, true));
        if (file.IsDirectory)
        {
            // A folder opens when it or a folder inside it was left expanded, so a compact chain that splits keeps its expansion.
            entry.Expanded = expandedFolders.Contains(file.Path) || expandedFolders.Any(path => HostPaths.IsUnder(path, file.Path));
            async Task Expand()
            {
                if (expandedFolders.Add(file.Path)) SaveFilesTree();
                if (folderCache.ContainsKey(file.Path)) return;
                var request = projectRequest;
                try
                {
                    if (!WorkspaceMounted) return;
                    var session = host;
                    var entries = await Task.Run(async () => await session.ListFilesAsync(file.Path, lifetime.Token), lifetime.Token);
                    if (request != projectRequest) return;
                    folderCache[file.Path] = entries;
                    entry.Children = FileEntries(entry.Children, entries, tree, entry.Muted);
                    tree.SetRoots(tree.Roots);
                }
                catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
            }
            entry.ExpansionChanged = expanded =>
            {
                if (expanded) _ = Expand();
                // Collapsing forgets the folders inside too, or they would reopen it on the next rebuild.
                else if (expandedFolders.RemoveWhere(path => path == file.Path || HostPaths.IsUnder(path, file.Path)) > 0) SaveFilesTree();
            };
            entry.Activate = _ => tree.Expand(entry, !entry.Expanded);
            if (entry.Expanded) _ = Expand();
        }
        else entry.Activate = clicks =>
        {
            if (WorkspaceMounted && toolContent.GetValueOrDefault("files")?.IsHitTestVisible == true)
                _ = BrowseDocumentAsync(file.Path, clicks >= 2);
        };
        return entry;
    }

    // Each platform's file manager has its own name, and the wrong one reads as a bug.
    private static readonly string RevealLabel = Tereditor.Host.Core.FileManagerReveal.Label(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows());

    private ContextMenu FileActions(ProjectFile file, Action expand)
    {
        // New creates inside a folder row and beside a file row; a compact chain's row stands for its deepest folder.
        var parent = HostPaths.Parent(file.Path);
        var into = file.IsDirectory ? file.Path : parent;
        var menu = new ContextMenu { Name = "FileNodeActions" };
        // The menu is built as it opens, so its actions belong to the workspace whose row was asked.
        var at = Target();
        // Only some rows carry an icon; the menu's shared icon column keeps every label on the same edge.
        void Add(string header, string name, Action action, ActionIcon? icon = null)
        {
            var item = icon is { } semantic ? Ui.IconMenu(header, action, semantic) : Ui.Menu(header, action);
            item.Name = name;
            menu.Items.Add(item);
        }
        Add("New file…", "FileNodeNewFile", () => _ = CreatePathAsync(at, into, false, expand), ActionIcon.NewFile);
        Add("New folder…", "FileNodeNewFolder", () => _ = CreatePathAsync(at, into, true, expand), ActionIcon.NewFolder);
        menu.Items.Add(new Separator());
        // The file lives on the host's machine, so a remote host has no file manager to show it in.
        if (!remote) Add(RevealLabel, "FileNodeReveal", () => _ = FileActionAsync(at, new("reveal", file.Path)));
        Add("Copy relative path", "FileNodeCopyRelativePath", () => _ = CopyTextAsync(file.Path), ActionIcon.CopyPath);
        Add("Copy absolute path", "FileNodeCopyPath", () => _ = CopyTextAsync(Path.Combine(workspaceRoot, file.Path)), ActionIcon.CopyAbsolutePath);
        Add("Rename…", "FileNodeRename", () => _ = RenamePathAsync(at, file));
        Add("Move…", "FileNodeMove", () => _ = TransferPathAsync(at, file, false));
        Add("Copy…", "FileNodeCopy", () => _ = TransferPathAsync(at, file, true));
        Add(file.IsDirectory ? "Delete folder…" : "Delete file…", "FileNodeDelete", () => _ = TrashPathAsync(at, file), ActionIcon.Delete);
        ProjectFileActions(menu, file);
        var offered = FileActionItems(new(workspaceRoot, file.Path, file.IsDirectory));
        if (offered.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var item in offered) menu.Items.Add(item);
        }
        return menu;
    }

    private static bool PathListed(IReadOnlyList<ProjectFile> entries, string path) => entries.Any(entry =>
        entry.Path == path || HostPaths.IsUnder(entry.Path, path));

    private async Task CreatePathAsync(ActionTarget at, string folder, bool directory, Action expand)
    {
        string Entry(string name) => HostPaths.Join(folder, name);
        // A collapsed folder has not been listed yet; its names are needed to warn about a collision as it is typed.
        if (!folderCache.TryGetValue(folder, out var entries))
        {
            try { entries = await at.Host.ListFilesAsync(folder, lifetime.Token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { entries = []; }
            catch (Exception error) when (error is not OperationCanceledException) { Report(error); return; }
            if (at.Workspace != workspaceRoot) return;
        }
        await Dialogs.PathName(this, directory ? "New folder" : "New file", "", "Create",
            name => PathListed(entries, Entry(name)), async name =>
            {
                await at.Host.ApplyFileActionAsync(new(directory ? "create-folder" : "create-file", Entry(name)) { WorkspaceRoot = at.Workspace }, lifetime.Token);
                if (at.Workspace != workspaceRoot) return;
                expand();
                await RefreshFilesAsync(projectRequest);
                if (!directory) await BrowseDocumentAsync(Entry(name), true);
            }, dismiss: at.Removed);
    }

    private async Task RenamePathAsync(ActionTarget at, ProjectFile file)
    {
        var parent = HostPaths.Parent(file.Path);
        string Entry(string name) => HostPaths.Join(parent, name);
        var siblings = folderCache.GetValueOrDefault(parent) ?? [];
        await Dialogs.PathName(this, "Rename " + Path.GetFileName(file.Path), Path.GetFileName(file.Path), "Rename",
            name => !string.Equals(Entry(name), file.Path, StringComparison.OrdinalIgnoreCase) && PathListed(siblings, Entry(name)),
            async name =>
            {
                await at.Host.ApplyFileActionAsync(new("rename", file.Path, Entry(name)) { WorkspaceRoot = at.Workspace }, lifetime.Token);
                // The tabs follow in the renamed file's own workspace, shown or not.
                FollowRename(at.Workspace, file.Path, Entry(name));
                await RefreshFilesAsync(projectRequest);
            }, dismiss: at.Removed);
    }

    private async Task TransferPathAsync(ActionTarget at, ProjectFile file, bool copy)
    {
        var workspace = at.Workspace;
        var request = projectRequest;
        static string Entry(string path) => HostPaths.Join("", path);
        await Dialogs.PathName(this, (copy ? "Copy " : "Move ") + Path.GetFileName(file.Path), file.Path, copy ? "Copy" : "Move",
            path => folderCache.Values.Any(entries => PathListed(entries, Entry(path))), async path =>
            {
                if (workspace != workspaceRoot || request != projectRequest) throw new IOException("The workspace changed. Close this dialog and try again.");
                var target = Entry(path);
                if (!CanTransferPath(file.Path, target)) throw new IOException("Choose a destination outside the source file or folder.");
                await Task.Run(async () => await at.Host.ApplyFileActionAsync(new(copy ? "copy" : "rename", file.Path, target) { WorkspaceRoot = workspace }, lifetime.Token), lifetime.Token);
                if (workspace != workspaceRoot || request != projectRequest) return;
                if (!copy) FollowRename(workspace, file.Path, target);
                var parents = new List<string>();
                for (var parent = HostPaths.Parent(target); parent.Length > 0; parent = HostPaths.Parent(parent))
                {
                    parents.Add(parent); expandedFolders.Add(parent);
                }
                await RefreshFilesAsync(request, parents);
                if (workspace != workspaceRoot || request != projectRequest) return;
                if (toolContent.GetValueOrDefault("files")?.FindControl<DrawnTree>("FilesTree") is { } tree)
                    foreach (var parent in parents.AsEnumerable().Reverse())
                        if (tree.Rows.FirstOrDefault(entry => entry.Tag is ProjectFile folder && folder.IsDirectory && folder.Path == parent) is { } entry)
                            tree.Expand(entry, true);
            }, explanation: "Destination path relative to this workspace. Existing files and folders are not replaced.", selectStem: false, dismiss: at.Removed);
    }

    private async Task TrashPathAsync(ActionTarget at, ProjectFile file)
    {
        var name = Path.GetFileName(file.Path);
        var kind = file.IsDirectory ? "Delete folder" : "Delete file";
        if (!await Dialogs.Confirm(this, $"Delete {name}?",
            $"{name} moves to the {(OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash")}, where it can be restored.", kind, "FileNodeDeleteConfirm", at.Removed)) return;
        await FileActionAsync(at, new("trash", file.Path));
    }

    private async Task FileActionAsync(ActionTarget at, FileAction action)
    {
        try
        {
            await at.Host.ApplyFileActionAsync(action with { WorkspaceRoot = at.Workspace }, lifetime.Token);
            // The local watcher refreshes the tree too; a remote workspace has only this refresh.
            if (action.Kind != "reveal") await RefreshFilesAsync(projectRequest);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
    }

    private static bool IsOwnHeader(TreeViewItem node, Control source)
    {
        return ReferenceEquals(source is TreeViewItem ? source : source.GetVisualAncestors().OfType<TreeViewItem>().FirstOrDefault(), node);
    }

    private readonly HashSet<string> specsReseated = [];
    private TreeView? specsTree;
    private StackPanel? specsFailure;

    private Control SpecsPanel()
    {
        var panel = new Grid { Name = "SpecsPanel", RowDefinitions = new RowDefinitions("Auto,*") };
        var tree = new TreeView { Name = "SpecsTree", Background = Ui.Sidebar, Margin = new Thickness(4, 12, 12, 12) };
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, ScrollBarVisibility.Disabled);
        var message = Ui.Text("", Ui.Hint, 12);
        message.Name = "SpecsError"; message.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        var failure = new StackPanel { Name = "SpecsFailure", Spacing = 4, Margin = new Thickness(12, 8, 12, 0), IsVisible = false, Children = { message } };
        var retry = Ui.Button("Retry", () => _ = PopulateSpecsAsync(tree, failure));
        retry.Name = "SpecsRetry"; retry.HorizontalAlignment = HorizontalAlignment.Left;
        failure.Children.Add(retry);
        Ui.Place(panel, failure); Ui.Place(panel, tree, 1);
        specsTree = tree; specsFailure = failure;
        if (WorkspaceMounted) _ = PopulateSpecsAsync(tree, failure);
        return panel;
    }

    /// <summary>Re-reads the mounted Specs panel in place; a panel that is not built yet reads when it is.</summary>
    private void RefreshSpecs()
    {
        if (toolContent.ContainsKey("specs") && specsTree is { } tree && specsFailure is { } failure) _ = PopulateSpecsAsync(tree, failure);
    }

    private async Task PopulateSpecsAsync(TreeView tree, StackPanel failure)
    {
        var request = projectRequest; var workspace = workspaceRoot;
        try
        {
            var session = host;
            var specs = await Task.Run(async () => await session.ListSpecsAsync(lifetime.Token), lifetime.Token);
            if (request != projectRequest || workspace != workspaceRoot) return;
            var nodes = new List<TreeViewItem>();
            if (specs.Count == 0 && specsReseated.Add(workspace)) ReseatEmptySpecs();
            var byParent = specs.GroupBy(spec => spec.Parent).ToDictionary(group => group.Key, group => group.ToArray());
            var ids = specs.Select(spec => spec.Id).ToHashSet();
            var roots = specs.Where(spec => spec.Parent.Length == 0 || !ids.Contains(spec.Parent)).ToArray();
            var placed = new HashSet<string>();
            TreeViewItem Build(SpecDocument spec, int depth)
            {
                placed.Add(spec.Id);
                var main = depth == 0 && spec.Type == "goal-and-requirements";
                var row = (Grid)TreeRow(spec.Type.Contains("goal", StringComparison.Ordinal) ? "bookFill" :
                    spec.Type.Contains("module", StringComparison.Ordinal) ? "box" : "stack",
                    System.Text.RegularExpressions.Regex.Replace(spec.Title, @"\s+[—–]\s+", " · "), main);
                row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                var role = Ui.Text(main ? "Main spec" : spec.Type switch
                {
                    "goal-and-requirements" => "GOAL",
                    "architecture-design" => "ARCH",
                    "module-design" => "MODULE",
                    "submodule-design" => "SUBMODULE",
                    "task-spec" => "TASK",
                    _ => System.Text.RegularExpressions.Regex.Replace(spec.Type, @"[-_\s]+", " ").Trim().ToUpperInvariant() is { Length: > 0 } tag ? tag : "SPEC"
                }, main ? Ui.Accent : Ui.Hint, 12);
                role.Name = "SpecRole"; role.IsVisible = false; role.Margin = new Thickness(8, 0, 0, 0);
                Ui.Place(row, role, 0, 3);
                var node = new TreeViewItem
                {
                    Header = row,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsExpanded = depth < 3,
                    Tag = spec.Path
                };
                void UpdateRole() => role.IsVisible = row.IsPointerOver || node.IsKeyboardFocusWithin;
                row.Background = Avalonia.Media.Brushes.Transparent;
                row.PointerEntered += (_, _) => role.IsVisible = true;
                row.PointerExited += (_, _) => role.IsVisible = node.IsKeyboardFocusWithin;
                node.GotFocus += (_, _) => UpdateRole();
                node.LostFocus += (_, _) => UpdateRole();
                AutomationProperties.SetName(node, spec.Title);
                AutomationProperties.SetHelpText(node, spec.Path + " · " + role.Text);
                RowActivation.OnActivate(node, source => IsOwnHeader(node, source) && source is not ToggleButton && !source.GetVisualAncestors().OfType<ToggleButton>().Any(),
                    clicks => _ = BrowseDocumentAsync(spec.Path, clicks == 2));
                node.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _ = BrowseDocumentAsync(spec.Path, true); e.Handled = true; } };
                if (depth < 32 && byParent.TryGetValue(spec.Id, out var children))
                    foreach (var child in children.Where(child => !placed.Contains(child.Id))) node.Items.Add(Build(child, depth + 1));
                return node;
            }
            foreach (var spec in roots) nodes.Add(Build(spec, 0));
            foreach (var spec in specs.Where(spec => !placed.Contains(spec.Id))) nodes.Add(Build(spec, 0));
            if (nodes.Count == 0) nodes.Add(new TreeViewItem { Header = Ui.Text("No specifications in this project", Ui.Hint, 12) });
            tree.Items.Clear();
            foreach (var node in nodes) tree.Items.Add(node);
            failure.IsVisible = false;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The tree keeps what it last showed; the hint says it may be stale and offers the read again.
            if (request != projectRequest) return;
            ((TextBlock)failure.Children[0]).Text = "Specs could not be loaded: " + error.Message;
            failure.IsVisible = true;
            Console.Error.WriteLine("Specs could not be loaded: " + error.Message);
        }
    }

    /// <summary>
    /// A workspace without a spec graph opens its rail on the next tool rather than on the empty Specs panel.
    /// Applied once per workspace, and only to a group still on the seeded first tool; Specs stays docked.
    /// </summary>
    private void ReseatEmptySpecs()
    {
        foreach (var group in Layout.State.Groups.Where(group => group.Region != "center" && group.Tools.Count > 1 && group.Tools[0].Id == "specs"))
            if (Layout.Selected(group.Id)?.Id == "specs") Layout.Reseat(group.Id, group.Tools[1].Id);
    }

    private static Control TreeRow(string icon, string title, bool primary = false)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("14,4,*") };
        Ui.Place(row, Ui.Icon(icon, primary ? Ui.Accent : null, 14));
        Ui.Place(row, Ui.Text(title), 0, 2);
        return row;
    }
}