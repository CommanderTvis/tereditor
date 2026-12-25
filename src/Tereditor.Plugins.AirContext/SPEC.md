---
id: module-plugin-air-context
type: module-design
status: draft
title: Air Context — semantic code search through the JetBrains Context CLI, as a builtin plugin
parent: group-plugins-code-intelligence
depends-on: [module-plugin-code-intelligence, module-plugin-api, module-plugin-ui-kit]
references: [submodule-host-plugins, submodule-ui-plugins]
tags: [plugins, air-context]
---

# Air Context — workspace semantic search

No upstream counterpart. Original tereditor builtin plugin; before it was a plugin the same code lived in the host core and the
Code Intelligence page.

## Plugin shape

The plugin id is `air-context`. It ships disabled, like Air Gateway. Enabled, it still does nothing by itself: the CLI is not downloaded, no terms are read from the
network and no workspace is indexed until the user acts in the plugin's sections of the Code Intelligence pages. Settings › Plugins is the only switch for the plugin as a
whole. Disabled, the plugin serves no tools, contributes no instructions to agent sessions, shows no section anywhere, accepts no consent calls,
makes no network requests and starts no process; disabling stops running indexing and searches through the activation's disposer, and
the user's project enablement and consent survive for when it is enabled again.

The tool-guidance item ends, for a session's own workspace, with one line stating whether its project has Air Context enabled ("ENABLED ... you MUST call `context_search` first" or "NOT enabled ... use LSP and text search"), so agents need not check. It is computed once when the session's instructions are composed (`WorkspaceText`, H20), not polled: a later change reaches the next session. The workspace-independent text carries no such line. Sign-in and index readiness are not part of it; `context_status` reports them.

**Enable LSP off.** While Settings' "Enable LSP" is off, neither the guidance, the session line (`CurrentText`, `WorkspaceText`) nor the `context_search` description (`CurrentDescription`) mentions LSP. With it on they are unchanged.

**Off for a project.** The three tools are not listed for a session whose project the user has Air Context off for, and so not in the Capabilities tab's "tereditor tools" popup; a call a session still remembers answers, as an error, that only the user can turn it on (`PluginToolDefinition.Off`). Only the user's per-project switch counts: signed out, unaccepted terms, a missing CLI and indexing keep the tools listed. An enabled project is answered from memory; anything else is resolved against the host's workspaces first, so a worktree outside the worktrees folder follows its project. Enable and disable take effect without a restart, and they call `ToolsChanged`, so an open Capabilities tab reads again.

The host half (`Host/`) registers two methods and a channel (`consent`, `workspace`; `changed`), the agent tools, one tool-guidance
item (H20) and observers of terminal agent changes and workspace removal. The UI half (`UI/`) contributes no side tool; it uses the slot seam (W23) for two sections of core's Code Intelligence pages,
present exactly while the plugin is enabled. The account section, in Settings › Code Intelligence, holds what is global to the JetBrains
login: terms review and download, Refresh, Sign in and Sign out, and the signed-in state. The workspace section, in the workspace's
language servers pane, holds Enable for this project and the indexing state; when the login is missing it shows a
one-line notice with a Sign in button (Sign-in, below) and an Open Settings button (`OpenSettings`). The consent window belongs to those sections.

The login is the CLI's, so the host keeps one signed-in fact for all workspaces (`ContextOutcome.SignedIn`: true, false, or null when not
yet probed). The workspace operation `check` probes the CLI's `status` (off the UI thread, no indexing, no source sent) and, like `login`
and `logout`, needs no workspace enablement; a change is published on `changed` to every enabled workspace, so another window or client
follows without reopening. The workspace operation `status` reports the state cached from earlier index and search attempts; `check` (and `signin`, after
its run) asks the CLI, so a sign-in completed elsewhere is noticed. The account section probes on opening, on focus (at most every 15 seconds), on
Refresh, and, after the sign-in terminal opens, every few seconds for at most five minutes, stopping when the tab closes or the login
is accepted. The CLI offers no account query, so no account name is shown and no credential is read. Wire types are in `Contract/`.

State lives in the plugin's own files (H14, H19): the enabled projects in `plugin-state/air-context/projects.json` and the CLI
storage (agreement receipts and the downloaded executable) in `plugin-state/air-context/files`. The user's consent cannot be inferred
from the executable's presence. Host state versions before protocol 8 kept both in the core; opening such a state file moves the
directory and the list once (`AirContextMigration`), sets the plugin explicitly: disabled when the old "hide Air Context" setting was on, enabled when the profile had used Air Context (an
enabled workspace, a consent receipt or a downloaded CLI) and did not hide it, and untouched (so disabled by default) for a fresh profile; an
enabled flag the plugin already has always wins, and removes the old keys in the same save.

The paragraph advertising the tools to agents is the plugin's tool guidance and appears in the Claude Code and Codex instructions
only while the plugin is enabled. The Codex launch line still preapproves the three tool names, whether or not the plugin is on.

tereditor optionally runs the unmodified JetBrains Context CLI on the workspace host.
It downloads pinned 0.9.22.1774 macOS/Linux ARM64/x64 binaries directly from JetBrains,
verified against publisher SHA-256 sidecars. The newest stable version is the one the publisher's installer follows,
`jetbrains-context/release/version.txt` on `download.jetbrains.com`; each build folder holds `SHA256SUMS`. No server binary, installer, agent hook or
proprietary code is bundled. Windows has no verified artifact in this catalog.
[Official CLI integrations](https://github.com/JetBrains/context) and
[service documentation](https://www.jetbrains.com/help/jetbrains-console/getting-started-with-jetbrains-context.html)
are protocol/product references; the public repository is not the CLI source.

## Explicit user controls

The agreement form binds actual-user acknowledgement to the pinned artifact
identity and current combined CLI EAP/AI terms hash. A download does not run the CLI or
enable indexing. Current terms and an unconditional full executable digest are checked
before every fresh native execution; display-only digest caching never authorizes it.
Changed terms, missing acknowledgement, corrupt binaries or unavailable validation
fail closed. No agent operation records consent or enables a workspace.

An operation the terms stop reports `requiresAcceptance`, and every section that shows it has the control that opens the
review: **Review terms…** under the state in the workspace section, and the setup button of the account section, which reads
**Review terms…** instead of **View installation…** while an installed CLI waits for the current terms. The message names
that button. Once the user accepts in any section, window or client, the host forgets the remembered refusals and publishes
the new state to the panes that showed them. The review shows each agreement whole: the publisher's agreement block holds
nested blocks (such as a notice about a coming version), and the block ends at its matching closing tag, not at the first one.
The hash covers everything shown, so such a notice asks for a new review.

In tereditor, only the review window's button downloads. No operation, launch or startup makes tereditor fetch the CLI
(the CLI's own self-update is switched off for the processes tereditor starts, with limits: see Watch daemon and
self-update): an accepted but missing or
damaged executable reports `requiresDownload` with a **Download CLI…** button. A pin upgrade changes the artifact
identity, so the earlier consent does not cover it: the sections report `requiresAcceptance`, and nothing is fetched until
the user accepts. The executable of the earlier pin stays on disk, unused.
The artifact identity is the SHA-256 of the artifact record's JSON, written from source-generated metadata with
the bytes the reflection serializer wrote, so a recorded consent stays valid across releases (`--context` pins it).

Context enablement is a persisted list of project roots (`HostWorkspace.ProjectId`) owned by the plugin's host half, changed only by the plugin's
user-interface methods and published on its `changed` channel to every client, for every workspace of the project. A workspace no open
project knows is its own scope (its path is the key). Consent is the project's, not a worktree's: the user decided that a workspace of an
enabled project, existing or created later (by `workspace_create`, the UI, or on a remote host, whose host resolves its own projects), is
enabled without action, because it is the same repository with the same remote and the same vendor index. The first opt-in per project
and the terms acceptance stay explicit, and a project the user never enabled stays disabled. The UI explicitly explains
cloud processing and automatic indexing on tereditor agent launch. Both sections make their "Air Context" title the link (a small ↗ after it, accessible name "Air Context, opens the website"), and the consent window carries a "What is Air Context?" link; all go to `AirContextContract.AboutUrl` (https://www.jetbrains.com/air/context/), opened through the platform launcher off the UI thread; the workspace section has no Index now, Stop or Logs buttons, since indexing follows agent launches (`--context-ui` checks the link and the buttons' absence). Disabling from any workspace's pane disables the
project (the pane says so), cancels owned requests/indexing and disposes the runtime of each of the project's workspaces.
Removing a workspace keeps its project's enablement. An older per-workspace list (`workspaces.json`, workspace paths) seeds
`projects.json` when that file is missing, and each record is promoted to its project once the host resolves it (in the background at activation, or at the next lookup of any workspace of that project). Removing a workspace also drops its retained in-memory logs.

The current CLI uses its existing JetBrains account, secret store and index cache.
A private `-Duser.home` setting did not isolate its configuration and is not used in
production. tereditor never changes HOME/CODEX_HOME, modifies vendor configuration,
runs setup-agent/refresh-agents/remove-agent/upgrade, or installs global Claude/
Codex instructions/hooks/MCP entries. Interactive sign-in is an explicit user action
in a tereditor-owned host terminal; credentials never pass through tereditor's state,
MCP results or ordinary configuration. This is integration isolation, not a separate
JetBrains identity/cache. The workspace confirmation discloses that distinction.

## Runtime and agent workflow

First recognition of a tereditor UI-launched Codex/Claude process (a terminal agent change the plugin observes) requests background
indexing only for an enabled workspace. A workspace the host creates (`WorkspaceCreated`: `workspace_create`, the UI, or a
remote host) in an enabled project requests the same background indexing, off the observer's thread, and publishes its state on
`changed`, so agents in a new worktree can search without a UI launch there; one of a project the user never enabled starts nothing
(`--context` checks both with the fixture CLI). A per-host launch set handles restored records
without retriggering on model/status updates. Each workspace deduplicates in-flight
index jobs. The native indexer receives the fixed absolute project path and JSON output;
the CLI owns native/distributed indexing locks. Jobs have a 30-minute bound and stop
through their owned cancellation/process tree. Other hosts' or users' processes are
never killed or globally stopped. tereditor runs no `watch` command and does not control the native watch daemon, but the CLI is
expected to start it from `index` (see below).

tereditor's terminal-authenticated namespace and explicit headless MCP route expose, while the plugin is enabled and the session's project has Air Context on:

- context_search: descriptive semantic discovery, an optional contained path filter
  and bounded output. It cannot choose an arbitrary upstream tool. All three tools take an optional
  absolute `workspace`: the calling workspace by default, or another known tereditor workspace of the
  same project (a subagent working in a sibling worktree); an unknown workspace or one of another
  project is refused with the list of the project's known workspaces.
- context_status: cheap managed state, with optional vendor-reported index status.
- context_index: refresh an already-enabled workspace and return immediately.

Search uses a warm stdio MCP connection with exactly one workspace root. The adapter
negotiates supported MCP versions, discovers code_search's schema, adapts text/query
and supported path/limit arguments, handles roots/list and rejects unsupported client
requests. Frames are bounded to 1 MiB and calls to two minutes; visible output is capped
at 30,000 characters with an explicit narrowing hint. Cancellation kills only the owned
connection, and the next query reauthorizes/reconnects. Structured native output remains
structured in tereditor tool replies. No user-control command field reaches agent tools.

Authentication failures are actionable states, not successful empty search results.
Index command completion is not a proof of complete module coverage. Native search
output/status remains authoritative for snapshot availability. Searches may lag working-
tree edits: tereditor does not register roots with the vendor's global overlay watcher itself (`index` is expected to, see Watch
daemon and self-update), and unsaved editor drafts remain an LSP/editor responsibility. Agent prompt appendices
advertise Context for unfamiliar code and, while Enable LSP is on, LSP for known symbols, then targeted reads.
Only tereditor-launched Codex commands receive Context tool approval overrides.

Logs are bounded, workspace-scoped and redacted before retention, including JSON secret
fields, bearer headers and URL queries. Search text/results are not persisted as logs.
UI teardown closes views, not host indexing; disabling the plugin or host shutdown ends the activation, which stops owned indexing and
processes. Direct and remote clients use the same host-owned implementation through the generic plugin call.

## Watch daemon and self-update

Facts below come from static analysis of the pinned macOS ARM64 binary (strings, and disassembly traced from them) and
from the publisher's release notes. The CLI was never run, so no behavior here has been observed. Other platforms'
binaries were not read.

Self-update. `index`, `status` and `search` can start two detached processes: a downloader (`upgrade --download-only`) that
stages a newer build under `~/.jbcontext/versions`, and an activation (`activate-staged`) that moves the active-version
pointer and refreshes installed agent setups. No direct call to either was found from `mcp`, `login`, `logout` or the watch
daemon. Both ask one switch first: `JBCONTEXT_AUTO_UPDATE`, then the setting `updates.auto-update` in the CLI's
`config.json`, then on for the `stable` and `beta` release tracks. The variable is trimmed and ignores case; `1`, `true`,
`yes` and `on` turn updates on, `0`, `false`, `no` and `off` turn them off, and anything else falls through to the setting.

tereditor sets `JBCONTEXT_AUTO_UPDATE=false` for every CLI process it starts (`index`, `status`, including the login probe,
`mcp` and `logout`) and in the sign-in command, on whichever host runs the plugin. A value already in the host
environment wins, whatever it is. The CLI setting does not win: the variable outranks it, so tereditor's runs stay
without updates even when the user turned them on in the setting, and the user's own runs keep following it. The sign-in command
runs through `sh -c`, so a value the terminal's shell sets wins too, in any user shell. The user's terminals and other
processes see no change. A daemon that tereditor's `index` starts inherits the variable; no update call was found in the daemon.

What the switch does not stop:

- The watch daemon hands over to the active version. When it starts, and while it runs, it compares its version with
  `~/.jbcontext/bin/active-version.txt`; when that names another installed build, it starts that build's `watch run` and
  stops. A daemon started by tereditor's pinned CLI can so continue as a build whose digest tereditor never checked, for
  instance one the user's own installation activated. No such handover was found for `index`, `status`, `mcp`, `login` or
  `logout` themselves.
- `index`, `status`, `login` and `logout` do startup housekeeping in `~/.jbcontext` (`mcp` skips it): record the active
  version when none is set, keep the pointer in line with it, and delete old cached builds.

Watch daemon. Of the commands tereditor runs, only `index` registers the workspace on the watch list and starts the
daemon, a detached process meant to outlive the index job. `watch stop` and `watch remove` last (0.9.20 notes).
`JBCONTEXT_DISABLE_LOCAL_OVERLAY` turns the overlay off for a process when it is `true`, `t`, `1`, `yes`, `y` or `on`; any
other non-blank value keeps it on, and without the variable the setting `runtime.disable-local-overlay` decides (off by
default). Off means no registration, no daemon start and no uncommitted changes in search. The spawned daemon does not
inherit the variable, and a running daemon stops only for the setting. Search covers uncommitted changes through the
overlay the daemon keeps, so tereditor leaves both switches alone: search freshness depends on the daemon.

Nothing that registers a launch at login or boot (LaunchAgent, launchd, systemd, crontab, scheduled task) was found in
the binary's strings. That does not prove it registers nothing. With local inference selected (`llamacpp` or `mlx`), the
CLI downloads a runtime and models and runs background servers (0.9.21 notes and the local indexing page). The 0.9.22
notes say that signing in with an organization account saves `release-track` as `beta` when unset.

## Sign-in

Expired sign-in. The CLI has no documented message or exit code for it; what is known is its own log (CLI 0.9.23.1883): "McpAuthRetry -
watch-catalog hit 401; invalidating auth token and refreshing MCP auth", "auth refresh did not produce a client" and
"HTTPStatusException$Unauthorized ... code 401: Token is expired", repeated, on standard error. What it prints on standard output
or exits with while that happens was not observed. `ContextOutput.RequiresLogin` therefore matches the phrases (need to log in,
not authenticated, token or session expired, Unauthorized, 401 near token or auth, and the workspace answer "could not be
authenticated" / "no session would issue" / "jbcontext login", seen as a JSON line `{"type":"error","message":...}` on a failing exit, cut off or whole) in every place the CLI can speak: an MCP
output line that is not JSON or is JSON without `jsonrpc`, a JSON-RPC error (also code 401), a tool result with `isError`, the exit of `index` and `status`
(a failing exit is judged by standard output and error together, a successful one by standard output only), and the MCP
error output. A request that is still waiting after the error output reported an expired token or a failed auth refresh ends
after `ContextMcpConnection.AuthGrace` (10 seconds); an MCP that exits or sends bad JSON after such a line is also an expired
sign-in. All of these raise `ContextLoginRequiredException` (`Expired` when the text says expired): state `requiresLogin`, detail
"Your JetBrains sign-in has expired. Sign in again from Settings › Code Intelligence.", shown by Settings, the pane notice and the
tool replies. A failed MCP connection is dropped, so the next search or check starts a new one and works after the user signs
in; no restart. Output that is still unknown shows one redacted line of at most 200 characters ("did not return valid MCP JSON:
...", "exited with code N: ..."); the longer sanitized text goes to the workspace's Context logs.

Sign in from the section. While the sign-in is missing or expired, a "Sign in" button shows under the account text (Settings › Code
Intelligence) and in the workspace notice. It runs the CLI's own `login` on the host (`ContextRuntime.SignInAsync`): no shell, its
input closed, bounded by `SignInTimeout` (2 minutes), stopped by Cancel; a CLI that is not there says "could not be found". The
reply is the CLI's last output line, or its error, shown under the account text (`SignInOutput`); then the status is read again,
so the expired text goes away by itself. The host operation is `signin` (an account operation, like `check`). Nothing runs at
startup or without the click. The terminal **Sign in…** button stays beside it. While the account section is visible and the sign-in is
still missing or expired, the status is read every `SignInPollInterval` (5 seconds) for at most 60 attempts, off the UI thread, so a
sign-in made in a terminal clears the text by itself; a hidden section does not poll. Checks: `--context` (success, failure, timeout,
cancel and not found, with a fake `jbcontext`) and `--context-ui` (the buttons, Cancel, and the text clearing within a second).

The sign-in terminal tab (**Sign in…**) opens under the plugin's tab key `air-context-sign-in`, with no title of its own; the plugin cannot see when the typed command ends, hence the probe.

## Verification limits

Focused fixtures (`--context`, `--context-ui`, the `context-consent`, `air-context-lifecycle`, `air-context-migration` and `air-context-project` gate cases)
exercise consent persistence, direct and WebSocket plugin calls, launch-triggered indexing, restored launches, deduplication,
tool scoping, path rejection, controlled login recovery, in-flight cancellation, progress/redaction, command arguments, schema
adaptation, reconnect and teardown; that disabling the plugin removes its tools, its instructions and both its sections (and that no side tool exists), stops indexing and
makes agent launches a no-op with no network or process activity; the migration of consent, enablement and the hidden flag; and project scope (`air-context-project`, embedded host with faked worktree
listing): enabling the Default workspace enables existing and later worktrees, another project stays disabled, disabling from a worktree
disables the project, and a per-workspace record migrates to its project. Remote hosts share the host-half code but project scope is not
exercised over WebSocket.

The vendor CLI resolves a worktree to the repository by its remote (`status --project-path=<linked worktree>` reports the same
`repositoryId` and snapshots as the main checkout; verified with 0.9.16.1161, read-only), and needs no per-directory init or hook.
Search at a revision without its own snapshot is the vendor's choice of snapshot and was not verified.
Fake executables never accept JetBrains terms, authenticate or index real source. Expensive real-provider corpora remain opt-in
and are not added to the full gate.

Native 0.9.16.1161 help/config/MCP startup were inspected in a sandbox denying
network and writes outside task scratch after confirming the user's existing artifact
receipt and publisher checksum. The signed-out MCP startup requires login. No real
login, cloud upload, indexing or authenticated search has been executed by the agent.
A signed-in smoke test and opaque vendor cache/watcher behavior remain unverified;
fixture results do not establish those guarantees or completely private credentials.
The 0.9.22.1774 checksums come from the publisher's sidecars and `SHA256SUMS` (they agree; the `SHA256SUMS.asc`
signature was not checked). On 2026-11-26 the macOS ARM64 binary was downloaded, matched its pinned SHA-256 and had its
printable strings read; it was not run, because the agent's permission system refused the sandboxed run. That the commands,
flags and `code_search` schema tereditor uses still hold rests on the release notes of 0.9.17 to 0.9.22, which announce no
change to them. `--context` checks that every launch path hands the fixture CLI the self-update switch; that the real CLI
then stays on its version is unverified.
