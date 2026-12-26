---
id: submodule-host-state
type: submodule-design
status: active
title: Host state — projects, settings and persistence
parent: module-host-core
---

# Host state — projects, settings and persistence

## Responsibility

The state every client of one host shares: the open project list and recents with their records and display names,
shared settings, keymap presets, workspace display labels and unread marks, each workspace's creation base and
re-pointed review target, the workspace registry, plugin settings namespaces and roots, the plugin roster, terminal
agent records and titles, and the host's platform and home folder. `HostStateStore` implements `IHostStateService`
(contract in `Tereditor.Host.Abstractions/HostState.cs`): it reads, validates, persists and broadcasts complete
snapshots.

The workbench frame, per-workspace document placement, group limits, bottom
alignment, selection, focus and last location are frontend-local and never reach this store.

## Boundary

- Owns: `state.json` in the store's directory (none means memory only), `HostStateChange` application,
  normalization and migration of loaded state, and the watcher channels.
- Supports reading snapshots, atomic batches of changes, and subscriptions to state and lifecycle
  updates. Workspace removal raises `WorkspaceRemoved` so the composer's terminals and other resources end with it;
  persistence errors remain available to the caller.
- Forbidden: storing frame or view state, workspace resources or window identity; reading old layout
  snapshots.

## Persistence

- Local state lives in `~/.tereditor/state.json`; the first launch seeds it once from the profile's
  pre-host fields, which the UI clears only after the file is written (`StateMigrated` in the profile). A remote host
  uses `TEREDITOR_STATE_DIR`, default `~/.tereditor/host` on its machine. Tests use isolated directories.
- Writes go to a temporary file and are moved over the original. A failed load or save is reported
  through `LastError` and never discards the in-memory state; a corrupt file starts from defaults rather
  than blocking the app. A browser tab's host sets `WriteInBackground`: the newest snapshot is written after the
  change's locks are released, so there a change can be published before it is on disk.
- The workspace registry is persisted with the rest. `ChangeWorkspaces` rewrites it atomically, keeps
  each project's Default workspace first and drops the label, unread mark, bases and creator of a record that
  leaves. Loading keeps only well-formed records, one per id and path ([Workspaces.SPEC.md](Workspaces.SPEC.md)).
- A change is computed from a snapshot with no lock held, then saved and published only if that snapshot is still
  current; otherwise it is computed again. The validator, the dependency cascade, `ChangeWorkspaces` and
  `UpdatePluginSettings` callbacks, the predicates of the removal calls and the folder probes therefore run with no
  lock held, may run more than once for one change (the last run counts), and must not change the state; one that does
  is refused. One lock orders changes and covers only their file writes, so reads and watchers never wait for a disk.
  A second lock covers only the snapshot's swap and the watchers. A persisted change is on disk before any watcher
  sees it and before the call returns; watchers see every revision in order (a visible watcher that falls behind skips
  to the latest). One whose language settings cannot be written is not applied.
- After each published snapshot the store pushes the lifecycle events of its difference to
  `WatchLifecycleAsync` subscribers: projects opened and closed, workspaces created, updated and removed.
  The stream replays nothing, so a subscriber that needs the present state reads the snapshot.
- Host-state stream waits continue without capturing their caller's synchronization context. A plugin runtime may
  register its observer synchronously before activation, then cancel and drain it while a UI thread is synchronously
  tearing down a window; host observation must not wait for that UI thread. `--watcher-hygiene` checks activation,
  state updates, the lifecycle stream and cancellation from a recording synchronization context.
- Settings in the file that this host does not know are kept verbatim and written back on every save, so
  an older host does not erase a newer host's settings. Which settings it knows comes from `HostJson`'s
  metadata for `HostSettings`, not reflection. Mutation keys remain closed; new keys require
  protocol-version gating by clients.
- The file's JSON comes from source-generated metadata (`HostJson`), never reflection, so the host can be
  published as NativeAOT; the bytes are those the reflection serializer wrote (PascalCase names, enums as
  numbers, nulls written, indented), pinned by the `--persisted-json` goldens. Generated deserialization gives
  an absent init-only member its type's default, so a settings property with a default (`HostSettings`) is
  settable rather than init-only: a file from an older host still reads every default.
- `installation.json` beside the state file holds the directory's identity (`Installation.EnsureIn`,
  surfaced as `HostStateStore.InstallationId`): a UUID created exclusively on first use, so racing first
  launches agree on one id. A malformed file is reported and never replaced; a memory-only store has none.

## Migrations on load

Each runs while the store opens and writes its result in the same save, so it runs once. The wire shape does not
change (plugin ids are data).

- The old `file-icons` plugin namespace becomes the `FileTypeIconsEnabled` setting, unless the file already sets it.
- The `air-governance` plugin namespace moves to `air-gateway`, unless an `air-gateway` namespace already exists.
- Air Context's pre-plugin state (`ContextWorkspaces`, the `AirContextHidden` setting and its CLI storage) moves into
  the plugin's own state; a profile that used it gets the plugin enabled, a hidden one disabled, and an explicit
  `enabled` already stored wins.
- The old `TerminalMemory` setting moves member by member into the Processes plugin's namespace, unless the plugin
  has its own value.
- Disabled language servers and the Java/Kotlin provider choice migrate as the
  [Language SPEC](Language/SPEC.md) describes.
- `vertical-tabs`, `tabs-in-projects` and `group-workspaces-under-creator` are nullable only until the first load:
  an absent value takes the embedded desktop profile's value passed to the constructor, otherwise false. A stored
  value always wins, including false, and nothing is written when the values did not change. This does not depend on
  the profile's `StateMigrated` marker.

## Projects

- A project is identified by its absolute root path. `project-open` puts an unknown project first and
  removes it from recents; `project-close` moves it to the front of recents (at most 10) without touching
  the repository or its worktrees. Closing or forgetting a project ends its workspace terminals, including detached
  sessions, and stops its language servers; `project-forget` drops it from the open list.
- Every open or recent project has one `ProjectRecord`: a UUID, a readable slug (lower-case name with runs
  of other characters as one dash, `-2`, `-3`… on a clash) and `lastOpened` in Unix milliseconds. Opening
  mints the record or advances `lastOpened`; closing keeps it, so identity survives close and reopen, and
  it is dropped only when the project leaves both lists. A state file without records gets them minted and
  written on load. The open list keeps newest-first order because an opened project goes to the front.
- A client path is resolved on the host (`ProjectPaths.Resolve`, used by `OpenProjectAsync` and
  `InspectProjectPathAsync`): `~` and `~/…` are the host user's home, anything else must be absolute, and
  a relative path is refused rather than resolved against the host's working directory.
  `InspectProjectPathAsync` classifies the folder before a client acts: `Repository` (inside a working
  tree), `Initable` (a plain folder), `Missing` or `NotDirectory`. The picker flow refuses the last two
  before opening anything.
- A plain folder opens as a project directly, with no Git required: it is its own root and its Default
  workspace is the only one it has. A folder that later gains a `.git` is a repository on its next open.
- `project-open` of a folder that is a linked worktree of an open project is refused as
  `HostErrorCode.AlreadyOpen`, read from the workspace registry and the folder's `.git` file without
  running Git. The code reaches local and remote clients alike; a worktree whose project is not open may
  still be opened on its own.
- Recents, open projects and their workspaces are filtered against the host filesystem whenever a snapshot
  is read: a path that no longer names a directory (missing, or replaced by a file) disappears, while
  permission or other filesystem errors keep the entry. The projection never changes the stored lists, so a
  restored folder returns. Plugins watch the stored lists (`WatchStoredAsync`), so a hidden workspace is not a removed
  one to them.
- A host with terminals looks at every open project's folder, and at its workspaces' folders while the
  project's is there, every 3 seconds (`HostStateStore.Folders.cs`). A folder missing on every look for 10 seconds
  counts as deleted: its shells and MCP identities end (a project's with all its workspaces', detached ones included,
  as on a close), its language servers stop with the reason "its folder was deleted", the host logs it once, and the
  first attached tab carries a "Closed <name>" notification, which a client shows as a terminal
  notification. A folder back within the grace is untouched. Nothing on disk is deleted, and the stored
  entry, its terminal tabs and its plugin data stay: a removed entry would read to plugins as a removed
  workspace, and a deleted folder cannot be told from one on an unmounted volume safely. When the folder
  returns, its workspaces may start language servers again (a project's autostart ones start), and its
  tabs open fresh shells. A folder on a volume that is no longer mounted is not deleted: the host remembers
  the mount each folder was last seen on and waits while that mount is gone; a folder it never saw counts
  only when its parent folder still exists. A folder deleted together with its parent before the host saw
  it is therefore left alone.
- A missing folder is a known state, never an exception. The projection that hides missing projects, recents and
  workspaces looks at each folder without throwing and remembers a missing one for 5 seconds (`FolderProbe`), so
  reads of the state cost it no file system call. The 3-second look, opening the folder and listing its workspaces
  look again at once. Listing the workspaces of a missing project answers with none (one broadcast on first
  detection), and change totals for a missing worktree are none: neither starts Git. `--case missing-projects`
  counts Git runs, exceptions and folder looks over 300 reads.
- An idle host asks Git only read-only questions and raises nothing. After its first refresh, the workspace listing, the
  snapshot, the branch list, the branch status and the change totals over a normal repository, one without commits, a
  plain folder, a bare repository, a detached HEAD and a linked worktree throw no exception and start the same bounded
  number of Git runs on every pass; reading the state starts none. `--case idle-git` prints the commands and exit
  codes it answered as results and each exception by call site. A superseded rail totals refresh starts no further read.
- Project display names (ThinkRail #764): `project-label` stores a name for a project root in `ProjectLabels`,
  persisted and kept across close and reopen; the path, project record and worktrees are unchanged. The host collapses
  whitespace runs and trims, and rejects a name outside 1 to 100 characters or with control characters; the folder
  name clears the label. `HostState.ProjectName` is the shown name. Remote clients receive it as `StateReply`
  member 24.

## Workspace labels

`workspace-label` names a workspace for display; an empty label or the folder name clears it, and a NUL is refused.
The first agent title may fill an unnamed generated managed workspace label through the workspace tool
(`SetInferredWorkspaceLabel`): the write checks, in the same step that applies it, that no manual label arrived in
the meantime, so manual labels always take precedence. The workspace tool owns the corresponding initial branch
rename ([Workspaces.SPEC.md](Workspaces.SPEC.md)).

## Unread workspaces

Ported from ThinkRail #770 onto tereditor's own unread model: the unit is the workspace and the sources are the agent
terminals. `UnreadWorkspaces` maps a workspace path to the strongest reason it is unread: `blocked` (an
agent waits for input), `failed`, `done`, or `manual` (marked by hand); `workspace-unread` never replaces a stronger
reason with a weaker one. It is persisted, sent to remote clients as `StateReply` member 25, and dropped with the
workspace's record.

- A plugin's attention notification (`AttentionNotification.Reason`: `blocked`, `failed` or `done`, empty counting
  as done) marks its workspace unread unless a focused window of that client shows it. Every client may report the
  same result; the change is idempotent.
- A focused window that shows the workspace (on mounting it or on activation) sends `workspace-read` with `seen`,
  which clears every reason. Mark as read by hand clears any reason but `blocked`, which only seeing the workspace
  clears.
- Mark as unread on the shown workspace holds in that window until the user leaves it and comes back, so it is not
  read again on the next activation. Another client showing it may still read it; that is accepted, as upstream.

## Workspace review targets

- `WorkspaceBases` is creation provenance: the host records the base ref when it creates a worktree from
  anything but `HEAD` (`RecordWorkspaceBase`), and no client change touches it. `WorkspaceDiffBases` holds a target
  re-pointed away from it (`workspace-diff-base`); `HostState.DiffBase(path)` is the override, else the base, else
  empty.
- Re-pointing to an empty ref or to the creation base removes the override rather than storing a copy. A
  ref must pass the ref-shape check ([Git.SPEC.md](Git.SPEC.md)) but need not resolve. Both entries persist,
  are dropped with the label when the workspace's record leaves the registry, and entries with an invalid
  path or ref are dropped on load. The creation base is kept apart from the record's `BaseBranch`, which
  always names a branch: a workspace cut from `HEAD` has a `BaseBranch` and no review target.
- `TereditorExcludeDeclined` (`tereditor-exclude-declined`) lists absolute project roots whose user chose to keep an
  untracked `.tereditor` in the repository; it is persisted, idempotent and sorted, and invalid paths are dropped on load.

## Settings

- Converge on broadcast, no client optimism. `ChangeAsync` serializes batches and validates them before it acts.
  Project shutdown runs next; the changes are then applied to the state as it is by then, persisted, assigned a new
  `Revision` and published to every watcher, the initiator included.
  A control keeps showing the host's value until the broadcast arrives. A change that leaves state equal
  publishes nothing.
- Setting updates (`setting`) accept a closed set of keys and validate their values before publishing the batch; an
  invalid value, an unknown setting key or an unknown change kind rejects the whole batch before persistence or
  broadcast. The typed change list replaces upstream's object-shaped partial update, so arbitrary JSON payloads are
  not a separate mutation surface. A loaded value outside its range falls back to the default without discarding valid
  siblings.
- Watchers receive the current snapshot on subscribe and only the latest one when they fall behind,
  because every snapshot is complete.
- Several booleans whose default is on travel inverted on the wire (`…Disabled`, `…Off`, `…Hidden` members of
  `SettingsMessage`), so a host that predates them reads as the default. Replay size and undo time are always written,
  so zero differs from an older host.

The keys:

- Appearance. `theme`, `system-light` and `system-dark` are opaque theme ids: availability and resolution belong
  to the UI. `theme-mode` is `fixed` or `system` (default `system`; any other loaded value reads as `system`). A batch
  that changes `theme` without naming a mode switches the host to fixed mode, so a client that predates modes still
  sees its theme applied. A system pair with only one side is malformed and loads as no pair. `accent` is empty, a
  lowercase slug or `#rrggbb`, opaque like theme ids. `agent-icons-colored` (default off) draws agent icons that have
  brand colors in them instead of the text color. `file-type-icons` (default on) and `file-type-icon-style` (`plain`
  stored as empty, `colored`, `material`, or `hidden` for no icon when the toggle is off) choose the file-type icons.
  `window-decorations` (`auto` stored as empty, `client` or `system`) is how Linux clients frame their window; other
  clients ignore it.
- Line widths. `file-width` and `markdown-width` accept whole numbers 40–240 (zero is the client default);
  `file-bounded` and `markdown-bounded` are booleans, default on.
- Editors. `editor-tab-width` 1–8 (default 4), `editor-line-numbers` (default on), `editor-indent-tabs` (off),
  `editor-detect-indent` (on), `editor-zoom-gestures` (on), `editor-soft-wrap` and `diff-soft-wrap` (off: file
  editors and diffs wrap at the pane edge when on), `editor-font-family` (an opaque family name of at most 200
  characters without control characters, trimmed; empty is the client's bundled font) and `editor-line-height`
  (10–20 tenths of the natural line height; zero is the default of 10).
- Terminals. `terminal-replay` 0–1024 KiB (default 64; a loaded value is clamped). `terminal-undo-close` 0–600
  seconds (default 5; zero disables undo; clamped). `terminal-keep-after-exit` (default off) keeps an exited shell's
  tab with its exit notice instead of closing it like Ghostty. `shell-integration` (default on) loads shell
  integration into shells started from then on. `terminal-notifications` (default on, Ghostty's
  `desktop-notifications`) lets programs raise desktop notifications (OSC 9, OSC 777, OSC 99).
  `terminal-option-as-alt` (default off, Ghostty's `macos-option-as-alt`) makes the macOS Option key an Alt.
  `bell-features` is a comma-separated subset of `system`, `attention` and `title`, or `none`, stored in that
  canonical order; the default `attention,title` is Ghostty's, and an empty or unknown value reads as the default.
  `terminal-hidden-chips` is the comma-separated ids of the terminal chips the user hid (`model`, `env/env-mise`),
  opaque to the host and stored distinct in ordinal order; an id longer than 128 characters or holding a control
  character rejects the change, and such a loaded value reads as empty. See
  [Terminals.SPEC.md](Terminals.SPEC.md).
- Layout. `vertical-tabs` and `tabs-in-projects` are legacy tab-mode fields kept for compatibility; clients store
  them but they select no layout (tabs always live in Projects, see [UI State SPEC](../Tereditor.UI/State/SPEC.md)). `group-workspaces-under-creator` (default off)
  lists a workspace under the terminal or chat that created it in every client's Projects.
- Language services. `lsp-enabled` (default on; turning it off suspends the servers), `java-kotlin-provider`
  (`standard` or a server that replaces others), `language-server:<id>`, `language-tool:<program>`,
  `language-limits` (JSON) and `custom-highlighting` (a JSON array of at most 64 TextMate grammars with their file
  patterns) belong to the [Language SPEC](Language/SPEC.md).
- Forge choices. `forge-choice` (protocol 34; `HostState.ForgeChoices`, project root to `plugin id|remote name`, or `plugin id|path:remote name` for a submodule, see `RepoHostRemoteId`): the repository the Forge
  pane shows for a project with several. Empty forgets it; a value whose parts are not a plugin id and a safe remote name is refused.
- Syntax picks. `file-language:<absolute path>` (protocol 33; `HostSettings.FileLanguages`, a JSON object of path to grammar
  scope or `plain`) remembers the syntax the user chose for one file in the editor's strip; an empty value forgets it. At most 500 files:
  past that the first path in sorted order is dropped. Paths must be absolute and names at most 200 characters without control characters.
- Other. `notifications` (default on) is the master toggle for clients' away notifications. `serve-on-start`
  (default off) makes an app with an embedded host start serving it at launch (see the Remote module).
  `developer-mode` (default off, protocol 31) lets the host run the external plugins the user turned on, each in a
  plugin process of its own ([Plugins](Plugins.SPEC.md#no-external-code)); a change schedules a reconcile.
  `extra-path` (default empty, protocol 32) lists folders the host searches for tools after the login shell's `PATH`,
  one absolute path per line, at most 32 of at most 1024 characters, trimmed and distinct; a relative or control-bearing
  folder rejects the batch. A change reaches the tool `PATH` at once ([Host core](SPEC.md)). The `tool-path-refresh`
  change (protocol 32) leaves state as it is and makes the host ask the login shell again.
  `onboarding-done` (default off; a store the checks' harness opens without a state file starts with it on,
  `HostStateStore.FreshOnboardingDone`). `changes-outline-width` is 0 (default) or whole pixels 160–1200, the Changes review's file tree width (loaded values outside it fall back to 0), `default-agent` is empty or a plugin id (`PluginIdentity.IsPluginId`; a
  loaded value that is neither reads as empty). `keymap` selects a preset (below).

## Keymaps

`HostState.KeymapPresets` holds custom presets (a name plus a versioned JSON bindings document the host only checks
for shape; ids and chords it does not know are kept) and `HostSettings.ActiveKeymap` the selection (a preset name;
empty is the built-in IntelliJ, and so is a name that no longer exists). The changes are `keymap-save` (create or
replace a preset, validated name, never IntelliJ), `keymap-rename` (the active selection follows) and
`keymap-delete` (deleting the active preset resets the selection), plus the `keymap` setting. A store without these
fields (an older profile) has no presets and IntelliJ active. The rules and the model live in
`Tereditor.Host.Abstractions/Keymaps.cs`; the UI spec ("Keymap") defines chords.

## Plugins

- `plugin-settings` (key: a plugin id; value: a JSON object merged member by member into that namespace,
  a `null` member removing one, or empty to reset it) and `plugin-paths` (value: a JSON array of absolute
  directories, replacing the list) persist with the rest of `state.json`. `enabled` must be a boolean.
- Before persisting, a touched namespace goes through the validator the plugin runtime registers
  (`PluginNamespaceValidator`); a refusal throws and the whole batch is rejected. Without one, or before
  the plugin's contract loads, a namespace merges unvalidated. Turning a plugin off also writes
  `enabled: false` into each transitive dependent's namespace (`PluginDependents`), touching no other, with a
  `suspendedBy` mark naming the dependency that took a running dependent down; an explicit switch clears that mark.
- Namespaces are kept as compact JSON objects, so a reloaded file and a fresh change compare equal; a
  stored namespace that is not an object, or whose `enabled` is not a boolean, is dropped on load.
- The roster (`PublishPlugins`) rides every snapshot and is never persisted. Publishing an unchanged roster publishes
  nothing.

## Terminals and agents

- `TerminalAgents` persist (`SetTerminalAgent`, `RemoveTerminalAgents`); a record whose workspace folder is gone is
  dropped on load.
- `TerminalTitles` persist beside them (`SetTerminalTitle`, `RemoveTerminalTitles`): at most one per terminal, with
  its source. A user rename (`terminal-title`, nonempty, at most 1000 characters) outranks an agent's `set_title`,
  which outranks the program's OSC 0/2 title; a weaker source never replaces a stronger one, so `set_title` after a
  rename keeps the user's name and says so. Program titles ride snapshots and broadcasts but are never persisted.
  Titles stored before sources existed load as user renames; a stored program title loses a leading status glyph on
  load, as the scanner does. All are sent to remote clients (`TerminalTitleMessage` member 4; an older host's titles
  read as user renames) and dropped with the terminal or its project. A window writes each title onto the tab that
  shows the terminal, on a broadcast and when a workspace mounts.
- `PendingEmigrations` holds each `workspace_emigrate` request awaiting the user (`RequestEmigrationAsync`); it rides
  snapshots and remote clients (protocol 12) and is never persisted. `terminal-emigration-answer` (`approve` or
  `deny`) removes a pending request and settles its waiting call; an unknown id changes nothing. `FailedEmigrations`
  lists approved moves whose relaunch failed, for clients to notify once. The creator of each workspace made through
  `workspace_create` persists (`WorkspaceCreators`) and rides snapshots and remote clients (`StateReply` member 33),
  dropping with the workspace, so clients can group by it. See the [Workspaces SPEC](Workspaces.SPEC.md).
- `ResumeOffers` lists revived agent tabs whose session was not resumed on its own; `terminal-resume-answer`
  (`resume`, `fresh` or `quit`) answers one from any client. `GuardNotices` holds each tab's memory guard banner;
  `terminal-guard-dismiss` dismisses it for every client up to the notice the client showed, so a newer notice stays.
  Neither is persisted. See [Terminals.SPEC.md](Terminals.SPEC.md).
- `OwnedProcesses` lists the processes agents reported with `owned_process_report` (terminal, pid, description); it
  rides snapshots and remote clients (protocol 16), is never persisted in `state.json` (the registry keeps its own
  file) and follows `PtyTerminalService.Owned`. See [Terminals SPEC](Terminals.SPEC.md#owned-processes).
- Language-server state (`WorkspaceLanguages`, `ProjectLanguageAutostart`, `ProjectLanguageHidden` persisted;
  `LanguageDeaths` and `ProjectLanguageFiles` live only) belongs to the [Language SPEC](Language/SPEC.md).

## Host facts

- `Platform` and `HomeDirectory` (the host's own user home, `Environment.SpecialFolder.UserProfile`) are set at
  snapshot time and never persisted. `HomeDirectory` rides as additive `StateReply` member 34 (empty is null): an older
  host sends none and a client then abbreviates no path. Clients show exactly that folder as `~` (see the UI Kit SPEC).
- `ToolPath` (protocol 32, `StateReply` member 36, never persisted) is the `PATH` the host runs tools with, where its
  first part came from (`shell`, `cache`, `registry` or `process`), the shell asked and why it gave nothing. Settings ›
  Host shows it with the `extra-path` box and Read again; an older host sends none and the page says it is too old.
- `ConnectedThroughTailscale` is per connection, not shared state: whether the receiving client reached the host over
  Tailscale.

## Get right

- One host, one truth: no window writes a local copy of shared state; it sends a change and applies the
  broadcast (`HostSync.cs`).
- Invalid paths (relative, empty, containing NUL) and blank or NUL-bearing text are dropped on load and
  rejected on change.
- Separate processes that share a directory are not coordinated; the last writer wins.

## Not built

- A `NotGit` refusal of a non-repository. tereditor opens a plain folder as a workspace on purpose (the
  startup root, and Git failure never blocks opening files), so refusing it needs a product decision; inspection
  already gives a client the classification, and the code already survives the local and remote adapters.
- Initializing a plain folder as a repository: inspection reports `Initable`, but no host call runs `git init`.
