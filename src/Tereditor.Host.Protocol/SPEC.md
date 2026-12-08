---
id: module-host-protocol
type: module-design
status: active
title: Host wire contracts
parent: group-host
---

# Host wire contracts

## Responsibility

The client↔host wire spine for remote hosts: the single source of truth for the
typed protobuf service interfaces, DTOs, generated clients and shared WebSocket framing runtime.
The runtime owns multiplexing, call lifetime and bounded flow control; host behavior stays in the adapters. Embedded (local) mode never touches this
project: local adapters call Core directly, with no serialization.

## Boundary

- Owns the wire: the six services `IWorkspaceRpc` (`WorkspaceContract.cs`),
  `IProjectRpc` (a partial interface over `ProjectContract.cs`, `ProjectInspectionContract.cs`, `SpecContract.cs`
  and `LanguageContract.cs`), `IStateRpc` (`StateContract.cs`, with `WorkspaceRegistryContract.cs` for the workspace
  records and lifecycle messages), `IPluginRpc` (`PluginsContract.cs`), `ITerminalRpc` (`TerminalContract.cs`) and
  `ITerminalCatalogRpc` (`TerminalCatalogContract.cs`), their `[ProtoContract]` request/reply
  classes, and the metadata keys a call carries (`HostHeaders.cs`, `ReplayContract.cs`, `ProjectHeaders`).
- Owns the WebSocket RPC runtime (`RpcWire.cs`, `RpcPeer.cs`, `RpcContext.cs`) and the generated clients
  (`RpcServices.Generated.cs`) and codec (`RpcCodec.Generated.cs`).
- Domain records belong in `Tereditor.Host.Abstractions`; DTOs here are their
  serialized projection. Client and Remote adapters map between the two, and both
  directions must stay consistent with the public abstraction. A DTO is never
  exposed to the UI.
- Allowed deps: the .NET WebSocket/channel APIs and `Tereditor.Wire` (the protobuf primitives, shared with the plugin
  channel). No serializer package: the payload codec is generated (see Payload codec). This project does not reference
  Abstractions.
- Forbidden: any reference to Core, Remote, Client, the UI or Avalonia. Contracts
  describe host behavior and compatibility, never the launcher or deployment
  that supplies it.

## Contents

- Workspace: the host's startup workspace identity and its root entries.
- Project: open a project (resolving the workspace/project roots), create an empty project folder or clone one,
  classify a host path before opening it (`InspectProjectReply.Kind`: repository, initable, missing, not a
  directory), list a host directory by absolute path, list and read files, search their content and (`FindFilesAsync`,
  reusing `SearchReply` with line 0) their names, save a file with its original text for conflict detection, import
  client files (`ImportFilesAsync`: relative entry names, directory flags and bytes in one bounded upload; an optional
  folder tells workspace imports from private attachments; the reply holds host paths), save a prompt image
  (`SavePromptImageAsync`), apply a file action (create file or folder, rename, copy, trash, reveal; optionally
  pinned to the workspace root it came from), list specs, the spec graph (`SpecGraphReply`: specs, edges, dangling
  links, duplicate ids, parent cycles) and whether the workspace has durable specs, Git snapshot, commit list and single commit lookup, per-file diff, diff sides and diff
  stats, Git actions, branch status and branch actions (the neutral `PullRequest`, no GitHub RPC), pull request draft
  and opening, branch catalog (optional default-base fetch; local, per-remote rows, the default base and suggested new
  worktree path/branch), the workspace catalog (`ListWorkspacesAsync`, `ApplyWorkspaceActionAsync`,
  `GetWorkspaceSizeAsync`), the project's `.tereditor` directory status and local exclude, editor listing and
  open-in-editor. Git scope travels as a string (`all` when empty); the comparison branch is the review target. Commit
  listing is its own operation so the commit catalog never requires a full working-tree snapshot.
- `PrewarmWorkspaceAsync` names a workspace root whose watchers the host should start ahead of a
  subscription; it answers empty and is only a hint.
- Project file watching (`WatchFilesAsync`) is a server stream with no deadline. Each `WorkspaceFileChangesReply`
  carries workspace-relative paths, `GitChanged` when Git metadata changed, and `Rescan` for startup registration,
  overflow (Core caps a batch at 100 paths) or pathless invalidations.
- State: `HandshakeAsync`, one complete `StateReply` snapshot (revision, settings, custom keymap presets, open and
  recent projects with one `ProjectRecordMessage` each (id, path, slug, last opened), project and workspace labels,
  workspace records and their creators, plugin settings, roots and roster, terminal agent records and titles, language
  state per workspace, pending terminal emigrations and resume offers, owned processes, guard notices, platform and
  home folder), `ChangeAsync` taking an ordered batch of `(Kind, Key, Value)` changes and returning the resulting
  snapshot, a server-streamed `WatchAsync` of full snapshots, and `WatchLifecycleAsync`, which streams
  `LifecycleMessage`s (project opened or closed; workspace created, updated or removed) and replays nothing.
  No layout travels on the wire: frames and geometry stay client-local. Field 3 carried custom layout presets and is
  retired (`HostProtocol.LayoutPresetsRemoved`). `ConnectedThroughTailscale` (26) is per connection, not shared state.
- Agent records carry the session's latest model and effort through snapshots and broadcasts.
  Empty strings on the wire represent unknown values and map back to null in the client.
- Terminal catalog: `OpenWorkspace`, `Reserve`, `CloseTab` and `CloseWorkspace` each return the complete
  catalog snapshot they produced, and a server-streamed `WatchAsync` yields full snapshots. `WatchSignalsAsync`
  streams what programs in terminals ask their viewers for (`TerminalSignalMessage`: progress, bell, notification).
  A host that predates the service answers `Unimplemented`, which the client adapter reports as unsupported.
- Terminal: one bidirectional `RunAsync` stream per attachment. The first input
  is an attach (session id, workspace root, client id, size, resume offset, tab
  key, and for a creating attach the program to run and the session whose directory a new shell starts in); the first
  output acknowledges it with `Created`, the replay bytes, the
  stream position and, for a shell a plugin revives, the prefill text and whether
  to submit it. An attach may yield and ask to watch; the acknowledgement then says `Watching`, and it and
  every chunk carry the grid the shell runs at, a chunk without data marking a resize alone. A host that predates
  watching acknowledges such an attach as detached. Later inputs carry data, resize or kill; later outputs carry data
  with positions and end with exactly one of exited (with code) or detached.
  `IsBusyAsync`, `ShellStatusAsync` (prompt phase, directory, last exit code and command marks),
  `IsPasswordInputAsync`, `FindFileLinksAsync`, `SaveClipboardImageAsync` (PNG bytes in, host path out) and
  `CloseAsync` are unary. A client treats `Unimplemented` from `IsPasswordInputAsync` (an older host) as no password
  prompt.
- Plugins: the roster (`ListAsync`, `RescanAsync`, `RetryAsync`), one generic
  `CallAsync` (plugin id, method name, params JSON → result JSON, `null` for a null
  result), one generic server-streamed `SubscribeAsync` (plugin id, channel, optional
  key JSON → payload JSON, never a replay) and `ReadFileAsync` (a plugin asset,
  `Found` false when missing). JSON is always `PluginJson.Options`;
  roster enums travel as its camelCase names and absent strings as empty. A failed
  call maps one to one: `Unknown` is `NotFound`, `Disabled` is `FailedPrecondition`,
  `InvalidParams` is `InvalidArgument` and `Failed` is `Unknown`, the message riding
  the status detail.
- Plugin surfaces (`HostProtocol.IsolatedSurfaces`): `SurfaceAsync` is one bidirectional call per client
  and external plugin, carrying the client's session with the plugin's process ([Plugin API spec](../Tereditor.Plugins.Api/SPEC.md#ui-halves),
  UI halves). The first up message opens (plugin id, client key) or resumes (session token, last message received);
  the first down message answers with the token, the member tables' hash and the registrations, or with the last
  message the host received. Later up messages answer the plugin's calls, call and mirror into the plugin, and open,
  size, feed input to, acknowledge, focus, theme, keyframe, dismiss the popups of and close surfaces; later down
  messages carry the plugin's calls, results, each surface's number, frames, popups and dialogs opening, moving and
  closing, the cursor over a surface or popup, a focused text field's caret, the accessibility tree there (whole or as changes), focus leaving a surface, a surface's end
  and the session's end. Input carries an input method's composition (its text and caret) and a dialog's close
  request, and the accessibility actions on a node, too. A popup is numbered within its surface; its frames,
  their acknowledgements and input on it carry that number (0 is the surface itself). Flat
  messages with a `Kind`, as the terminal's. A message with a sequence number is reliable: each side numbers its own,
  acknowledges the other's, and sends again after a resume what the other did not acknowledge; frames and frame
  acknowledgements carry none, and a resumed client asks each surface for a keyframe instead. No frame message passes
  `PluginSurfaceWire.MessageBytes` (1 MiB): a frame is split into messages of at most `FrameDataBytes` (896 KiB) of
  tile bytes, moves in the first and `Last` on the last. Other messages are bounded by the plugin channel's caps, not
  by 1 MiB. A surface sends its next frame only after the client acknowledges the last, so
  a terminal sharing the connection waits behind at most one such message (32 chunks) per surface in the 64-frame
  queue; a priority lane in `RpcPeer` follows only if a measurement shows terminal stalls. `NotFound` on a resume means
  the session ended; `FailedPrecondition` on an open carries why the plugin cannot open; a host below 19 answers
  `Unimplemented`.

## Decisions

- Code-first contracts rather than `.proto` files: C# interfaces and `[ProtoContract]` classes are the
  schema, shared by the server and the client proxies, so there is no `.proto` compilation;
  `scripts/generate-rpc.cs` derives the clients, the dispatch table and the payload codec from them.
- RPC adapters implement these interfaces directly, so missing or mistyped methods fail compilation;
  no separate string-keyed method registry needs synchronization with the wire contract.
- Snapshots, not deltas. Every state reply and broadcast is the complete
  host-state snapshot with a monotonic revision, so a replayed, duplicated or
  post-reconnect frame is idempotent and a client rehydrates whatever it missed.
- Remote calls carry the workspace, not a session. Project calls send the
  workspace root the client last opened in the binary `x-tereditor-root-bin`
  header (`ProjectHeaders.Root`, UTF-8 so non-ASCII paths survive), so clients
  never share a current project and a reconnecting client needs no server
  session to resume.
- Terminal positions are byte offsets into the session's output. Resuming from an
  offset is what makes reconnects show nothing twice; position rides every output
  frame rather than being inferred from lengths.
- Failures use WebSocket RPC status codes, not a bespoke error-code enum. A code earns a
  distinct meaning only when a client behaves differently for it: terminal attach
  distinguishes `FailedPrecondition` (the shell cannot start; show the reason)
  from transient transport codes (reconnect); state changes report invalid input
  as `InvalidArgument`. Everything else stays the status detail text.
- The change write path (`RevertChangeAsync`, `UndoChangeAsync`; `HostProtocol.ChangeWritePath`) names the scope, the
  target as 1-based inclusive line spans on both sides (a zero count is an insertion point before the
  start; never a patch or hunk header, since the client must not dictate bytes) and the SHA-256 of both
  sides the client saw. A hash is never empty, so an omitted one means the side is absent. The reply is a
  receipt (before/after hash, length and mode, plus the trash claim path for a whole-file removal) that is
  also the undo token; an undo's receipt is itself undoable once, so redo needs no third operation.
  Receipts are host memory only (per workspace at most 20 and 64 MiB of held bytes, oldest evicted,
  newest always kept), because Git and the OS trash already back recovery.
- A refused change is a `FailedPrecondition` status carrying the failure in the `x-tereditor-change-code`
  trailer (`StaleView`, `ScopeImmutable`, `RangeInvalid`, `ReceiptUnknown`, `UnsupportedChange`); the
  client proxy rethrows it as the same `ChangeException` the embedded host throws.
- A named failure is a `FailedPrecondition` status carrying its `HostErrorCode` in the
  `x-tereditor-error-code` trailer (`HostHeaders.ErrorCode`: `UnknownCommit`, `NotGit`, `AlreadyOpen`,
  `FileChangedOnDisk`) on the project and state services; the client proxies rethrow it as the `HostException` the
  embedded host throws. An older client ignores the trailer and shows the detail text. A rejected push is not an error
  code: it is `PrResult.Action == "authFailed"`.
- Mutations are replayable (`ReplayContract.cs`, `HostProtocol.RequestReplay`). The
  client sends its identity (`x-tereditor-client`, one per client process), a request id that stays the
  same across replays (`x-tereditor-request`) and its complete set of unresolved ids
  (`x-tereditor-resume`) with every replayable call (`ReplayHeaders.IsReplayable`). WebSocket RPC has no
  per-connection frame for an acknowledgement or a resume message, so one header does both jobs: an
  id missing from it has had its reply read, and restating the whole set on each call repairs anything a
  lost call failed to say. An older host ignores the headers, so a client replays only against a host
  whose handshake reaches the version.
- `ReadContentBytes` takes a path and a revision (`WorkingTree` says null, since null and empty are the same on the
  wire) and replies with the raw bytes and their metadata. `DiffSidesReply` carries a hash, content metadata and the
  revision per side and the original commit; `DocumentReply` carries metadata and read-only state. A byte-only file
  read answers empty text plus metadata.
- The message limit (`RpcWire.MessageBytes`, 144 MiB) equals `FileLimits.SaveMessageBytes` in Abstractions, which
  sizes a save as the original plus new text of the largest editable file. This project cannot reference
  Abstractions, so the two constants are kept equal by hand.
- Credentials never ride a DTO: authentication is the `authorization` metadata,
  owned by the transport.
- Settings messages grow by additive members whose default reads as the old behavior: a flag is inverted when its
  default is on (`FileTypeIconsDisabled`, `ShellIntegrationDisabled`), nullable when the client must tell an older
  host apart (`VerticalCenterTabs`, `GroupWorkspacesUnderCreator`), or `IsRequired` when zero is a real value
  (`TerminalReplayKb`). `HostProtocol` in Abstractions records which version introduced each.
- The state service answers `Handshake` with the protocol and build versions. The request carries the
  caller's own version (0 when unknown); the host records nothing from it yet. A host without the method answers
  `Unimplemented`.

## Invariants

- Adding a field means a new `ProtoMember` number; numbers are never reused or
  renumbered, and defaults must read as the old behavior for an older peer. A retired number stays as a comment.
- A `double` is fixed64 (wire type 1), omitted when zero, as protobuf-net wrote it; the surface messages use it.
- After any contract change, `scripts/mise run rpc` regenerates the codec, and `--rpc-codec --update`
  refreshes the golden records the change made stale. Records of unchanged types keep protobuf-net's
  bytes, so the check keeps proving compatibility with peers built before the codec was replaced.
- Wire data is untrusted: the host validates roots, paths and state changes; a
  client validates nothing it could not also receive from a peer of another
  version.

## Not built

- A host update notice pushed to clients.
- `git init` by path, and a `GitDiffScope` of a single commit carried on file diffs as a typed value.
- A host HTTP endpoint for worktree files (relative Markdown images over remote).
- A streamed rather than single-message transfer of file bytes.

## WebSocket protocol

Every remote client uses `/rpc` with the required `tereditor.rpc.v1` WebSocket subprotocol.
Binary protobuf envelopes carry call ids, method names, request metadata, remaining deadline budgets,
payload chunks, half-close, final status/error metadata, cancellation, receive credits and heartbeats.
`scripts/generate-rpc.cs` generates typed clients and a closed host dispatch table from the interfaces;
there is no runtime proxy generation and no gRPC dependency or loopback forwarding.

Each connection allows at most 64 active calls and queues at most 64 outgoing frames. Payload chunks
are at most 32 KiB; envelopes are at most 48 KiB. Reassembled messages are limited to 144 MiB, with a
192 MiB connection budget for retained receive buffers and pending serialized sends. Each call grants
16 messages of receive credit in each direction. A consumer advances its stream to grant another;
frames that arrive for a call already canceled, completed or failed are dropped, never a violation; the bounded window pipelines terminal chunks without a round trip per chunk, and a stalled stream never blocks the connection's receive pump. Protocol violations disconnect the peer.
Call cancellation and deadline expiry end only that call, preserve the connection and cancel host work;
mutations protected by the replay cache retain their established independent lifetime.

Ping/pong (every 15 seconds by default) detects a silent connection within three heartbeat periods. A lost
connection faults its calls as Unavailable; subscriptions reconnect through their owners and mutations retain replay ids.
A host closing a connection on purpose first drains it (`RpcPeer.Drain`, bounded by the caller): calls the host
chooses to hold finish, new calls get an `Unavailable` completion, and the other calls' frames are dropped so they
fail with the connection, as do held calls that end `Cancelled`. The send pump then sends a WebSocket close behind the last reply, and the connection ends
when the client, having read everything, drops it. An abort instead could discard replies the server still buffers.
A call the other side already completed keeps its buffered replies after its connection ends, whether its reader
starts afterwards or was already waiting: the reader gets them, then the call's outcome, never a cancellation.
`websocket-flow` (part of `--transport`) forces the read-after-end order.
Domain error metadata survives the transport. The backing buffers belong to their call and are released
on consumption, completion or cancellation. Network clients and servers must both support this wire
protocol; the HTTP/2 gRPC wire format is not accepted.

### Payload codec

Messages are protobuf, encoded and decoded by `RpcCodec.Generated.cs`: one write and one read method per
`[ProtoContract]` class, emitted by `scripts/generate-rpc.cs` and registered once per message type, with
the hand-written wire primitives in `src/Tereditor.Wire/ProtoWire.cs` ([Wire spec](../Tereditor.Wire/SPEC.md)), which
the plugin channel (`Tereditor.Plugins.Isolation`) shares. The codec replaced protobuf-net 2.4.8, whose runtime type
model compiles serializers with dynamic code and reflection, which cannot run under NativeAOT. The generated codec
uses neither, so it suits NativeAOT hosts and the app as well as the Browser (WebAssembly) and Android builds that
share this project.

Besides encoding a message into one array under the message limit, the codec can measure a message's
encoded length, or hand its exact bytes to a sink in small chunks. Both work without the limit and
without holding the message: measuring counts and records each sub-message's length, and streaming
writes the value a second time with those lengths known. The remote host's replay cache fingerprints
and weighs requests and replies this way, because a replayed upload may approach the message limit
and holding a second copy of it would bypass the connection's byte budget.

The encoding is byte-compatible with protobuf-net 2.4.8, because a remote host and the app ship
independently. The `[ProtoContract]` and `[ProtoMember]` attributes are tereditor's own (in `Tereditor.Wire`) and
are the schema. These are the rules the generator follows; all of them were observed from protobuf-net:

- Fields are written in ascending field number, whatever the declaration order. Integers, booleans
  and enums are varints. A negative `int` or enum takes the ten-byte sign-extended form.
- Strings and byte arrays are written whenever they are non-null, including when empty. A null is
  omitted. Integers, booleans and enums are omitted at zero or false. `IsRequired` members are always
  written, and a `DefaultValue` member is omitted when it equals that default. A nullable scalar is
  written whenever it has a value. A missing field leaves the constructor's initializer in place.
- A nested message is written whenever it is non-null, even when empty. Repeated messages and strings
  repeat their field. A null element of a message list is written as an empty message, and a null
  element of a string list refuses to encode. A repeated `long` is unpacked, one field per item.
- A `Dictionary<string, string>` is a repeated entry message (key 1, value 2). An empty key or value
  inside an entry is omitted, and a missing one reads as empty. A repeated key keeps the last value.
- On read: unknown fields of every wire type, groups included, are skipped. A scalar that repeats keeps
  its last value, a repeated nested message merges, a list appends, and repeated byte arrays
  concatenate. Undefined enum values pass through. Integers also accept the fixed32 and fixed64 wire
  types. Sub-messages may arrive length-delimited or as groups. Malformed input fails the call: a
  truncated field, a varint too large for its member, a boolean other than 0 or 1, a mismatched wire
  type for a string, bytes, message or list, field number 0, or an unbalanced group.

The `--rpc-codec` check holds the proof (`tests/Tereditor.Checks/Fixtures/rpc-codec/golden.jsonl`). The
golden records were captured from protobuf-net 2.4.8 for every contract type: the
default instance, every member set, zeros and empties, and negatives with nulls. Each record also has
size-boundary and edge samples and hand-built decode-only inputs. A record holds the sample as JSON,
protobuf-net's bytes for it, what protobuf-net decoded from those bytes (or that it refused), and its
re-encoding of that decode. The check requires the generated codec to reproduce each of these exactly.
It also requires every contract type to round-trip built samples, including one whose strings and byte
arrays span several streaming chunks, with measuring and streaming agreeing with the encoded bytes, and
every service method to carry only contract types.

The optional loopback browser credential bootstrap (`POST /browser/connect`) uses JSON, not WebSocket RPC:
`LocalBrowserPairingRequest` (the one-time code; no body asks for approval in the app) and
`LocalBrowserApprovalReply` (a temporary origin-bound credential), written with the source-generated
`LocalBrowserApprovalJson`. `LocalBrowserOrigins.Published` names the published browser client's origin. It adds no
RPC operation. See the [Remote spec](../Tereditor.Host.Remote/SPEC.md#local-browser-approval) for the consent and
validation boundary.

## Language queries

`LanguageAsync` carries its workspace explicitly in a typed request (`LanguageRequestDto`), independent of the
adapter's currently opened project, and names what to do in its `Operation` string; a new operation is a new value of
that string, so an older host answers `unsupported` without a protocol version. The request carries draft
identity/version, UTF-16 positions, an optional server id for path-free lifecycle operations, diagnostic scope and
selected paths, navigation offset and limit (default 200) and optional workspace configuration.
`LanguageReply` carries server state, freshness and coverage, locations, diagnostics and semantic tokens (with
modifier names and container), per-file results, server inventory rows (`LanguageServerDto`: path, state, detail,
version, saved and active configuration, last exit, presentation, dependencies, memory and idle time), detected
project roots (`LanguageProjectDto`), total and truncated counts, semantic-color capability, and the code actions
and resolved text edits of the action, rename and format operations. Operations, results and their meaning are the
[language services spec](../Tereditor.Host.Core/Language/SPEC.md)'s.

`LanguageTermsAsync` is a separate typed request for reviewing and accepting a language server's terms (server,
artifact id, EULA SHA-256, the user's answers to the server's questions); it is a user-interface operation and never
part of the agent-facing language operations.

Host settings carry LSP enablement (16, an explicit `true` default), the language-server launcher configuration
(17), tools (21) and limits (24) as JSON strings; the state snapshot carries per-workspace language metadata.

Air Context is a plugin (`HostProtocol.AirContextPlugin`): the Context RPC service, `SettingsMessage` member 18 (its
visibility) and `StateReply` field 19 (its enabled workspaces) are retired and their numbers are not reused. Its
operations are the plugin's own methods over the generic plugin call.
