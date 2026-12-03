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

## 2026-11-30 — No empty bar in macOS full screen

On macOS 26 the empty compact toolbar that selects the larger corner showed as a white strip over the content in
full screen. `MacWindowChrome` now detaches it on entering full screen and attaches it again on leaving
(`WantsToolbar(os, state)`, checked in `--shell`). The unified rail's first row stays in full screen because it holds
the add-project button (`--unified-chrome`). Real macOS behavior, including the exit animation, is unverified.

## 2026-11-30 — Typing in an agent's terminal keeps focus during its turn

A rebuilt dock group now keeps its panel and body and redraws only its strip, and a tab icon change takes that path
instead of redrawing the whole dock; a full redraw gives focus back ([spec](src/Tereditor.UI/Docking/SPEC.md)).
omp 19.2.1 titles its tab "π <spinner> <session>" every 250 ms; the host passes on at most one title a second, and a
spinner in the middle of a title is not stripped (only a leading one is). Before the in-place retitle of 2026-11-30,
each of those titles rebuilt the group and dropped focus; the check fails that way with retitling turned off. Gate case `terminal-focus` types into a real
PTY tab through spinner titles, same-named tabs, a file tab's folder line, tab icons and pane refreshes. Linux headless
only: macOS, the Metal terminal and a real omp turn are unverified.

## 2026-11-30 — Mermaid on Windows and Linux (Merman 0.11.0)

Merman 0.11.0 everywhere through its C ABI 3 (`MermanNative`, an engine pool): release SDKs for macOS and Linux, Windows and
Android built from `MERMAN_COMMIT` (`scripts/build-merman.cs`), the browser on `@mermanjs/web-render`. Theming moved from
the removed `host_theme` to the `editor` preset with our tokens; new Svg.Skia fixes in the [UI Kit spec](src/Tereditor.Plugins.UI.Kit/SPEC.md).
Checked on Linux x64: `--mermaid-render` (16 types, light and dark, PNGs looked at), `--mermaid-stroke`, `--visualize`,
`--visualize-selection`, `--markdown-tables`, `--design`, the full suite, `browser` and its `mermaid.mjs` acceptance; both Android ABIs built by the recipe and their ELF inspected; the SVG-only source build matched the release SDK byte for byte on linux-x64.
Not checked: macOS link, the Windows source build (x64 and ARM64), an APK.

## 2026-11-30 — Settings read as words, not key = value

Claude Code's, Codex's and Pi's Settings tabs show plain titles and values in words (On/Off, Low, 400,000, model names,
lists one item per line, no quotes or brackets); in Claude Code and Codex each key family is one block with its summary
and file once and a compact line per key (kit `ScopedSetting.SettingGroup`, `SettingEntry`, `SettingWords`). The exact
key stays the tag, tooltip, copy and filter target. Checked: `scripts/mise run build`, `scripts/mise run format`,
`--setting-words` (new, gate case `setting-words`, pictures at 240/330/760 px in both themes), `--claude-code`,
`--codex`, `--pi`, `--conformance`, and the merge lane in six shards (292 cases; `design` caught off-scale
spacing, fixed). Not checked: the slow lane, Android and Browser builds, macOS.

## 2026-11-30 — Tab menu item says Ungroup

The tab menu's "Show on its own" is now "Ungroup" (`DockGroups.cs`, the check and `Docking/SPEC.md`). Checked: `scripts/mise run build`,
`scripts/mise run format`, `--vertical-tabs` (exit 0; its "two tabs shown together" case uses the new label). Not checked: the full
suite, macOS, Android, Browser, CI.

## 2026-11-30 — Changes review: tidy toolbar and a file outline

The review's toolbar is one aligned row (segmented Stacked | One file and Split | Inline, checkbox options, icon
actions, separated title and counts) that moves parts to a More menu as it narrows; an outline column lists the changed
files, follows scrolling and jumps in the virtualized review, and becomes a drawer below 720 px
([spec](src/Tereditor.UI/Panels.SPEC.md#changes-review)). Checked on Linux headless: `--review-toolbar` (also gate
case `review-toolbar`, with renders looked at in both themes), `--review-presentation`, `--review-retention`,
`--diff-virtualization`, `--persisted-json`. Not checked: macOS, the running app, VoiceOver.

## 2026-11-30 — Avalonia nightly cibuild0101752

Avalonia is 12.3.999-cibuild0101752-alpha (main at 332fa6959d) from Avalonia's nightly feed, not the pull request feed. The
commits show #23047 (bc32fa7, #23038's fix), #22973 and #22968 in it, and all 15 mapped package ids exist at that version.
The list scroll workaround stays gone; `--drawn-trees` (`TreeEditsKeepRows`) guards #23038. Not verified: macOS, Metal,
Windows, Android, CI.

## 2026-11-30 — EPUB large-book stall check counts only the UI thread's work

The one-off `epub-reader` failure (312 ms opening a large book) was a blocking gen0/gen1 garbage collection on the
UI thread, stretched by a loaded machine; no viewer job was slow. The stall probe now subtracts collector pauses
from each wait, reports the longest wait and its pause, and first proves it catches a 400 ms UI-thread job
([EPUB spec](src/Tereditor.Plugins.Epub/SPEC.md)). Reproduced on Linux with 12 CPU burners (3 of 3 failed before,
passed after); an injected 400 ms stall in the viewer still fails. Not verified: macOS, Windows, CI.

## 2026-12-01 — Settings: "Preview tabs" label

The Layout switch "Preview files before keeping them" is now labeled "Preview tabs" (XAML `Content`, Layout spec
wording). The name, the explanation under it and the setting are unchanged. Settings has no text search; the only
search box is Keymap's. The Layout section summary still reads "Panes, file previews". Checked on Linux: `scripts/mise run build`
(0 warnings, 0 errors), `scripts/mise run format` (verify), and gate cases `PreviewTabsE2E`, `LayoutSettingsE2E`
and `settings-navigation` (passed, exit 0). Not verified: macOS, the running app, a screenshot.

## 2026-12-01 — About frog is whole in its dialog

The About dialog's 32 px button style cut the 48 px frog. The frog button now takes its logo's height; the other dialog
buttons stay 32 px ([panels spec](src/Tereditor.UI/Panels/SPEC.md)). `--about` opens the real dialog and fails when the frog
is under 48 px, clipped by an ancestor, or another dialog button is not 32 px; before the fix it failed at 48x32. Pointer
press on the top edge and Enter open the bubble. Full merge-lane suite on the tip (three shards, 296 cases) passed on
Linux. Not verified: macOS rendering and the running app. Search found no other dialog control with content over 32 px.

## 2026-12-01 — Headscale control server (experimental, untested)

Android and the browser can use a Headscale server; desktop and host use the installed CLI, signed in by the user
([Tailscale spec](src/Tereditor.Plugins.Tailscale/SPEC.md#headscale-experimental-untested)). https only; with a server
set, only its own sign-in pages open; an identity is never reused across servers. Checked on Linux: build, `--tailscale`,
`--android`, `tailscale.mjs`, browser build, opt-in `--headscale` (passed), full suite in four shards (spelling failed
only on the session's own job brief, which is not part of the tree). Not checked: Android build (its
task accepts the SDK license), a real browser or phone against Headscale; `/key` sends no CORS headers, so the browser
node likely needs a proxy.

## 2026-12-01 — Menu labels: ellipsis, Copy relative path, Move to Trash

Menu items that open a popup end with "…" (rule in AGENTS.md, User-facing text): tab and terminal Rename…, Open project…, Start work…, Close project…, Remove from tereditor…, About tereditor…, the three terminal Attach items, Claude's Turn on…/off… edits, Move to Trash…. Resume, Fork and Teleport launcher items lost theirs (the CLI's own picker, no app popup). Files, tab and change-row "Copy path" is now Copy relative path. The Files menu item "Delete file/folder" is Move to Trash… (the host only trashes, never deletes for good). Checked on Linux x64: build, format, `--about`, `--menu-layout`, `--dock-input`, `--files`, `--changes`, full suite in three shards, browser build. Not verified: macOS, Windows, Android, packaging; the macOS-only Files trash check did not run.

## 2026-12-01 — Tab menu: move items shown only where they can act

Tab menus hide Move up/down (and Move left/right) when the tab cannot move that way, instead of showing them disabled; a
first, middle, last or lone tab shows only the moves that work. Visibility is read again each time the menu opens, and
separators show only between two visible entries. Docking SPEC and `--dock-input` (first, middle, last, only; no doubled or
edge separator) and the side-tab case in `LayoutE2E` cover it. Other disabled items left as they were (Split Above/Below,
Left/Right at the side limit, Keep open off a non-preview tab). Not verified: macOS, the running app, a screenshot.

## 2026-12-01 — First-run guide: agents, default agent, plugins, notifications

A four-step guide over the workbench, offered once on desktop while the host's `onboarding-done` is off (protocol 29, with
`default-agent`), reopened from Help, the window menu and Settings › About ([Panels](src/Tereditor.UI/Panels/SPEC.md#first-run-guide)).
Step 1 writes Claude Code's `mode` and Pi's `presentation`; the default agent leads the Agent pane, starts selected in New workspace
and authors blueprints. Settings › Plugins and the guide share `PluginSwitches`. The checks' harness marks the guide done for fresh
stores (`HostStateStore.FreshOnboardingDone`). Checked: build, format, `--onboarding` (renders), `--shell`, `--agent-pane`,
`--plugins-settings`, `--unified-chrome`, `--about`, `--state`, `--rpc-codec`, `--persisted-json`, `--plugin-crossing`.
Not checked: macOS and Windows (notification permission, System Settings link), a real Claude Code or Pi start after the choice.

## 2026-12-01 — Headscale for the browser page: allow the origin on the server

docs/tailscale.md now tells a Headscale owner to add `Access-Control-Allow-Origin: <page origin>` to `GET /key` only (Caddy
example). Tested with Headscale 0.29.5, Caddy 2.10 and the real browser node (wasm) in Chromium 158 from
`https://commandertvis.github.io` (with COOP/COEP and the Pages service worker): node reached Running and dialed a peer over Headscale's DERP; other origins stay blocked.
Found: the node dials `wss://host/ts2021` on port 443 only; the blocked case shows no error in the app. Not verified: the
full page, public certs, Tailscale's DERP map, nginx, a host-served page origin.

## 2026-12-01 — Download panels hide buttons that cannot act

Agent source panels (Pi, omp, Claude Code and others on `AgentSettingsPage`) and Runtimes rows now hide Download/Update when
the pinned copy is downloaded and Remove download when nothing is downloaded. While an agent download runs, Cancel takes
the place of both and focus moves to it. Runtimes keeps its dimmed "Downloading…" button with Cancel beside it. Focused
check `AgentUiChecks.ManagedButtons` (in `--pi`), `RuntimesUiChecks` updated. Not verified: macOS, the running app.

## 2026-12-01 — omp: Capabilities lists, adds and removes extensions

The omp pane's Capabilities tab lists the plugins (lock file, project overrides, marketplace ids, links) and loose extension files
omp would load, read from files on the host, and names the profile changes act on ([omp](src/Tereditor.Plugins.Omp/SPEC.md)).
Install, uninstall, enable, disable and delete run on the host, one at a time, cancelable and bounded; install, uninstall and delete
confirm first (`AgentConfirm` in [Agent UI](src/Tereditor.Plugins.Agent.UI/SPEC.md)). Wire version 2. Checked on Linux: build, format,
`--omp-extensions` (new gate case), `--conformance`, browser build, the full suite in three lanes (a root-only race in `file-drop-ui`
fixed). Hand trial with the real omp 19.2.1 in an isolated home: folder link, list parity, disable, uninstall keeps the folder.
Not checked: macOS, Windows, a network install, the running app.

## 2026-12-01 — Chat: Markdown in thinking blocks

An opened thinking block now reads as Markdown (bold, italics, code, lists, code blocks, safe links, small headings) in the
quiet muted italic style, for every agent on the shared chat view (Claude Code, Pi, ACP: all send `ChatThinkingItem`). It
reuses the reply's blocks and scanner; streaming closes a dangling marker in the last block, no caret. Copy now returns the
shown text without markers. Check `ThinkingMarkdown` (also renders `chat-thinking-markdown/light|dark.png`). Spec: Chat SPEC.

## 2026-12-01 — claude-chat-e2e hang: checks never block the UI thread on a state write

CI run 46640513751 hung 26 min in claude-chat-e2e after `TEREDITOR_TREE`. Most likely cause, reproduced by holding the
window's `OpenProject` change in the store's gate: the case blocked the dispatcher on `HostStateStore.ChangeAsync(...).GetResult()`,
whose continuation needs that dispatcher. Product callers hop off the dispatcher, so the app is not affected. 42 check sites
now use `StateWrites.Wait`; `state-change-waits` proves the deadlock and scans for the pattern. A gate watchdog fails a
case past 10 min (slow 15, `TEREDITOR_CHECKS_CASE_LIMIT`) with the managed stacks of its processes. Linux: build, format,
full suite in 3 shards (one `workbench` double-click failure under load, passed alone). macOS and Windows dump reading unchecked.

## 2026-12-01 — Rebased onto f5c02330; double clicks and process cleanup proven and fixed

On main f5c02330 the state-wait scan finds no new site (the onboarding checks pump while they wait). The preview-tab
double clicks in `workbench` are stamped (`E2eWorkspace.StampedClick`): a pause of one double-tap time between the presses
reproduced the shard-2 failure. The checks' process cleanup no longer signals the runner's own group: the sentinel read a
dying owner's group as 0 and `kill(-group)` took the runner (`--runner` proves the computation). Product kills were checked
and use held child pids only. Open: `blueprint-ui` hangs after the remote host connection drops under 8 CPU hogs (1 of 3);
`PdfPreviewChecks-Run` not reproduced (2 loaded runs). Linux: build, format, focused modes, full suite 306/306 in 3 shards.

## 2026-12-01 — Forge pane replaces the GitHub pane

One core tool `forge` shows every forge that serves a workspace's remotes (W28 `RepoHostUIRegistration.Forge`, H24
`RepoHostRemotesAsync`); shared screens and host code live in `Tereditor.Plugins.Forge*` and name no forge; GitHub
(wire version 2) joins through them only ([Forge](src/Tereditor.Plugins.Forge/SPEC.md)). Document ids are now
`changes` and `change:N`; GitLab is not built. Checks: build, format, `--forge` (fake forge, mutation-tested),
`--github-browser`, `--github` and the plugin, pane and review modes, then the full suite on the tip. macOS, Metal and
packaging are CI-only.

## 2026-12-01 — Context tabs share one list
Claude Code, Codex, omp and Pi draw offers, heading and file rows with Agent UI `AgentContextList` (Claude's look unchanged);
omp lost its bordered buttons and "Context files" heading; Pi's instruction rows use it. ACP has no file list. Added `--agent-context`.
Checked: build, focused modes, format, browser build, full suite (see report). Not checked: macOS, Metal, packaging.

## 2026-12-01 — Browser says when a Headscale server blocks the page

With a control server set, the browser Tailscale screen runs its own `GET /key` fetch (bounded, cancelable, one request to
the entered server) and, after it failed, says the page could not reach the server, which may need to allow the page's
exact origin (port 443 note, docs link). Default server unchanged. Android not changed and probably as silent (unchecked).
Checks: `tailscale-control.mjs` (headless Chromium, fake servers), `--tailscale`. Not checked: the full page with a real node.

## 2026-12-01 — Memory: cheaper agent sessions, a trim for busy apps, counters for the Mac

The Mac footprint was 612 to 643 MB settled, 2.4 GB peak. Landed: interrupt polling stops throwing (240 exceptions a minute
with two agent tabs, now 0); token usage streams a transcript (first read of 40 MB allocated 201 MB, now 0.8 MB); stored
terminal screens load on attach (40 stored screens kept 40 MB, now 0); one string per chat tool output; the idle trim also runs
after 2 minutes without input while the app is busy, then only after 10 minutes and 64 MB of regrowth; `Tereditor-Memory`
counters in builds with EventSource (scripts/README.md). Headless numbers come from `--memory-workload` on Linux. Not
verified: every macOS and GPU number, the counters' Skia probe and `task_info` read, the trim pause on the Mac's heap. Found
but not changed: each window renders through a full-size offscreen layer (about 21 MB at 2880x1840), Skia's cache limit is
Avalonia's 28 MB default, and every clipped scroll view draws an opacity mask layer.

## 2026-12-01 — ACP sign-in window and the Claude start race check

ACP: a chat's sign-in mark now ends in the same step that makes the chat ready, so a message sent right after Ready (card
sign-in, Try again, Settings) is no longer refused with "Wait for the sign-in to finish" while the default mode is set; a
prompt that waited still goes first, once ([ACP](src/Tereditor.Plugins.Acp/SPEC.md)). `claude-reopen-during-start` let the
usage poller take the park meant for the chat's start, so an unparked start's child counted as a second process; only the
chat's launch parks now. No product double start found. Checks: `--acp`, `--threading-races`, full suite. Not checked: macOS.

## 2026-12-01 — Checks match on any machine

The omp extension fixtures sit under their fake home, since omp stops there and a real `.omp` above a fixture won CI's walk.
The omp UI check clears the omp profile and XDG variables, and every run uses the invariant culture. Checked on Linux: build,
format (whole solution), `--omp-extensions` and `--claude-chat-ui` with a home holding real `.omp`/`.claude` folders and a
Turkish locale, the full suite in three shards on the tip. Not verified: macOS, Windows, CI.

## 2026-12-01 — Agent pane: ACP agents as their own chips

Each enabled ACP agent is now its own chip in the Agent pane (no ACP chip, no second row): Plugin API W5a `Agents`, `AgentOf`,
`SelectAgent` and `AddLabel` replace the sub-agent trio; ACP feeds its in-memory list from every host reply, so chips follow add,
rename and remove at once. A plus button (and the empty state) opens Settings › ACP. Checked on Linux: build, format, `--agent-pane`
(runtime changes, focus incl. late agent, no duplicates, 180/260 px wrap, real ACP registration asks the host nothing but Account's
sign-in check), `--plugin-crossing` (UI table pin updated). Not checked: macOS, Metal, packaging; the real app was not launched.

## 2026-12-01 — omp terminal: the editor selection goes with each prompt

omp terminals tereditor starts load `~/.tereditor/omp/ide/tereditor-ide.mjs` with `--extension`; on `before_agent_start` it reads the
plugin's loopback route keyed to the terminal's token (`TEREDITOR_OMP_IDE_URL`) and adds the workspace's selection, or open file, as a
user message; the tab shows the shared IDE context chip, on only after the extension's hello ([omp](src/Tereditor.Plugins.Omp/SPEC.md#ide-context)).
Codex's editor tracking moved to Agent UI's `EditorContextTracker`; plugin routes may answer 204; omp wire version 3 (on main 947109a2). Checked on Linux:
build, format, `--omp`, opt-in `--omp-real` (pinned omp 19.2.1 on Bun against a fake provider: the selection reached the request),
the TUI by hand (hello at startup, selection in the request), `--codex`, `--terminals`, `--plugins`, full suite in four shards.
Not checked: macOS, Windows (no extension there), Android, other omp versions.

## 2026-12-01 — Project switcher menu is compact and aligned

Every row of the Project menu uses one icon column (the project's initial tile, Project home's icon), the heading starts on the icons' edge,
and the current project is a bold, highlighted radio row; the `pick` class drops Fluent's shared mark column ([UI spec](src/Tereditor.UI/SPEC.md), Location bar).
`MenuIconAudit` now fails any menu with a mark column beside an icon column; none other found. Checked on Linux x64: Release build, `--shell`
(new project-menu case, light and dark renders), format. Not verified: macOS, Android, CI.

## 2026-12-01 — Chat footer: the strip behind the chips has no color

The chat footer's chip row was filled with the terminal canvas color, a dark rectangle on the chat page; it now has no fill, so the chips sit on the page
([chat](src/Tereditor.Plugins.Chat/SPEC.md)). Terminal accessory strips are the terminal's canvas on purpose and unchanged. `--chat-chips` has a
pixel check for both; it failed before the fix. Checked: build, `--chat-chips`, full suite, browser build (see the report). Not checked: macOS and Metal.

## 2026-12-02 — Air Context reads the workspace sign-in answer as expired

"could not be authenticated … no session would issue a token … Run `jbcontext login`" now ends as "Your JetBrains sign-in has
expired. Sign in again" in Settings, the pane and the tool replies, like the other expired sign-ins; no workspace id is shown. A JSON
line on MCP output without `jsonrpc` is read the same way. New fixtures (whole, cut off, MCP) in the `--context` native-command case.
Linux only: build, format, `--context` passed. Not verified: the Settings UI on macOS, the running app, the real CLI's output.

## 2026-12-02 — Air Context signs in from its section

A "Sign in" button under the expired text runs the CLI's login on the host (no shell, bounded, cancelable) and then reads the
status again; a sign-in made in a terminal clears the text within the section's visible poll. Spec: Air Context, "Sign in from the
section". Linux only: build, format, `--context` and `--context-ui` passed; the full suite result is in the report. Not verified:
the real CLI's login output (it may need a browser), macOS, the running app.

## 2026-12-02 — Language panel: one short line when services are off

With language services off the Language servers section shows "Language services are off." and a Turn on link (host setting `lsp-enabled`); no-plugins drops the limits note; host replies lose the `state:` prefix. Checked: build, `--lsp-narrow`, light/dark narrow renders (`--lsp-render`). Not checked: macOS, Android.

## 2026-12-01 — Setup guide: Chat and Terminal are equal cards

Step 1 no longer marks Chat "Recommended" (badge, label and check wording gone); the selected card follows Claude Code's
`mode`, then Pi's `presentation`, else Chat ([Panels](src/Tereditor.UI/Panels/SPEC.md)). Checked on Linux: Release build,
format (whole solution), `--onboarding`, `--shell`, `--lanes 3` full suite (308 cases passed), browser build. Not verified:
macOS, Windows, CI, the running app. Not changed (listed in the report): Settings' "Automatic (recommended)" and the
CLI's "Default (recommended)" model label.

## 2026-12-02 — Setup guide: Terminal by default, unchanged Continue writes nothing

Step 1 starts on what Claude Code does now: its stored `mode`, else its default, terminal; Pi's presentation counts only when
Pi is the default agent ([Panels](src/Tereditor.UI/Panels/SPEC.md)). Checks: `--onboarding` and `--shell` pass; browser build
passes. The full suite on this tip ran once: 286 cases passed, `blueprint-ui` failed (remote Blueprint open, "Unknown
workspace", while remote watches hit deadlines under three lanes). Not reproduced in four focused runs; cause not found.

## 2026-12-01 — Start Blueprint in a project without Git

The empty Default workspace of a folder known not to be a repository shows the project actions (Draft a blueprint)
as cards under Open file, drops the empty `on` line and says only that files and terminals run in the folder.
Project Home's Work in project folder card drops "changes" there too. A plain folder's rail row opens its Default
workspace, never Project Home, which is why the card had to be there. Blueprint itself needs no Git. Checked:
`--blueprint-no-git`, the full suite and the browser build. Not checked: macOS, Metal.

## 2026-12-02 — Restored document tabs no longer stay on "Loading document…"

A tab's restore read could finish inside the render that started it, and that render then returned its loading text over the document; a read made
stale by a switch back into the workspace was dropped with nobody to start another. The read now starts a hop after the render, a stale one renders
again after the mount, and a new host connection renders loading tabs again ([UI spec](src/Tereditor.UI/SPEC.md), Startup). The held `project-open` and
Blueprint's RPC-canceled failure were not reproduced as product races. Checked on Linux: build, `--pdf-preview` (three forced cases, red before the fix).
Not checked: macOS, Windows, Android, CI.

## 2026-12-02 — Avalonia 12.2.1 from nuget.org

Avalonia is 12.2.1 from nuget.org; the nightly feed and its mapping are gone. 12.2.1 carries #23047 (#23038), #22973 and
#22968 as the same patches as main, so no workaround came back; it adds six fixes the nightly lacked (#23054, #23002 and
others). The locks move only the 13 locked Avalonia ids. Checked on Linux: build, format, `--drawn-trees`,
`--font-fallback`, full suite (three shards), `scripts/mise run browser build`. Not verified: Android (its task accepts the
SDK license), macOS, Metal, Windows, CI.

## 2026-12-02 — Host threading leftovers: spawn, undo expiry, double close

Shell spawn and folder checks no longer run under the terminal lock (the recording save at dispose neither); a tab restored as its
undo time ends starts its shell after the expiry's close report, so its record and title are not dropped; a revived tab closed while
its offer is published is reported closed once. Gate cases `spawn-under-terminal-lock`, `undo-expiry-forgets-restored-tab`,
`revived-tab-closed-reports-once`, each proven on the old code first ([terminals](src/Tereditor.Host.Core/Terminals.SPEC.md)). A start waits for
the old session's report and kill, whatever ended it. Checked on Linux x64 only.

## 2026-12-02 — Weekly flaky workflow ends and reports

The weekly run was canceled at its 300 minute limit with no results: it runs every case (no lane), 5 runs of a shard did not fit. It now does 3 runs per shard,
bounds each run at 100 minutes with `timeout`, starts no run past a 270 minute budget, and the compare job reads whatever finished and states runs completed
per shard; a shard with no file for a run is "Not run", a case missing from a file that exists is a difference ([results](docs/develop/agent-reference.md), `scripts/flaky-compare.cs`).
Checked on Linux: actionlint 1.7.7, build, format, `--results-selftest` (new partial-results cases), the full suite in three shards. Not verified: a real CI run;
the CI run history was not readable (no GitHub access in the session), so shard times come from the brief.

## 2026-12-02 — Memory: switchable GPU and cache levers

Four `TEREDITOR_MEMORY_*` switches, all off by default: Skia GPU budget, Skia CPU cache, idle GPU purge (with the idle
trim, on the render thread) and curtain overlays instead of opacity masks over solid backgrounds. New counters count
masks, overlays and purges; `scripts/mise run memory-footprint` runs the instrumented build per switch set and prints one
table. `--memory-switches` (gate case) proves overlays draw the mask's pixels; `--memory-workload` now prices chat tool
payloads (8.2 MB per 300-call tab, under the 10 MB bar, not built). Nothing on macOS, Metal or the script's run path was
checked here; the memo (`performance/memory-budget.md`) lists measured versus estimated savings.

## 2026-12-02 — Pi and omp: one pane, Pi's package changes ask first

Pi's packages moved to its Capabilities tab, built like omp's from shared Agent.UI parts (`AgentCapabilities`, `AgentInstallForm`); Install… and
Remove… ask with `AgentConfirm` and run through omp's runner, now `AgentChanges` in Agent.Host (one at a time, Cancel, time bound, tree kill;
Pi wire version 4). Pi's start button has the shared `AgentLaunchMenu` (Continue `pi -c`, Resume `pi -r`); omp's menu is another job's and can
reuse it. Account and settings wording now match; omp's pane reads the host off the UI thread. Differences kept: Agent UI spec, "Pi and omp".
Also fixed a race in Blueprint's remote recovery check (it called the host before the host's state listed the project).
Checked on Linux: build, format, `--agent-consistency` (new), `--pi`, `--omp`, `--omp-extensions`, `--blueprint`, full suite in three shards, browser build.
Not checked: macOS, Windows, Android, a real Pi install; Pi IDE selection not built (what it takes is in the Agent UI spec).

## 2026-12-02 — Setup guide: short plugin lines, pinned jump buttons, download wording, readable check

Step 3 rows show the manifest description (wrapped); 20 manifests got a line of at most 60 characters (Settings › Plugins shows the same). The jump
buttons sit above the scrolling list and mark the section in view. Step 2 says "Not on PATH, but we can download it for you" for Pi and omp only,
through the new manifest flag `ManagedDownload` (roster and wire member 19, codec and golden regenerated). The picked card's mark uses the primary
fill, so the check reads at 3:1 or more. Checked on Linux: build, format, `--onboarding` (renders), `--plugins-settings`, `--plugin-json`, `--rpc-codec`,
`--plugin-crossing`, `--agent-consistency`, full suite in three shards, browser build. Settings list helper `Card` now waits up to 40 layout passes (the builtin roster needed 18). Not checked: macOS, Windows, Android, a real download.

## 2026-12-01 — omp launcher right-click menu with Resume

Right-clicking the omp start action offers "Continue the last session" (`-c`) and "Resume a session" (bare `-r`, omp's own picker); both start in omp's own session store, not a fresh per-launch folder. Verified in omp 19.2.1 source. Headless check and menu renders in `--omp-ui`; full suite and browser build recorded in the job report.

## 2026-12-02 — Settings rows: hand-written titles only

The key-to-title generator (`SettingWords.Title`) is gone. Claude Code's and Codex's rows have a title only from a hand-written
table (e.g. "Phone notifications from Claude" for `agentPushNotifEnabled`); a key with none is its own heading in the code font
and no line repeats it; Pi shows keys only. `--setting-words` fails on a title that restates its key and prints the counts.
Codex titles exist only for keys the public reference describes (verbatim text read from learn.chatgpt.com; the middle of that
page was not readable verbatim, so those keys show only the key); `autoDreamEnabled` has no local description and shows only
its key. Checked: build, format, `--setting-words`, `--claude-code`, `--codex`, `--pi`, merge lane in shards.

## 2026-12-02 — Claude Code hook `if` conditions

The plugin's Bash code-intelligence hook (PreToolUse) now has one handler per tool it advises on (`rg`, `grep`, `egrep`,
`git grep`, `sed`), each with an `if` rule, so other Bash calls start no process. Other hooks kept: they need every event.
`--claude-code` asserts the rules and that `if` sits only on tool events. Not run: the real CLI (no API offline), Windows/macOS.

## 2026-12-02 — Changed in a plain folder: inset message, no Git toolbar
- A folder that is not a Git repository shows “This folder is not a Git repository.” in Files › Changed and the Changes review
  tab: inset 12 px, wrapping, top-aligned (`Ui.Note`); the Git-only toolbar is hidden there.
- Checks: `--case plain-folder-panes` (new; inset, narrow wrap, hidden controls, light and dark renders), `files-modes-ui`,
  `review-toolbar`, `ci-coverage`; format verify. Before/after renders in the job artifact.
- Full suite, three lanes: one failure, `ChangesBranchSwitchChecks` (a 30 s wait under load, line 78). It passes alone and
  three times concurrently; its cause is not found. Not changed by this task (the change is a plain-folder toolbar only).
- Not checked: macOS and Windows rendering.

## 2026-12-02 — Blueprint: a large idea fits, scrolls and reaches the agent as a file

An idea over 1,500 characters is written exactly as typed to `BLUEPRINT-IDEA.md` (never over another file: `-2`, `-3`) by the host and the agent
gets a short prompt naming it; the limit is 200,000 characters with a plain message in the dialog and the host. The start field scrolls past
240 px; the pane header's idea (it grew with the text and pushed the pane off the window) is a plain-text scroll box of at most 160 px.
`BlueprintLargeIdeaChecks` (in `--blueprint`) covers it with PNGs; build, format, `--blueprint`, full suite and browser build were run (see the job report).
Not verified: real Claude Code or Codex reading the file; macOS rendering; a real window (headless layout timings only).

## 2026-12-02 — Blueprint: choice controls start at the card edge
Multi-choice option rows sat in grid column 1 beside the Auto label column, so they started at about 40% of the card. They now span the card under the label; only the single-choice dropdown shares a row with its label (from 320 px). Check boxes stretch and align to the first line of the title. New `OptionLayout` step in `--blueprint` checks the row edge, text width and spacing at 240 and 700 px (`TEREDITOR_BLUEPRINT_SHOTS=<dir>` writes PNGs). Unchecked: macOS rendering.

## 2026-12-03 — Changes: the last comparison pick wins when picks race
- Likely cause of the unexplained `ChangesBranchSwitchChecks` line-78 timeout (that run kept no end state): each pick sent its
  review target on its own pool task, so the host could apply a superseded pick last, and the window followed that broadcast.
- Fix (`HostSync.cs`): picks reach the host one at a time, a superseded pick is dropped, and a snapshot older than the window's
  own pick does not re-point Changes. A gated state service forces both orders; both fail on the old code, pass now.
- Stall: product path, one dispatcher stretch: list and file-mark rebuild (32 to 53 ms), the new list's layout, a gen-2 GC
  (up to 17 ms); the rest of the 90 to 200 ms is not attributed. Line 72 failed once at 372 ms in three concurrent runs; six
  instrumented concurrent runs stayed under 160 ms. Cause open.
- `workbench` failed once in a full run (inactive preview double click, `UiChecks.cs`); six loaded runs passed. Its message now
  names the selected tab. Cause open.
- `codex-host` failed once in the final full run ("Invalid Codex app-server response" on the first initialize); six loaded
  runs passed. Cause open.
- Checked: build, format, `--changes`, `--changes-menu`, `--changes-branch-switch`, full gate `--lanes 3`. Not: Git fixtures
  (no `TEREDITOR_TEST_GIT_SOURCE`), Browser, Android, macOS, Windows.

## 2026-12-03 — Memory: a long-day soak and four leaks

`--memory-soak` replays a workbench day headlessly and prints the heap per phase and an idle minute; `--memory-leaks`
(gate case `memory-leaks`) holds the fixes to counts. Fixed: closed dialog cards keep their window, rebuilt tab groups keep
old tab strips, environment chips keep closed chats, the Claude Code host keeps closed chats' items. Heap after 30 soak
rounds 299 to 91 MB ([memory budget](performance/memory-budget.md), Long-day soak). A standing `OSC 9;4;3` bar now rests
after 30 s: bouncing, it cost 36 to 42 % of a core headless; the leading, unconfirmed candidate for the Mac's 87 % idle CPU.
Checked on Linux: build, format, focused modes, full suite. Not verified: macOS, Metal, the running app.

## 2026-12-03 — Changes review: file list can be a tree

The review outline has a List | Tree switch. The tree is the Files pane's Changed tree, now shared code (`ChangeTreeNodes`);
folders show total +/− and collapse, indent stops at four levels. The choice is the profile setting `ChangesOutlineTree`
(the Files pane's own choice is per window and unsaved, so it is not shared). Checked: build, `--review-toolbar` (new
`OutlineTree` check, light and dark renders), format verify, full suite in three shards (shard 2 failed three unrelated
cases under three concurrent shards and passed alone; cause not found). Not checked: macOS, Windows, a real pointer click
on a folder row in the review (headless popup layer ate it; the folder's click event is raised instead).

## 2026-12-03 — Forge pane icon: cloud, not pull request

The Forge pane's core tool icon is now `cloud` (`LayoutSession.CoreTools`), so it no longer looks like Git Graph's branch icon. The
"Changes" button inside the pane keeps the pull-request glyph. Specs in `Tereditor.Plugins.Forge` and `Tereditor.UI/Plugins` say cloud.
Checked: Release build, format verify, rail and icon modes (see the final report). Not checked: the app window itself (no launch here); the
PNG at `.cc-cloud-job` is a glyph render, not a screenshot of the app.

## 2026-12-03 — README agents: Pi, omp and ACP

README Agents list now names Claude Code (chat over stream-json), Codex (terminal only), Pi, omp and ACP, plus Model providers, each checked against the plugin specs and manifests. Docs only: `git diff --check` and link anchors checked; no build or checks run. Not updated: `docs/agents.md` and `docs/plugins.md` still say "very early" for omp and lack Pi and ACP rows in plugins.md.

## 2026-12-03 — User docs without internal details

README and the user pages under `docs/` lost class, tool, setting-key, protocol and build details. The removed facts that matter to contributors are in "Details moved from the user docs" in `docs/develop/agent-reference.md`. Architecture and developer docs were not edited otherwise. Docs only: links, anchors and whitespace checked, no build.

## 2026-12-03 — Diffs: inline when split halves are too narrow
Split diffs (diff tabs, Markdown Source, the changes review) draw inline when each half would show under 60 visible code
columns and return at 72; the Split choice stays, dims and says why. Place kept: top file line, review hunk host. Checks run on
Linux: build, format, `--diff-width`, `--review-presentation`, `--review-toolbar`, `--diff-virtualization`; full suite in 3 shards (one
failure, a 900 px window in DiffVirtualizationChecks, widened and rerun alone). macOS and CI not verified.

## 2026-12-03 — macOS app menu: the system gear on Settings…
- Settings… now gets AppKit's own `gearshape` symbol image (template, sized by the menu) on the native item through the
  Objective-C runtime (`MacAppMenu`), on macOS 26+ (16.0 counts too, an unverified assumption for older-SDK binaries); none before 26; 27 unverified. The
  earlier attempts (drawn gear, then `SystemSymbol.Render` to PNG) went through `NativeMenuItem.Icon`, which Avalonia.Native
  makes a non-template bitmap forced to menu font × 4/3 high: heavier and dark on the highlight. No Avalonia patch needed.
- Checks: `--about`, `--case ci-coverage`, format, the merge lane in three shards (304 passed, 0 failed).
- Not run here: `--mac-app-menu` (new, macOS CI job on macos-15, so it proves the 26 path on a synthetic native menu, not
  the real exported menu bar, and nothing on a Tahoe runner). About, Hide and Quit get no image; what Tahoe shows there natively was not determined.
