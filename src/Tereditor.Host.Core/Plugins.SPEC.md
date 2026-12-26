---
id: submodule-host-plugins
type: submodule-design
status: active
title: Plugins — the host-side plugin runtime
parent: module-host-core
depends-on: [module-plugin-api, module-host-abstractions, submodule-host-state, submodule-host-terminals]
---

# Plugins — the host-side plugin runtime

## Responsibility

Turns the builtin plugin host halves (`BuiltinPlugins.All`) and the external plugins it discovers
(`<stateDir>/plugins/<id>/tereditor-plugin.json` plus every root in `HostState.PluginPaths`) into one running
`PluginRuntime`: a roster the host publishes on its shared state, a method/channel/route dispatcher, the MCP
tools a terminal's agent sees, the plugin file read the app reads assets through, and the
terminal, workspace and settings fan-out every active plugin's host context subscribed to. `PluginRuntime` is
the composition root and implements `IPluginService`; every other file in `Plugins/` is a leaf it wires
together. The contract it implements is [the plugin API](../Tereditor.Plugins.Api/SPEC.md).

## The boundary

Every core capability arrives as one injected object, `PluginHostSeams`: the state directory, the host
state store (read `PluginSettings`/`PluginPaths`, publish the roster and the agent records, register the
namespace validator), the loopback server's base URL and route table, the terminal service's plugin seams
(token, resolve, agent record, host-side write, environment contributors, lifecycle observer, revive hook,
process table), the workspace reads and watcher, the bounded Git runner, and a logger. No file in `Plugins/`
reaches a sibling service's internals directly; the composition (`App.cs` for the app's own host,
`RemoteServer.Create` for a remote one) builds the seams from the real services. Everything that reaches a
plugin author (`IPluginHostContext`, `PluginManifest`, `PluginContract`) is the API's public surface,
implemented here and never redeclared.

| File | Holds |
| --- | --- |
| `PluginRuntime.cs` | the composition root: discovery and rescan, the reconciler, activation and teardown, dispatch, subscriptions, routes, the file read, settings validation, tools and terminal fan-out |
| `PluginWorkspaces.cs` | H12 project and workspace reads, and lifecycle events derived from host-state snapshots |
| `PluginHostSeams.cs` | `PluginHostSeams` and `IPluginTerminalSeams` |
| `PluginHostContext.cs` | `IPluginHostContext` for one activation, with the live activation compare |
| `PluginRegistry.cs` | entries, activation tables with the drain counter, topological order, contract intake |
| `PluginDiscovery.cs` | manifest intake and the scan of plugin roots |
| `WorkspaceFileWatcher.cs` | one activation's coalescing lease on the shared workspace watcher pool (`OnFilesChanged`); idempotent admission, released on removal, project close and deactivation |
| `BuiltinPlugins.cs` | Builtin plugin manifests and their optional host modules; PDF preview and file icons are core functionality |
| `PluginHostContext.Language.cs` | the language settings and service calls the Code Intelligence page makes through its host half |
| `PluginSuspension.cs` | the `suspendedBy` mark a dependency cascade leaves in a dependent's settings ([Settings namespaces](#settings-namespaces)) |
| `PluginRuntime.Isolation.cs`, `Isolation/` | external plugins in a runner process (Developer Mode): its start, the host half's stand-in contract (`IsolatedHostModule.cs`), the runner and runtime it is found on (`PluginRunnerLocation.cs`), the files stamp Reload compares (`PluginFiles.cs`) and the relay of their surfaces ([No external code](#no-external-code)) |
| `WorkspaceEnvironments.cs` | the workspace environment pipeline ([H22, H23](#workspace-environment-pipeline-h22-h23)) |
| `AgentSessionOwnership.cs` | who has an agent session open on this machine, for the revive gate ([Terminals](#terminals)) |
| `CorePrompt.cs`, `ProjectInstructionsFile.cs` | the host's own instruction sections and the project's `.tereditor/instructions.toml` ([Agent instruction sections](#agent-instruction-sections)) |
| `ProcessHostSeam.cs` | the Web Worker usage a browser host lends the Processes plugin where there is no process table |

The runtime runs where the host runs: in the app's process for its own host, inside `Tereditor.Host.Remote` for a
remote host, and inside `tereditor-headless` (`Tereditor.Host.Headless`) for headless tereditor. A remote client never runs a host half. Only builtin host halves run in the host's process: an external
plugin's run in its own runner process, in Developer Mode, and nothing here loads an assembly at runtime, which keeps
the host publishable as NativeAOT.

## Shared chat contract

An agent plugin that offers a chat mode lists `ChatContract.Methods` and `ChatContract.Updates` (project `Tereditor.Plugins.Chat`, which
depends only on the plugin API) in its own contract, so the wire names stay under the plugin's id, and gives the shared chat view
(`Tereditor.Plugins.Chat.UI`) a `ChatAgent` description. The core references the contract project through the plugin, never the view.
See `src/Tereditor.Plugins.Chat/SPEC.md`.

## Manifest-only builtins (no host half)

A builtin plugin whose manifest declares no host half is registered from its manifest alone: the entry carries a
manifest and no module. Activation finds no host half and goes straight to `Active` with no activation tables;
deactivation has nothing to tear down. Every module-scoped lookup (roster channels, method dispatch, tools)
already guards on the module being present, so a host-less builtin contributes an empty wire surface. It is
visible in the roster (enable and disable in Settings, its `Contributes`) and otherwise inert on the host.

## The roster state machine

A registry entry is `Active`, `Disabled`, `Failed` or `Refused`. Builtin entries always have a real id. External
entries start out either upserted (a valid manifest, real id) or refused (an unreadable or invalid manifest,
keyed `__refused:<directory>` since there is no id to trust). `Refused` is terminal until a rescan sees the
directory's manifest turn valid, at which point the stale `__refused:*` entry is dropped and a fresh id-keyed
entry takes its place; the reverse (valid to invalid) tears down any live activation and replaces the entry with
a refused placeholder the same way. `Failed` is terminal until `RetryAsync(id)` moves it back to `Disabled`, or until its settings turn it off: the
reconciler never retries a failed plugin on its own, so one plugin's crash cannot become a retry storm.

The state calls the runtime's settings validator and dependency cascade with no lock held, and they may run more than
once for one change, so they only read. The runtime reads the state (the plugin settings the start-up language server list
needs) before it takes its own lock: reading it probes folders, and the runtime must not build the language service
under that lock. A state that called back under its own lock once hung both threads forever when a settings change met a
language server request before the first reconcile settled, and every host call behind them waited.

Upserting an unchanged manifest (a rescan re-discovering an external plugin whose directory is untouched) is a
no-op beyond refreshing its directory. A genuinely different manifest resets the state to `Disabled`, so the
next pass decides again.

The reconciler computes, per plugin, `desired = explicit PluginSettings[id].enabled ?? (builtin ?
manifest.EnabledByDefault : false)`, ANDed with every dependency being known, not failed or refused, at the
declared wire version, and itself desired, computed dependency-first over the registry's topological order so a
dependency's desiredness is resolved before its dependent reads it. External plugins never auto-enable. An
enabled external plugin is desired only behind the isolation seam (`PluginHostSeams.Isolation`, below) and with
Developer Mode on: after the dependency check, which gives its reason first, the pass marks it `Refused` with "External
plugins are not supported in this version." when the seam is null (a browser's host, and the checks' bare runtimes),
with "Turn on Developer Mode in Settings › Plugins to run external plugins." while `HostSettings.DeveloperMode` is off, and with the
seam's own reason otherwise. Like a dependency refusal, this one is decided again on every pass, so turning the plugin
off returns it to `Disabled`; a change of Developer Mode schedules a pass, and a running plugin that pass refuses is
stopped and shows the reason. Activation refuses an external entry the same way, so no path reaches its code. Changing a builtin's
`EnabledByDefault` needs no migration: profiles with an explicit stored `enabled` keep it, profiles without one
follow the new default. Renaming a builtin's id moves its stored namespace in `HostStateStore` once at load (Air Governance's `air-governance` became `air-gateway`; see HostState.SPEC.md); plugin RPC routes are keyed by the id, so old and new ids never share a route.
A plugin whose manifest lists the host's kind (`PluginHostSeams.Kind`, default
`OperatingSystem`) in `UnavailableOn` is refused before any of its code loads, with the reason
`plugin <id> is not available in the Playground`; its dependents follow through the ordinary dependency refusal.
Every language server plugin except CSS lists `PureWeb`, so a browser tab's catalog holds only `css` (the one server its page runs in a Web Worker). With a non-empty catalog the `lsp_*` MCP tools and the Code intelligence prompt section stay; when the catalog is partial the section names the servers the host provides and says every other file type has none. With an empty catalog the tools and the section are left out. A browser host answers a language request for a file no catalog server owns with `unsupported` before it touches the workspace, a probe or a process. The UI reads the same facts from the roster (`LanguageSupport`): Code Intelligence, its settings page and the language keymap group need at least one available server, and the editor's chords, menu items, quick fixes and status polling run only for files an available server owns. A host with an operating system is unchanged.
A host of kind `Headless` also refuses every plugin whose manifest `Headless` is not `Yes` (`Undeclared` and `No`), with the reason
`plugin <id> is not available in headless tereditor`, and its dependents follow the same way. An external plugin is
held to the same rule; one whose manifest says nothing counts as `No`, and one that says `Yes` is still refused while the seam is null. On such a host `HeadlessEnabledByDefault`, when set,
replaces `EnabledByDefault`; no builtin sets it, and the headless program sets it in memory for Blueprint only when the run opts in (`TEREDITOR_TOOLS_ENABLE`). `BuiltinPlugins.Headless` lists the builtins that declare `Yes`, and a check fails on a builtin that stays `Undeclared`.
A plugin already active is left alone (the kind never changes during a run). A
dependency cycle refuses every plugin the topological order could not place (those in the cycle and anything
transitively depending on them). Activations walk the order forward; deactivations walk it in reverse. Desired
state is a snapshot taken at the start of the pass, so the activation loop re-checks each candidate's
dependencies against live registry state right before activating: a dependency earlier in the same order can
fail its own activation mid-pass, and a dependent that was desired before must then be marked `Failed` in the
same pass rather than activate on top of it. The roster is republished after every individual transition.

Runs are serialized. `Schedule()` coalesces overlapping callers into one more pass rather than queuing one run per
caller: a caller mid-pass gets the in-flight task, and a pending flag guarantees one more full pass before that
task completes, so a caller's own settings change is reflected by the time its await returns. A settings change
from any client schedules a run; it never acts inline.

## Workspace watch ownership

Repeated/concurrent reads own one activation lease per workspace. The shared workspace
watch registry owns native streams, startup-failure recovery and accounting. Project/workspace
removal and activation teardown release those leases. See Files.SPEC.md for the registry,
native FSEvents verification and the focused watcher hygiene checks.

## Activation ids, drain, and the bounded disposer

Only one activation exists per plugin at a time. Activation ids come from one monotonic counter, and every
mutating member of the host context (`Method`, `Publish`, `Route`, `Tool`, `TerminalEnvironment`, `WorkspaceEnvironment`, `WorkspaceEnvironmentStep`,
`OnTerminal`, `RevivePrefill`, `OnWorkspace`, `OnFilesChanged`, `OnSettings`, `ExternalFiles`, `WriteState`)
compares the registry's current activation id with the one captured when the context was built before writing
into that activation's tables or reaching a client. A plugin that keeps a context past its dispose (a stray
timer, a leaked closure) can neither write into a future activation nor resurrect a dead one: the check is a
live compare, not a flag flipped once. The checks pin both cases: a publish after deactivation reaches no
subscriber, and a method registered from a callback that fires after deactivation never appears in the next
activation's table.

Deactivation is three bounded steps. The state flips to `Disabled` immediately, so dispatch and the route
answer disabled before anything async happens. The activation's in-flight counter drains up to a drain timeout.
The disposer runs up to a dispose timeout. A timeout logs a warning and moves on, rather than hanging shutdown or
a later rescan or retry on one wedged plugin. The drain is waiter-based, not polling: entering and leaving a
call increments and decrements one counter per activation, and reaching zero completes every queued waiter.
Both timeouts default to 5 seconds and are parameters so a check can pin them to milliseconds.

Host shutdown deactivates every active plugin in reverse topological order without awaiting each in turn; this
is the one sanctioned asymmetry between the two teardown paths. Because each state flip is synchronous and the
deactivations are started without an intervening await, every plugin is already disabled before any disposer
runs, so a dependent's disposer calling into its dependency gets the disabled error even though it runs first.
Reverse order fixes the order of firing, not this.

Nothing activates once shutdown began: an activation takes its place under the lock that stops plugins, so a pass
that shutdown gave up waiting for admits no further plugin. An activation that finishes after its plugin was
stopped has its disposer run at once, bounded like any other.

A fourth step exists for one cause only: the user turned the plugin off (the reconcile pass finds the plugin not enabled in its settings, whatever the
reason it was last active). After the disposer, the handlers the plugin registered with `OnUserDisabled` run, each started on the thread pool and
bounded at two minutes, a failure logged. Host shutdown, a dependency being turned off, a plugin refused for a host kind and the removal of an external plugin's
code never run them. Plugins use it to delete what they downloaded (`PluginDownloads.Purge`); `tests/Tereditor.Checks/RuntimesChecks.cs` pins both
sides (`--runtimes`).

## Discovery is a read

An external directory whose manifest claims a builtin plugin's id is refused rather than replacing the builtin.

Discovery lists only the roots it is handed (`<stateDir>/plugins` and `HostState.PluginPaths`); it never walks a
project tree, and a root that does not exist is skipped, not thrown. A root that holds a `tereditor-plugin.json`
itself is one plugin, not a list of them, and its id need not match its folder's name, since the user named that
folder (a plugin's build output, such as `bin/Release/net11.0`). When two folders hold the same id (a plugin's Debug
and Release outputs both added), the first found runs and the other is refused with "plugin <id> is already loaded
from <folder>"; roots are read in order, `<stateDir>/plugins` first. It keeps no memory: every directory under
every root is read fresh, and an unreadable or invalid `tereditor-plugin.json` becomes a refused entry rather
than being dropped, so a mistyped manifest is visible in the roster. Each entry is checked with its link target
unresolved: a symbolic link is refused outright, naming the entry, rather than followed, because the one
scanned directory would otherwise be one `ln -s` away from placing an arbitrary directory (a project checkout
included) under it. `RescanAsync` (Reload in Settings) re-runs discovery after the host starts, and so does a change
of `HostState.PluginPaths`, so a folder the user adds is read at once and one they remove unloads its plugins; host
start runs discovery once before the first reconcile. A rescan also restarts each running external plugin whose files
changed since its process started (`PluginFiles.Stamp`: the count, total size and latest write time of the files
under its folder), so a rebuilt plugin runs its new code; one whose files did not change keeps its process.

Manifest intake refuses, each with a reason naming the plugin: JSON that does not deserialize strictly into
`PluginManifest` (the reason names the path), an id that is not a plugin id or differs from the directory name,
and an `ApiGeneration` other than `PluginApi.Generation` (naming the declared and the host's generation).

## No external code

The host never loads an external assembly, and the app never receives one: both stay free of dynamic code loading
so they can be published as NativeAOT. An external plugin runs only in its own runner process, in Developer Mode
([Security.SPEC.md](../Tereditor.Plugins.Api/Security.SPEC.md#developer-mode)), behind `PluginHostSeams.Isolation`,
which `App.cs`, `RemoteServer.Create` and headless tereditor's `Program.cs` set from `PluginRunnerLocation.Seam()`:

- The seam names the runner, what its environment adds (the host's `PATH`), how its .NET runtime is found, whether a
  sandbox is required (no), the start timeout and the method timeout. `PluginRunnerLocation` finds the runner at
  `plugin-runner/` beside the host's own files, or beside the app bundle when the host runs from a macOS bundle
(`TEREDITOR_PLUGIN_RUNNER` names another), and the runtime in
  `DOTNET_ROOT`, this process's runtime when it is not NativeAOT, the usual install locations or mise's, once, on the thread pool when the runtime starts. An enabled external plugin is refused with "This build has no plugin runner." when the runner is
  missing, "The plugin runner needs the .NET N runtime, which was not found. …" without a runtime, "This host
  cannot sandbox external plugins yet." when the seam requires a sandbox (none is applied yet), "This external plugin
  has neither a host half nor a UI half to run." for a manifest with neither, and "This host keeps no plugin files."
  without a state directory.
- Activating an external plugin starts one runner process in `plugin` mode
  (`Plugins/Isolation/IsolatedPlugin.cs`), with `plugin-state/<id>/files` as its home and `plugin-state/<id>/temp`,
  emptied, as its temporary directory. The runner loads both halves before it is ready, so an assembly it cannot
  load fails the plugin with the runner's reason. A host half is then described and activated in the process
  (`ActivateHostHalfAsync`): the process's contract becomes an `IsolatedHostModule` on the entry, whose methods,
  channels and tools the runtime routes as JSON through an ordinary `PluginHostContext` (a tool's schema is the one
  the process made, `ActivationTables.ToolSchemas`), its publishes are published as the plugin's, and its settings
  changes reach the process, where stored settings its type cannot read fall back to its defaults. An activation
  that does not finish in 30 seconds fails the plugin. A method call that
  does not answer within `PluginIsolation.MethodTimeout` (60 seconds) fails its caller with the reason; the plugin
  keeps running. Release runs the host half's disposer in the process, bounded by the dispose timeout, before it
  ends the process. The activation owns the process from spawn: a superseded
  activation ends it, and release ends it after the drain, also on shutdown, where every runner is ended before
  the runtime's disposal completes.
- A runner that exits on its own records why on its activation and schedules a pass, which fails the plugin with
  the reason and releases the activation. The reason is the host's own when it stopped the process ("The plugin used
  more than N MiB of memory and was stopped.", "The plugin did not respond for N seconds and was stopped.", or that it
  broke the plugin protocol, with the violation), else the plugin's unhandled exception as the .NET runtime reported it
  ("The plugin crashed: …"), else "The plugin's process exited with code N.". The host reads the exited process's
  output to its end first, for at most 2 seconds, so a crash's exception is not lost. The host watches each process
  (`PluginIsolation.WatchInterval`, 1 s): its working set past `MemoryLimit` (2 GiB) stops it, and so does a UI thread
  that has not answered a ping (`plugin.ping`, answered on that thread) for `UnresponsiveLimit` (15 s). A host half
  that does not describe itself and activate within `ActivateTimeout` (30 s) fails the plugin; retry starts a new process. An exit the
  host asked for is never a crash, and a late exit of a superseded activation is ignored. `RetryAsync` on a running
  external plugin is Restart: it ends the process and the next pass starts a new one.
- What the runner writes to its standard output and error, and what the runtime logs about a plugin, go to the
  host's log and to the plugin's last 200 lines, which `LogAsync` (`IPluginService`, protocol 31) answers for
  Settings › Plugins.
- `PluginRuntime` is the host's `IIsolatedUIHost`: `OpenAsync(pluginId, clientKey)` activates the UI half on a new
  context in that process, with the stored settings (without `enabled`) mirrored first, and answers a session with
  what the activation registered (at most 1,024 registrations). Later calls on the context queue in arrival order
  for the client, capped at 1,024 unread and 256 Ki characters of arguments each; a client that falls behind loses its session.
  The session's surfaces go through `UiSessionRelay` (`Plugins/Isolation/UiSessionRelay.cs`): it numbers each
  surface, opens it in the runner, passes the client's size, input, focus, acknowledgements and theme on once the
  runner has shown the surface (they wait until then), and holds every frame the runner sends to the surface
  protocol's caps before the client sees it; a frame that breaks them or cannot be read ends that surface. A
  popup's or dialog's opening, moves and closing are held to the popup caps the same way, and its frames to the frame
  caps on their own; so are the cursor, the focused text field's caret and the accessibility tree the runner reports; an accessibility action from a client reaches the runner only for a node of that tree that offers it. A keyframe request from a client that reconnected goes to the runner, and the relay drops the frames
  sent before it. Remote clients reach the same sessions through the remote host's surface call. The settings stay
  unvalidated, as the spec records, until a host half sends a schema. A builtin module's `Contract.Id` must still equal its
manifest id.

The plugin file read serves a requested path under the plugin's own directory and refuses anything that would
escape it, including through a symbolic link. A builtin plugin's assets are staged at `plugins/<id>/<assets>`
under the host's output directory and served from there, so a manifest-only builtin needs no host half to serve
its assets. For an external plugin it serves only paths inside the manifest's assets directory, so its icon can
show in Settings while its assemblies and everything else stay unread.

## Settings namespaces

`HostStateStore` accepts a `plugin-settings` change (key: plugin id; value: a JSON object merged member by member
into that namespace, or empty to reset it) and a `plugin-paths` change (value: a JSON array of absolute
directories). Before it persists and broadcasts, it calls the validator the runtime registers: for each touched
namespace whose plugin's contract is loaded, the merged object minus `enabled` is deserialized strictly into the
contract's settings type, and the result (defaults filled) is written back with `enabled` preserved. A refusal
throws and the whole batch is rejected. A namespace whose contract is not loaded yet merges unvalidated, and the
schema is enforced from its next write. A namespace found invalid when the store loads falls back to defaults
with one warning.

Contract intake catches what `PluginContract.Create` cannot: duplicate method or channel names, a state channel
naming a snapshot method the contract does not declare, a declared type (params, result, payload or settings)
that no registered JSON context covers, and a settings type with a member serialized as `enabled`. It runs for
builtin and external plugins alike, when the contract loads, after registering the host half's own context
(`PluginHostModule.Json`).

Disabling a plugin cascades, as the fork's settings update does: the change batch that writes `enabled: false`
into a namespace writes it into every transitive dependent's namespace too (`HostStateStore.PluginDependents`,
which the runtime registers), touching no unrelated namespace. The runtime notes in each dependent that was on
which dependency it waits for (`suspendedBy` beside `enabled: false`, never declared by a settings type, kept by
validation), and turning that dependency on again switches exactly those dependents on, dependency first. A dependent the
user had off stays off; an explicit switch on a suspended dependent drops the note (in the same batch as the switch, and the runtime's own rewrites apply only while the note is still what they planned from, so a switch made meanwhile is never overwritten), and so does removing it. Marks
inside a dependency cycle are ignored. The roster gives a suspended `Disabled` row the reason `requires <id>`.
Independently, each pass keeps a plugin that is enabled while a dependency is absent,
off, failed, refused or at another wire version out of the activation, and its row is `Refused` with a reason
naming that dependency (`depends on <id>, which is off`). That refusal is recomputed every pass rather than
terminal, so the row returns to `Disabled` or activates once the dependency is usable.

## Dispatch

`CallAsync` resolves the entry, the method in the loaded contract, and the active activation's handler, in that
order, answering `Unknown` (no such plugin or method), `Disabled` (known but not active), `InvalidParams` (the
params do not convert into the method's params type; the message names the JSON path) or `Failed` (the handler
threw; its message) as a `PluginCallException`. A known plugin whose host half never loaded has no contract to
look the method up in; it answers `Disabled`. The handler call is counted toward the activation's drain. A
dependent's in-process call (`Dependency(...).RequestAsync`) takes the same path without waiting for the
runtime's startup, since it may run inside the first reconcile.

Over WebSocket RPC a result is written as its method's declared result type and a payload as its channel's
declared payload type (`ResultTypeInfo`, `PayloadTypeInfo`), not as the value's runtime type: a handler's value
may be a compiler-made collection no context names, and a derived record needs its polymorphic base's
discriminator.

`SubscribeAsync` registers at once, before the first item is read. It accepts any channel a known plugin's loaded
contract declares, and any channel of a known plugin whose contract has not loaded yet, regardless of enablement, and
yields every later publish on it that is broadcast or addressed to the subscriber's client key, and, for a keyed
state channel with a key given, whose key fields equal the subscription's. It never replays. A publish also
reaches dependent plugins' in-process subscriptions.

A route request under `/plugin/<id>/` on the loopback server reaches the active activation's route handler and
counts toward its drain; a disabled or unknown plugin answers 404.

## Tools

An active plugin's tools join the per-terminal MCP table. `tools/list` includes them
with an input schema derived from the parameters record's generated metadata (`JsonSchemaExporter` over its
`JsonTypeInfo` in `PluginJson.Options`; a property's `[Description]` is read through the attribute provider the
generator emits, a member lookup the trimmer keeps). Registering a tool whose parameters type no context covers
throws, failing the activation;
`tools/call` deserializes the arguments strictly, runs the tool with the token's terminal and workspace as its
`PluginToolContext`, and counts the run toward the activation's drain. A tool name clashing with core's or
another active plugin's is refused at registration with a logged reason. Disabling a plugin removes its tools
from future listings and calls; a run already executing finishes. A tool handle listed before the plugin stopped
answers an error naming the plugin as off and never reaches the old activation.

## Terminals

The terminal service learns three things for plugins. An attach names its tab key, so the host knows each
session's `TerminalRef`; the session id stays the hash of workspace root and tab key the app already uses.
Environment contributors run when a shell starts, after core's own variables. A shell that starts for a tab whose
agent record is set offers that record to every active revive hook. The first supplied text wins and all
submit flags are combined; a submit-only hook leaves another plugin's text intact. The prefill rides
the attachment to the client, which types it once the shell's first output has arrived. A hook that
marks its prefill `Program` (the winning text's hook decides) has the host run it as the new shell's
program instead (Terminals.SPEC, Terminal programs), so nothing is typed; Windows hosts type it as before.

A revival is never started on its own. When a shell starts for a tab with an agent record and the attach names no
program, the runtime's revive gate holds the prefill back: the shell starts alone and the tab's
`TerminalResumeOffer` (agent, session id) rides `HostState.ResumeOffers` (not persisted; protocol 13). Any client
answers it with `terminal-resume-answer` (`resume`, `fresh` or `quit`), and the host settles it off the UI thread. Resume first
asks `AgentSessionOwnership` whether the session is open elsewhere, then takes its lock and types the composed prefill
followed by Return; a session open elsewhere stays offered with `OpenElsewhere` set and is not launched. Start fresh
withdraws the offer, clears the record and types the first hook's `RevivePrefill.Fresh` command (a new session of the
same agent). Only an attach that names its program (an approved `workspace_emigrate`) resumes directly.

Why: two tereditor processes on one machine (another instance, a dev build from a worktree, another
`TEREDITOR_STATE_DIR` profile, a second host) restore the same persisted tabs, and resuming automatically ran one
agent session in two processes writing one transcript.

`AgentSessionOwnership` (one per `HostStateStore`) decides "open elsewhere" from two signals. A live, non-zombie
process whose arguments name the session id (a whole argument, `--flag=id`, or a path segment or file stem, which
covers Claude's `--resume`/`--session-id`, Codex's `resume <id>` and omp's session folder) counts, except inside the
asking tab's own shell tree. A lock file counts when another live process holds it. Locks live in
`<LocalApplicationData>/tereditor/agent-sessions/<agent>-<id>.lock` (`~/Library/Application Support` on macOS,
`~/.local/share` on Linux; `TEREDITOR_AGENT_SESSIONS_DIR` overrides), deliberately outside `~/.tereditor`, which
`TEREDITOR_STATE_DIR` makes per profile while the agents' own homes stay shared, and outside the agents' homes, which
tereditor does not write. A lock holds the host's pid, its start time and the terminal; it is created with
`CreateNew`, and one whose process is gone or whose start time differs (pid reuse) is stale, deleted and retaken. The
host takes the lock whenever an agent record with a session id is set (a fresh launch's preassigned id, a hook
report, a resume) and releases it when the record clears or changes id, when the tab closes and when the runtime
stops. A tab whose agent exited keeps its lock while the record stays, since the session still belongs to that tab.
Lock and process work runs in order on the thread pool.

`Inspect` names the owner instead of a bare refusal: a `SessionOwner` with pid, age, tty, command and a kind.
`Instance` is a live lock holder, or a process with a live tereditor (this host, a lock holder, or a `tereditor*`
executable) among its ancestors; `Stray` has none and either it is the asking tab's own earlier agent (below), a dead
holder's lock is left behind, or its topmost ancestor below init is a shell with a tty (the instance that started it
stopped, e.g. an agent that ignored the hang-up); `Foreign` is any other process. Every process that has the session
open is weighed and the most tereditor-owned one is named (`Instance`, then the tab's own agent, then another `Stray`,
then `Foreign`), so a stray or hand-started process that also names the id never hides one tereditor runs.

The tab's own earlier agent is known from its agent record: the plugin that detects the agent in a terminal records
its pid and start time (`AgentPid`, `AgentStarted`, UTC ticks of `Process.StartTime`; Claude Code does, Codex and omp do
not yet). They persist with the record in the host state file (not on the wire), outlive the run, and are compared on
resume with the live process's start time read for that one pid: the same pid with the same start time is that agent,
still running after its terminal and its tereditor went (the lock was released by a graceful stop, or the host
crashed), and it is offered as a `Stray` with the text "is still running in an earlier tereditor terminal (pid …)". A
pid now running with another start time (reused), an unknown start time, or a pid gone counts for nothing, and the old
rules apply. A session whose terminal the host still runs never reaches this: attaching to a live session returns before
any revive or offer ([Terminals.SPEC.md](Terminals.SPEC.md)), so the tab just shows its shell. The offer then carries `OwnerText`, and only a `Stray` that is neither an
ancestor of the asking tab's shell (or of the host) nor holds such an ancestor in its tree gets a `QuitConfirmation`,
which clients show as "Quit that process and resume". The `quit` answer re-inspects (the pid must still be that stray
for that session), shows `Progress` on the offer, and `QuitAsync` signals the process and its descendants: SIGTERM, then
SIGHUP, then SIGKILL, each after `QuitGrace` (3 s), until none is left (matched by pid and command line, so a reused pid is
never signalled), drops the stale lock and resumes. A failure stays on the offer as `Progress`. Windows has no
signals: the tree is ended with `taskkill /T /F` and, without tty or elapsed-time data, only a stale lock marks a stray
(untested there). There is no separate process registry: the lock file and the agent record's pid and start time are it. At start the runtime only logs processes still naming the session of a
stale lock; nothing is ended without a confirmed `quit`. A stray whose lock was already released (a graceful quit
that missed the agent) is found by its tab's recorded pid and start time or by the orphaned-shell test, and a stray that
is neither (a record from before the fields existed, another tab's agent, or a non-Claude agent) is `Foreign`.

Agent records persist in
the host state file, travel on `HostState.TerminalAgents`, and are dropped when the tab closes. Lifecycle events
fire on spawn (with the shell's pid), exit and close, and on every agent record change. `TerminalPromptChanged` fires
when a known terminal's OSC 133 state changes (at a prompt or running, the last exit code), with `Foreground` true when
the mark came from the program the shell runs: marks between the shell's C and its D, a D only while that program
still holds the terminal ([Terminals.SPEC.md](Terminals.SPEC.md#decisions)). Terminals without marks raise none.

## Checks

Each rule above is pinned in `tests/Tereditor.Checks/PluginHostChecks.cs`, run against both the in-process
runtime and a remote host: manifest refusals (strict shape, id against directory, generation naming both
numbers), discovery (valid, unreadable and missing manifests, a missing root, a symlinked plugin directory
refused), registry (dependency order, cycle refusal, contract-intake refusals, channels on the roster), activation (lifecycle, a throwing activation failing the plugin,
the two staleness cases, drain before dispose, both bounded timeouts), reconciler (start enable, external
non-auto-enable, settings disable, cascade, a dependent not activating in the pass its dependency fails,
failed-not-retried-until-retry, coalesced scheduling), dispatch (unknown plugin, unknown method, disabled, a
validation error naming the path, a subscription surviving disable and enable), settings (two namespaces
surviving separate writes, an invalid namespace refusing the batch, defaults filled alongside `enabled`),
tools (arguments validated before the run, a running call counted toward the drain), the file read (round trip,
containment, missing file, an external plugin's assets only), external plugins (arriving disabled, refused when
enabled with the plain reason and no assembly loaded, off again when turned off, a directory claiming a
builtin's id, a builtin depending on one refused with it, a rescan promoting a fixed manifest, a missing
dependency named), and the whole composition (the fixture disabled at first, settings enable then a method
answers, a route serving, shutdown running disposers dependents-first). The fixture plugin under `tests/` is
composed as a check-only builtin; it never ships. `PluginJsonChecks` (`--plugin-json`, also part of `--plugins`)
walks every builtin plugin's declared types, its contexts' types and the manifest down to their leaves and fails
on a type without generated metadata, an enum without a `PluginJson.EnumConverter`, or an init-only property
whose initializer generated deserialization would drop; it activates the plugins with tools and checks their
schemas.

## Agent instruction sections

The instructions agent plugins give sessions (Plugin API H20) are composed of sections, each with a stable id: the
host's own `core.<id>` (`core.terminal-title`, `core.pull-requests`, `core.workspaces`, `core.workspace-emigrate`, `core.parallel-tasks`,
`core.workspace-cleanup`, `core.push-and-signing`, `core.warm-workspaces`, `core.checkout` (which checkout the session runs in: the project's Default checkout or a worktree workspace, with the Default named for a worktree; nothing without a workspace), and `core.code-intelligence` while language
services are enabled; `CorePrompt.cs`), then every active plugin's `plugin.<plugin id>.<contribution id>` (for example
`plugin.visualize.visualize`, `plugin.blueprint.blueprint-check`,
`plugin.air-context.tool-guidance`). Only enabled plugins' sections, and only those whose condition holds, are composed
or listed. Each has a title and a one-line description (a contribution without a title gets one from its id).

A project turns sections off in `.tereditor/instructions.toml` in its root (the Default checkout, so every workspace of
the project agrees; a path that is no registered workspace is its own root). It is shareable, committed config and
stores only a disable-list, never instruction text, so changing the set of enabled plugins can never make it invalid:

```toml
# Instruction sections tereditor leaves out of agent sessions in this project.
version = 1
disabled = [
  "core.workspaces",
  "plugin.visualize.visualize",
]
```

- `version` must be `1`; another version, invalid TOML, a file over 64 KiB, a non-array `disabled` or more than 512
  ids ignores the whole file (nothing is turned off) and is reported.
- An id is `core.` or `plugin.` followed by `[a-z0-9._-]`, at most 160 characters. A malformed entry is ignored and
  reported; valid entries still apply. Duplicates count once.
- An id no current section has (its plugin is off or gone) is kept in the file and ignored; it is listed as such.
  Sections not listed are on, so a new section starts enabled.
- Other top-level keys are kept when the host rewrites the file; comments are not (the host writes a header comment,
  then the ids sorted one per line).
- The host reads the file lazily, off the UI thread, with a size-and-mtime stamp so an edit on disk (a pull, a hand
  edit) is seen by the next composition. It writes only on an explicit toggle (`SetInstructionSectionAsync`), atomically,
  and refuses to rewrite a file that has any diagnostic, so nothing the user wrote is silently dropped.
- Every change the host makes or finds raises `OnInstructionSectionsChanged` with the project root; the agent plugins
  republish it on their `instructionsChanged` channel for open views.
- `PromptTexts` with a workspace leaves out that project's disabled sections; without a workspace (the shared,
  workspace-independent files) nothing is left out. Running sessions keep the text they started with.
- The composed files (`thinkrail-prompt-<agent>.md` and Claude Code's `workspaces/<hash>.md` under the state
  directory) are generated, never the user's: sections are the only control. Agent plugins write them through
  `GeneratedInstructions.Write` (Plugin API host), which rewrites any file whose text differs from the composition,
  hand edits included, by a temporary file renamed over it. On POSIX the file is left `0444`, so other editors warn and
  the rename needs only a writable directory; Windows keeps a normal file, since its read-only attribute blocks
  replacing it and recursively deleting the folder. `ReadFileAsync` serves such a file read-only with
  `ReadOnlyNotice` "Generated by tereditor. Turn sections off in Context › tereditor's instructions.", which every file
  view shows above its body, and `SaveFileAsync` (and Claude Code's configuration writes) refuse it. `--claude-code`
  checks the notice, the refused save, the read-only mode and a hand edit overwritten at launch; `--codex` the mode and
  the overwrite.

## External configuration files

Builtin host modules are constructed for each runtime. Stateful plugin stores and publishers must not
be shared between embedded hosts or between an embedded host and a remote server in the same process.

Activation-scoped `ExternalFiles` providers supply exact absolute paths per workspace. The runtime's
`AllowsExternalFile(workspaceRoot, path)` consults active registrations only, so disabling a plugin removes
access. `ProjectServices` routes a permitted absolute path through its ordinary text read and compare-and-swap
save without depending on any plugin id.

## Tailscale and watch admission

The builtin factory accepts the Tailscale plugin's serving bridge from composition. Its host module owns
bootstrap pairing and grants; Core only constructs it alongside the other builtins. Ordinary plugin
contexts and external module loading gain no transport dependency. See
[Tailscale](../Tereditor.Plugins.Tailscale/SPEC.md).

Workspace watch admission and release share the activation registration lock. Requests recheck project
and removed-workspace membership after asynchronous lookup, so close/deactivation cannot admit a stale
lease. The runtime registers its state stream and consumes its initial snapshot before activation starts;
an immediate close/disable cannot be lost as the observer's first snapshot. Both the host-state channel
producer and plugin observer continue without the starting synchronization context, so UI-owned startup
and synchronous window teardown never make host cancellation depend on a blocked UI dispatcher. See `Files.SPEC.md` for
process registry counters, exact lease/instance IDs and the macOS native FSEvents lifetime check.

## Workspace environment pipeline (H22, H23)

The host owns the mechanism, because terminals need the environment before any plugin UI loads; the `Env` plugin
owns the policy ([Env](../Tereditor.Plugins.Env/SPEC.md)): the order of steps and the chips.
Without an active `Env` there is no policy, no step runs and every
shell gets the plain environment (the host's own, minus `TEREDITOR_TOKEN`).

Step providers register with `WorkspaceEnvironmentStep(id, step)` (H23); `Env` registers the policy with
`WorkspaceEnvironment(policy)` (H22). Before a shell starts for a tab with none running, the terminal service
awaits `EnvironmentPreparer`, which resolves the workspace on a pool thread: it takes the process environment without
`TEREDITOR_TOKEN`, runs the active providers' steps in the order the policy gives (ties by plugin id), each seeing the
earlier ones' edits, merges them as the policy says, and keeps the variables that differ from the host's own. A step
that throws is logged against its plugin and skipped. The policy (`IWorkspaceEnvironmentPolicy`) ranks step ids; merge, failure
and timeout rules are fixed by the mechanism.
A resolution already running for a workspace is shared; the shell waits at most 10 seconds and otherwise starts with
the last good result (or none) while the resolution finishes for the next shell. The synchronous
`EnvironmentContributor` reads that result, and plugins' own `TerminalEnvironment` contributors override it. A
workspace created while steps are registered is resolved in the background so trust decisions are settled before its
first terminal. Tools run through `IWorkspaceEnvironmentEdit.RunAsync` (no console, a 30 second deadline, the process
tree killed on timeout or cancellation). A variable a step removes affects later steps only; the shell still inherits
the host's value.

A plugin that runs a command of its own in a workspace's shell (the Claude Code chat's bash mode) asks
`ShellEnvironmentAsync(terminal)` for the environment a terminal's shell would start with: it waits for the same resolution
as a starting shell does, then returns the full variable set (the host's own, sanitised as terminals' are, with the steps' and
every plugin's contributions). It runs off the UI thread; a host without terminals returns the process environment.

A step may also `ShellInit(shell, script)` and `Report(label, detail)`. Scripts (zsh and fish) reach the shell through
`ShellEnvironmentHooks` (`Terminals.SPEC.md`). Reports become `WorkspaceEnvironmentFact`s, each with the variables its step set,
and every finished resolution is handed to the `OnWorkspaceEnvironment` observers: `Env`'s chips are one.

Providers declare `dependsOn` `Env` in their manifest (the cascade above): switching `Env` off switches every provider
off, and a provider enabled while `Env` is off is `Refused` (`depends on env, which is off`). Switching them back on
is per plugin, as for any dependency.

## Repo hosting providers (H24, W28)

Git stays in the host; what a forge adds on top of a remote is contributed by plugins. A provider registers with
`RepoHost(id, provider)` (H24), and `GitHub` ([GitHub](../Tereditor.Plugins.GitHub/SPEC.md)) is the first and `gitea`
([Gitea and Forgejo](../Tereditor.Plugins.Gitea/SPEC.md)) the second; GitLab or anything else is another plugin, with no host change.

- Routing. For a workspace the host picks the branch's remote ([Git](Git.SPEC.md#branch-status-and-actions)) and asks the
  active providers `Recognizes(url)` in plugin id order; the first yes owns the branch. None means a plain remote:
  no pull request segment, no lookup, push and sync unchanged. `BranchStatus.Provider` is the owner's id or empty.
- The provider supplies: `Recognizes`, sign-in status, `Find` (the neutral `PullRequest`: open one first, else the
  newest in any state, else none), `Create`/`Update`, the actions ready, merge and reopen, and a compare URL for
  the fallback. It runs its tools through a host-bounded runner (no console, prompts off, deadline, process tree
  killed on timeout). The host does the rest: guards, the push and its auth failure (`authFailed`), the draft
  proposal, dirty-file count and delete-remote-branch (allowed only once the provider reports `merged`).
- Budgets and cache. Queries 8 seconds, mutations 5 minutes; successful lookups (empty ones too) are cached 60
  seconds per worktree and branch by the host, shared between concurrent callers, dropped after a push, a mutation, a
  provider leaving, or `fresh`; failures are never cached. A provider that throws or times out reads as no
  review and is logged against its plugin. Nothing runs on the UI thread.
- Commit checks. `CommitChecksAsync(directory, shas)` on the host context routes the checked out branch's remote the same way, then the others for commits still unknown (at most four addresses), and asks each owner's
  `CommitChecks` (state, passed, total, names, link; at most 50 commits). No provider, an unrecognized remote or a provider that
  throws answers an empty list. It is how the Git Graph shows CI without depending on a provider plugin.
- Every remote. `RepoHostRemotesAsync(directory)` lists the checkout's remotes (`git remote -v`: the fetch address and every push address,
  with `insteadOf` applied) with the provider that owns each. A remote whose addresses lead to several forges has one entry for each,
  `PushOnly` where git only pushes; an unrecognized remote has an empty provider. When git fails inside a repository the call fails. It runs only local git and
  asks no provider anything but `Recognizes`. The Forge pane reaches it through each forge's host half
  ([Forge](../Tereditor.Plugins.Forge/SPEC.md)).
- Submodules' remotes. `RepoHostSubmoduleRemotesAsync(directory)` lists the same for every checked-out submodule, with its path and folder, by path.
  `RepoHostFolderAsync(directory, remote)` turns a remote's text (`RepoHostRemoteId`) into the folder and plain remote name to work with, and throws
  a sentence for the screen when the workspace has no such submodule checked out ([Submodules](Submodules.SPEC.md)).
- Observer. `OnBranchStatus` hands each finished status (git facts plus the owner's `PullRequest`) to the plugins that
  asked, which publish it on their own state channel for their UI half.
- Disabling a provider is the ordinary disable ([roster](#the-roster-state-machine)): its registration is
  removed on teardown, the cache for its branches is dropped, and workspaces re-route (another provider may now
  recognize the remote). Nothing else cascades.

W28 is the UI side: a provider's UI half contributes its Review panel section (the header's status area carries no pull request), an optional part of the Forge pane (`Forge`: the remotes it serves and the pane content, [Forge](../Tereditor.Plugins.Forge/SPEC.md)) and an optional `OpenLink` that opens one of its links in its own tab (`IPluginUIContext.OpenRepoHostLinkAsync` offers the link to each active provider and answers false when none takes it, so the caller opens the browser)
(Plugin API W28, W23, W4).

## Not built

- Agent extensions and skills from a plugin's `pi` block, and the agent tool surface: tereditor has no
  in-process agent.
- Workspace auto-naming hints.
- `WorkspaceUpdated` for a branch switch: the host learns of workspace changes only from the published
  workspace lists and labels, so it fires on creation, removal and relabeling.
- Serving a plugin's static assets on its HTTP route; the app reads assets
  through `ReadFileAsync` instead.
- Loading an external plugin's host half, in process or isolated: a plugin with one is listed and refused.

## Tools and prompt text that change with state

For built-in plugins, `PluginToolDefinition.Off` says whether a tool is off where it is called from, and `CurrentDescription` and `PromptContribution.CurrentText` give the wording as it reads now. `McpToolsAsync` asks `Off` for each request (the loopback and headless MCP routes use it; `McpTools` offers every tool), so a change needs no restart. A plugin calls `ToolsChanged` when what it offers changed; hosts that registered `OnToolsChanged` (every agent's, through `AgentToolsReader.Announce`) publish `toolsChanged`, and an open Capabilities tab reads the list again. An external plugin's tools are always offered with their registered description.
