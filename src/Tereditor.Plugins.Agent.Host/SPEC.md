---
id: module-plugin-agent-host
type: module-design
status: active
title: Agent host — shared agent plugin host code
parent: group-plugins-agents
tags: [plugins, host]
---

# Agent host

Host code that agent plugins share lives in `Tereditor.Plugins.Agent.Host`: `AgentToolsReader` is the one host call behind every agent's Capabilities tab (`AgentToolsContract.Tools` in the plugin API, merged into each agent's contract; one `tools/list` to the address a session of the workspace gets, grouped by the `tereditor/source` each tool names, so a disabled plugin's tools are absent; a missing or bad server is a plain sentence, never a throw; `Announce` publishes `toolsChanged` when a plugin says its tools changed); Pi and omp share the download, version probe,
file writes, the runner of the pane's changes and the session-file reader for the resume list; Codex, omp and Pi (its terminal presentation)
share the process poll. The host projects of these three plugins reference this module; none depends on another plugin. It is a library, not a plugin: it has no contract and no settings of its own. The only thing it stores is the sign-ins of MCP servers (below).

## Boundary

Depends on the base and host entries of the plugin API only. No Avalonia, no app or `Tereditor.Host.*` project, no agent contract.
Every type is internal and opened to the three host halves and the checks.

- `AgentChanges` runs the changes an agent pane starts on the host (omp's `plugin install|uninstall|enable|disable`, Pi's `install|remove`):
  one at a time (a second answers "Another change is still running."), canceled on request ("Canceled."), each command started with no shell
  and its target as one argument, stdin closed, `NO_COLOR=1` and `FORCE_COLOR=0`, the plugin's variables added, and a time bound; the bound and
  Cancel kill the whole process tree. Only the last 12 output lines are kept, without color codes. The argument rule itself
  (`AgentArgument.Valid`: not empty, bounded, no surrounding blanks or control characters, no leading dash) is in the plugin API, so the UI
  halves refuse a bad source before any dialog.
- `ManagedBunPackage` is a pinned agent that tereditor downloads: one npm package at one exact version with its
  `dist.integrity`, installed with `bun install --ignore-scripts --no-progress --registry=https://registry.npmjs.org/` in a
  temporary folder next to `<root>/<version>`. The copy counts as installed only when Bun's lock file named the pinned integrity.
  One download runs at a time; later requests share it. Cancel kills Bun and leaves no partial folder; a folder of an earlier pin is
  deleted after an update; Remove deletes what the download made. Bun comes from the resolver the plugin passes. The plugin adds
  its pin, its folder and how it runs the copy (Pi: the chat's command; both: the program a terminal starts).
- `WriteProgram` writes that program, `<root>/../shim/bin/<name>` (`.cmd` on Windows), named after the agent so other plugins' launch
  contributions still find their word: it refuses with the plugin's sentence while the checked copy or a needed file is missing, or names Bun
  as missing, else exports Bun's environment and the plugin's fixed variables, runs the plugin's own lines and `exec`s
  `bun --bun <entry> "$@"`. It is written atomically and only when its text changes. omp adds its settings and manager files and lines; Pi
  adds its switches against updates.
- Nothing is downloaded without a user click. Only `EnsureAsync` downloads, and only `ManagedDownloads` calls it, for the
  plugin's install request, which the UI sends from the Download button alone. The download's Bun comes from `ManagedDownloads.ResolveBunAsync`: a Bun that is there, else the pinned one from Runtimes downloaded at once; it never asks the Runtimes consent card.
- `ManagedDownloads` serves a plugin's install, cancel and remove requests, each answering with the plugin's status, and deletes the
  download when the user turns the plugin off.
- `AgentVersion` runs `<command> --version` with a 10 s bound and words the failures.
- `AgentSessionScan` reads the session files of terminal agents for a resume list (Pi, omp): the newest top-level `*.jsonl` of some directories (sub-folders hold subagent files and are not read), the first lines of a file with a line-length cap so an inline image is skipped, a limit of files looked at, and a cancellation token checked in every loop. It writes nothing.
- `OwnedFile` writes a file tereditor owns whole and atomically, only when its text changes.
- `AgentIde` is the host's half of an agent's editor context (omp, Antigravity): the per-terminal switch, whether the session has called in, and the
  prompt text for the app's selection or open file (capped, with a deadline). Each agent keeps its own route.
- `AgentInstructions` composes tereditor's instruction text for a session (Codex, ACP, Antigravity). `AgentMcpAddress` is a terminal's MCP address.
- `ProcessSnapshot` is one reading of the process table through `ps` (nothing on Windows) and the reads of one process the
  plugins need: working directory, command line and the UI launch marker the plugin passes. A zombie is not a running
  process. The descendant search stops at depth 4 and never descends through another tereditor app (`Tereditor.UI` or
  `tereditor`), so an agent in a nested tereditor's terminal does not mark the outer tab.
- `AgentSignInFlows` runs a program's own sign-in without a terminal, one at a time, from the user's home folder. It reads the https page,
  the one-time code and the prompt for a code from the output, and writes the user's code to stdin only: never an argument, never logged,
  removed from failure text. It ends the program on Cancel, after 5 minutes without a question and after 15 minutes, with the helpers it
  started under its own names, so an opened browser stays. The program keeps the login; tereditor stores none.
- `AgentWatch` polls it every 2.5 s while a terminal exists and reports when a tab's shell gains, replaces or loses a
  descendant with the agent's name. Sweeps never overlap and arming never sweeps inline. A plugin that runs a downloaded
  copy on Bun also passes a test that says whether a `bun` process is that copy.

## MCP server sign-in (OAuth)

`McpSignIns` signs the user in to a remote MCP server that tereditor hands to an agent. ACP uses it; Pi and omp do not take servers from
tereditor, and Claude Code and Codex sign in to theirs themselves. It follows the MCP authorization specification, revision 2026-07-28.

- Nothing runs by itself. `StartAsync` runs on the user's click, `TokenAsync` when a chat starts, `RefusedAsync` when a chat failed. There is no timer.
  The host never opens a browser: `StartAsync` answers the address, and the client that asked opens it.
- Flow (`McpOAuth`): one request to the server; on a 401, protected resource metadata (the challenge's `resource_metadata`, else the two
  well-known places), authorization server metadata (OAuth and OpenID forms), dynamic client registration as a native app, then authorization code
  with PKCE S256, `state` and `resource`. Scopes come from the challenge, else from the metadata. A service that does not say it takes S256, or has no registration
  endpoint, is refused with a plain sentence.
- Addresses: https only. Plain http passes only between loopback addresses, so a server on the web cannot name a local service. The
  resource metadata must be on the server's own origin and name the server; the issuer must match its document exactly. Redirects are not
  followed. A request has 15 s and an answer 256 KB.
- Callback (`McpCallbackListener`): 127.0.0.1 only, a random port, one exact path. It takes one answer, then closes; it also closes on Cancel and
  after five minutes. Requests for another path, method or host name do not count as the answer. `state` is checked first, then `iss`, then the
  code. The pages are fixed text.
- Tokens (`McpTokenStore`): `<state>/providers/mcp/<SHA-256 of the address>`, beside the model provider keys and with the same rights (0700 and
  0600, written atomically). The address is the key: two servers with one address share a sign-in, and a changed address never gets the old
  token. Tokens are never in plugin state, a log, an address or a message; messages name a host, a status and a short error code at most.
- Refresh: an agent cannot renew its token, so a chat's start renews one past half of its life. One refresh at a time per address. A refused
  refresh deletes the tokens. Sign out deletes them on this computer only; the service is not told.

Not shared, on purpose: Pi's chat over RPC (omp has no chat), the configuration and context readers (Pi and omp discover files by
different rules), the Claude Code plugin's process poll (its own `AgentWatch` in `src/Tereditor.Plugins.ClaudeCode/Host`: it also
reads Windows, runs on a steppable timer and reports changed workspaces) and the launch lines.

## Checks

`--pi` and `--omp` run `ManagedAgentChecks.Download` against a fixture `bun` for each pin. `--codex` and `--omp` cover
process rows, zombies, nested tereditor apps, agents started by agents and the managed Bun copy; `--agent-launches` reads
the UI launch marker from real processes and follows a replaced agent. `--agent-resume` covers `AgentSessionScan` (the
line cap, sub-folders skipped, the file limit and cancellation) through Pi's and omp's resume lists. `--acp-mcp-sign-in` covers the MCP
sign-in against an OAuth server on loopback (`FakeOAuthServer`).
