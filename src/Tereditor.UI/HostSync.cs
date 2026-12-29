using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Panels;
using Tereditor.UI.State;

namespace Tereditor.UI;

/// <summary>Applies the host's shared-state snapshots and connection changes to this window.</summary>
public sealed partial class WorkbenchWindow
{
    // A startup restore failed and retries when the host's subscription is (re)established.
    private bool restorePending;
    // The connection generation this window's content was read under; the first needs no second read.
    private int hydratedGeneration = 1;
    // The project this window is closing itself; the broadcast of that close must not navigate again.
    private string? closingProject;
    // Workspaces removed while this window lives: a read still in flight must not bring their local state back.
    private readonly HashSet<string> removedWorkspaces = [];
    // Workspaces whose removal this window asked for and the host has not finished; their rows say so.
    private readonly HashSet<string> removingWorkspaces = [];
    private string syncedProject = "";
    // The project this window last asked the host to record. The host lists only projects it records, so a listing waits for it.
    private (string Project, Task<bool> Recorded) projectRecord = ("", Task.FromResult(true));

    /// <summary>Has the host ensure and re-sync a project's registry; the rail follows the broadcast, never this call.</summary>
    private async Task SyncWorkspacesAsync(string project)
    {
        var session = host;
        // A refused record is already reported, and the listing after it could only fail too.
        if (project == projectRecord.Project && !await projectRecord.Recorded) return;
        try { await Task.Run(async () => await session.ListWorkspacesAsync(project, lifetime.Token), lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Console.Error.WriteLine("Workspaces could not be listed: " + error.Message); }
    }

    /// <summary>Forgets everything this window kept for a removed workspace; the view of one still shown goes once it is left.</summary>
    private void DropWorkspaceState(string path)
    {
        removedWorkspaces.Add(path);
        // Closes the dialogs that were waiting to act on it.
        sessions.Remove(path);
        selectionHistory.Remove(path);
        if (profile.Data.GitSelections.Remove(path) | profile.Data.FilesTrees.Remove(path)) SaveProfile();
        Layout.DropWorkspace(path);
    }

    private void WireHostSync()
    {
        hydratedGeneration = Math.Max(1, state.Generation);
        Ghostty.Avalonia.TerminalKeyboard.OptionAsAlt = state.Current.Settings.TerminalOptionAsAlt;
        ScopedSetting.HostHome = state.Current.HomeDirectory;
        Ui.ApplyAgentIcons(state.Current.Settings.AgentIconsColored);
        state.Changed += SharedStateChanged;
        state.ConnectionChanged += ConnectionChanged;
        state.ConnectionFailed += ConnectionLost;
        state.HandshakeChanged += HandshakeChanged;
        Closed += (_, _) => { state.Changed -= SharedStateChanged; state.ConnectionChanged -= ConnectionChanged; state.ConnectionFailed -= ConnectionLost; state.HandshakeChanged -= HandshakeChanged; };
#if !ANDROID && !BROWSER
        if (workbench.Listener is { } listener)
        {
            void RefreshListener()
            {
                if (lifetime.IsCancellationRequested) return;
                var mark = this.FindControl<StackPanel>("HostListeningMark")!;
                var tip = string.Join('\n', new[]
                {
                    listener.Endpoint is { } shared ? "Host listening at " + shared : null,
                    listener.TailnetEndpoint is { } pairing ? "Tailscale pairing has its own listener at " + pairing : null
                }.OfType<string>());
                mark.IsVisible = tip.Length > 0;
                ToolTip.SetTip(mark, tip.Length > 0 ? tip : null);
            }
            void ListenerChanged() => Dispatcher.UIThread.Post(RefreshListener);
            listener.Changed += ListenerChanged;
            Closed += (_, _) => listener.Changed -= ListenerChanged;
            RefreshListener();
        }
#endif
    }

    /// <summary>Applies the capability gates of the connected host and detects one built for another protocol version.</summary>
    private void HandshakeChanged(HostHandshake? handshake)
    {
        var canRevert = state.Supports(HostProtocol.ChangeWritePath);
        foreach (var view in documentContent.Values.OfType<Rendering.DiffView>()) view.CanRevert = canRevert;
        foreach (var pane in documentContent.Values.OfType<ChangesReviewPane>()) pane.SetCanRevert(canRevert);
        foreach (var terminal in documentContent.Values.OfType<Terminal.TerminalView>()) terminal.ChipChoiceSupported = state.Supports(HostProtocol.TerminalHiddenChips);
        if (handshake is null || handshake.ProtocolVersion == HostProtocol.Current) return;
        Console.Error.WriteLine($"Host protocol {handshake.ProtocolVersion} ({handshake.HostVersion}) differs from this app's {HostProtocol.Current}.");
        ShowNotification(handshake.ProtocolVersion > HostProtocol.Current
            ? "The host is newer than this app. Update the app to use every feature."
            : "The host is older than this app. Some features may be unavailable until it is updated.");
    }

    /// <summary>Sends shared changes to the host, reporting a failure in this window.</summary>
    private async Task<bool> ShareAsync(params HostStateChange[] changes)
    {
        try { await Task.Run(() => state.ChangeAsync(changes), lifetime.Token); return true; }
        catch (OperationCanceledException) { return false; }
        catch (Exception error) { Report(new IOException("The host could not save this change: " + error.Message)); return false; }
    }

    // This window's review-target write that no snapshot has shown yet. Revision is the first snapshot that has it, unknown until the
    // host answers; a reconnect ends it too, since a restarted host counts revisions anew.
    private sealed record DiffBaseWrite(string Workspace, string Target, int Generation, long Revision = long.MaxValue);
    private DiffBaseWrite? unseenDiffBase;
    private Task diffBaseSending = Task.CompletedTask;
    private int diffBaseQueued;
    /// <summary>The review target of the shown workspace, as this window holds it; checks read it.</summary>
    internal string ReviewTarget => comparison;
    /// <summary>Whether a picked review target waits for an earlier one to be answered before it is sent; checks read it.</summary>
    internal bool ReviewTargetQueued => diffBaseQueued > 0;

    /// <summary>
    /// Shares a picked review target. Picks go one at a time, in the order made, and a pick superseded before its turn is not
    /// sent: the host must never end on an earlier pick than this window's last.
    /// </summary>
    private void ShareDiffBase(string target)
    {
        var own = unseenDiffBase = new(workspaceRoot, target, state.Generation);
        diffBaseQueued++;
        diffBaseSending = SendDiffBaseAsync(diffBaseSending, own);
    }

    private async Task SendDiffBaseAsync(Task previous, DiffBaseWrite own)
    {
        // An earlier failure was its own write's to report.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        diffBaseQueued--;
        if (lifetime.IsCancellationRequested || unseenDiffBase is { } newer && !ReferenceEquals(newer, own) && newer.Workspace == own.Workspace) return;
        try
        {
            var applied = await Task.Run(() => state.ChangeAsync(HostStateChange.DiffBase(own.Workspace, own.Target)), lifetime.Token);
            if (!ReferenceEquals(unseenDiffBase, own)) return;
            unseenDiffBase = own with { Revision = applied.Revision };
            // Another client's target applied after this one while it was unanswered: its broadcast was held back, so follow it now.
            var current = state.Current;
            if (current.Revision > applied.Revision && state.Generation == own.Generation) FollowDiffBase(current);
        }
        catch (OperationCanceledException) { if (ReferenceEquals(unseenDiffBase, own)) unseenDiffBase = null; }
        catch (Exception error)
        {
            if (ReferenceEquals(unseenDiffBase, own)) unseenDiffBase = null;
            Report(new IOException("The host could not save this change: " + error.Message));
        }
    }

    /// <summary>Whether a snapshot predates this window's own unanswered or unseen review-target write, such as the echo of a superseded pick.</summary>
    private bool PredatesOwnDiffBase(HostState snapshot) =>
        unseenDiffBase is { } own && own.Workspace == workspaceRoot && own.Generation == state.Generation && snapshot.Revision < own.Revision;

    /// <summary>Takes the host's review target for the shown workspace when it differs from this window's, as a local pick would.</summary>
    private void FollowDiffBase(HostState snapshot)
    {
        if (!WorkspaceMounted || atHome || snapshot.DiffBase(workspaceRoot) is not { Length: > 0 } target || target == comparison) return;
        comparison = target;
        RetargetDiffTabs();
        SaveGitSelection();
        _ = RefreshGitAsync(projectRequest);
    }

    /// <summary>Terminal tabs take the titles the host holds for them, on a broadcast and when a workspace mounts.</summary>
    private void ApplyTerminalTitles(HostState host)
    {
        Layout.TitleTerminals(host.TerminalTitles.ToDictionary(title => (title.Terminal.WorkspaceId, title.Terminal.TabKey), title => title.Title));
        TitlePluginDocuments(host);
    }

    /// <summary>Tells the user once about each language server that died without being asked to; the host pushes the one-line reason with the shared state.</summary>
    private void NotifyLanguageDeaths(HostState previous, HostState next)
    {
        foreach (var (key, value) in next.LanguageDeaths)
        {
            if (previous.LanguageDeaths.GetValueOrDefault(key) == value) continue;
            var parts = key.Split('\0');
            if (parts.Length != 2 || !next.Workspaces.Any(workspace => workspace.Path == parts[0])) continue;
            var reason = value[(value.IndexOf('|') + 1)..];
            Toasts.Push(ToastVariant.Error, reason.Length > 220 ? reason[..220] + "…" : reason,
                $"{LanguageServerNameConverter.Display(parts[1])} language server stopped unexpectedly");
        }
    }

    private void SharedStateChanged(HostState previous, HostState next)
    {
        if (next.HomeDirectory != previous.HomeDirectory) ScopedSetting.HostHome = next.HomeDirectory;
        NotifyLanguageDeaths(previous, next);
        if (!next.OwnedProcesses.SequenceEqual(previous.OwnedProcesses)) NotifyOwnedProcesses(previous, next);
        if (!ReferenceEquals(next.PendingEmigrations, previous.PendingEmigrations)) PromptEmigrations(next);
        if (!ReferenceEquals(next.FailedEmigrations, previous.FailedEmigrations)) NotifyEmigrationFailures(previous, next);
        if (!next.ResumeOffers.SequenceEqual(previous.ResumeOffers)) ApplyResumeOffers(next);
        if (!SameGuardNotices(previous, next)) ApplyGuardNotices(next);
        foreach (var project in previous.Projects.Except(next.Projects)) ReleaseProjectDocuments(project);
        foreach (var removed in previous.Workspaces.Where(workspace => !next.Workspaces.Any(current => current.Path == workspace.Path)))
            ClearRetainedTools(removed.Path);
        if (next.Settings != previous.Settings)
        {
            // The shared chip set only shows or hides chips in place (HostStateChanged); it must not rebuild the panes.
            if (next.Settings with { FileTypeIconsEnabled = previous.Settings.FileTypeIconsEnabled, FileTypeIconStyle = previous.Settings.FileTypeIconStyle, AgentIconsColored = previous.Settings.AgentIconsColored, WindowDecorations = previous.Settings.WindowDecorations, EditorSoftWrap = previous.Settings.EditorSoftWrap, DiffSoftWrap = previous.Settings.DiffSoftWrap, TerminalHiddenChips = previous.Settings.TerminalHiddenChips, OnboardingDone = previous.Settings.OnboardingDone, DefaultAgent = previous.Settings.DefaultAgent, ChangesOutlineWidth = previous.Settings.ChangesOutlineWidth, DeveloperMode = previous.Settings.DeveloperMode, ExtraPath = previous.Settings.ExtraPath, GlobalTabs = previous.Settings.GlobalTabs } != previous.Settings) RefreshAppearance();
            // A syntax pick made in any window reaches this window's open editors; nothing else is rebuilt.
            if (next.Settings.FileLanguages != previous.Settings.FileLanguages) ApplyFileLanguages();
            // The file tree's width moves only the Changes panes' splitter.
            if (next.Settings.ChangesOutlineWidth != previous.Settings.ChangesOutlineWidth)
                foreach (var window in workbench.Windows)
                    foreach (var review in window.documentContent.Values.OfType<ChangesReviewPane>()) review.UpdateOutlineWidth();
            // A new default agent only reorders the Agent pane's chips.
            if (next.Settings.DefaultAgent != previous.Settings.DefaultAgent) SyncAgentPane();
            // Open agent icons redraw themselves on this event; no view is rebuilt.
            Ui.ApplyAgentIcons(next.Settings.AgentIconsColored);
            if (next.Settings.EditorSoftWrap != previous.Settings.EditorSoftWrap || next.Settings.DiffSoftWrap != previous.Settings.DiffSoftWrap) ApplySoftWrap();
            if (next.Settings.WindowDecorations != previous.Settings.WindowDecorations) ApplyLinuxChrome();
            if (next.Settings.FileTypeIconsEnabled != previous.Settings.FileTypeIconsEnabled || next.Settings.FileTypeIconStyle != previous.Settings.FileTypeIconStyle)
            {
                RefreshFileIcons();
                RefreshDecorations();
                RefreshGitPanels();
            }
            Ghostty.Avalonia.TerminalKeyboard.OptionAsAlt = next.Settings.TerminalOptionAsAlt;
            ApplyTabLayout();
            ApplyTerminalCatalog();
        }
        // A terminal's icon follows its agent record also when no plugin's UI half is on to ask for a redraw.
        if (!next.TerminalAgents.SequenceEqual(previous.TerminalAgents)) RefreshDecorations();
        if (!next.TerminalTitles.SequenceEqual(previous.TerminalTitles))
        {
            ApplyTerminalTitles(next);
            PlaceWorkspaceTabs();
        }
        if (!ReferenceEquals(next.ForgeChoices, previous.ForgeChoices)) ForgePaneControl?.Refresh();
        var registry = !next.Workspaces.SequenceEqual(previous.Workspaces);
        var rail = RailSignature() != railSignature || !next.Projects.SequenceEqual(previous.Projects) || !next.RecentProjects.SequenceEqual(previous.RecentProjects) ||
            next.WorkspaceLabels.Count != previous.WorkspaceLabels.Count || !ReferenceEquals(next.ProjectLabels, previous.ProjectLabels) || !ReferenceEquals(next.UnreadWorkspaces, previous.UnreadWorkspaces) || !ReferenceEquals(next.WorkspaceCreators, previous.WorkspaceCreators) ||
            next.WorkspaceLabels.Any(entry => previous.WorkspaceLabels.GetValueOrDefault(entry.Key) != entry.Value);
        if (rail)
            KeepingFocus(() =>
            {
                UpdateScopeLabels();
                UpdateRailSelection();
                if (atHome || cleanWelcome) surface.RefreshEmptyContents();
            });
        if (rail) ProjectsChanged?.Invoke();
        else if (registry) UpdateRailSelection();
        if (WorkspaceMounted && (!ReferenceEquals(next.WorkspaceDiffBases, previous.WorkspaceDiffBases) || !ReferenceEquals(next.WorkspaceBases, previous.WorkspaceBases)))
            _ = RefreshWorkspaceStatsAsync(projectRequest);
        // Another client re-pointed this workspace's review target: follow it, as a local choice would. A snapshot older than this
        // window's own pick (the echo of a pick it made since) is not another client's choice.
        if (next.DiffBase(workspaceRoot) != previous.DiffBase(workspaceRoot) && !PredatesOwnDiffBase(next)) FollowDiffBase(next);
        // Another client closed this window's project: move on as a local close would.
        if (projectRoot.Length > 0 && projectRoot != closingProject && previous.Projects.Contains(projectRoot) && !next.Projects.Contains(projectRoot))
        {
            if (next.Projects.FirstOrDefault() is { } other) _ = OpenProjectHomeAsync(other);
            else ShowWelcome();
            return;
        }
        if (!registry) return;
        var paths = next.Workspaces.Select(workspace => workspace.Path).ToHashSet();
        removedWorkspaces.ExceptWith(paths);
        removingWorkspaces.IntersectWith(paths);
        var gone = previous.Workspaces.Where(workspace => !paths.Contains(workspace.Path)).ToArray();
        var shown = WorkspaceMounted && !atHome && gone.Any(workspace => workspace.Path == workspaceRoot);
        var name = shown ? previous.WorkspaceLabels.GetValueOrDefault(workspaceRoot) ?? DirectoryName(workspaceRoot) : "";
        string? closedFor = null;
        foreach (var workspace in gone)
        {
            var dialogs = DialogWindow.On(this).Count;
            DropWorkspaceState(workspace.Path);
            if (DialogWindow.On(this).Count < dialogs) closedFor ??= previous.WorkspaceLabels.GetValueOrDefault(workspace.Path) ?? DirectoryName(workspace.Path);
        }
        Layout.PruneWorkspaces(paths);
        if (shown) _ = OpenProjectHomeAsync(projectRoot);
        else if (WorkspaceMounted && !previous.WorkspacesOf(projectRoot).Select(workspace => workspace.Path)
            .SequenceEqual(next.WorkspacesOf(projectRoot).Select(workspace => workspace.Path))) RefreshGitAfterLoad();
        if (closedFor is not null) ShowNotification($"{closedFor} was removed. Its open dialog was closed.");
        else if (shown) ShowNotification($"{name} was removed.");
    }

    /// <summary>
    /// Rebuilding panels replaces their controls; keep keyboard focus on the equivalent control of this
    /// window, identified by name and tag. Rename inputs manage their own focus.
    /// </summary>
    private void KeepingFocus(Action rebuild)
    {
        var focused = FocusManager?.GetFocusedElement() is Control current && TopLevel.GetTopLevel(current) == this ? current : null;
        rebuild();
        if (focused is not { Name: { } name } || focused is TextBox || focused.IsAttachedToVisualTree()) return;
        Dispatcher.UIThread.Post(() => surface.GetLogicalDescendants().OfType<Control>()
            .FirstOrDefault(control => control.Name == name && Equals(control.Tag, focused.Tag))?.Focus());
    }

    /// <summary>
    /// Each new connection generation re-reads what this window shows, once: a failed startup restore is
    /// retried, or the mounted workspace is watched and read again. A deferred rename is then finished.
    /// </summary>
    private void ConnectionChanged(bool connected)
    {
        if (!connected)
        {
            if (remote && (status.Text == workbench.HostLabel || status.Text == "Connected")) SetStatus("Reconnecting");
            return;
        }
        // Back to the host's name even when nothing below re-reads (Project Home), so the loader stops turning.
        if (status.Text is "Reconnecting" or "Connecting") ShowReady();
        var generation = state.Generation;
        if (restorePending) _ = StartAsync();
        else if (generation != hydratedGeneration && WorkspaceMounted)
        {
            StartWatching(projectRequest);
            // A document whose restore failed while the host was away shows its loading text still; rendering reads it again.
            surface.RefreshContents();
            _ = RefreshAsync();
        }
        if (generation != hydratedGeneration) ReshareTerminals();
        hydratedGeneration = generation;
        if (renameCommitPending) CommitRename();
    }
}