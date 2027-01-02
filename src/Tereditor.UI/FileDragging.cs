using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Panels;
using Tereditor.UI.Terminal;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    /// <summary>
    /// Tracks one live drag started by a real press inside tereditor. Invalidated when the drag is canceled (window
    /// deactivation, capture loss, Escape, workspace change) or ended on drop/completion, so a stray release cannot move files.
    /// </summary>
    internal sealed class FileDragSession(Func<bool> isCanceled)
    {
        private bool ended;
        internal bool IsLive => !ended && !isCanceled();
        internal void End() => ended = true;
    }

    internal sealed record WorkspaceFileDrag(Workbench Owner, string Root, string Path, bool IsDirectory = false,
        FileDragSession? Session = null, WorkbenchWindow? SourceWindow = null);
    internal static readonly DataFormat<WorkspaceFileDrag> WorkspaceFileFormat = DataFormat.CreateInProcessFormat<WorkspaceFileDrag>("Tereditor.WorkspaceFile");

    /// <summary>Starts the platform drag for a Files tree entry; replaceable so checks can drive DragOver, Drop and cancellation without entering a native drag loop.</summary>
    internal Func<PointerPressedEventArgs, DataTransfer, DragDropEffects, Task<DragDropEffects>>? StartFileDrag { get; set; }

    internal static DataTransfer CreateWorkspaceFileData(WorkspaceFileDrag source, IStorageItem? file)
    {
        var item = DataTransferItem.Create(WorkspaceFileFormat, source);
        // macOS requires one pasteboard writer per drag image. Representations of
        // the same file belong on one item, including a native format for remote drags.
        if (file is not null) item.SetFile(file);
        else item.SetText(source.Path);
        var data = new DataTransfer();
        data.Add(item);
        return data;
    }

    /// <summary>
    /// A document tab dragged out of the window becomes a drag of its file, for other apps. Copy only: a drop must never
    /// move a file away from under its open tab.
    /// </summary>
    private async Task DragTabOutAsync(Docking.DockTab tab, PointerPressedEventArgs trigger, Func<bool> claim)
    {
        // A remote host's files are not on this computer, so there is nothing to hand to another app.
        if (remote || !WorkspaceMounted || switchingWorkspace || tab.IsTool || tab.Path.Length == 0) return;
        var root = workspaceRoot;
        var request = projectRequest;
        try
        {
            // A tab whose path names no file (a terminal, a page) finds nothing here and stays a docking drag.
            var item = await Task.Run(async () => await StorageProvider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(tab.Path, root))), lifetime.Token);
            if (item is null || root != workspaceRoot || request != projectRequest || switchingWorkspace || !claim()) return;
            var session = new FileDragSession(() => root != workspaceRoot || request != projectRequest || switchingWorkspace);
            try
            {
                using var data = CreateWorkspaceFileData(new(workbench, root, tab.Path, false, session, this), item);
                if (StartFileDrag is { } start) await start(trigger, data, DragDropEffects.Copy);
                else await DragDrop.DoDragDropAsync(trigger, data, DragDropEffects.Copy);
            }
            finally { session.End(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Report(error); }
    }

    private static DrawnTreeEntry? DragEntry(object? source) => source is Control control
        ? control.GetVisualAncestors().Prepend(control).OfType<DrawnTreeLabel>().FirstOrDefault()?.Entry : null;

    private bool CanAcceptWorkspaceFileDrag(WorkspaceFileDrag source, string folder) =>
        WorkspaceMounted && !switchingWorkspace &&
        ReferenceEquals(source.Owner, workbench) &&
        source.Root == workspaceRoot &&
        source.Session is { IsLive: true } &&
        (!ReferenceEquals(source.SourceWindow, this) || IsActive) &&
        CanDropPath(source.Path, folder);

    private void WireFileDragging(DrawnTree tree, Grid panel)
    {
        var progress = panel.FindControl<FileTransferProgress>("TransferProgress")!;
        DrawnTreeEntry? highlighted = null;
        void Clear() { tree.Background = Ui.Sidebar; if (highlighted is not null) { highlighted.DropTarget = false; tree.RefreshRows(); highlighted = null; } }
        void OnDeactivated(object? sender, EventArgs e) => Clear();
        tree.AttachedToVisualTree += (_, _) => { Deactivated -= OnDeactivated; Deactivated += OnDeactivated; };
        tree.DetachedFromVisualTree += (_, _) => { Deactivated -= OnDeactivated; Clear(); };
        tree.Drag = async drag =>
        {
            if (drag.Entry.Tag is not ProjectFile file || !WorkspaceMounted || switchingWorkspace || progress.Busy || !IsActive) return;
            var root = workspaceRoot;
            var request = projectRequest;
            try
            {
                IStorageItem? item = null;
                if (!remote)
                {
                    using var lookup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, drag.Token);
                    var uri = new Uri(Path.Combine(root, file.Path));
                    item = await Task.Run<IStorageItem?>(async () => file.IsDirectory ? await StorageProvider.TryGetFolderFromPathAsync(uri) : await StorageProvider.TryGetFileFromPathAsync(uri), lookup.Token);
                }
                if (root != workspaceRoot || request != projectRequest || !WorkspaceMounted || switchingWorkspace || progress.Busy || !IsActive) return;
                if (!drag.BeginNativeDrag()) return;
                var session = new FileDragSession(() => drag.IsCanceled || root != workspaceRoot || request != projectRequest || switchingWorkspace);
                try
                {
                    using var data = CreateWorkspaceFileData(new(workbench, root, file.Path, file.IsDirectory, session, this), item);
                    if (StartFileDrag is { } start) await start(drag.Trigger, data, DragDropEffects.Copy | DragDropEffects.Move);
                    else await DragDrop.DoDragDropAsync(drag.Trigger, data, DragDropEffects.Copy | DragDropEffects.Move);
                }
                finally
                {
                    session.End();
                    Clear();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Report(error); }
        };
        DragDrop.SetAllowDrop(tree, true);
        tree.AddHandler(DragDrop.DragLeaveEvent, (_, _) => Clear());
        tree.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            Clear();
            var entry = DragEntry(e.Source);
            var folder = entry?.Tag is ProjectFile file ? file.IsDirectory ? file.Path : HostPaths.Parent(file.Path) : "";
            var source = e.DataTransfer.TryGetValue(WorkspaceFileFormat);
            // A drag from another workbench names a path on its own host, which means nothing here, so it is refused.
            var valid = WorkspaceMounted && !switchingWorkspace && !progress.Busy && (source is null ? e.DataTransfer.Contains(DataFormat.File)
                : CanAcceptWorkspaceFileDrag(source, folder));
            var copy = e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control);
            e.DragEffects = valid ? source is null || copy ? DragDropEffects.Copy : DragDropEffects.Move : DragDropEffects.None;
            if (valid && entry is not null) { highlighted = entry; entry.DropTarget = true; tree.RefreshRows(); }
            if (valid && entry is null) tree.Background = Ui.PrimarySubtle;
            e.Handled = true;
        });
        tree.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            Clear();
            var entry = DragEntry(e.Source);
            var folder = entry?.Tag is ProjectFile file ? file.IsDirectory ? file.Path : HostPaths.Parent(file.Path) : "";
            var source = e.DataTransfer.TryGetValue(WorkspaceFileFormat);
            var files = e.DataTransfer.TryGetFiles()?.ToArray() ?? [];
            var copy = e.KeyModifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control);
            e.Handled = true;
            var workspace = workspaceRoot; var request = projectRequest; var at = Target();
            if (!WorkspaceMounted || switchingWorkspace || progress.Busy) return;
            try
            {
                if (source is not null)
                {
                    if (!CanAcceptWorkspaceFileDrag(source, folder)) return;
                    // Consume the drag session before yielding so a stray or duplicate release cannot replay the drop.
                    source.Session!.End();
                    var name = Path.GetFileName(source.Path);
                    var target = HostPaths.Join(folder, name);
                    if (!copy && source.IsDirectory)
                    {
                        var destination = folder.Length == 0 ? "the workspace root" : folder;
                        if (!await Dialogs.Confirm(this, $"Move {name}?",
                            $"Move {source.Path} into {destination}?",
                            "Move", "FileDropMoveFolderConfirm", at.Removed)) return;
                        if (workspace != workspaceRoot || request != projectRequest || !WorkspaceMounted || switchingWorkspace || progress.Busy) return;
                    }
                    var completed = false;
                    await progress.RunAsync(copy ? "Copying…" : "Moving…", lifetime.Token, async token =>
                    {
                        await Task.Run(async () => await at.Host.ApplyFileActionAsync(new(copy ? "copy" : "rename", source.Path, target) { WorkspaceRoot = workspace }, token), token);
                        completed = true;
                    });
                    if (!completed) return;
                    if (!copy) FollowRename(workspace, source.Path, target);
                    if (workspace != workspaceRoot || request != projectRequest) return;
                    if (entry is { CanExpand: true }) tree.Expand(entry, true);
                    await RefreshFilesAsync(request);
                    if (!copy && source.IsDirectory && workspace == workspaceRoot && request == projectRequest)
                    {
                        var destination = folder.Length == 0 ? "the workspace root" : folder;
                        Toasts.Push(State.ToastVariant.Info, $"Moved {name} into {destination}", duration: TimeSpan.FromSeconds(15), countdown: true,
                            action: State.ToastAction.Async("Undo", async () =>
                            {
                                if (at.Removed.IsCancellationRequested) return;
                                await Task.Run(async () => await at.Host.ApplyFileActionAsync(new("rename", target, source.Path) { WorkspaceRoot = workspace }, lifetime.Token), lifetime.Token);
                                FollowRename(workspace, target, source.Path);
                                if (workspace == workspaceRoot) await RefreshFilesAsync(projectRequest);
                            }));
                    }
                    return;
                }
                if (files.Length == 0) return;
                await progress.RunAsync("Copying files…", lifetime.Token, async token =>
                {
                    var entries = await ReadDroppedFilesAsync(files, token);
                    if (workspace != workspaceRoot || request != projectRequest) return;
                    await Task.Run(async () => await at.Host.ImportFilesAsync(new(workspace, folder, entries), token), token);
                });
                if (workspace != workspaceRoot || request != projectRequest) return;
                if (entry is { CanExpand: true }) tree.Expand(entry, true);
                await RefreshFilesAsync(request);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Report(error); }
        });
    }

    internal static bool CanDropPath(string path, string folder) => CanTransferPath(path, Path.Combine(folder, Path.GetFileName(path)));

    internal static bool CanTransferPath(string path, string target)
    {
        path = path.Replace('\\', '/'); target = target.Replace('\\', '/');
        var comparison = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return !target.Equals(path, comparison) && !target.StartsWith(path + "/", comparison);
    }

    /// <summary>Whether agent terminals show an Attach button (Android and the phone layout, where nothing can be dropped).</summary>
    internal bool AttachButtons { get; set; }

    /// <summary>Chooses files for the Attach button; replaceable so checks can supply a picker result.</summary>
    internal Func<Task<IReadOnlyList<IStorageItem>>>? PickAttachments { get; set; }

    /// <summary>Asks for a workspace-relative file for the Attach menu's workspace choice; replaceable for checks.</summary>
    internal Func<Task<string?>>? PickWorkspaceFile { get; set; }

    internal void WireTerminalFileDrop(TerminalView terminal)
    {
        var progress = new FileTransferProgress();
        terminal.Accessories.Children.Add(progress);
        DragDrop.SetAllowDrop(terminal, true);
        Control? Receiver() => terminal.Accessories.Children.FirstOrDefault(control =>
            control.GetValue(FileDrop.AcceptsProperty)?.Invoke() == true && control.GetValue(FileDrop.AttachProperty) is not null);
        bool Ready() => !terminal.IsExited && !terminal.IsFailed && !terminal.IsDetached && !terminal.IsWatching && terminal.Backend?.Started.IsCompletedSuccessfully == true;
        // Inserts host paths into the receiver's prompt if the terminal, its workspace and its agent are still the ones that asked.
        void Insert(Control receiver, string workspace, IReadOnlyList<string> paths)
        {
            if (workspace != workspaceRoot || switchingWorkspace || !Ready() || !ReferenceEquals(receiver, Receiver())) return;
            receiver.GetValue(FileDrop.AttachProperty)!(paths);
            terminal.FocusTerminal();
        }
        // Uploads external bytes to the host, then inserts the host paths. Returns false when nothing was attached.
        async Task<bool> Upload(Control receiver, string workspace, Func<CancellationToken, Task<IReadOnlyList<FileTransferEntry>>> read)
        {
            IReadOnlyList<string>? uploaded = null;
            await progress.RunAsync("Attaching files…", lifetime.Token, async token =>
            {
                var entries = await read(token);
                if (entries.Count == 0 || workspace != workspaceRoot || switchingWorkspace || !Ready()) return;
                var session = host;
                uploaded = await Task.Run(async () => await session.ImportFilesAsync(new(workspace, null, entries), token), token);
            });
            if (uploaded is null) return false;
            Insert(receiver, workspace, uploaded);
            return true;
        }
        terminal.GotFocus += (_, _) => { if (Receiver() is not null) lastAgentTerminal = new(terminal); };
        terminal.Output += DeliverSharedAttachments;
        terminal.AcceptsAttachments = () => !progress.Busy && Ready() && Receiver() is not null;
        terminal.AttachEntries = async entries =>
        {
            if (Receiver() is not { } receiver || progress.Busy || !Ready()) return false;
            try { return await Upload(receiver, terminal.Launch.WorkspaceRoot, _ => Task.FromResult(entries)); }
            catch (OperationCanceledException) { return false; }
        };
        if (AttachButtons)
        {
            Button attach = null!;
            ContextMenu menu = null!;
            MenuItem hostPath = null!;
            attach = Ui.Button("Attach", () => OpenAttachMenu());
            attach.Name = "TerminalAttach";
            attach.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            attach.Margin = new Thickness(8, 2);
            // Only a running Claude Code or Codex session that this client holds takes attachments.
            void Refresh() => attach.IsVisible = Ready() && Receiver() is not null;
            var upload = Ui.Menu(OperatingSystem.IsAndroid() ? "Upload file from phone…" : "Upload file from this device…", () => _ = AttachPickedAsync());
            upload.Name = "TerminalAttachUpload";
            hostPath = Ui.Menu("Choose path from host…", () => _ = AttachPathAsync(workspace => ChooseHostPathAsync(workspace)));
            hostPath.Name = "TerminalAttachHostPath";
            var workspaceFile = Ui.Menu("Choose file from workspace…", () => _ = AttachPathAsync(async workspace =>
                await (PickWorkspaceFile ?? ChooseWorkspaceFileAsync)() is { Length: > 0 } relative ? Path.Combine(workspace, relative) : null));
            workspaceFile.Name = "TerminalAttachWorkspace";
            menu = new ContextMenu { Name = "TerminalAttachMenu", Placement = PlacementMode.BottomEdgeAlignedLeft, PlacementTarget = attach, Items = { upload, hostPath, workspaceFile } };
            attach.ContextMenu = menu;
            terminal.Accessories.Children.Insert(0, attach);
            terminal.Accessories.Children.CollectionChanged += (_, _) => Refresh();
            terminal.Output += Refresh;
            terminal.AttachedToVisualTree += (_, _) => Refresh();
            Refresh();
            void OpenAttachMenu()
            {
                Refresh();
                if (Receiver() is null || progress.Busy || !Ready()) return;
                hostPath.IsVisible = state.Supports(HostProtocol.HostDirectoryBrowse);
                menu.Open(attach);
            }
            async Task AttachPickedAsync()
            {
                Refresh();
                if (Receiver() is not { } receiver || progress.Busy || !Ready()) return;
                var workspace = terminal.Launch.WorkspaceRoot;
                try
                {
                    var files = await (PickAttachments ?? PickFilesAsync)();
                    if (files.Count == 0) return;
                    await Upload(receiver, workspace, token => ReadDroppedFilesAsync(files, token));
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { Report(error); }
                finally { Refresh(); }
            }
            // A path that already exists on the host is inserted as is; nothing is uploaded.
            async Task AttachPathAsync(Func<string, Task<string?>> choose)
            {
                Refresh();
                if (Receiver() is not { } receiver || progress.Busy || !Ready()) return;
                var workspace = terminal.Launch.WorkspaceRoot;
                try
                {
                    if (await choose(workspace) is { Length: > 0 } path) Insert(receiver, workspace, [path]);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { Report(error); }
                finally { Refresh(); }
            }
        }
        // A dragged host path (a rail row or a Files pane entry) goes to an agent's prompt or, in a plain shell, to the prompt line quoted.
        bool Accepts(IDataTransfer data) => DraggedHostPath(data) is { } path ? Receiver() is not null || ShellQuotePath(path) is not null
            : Receiver() is not null && data.TryGetValue(WorkspaceFileFormat) is null && data.Contains(DataFormat.File);
        terminal.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var valid = !progress.Busy && Ready() && Accepts(e.DataTransfer);
            e.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            terminal.FileDropActive = valid;
            e.Handled = true;
        }, RoutingStrategies.Bubble);
        terminal.AddHandler(DragDrop.DragLeaveEvent, (_, _) => terminal.FileDropActive = false);
        terminal.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            terminal.FileDropActive = false;
            var receiver = Receiver();
            if (progress.Busy || !Ready() || !Accepts(e.DataTransfer)) return;
            var path = DraggedHostPath(e.DataTransfer);
            var row = e.DataTransfer.TryGetValue(WorkspacePathFormat) is not null;
            var files = e.DataTransfer.TryGetFiles()?.ToArray() ?? [];
            var workspace = terminal.Launch.WorkspaceRoot;
            e.Handled = true;
            try
            {
                if (path is not null)
                {
                    if (receiver is null)
                    {
                        // A plain shell: the quoted path is pasted (bracketed where the shell asked for it) with a space after it and no Enter.
                        if (workspace != workspaceRoot || switchingWorkspace || ShellQuotePath(path) is not { } quoted) return;
                        terminal.Paste(quoted + " ");
                        terminal.FocusTerminal();
                    }
                    // A worktree stays absolute in an agent prompt; a file keeps the form the agent gives any attachment.
                    else if (row && receiver.GetValue(FileDrop.InsertPathProperty) is { } insert)
                    {
                        if (workspace != workspaceRoot || switchingWorkspace || !Ready() || !ReferenceEquals(receiver, Receiver())) return;
                        insert(path);
                        terminal.FocusTerminal();
                    }
                    else Insert(receiver, workspace, [path]);
                    return;
                }
                if (files.Length == 0) return;
                var local = files.Select(item => item.TryGetLocalPath()).ToArray();
                if (receiver is null) return;
                if (!remote && local.All(file => file is not null)) Insert(receiver, workspace, local.Select(file => file!).ToArray());
                else await Upload(receiver, workspace, token => ReadDroppedFilesAsync(files, token));
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Report(error); }
        }, RoutingStrategies.Bubble);
    }

    private WeakReference<TerminalView>? lastAgentTerminal;
    private bool deliveringShares;

    private void WireSharedAttachments()
    {
        SharedAttachments.Changed += DeliverSharedAttachments;
        Closed += (_, _) => SharedAttachments.Changed -= DeliverSharedAttachments;
    }

    /// <summary>
    /// Sends files shared into the app to the most recently focused agent terminal of the shown workspace, or the
    /// only ready one. Items wait in the queue while no agent terminal can take them (not connected, no agent yet).
    /// </summary>
    private async void DeliverSharedAttachments()
    {
        if (!SharedAttachments.HasPending || deliveringShares || !WorkspaceMounted || switchingWorkspace) return;
        var ready = documentContent.Values.OfType<TerminalView>()
            .Where(terminal => terminal.Launch.WorkspaceRoot == workspaceRoot && terminal.AcceptsAttachments?.Invoke() == true).ToArray();
        TerminalView? last = null;
        lastAgentTerminal?.TryGetTarget(out last);
        var target = ready.FirstOrDefault(terminal => ReferenceEquals(terminal, last)) ?? (ready.Length == 1 ? ready[0] : null);
        if (target?.AttachEntries is not { } attach) return;
        var entries = SharedAttachments.Take();
        if (entries.Count == 0) return;
        deliveringShares = true;
        try { await attach(entries); }
        catch (Exception error) { Report(error); }
        finally { deliveringShares = false; }
    }

    // Browses the host from a folder (the workspace root unless given); folders are listed off the UI thread, cancelled with
    // the dialog or the window.
    private async Task<string?> ChooseHostPathAsync(string start, string title = "Choose path from host")
    {
        var request = projectRequest;
        var dialog = new PathBrowserDialog(title, start, async (path, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            var session = host;
            var listing = await Task.Run(async () => await session.ListHostDirectoryAsync(path, linked.Token), linked.Token);
            return new PathBrowserFolder(listing.Path, listing.Path, listing.Parent, listing.Home,
                listing.Entries.Select(entry => new PathBrowserEntry(entry.Name, HostChild(listing.Path, entry.Name), entry.IsDirectory)).ToArray());
        });
        return await ShowPathBrowserAsync(dialog, request);
    }

    // Lists the shown workspace one folder at a time from its root, as the Files tree does; returns a relative path.
    private async Task<string?> ChooseWorkspaceFileAsync()
    {
        var request = projectRequest;
        var dialog = new PathBrowserDialog("Choose file from workspace", "", async (path, token) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            var session = host;
            var files = await Task.Run(async () => await session.ListFilesAsync(path, linked.Token), linked.Token);
            var parent = path.Length == 0 ? null : path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            return new PathBrowserFolder(path, path.Length == 0 ? "Workspace root" : path, parent, null,
                files.Select(file => new PathBrowserEntry(file.Name, file.Path, file.IsDirectory, file.GitIgnored)).ToArray());
        });
        return await ShowPathBrowserAsync(dialog, request);
    }

    // Joins with the host's separator, not this client's: an Android client may browse a Windows host.
    internal static string HostChild(string directory, string name)
    {
        var separator = directory.Contains('\\') && !directory.Contains('/') ? '\\' : '/';
        return directory.TrimEnd('/', '\\') + separator + name;
    }

    private async Task<string?> ShowPathBrowserAsync(PathBrowserDialog dialog, long request)
    {
        var undim = Dim();
        string? picked;
        try { picked = await dialog.ShowAsync(this); }
        finally { undim(); }
        return request == projectRequest ? picked : null;
    }

    // Images first; the picker still allows any file.
    private async Task<IReadOnlyList<IStorageItem>> PickFilesAsync() => await StorageProvider.OpenFilePickerAsync(new()
    {
        Title = "Attach to the agent",
        AllowMultiple = true,
        FileTypeFilter = [FilePickerFileTypes.ImageAll, FilePickerFileTypes.All]
    });

    internal static Task<IReadOnlyList<FileTransferEntry>> ReadDroppedFilesAsync(IReadOnlyList<IStorageItem> files, CancellationToken token)
    {
        return OperatingSystem.IsBrowser() ? ReadFiles() : Task.Run(ReadFiles, token);

        async Task<IReadOnlyList<FileTransferEntry>> ReadFiles()
        {
            var entries = new List<FileTransferEntry>();
            long bytes = 0;
            async Task Read(IStorageItem item, string path, int depth)
            {
                token.ThrowIfCancellationRequested();
                if (depth > 128 || entries.Count >= 4096) throw new IOException("Drop at most 4096 entries with no more than 128 nested folders.");
                if (item.TryGetLocalPath() is { } local && new FileInfo(local).LinkTarget is not null) throw new IOException("Symbolic links cannot be transferred.");
                if (item is IStorageFolder folder)
                {
                    entries.Add(new(path, true, []));
                    await foreach (var child in folder.GetItemsAsync().WithCancellation(token)) await Read(child, path + "/" + child.Name, depth + 1);
                }
                else if (item is IStorageFile file)
                {
                    await using var input = await file.OpenReadAsync();
                    using var output = new MemoryStream();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await input.ReadAsync(buffer, token)) > 0)
                    {
                        bytes += read;
                        if (bytes > FileLimits.EditableBytes) throw new IOException("Drop files totalling no more than 64 MB.");
                        output.Write(buffer, 0, read);
                        if (OperatingSystem.IsBrowser()) await Task.Yield();
                    }
                    entries.Add(new(path, false, output.ToArray()));
                }
                else throw new IOException("The dropped item cannot be read.");
            }
            foreach (var item in files) await Read(item, item.Name, 0);
            return entries;
        }
    }
}