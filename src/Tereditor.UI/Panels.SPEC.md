---
id: submodule-ui-panels
type: submodule-design
status: active
title: Workbench panels
parent: module-ui
---

# Workbench panels: Projects, Files (All | Changed), Specs, Review and Welcome

## Responsibility

The feature views a `WorkbenchWindow` builds for its docking surface, in the partial files
`ProjectPanels.cs` (Projects, Files, Specs), `ProjectHome.cs` (Welcome, Project Home, project and
workspace actions, Create workspace flow), `GitPanels.cs` / `ChangesTree.cs` (Changes and Review) and
`WorkbenchWindow.cs` (the empty-center receipt). A panel fills the container `DockSurface` gives it and
never knows its arrangement: tab strips, group headers, side stacks and center topology belong to
`Docking`, and a singleton tool renders the same wherever its group moves. Settings and dialogs are
specified in [Panels/SPEC.md](Panels/SPEC.md); shared controls and document rendering in
[Rendering/SPEC.md](Rendering/SPEC.md).

## Boundary

- Panels read host data through the window's `IProjectServices` / `IWorkspaceHost` and shared state through
  `SharedState`; they change shared state (project list, workspace labels, recents) only through the host
  and redraw when the broadcast arrives (`HostSync.cs`), never by writing a local copy.
- A panel is built on demand and cached in the window's tool-content map; a refresh drops the cached control
  and asks the surface to rebuild only the affected tool. A Git refresh drops Changes and Review only when
  what they show changed (scope, target, commit, view, loading or error state, branch, change rows, branch
  and commit catalogs; for Review the branch, change count and pull request), so a watcher refresh that
  changes nothing leaves an open menu and the control under the pointer in place.
- Panes keep their objects and are updated to reflect state. The branch card reconciles its rows by branch name
  (kept rows are updated, reordered, gain or lose their worktree path and delete state; only added or removed
  branches create or drop controls). A theme or other appearance change keeps the rail, Files and Changes
  instances (theme colors reach them through the kit's shared brushes and `Ui.ThemeChanged`); a font-size change
  and every other tool (Review, plugin tools) still rebuild. Switching to another project keeps the Files frame and
  swaps its roots, and builds a new Changes pane because its rows belong to one project. The 15 s Files timer
  only reconciles when the discovered language projects changed.
- The Changes list virtualizes its rows: a target switch to a branch thousands of files apart builds and
  measures only the rows near the viewport, and a reconcile that adds or removes many rows replaces the list
  in one step rather than row by row (`--changes-branch-switch`).
- Forbidden: reaching into another window, writing host state directly, or drawing docking chrome.

## Projects

- A workspace row or a project row starts a drag after the pointer moves about 6 px with the left mouse button down (touch never
  drags); a press and release stay a click, and a drag does not also open the row. The drag carries the row's absolute host path
  (a project row: its Default checkout) in `WorkspacePathFormat` for terminals and chat composers; no other target accepts it
  (`--path-drop`; Terminal/SPEC.md, Dropped attachments). Rows have no reordering.
- Each project row is a compact 28px row: always-visible chevron, folder icon and name, a collapsed-only
  plain count of the project's workspaces other than Default, and, on the shown project, a Start work
  `+` in a fixed right-edge column, the same
  control shape as the header's Add project `+` so the glyphs line up. The Start work `+` tooltip names the
  platform's `Mod+N` chord. Long names truncate before the count and action. There is no visible Close or
  overflow icon.
- The whole row is one rounded highlight: hover highlights it, and the selected project at Project Home stays
  highlighted.
- Right-click opens the project context menu at the row without selecting or navigating; with the name
  focused, the Context Menu key or Shift+F10 opens the same menu. The menu is Copy absolute path, Start work…, Open existing worktree…, Pin, separator,
  Rename…, Close project…; Open existing worktree… and Rename… are plain text, the others carry icons. Rename (ThinkRail #764) opens the name dialog on the shown name and
  sends `HostStateChange.RenameProject`; every window follows the broadcast, restyling the row's text in place.
  Upstream renames inline in the row; tereditor uses its name dialog, which also refuses leading or trailing spaces. Create is exactly the `+` flow (opening the project's home first if
  needed).
- Open existing worktree… opens a chooser (`Panels/ExistingWorktreeDialog.cs`) fed by the host's list of
  unattached worktrees: branch and absolute path per row, detached-HEAD rows visible but disabled, an empty
  note, and a load failure with Retry. Choosing a row attaches it through the host, keeps the dialog open
  while the host answers and shows a refusal inline; success expands the project and enters the workspace.
- Close asks “Close {name}?” with “Removes this project from the open projects list. It stops terminals and running processes. Its repository and
  workspaces are kept. Reopen it from Add project → Recents.”, Cancel focused and a Close project action.
  Confirm sends the host change and waits for its result; a rejection keeps the row. Closing the shown project
  moves to the next project's home or the clean Welcome. A project whose folder no longer exists closes
  without asking, since there is nothing left to lose. Dismissal restores focus to the source project name;
  a successful close focuses the fallback project or the Add project control.
  Every window releases cached document bodies for the closed project's workspaces; saved tab layouts
  remain for reopening, but terminal sessions and replay are discarded.
- Workspace rows come from the host's registry (`HostState.Workspaces`), so every expanded project lists its
  own, shown or not; a row of another project switches project and workspace in one step. Each is two lines
  when the workspace has a branch: display name on top, branch beneath in the hint tier. The Default
  workspace (the project folder itself) is pinned first with a home icon, an attached external worktree has
  an open-folder icon and a managed one the branch glyph. The active workspace's icon and name use the accent.
  Until the host has listed the shown project, its folder alone stands in as the Default row. A window asks for that
  listing only after the host has recorded the project it opened, since a host lists no folder it does not know.
  A name wraps between words and takes up to three lines in a short list; the more workspaces a project has,
  the fewer lines every name in that list may take (two, then one), so the list fits without scrolling. A
  shortened name is kept whole in the row's tooltip, above the path. A status indicator (unread dot, busy
  spinner, bell) sits right after the name, a small gap away, and stays visible after a trimmed name's ellipsis;
  only the diff numbers sit at the row's end.
- An expanded project lists its rows with Default first, then the others newest created first (the registry reversed, never
  re-sorted by activity, so rows stay put while you work).
- The host setting "Group workspaces under the terminal or chat that created them" (Settings > Projects, off by
  default, one value for every window and client of the host, changed from any of them and applied on the host's broadcast; a host below protocol 25 keeps none, so there the box edits this app's own profile value) lists a live workspace made by `workspace_create` indented, with a guide line that runs under the middle of the creating tab row's icon, directly below the tab row
  that created it in the creator's workspace, whether that list is the open workspace's live one or a closed
  workspace's preview (a chat is recorded by its chat id, matched against its plugin tab's path after the scheme).
  When that tab is in a tab group, the nested row sits inside the group's box, under that tab and before the group's next tab.
  The last row's guide line runs on beside that workspace's own open tab rows and ends at the bottom of the last one, like the earlier rows' lines that reach the next row.
  The rows sit in a slot the center tab row keeps right below it, at the same place in the live strip and in the preview,
  so their spacing, indent, width, guide line and gap to the tab stay the same whether the creator's workspace, its tab or a
  nested workspace is focused. A terminal this window only knows from the host's catalog (an agent running on the host, as a phone sees it) keeps its slot in a closed workspace's preview too. With it off, a created workspace stays in the flat list.
  The nested rows are not tabs: reordering, drops and arrow keys count only tabs. A creator tab that is closed, or a
  creator that is unknown or in another project, leaves the workspace in its flat place, or
  under its creator's workspace when only the tab row is unavailable; nesting is one level per creation link. The rail redraws when the setting, a creator
  or the creator's tab changes.
- Landing on a workspace of another project, or mounting the first one, shows that project expanded on top
  of the persisted collapsed set, which it leaves untouched; collapsing it ends the reveal, and it is not
  forced open again until the window lands in another project. Project Home reveals nothing.
- The window asks the host to list a project (ensuring its Default workspace and re-reading branches) when
  it mounts a project it has not listed yet, on Refresh, and when the user expands a project row. The rail
  redraws from the broadcast, never from that call's result. The rail is rebuilt only when a row is added,
  removed or changes kind or lock; selection, branch text and what Git allows are restyled in place, so
  rows, focus and pointer targets survive a mount, a Git refresh and a checkout. A reconcile keeps the topmost
  visible row where it was: removing or adding rows above the viewport shifts the scroll offset by their height
  instead of moving the visible content (clamped to the new extent). That anchor and the edge pill below are the only
  writers of the rail's offset: a tab strip inside a row reveals its active tab within the strip and its bring-into-view
  request stops at the rail, so a switch never scrolls the rail out and back.
- While the focused row is scrolled out of the rail's view, an edge pill floats over the list at the top edge (the row is
  above) or the bottom edge (below): an accent pill, centered, with a chevron pointing that way, the row's own icon (in the pill's label color, none when the row shows none) and the
  row's name on one line, trimmed to the rail's width, with the full name in its tooltip. The focused row is the open workspace's current
  tab row when the rail marks one, otherwise the open workspace's row; Project Home has none. The pill hides once at
  least half of the row's height shows, and during a tab drag. Clicking it scrolls the rail at once just far enough to
  show the row whole and moves keyboard focus to it. It is a button like the rows, so the keyboard reaches it as it
  reaches them. It never moves a row: it sits over the scroller, not in the list. It follows scrolling, resizing,
  focus changes and rail rebuilds by reading layout only.
- Workspace rows carry no `+N −M` change badge: the rail is for navigation and identity; change detail
  belongs to Changes.
- Right-click, or the menu key or Shift+F10 on the focused row, opens the workspace menu (rows have no three-dots button): Copy absolute path (first, with the CopyAbsolutePath icon), Copy link (enabled for the active workspace only), “Open in” (editors from
  `ListEditorsAsync`, fetched lazily on first open, with explicit “Looking for editors…” and “No editors
  found” rows), Open changes (switches to that workspace, sets its Changes scope to All changes and opens the
  scrolling all-files review; disabled while the rail's change totals show none, and, for the open workspace,
  Git lists no changed file), Copy name and Reveal in file manager (omitted for a remote host: the folder is on the other machine). A
  managed worktree adds Rename and Remove worktree… (Delete icon; while the menu is open it reads Remove worktree (1.2 GiB)… once the host reports the disk space removal would free: GiB with one decimal from 1 GiB, else whole MiB, `<1 MiB` below one; the item reads Remove worktree (measuring)… until then, shows a size measured in the last 30 seconds at once, and resting the pointer on the row starts the measurement before the menu opens; the plain label shows again after the menu closes or when the measurement fails); an external one only Remove from tereditor, whose
  confirmation promises the checkout and its branch stay untouched. The Default workspace gets neither
  mutation. A locked worktree's Remove is disabled.
- A plain folder has no workspace row: its tabs and terminal/agent actions sit directly beneath the
  directory, one indentation level down. Clicking its name, or expanding it with its chevron, enters the directory, and the directory
  itself is highlighted while active. Its tab host keeps the mounted path identity, including a trailing
  separator from the folder picker. Folding hides its tabs; inactive directories retain their tab lists.
- Rename replaces the row with an in-place single-line input, prefilled, focused and selected. Enter or
  focus leaving to another control in the same window commits; Escape cancels; blank text or text unchanged
  from the edit-start label exits without a request, so a peer's rename is never reverted by an untouched
  editor. A rebuild of the rail by a broadcast, or focus moving to another window, keeps the editor open.
  While the host is unreachable a commit stays pending and is sent after reconnecting; other rejections
  report the error and end editing. The label is host state; the branch and folder never change.
- Remove asks for confirmation (Git refuses a dirty worktree; the branch is kept). Removing the active
  workspace first moves to the previously selected workspace, or Project Home. From the confirmation until
  the host finishes, the row is dimmed and inert and its second line reads Removing…; a refusal restores it.
  The deletion runs on the host off the UI thread and never holds up the window: the open workspace stays
  mounted, and switching to another workspace while it runs mounts promptly.
- Rail expansion is per-app profile state (`CollapsedProjects`), so it survives restarts and window
  rebuilds. The chevron toggles it and keeps focus on the chevron.
- Projects can be pinned from a project row's menu (right-click, the menu key or Shift+F10): the entry reads Pin, or
  Unpin for a pinned project. Pinned projects form the top group of the rail in the order they were pinned and show
  a small pin mark to the right of the project name, left of the row's actions (never beside the trailing workspace count, whose tooltip says what it counts); the rest keep the host's order below them, and unpinning returns a project to its place there. Pins
  are per-user profile state on the client, like rail expansion, so they survive restarts.
- Opening a project lands on its Project Home, never auto-entering a workspace. Selecting a project row goes
  to that project's home, deselecting the active workspace.
- The Add project `+` and the Welcome “Open project” card share one menu: Create project…, Open project, Enter host path…
  (Enter path… locally, where the host is this computer), Clone repository…, and Recent (closed recent
  projects). Create, Open and Clone carry registry icons (NewFolder, OpenFolder, Clone); Enter path… and the Recent entries have none
  and keep their labels on the shared icon column's edge. Clone repository… asks for a URL, the parent folder (Choose… locally, typed on a remote host),
  an optional folder name whose placeholder is the repository's name and an optional depth (at least 1);
  the target path shows before anything runs, the clone runs off the UI thread, the dialog stays open with
  git's reason when it fails, and a successful clone opens as a project. Open project
  uses the native folder picker locally; on a remote host, or when the picker fails, it opens the path
  dialog (with the picker's error). The path entry is always present because a remote client cannot tell
  where a native picker would open. Every open gesture
  takes a new picker generation, so a later gesture supersedes an earlier one before it can open a project.
- Plugin file selection uses the same remote path dialog with file-specific wording
  and a Choose document action; project and directory selection retain folder wording.
- Create project… asks for a parent folder and project name. Choose… uses a local folder picker;
  a remote host uses the typed parent path. Creating runs off the UI thread, rejects existing targets
  and traversal names, and opens the new empty folder at Project Home. A failure keeps the input and
  dialog available for retry; dismissing before submission creates nothing.
- A folder that is not a Git repository opens directly, with no offer to initialize one. Workspace
  creation stays disabled for it, since there is no repository for a worktree to attach to.

- Workspace rows show an unread dot after the name (ThinkRail #770, `WorkspaceUnread.cs`): success for a finished or
  hand-marked result, warning for an agent waiting for input, danger for a failure, with the reason as tooltip. The dot has its own
  Auto column right of the name, vertically centered on the row, so a wrapping name never extends under it.
  The workspace menu (rail row and header) offers Mark as unread or Mark as read for the current mark; see
  HostState.SPEC.md "Unread workspaces".
- The unread dot sits in its own right-hand column of the workspace row, centered on the whole row and clear of the
  actions button. Tab rows' status dots (agent status, failed mark) end on the same column: workspace and tab rows
  share one trailing inset (`RailDotInset`), so their dots have equal right edges and each is centered on its own row. A failure names its agents: the row tooltip reads "Claude Code in “Orchestrator” hit an
  error" (up to three agent/tab pairs, then "and N more"; "An agent hit an error" when only the host mark is known),
  and each failing agent terminal's own tab row (Projects tab list and tab strip) carries a danger dot in the tab's
  adornment slot with the same wording for that agent. Both come from in-memory state: the terminal signal board's
  failed set (tab) plus the host's agent records and tab titles (name). A chat tab (Claude Code, Pi, ACP) wears the same spinner while a turn runs and a warning dot while it waits for the user, from the host's chat activity push, with its chat view closed too (Chat SPEC "Tab activity"). A failed mark clears when the agent reports
  another result for that tab, when the agent record goes (closed or reset terminal), and when the workspace is read
  (seen in a focused window, or Mark as read).
- A terminal tab's context menu (the Projects tab list, including terminals of other workspaces, and the tab strip) lists Close (with its icon) first, then Rename…,
  then the items enabled plugins contribute (Plugin API W26). An agent terminal whose host record has a session
  id offers Copy session ID (Claude Code and Codex): it copies the bare id with the window clipboard and shows a
  "Copied session ID" toast. It is hidden, not disabled, while no id is known. The items come from the host's published
  agent records, so opening the menu does no work off memory. A phone has no tab menu.

## Welcome and Project Home

- With no project shown, the clean Welcome shows the tereditor wordmark, one line saying to open a folder on
  the computer running tereditor, and an Open project card with the shared Add project menu.
- Project Home shows a `PROJECT HOME` eyebrow, the project's name as the heading, one explanatory line naming
  the Create workspace chord, and the mode fork as two actions: Create workspace (isolated worktree, primary)
  and Work in project folder (enters the Default workspace directly, no dialog).
- A project without durable specs leads with a spec-first Set up project card (primary), followed by Create
  workspace and Work in project folder. Whether it has specs is asked lazily through
  `HasDurableSpecsAsync` for the one project at its home, off the UI thread; the cards wait for the first
  answer, later answers arrive after Markdown changes and refill the cards in place (also while they are not
  attached, so cards that come back are never left empty), and a host that cannot answer leaves the ordinary two cards. Upstream's card seeds an agent prompt; with AI excluded it
  opens the same Create workspace dialog, so specs are drafted on an isolated branch.
- Active plugins' project-scoped actions (W10) follow the two actions on Project Home. In a folder known not to be a
  repository, Work in project folder says only that files and terminals run in the folder (no "changes"), and
  Create workspace stays hidden.
- Welcome is the work-in-this-project surface once a project is shown; opening another project is the rail's
  `+`.

## Empty center

When a center group has no document, the workbench shows a persistent receipt rather than a placeholder:
`WORKSPACE READY`, the display name, `branch · from base`, and “Files, changes, and terminals are scoped to
this workspace.”; for the Default workspace `DEFAULT WORKSPACE`, the project name, `on branch`, and a line
saying work runs directly in the project folder. The branch line is hidden while there is no branch name (a folder
without Git, a repository with no named branch). Until the Git read lands, and for a folder known not to be a
repository, the line reads “Files and terminals run directly in your project folder.” (no changes or worktrees),
and the Default workspace also shows the active plugins' project-scoped actions (W10) as cards under Open file,
so Blueprint's Draft a blueprint card starts work there as it does on Project Home; a repository keeps its own
wording and no cards. An Open file action reveals the Files tool. It is neither
one-time nor dismissible, so it also orients after the last tab closes. The branch line updates when the Git
snapshot lands. Active plugins' workspace-scoped actions (W10) render beside Open file, which makes that row the
workspace's start-actions row.

A plugin's side tool (`plugin:<id>:<tool>`) renders its registered control while the plugin is active and
otherwise a placeholder, “*label* is off” with the tool's icon and an Open Settings › Plugins action, in the same
tab. Git-only pane availability follows the current workspace's repository capability: Changes, Review and
plugin tools declaring `RequiresGit` (including Git Graph) are withheld from reveal menus, rail entries and
rendered pane tabs in plain folders. Direct reveal and restore requests cannot activate them, and saved
layouts obey the same policy. Saved placements and selections remain intact for returning
to a Git workspace. An initialized repository with no commits still has this capability; Files, Specs,
terminals and agent panes do not require it. Files rows, Changes
rows and the diff path chip take a file icon from an active plugin's file-icon slot (W17), and the Changes scope
can be set by a plugin (W18): uncommitted, one commit, the comparison target, or a pinned base.

## Files

Files is one tool with a fixed header row: an **All | Changed** switch and, at its right, Go to file and Collapse all folders
(ThinkRail #779, `FilesModes.cs`). **Changed** is the [Changes](#changes) view itself, unchanged (scope, target,
List | Tree, diff opening, row actions, review-tab activation), built on first use and kept in the tool-content map
under `changes`; the separate Changes tool is retired. **All** is the file tree below. The mode is window-wide and
session-only, default All; Show Changes on Review, a plugin `RevealTool(…, "changes")` and the checks' Changes helper
reveal Files and select Changed in one step. The Changed label carries the scope's change count when it is non-zero.

- Marks come from the window's one Git snapshot, the same list Changed shows, so count, marks and list cannot
  disagree, and they are applied to in-memory rows only. A changed file shows its name and a trailing `M`/`A`/`U`/`R`
  letter in the status color (modified `Warning`, added and untracked `Success`, renamed `Info`); every ancestor
  folder, expanded or collapsed, shows its name and a trailing dot in `Warning`. Deleted files are not listed and
  mark no folder. Paths are the host's `/`-spelled relative paths (see #775 below), so Windows separators cannot hide nested marks. A failed refresh keeps
  the last marks; a switched workspace starts with none until its first read.
- Git-ignored entries and everything inside an ignored folder are dimmed (`Hint`, italic).
- Expanded All folders and collapsed Changed-tree folders (one set for every scope) are remembered per workspace in
  the profile (`Profile.FilesTrees`, keyed by workspace root, dropped when the workspace is removed), so they survive
  the All ↔ Changed switch, side-tab switches, workspace switches and restarts. A workspace with no memory yet
  keeps the tree its project's previous workspace showed (the retained pane below), rather than upstream's empty one. A folder reopens when it or a folder inside it
  was left expanded (so a splitting compact chain keeps its expansion); collapsing a folder forgets the folders
  inside it. Collapse all folders collapses All, or
  every folder of Changed's Tree view when it has a change; it is disabled in Changed's List view and while Go to
  file shows matches.
- Go to file (`FilesFind.cs`; the magnifier button, Mod+P or Edit › Go to File…) opens a one-line filter box under
  the header row; Mod+P reveals Files first. Typing matches file paths by name (the host's `FindFilesAsync` rule,
  see [host files](../Tereditor.Host.Core/Files.SPEC.md#search)): best first, at most 200, ignored files left out. The
  matches show as a flat list in place of the tree or Changed, each row the icon, the file name and its folder
  dimmed, the matched characters in the accent color. It is a flat list rather than a pruned tree because the tree
  is listed lazily one folder at a time and its expansion is remembered state, which a filter must not touch; the
  tree underneath is never rebuilt. All asks the host, debounced, canceling the previous query; a reply to an older
  query, another workspace or a closed box is dropped. Changed ranks the window's Git snapshot in memory by the same
  rule, deletions left out, and runs again when the snapshot or the mode changes. Up and Down move the selection,
  Enter opens it kept and closes the box, a click opens it as a preview and a double click keeps it. Clearing the
  query, Escape, the button again or a workspace switch closes the box and shows the tree or Changed exactly as it
  was. A host below protocol 23 offers no button and the chord does nothing.
- Not ported from #779: auto-reveal and highlight of the active editor tab's file, per-view scroll memory across
  reloads (scroll survives within a session through pane retention), and the host-side `/` path fix and
  `git check-ignore` reader (tereditor's host already lists `/`-compatible relative paths on macOS and Linux and
  reports ignored state itself).

Git-ignored Files rows remain openable and show a muted icon and chevron, a subtle italic label, and an “Ignored by git” tooltip. Icon-plugin refreshes preserve the ignored appearance.

- A lazily populated tree of the workspace. Directories read one level at a time through
  `ListFilesAsync` when expanded; a not-yet-read directory shows a `Loading…` child. Dotfiles are listed like any
  other entry; the host leaves out only `.git` and `.tools`; the project's `.tereditor` shows with its ignored local state muted.
  A run of directories that each hold exactly one directory is one `a/b/c`
  row, compacted by the host listing; it splits in place when a sibling appears and keeps what was expanded.
- Loaded entries are data in the kit's virtualized drawn tree. Only viewport rows acquire
  containers, text layouts and plugin icons; menus are created when requested. Recycled
  rows must use the current entry for navigation and file actions. Horizontal scrolling
  preserves complete file names, and ignored entries keep their muted, italic appearance.
  A recycled row retains its icon when the provider's answer, file/directory kind and ignored
  state match; plugin invalidation still refreshes it. Scrolling equivalent file types must not
  recreate icon controls for each filename.
- A file whose bytes are neither text nor a picture opens as the byte card of the resource renderers in its
  tab (media type, size and hash, see [Rendering/SPEC.md](Rendering/SPEC.md)) rather than a window error; a
  clean open file that turns byte-only on disk is replaced by the same card.
- Pointing at or focusing another workspace's row asks the host to pre-warm its watcher (see
  [Files.SPEC.md](../Tereditor.Host.Core/Files.SPEC.md)); a failure is ignored.
- A single click on a directory row toggles it; the built-in double-tap toggle is suppressed so a double
  click does not undo the first click. A file row single click previews and double click (or Enter) keeps.
- Expansion lives above the rows and is keyed by directory path, so a rebuild or a watcher refresh re-reads
  the root and every loaded folder and restores what was expanded; vanished directories drop out through
  their parent.
- Switching workspaces within one project retains the Files pane while listings load, including expanded
  folders and scroll position. Listings reconcile rows by relative path and entry kind; unchanged rows
  stay mounted and only added, removed or renamed entries change. File contents do not affect row identity.
- A file tab's Show in directory (Docking) reuses the path reveal that terminal folder links use: it shows the Files
  pane, expands the file's parents (a compact chain's row opens as one) and selects the file's node. It works on any host
  because the tree is host-driven.
- Each row has its own context menu, with no icon on any row (plugin-contributed actions and the language-service entry included), so every label starts at the same edge: New file…, New folder…, separator, Reveal in Finder (Show in Explorer
  on Windows, Show in file manager elsewhere; omitted for a remote host), Copy relative path (relative to the workspace root), Copy absolute path, Rename…, Move…, Copy…, and Move to Trash… (files and
  folders alike). New creates inside a folder row and beside a file row (a compact chain's row stands for its
  deepest folder); a typed `a/b.md` is a path. Rename selects the stem, so typing keeps the extension.
  One name dialog (`Dialogs.PathName`) takes the name: a name already listed in the destination shows an
  inline collision as it is typed and cannot be confirmed; the dialog stays open while the host acts and
  shows a later rejection beside the input. A created file opens as a kept tab and a created child expands
  its folder. Move to Trash… asks first ("Move {name} to Trash?"), then moves the entry to the OS trash; the host never falls back to a permanent delete, so a host with no trash refuses and keeps the file. Every action is
  `IProjectServices.ApplyFileActionAsync`; the tree re-lists after it, and the local watcher does too.
  An action goes to the workspace whose row was asked, even if the window switches while its dialog is open;
  removing that workspace closes the dialog ([UI spec](SPEC.md), Workspace sessions).
- Move and Copy take a destination path relative to the current workspace in the same name dialog, with
  the complete path selected. They support files and whole folders without interpreting a remote host's
  path as a client-local folder. Canceling before confirmation changes nothing. Existing destinations are
  refused rather than overwritten; known collisions appear while typing and later host rejections remain
  in the dialog. Self/descendant destinations are refused before a move can create destination parents.
  The source workspace is pinned across the dialog, host I/O runs off the dispatcher, and success refreshes
  the tree and expands the destination folder.
- A mouse drag starts after a small threshold; a click still opens the file and the chevron still expands.
  Dropping a tree entry onto a folder moves it there; Option on macOS or Ctrl elsewhere copies it.
  A file row targets its containing folder; empty tree space targets the workspace root. The destination
  is highlighted. Self and descendant destinations are refused. The source workspace is pinned across
  switches, and another workbench's host paths are refused rather than interpreted on this host.
- External file/folder drops copy their bytes through the host upload operation, including for remote
  clients. An existing name reports an error without replacing it. Transfers show an inline Cancel
  control; I/O stays off the dispatcher. Successful drops re-list loaded folders and expand the destination.
  Local tree drags also advertise native file items for the desktop file manager. The internal reference
  and native file URL share one drag item, keeping macOS pasteboard items and drag images aligned.
  Remote or unavailable local files expose relative-path text on that item instead of a client-local URL.
- An open file whose file is deleted on disk keeps its buffer and says so: its tab shows a `deleted` mark
  and a Scintilla editor a banner over the text. Only a missing file marks it (a local
  `FileNotFoundException`, a remote `NotFound`); any other failed read leaves the tab as it was, and a later
  read that finds the file clears the mark. An editor with unsaved edits is never marked.
- Closing the window or quitting asks about every unsaved editor of every workspace the window retains, listing
  each as file name and workspace. Save writes each buffer to the workspace it was opened in, through the host
  (never the active workspace's); Don't Save discards them; Cancel keeps the window. A save that fails (a file
  deleted on disk, or any other refusal) opens a dialog naming the file, its workspace and the reason, offering
  Discard This File to go on or Cancel to keep the edits and the window open.
- A save that fails with `HostErrorCode.FileChangedOnDisk` (Command-S, a plugin's save, Save or Save All on close
  or quit, whatever the host: the code travels remotely) opens a small dialog titled with the file, saying it
  changed on disk after it was opened, with Compare, Reload from disk, Overwrite file and Cancel. Compare opens
  a read-only diff tab of the disk text against the editor buffer and leaves the edits untouched (it closes the
  dialog and counts as declining the save, so Save asks again, and a close or quit stays open); it is offered only
  for the window's own workspace. Overwrite file saves again with `FileSaveRequest.Overwrite`. Reload from disk
  asks a second confirmation, because it discards the edits, then shows the disk text as a clean buffer;
  declining returns to the question. Cancel keeps everything. With several conflicted files on close or quit,
  each is asked in turn; a Cancel or Compare keeps the window open with the files already handled saved.
  The dialog's reads and saves run through the host adapters, never on the UI thread. A dirty editor whose
  file the watcher saw change shows a banner above its text until it is saved, reloaded or its edits undone.
- Whether a watched file changed under an editor is decided in one place, `CodeDocumentView.JudgeDisk`, against
  the text the editor last loaded or saved (never the hash from when it opened, which a save does not update).
  That text, or exactly the buffer's own text (adopted as saved), is not a change; anything else is, whoever wrote
  it, including an older version tereditor saved earlier. A save starting or ending, or a reload, moves the
  editor's disk epoch: a read taken at an older epoch, or during a save, is not judged but read again (after the
  save ends), so a late event for our own save neither warns nor rolls a clean buffer back, and an external edit
  that lands during the save is still found. A clean editor reloads a real change; a dirty one shows the banner.
  Nothing compares modification times. `--disk-changes` covers these sequences.
- An open tab follows its file through a rename or move, of the file or of a folder above it: its path,
  title, tooltip, highlighting and language-server document (closed under the old path, opened under the
  new one on the next inspection) take the new path, and the persisted layout keeps it. The tab keeps its id,
  place, selection and focus; an editor keeps its buffer, unsaved edits, selection, scroll and undo, and
  saves to the new path; another body is rebuilt once from the content it already read. Opening the new path
  selects that tab, and a new file at an old path opens a separate tab. The Files tree's Rename and Move
  follow directly after the host action succeeds. A rename made elsewhere (shell, agent, `git mv`) is
  recognized from the watcher: when an open file is missing, a changed path in the same batch, or in a later
  batch while the tab is marked deleted, whose content hash equals what the tab last read is its new name.
  Candidates are the batch's paths and, for a file under a changed folder that vanished, that relative path
  under the batch's other changed folders; paths another open tab shows are skipped, a matching file name is
  tried first, and an empty file only matches the same name. No match keeps the deleted behavior above.
  Moving a file into another workspace is not followed.

## Specs

- The builtin spec dialect owns this panel, built from its `graph` plugin method, loaded off the UI thread and discarded if the project
  changed meanwhile. Roots are specs with no, a dangling or a self parent; roots and siblings sort by title.
  A visited guard avoids repeated descendants. Parent cycles have no root and are reported by `spec_validate`.
  Rows start expanded and mark the active file without rebuilding the panel.
- Rows stay on one line: role icon, title (a ` — ` or ` – ` separator collapses to ` · `), then the role
  (`ARCH`, `MODULE`, `SUBMODULE`, `TASK`, `GOAL`, or the normalized type) revealed on hover or keyboard
  focus. The top-level `goal-and-requirements` spec reads `Main spec` in the accent. The automation help text
  carries path and role unconditionally.
- Row click previews the spec's document and double click or Enter keeps it, through the same flow as
  Files. The chevron alone expands. An inline failed-read notice provides Retry. There is no toolbar, lifecycle status or graph
  canvas, no editing.
- An empty graph shows “No specifications in this project”.
- A refresh re-reads into the mounted tree rather than rebuilding the panel. A read that fails keeps the
  tree it last showed and puts an inline hint above it (“Specs could not be loaded: …”) with Retry, which
  repeats the read; the hint goes when a read succeeds. It is never a window error.

## Changes

Opening the comparison menu reloads the host's branch catalog off the UI thread, so a branch
created since the last snapshot is available without closing the menu or refreshing the panel.

Git refreshes retain an open scope or comparison menu and its trigger. The latest snapshot or error
renders when the menu closes, so filesystem and ref events do not interrupt a choice already in progress.
The pane, toolbar and scroller survive refreshes and same-project workspace switches. Identical results
leave controls untouched; changed results reconcile unchanged file rows and tree folders, preserving
scroll position and expansion. A loaded snapshot stays visible while its replacement is loading.

- In a folder that is not a Git repository (Files › Changed, and the Changes review tab), the message reads “This folder is not a Git repository.” in the pane's 12 px inset on both sides, wrapping in a narrow pane, top-aligned like the other notes (`Ui.Note`). The Changed toolbar (scope, List | Tree, comparison) is not shown there, since none of it can act; it stays while Git loads or after a Git failure. `plain-folder-panes` checks the inset, the wrap and the hidden controls.
- A 32px toolbar says what is being diffed: the scope pill (All changes, Uncommitted, Staged, Branch,
  or one commit from the branch), the comparison-branch pill (`vs <branch>`, with Refresh git), and the
  List | Tree toggle at the right. When the three do not fit at their natural widths, the comparison pill
  moves to a second 32px row instead of being clipped; it ellipsizes (full label as tooltip) only when even
  that row is too narrow. A commit scope is labeled by its short SHA with the full subject as tooltip, so the
  branch pill is not squeezed. The scope, comparison and selected commit belong to the workspace and persist
  in the profile; the commit catalog is reloaded from Git, capped at 200.
- The scope menu's contents load on each open, never when the panel mounts: `ListCommitsAsync` for the
  commit rows and an uncommitted-scope status probe, which lets the Uncommitted row read “No uncommitted
  changes”, disabled, instead of opening an unexplained empty list. Each degrades on its own: a failed
  commit read says “Commits could not be loaded” when there are no earlier rows to keep, and a failed probe
  leaves the row as it was. The menu opens only once both answers are in
  (`MenuFill`), so its native popup is measured with its final rows; the comparison-branch menu likewise
  re-reads the branch catalog before it opens. Before the first read the rows say `Loading commits…`;
  a reopened menu shows the rows of its new read. A selected commit scope already read the catalog to
  validate its commit, so its rows are present without opening. Changing the comparison target or the
  workspace drops the rows.
- A selected commit that no longer exists (rebase, reset) resets the scope to All changes with a notice.
  Existence is checked through the host's single-commit lookup, independently of the comparison menu;
  a plugin's graph can select a commit on another branch or beyond that menu's 200 rows.
  Other failures leave the chosen scope alone.
- “Never answered”, “failed” and “answered empty” are three states. Before a snapshot the panel shows
  `Loading Git…`; a failure shows the error with Retry; only a landed snapshot with no changes says the
  working tree is clean. A folder that is genuinely not a repository says so. A clean claim from a read that
  never landed would be this product's worst failure.
- The List shows the full worktree-relative path — muted directory prefix (which yields first when the
  row overflows) + the status-colored basename, so the name a user scans stays visible. Added or untracked
  names use success, deleted names danger, otherwise muted. Each row carries `+N −M`.
- Every path is rendered as two truncatable halves (dir + basename), so a long basename can never push
  the counts out of the box. The halves are not equally truncatable: the dir prefix yields completely
  before the basename gives up a pixel, because the name is what a user scans. In Avalonia, the directory
  occupies the shrinking star column; the basename occupies the Auto column and is capped at the path's
  available width. The whole path is capped and clipped before the 8px gap and reserved counts column.
  Short directory/name pairs remain adjacent. Resizing the panel recalculates the available width.
  Tree folder labels also truncate within their column, preserving the icon, counts and menu gutter.
- Tree builds folders from the changed paths only, default expanded, compacting single-directory runs into
  one slash-joined row, with summed `+N −M` per folder. Folder rows reserve the same trailing gutter as file
  rows so counts align.
- Every file row, in both views, is wrapped in one frame that owns the whole highlight (hover, active diff,
  menu open), including the trailing menu slot. A hover- or focus-revealed chevron and right-click open the
  same menu: View, Open as tab, Jump to file, Copy relative path, and Stage file / Unstage file where the scope allows it. Folder rows get no
  menu.
- Jump to file opens the current workspace's file as a kept document tab, regardless of the selected
  comparison or commit. It uses normal file navigation, including its missing-file error handling.
- A single click opens or reveals the file in the scope's continuous Changes review preview. Double-click
  or Open as tab opens its kept individual diff; double-click claims its leading click's preview slot.
  Tab identity includes scope and commit, so changing the sidebar scope leaves existing tabs alone.
  Changing the comparison target re-points branch reviews and individual diffs. The window sends its picks to the
  host one at a time, in the order made, and drops a pick superseded before its turn, so the host never ends on an
  earlier pick than the last; a broadcast older than the window's own unanswered or unseen pick is its echo, not another
  client's choice, and does not re-point the panel (`ChangesBranchSwitchChecks` forces both orders with a gated state
  service). Sidebar highlighting
  follows the focused review's active section, and viewed files carry a check and dimmed path in List and Tree.
- An untracked `.tereditor` path (host protocol 8) adds Exclude locally (.git/info/exclude) to its row menu.
  When a Git refresh first lists `.tereditor` as untracked in a workspace, the window asks the host
  (`GetTereditorDirectoryAsync`, off the UI thread, dropped if the workspace changed) and, if it is neither
  tracked nor ignored and the project has not declined, raises one toast per workspace and window offering
  Add to .git/info/exclude or Keep it in the repo. Keep records `HostState.TereditorExcludeDeclined` for the
  project (every window and client stops asking); closing the toast records nothing. The action excludes in
  the shared `info/exclude`, never `.gitignore`, then refreshes Git. The host watcher reports
  `.tereditor` and its contents like any directory, so its appearance and config edits refresh the panel.
- Rendering of the diff itself is `Rendering/DiffView` (see Rendering/SPEC.md).

## Changes review

A review tab owns one scope's ordered file list. Stacked mode supplies one outer scroll, sticky file
headers, bordered file cards separated by a 16 px gap, a compact end row, collapsible sections and lazy bodies; offscreen editors detach while their measured height,
renderer choice and content remain cached. File cards are virtualized: only cards within about two viewports
hold header and body chrome, taken from a pool and rebound to their file (title, Viewed, kept progress);
others keep just their bordered frame at the last measured or estimated height. Bodies load and mount up to about three viewports ahead, and a mounted code pane starts its first highlighting pass at once; only later edits are debounced. The scroll anchor is the
topmost card, or hunk slot inside it, crossing the viewport top; when content above it realizes or releases
at a different height the offset moves by the same amount, except during explicit navigation. Large and
multi-hunk sections follow the bounded and per-hunk contract in [Rendering/SPEC.md](Rendering/SPEC.md#diffs). Generated and large files start collapsed. One file mode
fills the pane with the active file and offers Previous/Next; switching modes retains viewed marks,
kept keys, active path and collapse overrides. The layout preference belongs to the app profile and is
shared by its windows. Scope snapshots and diff reads run in the background and reject superseded
workspace, target and generation results. Switching tabs retains loaded bodies; file changes while hidden invalidate the review for its next attachment. Errors offer Retry, while a missing historical commit drops
the list and offers Review all changes without repointing that tab.

The toolbar above the files (`ChangesReviewPane.axaml`, overflow in `ChangesReviewOutline.cs`) is one 36 px row
whose controls share a 24 px height and one vertical center: the outline toggle, the review title (semibold, trimmed)
with its file count and green `+N` and red `−M`, then groups split by thin rules. Stacked | One file and Split | Inline
are segmented controls (a recessed track whose options keep one size and border; the selected one is filled with the
accent outline). Hide whitespace and Wrap lines are checkboxes that keep the template's own 32 px height (a shorter
control pushes its 20 px box below the label and clips the box's bottom edge). They and a card's Viewed box take the
Muted stroke unchecked and the accent outline checked, so each box shows at 3:1 or more against the toolbar or header. Collapse all and Expand all (Stacked) or Previous and
Next file (One file) are icon buttons with tooltips and accessible names. Split, Inline and the two options show only
while a shown file is drawn as source. As the row narrows, parts move to a More menu (the `⋯` button, check and radio
items) in a fixed order: the options, then the counts (the title's tooltip then names them), then Split | Inline,
then Stacked | One file. The choice reads only the row's width and each part's natural width, so it is the same
whether the pane grows or shrinks.

The outline lists every changed file with a status letter (M, A, D, R, U), its name, its folder, `+N −M` and a
viewed check, in a virtualized list. It sits in a 260 px column left of the files in Stacked and One file modes.
The row of the file in view is selected and kept in view as you scroll (selection only follows; it never navigates),
and keyboard focus already in the list moves with it, so the arrow keys continue from the file in view. The list's own
auto-scroll is off (Avalonia #23038), so scrolling the outline itself stays put.
Clicking a row, or moving to it with the arrow keys, shows that file: Stacked mode scrolls its card to the top,
realizing the cards on the way and correcting the offset as their real heights replace estimates, opens a file that
started collapsed, and scrolls to the end for a file that cannot reach the top; One file mode shows it. Focus stays in
the outline, shown as an accent outline on the row's rounded shape; Enter moves it to the file's header. The toggle's open state is an app profile preference
(`ChangesOutline`, default on) shared by every window, like the layout. Below 720 px the column gives way: the toggle
opens the outline as a drawer over the files, which choosing a file or Escape closes, without changing the
remembered choice. Keyboard scrolling of the files, like the wheel, ends an outline or sidebar jump so the selection
follows the view again.

The outline's own List | Tree switch (a segmented control above the rows) shows the same folder tree as the Files pane's
Changed mode, built by the same code (`ChangeTreeNodes`): single-child folder chains join into one row, a folder row shows
the total `+N −M` of the files below it and a click or Left/Right collapses or expands it, and folders list before files,
each by name. A file row keeps its status letter, viewed check and counts. Choosing a file scrolls the review to it as in
the list; Up and Down walk the tree's visible rows in tree order (folder rows only move the selection), and Enter moves
into the file. Folders nest at most four levels of indent; deeper rows align with the fourth. Collapsed folders are kept
per review tab (`ChangesReviewState.TreeCollapsed`). The List | Tree choice is the app profile preference
`ChangesOutlineTree` (default List), shared by every window like `ChangesOutline`. The Files pane keeps its own choice per
window and does not save it, so the two do not share a setting. Previous/Next file and Alt+Up/Down still follow the
review's own file order. `review-toolbar` checks counts, collapse, click, keyboard order, the remembered choice and the
indent cap, and renders list and tree in both themes, wide and narrow.

Sections reuse the resource registry and existing host-confirmed Revert/Undo path. The review toolbar
applies Split/Inline and whitespace settings across sections. Source editors grow with their display
lines in Stacked mode without wrapping; horizontal gestures scroll code while vertical wheel and touch
input anywhere in a section move the outer changeset. Markdown previews also grow with their content;
other resource renderers retain a bounded viewport. Compact file headers truncate long paths, expose
the full path in a tooltip and avoid repeating it in the embedded diff toolbar. Open as tab retains the independent
file diff. Viewed, Keep and Mark all viewed retain the owning preview placement. Next unreviewed wraps;
Explicit navigation retains the selected file even when it cannot scroll to the top; header focus follows settled scrolling and sticky placement. V toggles the active file, J advances to an unviewed file, and Alt+Up/Down steps files. Shortcuts belong
to the focused review and do not consume editor or text-entry input.

Keep is review progress for mutable scopes, never a Git write. A removed/added-content hash survives
neighboring line shifts and expires when the block changes. Identical blocks include duplicate-group
size and original position, so removing a twin cannot transfer its decision. Keeping the final block
marks the file viewed in the same update; explicitly unviewing it survives remounts. Historical and
staged scopes have no Keep or Revert. Progress is session-local and clears when the tab closes.
AI turn receipts, review guides and agent send actions are excluded from this port.

User-requested 2026-10-20 headless Skia measurement (`--rendering-bench changes-review`): a stacked review of
200 files whose first is a 20,000-line diff (1,500 changed lines, the rest context), 1000×700 window, Split
layout, three interleaved fresh processes per build against the parent commit. Open to first frame with the
large file's source drawn fell from 5.95–7.10 s to 0.74–1.29 s, and its allocations from 1.08 GB to
106–126 MB. Scroll steps of 300 px over 120 steps went from a 481–607 ms median and 856–1,053 ms p95 to
114–162 ms and 380–493 ms. Scroll allocations rose from 54–56 MB to 1.92–1.93 GB: the parent never leaves the
naturally tall large file in 36,000 px, while the bounded file lets the run pass about a hundred small files
whose diffs load and unload editors. These are synthetic results, not native presentation latency.

## File and diff views

- Markdown file tabs render, don't read. A `.md`/`.markdown` file tab (from the file tree or the Specs
  panel — same open path) opens rendered by default and shows a slim `Preview | Source` header.
  Source is the lazy read-only editor: tereditor uses the shared Scintilla frame on macOS in place of
  upstream's `MonacoEditor`, with selectable text as the other-platform fallback. Source shows the
  complete file, including frontmatter and fenced code. The choice is per tab, survives tab switches,
  and is not persisted across reload. Renderer behavior and lifecycle live in [Rendering/SPEC.md](Rendering/SPEC.md).
- Format views are chosen by the host's content metadata through the resource registry
  ([SPEC.md](SPEC.md)), each with Source one toggle away where the file is text:
  - Pictures (`image/*` bytes: PNG, JPEG, GIF, WebP, BMP, ICO) on a transparency checkerboard, fitted to the
    pane, at natural size or zoomed in steps between 10% and 1600%, with pixel dimensions and byte size. A
    picture over the preview limit or one that does not decode says so. A picture diff is 2-up, a swipe
    line, an onion-skin blend or the per-channel absolute difference on a canvas that holds both pictures
    (a side-only pixel differs by its alpha); overlays need both sides.
  - SVG drawn inert (`VectorPictures`): the document is parsed without DTD or external entities, then
    scripts, event attributes, foreign content, animation, external `href`s, external `url()` references,
    `@import` styles and `xml:base` are removed before it is rasterised at up to twice its size. It then
    uses the picture view and diff. Text that is not well-formed SVG is not drawn.
  - CSV/TSV as a table (`TableModel`): `.tsv` is tab-delimited; otherwise the delimiter is the one of
    comma, semicolon, tab and pipe on which the first twenty records agree, preferring a comma. Quoted
    delimiters, doubled quotes and line breaks stay inside their cell. A diff aligns rows by their raw
    text; a run of removals replaced by as many additions is shown as changed rows with the changed cells
    marked old → new.
  - JSON and JSONC as a tree built as nodes open. Every container opens initially, breadth first, until
    2,000 nodes have been opened (`JsonViews.ExpandBudget`); a container whose members would overrun the
    budget stays closed and opens manually, which builds only its own children, so a huge document costs
    what is shown. A container shows at most 2,000 members. What the user opens or closes by hand is the
    tab's view state (JSON pointers); a reload of the file or a new view replays it over the default
    expansion. Text that only parses with comments or trailing commas
    carries a JSONC notice; text that does not parse shows the parser's message instead of a tree. A diff
    is structural: members by key regardless of order, array elements by identity (`id`, `key` or `name`,
    otherwise the whole value), showing added, removed and changed nodes with a count of the unchanged
    rest, a notice when the sides differ only in formatting or member order, and a notice naming the side
    that is not valid JSON. Changed containers open always; added and removed values open at every depth,
    breadth first, within the same 2,000-node budget (`JsonViews.ExpandBudget`), the rest staying one click
    away. The `… N unchanged` rows are not nodes. Hand toggles are the diff tab's view state and are replayed
    over the default on a refresh.
  - Notebooks (`.ipynb`, nbformat 4) as cells with kind, execution count, source and outputs. Stream,
    plain-text and error outputs are text, PNG/JPEG/GIF outputs are decoded as pixels, and markup outputs
    (HTML, SVG, JavaScript) are named, never drawn. A diff aligns cells by id, otherwise by source, and
    shows added, removed and edited cells with a count of the unchanged ones.
  - A Git LFS pointer as a card with the object's size and id prefix and the `git lfs pull` hint; a diff
    shows the old and new pointer.
  - PDF files through the [core PDF preview](Resources/Pdf/SPEC.md), with selectable text, zoom and live reload.
    The byte card remains an alternative; PDF diffs use one byte card per side.
  - Any other bytes as a card with media type, byte length and SHA-256 prefix and Save a
    copy…, which writes the bytes the card describes to a place the user picks. A byte diff shows one such
    card per side.
- Raw HTML in a rendered Markdown document is read, never run (`MarkdownPreview.Html.cs`). `<img>` loads
  an http(s) or worktree-relative source at its stated width and height, centered or sent to a side by its
  own `align` or an enclosing `<p>`, `<div>` or `<center>`; `<picture>` shows its `<img>`; `<details>`
  is a disclosure titled by its `<summary>`, open when it says so, whose body may be ordinary Markdown
  between the opening and closing tags; headings, emphasis, code, links, line breaks and rules map to
  their native forms. Script, style, embedded documents and scripted or `data:` sources are dropped with
  their content, and text inside any other tag shows as text.
- HTML tables in rendered Markdown (`MarkdownPreview.HtmlTable.cs`) follow GitHub's sanitiser and reuse the
  Markdown table look and the `<img>`, link and `<br>` rendering. Read: `table`, `thead`, `tbody`, `tfoot`, `tr`,
  `th`, `td`, `caption`, `col`; `align`, `valign`, `colspan`, `rowspan` on cells, `width` (pixels or percent) on
  `td`, `th`, `col`, `table` and `img`. Everything else (`style`, `class`, `id`, event handlers, `border`,
  `bgcolor`) is ignored, script, style and frames are dropped, and text of unknown tags is kept. A cell is raw
  HTML, so Markdown in it stays literal until a blank line ends the HTML block, as in CommonMark and on GitHub;
  blocks after a blank line render as Markdown inside the cell and the table continues to its `</table>` across
  blocks. A pixel width on a cell or picture is honored and lifts the 360-pixel text wrap, so a picture beside
  text keeps its stated width; a percentage width shares the remaining width and turns off horizontal
  scrolling. Limits: nesting 20 tables (deeper ones show their text), 2,000 rows, 200 columns, 20,000 cells;
  spans are clamped to them. Known deviations: cells are vertically centered by default and `th` is left
  aligned; `<picture>` shows its `<img>` (no light/dark `<source>` choice); `align`/`valign` on `tr`,
  `thead` and `colgroup` are ignored; text and picture selection inside a table is per block, as for
  `<details>`; a table split by blank lines is not regrouped in a rendered diff focus.
- A rendered Markdown diff focuses on its changes (`DiffFocus`). A top-level block changed when the
  positional alignment of the two documents' blocks by source text finds it no counterpart, so an identical
  block elsewhere cannot vouch for it and a change that earns no mark (a ticked checkbox, a list's start,
  a code fence) still counts. Two unchanged blocks stay visible on each side of a change; a longer
  unchanged run collapses behind one button naming the count and the last heading it hides, and a run of
  one is never hidden. The same rule applies to the items of a changed list when an item changed; items
  keep the number they have in the whole list, and a list that differs only in its own attributes, like
  tables, quotes and nested lists, renders whole. Expanding is one-way; the expanded runs are the tab's
  view state for that renderer and survive a refresh only while the run still starts at the same
  position. A merge in which no block changed shows a notice pointing at Source and one expander instead
  of an unmarked document.
- A diff Git reports as binary (a "Binary files" notice and no hunks) is described by its sides' host
  metadata rather than by its path. Bytes are fetched off the UI thread and used only while their hash
  still matches. When the file changes under the open tab the pane re-reads the sides and redraws if their
  hashes moved, keeping the tab's view and its state. HTML is text and shows as a source diff, so
  repository script never runs.

- A file or diff tab picks its view from what the content is, not from a per-pane format switch: Markdown
  ranks its document view above source (`MarkdownPreviewBody`, and the rendered merge in `DiffView`), and
  every other text file falls back to the code view (`CodeDocumentView`, the source diff).
- The Markdown renderer owns Preview, Source and Split, its outline and Find. Its source is the same
  editable buffer used for saves and close prompts; appearance and file reloads retain that buffer and
  the reader's mode and position. The generic renderer toggle does not duplicate its Source control.
- The view toggle exists only when a resource has more than one candidate view. Split | Inline, hide
  whitespace and copy are shown only while the selected view supports them, so no control promises
  something the view cannot do. View choice, layout and whitespace are independent per-tab state.
- Unchanged context collapses around a change at Git's own three-line default, so a diff shows what
  `git diff` would.
- A commit-scope diff is historical: it never offers an action that mutates the working tree.
- Reverting from a diff tab. A diff whose modified side is the worktree (All changes, Uncommitted, Branch
  and untracked files; never Staged or a commit) shows Revert file in its header, and on macOS each change
  block of a source view carries its own Revert on the block's first row, on the modified side when split.
  A block is a run of added and removed lines with its line span on both sides; a file that is all added or
  all deleted has no block, only the file. Buttons follow the editor as it scrolls and are created when
  their row first comes into view. tereditor has no Ask agent action beside them. The rendered Markdown view
  and the other-platform text fallback offer Revert file only. The controls show only while the connected
  host reports `HostProtocol.ChangeWritePath` (`SharedState.Supports`): they are absent until the handshake
  answers, go while the host is disconnected and return in place, and the Undo action is offered under the
  same gate.
- A revert is checked against the content the tab rendered: at the click the window reads both sides and
  the diff again, and only if that diff is the one drawn does it send the sides' hashes with the request
  (`RevertChangeAsync`); the host refuses if either side moved since. A stale view, found by either check,
  reloads with the toast “This file changed since you opened it — review the new diff” instead of reverting.
  Success shows “Reverted hunk in {name}”, “Reverted {name}” or, for a new file, “Moved {name} to the trash”
  for eight seconds with an Undo action (`UndoChangeAsync`, expecting the content the revert left). A
  receipt the host no longer holds says “This change can no longer be undone — the host no longer holds
  it”; any other refusal is an error toast titled with what failed. Git and open diffs refresh afterwards.

## Review

The tool summarizes the changed-file count on the current branch, offers Show Changes (which reveals or
restores Files and selects Changed) and, through the repo hosting registration (W28, `ReviewPullRequestHost`), hosts the branch's pull
request section contributed by the repo hosting provider that owns the remote ([GitHub](../Tereditor.Plugins.GitHub/SPEC.md)
today): a deterministic host flow of push plus the provider's calls (see Git.SPEC.md). The slot is empty, and only
Show Changes remains, while no provider is enabled or recognizes the remote. The bullets below describe that
section, whose code lives in the plugin's UI half. Upstream hangs this flow on its plan pane; tereditor has no plan, so it lives here and the
description comes from the host's draft (branch name and commit subjects).

- The open pull request is one state per workspace and branch, first looked up when the panel is drawn for
  that branch (the host's 60-second cache allowed), so startup never waits on the provider. Window activation with
  the panel built and every submit re-read it fresh. A lookup superseded by a newer one, by a submit's answer
  or by a branch switch is dropped; a failed lookup reads as no pull request.
- A pull request line shows the branch's request in any state (`PR #N`, `Draft #N`, `Merged #N`, `Closed #N`) with its title, a checks glyph and the review verdict, edited in place; the chip links out to its URL through the system browser. It is absent until the lookup answers and when there is none, and the section grows downward only. Ready for review, Merge PR, Reopen and Delete remote branch sit beside the primary action.
- Without a pull request the panel offers Open PR and Open draft PR. Either fetches the draft (a failure
  toasts “Couldn't prepare the PR”) and opens the compose dialog with editable Title and Description; only
  its submit pushes. The submit reports whether the title was touched, is disabled for a blank title and
  reads `Pushing…` while it runs, during which the dialog cannot be closed. The dialog closes on success and
  stays open with its edits on a failure (“Open PR failed”); canceling forgets them.
- With a pull request the action reads Push updates, `Push updates (N)` and primary-filled with “N new
  commits aren't in PR #N yet” when the lookup reports unpushed commits. Unlike upstream it goes through
  the same dialog, titled Push updates and warning that the description overwrites the open PR's: the only
  source for a silent refresh here would be the regenerated commit list, which must not replace a
  hand-written description unseen.
- A lookup reporting commits behind is a sync conflict, not a force-push cue, and takes precedence: the
  action reads Branch diverged, the panel explains that a plain push cannot land and force-pushing would
  drop the remote's commits, and the action copies `git pull --rebase origin <branch>`. The command is offered
  only for a branch name that is inert in every shell (`[A-Za-z0-9][A-Za-z0-9._/-]*`); any other name gets the
  instruction as text and a disabled action.
- Every outcome toasts: PR opened, PR updated, Branch pushed (an origin no provider owns, or the compare page, which
  opens in the browser), and separately how many uncommitted files stayed local.
- A fixable setup gap opens guidance instead of a toast: a push that could not authenticate, or a compare
  result naming a provider tool that is missing or unauthenticated (GitHub CLI for GitHub), with copyable commands for the host's platform
  (generic ones for a remote host, whose platform the client does not know), the compare page as an action
  and Try again, which resubmits the last edited title and description rather than a regenerated draft.
  Taking the compare page ends the flow.

## Browsing: preview versus keep

Each center group has one preview slot; its tab title is italic. Single-clicking a file, spec or change row,
or following a rendered-document link, opens into the last-focused center group as preview. Double click
keeps; clicking an already selected preview keeps; the tab menu offers Keep open. A preview replaces only
that group's slot. Opens single-flight per workspace and path: a double click composes preview then keep into
one final placement. A per-group navigation clock captured at request time lets a slow read lose to later
navigation, while a deliberate keep still commits; if the destination group disappeared the open reroutes
to the current focus.

## Live refresh

For local and remote hosts the window subscribes to host-owned filesystem watching of the workspace
plus the repository's refs, every worktree's `HEAD` and the index (Files.SPEC.md, Change notification). The
host coalesces bursts (flushing at least once a second during a storm, within half a second for a repository
change), and the window refreshes the Files tree, the Specs tree when a
spec changed, open documents and the Git snapshot. A repository change made anywhere (another worktree, an
agent's terminal, an outside terminal) therefore updates Changes, the branch name, ahead/behind, Review and
Git Graph together, and a window taking focus asks the host to verify the refs for changes a watcher missed. Every refresh is stamped with the project request, so an answer that arrives
after a switch is dropped. Refreshes preserve view state (expansion, selected rows). A diff tab whose file
left the change set stays open: once its two sides are identical (an out-of-band commit, a revert) it says
“No differences between the two sides.” in place of the diff and withdraws Revert file, and a diff that can
no longer be read (an untracked file that was deleted) keeps its last content. The Changes list is where the
disappearance shows.

## Get right

- Startup restores routing and visible documents first; Git snapshots, spec indexing and folder reads load
  progressively and must never block opening accessible files (AGENTS.md startup rules).
- A panel never optimistically applies a host-state change: rename, close, recents and labels converge on the
  broadcast.
- Menus opened from a hidden trigger are placed against the trigger, not the pointer, so keyboard and pointer
  paths agree.

## Not built

- Scroll-offset restoration across file/diff renderer detach and attach for delayed content. An
  offset that the new scroller cannot yet hold stays pending until content grows or the user scrolls;
  switching away first saves that pending offset rather than the temporary clamped value. The rendered
  Markdown view and its source save their position in the tab's renderer view state; the pending-offset
  rule and the other views are not built.
- The Changes tree shows a folder's `+N −M` aggregate only while the folder is collapsed (an expanded folder's
  children already carry the counts); the folder rows always show it. Project and Changes tree rows also still
  use a fixed 28px height rather than the 22px side-pane row role.
- CI status beside the pull request chip.
- In pull request setup guidance: a Run action that executes a command in a new workspace terminal, git's
  own error text for a push that could not authenticate (the host reports only that it did) with the
  host-key hint derived from it, and host-platform commands for a remote host.
- A shared searchable branch combobox for the comparison target; the Changes pill uses a tree menu:
  Local contains branch path folders, Remote contains configured remote names and branch path folders.
  Leaves display the final path segment, retain the full ref for selection and tooltips, and mark the
  selected target. Empty groups and remote HEAD aliases are omitted using the host branch catalog.
- The full review surface: per-file accordion, comment lifecycle, selection-triggered commenting in
  editors and rendered previews, tab review flags and send actions.
- Chat deep links into Changes and Specs.
- PDF page-pair diffs; PDF file preview is available in core.
- A sanitised HTML preview: HTML opens as source only.
- Moved array elements in a JSON diff (they show as removed and added), free picture zoom and panning by
  gesture, and review anchors on any format view.
- Text wrapping around a floated picture in rendered Markdown (a floated picture is placed at its side
  on its own line), and raw HTML lists and inline styles, which show as their text.
- In a rendered Markdown diff, a `<details>` whose body Markdown splits across blocks is not regrouped
  into one disclosure, and a list is compared item by item only when both documents have the same number
  of top-level lists (otherwise an item counts as changed when it carries a mark).
- Live refresh for remote hosts.

Settings › Host offers a dedicated Tailscale client instance; plugin-owned Settings › Tailscale shows
verified pairing requests and remembered-device revocation. See
[Tailscale](../Tereditor.Plugins.Tailscale/SPEC.md).


### Local browser connection consent

A local browser can request access without copying a session token. The owning app presents
Allow/Deny with the exact requesting Origin and the scope of access. Deny has initial keyboard
focus; Escape, closing the prompt, browser cancellation and listener shutdown never grant access.
The prompt uses the compiled local-browser fields inside the shared dialog frame and is owned
by the current app window or its visible dialog. Settings › Host lists approved origins and offers
Revoke access; credentials are never displayed there. This is ephemeral listener management,
not a persistent host setting or a remote-client approval surface.

Plugins settings preserves colored plugin assets. Claude and Discord use their brand colors in this listing; neutral marks use the current text foreground. This presentation does not change plugin activation or other workbench icons.

The Java/Kotlin provider selector applies to every project on the connected host, and open Settings follows shared changes without replacing its page. Provider-specific project JDK, installation and importer configuration remain workspace-scoped.

The Agent pane (`agent`, rail icon robot) holds every agent's configuration: chips for the enabled and usable agents, where each ACP agent is its own chip with its own name and icon beside Claude Code, Pi and omp (one row that wraps; no dropdown, no second row), and the tabs Context, Settings, Capabilities and Account. A plus button after the chips opens Settings › ACP to add an agent. Plugins fill the tabs; Plugins/SPEC.md has the follow rules. It is one control per window and a workspace switch retargets each agent's content like the Language pane below. Its tab strip scrolls horizontally when narrow without a visible scrollbar. With no usable agent it says so and points to Settings, Plugins; with ACP on and no agent set up yet it says so and offers "Add an ACP agent". Every layout preset seats it in the upper right rail group, after Specs and Files (after Review in the review preset), where the former Claude Code, Codex and Pi panes were opened. When the focused tab is a session or chat of an agent, that agent's content describes that session (its terminal key or chat), not the first shown one.

The Language pane is one control for every workspace and project of a window: a switch calls its `Retarget`, which drops the old workspace's inventory, rows, added or expanded servers, status line and plugin-slot sections, cancels its requests (the pane's lifetime is replaced, so replies are rejected), closes its settings windows and reads the new inventory at once. Configuration views are kept per workspace and server, so an unsaved draft stays with its workspace and returns with it, and is never saved into another; views of workspaces that no longer exist are dropped.

Each language-server configuration view also offers a project-wide start-before-agent checkbox. It saves immediately and does not alter workspace settings; see [language services](../Tereditor.Host.Core/Language/SPEC.md).

The Settings navigation column is 224 wide. A section label takes the row after its icon and ends in an ellipsis when it does not fit, with its full text as a tooltip; the icon, label and highlight never pass the item. `--settings-navigation` checks it.

Settings names its language-service category “Code Intelligence”. Server rows abbreviate “Language Server” and “LSP” to “LS” in display names and convey runtime status only with the left-hand vector mark or spinner, with a status tooltip and accessible name. Error and configuration details and actions remain visible. Protocol names, server identifiers and acquisition metadata retain their original spelling.
