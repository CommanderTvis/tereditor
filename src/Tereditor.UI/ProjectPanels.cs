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
        // The remove key runs the row menu's Move to Trash, confirmation included.
        tree.Remove = rows => _ = TrashPathsAsync(Target(), rows.Select(row => row.Tag).OfType<ProjectFile>().ToArray());
        tree.SetRoots(FileEntries([], folderCache.GetValueOrDefault("") ?? [], tree));
        // Rows open their own menu and handle the request; what reaches here is the blank space under them.
        tree.ContextRequested += (_, e) =>
        {
            if (e.Handled || !WorkspaceMounted) return;
            tree.ContextMenu?.Close();
            tree.ContextMenu = RootActions();
            tree.ContextMenu.Open(tree);
            e.Handled = true;
        };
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

    /// <summary>What the file menus call the file manager; null where the host's files are not on this computer.</summary>
    private string? FileRevealLabel => remote || OperatingSystem.IsBrowser() || OperatingSystem.IsAndroid() ? null : RevealLabel;

    /// <summary>Shows a file outside the workspace in this computer's file manager; checks replace it.</summary>
    internal Action<string> RevealOutsideWorkspace { get; set; } = Tereditor.Host.Core.FileManagerReveal.Reveal;

    // The Files tree and the tab menus reveal through here. The host's file actions stay inside the workspace, so a file
    // outside it, which only a local host offers, goes to the file manager directly, as a plugin's reveal does.
    private async Task RevealOnDiskAsync(ActionTarget at, string path)
    {
        var relative = HostPaths.IsAbsolute(path) ? HostPaths.Relative(at.Workspace, path) : path;
        if (HostPaths.StaysInside(relative))
        {
            await FileActionAsync(at, new("reveal", OperatingSystem.IsWindows() ? relative.Replace('\\', '/') : relative));
            return;
        }
        var reveal = RevealOutsideWorkspace;
        try
        {
            await Task.Run(() =>
            {
                var full = Path.GetFullPath(path, at.Workspace);
                if (!File.Exists(full) && !Directory.Exists(full)) throw new FileNotFoundException($"{path} no longer exists", full);
                reveal(full);
            }, lifetime.Token);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Report(error); }
    }

    private ContextMenu FileActions(ProjectFile file, Action expand)
    {
        // New creates inside a folder row and beside a file row; a compact chain's row stands for its deepest folder.
        var parent = HostPaths.Parent(file.Path);
        var into = file.IsDirectory ? file.Path : parent;
        var menu = new ContextMenu { Name = "FileNodeActions", Placement = PlacementMode.Pointer };
        // The menu is built as it opens, so its actions belong to the workspace whose row was asked.
        var at = Target();
        // Only some rows carry an icon; the menu's shared icon column keeps every label on the same edge.
        void Add(string header, string name, Action action, ActionIcon? icon = null)
        {
            var item = icon is { } semantic ? Ui.IconMenu(header, action, semantic) : Ui.Menu(header, action);
            item.Name = name;
            menu.Items.Add(item);
        }
        if (file.NotCheckedOut && state.Supports(HostProtocol.Submodules))
        {
            Add("Check out submodules", "FileNodeCheckOutSubmodules", () => _ = CheckOutSubmodulesAsync(at, []));
            Add("Check out only this submodule", "FileNodeCheckOutSubmodule", () => _ = CheckOutSubmodulesAsync(at, [file.Path]));
            menu.Items.Add(new Separator());
        }
        Add("New file…", "FileNodeNewFile", () => _ = CreatePathAsync(at, into, false, expand), ActionIcon.NewFile);
        Add("New folder…", "FileNodeNewFolder", () => _ = CreatePathAsync(at, into, true, expand), ActionIcon.NewFolder);
        menu.Items.Add(new Separator());
        if (file.IsDirectory && state.Supports(HostProtocol.FolderSearch))
            Add("Search in folder…", "FileNodeSearch", () => _ = SearchWorkspaceAsync(file.Path), ActionIcon.Search);
        // The file lives on the host's machine, so a remote host has no file manager to show it in.
        if (FileRevealLabel is { } revealLabel) Add(revealLabel, "FileNodeReveal", () => _ = RevealOnDiskAsync(at, file.Path));
        Add("Copy relative path", "FileNodeCopyRelativePath", () => _ = CopyTextAsync(file.Path), ActionIcon.CopyPath);
        Add("Copy absolute path", "FileNodeCopyPath", () => _ = CopyTextAsync(Path.Combine(workspaceRoot, file.Path)), ActionIcon.CopyAbsolutePath);
        Add("Rename…", "FileNodeRename", () => _ = RenamePathAsync(at, file));
        Add("Move…", "FileNodeMove", () => _ = TransferPathAsync(at, file, false));
        Add("Copy…", "FileNodeCopy", () => _ = TransferPathAsync(at, file, true));
        Add("Move to Trash…", "FileNodeDelete", () => _ = TrashPathAsync(at, file), ActionIcon.Delete);
        ProjectFileActions(menu, file);
        var offered = FileActionItems(new(workspaceRoot, file.Path, file.IsDirectory));
        if (offered.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var item in offered) menu.Items.Add(item);
        }
        return menu;
    }

    private ContextMenu RootActions()
    {
        var menu = new ContextMenu { Name = "FilesRootActions", Placement = PlacementMode.Pointer };
        var at = Target();
        var file = Ui.IconMenu("New file…", () => _ = CreatePathAsync(at, "", false, () => { }), ActionIcon.NewFile);
        file.Name = "FileNodeNewFile";
        var folder = Ui.IconMenu("New folder…", () => _ = CreatePathAsync(at, "", true, () => { }), ActionIcon.NewFolder);
        folder.Name = "FileNodeNewFolder";
        menu.Items.Add(file);
        menu.Items.Add(folder);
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

    private Task TrashPathAsync(ActionTarget at, ProjectFile file) => TrashPathsAsync(at, [file]);

    private async Task TrashPathsAsync(ActionTarget at, IReadOnlyList<ProjectFile> files)
    {
        // A folder takes what is selected inside it along; trashing the inside first would leave the folder with nothing to find.
        files = files.Where(file => !files.Any(other => other.Path != file.Path && HostPaths.IsUnder(file.Path, other.Path))).DistinctBy(file => file.Path).ToArray();
        if (files.Count == 0) return;
        var place = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
        var single = files.Count == 1;
        var name = single ? Path.GetFileName(files[0].Path) : $"{files.Count} items";
        if (!await Dialogs.Confirm(this, $"Move {name} to Trash?",
            $"{name} {(single ? "moves" : "move")} to the {place}, where {(single ? "it" : "they")} can be restored.", "Move to Trash", "FileNodeDeleteConfirm", at.Removed)) return;
        foreach (var file in files) await FileActionAsync(at, new("trash", file.Path));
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
}