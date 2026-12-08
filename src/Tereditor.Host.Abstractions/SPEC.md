---
id: module-host-abstractions
type: module-design
status: active
title: Host abstractions — the public host surface
parent: group-host
---

# Host abstractions — the public host surface

## Responsibility

The transport-independent contract between the workbench and a host: service interfaces and the domain
records they exchange. The UI programs only against these types, so an embedded host and a remote one are
interchangeable adapter choices. Wire DTOs live in `Tereditor.Host.Protocol`, implementations in
`Tereditor.Host.Core`, adapters in `Tereditor.Host.Client` and `Tereditor.Host.Remote`.

## Boundary

- Owns the service contracts and domain records for workspace identity, project operations (`ProjectServices.cs`,
  `ProjectInspection.cs`, `SpecGraph.cs`, `LanguageServices.cs`), shared state and settings (`HostState.cs`,
  `Keymaps.cs`, `JavaKotlinProviderOptions.cs`), workspace lifecycle (`WorkspaceRegistry.cs`), terminal sessions and
  catalogs (`TerminalServices.cs`, `TerminalCatalog.cs`), plugins (`PluginServices.cs`), the protocol version
  (`Handshake.cs`), named failures (`HostErrors.cs`), agreed file limits, and two pure rules both sides apply:
  `FileNameMatch` (Go to file) and `TailscaleDependence` (what a client connected through Tailscale may not turn off).
- Allowed deps: the .NET base library and `Tereditor.Plugins.Api`, whose roster, agent-record and project
  records `HostState` and `IPluginService` share with plugins rather than mirror.
- Forbidden: wire serialization (protobuf attributes, WebSocket RPC), Avalonia, process access, and any AI or agent
  behavior. A terminal's agent record is data a plugin writes; the host only stores and broadcasts it. Two exceptions
  are deliberate: `HostAbstractionsJson`, a source-generated JSON context for values state changes carry as text,
  and `CodeIntelligenceLog`, the Code Intelligence lifecycle log (`~/.tereditor/logs/code-intelligence.log`, about
  2 MB with one rotated copy), which callers only enqueue to and a background thread writes.

## Surfaces

- `IProjectServices` is one client's project session: open a project root, create an empty project folder or clone
  one, list and read files, save with a conflict check, list specs, search the workspace by content and file name,
  Git snapshot, commits and single commit lookup, diffs, diff sides and diff stats, Git actions (`stage`, `unstage`,
  `create-worktree`, `remove-worktree`, `force-remove-worktree`, `delete-branch`, `create-branch`, `fetch`), branch
  catalog, branch status and branch actions (the neutral `PullRequest`, routed to the repo hosting provider), pull
  request draft and opening (`PrResult.Action` is `created`, `updated`, `pushed`, `compare` or `authFailed`), file
  actions (create file or folder, rename, copy, trash, reveal), and editor detection/launch. Every call is
  cancellable. Paths are workspace-relative. It is a partial interface across files so one contract stays one type.
- `SaveFileAsync` fails with `HostErrorCode.FileChangedOnDisk` when the file on disk differs from the text the editor
  started from, unless `FileSaveRequest.Overwrite` asks to save over it.
- `ImportFilesAsync` carries a pinned workspace, a destination folder (null for private prompt attachments)
  and relative file/directory entries; it returns absolute host paths. See [host files](../Tereditor.Host.Core/Files.SPEC.md).
  `FileAction.WorkspaceRoot` optionally pins a move/copy to its originating workspace.
- `SavePromptImageAsync` saves bounded PNG bytes under the host state's clipboard directory and returns the absolute
  host path. Local calls run off the dispatcher; remote calls carry the bytes and return the same host path, never a
  client-local file path. Terminal services take the same upload for a session (`SaveClipboardImageAsync`); a host
  without it reports it unavailable.
- `ListHostDirectoryAsync` is the read-only exception to workspace-relative paths: it lists any absolute
  host directory (or `~`) with its parent and the host home. See [host files](../Tereditor.Host.Core/Files.SPEC.md#host-folder-listing).
- `ListWorkspacesAsync` and `ApplyWorkspaceActionAsync` name their project or workspace explicitly rather
  than using the session's root, so a client can list and change any open project's workspaces. Kinds are
  `default`, `managed` and `external`; a record's id never changes. Results also reach every client
  through `HostState.Workspaces`.
- `GetWorkspaceSizeAsync(path)` returns the bytes removing a registered non-Default workspace would free, or null
  for any other path or a host that predates it. Only bytes private to the workspace count, so blocks it shares with
  clones of the Default workspace are left out (`Workspaces.SPEC.md`).
- `IHostStateService.WatchLifecycleAsync` pushes `LifecycleEvent`s on a `project` channel (`opened`,
  `closed`) and a `workspace` channel (`created` and `updated` carrying the record, `removed` its id).
  It replays nothing; a client rehydrates from the state snapshot.
- `WatchFilesAsync` subscribes to the current workspace and yields bounded `WorkspaceFileChanges` invalidations
  (paths, `GitChanged`, `Rescan`). Its first frame requests a rescan; later frames name paths or request a full rescan
  when paths are unavailable or capped. Canceling the subscription releases its share of the workspace's watchers.
  `PrewarmWorkspaceAsync` is a hint to start them for a workspace about to be opened.
- `InspectProjectPathAsync` classifies a host path as `ProjectPathKind` (`Repository`, `Initable` (a folder outside
  any repository), `Missing`, `NotDirectory`) without opening it. It and `OpenProjectAsync` take `~` as the host
  user's home and refuse a relative path.
- `GetSpecGraphAsync` returns `SpecGraph`: the specs, one `SpecEdge` per link (kinds in `SpecLinks`) and
  the validation lists (dangling links, duplicate ids, parent cycles). `HasDurableSpecsAsync` answers
  whether the workspace holds any spec that is not a task spec, and never fails. `SpecDocument.Status`
  carries the frontmatter status.
- A read of a byte-only file returns a `FileDocument` with empty text and `Info.IsText` false; a picture
  the client draws arrives in `ImageData`.
- `RevertChangeAsync` and `UndoChangeAsync` write the worktree on the client's behalf: the client sends
  a scope, a `RevertTarget` (a file, or a line span per side) and the SHA-256 of each side it saw
  (`ChangeExpectation`), never bytes. They return a `ChangeReceipt`, which is also the undo token, or
  throw `ChangeException` with a `ChangeFailure` the client branches on.
- `DiffSides` carries `ContentMetadata` per side and the revision each was read at; a byte-only side has
  empty text. `ReadContentBytesAsync` returns `ContentBytes` (raw bytes plus metadata) for the working
  tree (null), the index (empty) or a commit id. `FileDocument.Info` carries the same metadata on reads.
  `ContentMetadata.IsActive` marks HTML, XHTML and SVG, which a client must treat as inert.
- `HostException` is a failure a client reacts to specifically; its `HostErrorCode` is `UnknownCommit`
  (a commit named by a scope or revision no longer resolves), `NotGit` or `AlreadyOpen` (the two
  project-open refusals) or `FileChangedOnDisk` (a save conflict). It derives from `IOException`, so a caller that
  handles none of them sees an ordinary failure. Both adapters deliver the same type and message.
- `IProjectServices.GetDiffStatsAsync` has a default body answering null, so a test double or an older
  implementation simply offers no badge.
- `IProjectServices.GetTereditorDirectoryAsync`/`ExcludeTereditorDirectoryAsync` answer a
  `TereditorDirectoryStatus`; the first defaults to an absent directory. `HostState.TereditorExcludeDeclined` lists
  the project roots whose user chose to keep an untracked `.tereditor` in the repository
  (`HostStateChange.DeclineTereditorExclude`), so no client asks again.
- Sign-in status of a repo hosting service is not a project service: its plugin reports it (GitHub:
  `module-plugin-github`).
- `IHostStateService` is the shared state of one host. `GetStateAsync` reads, `ChangeAsync` applies a
  batch atomically and returns the published snapshot, and `WatchAsync` yields the current snapshot and
  then every later one. Snapshots are complete and carry a `Revision`, so a client that missed events
  rehydrates from the next. `HostState.ProjectRecords` holds one `ProjectRecord` (id, path, slug, last
  opened) per open or recent project.
- `ITerminalService` owns sessions; `ITerminalSession` is one client's attachment. The client names the
  session and identifies itself; `Offset = -1` asks for a fresh replay, a non-negative offset resumes.
  Disposing an attachment detaches without ending the shell; `CloseAsync` is the only way a client ends
  one. File-link lookup resolves a hovered logical line on the session's host; `TerminalFileLink`
  carries its UTF-16 span, existing absolute target, file kind and one-based source coordinates.
  `ITerminalCatalogService` holds which terminal tabs each workspace has, so every window and client shows the same.
- `IPluginService` is the host's plugin runtime: the roster (also on every `HostState` snapshot), rescan and
  retry, the generic plugin call and channel subscription, and reads of a plugin's assets. Payloads
  are typed objects in process and JSON elements after the wire; plugin settings namespaces and extra plugin
  roots are host state, changed through `HostStateChange.PluginSettings`/`PluginEnabled`/`PluginPaths`. See
  `src/Tereditor.Plugins.Api/SPEC.md`.
- `IWorkspaceHost` is the minimal probe of the host's root workspace: its identity and top-level entries.

## Settings

Settings are host state, changed with `HostStateChange.Setting(key, value)`; clients never write the state file.

- `HostSettings.VerticalCenterTabs` and `VerticalTabsInProjects` (keys `vertical-tabs` and `tabs-in-projects`)
  are legacy tab-mode fields kept for compatibility: clients store them but they select no layout (tabs always
  live in Projects). They are nullable so an older host leaves local preferences intact. Local hosts seed missing
  values from desktop preferences, otherwise default to false.
- `HostSettings.CustomHighlighting` (`custom-highlighting`) carries custom TextMate grammars and filename patterns as
  a JSON array. The UI owns grammar semantics; Core validates the bounded transport/persistence shape.
- The core file-type icon setting is enabled by default and independent of the plugin roster. `FileTypeIconStyle` is
  empty or `plain`, `colored`, `material` or `hidden`; the toggle is the None choice, and `hidden` is stored with the
  toggle off, so an older client, which maps the unknown style to plain behind a disabled toggle, shows it as None.
- `group-workspaces-under-creator` (`HostSettings.GroupWorkspacesUnderCreator`, nullable, default off) is one setting
  every client follows. The host's first load seeds it once from the profile of the machine running it; a host that
  serves none (null) leaves a client on its own profile value.
- `onboarding-done` is set when the user finishes or skips the first-run guide; `default-agent` is the plugin id of
  the agent the user picked.
- The memory guard's limits are the Processes plugin's settings, not a host setting.
- Host settings include host-wide LSP enablement (default on; turning it off stops active language sessions while
  keeping per-server configuration) and `HostSettings.LanguageServers`, the host-wide launcher configuration as JSON
  (`LanguageServerOptions`: next-start enablement, managed preference, command and arguments). Project language-server
  autostart choices belong to host state; [language services](../Tereditor.Host.Core/Language/SPEC.md) define their
  scope and launch behavior.

## Protocol versions

`IHostStateService.GetHandshakeAsync` returns a `HostHandshake` (protocol version and build version); version 0 means
a host that predates the handshake. `HostProtocol.Current` rises when a host operation or message changes in a way an
independently shipped client must know about, and each feature an older host cannot serve has a constant naming the
version that introduced it (`Handshake.cs`; each constant's doc comment says what it gates and what a client does
against an older host). A client gates the feature with `HostCapabilities.Supports(version, introducedAt)`. The rule
for an older host is one of: it rejects the new setting key, so the client leaves the choice disabled; it answers
`Unimplemented`, so the client hides the operation; or it omits the field, which reads as the old behavior.

Retired surfaces keep their version constant so newer hosts still explain older clients: `LayoutPresetsRemoved` (28;
custom layout presets and their `preset-save`, `preset-rename` and `preset-delete` changes are gone, and this host
rejects them), `TerminalMemoryInPlugin` (24; the `terminal-memory` setting left for the Processes plugin),
`NeutralPullRequest` (15; `BranchStatus.Provider` and `BranchStatus.Review` replace GitHub's own fields, and
`PrResult.Problem` replaces `GhProblem`) and `AirContextPlugin` (8; Air Context is a builtin plugin,
[module](../Tereditor.Plugins.AirContext/SPEC.md), so its consent, operations, enabled-workspace list and visibility
left the project services and the host state; opening a state file that still carries the old keys migrates them
once).

## API validation

The Public API analyzer checks public declarations against the committed `PublicAPI.Shipped.txt`
and `PublicAPI.Unshipped.txt` baselines during compilation. Added, removed or changed signatures
require a deliberate baseline update. This spec owns behavior and transport invariants, not a
second list of declarations.

## Invariants

- Hydrate, then stream: every piece of shared domain state is readable in full and observable as
  complete snapshots; no surface relies on a client having witnessed an event.
- One definition per concept: a diff scope is a string understood identically by status, commit listing
  and diff reads (`all`, `uncommitted`, `staged`, `commit`, `pinned`, plus `branch`, `working` and `untracked` for
  diff reads).
- A record added here gets a Protocol DTO and both adapters in the same change, with local/remote
  parity verified in `tests/Tereditor.Checks`.
- Size limits that both sides must agree on (`FileLimits`) are defined once here. The WebSocket RPC message limit in
  Protocol equals `FileLimits.SaveMessageBytes`.

## Not built

- The operations path inspection, pre-warm, spec graph and durable-spec query have no `HostProtocol` constant, so a
  client cannot gate them against an older host.

## Language queries

`LanguageRequest` carries an explicit workspace, an `Operation`, document identity/version and an optional editor
draft; positions are zero-based UTF-16. `LanguageResult` carries server state, navigation locations, semantic
tokens and diagnostics with explicit freshness and coverage. `FileDocument.ReadOnly` marks exposed
language-server dependency files. Hosts without language support return unavailable rather than
pretending an empty diagnostic result is current. The operations and their rules (server inventory and catalog,
diagnostic scopes and coverage, pagination, hover and symbol bodies, workspace configuration, logs, source
retrieval, project roots, semantic colors, refactorings) are the
[language services spec](../Tereditor.Host.Core/Language/SPEC.md)'s.

`LanguageServerState.Exit` (`LanguageExit`) is the host's record of how the last run ended: one-line reason, whether
it was unexpected, requester, exit code, decoded signal, uptime, last sampled memory and a copyable report.
`HostState.LanguageDeaths` carries unexpected deaths for client notifications and is not persisted.

The terms review and acknowledgement operation (`LanguageTermsAsync`) is a user-interface host contract, separate from
agent language operations. Review can prepare the managed distribution on the host without running it. It returns
exact terms, artifact/version/digest identity and recorded status; acknowledgement is not entitlement.
