---
id: module-host-core
type: module-design
status: active
title: Host core
parent: group-host
depends-on: [module-host-abstractions]
---

# Host core

## Responsibility

The host owns the work that continues independently of a window: files, Git, workspaces, shared
settings and terminal shells. It is an embeddable library. Desktop windows call it directly;
a remote server exposes the same services to connected clients. It knows nothing of the UI or
its arrangement.

```mermaid
flowchart TB
    Local[Local windows] --> Direct[Direct adapters]
    Clients[Remote clients] --> Server[Authenticated server]
    Direct --> Core[Host services]
    Server --> Core
    Core --> Files[Files and Git]
    Core --> State[Shared settings and workspace registry]
    Core --> Shells[Terminal shells]
    Core --> Plugins[Plugin runtime]
```

Core runs on Windows x64 and ARM64 as well as macOS and Linux. Windows uses ConPTY through
the host terminal service and the system Recycle Bin for file removal. Its
workspace paths follow host filesystem rules; relative resource paths remain
portable across client platforms.

ConPTY children explicitly use null standard handles with `STARTF_USESTDHANDLES`,
so Windows connects their I/O to the pseudoconsole rather than duplicating a
console host's redirected standard handles. This also applies when the standalone
host or packaged checks run with captured output. The packaged Windows gate must
observe the PowerShell prompt and command results through the terminal service;
printing them to the parent process is not successful terminal output. Runtime
acceptance remains gated by the Windows runner, not a macOS build.

## Boundary

- Owns filesystem access, project sessions, shared state, Git operations, bounded child processes,
  terminal sessions and their recorded output, and the raw-terminal support used by the relay.
- Public operations follow the host abstraction contracts; implementation helpers stay internal.
- Allowed deps: `Tereditor.Host.Abstractions`, `Tereditor.Plugins.Api.Host`, `Tereditor.Plugins.Isolation`,
  the builtin plugins' host halves it composes (agent plugins included), Tomlyn, the .NET base library,
  the `git` executable and libc.
- Forbidden: any UI, Avalonia, Protocol, Remote or Client reference, and any plugin's UI half. Agent
  behavior reaches Core only through plugin host halves and the plugin API.

## Areas of responsibility

| Area | What it guarantees | Detailed contract |
| --- | --- | --- |
| Shared state | Clients converge on the same persisted values | [Shared host state](HostState.SPEC.md) |
| Workspaces | Task folders have stable identities and safe lifecycle operations | [Workspaces](Workspaces.SPEC.md) |
| Git | Change lists and diffs use consistent comparisons | [Git](Git.SPEC.md) |
| Files | Reads and saves stay within the workspace boundary | [Files](Files.SPEC.md) |
| Specs | A read-only spec index for Welcome and the MCP protocol server; spec tools are the dialect plugin's | [Specs](Specs.SPEC.md) |
| Terminals | Shells survive detached views and retain recent output | [Terminals](Terminals.SPEC.md) |
| Plugins | Features register through explicit host integration points | [Plugins](Plugins.SPEC.md) |

Workspace creation and removal publish membership into shared state. Git reads use one runner.
Terminals, specs and state remain independent of the other Core areas. The plugin runtime receives
explicit integration points for settings validation, dependencies, terminal environment and lifecycle,
and external-file reads; it does not reach into a window.

## Starting and stopping the host

The desktop app composes one shared state store, terminal service and plugin runtime, plus a project
session for each window. Its state defaults to `~/.tereditor`. Local terminal renderers call the
terminal service directly. The separate loopback server supplies MCP and plugin routes, starting
before the first shell or when a plugin first needs its URL.

The remote server composes the same services under `TEREDITOR_STATE_DIR`. Each request's root header
selects its project session; bearer authentication protects the RPC services. Workspace removal
ends that workspace's shells. Server shutdown disposes the plugin runtime before the remaining host
services. Changes flow back through state snapshots and terminal attachments, never UI callbacks.

## Custom highlighting

The core file-type icon switch is shared host state. Loading older state migrates the former file-icons plugin enabled choice unless an explicit core setting exists, then removes the obsolete plugin namespace. No icon assets or file-icon plugin run in the host.

Highlighting definitions are shared settings, even though rendering belongs to the editor. The
`custom-highlighting` value is empty or a JSON array with unique scopes, names, filename patterns
and grammar JSON. Limits are 2 Mi characters total, 64 entries, 512 Ki characters per grammar, and
32 filename patterns of 200 characters per entry. A scope must match its grammar's `scopeName`.
Invalid input is rejected atomically; Core never tokenizes text.

## Get right

- Host state changes reach every client only as complete snapshots from `HostStateStore`; a client that
  missed events rehydrates from the next one. No operation patches one client directly.
- Creating a project creates one new empty folder inside an existing parent. It rejects existing
  targets and names containing path separators; opening the project remains a separate operation.
- A project session serializes its mutations (open, Git actions, saves) with one gate, while reads use the
  root they started with, so a concurrent project switch never redirects an in-flight write. The app's
  windows and a remote host go further and give each workspace its own session, which is never re-pointed.
- Plain-folder workspace listing preserves the opened project's path identity, including a trailing
  separator, in the returned Default workspace. Known-project authorization treats paths with and
  without that separator as the same folder.
- Paths from a client are contained to the workspace root and never followed through a symbolic link.
- Every Git, `gh` and network child runs through one bounded runner (`ChildProcess.cs`,
  [Terminals.SPEC.md](Terminals.SPEC.md)): an explicit working directory, its own session, closed input,
  captured output, a wall-clock budget and, for Git, `LC_ALL=C` so diagnostics are parseable. Expiry and
  cancellation kill the child's whole process group. Launching an editor is the one unbounded spawn.
- Tools run with the login shell's `PATH` (`ToolPath.cs`). An app started from the Dock, Finder, a desktop launcher or
  the Start menu inherits a minimal `PATH`, so composition roots (desktop app, headless, remote server) call
  `HostStateStore.StartToolPath` once; the checks turn `ToolPath.AutoStart` off and drive fake shells (`--tool-path`).
  In the background it applies the login shell's `PATH` cached from the last start (`tool-path.json` in the state
  directory, same shell only), then runs `$SHELL -l -i -c` once from the home folder, with closed input, no terminal,
  `TERM=dumb`, `TEREDITOR_RESOLVING_ENVIRONMENT=1`, the launch `PATH` and no `TEREDITOR_TOKEN` or shell-integration
  variables, and reads `printenv PATH` between two random markers, so start-up noise, a nonzero exit and logout
  output do not matter. A failed or hung interactive run (5 s budget, group kill) gets one `-l -c` try; csh and tcsh
  get `-i -c`, then `-c`. Windows reads the registry's machine then user `PATH` instead, expanded.
- The merged `PATH` is: the launch `PATH`'s entries the shell lacks (an activated virtualenv keeps precedence), the
  shell's, the `extra-path` folders, then the usual tool folders that exist (Homebrew, `/usr/local`, `~/.local/bin`,
  `~/go/bin`, `~/.cargo/bin`, mise, asdf, Volta, Bun, Deno, pyenv, rbenv, pnpm, Nix, snap, SDKMAN's and nvm's
  newest; WinGet, Scoop, npm, Git and GitHub CLI on Windows). Only absolute entries count, each once. It becomes the
  process's `PATH`, so every child and every lookup inherits it, and host state shows it (`HostState.ToolPath`). On
  failure the problem is shown and the launch `PATH` plus those folders stay in use.
- The app's own views wait for that resolution through `ToolPathResolution.WhenResolvedAsync` (Core, public), never
  `ExecutableSearch` directly: the UI may not reference Plugins.Api.Host (`--boundaries`).
- Every `which` in the host is `ExecutableSearch` (Plugins.Api.Host, public): absolute entries only, executable bits on
  POSIX, `PATHEXT` on Windows. `ChildProcess.RunAsync` and `ExecutableSearch.FindAsync` that miss while the first
  resolution runs wait for it, the language service waits before probing tools and keys its probe cache by `PATH`, and
  agent install and version probes and the first-run guide wait too, so no "not found" is remembered from before. The
  wait is short with a cached `PATH` and at most two shell budgets on a first start. A final miss (`ChildProcess`,
  `FindAsync`, a language tool probe) re-resolves when the start-up files' sizes and times changed (looked at most every
  5 s), so a tool installed since is found without a restart; Settings › Host's Read again re-resolves at once
  (`tool-path-refresh`). External plugin runners get the `PATH` current when they start. The language servers' rule against workspace executables still
  filters what `PATH` finds.
- User shells receive the host environment minus `TEREDITOR_TOKEN`, with `TERM=xterm-256color`,
  `COLORTERM=truecolor` and a UTF-8 locale when none is configured (without one, line editing is
  byte-oriented and a backspace over a multi-byte character corrupts the line).
- No process isolation: a fault in Core is a fault of its composer. Separate processes sharing a state
  directory are not coordinated; the last writer wins.
- Stopping a remote host disposes its terminal service, ending its shells. Local shells end when their
  owning app stops; closing a project ends all its workspace shells, including detached sessions.
  Disposing a terminal view only detaches it.

## Not built

- `SSH_AUTH_SOCK` repair for a host launched from Finder, launchd or a service manager (`PATH` is repaired, see Get right).
- Import the remaining login-shell environment once at startup for GUI-launched hosts without `TERM`, and only for
  a launcher that opts in. An
  embedder or test that does not opt in keeps the environment it was given: with the import on by default a
  test process copied the developer's login environment, provider API keys included, and later suites spent
  real tokens. tereditor's launchers would opt in the same way, and the host should read `${VAR}` references in
  configuration the user copies from vendor docs from the imported environment.
  Reuse the `PATH` probe (`ToolPath.cs`, which prints only `PATH`): a marker-delimited, NUL-separated environment ignores shell startup chatter,
  with interactive login first and a login-only retry. Existing process variables win; exclude `PATH`,
  `PWD`, `OLDPWD`, `SHLVL`, `_` and tereditor's own `TEREDITOR_*` controls. Imported exports become
  available to the host and its children, including secrets the user's shell exports.
- A retrying recursive tree removal for teardown, and first-free-port selection for the remote host.
- Host-side routes serving raw workspace files for relative Markdown images (images load through
  `ReadFileAsync` instead). A path's bytes at one commit are served as a WebSocket RPC call
  (`ReadContentBytesAsync`), not a route, and are not streamed.
- Crash logging to the state directory and one graceful, idempotent shutdown path shared by launchers.

GitHub authentication status is a project service operation performed by the host through `gh auth
status`, with cancellation and a bounded timeout. The response contains status text, never credentials.

## Language services

The host owns [workspace language services](Language/SPEC.md): server provisioning, process lifetime,
LSP framing, draft synchronization, navigation, semantic tokens and diagnostic freshness. Host state
shares these sessions across project adapters and terminal MCP, and ends them on workspace removal
or shutdown. No language process runs in a client UI or requires a local RPC hop.

## Workspace Context integration

Context search is the builtin [Air Context plugin](../Tereditor.Plugins.AirContext/SPEC.md), composed like
any other host half. Core only migrates the old `AirContextHidden` setting and workspace list into that
plugin's settings and state once, when it loads an older state file.
