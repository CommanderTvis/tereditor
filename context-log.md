# Continuation log

Recent task outcomes that a later session may need to continue: what landed, what was checked, and what was not.
Durable facts belong in the owning module `SPEC.md` files and open work in [STATUS.md](STATUS.md); this file is not
a second contract and code is the source of truth.

Rules for adding to it: one short entry per landed task (heading `## YYYY-MM-DD — topic`, at most about ten lines:
what changed, checks run, what was not verified). Keep roughly the last twenty entries; when adding one, delete the
oldest, and delete any entry whose facts have moved into a spec or STATUS.md or that a later entry supersedes. No
build logs, step-by-step progress or rebase notes.

## History before 2026-11-29 (summary)

The full chronological log is in Git history (`git log -p -- context-log.md`). September 2026 built the Avalonia
prototype over the transport-independent host and ported the upstream docking, layout and E2E behavior; the separate
validation ledger was retired on 2026-10-15. October added language servers (later one builtin plugin each, Plugin API
H21), the optional IntelliJ provider, embedded Air Context, the Linux AppImage port, embedded Tailscale for Android and
the browser, the Specs and Blueprint builtins (off by default), workspace switching without the loading flash, and the
GitHub and Processes plugins. November moved IntelliJ to JetBrains' licensed release, added Pi, Model providers, the
shared chat view and Runtimes for tooling, started refusing external plugins, and made the desktop app and remote host
packages NativeAOT. Late November moved to .NET 11 (runtime async off) and Avalonia 12.2, gave Pi and omp shared plugin
code and Codex and omp one process poll, pinned omp 19.2.1, and fixed Tailscale pairing with Serve on start. Facts are
in the module specs; open work is in [STATUS.md](STATUS.md).
packages NativeAOT. Facts are in the module specs; open work is in [STATUS.md](STATUS.md).

## 2026-11-27 — omp 19.2.1, no self-update for managed agents, omp colors

The pin is omp 19.2.1. The managed omp and Pi cannot update themselves
([omp spec](src/Tereditor.Plugins.Omp/SPEC.md), [Pi spec](src/Tereditor.Plugins.Pi/SPEC.md)). omp wears its gradient mark
with colored agent icons. Proven from the package source and by fixture checks; not verified: a real omp or Pi run, Windows,
the running app.

## 2026-11-27 — Pi and omp share their plugin code

`Tereditor.Plugins.Agent.Host` and `Agent.UI` now hold the shared download, version probe, pane and settings parts; no
wire or plugin API change. The browser build passed with `DisableParallelAot` (the memory guard stopped a parallel
one). Not verified: the running app, Android.

## 2026-11-27 — Codex and omp share one process poll

The poll lives in `Tereditor.Plugins.Agent.Host` ([spec](src/Tereditor.Plugins.Agent.Host/SPEC.md)), which Codex now
references; no behavior change. Claude Code keeps its own poll. Checks: build, format, `--codex`, `--omp`,
`--agent-launches`, `--conformance`. Not verified: the running app, browser and Android builds.

## 2026-11-27 — Tailscale pairing with Serve on start

With Serve on start on, an approved device got a bare 503. Pairing now serves beside a listener the tailnet cannot
reach, and the client says why pairing failed ([spec](src/Tereditor.Plugins.Tailscale/SPEC.md)). Not verified: a
real phone and tailnet.

## 2026-11-27 — Plugin clients no longer share keyboard focus

All clients of an external plugin shared Avalonia's one keyboard device, so another client's new view or click canceled
a held button (a CI failure) and typing could land in another client's field. Each client context now has its own, and
a view opens without focus ([spec](src/Tereditor.Plugins.Runner/SPEC.md)). Not verified: the running app.

## 2026-11-27 — The Claude debug log keeps its lines in order

Three threads could list a line after a newer one, and the panel then dropped it ([spec](src/Tereditor.Plugins.ClaudeCode/SPEC.md),
Debug mode). Checks on macOS: `--claude-chat-host`, format; CI runs it on Linux. Not verified: the running app. Open: a new
log restarts its numbering at 1, so a panel that stayed open would likely drop its lines (read in code, not reproduced).

## 2026-11-27 — Claude Code rules in the Context tab

The tab reads `.claude/rules` as Claude Code does and says when each rule loads, now including folders below the
session's as on demand rows, from a bounded search asked apart from the configuration
([spec](src/Tereditor.Plugins.ClaudeCode/SPEC.md), Rules: sources, limits, skipped folders). Checks on macOS:
`--claude-code`, format. Not verified: the running app, Windows, a very large project.

## 2026-11-27 — Terminal file underlines stay while the line is edited

Any edit gave a line new text, so its links vanished until the debounced re-resolve. A changed line now shows the names
still whole on it from the lines it replaced ([spec](src/Tereditor.UI/Terminal/SPEC.md)). Checks: gate cases
`terminal-links-ui`, `terminal-commit-navigation`, `terminal-commit-links`, format. Not verified: the running app.

## 2026-11-27 — Two check races behind the red Linux shard

Run 46068235565: the PDF case saw a render in a preview that a text-to-bytes change then replaced, and
`E2eWorkspace.Until` reported that as a timeout; the pane now keeps a view that still fits. The wide-shell check read
the editor before its layout pass. Kept fixtures upload as `checks-fixtures.tar.gz`. "Watching interrupted" and
"subscription dropped" lines also fill the passing run. Checked on macOS: `--drawers`, `--pdf-preview`, seven gate
cases and the format verify. Not verified: the full suite, Linux, the upload step on CI.

## 2026-11-28 — Metal underlines stay while the line is edited

Ghostty's renderer now applies the Skia rule in the frame itself: `Native/line-links.zig` holds the known lines and the
last resolution's names, and takes a push only for lines still showing what was read
([spec](src/Tereditor.UI/Terminal/SPEC.md)). Checks on macOS: its Zig tests (run by the build), a throwaway
`test-lib-vt` scenario on a real Ghostty terminal that failed with the old code, build, format, gate cases
`terminal-links-ui`, `terminal-commit-navigation`, `terminal-commit-links`. Not verified: the Metal view in a real
window (draw, the view's push), macOS x64, CI.

## 2026-11-28 — .NET 11 and Avalonia 12.2, runtime async off

All heads retargeted. Runtime async is off until .NET 11.0.1: 11.0.0 has defects in it, and .NET's own libraries
still use it ([building](docs/develop/building.md#runtime-async)); `TereditorRuntimeAsync` turns it on. The
browser client publishes on the WebAssembly SDK and runs on one thread
([spec](src/Tereditor.Browser/SPEC.md#build-and-startup-on-net-11)); delete `src/Tereditor.Browser/obj` after changing
`WasmEnableThreads`. Fixed: watchers after a deleted folder, unreadable Linux fallback fonts, rows shown twice in a
list with a selection, browser terminal text reads that grew memory behind the heap. Checked on macOS arm64 with it
off: build, format, full suite, Android Release APK and package check, NativeAOT headless publish. On earlier tips:
the browser check task, published bundle and app package. Not verified: Linux, Windows, an Android device, the running
app, the container.

## 2026-11-29 — Host settings show Tailscale pairing's own listener

Settings › Host names pairing's own listener and its address, and Stop listening stops it with the shared one
([spec](src/Tereditor.Plugins.Tailscale/SPEC.md)). Pairing sets up no Tailscale forwarding. The header's Listening
mark shows for it too. Checked on macOS: build, `--tailscale`, `--serving`, format, all before the mark change.
The mark change was checked on Linux x64: `--serving` passes, and fails with the mark's `HostSync.cs` change reverted.
Not verified: the running app, a real phone and tailnet. Whether the second listener should exist is still open.

## 2026-11-29 — Avalonia nightly from the nightly feed

Avalonia is 12.3.999-cibuild0101624-alpha (main, aab251fd99), with AvaloniaUI/Avalonia#22973 and #22968; its ids alone
restore from Avalonia's nightly feed ([feeds and risk](scripts/README.md#nuget-packages)). The unreadable-font
workaround is gone; the list auto-scroll one stays (#23038 still reproduces on this build). Checked on macOS arm64:
build, format, audit, full suite (three shards), browser check, Android Release APK and package check. The new font
check's source ran only in a small net10.0 harness on Linux arm64 (fails on 12.2.0, passes here); its gate case first
runs on CI's Linux shards. Not verified: CI, Windows, desktop NativeAOT on this build, an Android device, the running app.

## 2026-11-29 — Threading, host side: five proven hangs and races

State changes compute with no lock held and only file work runs under the commit lock
([host state](src/Tereditor.Host.Core/HostState.SPEC.md)); terminal hooks run before the terminal lock and a start
reserves its session ([terminals](src/Tereditor.Host.Core/Terminals.SPEC.md)). Also fixed: the state/language file
deadlock, the Blueprint/terminal deadlock, a canceled attach, late plugin activation, undo expiry against a restore.
Fixed cases are the gate case `threading-races`; the rest of the mode still fails. Checked on macOS arm64: build,
format, full suite (three shards). Not verified: Linux, Windows, CI, the running app. Open: shells still spawn under
the terminal lock; the other `--threading-races` cases.

## 2026-11-29 — Pi in a terminal

Settings › Pi › Presentation (Chat by default) can run Pi's own interface in a terminal tab from every start, with the same Pi,
model source and tereditor tools; the cards are Claude Code's, now the shared `PresentationChoice`, and the pinned Pi's terminal
program comes from the writer omp now shares ([Pi spec](src/Tereditor.Plugins.Pi/SPEC.md), Terminal presentation). A browser
tab's Pi offers only Chat and says why. Checked on Linux x64 with the native Ghostty library not built (Zig cannot fetch through
this VM's proxy): Release build, format, `--pi`, `--omp`, `--claude-code`, `--agent-launches`, `--conformance`, `--spelling`.
Not verified: macOS (a system `pi` under node may not mark its tab), Windows, the running app, a real Pi.

## 2026-11-29 — Memory limits show the real number

Settings › Processes names the automatic limits in the host's numbers ("Automatic: 8 GB (a third of 24 GB)", the 4 and
32 GB bounds in words), marks fixed sizes over the host's memory, and shows "Automatic" until the host answers (Processes
wire version 2). The status tool and the code-intelligence budget say the same way how memory gave them
([terminals](src/Tereditor.Host.Core/Terminals.SPEC.md), [Processes](src/Tereditor.Plugins.Processes/SPEC.md)).
Checked on Linux x64 (as root): build, format, `--case terminal-memory-guard`, `--processes`, `--case code-intelligence-plugin`
(each fails without the fix), browser build, every suite case once: ten cases unrelated to this fail the same on the base
commit there. Not verified: macOS, Windows, CI, the running app.

## 2026-11-29 — Air Context says when the JetBrains sign-in expired

An expired or refused sign-in (401, "Token is expired", failed auth refresh) now ends as "Your JetBrains sign-in has expired.
Sign in again" in Settings, the pane and the tool replies, instead of "did not return valid MCP JSON"; unknown output shows a
bounded, redacted excerpt. New fixture scenarios in the `--context` native-command case. The real CLI's stdout and exit code in
that state were not observed (spec). Linux sandbox: the native Ghostty library could not be fetched, so it was stubbed for the
build. Not verified: macOS, the running app.

## 2026-11-29 — No leftover check processes

A killed check run no longer leaves `Tereditor.Checks --tree-fixture` and other fixtures running for days: a sentinel kills
the run's survivors, fixtures end with their parent or after a hard bound, and a whole run fails on survivors
([spec](tests/Tereditor.Checks/SPEC.md)). Checked on Linux only; macOS (`ps` flags, `lstart`) is untested.

## 2026-11-29 — Agent effort levels share one drop-down

Settings › Claude Code and Codex (Default effort) and Pi (Thinking level, formerly cards) use one `EffortPicker`
from Agent.UI: label, full-width list, the level's description under it, then the page's note. omp and ACP have
no level setting. Gate case `agent-effort-pickers` (also in `--pi`) checks all three pages; with
`TEREDITOR_CHECKS_KEEP=1` it captures them in light and dark. Not verified: macOS and the running app.

## 2026-11-29 — Chat chips per agent

The chip gear under a chat's input lists only the chips that agent's chats can show (`ChatAgent.Chips`), and each agent
keeps its own hidden set in its plugin's settings in host state (ACP: one per configured agent); table and rules in the
[Chat spec](src/Tereditor.Plugins.Chat/SPEC.md). The old client-local `chat-composer` field is gone, with no migration.
New mode `--chat-chips` (gate case `chat-chips`). Checked on Linux x64 in a cloud job: build, format, browser build, the
chat, agent and plugin modes, full suite in three shards. Eight cases failed. Seven fail the same way on the base commit
(VM limits: no IPv6, no foreign process, layout, IntelliJ paths, OSC title, registry, branch graph). `lsp-settings` failed
only inside shard 1 and passes alone, so it depends on run order (not investigated). Not verified: macOS, Windows, the app.

## 2026-11-29 — GitHub commit references and avatars look like github.com

Issue and pull request tabs group a person's commit references into GitHub-style rows (Verified or Unverified pills
from `signature.state`, horizontal "…" message button, short ids), and every place that names a person shows the one
host-fetched avatar ([spec](src/Tereditor.Plugins.GitHub/SPEC.md), Browsing issues and pull requests). Saved-data
format 4. Checked on Linux x64: Release build, format, browser and Android builds, `--github-browser` with its renders
compared to github.com screenshots, 32 temporary reverts each failing a check, full suite in three shards. Failing
there and on the base commit: owned-processes, tailscale, language-editor, BranchGraphChecks-RunUi, language-services,
terminal-hosts, registry. Unsteady: codex-ui and codex-terminals (the `/model` wait, also on the base). Failed once in
a tip shard only, cause unknown: lsp-settings, language-exit. Not verified: macOS, Windows, CI, real `gh`, the app.

## 2026-11-29 — Closing a chat no longer leaves its agent behind

Claude Code, Pi and ACP chats share one session lifecycle ([spec](src/Tereditor.Plugins.Chat/SPEC.md#session-lifecycle)).
Fixed: an agent left running or connected after close during start, two agents from a double open, pushes published
under the session lock, a prompt to an ended Pi waiting 30 s, an old interrupt settling a new turn, a plugin channel
snapshot landing on newer pushes, and a Pi close hanging on a Pi that reads nothing. Gate cases `threading-races` and
`chat-lifecycle`; each race case failed with its fix reverted. Checked on Linux x64: build, format, the chat, Pi, ACP
and plugin-ui modes, browser and Android builds, full suite. Not checked: macOS, Windows, the browser at run time, the
app. Reviewed only: ACP double open and host-level open/close order; a Pi write blocked in the kernel ignores cancel.

## 2026-11-29 — Threading, workspace actions: fixed sessions and newest-read-wins

Each workspace has its own fixed project session ([UI spec](src/Tereditor.UI/SPEC.md), Workspace sessions): dialogs,
menus and Git actions left open after a switch or a removal never reach another checkout, a removed workspace's dialog
closes with a message, and a superseded switch cancels its host call. Open editors and byte or Git LFS diffs reread
through `LatestRequest` and never fall back. Gate cases (`threading-races`) cover these, wait for events, and each new
one failed with its fix removed. Checked on Linux x64 as root: Release build, format, browser and Android builds,
`--sync`, `--workspace-switch` (switch latency equal to the pre-branch base on the same VM), full suite in three
shards: 280 passed, 9 failed, 8 of them also failing at the base commit here; `GitHubTabCloseE2E` failed once and
passed alone. Not verified: macOS, Windows, CI, compact and Android dialogs, the running app.

## 2026-11-29 — Air Context CLI self-update switched off

tereditor starts the Context CLI, and its sign-in command, with `JBCONTEXT_AUTO_UPDATE=false` unless the host
environment already sets it; the watch daemon is untouched. Static analysis of the pinned binary settled the accepted
values, and showed that the daemon can still hand over to another installed version. Checked on Linux x64: `--context`
and `--context-ui` pass with a fake CLI; `--context` fails with the switch removed. Not verified: any behavior of the
real CLI, which was never run. Details in the [Air Context spec](src/Tereditor.Plugins.AirContext/SPEC.md).

## 2026-11-29 — One layout, no presets, no reset

Layout presets (built-in and custom, their host state and wire field) and Reset frame (Settings and View menu) are
gone. A new window starts with one right pane holding Files, Specs, Review and Agent
([spec](src/Tereditor.UI/Docking/SPEC.md#default-layout)); docking checks start from `DockFrames.TwoRightPanes`. The
rpc-codec and persisted-json golden files were edited by hand; old profile and state inputs still carry presets and
load. Protocol 28 marks it, and `--state` fails if a feature version exceeds the protocol version. Checked on Linux
x64: build, format, the layout, state and wire modes, a headless render of the default window, and `--sync` failing
with Files moved off the first tab. Not verified: macOS, Windows, Android, the running app.

## 2026-11-29 — Saved keys reach the browser tab's Pi

No key saved in Model providers had reached the Playground's Pi since e6d2eb1c (it read only a user-made `auth.json`).
The launch now names the key store to the in-page agent, per chat and whatever the Pi command setting
([Browser spec](src/Tereditor.Browser/SPEC.md#pi-in-the-tab)). Checked: `tabpi-keys.mjs` fails on main and on the 1.7.0
update and passes now; `tabpi-browser.mjs` (real page, refused network), `--pi`, `--providers`. A remote host is
unchanged: Pi runs there and the browser gets no key. Not verified: a real provider, Safari and Firefox.

## 2026-11-29 — Pi is 1.7.0 everywhere

The pinned Pi and the browser tab's Pi are `@earendil-works/*` 1.7.0, the latest release (integrity checked against the npm registry; facts in the [Browser spec](src/Tereditor.Browser/SPEC.md)). The browser bundle was driven against a refusing fetch and pi-ai's scripted provider. Its breaking
change (install telemetry removed) touches nothing tereditor uses; RPC, `PI_CODING_AGENT_DIR` and the update variables
are unchanged. Checked: a real download with Bun and a start in RPC mode with no key, and with a models file as Model
providers writes it (helper key, network refused). Not verified: macOS, Windows, the running app.

## 2026-11-29 — Threading build gates

Blocking waits, `Thread.Sleep`, unscheduled `ContinueWith`/`StartNew` and `async void` outside event handlers fail every
build of `src/`, Browser included; allowed sites state a reason, and 25 member entries wait for other threading slices
([analyzers spec](src/Tereditor.Analyzers/SPEC.md)). A project that loses an analyzer fails too. Checked on Linux:
Release build, format, `--threading-gates` (also failing with each guard removed), the Browser build (also failing on
code under `#if BROWSER`). The argument-free suite (three shards, run as root without IPv6) failed 9 cases: 7 fail the
same on the commit before the gates. Two intermittent failures had real causes, now fixed with checks that fail without
the fix: a terminal title change rebuilt its pane and closed menus open in it (`codex-ui`, `--dock-input`), and a
language server's exit showed before it was saved and announced (`--case language-exit`). Not verified: the Android build (SDK packages need a license accept),
macOS and Windows.

## 2026-11-29 — Copy link on Markdown links

A right click on a link in the Markdown preview and in chat replies offers "Copy link" (rules in the
[UI Kit spec](src/Tereditor.Plugins.UI.Kit/SPEC.md) and [Chat spec](src/Tereditor.Plugins.Chat/SPEC.md)).
Checked on Linux: Release build, format, `--markdown-copy-link` (fails without the change), `--claude-chat-ui`, the
browser build. The sharded suite fails seven cases that fail the same way on the base commit in this root VM
(owned-processes, tailscale, language-editor, BranchGraphChecks-RunUi, language-services, terminal-hosts, registry).
Not verified: macOS, Android's long press, the browser at run time.

## 2026-11-29 — Changed links in rendered Markdown diffs

A link whose label changed now marks the removed and added words inside one link; a changed address shows the old
link removed and the new one added; angle-bracket autolinks render. Rules in the
[UI Kit spec](src/Tereditor.Plugins.UI.Kit/SPEC.md). Checked: `--markdown-link-diffs` (fails without the fix), the
Markdown and documents modes, `--drawn-rendering`. Not verified: macOS rendering; a changed reference definition is not marked.

## 2026-11-30 — Check failures on a root Linux VM without IPv6

Product: as root the host refuses another user's process for owned_process_report (uid test, not only kill(0)); a failed
Tailscale pairing records its cause before the device is answered; Project home refills its cards on a specs answer that
arrives while they are detached. Checks made to test the same behavior as root, without IPv6 and on Git 2.43, and four
races fixed (remote PR status before plugins start, Tailscale teardown, GitHub tab first load, Code Intelligence Retry).
Verified on Linux: Release build, format, focused cases looped under CPU load, the three shards (only codex-ui red,
fixed on another branch). Open: `WebSocketRpc` aborts its sockets as its listener stops, so a remote call that stops
that listener (turning Tailscale off) can lose its reply and hang the client; tailscale shows it under heavy load.
lsp-settings and blueprint-ui's resume message did not reproduce. macOS and Windows unchecked.

## 2026-11-30 — Zig packages without Zig's fetch, mise.lock stays put

Zig's own HTTP client is reset by some proxies (cloud sessions), so `RestoreZigDeps(zig)` restores every package from
the pinned mirror, else downloads the upstream URL and has Zig import it. `zig-deps.lock` lists the five packages of
the linux-x64 and WASM builds; its asset `zig-deps-2f15f73764c3` is now published (not re-tested here).
`scripts/mise` runs locked; the lock now holds Merman's eight platforms, and `--mise-lock` fails on an incomplete lock.
Checked on Linux: cold-cache VT and browser builds, `--zig-deps`, `--mise-lock`, `--conformance`, format. Not checked:
the macOS view, Windows, Android.

## 2026-11-30 — Denied Context rows stay listed; skill files open, reveal and delete

Denied skills, commands, MCP servers and tools stay listed in the Context tab, marked Denied with the entry and file
that deny them; the menu removes exactly that entry, or opens a file the pane does not write
([spec](src/Tereditor.Plugins.ClaudeCode/SPEC.md)). Capabilities skill links open SKILL.md; skills, commands and
subagents can be revealed (Plugin API W13 `RevealLabel`/`RevealAsync`) and deleted. Checked on Linux x64 (cloud VM):
Release build, format, `--claude-code`, `--plugin-crossing`, browser and Android builds, each new check failing with
its fix reverted, full suite in three shards: nine cases fail here and identically on 8fa58963 (root user, no IPv6,
headless terminals). Not verified: macOS, the real file manager, the running app, CI.

## 2026-11-30 — Settings batch checked on Linux x64

The batch from the Listening mark to protocol 28 was verified in a Linux x64 container: Release build, format, the brief's
modes, and each batch check failing with its fix reverted. Number box corners were compared before and after. Fixed
checks that depended on the machine: Git before 2.48, root's `.bashrc` and `#` prompt; the replay setting check
now runs on Linux. Still failing here and at the base: `owned-processes`, `language-services`, `BranchGraphChecks-RunUi`
(root ignores permissions), `tailscale` (no IPv6), `language-editor` (cause not found). Root's stock `.bashrc`, which
titles every prompt, fails `codex-terminals`, `codex-ui` and the browser terminal colors step, where typed input was
lost; with an empty HOME they and all of `check.mjs` pass. Not verified: macOS, Windows, Android (the SDK license step), the running app.

## 2026-11-30 — Merged tree checked on Linux

The tree assembled from fourteen jobs builds again: a stale Claude Code host allowlist entry was dropped (24 entries
remain, each still needed). Check fixes: the workspace listing hook reaches every session of a window
(ExternalWorkspaceE2E), and the Discord presence check counts frames before it sends one (it could wait forever under
load). air-gateway-ui's earlier failure was already fixed on the tree; a forced late push reproduces CI's message with
the old wait. The title check's plain prompt is gone: the checks' own HOME already avoids a titling `.bashrc`.
Checked on Linux x64 as root: Release build, format, browser build and `browser check`, `--air-gateway`, `--terminals`,
`--sync`, `--workspaces`, full suite in three shards (298 passed). `--switch-latency` misses its 100 ms budget here (p90
about 200 ms) as on the base commit. `scripts/mise run android` (Debug) builds. Not verified: macOS, Windows, the
Android package and a device, packaging, upstream Git fixtures, the app.

## 2026-11-30 — A stopping listener drains in-flight replies

A remote "turn Tailscale off" lost its reply because the plugin's teardown stopped the same listener and `WebSocketRpc`
aborted every socket at once. Each connection now drains (`RpcPeer.Drain`, at most two seconds): open unary calls finish,
new calls are refused, streams and calls the stop canceled end with the connection, then a WebSocket close follows the
last reply. The client keeps a completed reply when its connection ends. `reconnect` forces the stop order and
`--transport` the read after the end; both fail without their fix. The close instead of an abort, a reader already
waiting and an owed credit are covered only by runs under load (three busy loops, final tip: `--reconnect` 10/10,
`--tailscale` 5/5).
The Tailscale check's `BesideAnotherListener` also waited only for Disabled. Not verified: macOS, Windows, browser, Android.

## 2026-11-30 — GitHub: new issues from the Issues tab

The GitHub plugin could not create issues at all (only comments, state changes and pull requests). The Issues list now has New issue, a title and description form with Write and Preview (shared with the comment box), and a host method `createIssue` through `gh api`. Detail titles of issues, pull requests, discussions and runs are selectable. Checked: `--github-browser` (host calls, cache drop, gate, form, double click, Cancel, light and dark pictures). Not checked: a real gh and github.com, macOS and Android builds.

## 2026-11-30 — ACP chat is ready right after sign-in

A chat whose agent refused its start or a prompt for want of a sign-in now continues by itself: the card's sign-in runs on the
chat's own connection, and a sign-in in Settings, a watched Run in terminal tab or Try again restarts the agent and resumes; the
waiting prompt goes once ([spec](src/Tereditor.Plugins.Acp/SPEC.md), Signs in with). Junie 4171.7's behavior was read from its
package with javap; it was not run and no account was used. Checked: `--acp` (fixture agents through the real host, and the chat
view headless). Not checked: macOS, a real Junie sign-in, and a real terminal tab's events (the tab's events are faked).

The plugin-surface checks accepted a capture taken before the plugin had the new size: a resize is one-way and a capture call can
overtake it, so app and plugin agreed on the 1-pixel frame. Settle now needs the size last sent ([spec](src/Tereditor.Plugins.Runner/SPEC.md)).
Proven by holding resizes back in the runner: the old check fails as in the gate, the new one passes.

## 2026-11-30 — GitHub: labels and assignees on a new issue

The New issue form offers labels and assignees (chips show the choice; the draft keeps it) only to accounts with push access, because GitHub drops them silently otherwise; anything not applied is named on the new issue. Checked: `--github-browser` (calls, permission gate, dropped choices, draft rules, light and dark pictures). Not checked: a real gh and github.com, and repositories with more than 100 labels or assignable people.
