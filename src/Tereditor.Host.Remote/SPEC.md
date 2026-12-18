---
id: module-host-remote
type: module-design
status: active
title: Remote host server
parent: group-host
---

# Remote host server

## Responsibility

Serves the host over the wire: a Kestrel HTTP/1.1 server whose `/rpc` WebSocket endpoint exposes the Protocol
services as thin RPC adapters that delegate to Core, with per-call token authentication. It is both a standalone
executable (`Program.cs` calling `HostMain.Run`, a remote host on another machine) and an embeddable library
(`RemoteServer`, `HostListener`), used by remote deployments, the app's optional runtime listener and transport
integration checks.

Windows hosts compose the same terminal service and catalog as embedded Windows
hosting, including recording persistence, MCP identities and plugin terminal seams.
The platform choice belongs to Core's process backend, not to the wire protocol.

## Boundary

- Owns `RemoteServer.cs` (server composition), `HostListener.cs` (the app's runtime listener), `HostMain.cs`
  (environment-driven standalone startup, shared by `tereditor-host` and the desktop app's `--host-only`),
  `WebSocketRpc.cs` (per-call authentication and dispatch into the generated `RpcDispatch.Generated.cs`),
  `RpcConnection.cs` (the calling connection's transport), the RPC adapters `WorkspaceRpc.cs`, `ProjectRpc.cs`,
  `ProjectInspectionRpc.cs`, `SpecRpc.cs`, `LanguageRpc.cs`, `StateRpc.cs`, `TerminalRpc.cs`, `TerminalCatalogRpc.cs`
  and `PluginRpc.cs`, `PluginSurfaceSessions.cs`, `ProjectSessions.cs` (per-call workspace resolution),
  `RequestReplayCache.cs`, `HostErrors.cs`, `McpRoute.cs` (the loopback server), `HeadlessLanguageMcp.cs`,
  `BrowserAssets.cs`, `LocalBrowserConnections.cs` and `PairingCodes.cs`.
- Embedders create an unstarted server and control its lifetime. They may supply terminal services
  and plugin integration points. The app can compose the same loopback server for its own host.
- `RemoteServer.CreateListener` borrows an embedded host's existing state, terminals and plugin runtime.
  `HostListener` serializes runtime Start/Stop, reports the bound endpoint, disposes failed starts and
  prevents restart after disposal. Neither path recreates or owns the borrowed services. Embedded
  listeners have a passive host lifetime, leaving process signals and app shutdown to their owner.
  Listener shutdown allows five seconds for connections to drain, then aborts remaining transport calls.
  Embedded listeners resolve configuration from the executable directory without file reload watchers;
  the current workspace's appsettings files do not configure or delay serving.
- When a listener starts stopping, each connection drains before it closes (`WebSocketRpc`, `RpcPeer.Drain`).
  Unary calls already open (the generated `RpcDispatch.Unary` lists them) finish, and their replies reach the client:
  a remote change that turns Tailscale off gets its answer although the plugin's teardown stops that same listener a
  few milliseconds later. Calls opened after the stop began are refused as `Unavailable` ("The host is stopping.").
  Streams and duplex calls send nothing more and end with the connection. So does a held call the stop itself cancels
  (a replayable mutation runs on the stopping token): its client sees `Unavailable` and retries, not a cancellation.
  The connection then closes with a WebSocket close behind the last reply, not an abort, which could drop buffered
  replies under load. The drain lasts at most two seconds (`WebSocketRpc.DrainBound`), so a stuck or hostile client
  cannot hold the stop open. The `reconnect` check forces a reply that is ready only after the stop began, and checks
  the refusal, the stream and the bound.
- Allowed deps: Core, Protocol, Abstractions, ASP.NET Core/Kestrel.
- Forbidden: the UI or Avalonia; product behavior in the adapters. An RPC
  method maps DTOs to and from Core calls and translates expected failures to
  status codes, nothing more; behavior lives in Core so local and remote paths
  cannot diverge.

## Startup

`HostMain` reads `TEREDITOR_ROOT` (default the working directory),
`TEREDITOR_BIND` (default `127.0.0.1`), `TEREDITOR_PORT` (default 54123),
`TEREDITOR_TOKEN` (optional: without it the host makes a random master token nobody sees, so only paired browsers
can connect), `TEREDITOR_STATE_DIR` (default `~/.tereditor/host` on the host machine), `TEREDITOR_BROWSER_ROOT`,
`TEREDITOR_BROWSER_ORIGINS` and `TEREDITOR_HEADLESS_MCP` (below). It prints `TEREDITOR_HOST_READY <unix ms>` once
listening, for launchers and checks to wait on. Binding beyond loopback is an explicit opt-in via `TEREDITOR_BIND`.

`scripts/mise run host` builds and launches only this host, binding to `0.0.0.0` with `TEREDITOR_TOKEN` or a fresh
session token. It builds Release (Debug on Windows; `TEREDITOR_CONFIGURATION` overrides) and runs
`scripts/host-link.cs`, which prints a terminal QR code and a `tereditor://connect?host=…&token=…` link for the
Android client. The advertised address is the first active non-loopback IPv4 address; set
`TEREDITOR_CONNECT_HOST` to override it. The QR helper uses the pinned QRCoder package through .NET file-based app
support.

## Connection authentication

- `/rpc` accepts any WebSocket upgrade that asks for the `tereditor.rpc.v1` subprotocol, at most 128 upgraded
  connections. Every call is then authenticated on its own: its `authorization: Bearer <token>` metadata is accepted
  when it is the master token (SHA-256 digests compared in constant time, so the comparison leaks neither length nor
  prefix), a Tailscale pairing credential, or a local browser credential for this origin and transport. Anything else
  fails the call as `Unauthenticated`. A call on a pairing or browser credential is rechecked every second while it
  runs and fails as `Unauthenticated` once the credential is revoked or expires.
- Browser assets and `/browser/connect` are the only other routes on this port, and neither needs the token.
- A server cannot be created without a non-blank token; there is no unauthenticated mode.
- The token is a shared host secret, not a user identity: every authenticated
  client has the same authority. It is never written into a DTO or a log line, and terminal children have
  `TEREDITOR_TOKEN` removed from their environment. A remote client's Ghostty relay (the app's `--terminal-relay`
  child) reads the endpoint and token from an owner-only file in a private directory, never from argv.

The handshake is a state-service method behind the same authentication as every other call, so an
unauthenticated peer learns nothing about the host's version.

Each RPC call carries its connection's transport for the host's own decisions (`RpcConnection`, an async-local
set before dispatch): a call is through Tailscale when it authenticated with a Tailscale pairing credential or
came from a tailnet address (100.64.0.0/10, fd7a:115c:a1e0::/48). Direct embedded calls are never tagged.
State replies report it back per connection (`StateReply.ConnectedThroughTailscale`, member 26; older hosts
send false), and `StateRpc.ChangeAsync` refuses (`FailedPrecondition`) plugin-settings changes that would turn off
the Tailscale plugin or what it depends on from such a call (`TailscaleDependence`).

## Composition and state

- One `WorkspaceHost` for the startup root, one `HostStateStore` (persisted in
  the state directory, or in memory without one), `ProjectSessions`, and a
  terminal service. The host owns its `PtyTerminalService`, which records screens in
  the `terminals` subdirectory of the state directory, unless the embedder
  supplies one; supplied terminals outlive the server. A listener without terminals answers attaches with
  "This host does not support terminals."
- `ProjectSessions` resolves each project call from the workspace-root header,
  falling back to the startup root for a missing, relative or NUL-containing
  value, and caches one `ProjectServices` per root. Opening a project uses a
  detached instance so resolution never disturbs a cached workspace. Clients
  therefore never share a current project, and reconnects need no session.
- `RequestReplayCache` deduplicates the project service's save, Git action, branch action, `.tereditor` exclude,
  workspace action, file import, prompt image save, revert, undo, pull-request opening and open-in-editor, and the
  state service's change. Clients send replay metadata for exactly these methods (`ReplayHeaders.IsReplayable`; `--reconnect`
  fails when the two lists differ). A call carrying
  `x-tereditor-client` and `x-tereditor-request` runs once per pair, detached from the call so a dropped
  connection cannot abandon it half done (it ends with the host instead); a replay of the pair awaits and
  returns the same outcome, success or failure. The request's method and serialized bytes are its
  fingerprint: an id reused with another payload is `InvalidArgument`. The bytes are hashed and replies
  weighed as the codec streams or measures them, never held whole, so a replayed upload costs no second
  copy outside the connection's byte budget. Each call's `x-tereditor-resume`
  names the client's still-unresolved ids and every other settled result is released. A client may hold
  512 requests (`ResourceExhausted` beyond) and 16 MiB of serialized replies; a reply over that budget is
  not kept and a replay of it is `FailedPrecondition`, never a second run. At most 64 clients are
  remembered, the least recently seen one without running work going first. Results are memory only, so
  a restarted host runs a replay afresh. A call without the metadata simply runs.
- State, lifecycle and file watch streams end on application stopping, so graceful shutdown never
  waits for watchers; the stop drain does not wait for them either. Changes are broadcast to every subscriber as full
  snapshots. A file watch captures the request's workspace root and delivers relative paths, Git metadata
  invalidation and rescan requests until the client cancels or the host stops.
- An embedded app can start and stop authenticated WebSocket serving while it runs. Remote clients
  share its live state, plugins and terminal service; the app keeps its direct adapters and project
  sessions. Stopping serving cancels remote state, file, plugin and terminal streams, detaches
  remote terminal attachments, and leaves shells and local calls alive. The app stops serving
  before disposing plugins, loopback routes or PTYs at exit. No second state directory is opened.
- The `serve-on-start` host setting (default off) makes the desktop app start serving once after its windows
  open, off the UI thread, with `HostListener.StartOnLaunchAsync`: the default loopback address and port and the
  listener's own random session token, exactly what the Settings › Host toggle starts, so it opens nothing wider
  and pairing and tokens are unchanged. A failed start (port in use) never throws or stops the app; it is kept in
  `HostListener.StartFailure`, raised on `Changed` and shown in the Host page's status line until a later start or
  stop. Turning the setting on while running does not start serving.
- Plugin and loopback cleanup run without the caller's synchronization context before the host
  releases its terminals. Stopping an embedded server from a UI thread must not deadlock its cleanup.
- A terminal call is one attachment: dropping the call detaches, and the shell
  keeps running on the host until it exits, its tab closes or the host stops.
  Output goes to the client that holds the session and to every watching call; another plain attach takes
  the session over and the previous holder's call ends with a detached frame. A watching call reports the
  holder's grid with every frame, and its data, resize and kill messages change nothing.
- Kestrel's request body limit is `FileLimits.SaveMessageBytes`, the same size as the WebSocket RPC message limit.

## Plugins

- `RemoteServer.Create` composes a `PluginRuntime` from the state directory (external plugins under
  `<stateDir>/plugins` and the plugin folders are listed, and run in their own runner processes in Developer Mode), the state store, the host's `PtyTerminalService`, the loopback server
  and the Tailscale serving bridge, starts it before the first client can call, and disposes it first when the host
  stops, before the loopback server, the language servers and the terminals. `PluginRpc` maps `IPluginRpc` onto it; a
  `PluginCallException` becomes the status code the contract names, and subscription streams end on application
  stopping.
- `PluginRpc.SurfaceAsync` serves remote clients' sessions with external plugins' processes through
  `PluginSurfaceSessions` (a singleton in both `Create` and `CreateListener`), the
  runtime being the `IIsolatedUIHost`. A session has a random token and outlives a dropped call by `Grace` (20
  seconds), so the client can resume it; a resume while the old call still looks alive replaces it, and a message
  on the replaced call is ignored and sent again. A client that ends its messages closes the session; one that
  breaks the session's protocol (a numbered message missing) loses it. The host holds at most 256 sessions, and a
  client that leaves 4,096 numbered messages unacknowledged loses its session. Messages from the client are
  applied in order on the call's reader; calls into the plugin run beside it. Each frame message the relay checked
  is split into surface messages under 1 MiB (`HostedSurfaceSession.Split`); frames are dropped while no call
  carries the session. A popup's or dialog's opening, moves and closing, and cursor, caret and accessibility tree
  changes, are numbered messages, so a resumed client hears them. The shipping compositions set the isolation seam
  (`PluginRunnerLocation.Seam()`), so in Developer Mode every client of a remote host shows an external plugin's
  surfaces; a build of the remote host stages the runner beside it (`Tereditor.Plugins.Runner/Stage.targets`).
- The host serves plugin assets a client asks for through `ReadFileAsync`, contained in the plugin's
  directory (for an external plugin, its assets directory only), so a remote host's plugin icons reach the
  local app.

## Loopback server: MCP and plugin routes

- `LoopbackServer` (`McpRoute.cs`) is a loopback-only HTTP/1.1 server (agents' MCP clients do not speak
  prior-knowledge HTTP/2) on a random port that starts on first use of its `BaseUrl` and stops with its host: a
  remote host starts it once listening, the app's own host before its first shell (`LoopbackTerminals`) or when a
  plugin asks for its URL. It serves:
  - `POST /mcp/<token>`, where `GET` and `DELETE` answer 405, since every tool is request/response and there is no
    SSE stream or session;
  - `POST /mcp/<token>/edit-diagnostics`, the agent edit hook's diagnostics of the files a hook input names, from
    servers already running (the hook output JSON, or 204; Claude Code plugin SPEC);
  - `/plugin/<id>` and `/plugin/<id>/<subpath>` for any method, which reach the plugin runtime's route dispatch and
    answer 404 for an unknown, disabled or routeless plugin. A route may answer 204 or 304 without a body.
- Every route is a request delegate that reads its route values itself: minimal-API delegate binding is
  reflection-based and would keep the host from NativeAOT. The same holds for the headless `POST /mcp`.
- The route token is the per-terminal identity `PtyTerminalService` mints and stamps into the shell as
  `THINKRAIL_MCP_URL`; it resolves to that terminal's workspace root and nothing else. An unknown or closed
  terminal's token is 404 before any protocol handling. The host bearer token is never involved and never
  reaches a shell.
- The protocol is Core's `McpServer` (see [Specs.SPEC.md](../Tereditor.Host.Core/Specs.SPEC.md)). A terminal's table
  is the host's workspace tools (`set_title`, `workspace_create`, `workspace_delete`, `workspace_emigrate`; source
  "Workspaces"), the active plugins' tools for that terminal, and the language tools (`lsp_diagnostics`,
  `lsp_navigate`, `lsp_status` and the refactoring tools; source "Code intelligence"), with the resources they
  expose. The language tools serve every agent, whatever plugins are enabled; their behavior is the
  [language services spec](../Tereditor.Host.Core/Language/SPEC.md)'s.

## Headless MCP route

The standalone host may explicitly enable `TEREDITOR_HEADLESS_MCP=1` to expose `POST /mcp` with the language tools
and the enabled plugins' tools for the configured root, without a GUI, terminal or agent. The plugin tools are read per
request, so a plugin turned off stops serving at once. It requires the host bearer token, compared as a constant-time
digest. This grants host-level workspace access; it is not a terminal-scoped credential. The route is absent by
default and offers no license-acceptance operation. Malformed JSON receives a JSON-RPC parse error.

## Language queries

`LanguageRpc` maps typed language queries and the terms review to the host-owned service
([language services spec](../Tereditor.Host.Core/Language/SPEC.md)). Terms review and acceptance are project RPC only:
no MCP route exposes an acceptance operation, so an agent's credential cannot acknowledge an agreement, and downloads
stay on the host. Host shutdown ends language processes, while stopping an embedded listener leaves them alive.

## Decisions and trade-offs

- No process isolation: a fatal fault in a Core operation takes the host down.
- No cross-process coordination: two hosts pointed at one state directory are
  last-writer-wins.
- Commands return values directly; host-state snapshots, lifecycle events, workspace file changes, plugin
  subscriptions and terminal output stream.
- Expected failures (I/O, argument, invalid operation, access) become
  `FailedPrecondition` or `InvalidArgument` with the message as detail; other
  exceptions stay internal errors. A vanished folder in a listing is `NotFound`. A `HostException` from the project or
  state service additionally names its code in the `x-tereditor-error-code` trailer.

## Not built

- Host HTTP endpoints for worktree files used by relative Markdown images.
- A bounded, idempotent shutdown that settles work and disposes sockets, PTYs and
  watchers, awaited by every launcher, with SIGINT/SIGTERM handling and crash
  logging.
- Resolving the login-shell `PATH` at boot.
- Structured leveled diagnostics with rotating on-disk logs.

## Tailscale pairing

The optional [Tailscale plugin](../Tereditor.Plugins.Tailscale/SPEC.md) supplies approved client-token
validation through its injected serving bridge. The listener accepts those tokens alongside its configured
master token, rejects revoked tokens, and aborts existing calls within one second of revocation. Embedded
serving can start on the Tailscale address after approval. When the shared listener cannot be reached there, or
Serve on start owns it and it is not running, `HostListener` runs a second listener on that address over the same
state, plugins and terminals, with an unpublished random token and no local browser pairing. `TailnetEndpoint` names
it, `Changed` announces its start and stop, and `StopAsync` and disposal stop it with the shared listener. Both
take the pairing gate first, so a pairing under way cannot open a listener after the stop. A standalone host serves
Tailscale only when `TEREDITOR_BIND` is any address or the tailnet address. The plugin owns bootstrap and peer
identity; Remote owns WebSocket RPC listener lifetime and authentication.

## Remote transports and browser assets

The normal host endpoint accepts WebSocket RPC at `/rpc` for desktop, Android and browser clients.
`WebSocketRpc` authenticates each call's bearer metadata and dispatches the generated method table
directly into the existing RPC adapters. Tokens never travel in URLs. The desktop listener's endpoint and token work
for every client.
The standalone host can serve public browser assets from `TEREDITOR_BROWSER_ROOT` on the same port,
with COOP/COEP isolation headers. `TEREDITOR_PORT` configures that single endpoint.
`BrowserAssets` negotiates precompressed Brotli/gzip sidecars for GET/HEAD using Accept-Encoding
quality values, with Brotli preferred at equal quality. Content types describe the original asset;
Vary: Accept-Encoding and representation-specific static-file ETags preserve cache correctness.
Missing/stale sidecars fall back to identity, or 406 when identity is explicitly forbidden.
Default documents retain negotiation; direct sidecar URLs return 404. Compression applies only
to public static assets, never RPC. No request-time compression is performed.
The bundle's `tailscale/` directory (the browser's lazily downloaded Tailscale node, its manifest and licenses)
is served the same way; nothing requests it until the user downloads Tailscale in the browser.

File-transfer RPC maps entry names, directory flags and bytes to the host import operation, preserving
the expected workspace and optional destination. The reply contains host paths. File actions preserve
the expected workspace so a client switch cannot redirect a pending drop.

## Local browser approval

An embedded app listener offers POST `/browser/connect` to loopback browser origins. Both TCP
endpoints and the HTTP Host must be loopback; the Origin must be a canonical HTTP(S) loopback
origin. Missing/null, nonlocal and malformed origins are rejected before any prompt or CORS
permission. OPTIONS preflight returns only the validated origin and never asks for consent.
A standalone server has no window to ask, so it answers this endpoint only for a pairing code (next section) and otherwise keeps token authentication.
The reply is `{"token":...}`, written and read with the web defaults from the Protocol's source-generated
`LocalBrowserApprovalJson`.

`HostListener` owns one `LocalBrowserConnections` generation per Start/Stop. The app supplies an
asynchronous consent callback; no window or handler means deny. One request can await consent
at a time, requests expire after two minutes, denials have a short cooldown, and grants are bounded
to 32 per listener. Cancellation, timeout or stopping the listener dismisses the prompt and issues
no credential. The response is no-store and returns a newly generated 256-bit credential, never
the listener's master token.

Every approved credential is bound to the exact browser Origin and loopback transport on each
RPC call. It can reconnect during the browser session. In-memory origins are listed in the local
Host settings, where Revoke access invalidates all sessions from that origin. Existing subscriptions
are canceled within the one-second credential recheck interval; new calls fail immediately.
Stopping/restarting the listener forgets grants and rejects old credentials. Manual master-token
and Tailscale authentication are unchanged. Approval is transport bootstrap rather
than a host domain operation, so the typed RPC contract and protocol version are unchanged.

The transport checks cover loopback addresses without DNS trust, Host/Origin
validation before prompting, exact-origin CORS, pending-request exclusion, denial cooldown, client
cancellation (including a callback that ignores cancellation), real authenticated WebSocket calls,
wrong/missing origins, master-token compatibility, active-call revocation and restart expiry.
Headless app checks additionally exercise the compiled consent dialog, Deny focus/Escape, browser
cancellation, Settings revocation and dismissal when the listener stops.

## Browser pairing

The browser client at the published Pages origin (`LocalBrowserOrigins.Published`, `https://commandertvis.github.io`) is allowed, beside loopback origins, to request a credential from `/browser/connect`.
The origin must match exactly: scheme, host and port, no path, no userinfo, no look-alike suffix. Both TCP endpoints and the Host header must still be loopback, which also stops DNS rebinding.
`TEREDITOR_BROWSER_ORIGINS` (comma separated, standalone host) adds exact origins; nothing else widens the list. The embedded listener's consent dialog names the page's origin.

The standalone host (`HostMain`, run by `tereditor-host` and by the desktop app's `--host-only` before any window or Avalonia exists) pairs on a loopback bind only. It prints `Host address` and a `Pairing code` to its terminal (stdout; never a log, URL or file), `XXXXX-XXXXX` from a 32-character alphabet,
50 bits. `PairingCodes` keeps only its SHA-256 and one code is live at a time: valid for 5 minutes, redeemable once, burned after 5 wrong tries, and replaced (and printed again) after a use or a burn.
Enter in the terminal prints a new code. Without `TEREDITOR_TOKEN` the host makes a random master token nobody sees; with one, that token works as well. The page sends `{"code": ...}` in the POST body.
A wrong, used, expired or burned code is the same 403 and a failed request starts the 2 s cooldown (429) that denied approvals already have. A refused origin or Host header never looks at the code, so it cannot burn it.

The credential is the existing grant: 256 random bits, answered once, bound to the page's origin and loopback transport on every RPC call, listed and revocable by origin. `LocalBrowserConnections` keeps only the
SHA-256 of each credential (a log, memory dump of the table or a revoked list shows no usable secret), and every grant expires: unused for one hour (each accepted call renews it, so a connected page keeps its session), and
never later than 12 hours after it was issued. After that the page pairs again; it keeps nothing but the session-storage credential. The preflight answers `Access-Control-Allow-Private-Network` when Chrome asks, only after the
origin and Host checks.

Threat model:

- A page on another origin, or a page that spoofs one: refused by the exact origin match before any prompt, code check or CORS header; browsers set Origin, scripts cannot forge it.
- DNS rebinding: the Host header must be a loopback name, so a rebound name is refused.
- Another origin on the Pages host: every repository site under `commandertvis.github.io` shares this origin. A page there could ask, but still needs the code or the user's consent. Self-hosted clients use `TEREDITOR_BROWSER_ORIGINS`.
- Other local users: the code is on the terminal of the user who started the host, and the port is reachable by any local process. A process that guesses is limited to 5 tries per code and one request per 2 s; it cannot read the code.
  A local user who can read the host's terminal or process memory is already that user.
- Token leak: the credential is never in a URL or the `TEREDITOR_TOKEN` variable, only in the page's session storage; it works only with the same origin from loopback, expires, and is revoked per origin.
- Replay: a code works once; a credential from another origin, or after expiry, revocation or a restart, is refused.
- Brute force: 50-bit code, 5 tries, 5 minutes; 256-bit credentials.
- Container or network exposure: pairing is off unless the bind is loopback; a container publishes the port as `127.0.0.1:port`. The container image does not run this host yet.
- Not covered: malware running as the same user, a browser extension on the Pages origin, and a stolen unlocked session. The code and the printed address are shown on the terminal, so share no screen recording of them.
