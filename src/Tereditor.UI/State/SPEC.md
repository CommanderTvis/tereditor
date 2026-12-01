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
OS. Fresh Windows profiles prefer Skia; terminal factories also select Skia for
profiles carrying a Metal preference from another platform.

## Boundary

- `Preferences.GroupWorkspacesUnderCreator` stays in the profile file as the fallback for a host below protocol 25 and as the seed of a new host's shared value; against a newer host the rail reads `GroupsUnderCreator`, the host's value mirrored into the non-persisted `HostGroupWorkspacesUnderCreator`.
- Owns: `Profile`, `Preferences`, `WindowProfile`, `GitSelection` and their normalization; atomic profile
  writes; each window's `ToastQueue`; the one-time migration of pre-host fields into the local host's `state.json`; the shared-state
  subscription, its reconnect loop and the mirroring of snapshot settings into `Preferences`.
- Forbidden: UI controls or dialogs; writing host-owned values locally as the source of truth; persisting
  derived snapshots such as commit catalogs or file listings; project-directory state (default user state
  lives in `~/.tereditor`; `TEREDITOR_PROFILE` overrides it for isolated checks).

## Ownership split

The [host state service](../../Tereditor.Host.Core/HostState.SPEC.md) holds appearance mode, the fixed
theme and system pair, file and Markdown line widths with their bounded switches,
workspace display labels, the open project list and recents, and workspace lifecycle.
Tabs always live in Projects; legacy host and profile tab-mode fields are retained for
compatibility and do not select a layout. Pane direction remains client-local. Loading a
window removes its retired bottom zone before validating the remaining frame.
Nonterminal document tabs from that zone move into the center; live terminal tabs return from
the host catalog without starting a second shell.
A window changes shared settings only through a request to the host and updates when the resulting
snapshot arrives, so every
window and client converges on the same values and a control keeps showing the host's value until then.
There is no optimistic write, pending queue or rollback. A rejected change is reported in the window that
made it.

Profile state (`profile.json`) holds interface size, page zoom (one for the desktop frame, one for the phone pages), hidden-files visibility, the terminal renderer,
rail expansion, per-workspace
Git target/scope/selected commit, and one entry per open window: its frame (including its workspace
views) and its last location. Frame and group limits are window-local
and never shared through the host.

A save serializes the profile on the caller's thread and hands the text to a background writer that keeps only the
latest pending document, so a layout change on the dispatcher never waits for the disk. A write failure is reported
by the next save. A store opened on a path first waits for this process's pending write of it, and the process
flushes pending writes on exit; stores with a persistence callback (the browser) still call it directly.

The terminal renderer accepts `texture` and `skia` and defaults to Metal texture; legacy `native` and unknown values normalize to that
default. It is app-local because rendering is a client capability, not host state.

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
handshake; it is false before the handshake answers and while disconnected.

Each snapshot is normalized on the read side: unknown or malformed theme mode or pair falls back to fixed
mode retaining a valid opaque theme id, and invalid line widths fall back to defaults.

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
selections with a malformed commit fall back to All changes; theme values from older profiles (`system` as
a theme id) migrate to system mode. Saving writes a temporary file and moves it into place, so a failed
write leaves the previous profile intact; the window reports the failure once while its live state stays
usable. Legacy single-window fields are read into the first `Windows` entry and cleared.

The profile is read and written with source-generated metadata (`AppJson`), never reflection, in the bytes
the reflection serializer wrote; the `--persisted-json` goldens pin a legacy and a current profile and the
legacy profile's migration. Shared preferences stop being written once migrated through a metadata modifier on
the generated resolver.

Shared fields migrate once: `OpenState` seeds the local host's `state.json` from the profile's pre-host
fields and clears them only after the state file is written, so a failed migration never loses data. A
remote host keeps its own state in `TEREDITOR_STATE_DIR`. The local terminal service saves recorded screens
in the profile directory's `terminals` subdirectory, so `TEREDITOR_PROFILE` isolates them. At start it lists
them by name only; a screen's bytes are read when its session attaches, outside the service lock, so screens
nobody reopens cost no memory (`--memory-workload`: 40 stored 1 MB screens kept 40 MB, now 0 MB).

Plugins add two profile fields. `PluginPreferences` holds a UI half's client-local preferences under
`<endpoint>|plugin:<id>:<key>`, so two hosts' plugins never share a value; the endpoint is `Workbench.Endpoint`
(`local` unless the composition names the remote endpoint). `WindowProfile.Companions` records, per terminal
(`<workspace>\n<tab key>`), the plugin companion open beside it in that window; the width the user left it at is kept with it.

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
Markdown diff's expanded runs). Choosing another
renderer drops it, and a late report from a renderer the tab has left is ignored. A tab that never chose
follows the best match, so a file that gains or loses a candidate view keeps working. Split or inline and
ignore-whitespace stay diff-only presentation held by the diff pane.

## Changes review state

Continuous review placement persists as a content-free Changes tab with its diff scope. The window
owns session-local viewed paths, content-keyed Keep decisions, active path, collapse overrides, source
layout/whitespace and per-section renderer state. Progress writes retain the actual owning preview;
keeping the final block updates hunk and file progress together. Closing a tab clears its session state,
and restoring a profile reloads scopes without persisting Git status or diffs. Stacked/One file is an
app preference shared across windows; historical scopes remain read-only.

## Toasts

Each window has its own queue of transient notifications, displayed oldest first. A toast
has a variant (info, success, error), a message, an optional title, an optional code-font value, its own duration and
a list of actions. One link action (an Undo receipt) sits beside the message; several, or any button-styled one (primary or
plain), share a row under it (the `.tereditor` exclusion offer, a plugin prompt). An asynchronous action disables the
toast's buttons while it runs, shows its failure inline under them, and dismisses the toast on success unless it is
marked as not closing. Without a duration, info and success end after five seconds and an error stays until
dismissed; a sticky toast (a plugin prompt) stays until dismissed or taken down by its owner. Pushing a notification identical to a visible actionless one returns that one instead of adding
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
- Routing the window's gesture notification (layout-cancelled drags, removed workspaces, protocol mismatch,
  a vanished commit) and its error line through the toast queue; they keep their own single surfaces, so
  those messages are neither coalesced nor capped.
- View state for the code editor, the table, the JSON tree and the notebook (their scroll position and
  expansion); those views report none.
- Telling user intent from passive moves in the Back/Forward list: every move to a different location adds
  an entry, so a remote project close or workspace removal that relocates the window is recorded too. The
  observed location is not persisted as a link; the profile keeps its own last-location fields.

Browser profiles supply JSON read/write callbacks to `ProfileStore`; normalization and serialization
remain shared. Host-owned settings are still excluded after migration. Browser storage contains view
state only and never becomes a workspace filesystem.
