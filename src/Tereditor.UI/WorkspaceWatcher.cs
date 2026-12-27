using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.UI.Docking;
using Tereditor.UI.Editor;
using Tereditor.UI.Rendering;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    private CancellationTokenSource? workspaceWatch;
    private CancellationTokenSource? diffRefresh;
    private readonly HashSet<string> changedPaths = [];
    // Document keys whose file is gone from disk; the tab keeps its last content and says so.
    private readonly HashSet<string> deletedDocuments = [];
    // One request per shown document: a newer read of it supersedes the older, so content never falls back. Canceling a read is
    // safe, since the host only reads bytes or runs read-only Git for it.
    private readonly Dictionary<string, LatestRequest> documentRequests = [];
    private DispatcherTimer? watchDebounce;
    private DateTime watchPendingSince;
    private bool watchGitPending;
    private bool watchUrgent;

    // A write storm refreshes at least this often instead of waiting for quiet.
    private static readonly TimeSpan WatchMaxDelay = TimeSpan.FromSeconds(1);

    /// <summary>Coalesced refreshes triggered by the workspace watcher, the native analogue of the reference's fsChanged frames.</summary>
    public int WatchRefreshes { get; private set; }

    /// <summary>Reads of open documents applied after a watcher refresh; checks wait on it instead of on time.</summary>
    internal int DocumentRereads { get; private set; }

    private void StopWatching()
    {
        DropSubmoduleNotice();
        watchDebounce?.Stop();
        changedPaths.Clear();
        watchGitPending = watchUrgent = false;
        workspaceWatch?.Cancel();
        workspaceWatch?.Dispose();
        workspaceWatch = null;
        diffRefresh?.Cancel();
        diffRefresh?.Dispose();
        diffRefresh = null;
    }

    private LatestRequest DocumentRequest(string key) =>
        documentRequests.TryGetValue(key, out var latest) ? latest : documentRequests[key] = new();

    // Leaving a workspace cancels the document reads started for it; a later visit reads again.
    private void CancelDocumentRequests()
    {
        foreach (var latest in documentRequests.Values) latest.Cancel();
        documentRequests.Clear();
    }

    private void StartWatching(long request)
    {
        if (request != projectRequest || !WorkspaceMounted || lifetime.IsCancellationRequested) return;
        StopWatching();
        var directory = workspaceRoot;
        var cancellation = workspaceWatch = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = cancellation.Token;
        var session = host;
        _ = Task.Run(() => WatchWorkspaceFilesAsync(session, directory, request, token), token);
    }

    private async Task WatchWorkspaceFilesAsync(IProjectServices session, string directory, long request, CancellationToken cancellationToken)
    {
        var reconnect = false;
        var generation = state.Generation;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var firstBatch = true;
                await foreach (var changes in session.WatchFilesAsync(cancellationToken))
                {
                    var ready = firstBatch;
                    firstBatch = false;
                    var restored = reconnect;
                    reconnect = false;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (request != projectRequest || directory != workspaceRoot || !WorkspaceMounted || cancellationToken.IsCancellationRequested) return;
                        if (changes.Submodules is { } submodules) ShowSubmoduleCheckout(submodules);
                        var paths = changes.Paths;
                        // The first batch says the watch is in place. A write between a document's first read and that moment raised no event,
                        // so every open document is read again, as after a reconnect.
                        if (ready || restored || changes.Rescan)
                            paths = paths.Concat(Layout.State.Workspaces.GetValueOrDefault(directory)?.Documents.Values
                                .SelectMany(items => items).Where(tab => tab.Kind is "file" or "markdown" or "viewer").Select(tab => tab.Path) ?? []).Distinct().ToArray();
                        if (ready || restored || changes.Rescan) _ = RecheckViewedAsync(request, null);
                        // History and ref views read again at once; the rest of the refresh still coalesces below.
                        var repository = changes.GitChanged || ready || restored || changes.Rescan;
                        if (repository) { workbench.BumpGitRevision(directory); ForgePaneControl?.Nudge(); }
                        else ForgePaneControl?.FilesChanged(changes.Paths);
                        if (paths.Count > 0 || changes.GitChanged || changes.Rescan || restored)
                            ScheduleWatchRefresh(paths, changes.GitChanged || changes.Paths.Count > 0 || restored || changes.Rescan, urgent: changes.GitChanged);
                    });
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) { Console.Error.WriteLine("Workspace watching interrupted: " + error.Message); }
            if (remote && (state.Connection.Status == Tereditor.Host.Client.HostConnectionStatus.Disconnected || state.Generation != generation)) return;
            reconnect = true;
            try { await Task.Delay(1000, cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void ScheduleWatchRefresh(IReadOnlyList<string> paths, bool gitChanged, bool urgent = false)
    {
        if (!WorkspaceMounted || lifetime.IsCancellationRequested) return;
        foreach (var path in paths) changedPaths.Add(path);
        watchGitPending |= gitChanged;
        // The host already let a repository change settle, so Changes, the branch name and ahead/behind follow it promptly.
        var hurry = urgent && !watchUrgent;
        watchUrgent |= urgent;
        if (watchDebounce is null)
        {
            watchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            watchDebounce.Tick += (_, _) =>
            {
                watchDebounce.Stop();
                if (WorkspaceMounted && !lifetime.IsCancellationRequested) _ = RefreshWatchedAsync(projectRequest);
            };
        }
        watchDebounce.Interval = TimeSpan.FromMilliseconds(watchUrgent ? 50 : 250);
        if (!watchDebounce.IsEnabled) watchPendingSince = DateTime.UtcNow;
        else if (!hurry && DateTime.UtcNow - watchPendingSince >= WatchMaxDelay) return;
        watchDebounce.Stop(); watchDebounce.Start();
    }

    private async Task RefreshWatchedAsync(long request)
    {
        WatchRefreshes++;
        var paths = changedPaths.ToArray();
        var refreshGit = watchGitPending;
        changedPaths.Clear();
        watchGitPending = watchUrgent = false;
        workbench.BumpRevisions(workspaceRoot, paths);
        await Task.WhenAll(
            ReloadOpenDocumentsAsync(request, paths),
            RecheckViewedAsync(request, paths),
            refreshGit ? RefreshGitAsync(request) : Task.CompletedTask,
            RefreshFilesAsync(request));
    }

    // Re-lists the root and every loaded folder so expanded folders keep their children.
    private async Task RefreshFilesAsync(long request, IReadOnlyList<string>? loadFolders = null)
    {
        // Remembered expanded folders are listed too, so a restored tree opens them rather than forgetting them.
        var folders = folderCache.Keys.Concat(expandedFolders).Concat(loadFolders ?? []).Prepend("").Distinct().ToArray();
        var listed = new Dictionary<string, IReadOnlyList<ProjectFile>>();
        foreach (var folder in folders)
        {
            if (request != projectRequest || !WorkspaceMounted) return;
            var session = host;
            try { listed[folder] = await Task.Run(async () => await session.ListFilesAsync(folder, lifetime.Token), lifetime.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (folder.Length > 0 && (error is IOException or UnauthorizedAccessException || RemoteErrors.IsFailedPrecondition(error))) { }
            catch (Exception error)
            {
                if (request == projectRequest)
                {
                    startupMilestones?.Complete(request, "files", error.Message);
                    ReportRead(error);
                }
                return;
            }
        }
        if (request != projectRequest || !WorkspaceMounted) return;
        if (toolContent.GetValueOrDefault("files") is { } panel) panel.IsHitTestVisible = true;
        if (listed.Count == folderCache.Count && listed.All(entry => folderCache.TryGetValue(entry.Key, out var current) && current.SequenceEqual(entry.Value)))
        {
            startupMilestones?.Complete(request, "files");
            _ = RefreshFileProjectsAsync(request, false);
            return;
        }
        foreach (var folder in folders) folderCache.Remove(folder);
        foreach (var entry in listed) folderCache[entry.Key] = entry.Value;
        expandedFolders.RemoveWhere(folder => !folderCache.ContainsKey(folder));
        ReconcileFilesPanel();
        startupMilestones?.Complete(request, "files");
        _ = RefreshFileProjectsAsync(request, true);
    }

    private async Task ReloadOpenDocumentsAsync(long request, IReadOnlyCollection<string> paths)
    {
        if (request != projectRequest) return;
        var workspace = workspaceRoot; var session = host;
        var changed = paths.ToHashSet(StringComparer.Ordinal);
        var open = Layout.State.Workspaces.GetValueOrDefault(workspaceRoot)?.Documents.Values
            .SelectMany(items => items).Where(tab => tab.Kind is "file" or "markdown" or "viewer").DistinctBy(tab => tab.Id).ToArray() ?? [];
        // A rename can report the old name in one batch and the new one in the next, so a tab already marked deleted is read
        // again too.
        var tabs = open.Where(tab => tab.Kind is "file" or "markdown" &&
                (changed.Contains(tab.Path) || changed.Any(path => tab.Path.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal)) ||
                    deletedDocuments.Contains(workspace + ":" + tab.Id)))
            .ToArray();
        var refreshed = false;
        var recheck = new List<string>();
        foreach (var tab in tabs)
        {
            var key = workspace + ":" + tab.Id;
            if (request != projectRequest) return;
            if (!documents.TryGetValue(key, out var known)) continue;
            // The editor's own saves and reloads move its epoch; a read that straddles one is judged again later.
            var editorAtRead = EditableDocument(documentContent.GetValueOrDefault(key));
            var epoch = editorAtRead?.DiskEpoch ?? 0;
            await DocumentRequest(key).RunAsync(async token =>
            {
                try { return new Reread(await Task.Run(async () => await session.ReadFileAsync(tab.Path, token), token)); }
                // Only a file that is really gone marks its tab; any other failed read leaves the tab as it was.
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    return new Reread(null, await FindRenamedAsync(session, tab.Path, known, changed, open, token));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
                catch (Exception error) when (RemoteErrors.IsFailedPrecondition(error)) { return null; }
            }, read =>
            {
                if (read is null || request != projectRequest || !LiveDocuments().Contains(key) || !documents.TryGetValue(key, out var current)) return;
                DocumentRereads++;
                var editor = EditableDocument(documentContent.GetValueOrDefault(key));
                var pending = editor is { HasPendingChanges: true };
                if (read.File is not { } file) { Missing(key, tab, read.RenamedTo, pending); return; }
                bool unchanged;
                if (editor is not null)
                {
                    // The editor decides against the text it last loaded or saved, never against a hash from when it opened.
                    var verdict = ReferenceEquals(editor, editorAtRead) ? editor.JudgeDisk(file, epoch) : DiskVerdict.Stale;
                    if (verdict == DiskVerdict.Stale)
                    {
                        if (editor.Saving) editor.RecheckAfterSave(); else recheck.Add(tab.Path);
                        return;
                    }
                    if (verdict == DiskVerdict.Adopted) editor.AdoptDisk(file.Text);
                    unchanged = verdict != DiskVerdict.Changed;
                    if (unchanged)
                    {
                        // The record takes the fresh read so its hash describes the file again.
                        documents[key] = file;
                        editor.ChangedOnDisk = false;
                        MarkDeletedOnDisk(key, false);
                        return;
                    }
                }
                // Byte-only files read as empty text, so the hash decides whether anything changed.
                else unchanged = file.Info?.Sha256 is { } hash ? hash == current.Info?.Sha256 : file.Text == current.Text && file.ImageData is null;
                // Unsaved edits are kept; the tab's editor says the file moved on so the conflict shows before Save is pressed.
                if (pending)
                {
                    editor!.ChangedOnDisk = true;
                    return;
                }
                MarkDeletedOnDisk(key, false);
                if (unchanged || ReloadFileBody(key, tab, file)) return;
                documents[key] = file; DropDocumentContent(key); refreshed = true;
            }, lifetime.Token);
        }
        if (refreshed && request == projectRequest) surface.RefreshContents();
        if (recheck.Count > 0 && request == projectRequest) ScheduleWatchRefresh(recheck, false);

        void Missing(string key, DockTab tab, string? renamedTo, bool pending)
        {
            if (renamedTo is not null) { FollowRename(workspace, tab.Path, renamedTo); return; }
            // An editor with unsaved edits keeps its buffer silently, as it did before renames were followed.
            if (!pending) MarkDeletedOnDisk(key, true);
        }
    }

    // An open document read again: its content, or for a file that is gone, where this batch of changes moved it, if anywhere.
    private sealed record Reread(FileDocument? File, string? RenamedTo = null);

    /// <summary>
    /// The path an open file was renamed or moved to within this batch of changes: a changed path, or a changed folder
    /// plus the file's place under a changed folder that vanished, whose content hash matches what the tab last read.
    /// Paths another open tab already shows are not candidates. Null when no such file exists: the file was deleted.
    /// </summary>
    private static async Task<string?> FindRenamedAsync(IProjectServices session, string path, FileDocument known, IReadOnlySet<string> changed,
        IReadOnlyList<DockTab> open, CancellationToken token)
    {
        if (changed.Count == 0) return null;
        var name = Path.GetFileName(path);
        var shown = open.Select(tab => tab.Path).ToHashSet(StringComparer.Ordinal);
        var candidates = changed.Where(candidate => candidate != path)
            .Concat(changed.Where(folder => HostPaths.IsUnder(path, folder))
                .SelectMany(folder => changed.Where(other => other != folder).Select(other => HostPaths.Join(other, path[(folder.Length + 1)..]))))
            .Where(candidate => !shown.Contains(candidate)).Distinct(StringComparer.Ordinal)
            .OrderBy(candidate => Path.GetFileName(candidate) == name ? 0 : 1).Take(32).ToArray();
        // Empty content matches any empty file, so only the same file name in another folder counts as its move.
        var empty = known.Text.Length == 0 && known.ImageData is null && known.Info?.ByteLength is null or 0;
        foreach (var candidate in candidates)
        {
            if (empty && Path.GetFileName(candidate) != name) continue;
            FileDocument file;
            try { file = await Task.Run(async () => await session.ReadFileAsync(candidate, token), token); }
            catch (Exception error) when (error is not OperationCanceledException) { continue; }
            var same = known.Info?.Sha256 is { Length: > 0 } hash
                ? file.Info?.Sha256 == hash
                : file.ImageData is null && known.ImageData is null && file.Text == known.Text;
            if (same) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Moves the open tabs of <paramref name="from"/>, or of files under it when it is a folder, to their new paths in
    /// <paramref name="workspace"/>. An editor keeps its buffer, unsaved edits, selection, scroll and undo; another
    /// body is rebuilt once from the content it already has, now described by the new path.
    /// </summary>
    private void FollowRename(string workspace, string from, string to)
    {
        if (from == to || from.Length == 0) return;
        var tabs = Layout.State.Workspaces.GetValueOrDefault(workspace)?.Documents.Values.SelectMany(items => items)
            .Where(tab => tab.Kind is "file" or "markdown" or "viewer" && (tab.Path == from || HostPaths.IsUnder(tab.Path, from)))
            .DistinctBy(tab => tab.Id).ToArray() ?? [];
        if (tabs.Length == 0) return;
        // Retitling the tab redraws its strip, which can take focus from the editor that keeps showing the file.
        var focused = FocusManager?.GetFocusedElement() as Control;
        var rebuilt = false;
        foreach (var tab in tabs)
        {
            var target = tab.Path == from ? to : HostPaths.Join(to, tab.Path[(from.Length + 1)..]);
            var key = workspace + ":" + tab.Id;
            Layout.Retarget(workspace, tab.Id, target);
            deletedDocuments.Remove(key);
            if (documents.TryGetValue(key, out var document)) documents[key] = document with { Path = target };
            if (Body<Editor.CodeDocumentView>(key) is { } editor)
            {
                editor.Retarget(target);
                editor.DeletedOnDisk = false;
            }
            else if (documentContent.ContainsKey(key)) { DropDocumentContent(key); rebuilt = true; }
        }
        if (rebuilt) surface.RefreshContents();
        surface.RefreshModified();
        if (focused is not null && !focused.IsFocused)
            Dispatcher.UIThread.Post(() => { if (focused.IsAttachedToVisualTree() && !focused.IsFocused) focused.Focus(); }, DispatcherPriority.Loaded);
    }

    private void MarkDeletedOnDisk(string key, bool deleted)
    {
        if (EditableDocument(documentContent.GetValueOrDefault(key)) is { } view) view.DeletedOnDisk = deleted;
        if (deleted ? deletedDocuments.Add(key) : deletedDocuments.Remove(key)) surface.RefreshModified();
    }

    private async Task RefreshDiffTabsAsync(long request)
    {
        if (request != projectRequest || !WorkspaceMounted || lifetime.IsCancellationRequested) return;
        diffRefresh?.Cancel();
        diffRefresh?.Dispose();
        diffRefresh = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = diffRefresh.Token;
        var directory = workspaceRoot;
        foreach (var pane in documentContent.Where(pair => DocumentOwner(pair.Key).StartsWith(workspaceRoot + ":changes:", StringComparison.Ordinal))
            .Select(pair => pair.Value).OfType<ChangesReviewPane>().ToArray()) _ = pane.RefreshAsync();
        var tabs = Layout.State.Workspaces.GetValueOrDefault(workspaceRoot)?.Documents.Values
            .SelectMany(items => items).Where(tab => tab.Kind == "diff").DistinctBy(tab => tab.Id).ToArray() ?? [];
        foreach (var tab in tabs)
        {
            // A newer pass canceled this one: the tabs left are its to read.
            if (token.IsCancellationRequested || request != projectRequest || directory != workspaceRoot) return;
            var key = directory + ":" + tab.Id;
            if (!documents.ContainsKey(key)) continue;
            try { await RefreshDiffAsync(documentContent.GetValueOrDefault(key) as DiffView, tab, key, text: true, token); }
            catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine(error); }
        }
    }
}