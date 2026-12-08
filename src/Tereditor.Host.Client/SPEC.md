---
id: module-host-client
type: module-design
status: active
title: Host client adapters
parent: group-host
---

# Host client adapters

## Responsibility

The UI's only route to a host. Each host abstraction has two implementations of
the same interface: a direct local adapter delegating to Core in-process, and a
remote proxy over code-first WebSocket RPC. The composition root (`App.cs`) picks one per
service from the chosen connection or `TEREDITOR_REMOTE`; nothing downstream knows which it got, which is
what makes remoteness an adapter choice rather than a mandatory daemon.

## Boundary

- Owns `HostAdapters.cs` (`IWorkspaceHost`), `ProjectAdapters.cs`, `ProjectInspectionAdapters.cs`,
  `SpecAdapters.cs` and `LanguageAdapters.cs` (together `IProjectServices`), `StateAdapters.cs`
  (`IHostStateService`, `HostCapabilities`), `TerminalAdapters.cs` (`ITerminalService` and the remote terminal
  session), `TerminalCatalogAdapters.cs` (`ITerminalCatalogService`; refusals surface as the exceptions the local
  catalog throws, and a host without the service as `NotSupportedException`), `PluginAdapters.cs` (`IPluginService`),
  `IsolatedUIAdapters.cs` (`RemoteIsolatedUIHost`, the remote `IIsolatedUIHost` of external plugins' UI halves),
  `HostCalls.cs` (`HostConnection`, `HostRequest` and what every unary project and state call shares),
  `WorkspaceMessages.cs` (workspace record mapping), `RemoteErrors.cs` (transport failure classification for callers
  that do not see wire types), `RpcChannel.cs`, `RpcTransports.cs`, `StreamTransports.cs` and
  `LocalBrowserApprovalClient.cs`. The local side of an isolated UI session is the host's `PluginRuntime` itself, so
  it has no adapter here.
- Local adapters are pure delegation: no sockets, serialization or copying.
- Remote adapters own channel setup, the bearer token on every call, per-call
  deadlines, mapping DTOs to Abstractions records, and reconnection.
- Allowed deps: Abstractions, Protocol, System.Net.WebSockets, and `Tereditor.Plugins.Isolation` for the session and
  surface interfaces and the frame caps the remote isolated UI adapter implements and applies (no Avalonia).
- Forbidden: Core, Remote, the UI or Avalonia; requesting or persisting
  current-layout state.

## Behavior

- `RemoteIsolatedUIHost` opens one `SurfaceAsync` call per session (Plugin API spec, UI halves). Everything a caller
  does on a session or surface only queues a message, so the UI thread never waits on the network. Results of the
  calls it makes into the plugin come back by call id. Every frame, popup, dialog, cursor and caret is held to the
  surface protocol's caps again (`SurfaceState`) before the client's control sees it; one that breaks them closes that surface with the reason. The same holds for the accessibility tree.
  The plugin's calls wait for the app in a queue of 1,024, the local host's cap: one more ends the session with
  the reason and closes it on the host.
  When the call drops for a transport reason, the session reconnects with the channel's backoff and resumes with its
  token for up to `Grace` (20 seconds, as the host's): it sends again what the host did not acknowledge and asks every
  surface for a keyframe, dropping frames until it arrives. A resume the host refuses, or a grace that runs out,
  ends the session with an `IOException`, so its module tells the app, which opens a new one. Disposing it ends its
  messages, which closes the session on the host.
- Every remote call carries `authorization: Bearer <token>`; constructing a
  remote adapter without a token fails immediately.
- Deadlines: 15 s for workspace, terminal control and terminal catalog calls; 60 s for project, Git, state and
  plugin calls. The host's own network Git budget must stay under that ceiling so its error, naming the ref, wins the
  race against a bare deadline. Longer deadlines: branch status 1 minute; pull request opening, branch actions and
  workspace actions 5 minutes (they push, run the repo hosting provider's tool or create worktrees); language
  operations 5 minutes (7 for a code action, since a browser sign-in waits up to six); language terms review
  15 minutes (download and verification). Long-lived streams (state, lifecycle, file and plugin watches, terminal)
  carry no deadline.
- `HostRequest.WithTimeout(value)` replaces that deadline for the project and state calls the current
  async flow starts until the scope is disposed; scopes nest and restore the enclosing one. It is for a
  call the host answers only after a person acts. Raising it is safe; lowering it below the host's own
  budgets hides their errors behind a bare deadline. The embedded host has no deadline and ignores it.
- Channels reconnect quickly (250 ms initial, 3 s maximum backoff) instead of
  long waits, because an interactive client is waiting.
- The project adapter remembers the root it opened last and sends it with each
  call, so the host needs no per-client session and a reconnect resumes silently.
  A window uses one adapter per workspace, so that root is fixed; the adapters share one connection.
- `HostConnection` is one client's identity towards a host; the composition root shares one between the
  state proxy and every window's project proxy. A mutation (`ReplayHeaders.IsReplayable`) carries that
  identity, a request id and the connection's unresolved ids. When its call ends `Unavailable`, the
  channel sends it again under the same id with the channel's reconnect backoff until a reply is read,
  the caller cancels or the call's own deadline passes, and the host answers with the first run's outcome:
  an accepted mutation neither reports a false failure nor runs twice. Replay needs the host's
  deduplication, so it happens only when the last handshake reported `HostProtocol.RequestReplay`;
  otherwise a mutation lost with its connection fails to the caller. Reads are not replayed.
- `HostConnection` is also the connection status surface: `Status` (`Connecting`, `Connected`,
  `Disconnected`), a `Generation` that is 1 for the first connection and rises by one per reconnect, and
  `Changed`. The owner of the state subscription reports transitions (`Report`), since a delivering state
  watch is the one signal that the host is reachable; an embedded host is connected at generation 1 for
  good. A consumer re-reads under each new generation instead of retrying each of its own subscriptions.
  Workspace rows are part of that read: the host's workspace records (`HostState.Workspaces`,
  `ListWorkspacesAsync`) are read again under the new generation, so a row whose branch or name changed while the
  client was away is corrected. The lifecycle stream (`WatchLifecycleAsync`) replays nothing, so its consumers
  rehydrate from the snapshot after a reconnect.
- The state watch yields complete snapshots and ends with an exception when the
  transport drops; the caller (`SharedState`) resubscribes and receives a fresh
  snapshot, so nothing missed while disconnected stays stale. A watch on a disposed channel
  (`ObjectDisposedException`) never recovers, so the caller stops instead of resubscribing.
- A remote terminal session attaches, retrying a connection that fails before
  the host's reply with the same fresh attach, so a lost reply still yields one
  shell and one replay. After a mid-stream loss it reconnects from its last read
  position for up to `ReconnectTimeout` (30 s), queues a reattach replay ahead of
  new output, and keeps the last requested size for the reattach. A start
  failure (`FailedPrecondition`) surfaces as an `IOException` with the host's
  reason; only transport-level failures are retried. Exit and detach are one-shot
  outcomes, never replayed; a session has a single reader. A TCP connection that carries a terminal is pinged, so
  one that died silently fails within the keep-alive and its sessions reconnect.
- A `unix:` address dials a Unix domain socket instead of TCP.
- A terminal attach carries the tab key, and the first attached reply's prefill
  becomes the session's `Prefill`; a reconnect's attach never sets it again.
- A remote session is a watcher when the host's first reply says so, and a reconnect resumes in the role it
  has: a watcher asks to watch again, a holder never does, so losing the session while disconnected still
  ends in a detach. `Grid` follows the replies; a host that reports none leaves it at the requested size. A
  chunk that only changes the grid is passed to the reader empty.
- The local plugin adapter passes params, results and payloads through as objects.
  The remote one writes them as JSON with `PluginJson.Options`, by the value's runtime type, which a
  registered context must name, and returns
  `JsonElement`s (null for JSON `null`), so callers read every value with
  `PluginJson.Convert`. It maps `NotFound`, `FailedPrecondition`, `InvalidArgument`
  and `Unknown` back to the same `PluginCallException` a local call throws; other
  status codes stay transport failures, except that a call or subscription the caller
  cancels ends with `OperationCanceledException`, as locally. A subscription ends with
  an exception when the transport drops, and the caller resubscribes and re-reads its snapshot. A plugin file read
  is one RPC message, so the 144 MiB message limit bounds it.
- Remote host-state snapshots map plugin namespaces back to `JsonElement` objects,
  the roster, agent records and the platform (null when the host sent none).

## Decisions

- The local adapters run Core on the thread pool (project operations, language requests and shared-state changes),
  because Core awaits without leaving the caller's context and a call made from the dispatcher would otherwise persist
  state, start processes and parse their output there.
- Same interface, two adapters, rather than a local loopback server: embedded
  mode pays no socket or serialization cost, and local/remote parity is checked
  against one contract.
- The remote state adapter sends the client's protocol version in the handshake and maps `Unimplemented`
  to version 0. `HostCapabilities.Supports(version, introducedAt)` treats no handshake (null) and a lower
  version as unsupported; the UI gates features through `SharedState.Supports(introducedAt)`, which is false until
  the handshake answers and again while disconnected.
- The project adapter rethrows a change write refusal (the `x-tereditor-change-code` trailer) as the
  `ChangeException` the embedded host throws, so callers branch on one type.
- `HostCalls.cs` holds the interceptor every unary call of the project and state proxies passes through.
  It rethrows a failure carrying the `x-tereditor-error-code` trailer as `HostException`; any other failure
  stays an `RpcException`, so having a code is how a caller tells a specific failure from a failed call.
- One channel per adapter; ordering is per WebSocket RPC call, and state convergence
  relies on full snapshots with revisions rather than on cross-call ordering.

## Not built

- Version gates for the operations that have no `HostProtocol` constant (path inspection, pre-warm, spec graph,
  durable-spec query); a client cannot tell an older host that lacks them.
- An HTTP base derived from the endpoint for host-served worktree files.

## Shared WebSocket calls

`RpcChannel` implements the typed wire client for every remote platform. Adapters share reference-counted
connections by endpoint, client identity and heartbeat configuration. Concurrent calls multiplex within
those connections. Cancellation, deadlines, bounded queues and receive credits follow Protocol's contract.
The channel owns mutation replay and domain error translation; typed generated proxies require no dynamic
code generation in WASM. Terminal fault injection wraps the typed terminal interface.

File imports map the same bounded byte/entry request through direct and remote adapters and return
host paths. File actions preserve the optional originating workspace. Client paths are never sent
as host source paths by the import API. Prompt images follow the
[Abstractions spec](../Tereditor.Host.Abstractions/SPEC.md#surfaces).

`LocalBrowserApprovalClient` owns the optional loopback browser credential bootstrap: approval in the app or a
pairing code. It validates literal loopback HTTP(S) targets without DNS lookup, posts using the browser-provided
Origin, consumes the Protocol JSON reply and returns only the temporary credential to the UI. HTTP
rejections retain their status codes for connect-screen guidance. The caller owns cancellation
and the approval deadline; no shorter HttpClient timeout interrupts the two-minute app prompt.

`RpcTransports.RegisterTransport` scopes a fresh HTTP handler factory to an exact endpoint, normalizing
HTTP/WebSocket schemes. It supports private userspace network routes without process-global proxy
settings. Pool identity includes the registration, preventing ordinary or replacement routes from sharing
a private connection. Every reconnect creates a new handler; failed attempts and final connection teardown
dispose it. Registration disposal affects new channels; existing channels retain their selected route
until disposed. Duplicate active registrations are rejected. Unix sockets and browser-default sockets
keep their own path; handler registrations are unavailable in browser builds.

`RpcTransports.RegisterStreamTransport` registers a stream dialer instead, for networks that offer TCP streams
but no sockets or custom handlers (the browser's own Tailscale node). Each connection dials a fresh stream, runs
the client WebSocket upgrade over it (`StreamHttpHandler.ConnectWebSocketAsync`: random key, accept-hash and
subprotocol verification, bounded response head) and wraps it with `WebSocket.CreateFromStream`. A registered
route is exclusive: a failed dial never falls back to ordinary sockets. `StreamHttpHandler` carries plain HTTP/1.1
over the same dialer for pairing (one request per connection, no redirects, Content-Length, chunked or
close-delimited bodies); it refuses HTTPS because the private network encrypts the transport.

## Language queries

Local language requests run off the dispatcher. Remote requests preserve the explicit workspace and
map caller cancellation back to `OperationCanceledException`; the current project cannot retarget
an in-flight request. Every field of the request and result (diagnostic scope and coverage, pagination, previews and
bodies, server inventory, workspace configuration, project roots, code actions and edits) maps identically through
both adapters, and dependency files keep their read-only state. Language terms review runs on the workspace host,
which prepares the managed distribution when needed; cancellation reaches the host, clients never read installation
files locally, and older hosts report the operation unavailable.
