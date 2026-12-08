---
id: submodule-ui-state
type: submodule-design
status: active
title: State — what is shared and what is remembered
parent: module-ui
---

# State — what is shared and what is remembered

## Responsibility

State has two owners. The host keeps values that every connected window should agree on. The app
profile keeps preferences and window arrangements for this installation. Each app subscribes once
to its host and gives all its windows the latest snapshot; that copy is never a second authority.

For example, renaming a workspace updates every connected client's project list. Rearranging a
window changes only that window. Choosing a terminal renderer affects this app, because another
client may have different rendering capabilities.

```mermaid
flowchart TB
    Change[User changes something] --> Kind{Who owns the value?}
    Kind -->|Workspace label or shared setting| Host[Save through the host]
    Host --> Broadcast[Complete snapshot to connected clients]
    Kind -->|App preference or window layout| Profile[Save in this app profile]
    Profile --> Local[Restore on this installation]
```

Saved project and Git-selection paths belong to the host. Profile validation
preserves absolute POSIX, Windows drive and UNC paths independently of the client
OS (`HostPaths.IsAbsolute`). A fresh profile prefers Metal texture on macOS and Skia
elsewhere; terminals off macOS always draw with Skia, whatever the profile says.

## Boundary

- Owns: `Profile`, `Preferences`, `WindowProfile`, `GitSelection`, `FilesTreeMemory` and their normalization
  (`ProfileStore.cs`); atomic profile writes; each window's `ToastQueue`; the one-time migration of pre-host
  fields into the local host's `state.json`; the shared-state subscription (`SharedState.cs`), its reconnect
  loop and the mirroring of snapshot settings into `Preferences`; the host connect link (`HostLink.cs`).
- `Preferences.GroupWorkspacesUnderCreator` stays in the profile file as the fallback for a host below protocol 25
  and as the seed of a new host's shared value; against a newer host the rail reads `GroupsUnderCreator`, the
  host's value mirrored into the non-persisted `HostGroupWorkspacesUnderCreator`.
- Forbidden: UI controls or dialogs; writing host-owned values locally as the source of truth; persisting
  derived snapshots such as commit catalogs or file listings; project-directory state (default user state
  lives in `~/.tereditor`; `TEREDITOR_PROFILE` overrides it for isolated checks).

## Ownership split

The [host state service](../../Tereditor.Host.Core/HostState.SPEC.md) owns shared settings (appearance mode,
theme and system pair, line widths, accent, file and agent icons, editor font, line height, indentation, line
numbers, soft wrap and zoom gestures, terminal behavior, notifications, the active keymap and its presets,
workspace grouping), workspace display labels, the open project list and recents, and workspace lifecycle.
`SharedState.Apply` mirrors the ones the UI reads from `Preferences` or process-wide statics (theme, line widths,
editor tab width and line numbers, accent, editor font and line height, zoom gestures, the active keymap,
grouping) on every snapshot, normalizing invalid values to defaults.
Tabs always live in Projects; the legacy host and profile tab-mode fields (`VerticalCenterTabs`,
`VerticalTabsInProjects`) are kept for compatibility and do not select a layout. Pane direction remains client-local.
Loading a window removes its retired bottom zone before validating the remaining frame.
Nonterminal document tabs from that zone move into the center; live terminal tabs return from
the host catalog without starting a second shell.
A window changes shared settings only through a request to the host and updates when the resulting
snapshot arrives, so every
window and client converges on the same values and a control keeps showing the host's value until then.
There is no optimistic write, pending queue or rollback. A rejected change is reported in the window that
made it.

Profile state (`profile.json`) holds this app's preferences: interface size, editor text size, page zoom (one
for the desktop frame, one for the phone pages), the terminal renderer, secure input for password prompts,
preview tabs, the default pane direction, and the Changes review layout, outline and outline tree choices. It
also holds rail expansion (`CollapsedProjects`), pinned projects, collapsed branch-picker remotes, per-workspace
Git target/scope/selected commit, the Files tree memory per workspace, the last merge choice per project,
plugin preferences, and one entry per open window: its frame (including its workspace views), its last location
and its terminal companions with their widths. Frame and group limits are window-local and never shared through
the host.

A save serializes the profile on the caller's thread and hands the text to a background writer that keeps only the
latest pending document, so a layout change on the dispatcher never waits for the disk. A write failure is reported
by the next save. A store opened on a path first waits for this process's pending write of it, and the process
flushes pending writes on exit; stores with a persistence callback (the browser) still call it directly.

The terminal renderer accepts `texture` (Metal) and `skia`; legacy `native` and unknown values normalize to
`texture`. It is app-local because rendering is a client capability, not host state.

## Shared-state subscription

```mermaid
sequenceDiagram
    participant A as Window A
    participant H as Host
    participant B as Client B
    B->>H: Subscribe or reconnect
    H-->>B: Complete current snapshot
    A->>H: Request a shared setting change
    H->>H: Validate and persist
    H-->>A: Complete updated snapshot
    H-->>B: Complete updated snapshot
```

A rejected change reports an error to the requester instead of broadcasting a new value.

Snapshots are complete. A client receives the current one on subscribe and again after every reconnect,
which is how it rehydrates anything missed while disconnected; there is no event log to replay. Local
clients receive in-process events; remote clients use a WebSocket RPC server stream. `Changed` is raised on the UI
thread with the previous and new snapshot so windows can diff what moved; `ConnectionChanged` reports
drops and re-establishment. `SharedState` reports both to the client's `HostConnection`, whose
`Generation` counts connections. A window remembers the generation it read its content under and, on a
newer one, retries a pending startup restore or subscribes to its mounted workspace's file changes again
and re-reads it, once per generation. A remote file watch that ends with its connection therefore stops
instead of polling; one that fails while the host stays connected still retries each second. A local
host constructed with an initial snapshot starts connected at generation 1 so the first window routes
without waiting. `Supports(introducedAt)` answers whether the connected host serves a feature from its
handshake; it is false before the handshake answers and while disconnected. The loop ends for good when the
service itself is disposed.

Each snapshot is normalized on the read side: unknown or malformed theme mode or pair falls back to fixed
mode retaining a valid opaque theme id, and invalid line widths, tab width and line height fall back to defaults.

Project and workspace membership follow the snapshot. A client whose project is closed elsewhere moves on
to the next open project's Home or Welcome; a background open never steals a window's location; a removed
workspace returns only the windows that showed it. Workspace selection history is per window and never
host state.

After each (re)connect the subscription asks the host for its handshake in the background and publishes it;
the version is cleared when the connection drops, and an answer from a superseded connection is discarded.
A window that sees a protocol version other than its own logs it and shows a non-blocking notice.

## Profile persistence

Loading is defensive: unreadable files yield a fresh profile with the error kept in `LastError`; missing
lists become empty; invalid frames reset that window to the default layout; paths must be fully qualified; Git
selections with a malformed commit fall back to All changes; out-of-range sizes and zooms are clamped or reset;
theme values from older profiles (`system` as a theme id) migrate to system mode. Saving writes a temporary file
and moves it into place, so a failed write leaves the previous profile intact; the window reports the failure once
while its live state stays usable. Legacy single-window fields are read into the first `Windows` entry and cleared.

The profile is read and written with source-generated metadata (`AppJson`), never reflection, in the bytes
the reflection serializer wrote; the `--persisted-json` goldens pin a legacy and a current profile and the
legacy profile's migration. The migrated shared fields (`Preferences.Shared`: theme, mode, pair and line widths)
stop being written once migrated, through a metadata modifier on the generated resolver. The other host-mirrored
fields (tab width, line numbers, accent) are still written, but every snapshot overwrites them.

Shared fields migrate once: `OpenState` seeds the local host's `state.json` from the profile's pre-host
fields and clears them only after the state file is written, so a failed migration never loses data. A
remote host keeps its own state in `TEREDITOR_STATE_DIR`. The local terminal service saves recorded screens
in the profile directory's `terminals` subdirectory, so `TEREDITOR_PROFILE` isolates them. At start it lists
them by name only; a screen's bytes are read when its session attaches, outside the service lock, so screens
nobody reopens cost no memory (`--memory-workload` measures it).

Plugins add profile fields. `PluginPreferences` holds a UI half's client-local preferences under
`<endpoint>|plugin:<id>:<key>`, so two hosts' plugins never share a value; the endpoint is `Workbench.Endpoint`
(`local` unless the composition names the remote endpoint). `WindowProfile.Companions` records, per terminal
(`<workspace>\n<tab key>`), the plugin companion open beside it in that window, and `CompanionWidths` the width
the user left it at.

## Host connect link

`HostLink` formats and parses the link a serving app shows as a QR code and a client scans:
`tereditor://connect?host=…&token=…`. A listener bound to every interface is named by this computer's first
non-loopback IPv4 address, since a client cannot dial the wildcard. Settings › Host uses it
([Panels/SPEC.md](../Panels/SPEC.md)).

## Location

A window's location (Welcome, Project Home or a workspace) is window-local intent, persisted in its
profile entry and validated against host state before it changes what the window shows. Validation
waits for the host's snapshot rather than treating an empty or disconnected state as absence. Only a
successful read that lacks the project or workspace falls back (workspace to Project Home, project to
Welcome); a timeout or disconnect keeps the remembered location and retries after reconnect. Superseded
project opens are canceled by a monotonic request counter so a late response never replaces a newer
location. Location is never shared between windows or clients; continuing elsewhere is an explicit action:
a serialized link, described with the window's Back/Forward list in [../SPEC.md](../SPEC.md).

A workspace that leaves the host's registry is tombstoned for the window's lifetime: its Git
selection, its place in the selection history and its view in the frame are dropped at once, an open of it
that was still in flight lands on Project Home instead of entering it, and leaving it afterwards writes no
selection back. The tombstone lifts when a workspace is registered at that path again.

## Tab view state

Each file and diff tab remembers its chosen renderer and that renderer's view state. The
window keeps them in memory by owning workspace and tab id, beside the loaded content and its metadata,
and drops them when the tab closes; they are not written to the profile. Writes name the owning workspace,
so a body that closes after a workspace switch still updates its own tab, and a write for a tab that no
longer exists is ignored. Only the renderer interprets its view state (picture fit and zoom, the image
diff's mode and position, a Markdown view's scroll offset or first visible source line, a rendered
Markdown diff's expanded runs, the folds a user opened or closed in a JSON tree or JSON diff). Choosing another
renderer drops it, and a late report from a renderer the tab has left is ignored. A tab that never chose
follows the best match, so a file that gains or loses a candidate view keeps working. Split or inline and
ignore-whitespace stay diff-only presentation held by the diff pane.

## Changes review state

Continuous review placement persists as a content-free Changes tab with its diff scope. The window
owns session-local viewed paths, content-keyed Keep decisions, active path, collapse overrides, collapsed
outline-tree folders, source layout/whitespace and per-section renderer state. Progress writes retain the actual
owning preview; keeping the final block updates hunk and file progress together. Closing a tab clears its session
state, and restoring a profile reloads scopes without persisting Git status or diffs. Stacked/One file
(`ChangesSingle`), the outline toggle (`ChangesOutline`) and its List/Tree choice (`ChangesOutlineTree`) are app
preferences shared across windows; historical scopes remain read-only.

## Toasts

Each window has its own queue of transient notifications, displayed oldest first. A toast
has a variant (info, success, error), a message, an optional title, an optional code-font value, an optional
countdown of its remaining seconds, its own duration and a list of actions. One link action (an Undo receipt) sits
beside the message; several, or any button-styled one (primary or
plain), share a row under it (the `.tereditor` exclusion offer, a plugin prompt). An asynchronous action disables the
toast's buttons while it runs, shows its failure inline under them, and dismisses the toast on success unless it is
marked as not closing. Without a duration, info and success end after five seconds and an error stays until
dismissed; a sticky toast (a plugin prompt) stays until dismissed or taken down by its owner. Pushing a notification
identical to a visible actionless one returns that one instead of adding
another. Actionable toasts are never coalesced, since their actions name different inverses, and the cap of
five evicts only the oldest actionless ones, so a receipt stays until its duration ends or the user dismisses
it. The queue is never persisted or shared between windows.

## Not built

- Pending review scroll restoration after delayed section sizing and session-local scratch drafts
  across section remounts; the current outer scroll restores its last available offset. Review authoring
  remains unported, so there are no section composer drafts to retain yet.
- A shared keyboard gate for shell commands and review's plain-letter shortcuts: an open modal owns
  keyboard input, and text-entry controls keep their letters. Review shortcuts must not intercept editor
  typing or terminal input.
- Routing the window's gesture notification (layout-canceled drags, removed workspaces, protocol mismatch,
  a vanished commit) and its error line through the toast queue; they keep their own single surfaces, so
  those messages are neither coalesced nor capped.
- View state for the code editor, the table and the notebook (their scroll position), and a JSON tree's scroll
  position; those views report none.
- Telling user intent from passive moves in the Back/Forward list: every move to a different location adds
  an entry, so a remote project close or workspace removal that relocates the window is recorded too. The
  observed location is not persisted as a link; the profile keeps its own last-location fields.

Browser profiles supply JSON read/write callbacks to `ProfileStore`; normalization and serialization
remain shared. Host-owned settings are still excluded after migration. Browser storage contains view
state only and never becomes a workspace filesystem.
