namespace Tereditor.Plugins.Api.UI;

/// <summary>Editor operations and events (W12).</summary>
public interface IPluginEditors
{
    /// <summary>The active window's active editor, or <see langword="null"/>.</summary>
    EditorRef? Active { get; }

    /// <summary>Observes editor lifecycle and selection events.</summary>
    /// <param name="handler">Called on the UI thread with each event.</param>
    /// <returns>Disposing it stops the observation.</returns>
    IDisposable OnEvent(Action<EditorEvent> handler);

    /// <summary>
    /// Opens a file in the window showing its workspace, or in the active window when none does. An absolute path
    /// opens an external-file editor when an active plugin exposes it.
    /// </summary>
    /// <param name="workspaceId">The file's workspace.</param>
    /// <param name="path">The workspace-relative path, or an exposed absolute path.</param>
    /// <param name="options">Where to reveal, whether to preview, and whether to bypass viewers.</param>
    /// <returns>The opened editor, or <see langword="null"/> when it could not be opened.</returns>
    ValueTask<EditorRef?> OpenAsync(string workspaceId, string path, EditorOpenOptions? options = null);

    /// <summary>Closes an editor.</summary>
    /// <param name="id">The editor's id.</param>
    void Close(string id);

    /// <summary>Lists open editors across windows.</summary>
    /// <param name="workspaceId">Limits the list to one workspace.</param>
    /// <returns>The editors.</returns>
    IReadOnlyList<EditorRef> List(string? workspaceId = null);

    /// <summary>Reports whether an editor has unsaved changes.</summary>
    /// <param name="id">The editor's id.</param>
    /// <returns>Whether it is dirty; <see langword="false"/> for an unknown id.</returns>
    bool IsDirty(string id);

    /// <summary>The text an editor holds that is not saved yet.</summary>
    /// <param name="id">The editor's id.</param>
    /// <returns>The buffer text; <see langword="null"/> when the editor is unknown, is not a text editor or has no unsaved changes.</returns>
    string? UnsavedText(string id);

    /// <summary>Saves an editor's contents through the host's compare-and-swap save.</summary>
    /// <param name="id">The editor's id.</param>
    /// <returns>Completes when saved.</returns>
    ValueTask SaveAsync(string id);

    /// <summary>
    /// Reports a selection made in the plugin's own rendered document into the editor-event stream, the same
    /// surface the code editor and the Markdown preview report through.
    /// </summary>
    /// <param name="editor">The editor the selection belongs to.</param>
    /// <param name="selection">The selection, or <see langword="null"/> to clear it.</param>
    void ReportSelection(EditorRef editor, EditorSelection? selection);
}

/// <summary>
/// The context passed to <see cref="PluginUIModule.Activate"/>: the closed set of UI capabilities.
/// The W numbers are stable labels that other comments cite. Registrations are accepted only while <c>Activate</c> runs, so a plugin's whole
/// surface exists when it returns and the runtime can remove it by plugin id; every registration is unmounted
/// when the plugin is disabled. Calls arrive and callbacks run on the UI thread.
/// </summary>
/// <remarks>
/// A contribution is a factory that returns a new control each time, because an Avalonia control has one parent; an icon is a
/// name for the same reason. No member arranges the layout: that is the user's.
/// </remarks>
public interface IPluginUIContext
{
    /// <summary>The plugin's id.</summary>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    string Id { get; }

    /// <summary>This activation's logger.</summary>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IPluginUILogger Log { get; }

    /// <summary>Calls one of the plugin's methods on its host half (W1).</summary>
    /// <typeparam name="TParams">The method's params.</typeparam>
    /// <typeparam name="TResult">The method's result.</typeparam>
    /// <param name="method">The method, from the plugin's contract.</param>
    /// <param name="parameters">The params.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The result.</returns>
    /// <exception cref="PluginCallException">The plugin is disabled on the host, the method is unknown, the params are invalid or the handler failed.</exception>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    ValueTask<TResult> RequestAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes to one of the plugin's channels (W1). For a state channel the snapshot method named on the
    /// roster is called with <paramref name="scope"/> as its params on subscribe and after every reconnect, and
    /// its result is delivered before pushes; a push whose key fields differ from the scope is dropped.
    /// </summary>
    /// <typeparam name="TPayload">The channel's payload.</typeparam>
    /// <param name="channel">The channel, from the plugin's contract.</param>
    /// <param name="handler">Called on the UI thread with each payload.</param>
    /// <param name="scope">For a keyed state channel, an object whose JSON properties are the key fields' values.</param>
    /// <returns>Disposing it cancels the subscription.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable Subscribe<TPayload>(PluginChannel<TPayload> channel, Action<TPayload> handler, object? scope = null);

    /// <summary>Reads the plugin's settings namespace (W2).</summary>
    /// <typeparam name="T">The contract's settings type.</typeparam>
    /// <returns>The current settings, with defaults filled.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.Mirrored)]
    T Settings<T>() where T : class;

    /// <summary>Observes the plugin's settings namespace (W2); not called for the value current at registration.</summary>
    /// <typeparam name="T">The contract's settings type.</typeparam>
    /// <param name="handler">Called on the UI thread with each new value.</param>
    /// <returns>Disposing it stops the observation.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable OnSettings<T>(Action<T> handler) where T : class;

    /// <summary>
    /// Writes the plugin's settings namespace through the host (W2). The UI never stores settings locally:
    /// the task completes when the host's broadcast carrying the new value has arrived, so every client
    /// converges the same way. Until then this context's own <see cref="Settings{T}"/> already reads the
    /// written values, so a further change keeps them.
    /// </summary>
    /// <typeparam name="T">The contract's settings type.</typeparam>
    /// <param name="settings">The new settings; merged field by field into the namespace. They cannot name <c>enabled</c>.</param>
    /// <returns>Completes after the broadcast.</returns>
    /// <exception cref="ArgumentException">The settings name <c>enabled</c>; only the user turns a plugin on or off.</exception>
    [PluginAmbient]
    ValueTask UpdateSettingsAsync<T>(T settings) where T : class;

    /// <summary>Reads the host projection now (W3).</summary>
    /// <returns>The current projection.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.Mirrored)]
    PluginHostProjection Host();

    /// <summary>
    /// Observes a selection of the host projection (W3), calling <paramref name="listener"/> only when the
    /// selected value changes by <see cref="EqualityComparer{T}.Default"/>; select a record or tuple to compare
    /// by value. Not called for the value current at registration. Stopped when the activation ends.
    /// </summary>
    /// <typeparam name="T">The selected value.</typeparam>
    /// <param name="selector">Projects the value to watch.</param>
    /// <param name="listener">Called with the new and previous values.</param>
    /// <returns>Disposing it stops the observation early.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable WatchHost<T>(Func<PluginHostProjection, T> selector, Action<T, T> listener);

    /// <summary>Contributes a Settings section (W4).</summary>
    /// <param name="section">The section.</param>
    [PluginAmbient]
    void SettingsSection(SettingsSectionRegistration section);

    /// <summary>Registers the control for a manifest-declared side tool (W5).</summary>
    /// <param name="registration">The tool's registration.</param>
    [PluginAmbient]
    void SideTool(SideToolRegistration registration);

    /// <summary>Contributes an agent to the Agent pane: its chip and the content of the four tabs.</summary>
    /// <param name="registration">The agent.</param>
    [PluginAmbient]
    void AgentPane(AgentPaneRegistration registration);

    /// <summary>Contributes an embedded companion pane for terminals (W6).</summary>
    /// <param name="registration">The companion.</param>
    [PluginAmbient]
    void Companion(CompanionRegistration registration);

    /// <summary>Opens and focuses a companion of this plugin beside a terminal (W6).</summary>
    /// <param name="host">The terminal.</param>
    /// <param name="kind">The companion's kind.</param>
    [PluginAmbient]
    void FocusCompanion(CompanionHost host, string kind);

    /// <summary>Registers a viewer for the manifest's declared file viewers (W7).</summary>
    /// <param name="registration">The viewer.</param>
    [PluginAmbient]
    void FileViewer(FileViewerRegistration registration);

    /// <summary>Registers the control for the plugin's own document scheme (W27).</summary>
    /// <param name="registration">The document.</param>
    [PluginAmbient]
    void Document(PluginDocumentRegistration registration);

    /// <summary>Opens, or focuses, the plugin's document of that scheme and id in the editor area of the workspace's window.</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="scheme">A scheme this plugin registered.</param>
    /// <param name="id">The document's id; opening the same id again focuses its tab.</param>
    /// <param name="title">The tab's title.</param>
    [PluginAmbient]
    ValueTask OpenDocumentAsync(string workspaceId, string scheme, string id, string title);

    /// <summary>
    /// Opens a diff of a workspace file's current contents against proposed text, for a change that is not on disk yet.
    /// The file need not be modified, or exist; the tab is read-only and nothing is written.
    /// </summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="path">The workspace-relative path (an absolute path inside the workspace is made relative).</param>
    /// <param name="newContent">The proposed contents of the whole file.</param>
    [PluginAmbient]
    ValueTask OpenTextDiffAsync(string workspaceId, string path, string newContent);

    /// <summary>Registers a tab decorator (W8); decorators run in registration order and the first non-null result wins.</summary>
    /// <param name="decorate">Returns a decoration for a tab, or <see langword="null"/>.</param>
    [PluginAmbient]
    void TabDecoration([PluginCrossing(PluginCrossing.Live)] Func<TabRef, TabDecoration?> decorate);

    /// <summary>Registers an agent launcher (W9).</summary>
    /// <param name="launcher">The launcher.</param>
    [PluginAmbient]
    void Launcher(AgentLauncher launcher);

    /// <summary>
    /// Contributes to the launch of another plugin's agent: a wrapper command, environment variables or extra arguments
    /// (W22). The agent's plugin applies them with <see cref="AgentLaunchComposition.Apply"/> wherever it builds a
    /// command line, so they reach every launcher, start action and resume. Active only while this plugin is.
    /// </summary>
    /// <param name="contributor">Called with the launcher id (for example <c>claude</c> or <c>codex</c>); returns its contribution or <see langword="null"/>.</param>
    [PluginPermission("shell.environment")]
    void AgentLaunch([PluginCrossing(PluginCrossing.Live)] Func<string, AgentLaunchContribution?> contributor);

    /// <summary>The contributions of every active plugin for an agent, in plugin activation order, outermost first (W22).</summary>
    /// <param name="agentId">The agent's launcher id.</param>
    /// <returns>The contributions.</returns>
    [PluginPermission("shell.environment"), PluginCrossing(PluginCrossing.Mirrored)]
    IReadOnlyList<AgentLaunchContribution> AgentLaunchContributions(string agentId);

    /// <summary>Lists every registered launcher, across plugins (W9).</summary>
    /// <returns>The launchers, in registration order.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.Mirrored)]
    IReadOnlyList<AgentLauncher> Launchers();

    /// <summary>Observes the launcher list and invalidated availability/model reads (W9).</summary>
    /// <param name="handler">Called on the UI thread with the list after each change.</param>
    /// <returns>Disposing it stops the observation.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable OnLaunchersChanged(Action<IReadOnlyList<AgentLauncher>> handler);

    /// <summary>Contributes a workspace- or project-scoped start action (W10).</summary>
    /// <param name="action">The action.</param>
    [PluginAmbient]
    void WorkspaceAction(WorkspaceActionRegistration action);

    /// <summary>Contributes an action to the context menus of files and of lines selected in them (W21).</summary>
    /// <param name="action">The action.</param>
    [PluginAmbient]
    void FileAction(FileActionRegistration action);

    /// <summary>Contributes an item to the context menu of terminal tabs (W26).</summary>
    /// <param name="action">The item.</param>
    [PluginAmbient]
    void TerminalTabAction(TerminalTabActionRegistration action);

    /// <summary>
    /// Contributes an action to the keymap (W29): listed in Settings › Keymap under the registration's group, bindable and
    /// conflict-checked, with the registration's default chords in the IntelliJ preset. It leaves the live keymap when the plugin is
    /// disabled; its stored bindings are kept for when the plugin is back.
    /// </summary>
    /// <param name="action">The action.</param>
    [PluginAmbient]
    void KeymapAction(KeymapActionRegistration action);

    /// <summary>Puts text on the clipboard of the active window and confirms with a transient notification (W26).</summary>
    /// <param name="text">The text to copy.</param>
    /// <param name="confirmation">The notification's text; <see langword="null"/> for none.</param>
    [PluginPermission("clipboard.write")]
    void CopyText(string text, string? confirmation = null);

    /// <summary>Opens Settings on one of core's pages, or on a plugin's own section, in the active window (W23).</summary>
    /// <param name="page">The page, one of the <see cref="UiPages"/> ids or <see cref="UiPages.PluginSection"/>.</param>
    [PluginAmbient]
    void OpenSettings(string page);

    /// <summary>
    /// Turns on Runtimes for tooling when it is off and downloads one runtime now. The user asked for it by pressing a button, so this is the consent;
    /// the call runs until the download ends and <paramref name="cancellationToken"/> stops it. A host without the plugin answers that it cannot.
    /// </summary>
    /// <param name="kind">The runtime, as the Runtimes page names it: <c>bun</c> or <c>uv</c>.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <returns>Empty when the runtime is ready; otherwise a sentence that says what went wrong.</returns>
    [PluginAmbient]
    ValueTask<string> TurnOnRuntimeAsync(string kind, CancellationToken cancellationToken = default) => ValueTask.FromResult("Runtimes is not available here.");

    /// <summary>
    /// Contributes a section to a named place in one of core's own pages (W23). The section exists only while the
    /// plugin is enabled: a disabled plugin leaves no section and no placeholder.
    /// </summary>
    /// <param name="section">The section.</param>
    [PluginAmbient]
    void SlotSection(SlotSectionRegistration section);

    /// <summary>
    /// A control that shows the sections plugins contribute to <paramref name="slot"/> with <see cref="SlotSection"/>, now and as
    /// plugins are turned on and off. It is plain, with no frame; it shows <paramref name="emptyHint"/> while no section is there.
    /// An agent's settings page embeds <see cref="UiSlots.ModelSource"/> this way.
    /// </summary>
    /// <param name="slot">The place.</param>
    /// <param name="workspaceId">The workspace the sections are created for, or <see langword="null"/>.</param>
    /// <param name="emptyHint">One plain sentence shown while the place is empty, or <see langword="null"/> for nothing.</param>
    /// <returns>The control.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner, IsolatedShape = "a placeholder control in the plugin's tree; the app composites the real sections into its rectangle")]
    Avalonia.Controls.Control SlotView(string slot, string? workspaceId = null, string? emptyHint = null);

    /// <summary>
    /// Contributes an item to the trailing end of each workbench window's header (W24). It exists only while the plugin
    /// is enabled; a compact (phone) workbench has no header row for it and shows none.
    /// </summary>
    /// <param name="item">The item.</param>
    [PluginAmbient]
    void HeaderItem(HeaderItemRegistration item);

    /// <summary>
    /// Contributes a repo hosting provider's UI (W28): a section in the Review panel and, optionally, a part of the
    /// Forge pane. They exist only while the plugin is enabled; a plain remote shows none.
    /// </summary>
    /// <param name="registration">The registration.</param>
    [PluginAmbient]
    void RepoHostUI(RepoHostUIRegistration registration);

    /// <summary>Contributes a terminal accessory row (W11).</summary>
    /// <param name="registration">The accessory.</param>
    [PluginAmbient]
    void TerminalAccessory(TerminalAccessoryRegistration registration);

    /// <summary>The rows every plugin's terminal accessory offers for a workspace without a terminal (<see cref="TerminalAccessoryRegistration.ForWorkspace"/>), created now.</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <returns>One control per contributing plugin.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner, IsolatedShape = "a placeholder control in the plugin's tree; the app composites the real chips into its rectangle")]
    IReadOnlyList<Avalonia.Controls.Control> WorkspaceChips(string workspaceId);

    /// <summary>Editor operations and events (W12).</summary>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IPluginEditors Editors { get; }

    /// <summary>
    /// Opens a terminal tab in a workspace of the active window and selects it (W13). A tab key already open is
    /// selected rather than created again.
    /// </summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="options">The command to type, the tab key and the target centre group.</param>
    /// <returns>The opened or selected tab's key.</returns>
    [PluginPermission("terminal.command", Condition = "options.Command is set")]
    ValueTask<string> OpenTerminalAsync(string workspaceId, TerminalOpenOptions? options = null);

    /// <summary>
    /// A view of a terminal tab's host session for a plugin's own surface, such as a companion pane (W13). It attaches when shown and
    /// detaches when removed, never ending the session; while a tab or another client holds the session, it shows it read-only.
    /// </summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="tabKey">The terminal's tab key.</param>
    /// <returns>The view.</returns>
    [PluginPermission("terminal.input"), PluginCrossing(PluginCrossing.LocalInRunner, IsolatedShape = "a placeholder control in the plugin's tree; the app composites the real terminal into its rectangle")]
    Avalonia.Controls.Control EmbedTerminal(string workspaceId, string tabKey) => throw new NotSupportedException("This app cannot embed a terminal.");

    /// <summary>Enters a project's Default workspace in the active window (W13).</summary>
    /// <param name="projectId">The project.</param>
    /// <returns>The workspace, or <see langword="null"/> when the project cannot be opened.</returns>
    [PluginAmbient]
    ValueTask<HostWorkspace?> EnterDefaultWorkspaceAsync(string projectId);

    /// <summary>Asks for a file or folder on the host (W13): the system picker for a local host, a path dialog for a remote one.</summary>
    /// <param name="options">The starting workspace and whether to pick a folder.</param>
    /// <returns>The chosen absolute path, or <see langword="null"/> when cancelled.</returns>
    [PluginAmbient]
    ValueTask<string?> PickFileAsync(FilePickOptions? options = null);

    /// <summary>
    /// The menu label for showing a host path in the file manager, named as the platform names it ("Reveal in Finder",
    /// "Show in Explorer", "Show in file manager"), or <see langword="null"/> when the host's files are not on this
    /// computer (a remote host, the browser, Android), so the item is left out (W13).
    /// </summary>
    /// <returns>The label, or <see langword="null"/> when there is no file manager to show the path in.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.Mirrored)]
    string? RevealLabel();

    /// <summary>Shows an absolute host path in this computer's file manager, its folder open with the entry selected where the platform can (W13).</summary>
    /// <param name="path">The absolute path on the host.</param>
    /// <returns>Completes when the file manager was asked; throws with what went wrong, or when <see cref="RevealLabel"/> is <see langword="null"/>.</returns>
    [PluginAmbient]
    ValueTask RevealAsync(string path);

    /// <summary>Reads a worktree file's bytes through the host (W14).</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="path">The workspace-relative path.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The file's bytes.</returns>
    [PluginPermission("files.read")]
    ValueTask<byte[]> ReadFileAsync(string workspaceId, string path, CancellationToken cancellationToken = default);

    /// <summary>Reads a file's filesystem revision, bumped on each watched change to it (W14).</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="path">The workspace-relative path.</param>
    /// <returns>The revision.</returns>
    [PluginPermission("files.read"), PluginCrossing(PluginCrossing.Mirrored)]
    int FileRevision(string workspaceId, string path);

    /// <summary>Observes a file's filesystem revision (W14).</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="path">The workspace-relative path.</param>
    /// <param name="handler">Called on the UI thread with each new revision.</param>
    /// <returns>Disposing it stops the observation.</returns>
    [PluginPermission("files.read"), PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable ObserveFileRevision(string workspaceId, string path, Action<int> handler);

    /// <summary>Keeps a workspace watched so its revisions stay current (W14).</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <returns>Completes when the watch is running.</returns>
    [PluginAmbient]
    ValueTask WatchWorkspaceAsync(string workspaceId);

    /// <summary>Observes the host connection coming back after a drop (W15).</summary>
    /// <param name="handler">Called on the UI thread after each reconnect.</param>
    /// <returns>Disposing it stops the observation.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable OnReconnect(Action handler);

    /// <summary>Observes workspace removal (W15).</summary>
    /// <param name="handler">Called on the UI thread with each removed workspace's id.</param>
    /// <returns>Disposing it stops the observation.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IDisposable OnWorkspaceRemoved(Action<string> handler);

    /// <summary>Reveals a side tool by layout id in the active window, placing and selecting it (W16).</summary>
    /// <param name="workspaceId">The workspace the reveal is for.</param>
    /// <param name="tool">A core tool id or a <see cref="PluginIdentity.ToolId"/>.</param>
    [PluginAmbient]
    void RevealTool(string workspaceId, string tool);

    /// <summary>
    /// Fills the file-icon slot (W17), consulted wherever core renders a file. Resolvers run in registration
    /// order; the first non-null name wins, and core's generic glyph is the fallback.
    /// </summary>
    /// <param name="resolver">Returns a Remix Icon name or <c>asset:&lt;path&gt;</c> (from this plugin's assets) for a path, or <see langword="null"/>.</param>
    [PluginAmbient]
    void FileIconSlot([PluginCrossing(PluginCrossing.Resolver)] Func<string, FileIconKind, string?> resolver);

    /// <summary>
    /// Fills the document-link slot, consulted when a rendered document's link is followed. Resolvers run in
    /// registration order; the first non-null path wins, and core's own resolution is the fallback.
    /// </summary>
    /// <param name="resolver">Maps a workspace id and a link target to a workspace-relative path core can open, or <see langword="null"/>.</param>
    [PluginAmbient]
    void DocumentLinkSlot([PluginCrossing(PluginCrossing.Resolver)] Func<string, string, string?> resolver);

    /// <summary>Scopes the Changes panel of the active window (W18).</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="scope">The scope.</param>
    [PluginAmbient]
    void SetDiffScope(string workspaceId, GitDiffScope scope);

    /// <summary>Opens a continuous review of one commit in the active workspace.</summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="sha">The full commit id.</param>
    [PluginAmbient]
    void OpenCommitChanges(string workspaceId, string sha);

    /// <summary>
    /// Asks the active repo hosting provider (<see cref="RepoHostUI"/>) to open one of its own links inside the app, such as a workflow run
    /// that Git Graph's CI status points at. Answers false when no provider is on or it does not know the link; the caller then opens the
    /// browser. Only pass links the repo host gave out for the workspace's project.
    /// </summary>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="url">The https link.</param>
    [PluginAmbient]
    ValueTask<bool> OpenRepoHostLinkAsync(string workspaceId, string url);

    /// <summary>
    /// A control that shows the active repo hosting plugin's pull request review section (W28) and follows the active plugin while it is
    /// attached; empty while no repo hosting plugin is active. Meant for a review pane that wants the same section the host offers.
    /// </summary>
    /// <returns>The self-updating section.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner, IsolatedShape = "a placeholder control in the plugin's tree; the app composites the real section into its rectangle")]
    Avalonia.Controls.Control RepoHostReviewSection();

    /// <summary>
    /// Deletes a local branch of the active window's project through the app's own flow, the one the branch list uses: it refuses the checked-out
    /// branch, a branch a workspace has checked out and the default branch, asks for confirmation (naming the tip, and the commits that stop being
    /// reachable when the branch is unmerged), and offers an undo afterwards. Remote-tracking branches are not handled.
    /// </summary>
    /// <param name="branch">The local branch's name.</param>
    /// <returns>How it ended.</returns>
    [PluginAmbient]
    ValueTask<PluginBranchDeleteOutcome> DeleteBranchAsync(string branch);

    /// <summary>Reads a file under the manifest's assets directory through the host (W19).</summary>
    /// <param name="path">The path relative to the assets directory.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The file's bytes.</returns>
    /// <exception cref="InvalidOperationException">The manifest declares no assets.</exception>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    ValueTask<byte[]> ReadAssetAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Opens a client-local preference of this plugin.</summary>
    /// <param name="key">The preference name.</param>
    /// <returns>The preference.</returns>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IPluginPreference Preference(string key);

    /// <summary>Resolves a handle on a dependency declared in this plugin's manifest, calling over the ordinary plugin call path.</summary>
    /// <param name="contract">The dependency's contract.</param>
    /// <returns>The handle.</returns>
    /// <exception cref="InvalidOperationException">The contract's plugin is not a declared dependency.</exception>
    [PluginAmbient, PluginCrossing(PluginCrossing.LocalInRunner)]
    IPluginDependencyHandle Dependency(PluginContract contract);

    /// <summary>Shows a transient notification in the active window.</summary>
    /// <param name="kind">Information or failure.</param>
    /// <param name="title">The headline.</param>
    /// <param name="description">More detail.</param>
    [PluginAmbient]
    void Notify(PluginNotificationKind kind, string title, string? description = null);

    /// <summary>
    /// Shows a notification with choices in every window. It does not expire: it stays until the user dismisses it in a
    /// window, a choice that closes succeeds, or the returned handle is disposed. While a choice runs the prompt's
    /// buttons are disabled, and a failure is shown on the prompt.
    /// </summary>
    /// <param name="prompt">The text and choices.</param>
    /// <returns>Disposing it takes the prompt down in every window.</returns>
    [PluginAmbient]
    IDisposable Prompt(PluginPrompt prompt);

    /// <summary>
    /// Asks for a desktop notification about a terminal that needs the user (W20). Core decides whether it is shown:
    /// only while no window of the app is focused and the host's notification setting is on, with requests arriving
    /// together folded into one. Activating it brings the app forward on the terminal's workspace and tab. Nothing
    /// is shown where the platform has no desktop notifications.
    /// </summary>
    /// <param name="notification">The terminal and what it wants.</param>
    [PluginPermission("notify")]
    void NotifyAttention(AttentionNotification notification);

    /// <summary>
    /// Re-evaluates every predicate this plugin registered (companion availability and titles, launcher
    /// availability and models, tab decorations, slots) and refreshes what they render. The UI's substitute for
    /// a reactive hook: call it when state those predicates read has changed.
    /// </summary>
    [PluginAmbient]
    void Invalidate();
}

/// <summary>
/// A plugin's UI half. An external plugin's UI assembly holds exactly one public concrete subclass with a public
/// parameterless constructor; a builtin plugin's instance is listed in the app's builtin array. Activation is
/// synchronous and runs on the UI thread; registrations made after it returns are rejected.
/// </summary>
/// <example>
/// <code>
/// public sealed class TodoUI : PluginUIModule
/// {
///     public override PluginDisposer? Activate(IPluginUIContext context)
///     {
///         context.SideTool(new("board", workspace =&gt; new TodoBoard(context, workspace)));
///         return null;
///     }
/// }
/// </code>
/// </example>
public abstract class PluginUIModule
{
    /// <summary>Activates the plugin; a throw leaves it dormant with the exception logged.</summary>
    /// <param name="context">This activation's context.</param>
    /// <returns>A disposer to run when the plugin is disabled, or <see langword="null"/>.</returns>
    public abstract PluginDisposer? Activate(IPluginUIContext context);
}