---
id: module-host-abstractions
type: module-design
status: active
title: Host abstractions — the public host surface
parent: group-host
---

# Host abstractions — the public host surface

## Responsibility

`HostSettings.VerticalCenterTabs` and `VerticalTabsInProjects` share the tab-strip mode between desktop,
browser and other clients. Nullable fields distinguish older hosts, which leave local preferences intact.
The corresponding setting keys are `vertical-tabs` and `tabs-in-projects`; pane arrangement and strip width
are client-local. Local hosts seed missing values from desktop preferences, otherwise default to false.

`HostSettings.CustomHighlighting` carries custom TextMate grammars and filename
patterns as a JSON array. `HostStateChange.Setting("custom-highlighting", json)`
replaces that collection through the host; clients never write the state file directly.
The UI owns grammar semantics; Core validates the bounded transport/persistence shape.

The transport-independent contract between the workbench and a host: service interfaces and the domain
records they exchange. The UI programs only against these types, so an embedded host and a remote one are
interchangeable adapter choices. Wire DTOs live in `Tereditor.Host.Protocol`, implementations in
`Tereditor.Host.Core`, adapters in `Tereditor.Host.Client` and `Tereditor.Host.Remote`.

## Boundary

- Owns the service contracts and domain records for workspace identity, project operations,
  shared state, workspace lifecycle, terminal sessions and catalogs, and agreed file limits.
- Allowed deps: the .NET base library and `Tereditor.Plugins.Api`, whose roster, agent-record and project
  records `HostState` and `IPluginService` share with plugins rather than mirror.
- Forbidden: serialization attributes, WebSocket RPC, Avalonia, filesystem or process access, and any AI or agent
  behavior. A terminal's agent record is data a plugin writes; the host only stores and broadcasts it.

## Surfaces

- `IProjectServices` is one client's project session: open a project root, list and read files, save
  with a conflict check, list specs, search the workspace, Git snapshot/commits/diffs/diff sides, Git actions
  (stage, unstage, init, create and remove worktree, delete branch, fetch), branch catalog, open pull request lookup (the neutral `PullRequest`, routed to the repo hosting provider), pull request draft and opening
  (`PrResult.Action` is `created`, `updated`, `pushed`, `compare` or `authFailed`), and editor
  detection/launch. Every call is
  cancellable. Paths are workspace-relative.
- `ImportFilesAsync` carries a pinned workspace, a destination folder (null for private prompt attachments)
  and relative file/directory entries; it returns absolute host paths. See [host files](../Tereditor.Host.Core/Files.SPEC.md).
  `FileAction.WorkspaceRoot` optionally pins a move/copy to its originating workspace.
- `ListHostDirectoryAsync` is the read-only exception to workspace-relative paths: it lists any absolute
  host directory (or `~`) with its parent and the host home, since protocol 11
  (`HostProtocol.HostDirectoryBrowse`). See [host files](../Tereditor.Host.Core/Files.SPEC.md#host-folder-listing).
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
- `WatchFilesAsync` subscribes to the current workspace and yields bounded `FileChange` invalidations.
  Its first frame requests a rescan; later frames name paths or request a full rescan when paths are
  unavailable or capped. Canceling the subscription releases its share of the workspace's watchers.
  `PrewarmWorkspaceAsync` is a hint to start them for a workspace about to be opened.
- `InspectProjectPathAsync` classifies a host path as `ProjectPathKind` (`Repository`, `Initable`,
  `Missing`, `NotDirectory`) without opening it. It and `OpenProjectAsync` take `~` as the host user's
  home and refuse a relative path.
- `GetSpecGraphAsync` returns `SpecGraph`: the specs, one `SpecEdge` per link (kinds in `SpecLinks`) and
  the validation lists (dangling links, duplicate ids, parent cycles). `HasDurableSpecsAsync` answers
  whether the workspace holds any spec that is not a task spec, and never fails. `SpecDocument.Status`
  carries the frontmatter status.
- A read of a byte-only file returns a `FileDocument` with empty text and `Info.IsText` false; a picture
  the client draws arrives in `ImageData`.
- `RevertChangeAsync` and `UndoChangeAsync` write the worktree on the client's behalf: the client sends
  a scope, a `RevertTarget` (a file, or a line span per side) and the SHA-256 of each side it saw
  (`ChangeExpectation`), never bytes. They return a `ChangeReceipt`, which is also the undo token, or
  throw `ChangeException` with a `ChangeFailure` the client branches on. `HostProtocol.ChangeWritePath`
  is the version that introduced them.
- `DiffSides` carries `ContentMetadata` per side and the revision each was read at; a byte-only side has
  empty text. `ReadContentBytesAsync` returns `ContentBytes` (raw bytes plus metadata) for the working
  tree (null), the index (empty) or a commit id. `FileDocument.Info` carries the same metadata on reads.
  `ContentMetadata.IsActive` marks HTML, XHTML and SVG, which a client must treat as inert.
- `HostException` is a failure a client reacts to specifically; its `HostErrorCode` is `UnknownCommit`
  (a commit named by a scope or revision no longer resolves), `NotGit` or `AlreadyOpen` (the two
  project-open refusals). It derives from `IOException`, so a caller that handles none of them sees an
  ordinary failure. Both adapters deliver the same type and message.
- The core file-type icon setting is enabled by default and independent of the plugin roster. Protocol version 7 (`HostProtocol.FileTypeIcons`) introduces its shared toggle; older hosts do not accept that setting. Protocol version 14 (`HostProtocol.FileTypeIconStyle`) adds `FileTypeIconStyle` (empty or `plain`, `colored`, `material`) beside it; the toggle stays the None choice, and an older host reads as plain. Protocol version 20 (`HostProtocol.FileTypeIconsHidden`) adds the `hidden` style, stored with the toggle off: Hidden draws no icon at all, and an older client, which maps the unknown style to plain behind a disabled toggle, shows it as None.
- Protocol version 22 (`HostProtocol.TerminalHiddenChips`) adds the `terminal-hidden-chips` setting, the terminal chips the user hid; a host below it rejects the key, so a client shows no chip gear there.
- Protocol version 25 (`HostProtocol.RailGroupingFollowsHost`) makes Projects' grouping of workspaces under their creator one host setting, `group-workspaces-under-creator` (`HostSettings.GroupWorkspacesUnderCreator`, nullable, wire member 40, default off). The host's first load seeds it once from the profile of the machine running it; after that every client shows and edits the host's value. A host below it serves none (null), so a client keeps its own profile value and the Settings box edits that.
- Protocol version 26 (`HostProtocol.AgentIconColors`) adds the `agent-icons-colored` setting (`HostSettings.AgentIconsColored`, wire member 43, default off): agent icons with brand colors (Claude Code, Pi, omp, ACP, registry agents) are drawn in them. A host below it rejects the key, so a client leaves the choice disabled.
- Protocol version 27 (`HostProtocol.SoftWrapSettings`) adds the `editor-soft-wrap` and `diff-soft-wrap` settings (`HostSettings.EditorSoftWrap` and `DiffSoftWrap`, wire members 44 and 45, default off): long lines wrap at the pane edge in file editors and in diffs. A host below it rejects the keys, so a client leaves the choices disabled.
- Protocol version 29 (`HostProtocol.Onboarding`) adds the `onboarding-done` setting (`HostSettings.OnboardingDone`, wire member 46, default off), set when the user finishes or skips the first-run guide, and the `default-agent` setting (`HostSettings.DefaultAgent`, wire member 47, default empty), the plugin id of the agent the user picked. A host below it rejects both keys, so a client never offers the guide there.
- Protocol version 28 (`HostProtocol.LayoutPresetsRemoved`) retires the custom layout presets: state field 3 and the `preset-save`, `preset-rename` and `preset-delete` changes. A client below it still offers them, and this host rejects the changes.
- Protocol version 23 (`HostProtocol.FileNameSearch`) adds `IProjectServices.FindFilesAsync`, Go to file's match by name ([host files](../Tereditor.Host.Core/Files.SPEC.md#search)); a host below it answers `Unimplemented`, so a client shows no Go to file button and its chord does nothing there. `FileNameMatch` is the pure rule both sides use.
- Protocol version 24 (`HostProtocol.TerminalMemoryInPlugin`) moves the memory guard's limits from the `terminal-memory` host setting (wire member 34, retired) into the Processes plugin's settings; a host below it keeps them as that setting.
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
- `IHostStateService.GetHandshakeAsync` returns a `HostHandshake` (protocol version and build version).
  `HostProtocol.Current` rises when a host operation or message changes in a way an older client must
  know about; features record the version that introduced them beside it (`ChangeWritePath` 2,
  `RequestReplay` 3). Version 0 means a host that predates the handshake.
- `IPluginService` is the host's plugin runtime: the roster (also on every `HostState` snapshot), rescan and
  retry, the generic plugin call and channel subscription, and reads of a plugin's assets. Payloads
  are typed objects in process and JSON elements after the wire; plugin settings namespaces and extra plugin
  roots are host state, changed through `HostStateChange.PluginSettings`/`PluginEnabled`/`PluginPaths`. See
  `src/Tereditor.Plugins.Api/SPEC.md`.
- `IWorkspaceHost` is the minimal probe of the host's root workspace: its identity and top-level entries.

- `IProjectServices.GetDiffStatsAsync` has a default body answering null, so a test double or an older
  implementation simply offers no badge.
- `IProjectServices.GetTereditorDirectoryAsync`/`ExcludeTereditorDirectoryAsync` (protocol 9,
  `HostProtocol.TereditorExclude`) answer a `TereditorDirectoryStatus`; the first defaults to an absent
  directory. `HostState.TereditorExcludeDeclined` lists the project roots whose user chose to keep an
  untracked `.tereditor` in the repository (`HostStateChange.DeclineTereditorExclude`), so no client asks again.

## API validation

The Public API analyzer checks public declarations against the committed `PublicAPI.Shipped.txt`
and `PublicAPI.Unshipped.txt` baselines during compilation. Added, removed or changed signatures
require a deliberate baseline update. This spec owns behavior and transport invariants, not a
second list of declarations.

## Invariants

- Hydrate, then stream: every piece of shared domain state is readable in full and observable as
  complete snapshots; no surface relies on a client having witnessed an event.
- One definition per concept: a diff scope is a string understood identically by status, commit listing
  and diff reads (`all`, `uncommitted`, `staged`, `commit`, `pinned`, plus `branch` and `working` for diff reads).
- A record added here gets a Protocol DTO and both adapters in the same change, with local/remote
  parity verified in `tests/Tereditor.Checks`.
- Size limits that both sides must agree on (`FileLimits`) are defined once here.

## Not built

- A partial interface keeps `IProjectServices` one contract across files; the operations added since
  `HostProtocol.Current` was last raised (path inspection, pre-warm, spec graph, durable-spec query) have
  no version constant yet, so a client cannot gate them against an older host.

Prompt attachments use `SavePromptImageAsync`: bounded PNG bytes are saved under the host state's
clipboard directory, returning an absolute host path. Local calls run off the dispatcher; remote calls
carry the bytes and return the same host path, never a client-local file path.

Sign-in status of a repo hosting service is not a project service: its plugin reports it (GitHub: `module-plugin-github`). Terminal services accept a bounded PNG
clipboard upload for a session and return its host-visible path; unsupported hosts report unavailability.

## Language queries

`LanguageRequest` carries an explicit workspace, document identity/version and optional editor draft;
positions are zero-based UTF-16. `LanguageResult` carries server state, navigation locations, semantic
tokens and diagnostics with explicit freshness and coverage. `FileDocument.ReadOnly` marks exposed
language-server dependency files. Hosts without language support return unavailable rather than
pretending an empty diagnostic result is current.

The `servers` operation returns `LanguageServerState` rows without starting or provisioning any server.
`LanguageServerState.Exit` (`LanguageExit`) is the host's record of how the last run ended: one-line reason, whether
it was unexpected, requester, exit code, decoded signal, uptime, last sampled memory and a copyable report. `HostState.LanguageDeaths`
carries unexpected deaths for client notifications and is not persisted.
Rows include the representative source path, state, details and managed version for workspace controls.

`LanguageRequest.Server` optionally selects a catalog server for path-free status, retry or stop.
Inventory rows with an empty path mean no source file was detected.

Diagnostic requests accept `Scope` (`files` or `workspace`) and `Paths` for an explicit file set.
`LanguageFileResult` rows in `LanguageResult.Files` report checked/pending/skipped/error state,
freshness and detail per selected file. Empty or partial coverage never establishes a clean scan.

`HostSettings.LanguageServers` carries host-wide launcher configuration as JSON.
`LanguageServerOptions` describes next-start enablement, managed preference, command and arguments.
The host-wide `catalog` language operation requires no workspace and starts no processes.

Host settings include host-wide LSP enablement, defaulting to enabled. Disabling it stops
active language sessions while preserving per-server configuration.

Language catalog server details identify their default implementation/provider; workspace inventory details continue to describe runtime state.

Language requests carry navigation offset/limit. Results carry total/truncated pagination,
and locations may carry bounded source previews, selected symbol bodies and per-item truncation.
Hover and symbolBody are read-only operations; body ranges use zero-based UTF-16 coordinates.

Language requests carry optional workspace configuration for save/restart. Results and server
rows distinguish saved configuration from the active process snapshot. Workspace language options
include start choices, server arguments, initialization and workspace settings, plus clangd build
configuration. Host state exposes each workspace's independent configuration map.


The language request operation logs returns bounded per-workspace server output in LanguageResult.Detail with Truncated indicating omitted history; it requires an explicit server id and never starts a process.


The dedicated IntelliJ terms-review/acknowledgement operation is a user-interface host contract, separate from agent language operations. Review can prepare the managed distribution on the host without execution. It returns exact terms, artifact/version/digest identity and recorded status; acknowledgement is not entitlement.

Language source retrieval reuses LanguageRequest/LanguageResult without a wire-shape change.
Path may be an exact virtual URI returned by the selected workspace session; Server identifies its
source provider. Source Offset and Total count UTF-16 characters, Locations contains one bounded
Body and Truncated indicates continuation. Symbol-selected navigation uses Query as an exact
qualified outline name; ambiguous results retain candidates rather than guessing a cursor.


The read-only projects language operation returns LanguageProject roots with manifest, provider, kind, detected state and provenance. Pagination uses existing total/truncated fields. Detected roots do not assert imported module membership.


LanguageProject directory metadata records its provenance: detected build definitions carry a
manifest, while provider-reported directory roles may have no build file. Consumers preserve
that distinction and do not infer package ownership or complete imports from either form.

Language results advertise full semantic-color capability through SemanticColoring. Tokens preserve space-separated modifier names from the server legend; empty defaults keep providers without semantic tokens compatible. The editor can distinguish lexical-only and semantic-capable running providers without retrieving tokens first.

Air Context is a builtin plugin ([module](../Tereditor.Plugins.AirContext/SPEC.md)): its consent, workspace operations, enabled-workspace list and
visibility left the typed project services and the host state at protocol 8 (`HostProtocol.AirContextPlugin`). The plugin ships disabled; opening a state file that still carries the old keys migrates them once (hidden disables it, a profile that used it enables it).

Project language-server autostart choices belong to host state; [language services](../Tereditor.Host.Core/Language/SPEC.md) define their scope and launch behavior.

- Protocol 15 (`HostProtocol.NeutralPullRequest`): `BranchStatus.Provider` is the owning repo hosting plugin's id (empty for a plain remote) and `BranchStatus.Review` the neutral `PullRequest` (state `open`/`merged`/`closed`, checks, review, mergeability, merge methods, same repository, unpushed and behind); `PrResult.Problem` replaces `GhProblem`; `GetOpenReviewAsync` and `GetGitHubAuthenticationAsync` are gone. A client below 15 reads no review; sign-in status is the GitHub plugin's `signIn` method.
