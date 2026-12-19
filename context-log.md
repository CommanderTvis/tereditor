# Continuation log

Recent task outcomes that a later session may need to continue: what landed, what was checked, and what was not.
Durable facts belong in the owning module `SPEC.md` files and open work is in [STATUS.md](STATUS.md); this file is not
a second contract and code is the source of truth.

Rules for adding to it: one short entry per landed task (heading `## YYYY-MM-DD — topic`, at most about ten lines:
what changed, checks run, what was not verified). Keep roughly the last twenty entries; when adding one, delete the
oldest, and delete any entry whose facts have moved into a spec or STATUS.md or that a later entry supersedes. No
build logs, step-by-step progress or rebase notes.

## 2026-12-19 — Large files open fast

A 1.6 MB HTML file opens with the text first; highlighting runs later in the background with a per-line budget and skips very long lines. Gate check with a time ceiling. Cloud only; not timed on a real Mac.

## 2026-12-19 — Syntax detection and wrapped links

Files without a grammar get one by extension (.canvas JSON, .base YAML and more), then by content sniffing, with a status bar override. Terminal links that wrap across rows are one link and open; a host file link on a remote client opens through the host, and a missing file says so. Cloud only; none seen live.

## 2026-12-19 — CI repaired, shortcuts

Seven red checks fixed at the root (merge left a duplicate gate case, setup guide crossed a boundary, profile test data lacked the Settings size fields, a spacing value, nav row layout check, stress check waits for the animation). Cmd/Ctrl+N opens an untitled tab, Cmd/Ctrl+W closes a tab, a Keyboard shortcuts view lists them. Cloud only; syntax auto-detection is waiting for a rebase on main.

## 2026-12-18 — Tester fixes batch

Images draw in the viewer and image diffs read as cards; Git Graph rows start at the top with a commit hover card; Model providers and Settings scroll and size fixed (dialog uses most of the window, nav shows parents); tunnel settings follow the Tailscale plugin; Memory guard is off by default with a limit per terminal; tools are found on the login-shell PATH on macOS (Settings › Host shows it). The plugin-shared-frames check awaits the failure. Checked in the cloud only; none seen live.

## 2026-12-18 — Developer Mode and isolated plugins

Developer Mode runs external plugins from user folders, each in its own process (host half and Skia UI half, frames through shared memory). Settings › Plugins has the switch, folders, Retry, Restart, Log and Reload. Sample plugin, SDK props and docs in docs/plugins.md. Checked on Linux only (--developer-mode, --plugin-shared-frames); not on macOS, Windows or NativeAOT. Marketplace is a non-goal.

## 2026-12-18 — Remove for MCP servers

The MCP row menu has Remove… for servers the user owns (user, project and local scopes); plugin, connector and managed servers cannot be removed and say why. Checked in the cloud only.

## 2026-12-18 — Pi queue, chat outline, Windows layout

Pi chat drops queued rows Pi already took; the stray cyan outline over transcript rows is fixed; Windows uses the macOS window layout. Checked in the cloud only; none seen live.

## 2026-12-17 — Sixteen cloud commits landed

Chat: composer footer, stop buttons glued to task chips, agent-team rows, Code Mode (REPL and Poll) rendering. Changes: no flicker on view switches, resizable file tree. Agents: compact add actions, segmented switches keep one choice, "Measured" line gone. Download Pi fetches Bun first; Windows Pi config path fixed; onboarding window draggable. Checked in the cloud only; none seen live.

## 2026-12-14 — Junie icon is colored

Registry icons are monochrome; `AcpBrandIcons` gives Junie an approximated green (#21D789) in Colored mode. `--acp` covers it. Not verified: rendering; the official brand color.

## 2026-12-14 — Freehand agent

New builtin plugin Freehand (early support, off by default, needs ACP): terminal launcher, ACP chat, tereditor MCP tools and instructions, agent page, model source, managed `freehand-ai` 0.1.5 through uv after a click. It uses its own home under `~/.tereditor/freehand`. A provider key stays in Freehand's process environment. Checked in the cloud: `--freehand` and related modes, real freehand-ai against a fake endpoint. Not verified: full suite on the final commit, its terminal UI, the C# install against real uv, macOS, NativeAOT, Android, Browser.

## 2026-12-13 — Two racy or width-dependent checks fixed

The Air Context sign-out check waited for a text that lasts one 100 ms poll; `pane-retarget` compared width-cut path text. Both now assert stable values. Not verified: the miss was not reproduced by injected ordering; CI is the full-suite answer.

## 2026-12-13 — Chat chips wrap one by one, one hover look for tool calls

Composer chips flow beside the "+" and wrap under it (`--chat-composer-narrow`). Tool call rows have one hover background and keep chevron and dot at full strength. Not verified: macOS rendering; the hover job had not finished its full suite when landed, so CI is the answer.

## 2026-12-12 — Every agent lists the full tereditor tools

Claude Code, Codex, Pi, omp and ACP (with child plugins) read the tool list through one host call, `AgentToolsContract.Tools`, served by `AgentToolsReader` (Agent.Host); the shared `TereditorToolsView` loads it when the tab is shown and drops stale workspace answers. Agents that are Off or Unavailable list nothing. Wire versions: Claude 6, Codex 7, Pi 5, omp 5. `--agent-consistency` covers the view and both panes. Not verified: the `agent-teams` gate case fails here because the container's `claude` CLI has no TmuxBackend module (environment, not this change); macOS, Android and Browser builds.

## 2026-12-12 — Find in AI chat, tools popup, path-control checks

Mod+F finds across every agent chat, from the data rather than the rows on screen (`--chat-find`, gated). The tereditor-tools row is now a count button with a popup. Checks broken by the path control read its full text now. Not verified: macOS rendering of the popup and find bar; Android and Browser builds; the full suite on the combined tip (CI is the first run).

## 2026-12-11 — Composer chips wrap; file links with a line reach JSON

The chat footer lays out through `ChatFooterPanel`: chips drop under the "+" in narrow panes instead of clipping (`--chat-composer-narrow`). A chat link `file.json:760` now opens the code view at that line (the JSON tree dropped the reveal), and the column is kept. Not verified: macOS rendering; the job saw `--terminal-links` fail on Linux in a Skia terminal case (`file link on wrapped continuation`) and did not tell if it was already failing, so CI is the first answer.

## 2026-12-09 — ACP/Pi chat rename, Changes hash check, one tereditor-tools row

Renaming an ACP chat (every ACP child agent) and a Pi chat now has a handler; `--chat-commands` fails when a command the chat view sends has none. Every agent page shows tereditor's own tools through one shared row (`--agent-consistency`). The Changes commit-hash click could not be reproduced: only a regression check landed, the suspects are a stuck git-loading state and a slow commit read. Not verified live: Pi's `set_session_name` against a real Pi; the macOS native popup.

## 2026-12-09 — Forge: Gitea and Forgejo over tea

New builtin plugin Gitea shows Gitea and Forgejo repositories in the Forge pane through `tea` (only hosts with a tea login; issues, pull requests with writes and merge, runs on Gitea, releases, labels, notifications). The Forge contract gained forge-neutral extension points. Also a watchdog fix for a stale runtime socket. The job's AGENTS.md line about forges was not merged. Checked in the cloud: build, format, focused modes, full suite but agent-teams (this VM's Claude CLI differs); live tests against Gitea 28.4 and Forgejo 11.0.7. Not verified: macOS, packaging, NativeAOT, Android, Browser, a real https server.

## 2026-12-09 — Memory: hidden terminals, counters, idle GPU purge

Hidden and never-shown terminals keep no GPU memory (macOS swap-chain guard); the 1 MB resume ring starts at 16 KB; Skia frees unused GPU textures after 30 s idle (default, `TEREDITOR_MEMORY_GPU_PURGE_SECONDS=off` turns it off). Instrumented counters now cover Ghostty atlases, buffers and swap chains and Skia textures by size (NaN until the first probe). Estimated savings only; the 164 MB of 4 MB private Metal regions in the 2026-12-08 Mac reading is still unattributed. Not verified: the Zig patch and Metal (no Ghostty build in the cloud); a StartupChecks tab-missing failure (line 79) was seen once with cause open.

## 2026-12-08 — Antigravity child plugin; ACP failure details; closed-window leak

Antigravity gets tereditor's instructions, Context, Capabilities, Settings and Account tabs and notifications (ACP child plugin, `Children.SPEC.md`). A closed window no longer stays in memory (`--window-release`). Merged on this Mac without a build: CI is the first check of the Antigravity port on this main.

## 2026-12-08 — Diffs: language navigation and hover

Source diffs (diff tabs, Changes review, proposed changes; inline and side by side) offer Go to Declaration, Type
Declaration, Implementation and Find Usages (menu, chords, macOS menu bar), Command-click and hover. Rows map to the
current file (the window's editor buffer, else disk) through the modified side; removed, changed or out-of-date lines
say why and send nothing. Opening a diff asks nothing. The editor gained Command-click and hover too; its results
chooser is now the shared `LanguageResultsPopup`. Back returns to the diff. Checked on Linux: build, format,
`--diff-lsp`, `--lsp-ui` and other focused modes, Browser build, full suite (`agent-teams` fails on this image's Claude Code
CLI, unrelated). Not checked: macOS menu bar, Android, real language servers, `--live-diffs` (needs a Git source).

## 2026-12-08 — ACP: tools popup and the user's MCP servers

ACP Capabilities shows tereditor's tools as one counted line that opens a popup (only ACP listed them inline; Claude Code, Codex, Pi and omp list none). The user can add, edit, disable and remove MCP servers for one ACP agent or all of them; they are kept in plugin state under ~/.tereditor (removed with their agent) and passed in `session/new`/`session/load` (stdio always, HTTP/SSE only when declared), taking effect for chats started or reopened afterward. The form is shared with Claude Code's Add an MCP server dialog (`AgentMcpForm`). Checked on Linux: build, `--acp`, `--agent-pane`, format, full suite. Not checked: macOS, a real ACP agent connecting to a user's server.

## 2026-12-08 — Fixes from the spec refresh

`--specs`, `--changes` and `--files` were each matched twice in Program.cs; merged, and `ci-coverage` now fails on a mode matched
twice. The newly running cases showed two worktree probes asking the Default checkout's host (fixed in the checks). Replay now covers
branch actions, exclude, file imports and prompt images (`--reconnect` compares both lists). sdkman JDKs sort by version. Spec tool
indexes leave with their workspace. Linux trash awaits `gio` off the caller's thread. The lifecycle stream no longer captures the
caller's context. Removed: Pi's `-r` option, host `SpecAuthoring`, the old built-in Specs panel, `FileMessageBytes`. Checked on
Linux: build, format, focused modes (Git fixtures on), full serial suite: `markdown-link-diffs` hung after 302 cases in
theme apply (passes alone); base 81269682 hangs earlier on the same prefix (`design-roles`, same stack), so theme applies slow down
in one long serial run. `agent-teams` fails on this image's Claude Code 2.1.339. Not checked: macOS, Windows, CI.

## 2026-12-08 — Chat: Copy Whole Conversation

Right-click in any chat copies the whole conversation as Markdown, images as "[image]". Checked on Linux: build, format, `--chat-copy`. Not checked: `--claude-chat-ui`, full suite, macOS.

## 2026-12-08 — Chat: queue, stop line, A2UI presses, monospaced commands

A queued message shows only above the composer. ACP Stop shows only "Interrupted". An A2UI press goes at once (steers Claude Code and Pi; stops the ACP turn). Long commands are monospaced and bounded. Checked on Linux: focused chat modes. Not checked: macOS, real CLIs, a real Antigravity cancel.

## 2026-12-08 — Tabs: titles stay on one line

Chat header titles, past-conversation titles, terminal titles and every dock tab title collapse whitespace and line breaks
(`ChatTitles.OneLine`, `TabNames.OneLine`, `HostStateStore.SetTerminalTitle`, `LayoutSession.ToolTitle`); the tab label is
single-line with an ellipsis. Checked: Release build, format, `--conformance` (tab-names). Not checked: the Avalonia UI run, macOS rendering.

## 2026-12-08 — Specs: refreshed against the code

All tracked specs, STATUS.md, ARCHITECTURE.md, the architecture group nodes and the check-mode table in
`docs/develop/agent-reference.md` were read against the code (some only in part) and corrected: wrong names, defaults
and modes fixed, built "Not built" items described, change-log prose cut, duplication replaced by links. The mode
table now lists every mode `Program.cs` accepts. No repo check validates the real spec graph or links; a throwaway script found no missing
targets, rings or broken relative links. Checks: build, `--specs`, `--conformance` (neither reads the repo's own specs).
Not checked: `docs/develop/headless-design.md`; the A2UI specs were left to the A2UI job.

## 2026-12-08 — Agent UI: tables, compact tabs, source view, selection to agents

Text shows GFM tables in the Markdown preview's style (`MarkdownTables`); Tabs headers are 12 px in one scrolling row; the pane has
Preview and Source buttons (`Ui.ModeButton`); text selected in the surface reaches agents as a selection of a host file (`transcript`).
Checked on Linux: `--a2ui-render`, `--a2ui-plugin`, `--markdown-table-zoom`, `--markdown-chunks`. Not checked: macOS, Android and
Browser builds, a real Claude Code session (the IDE bridge is covered by its own check); chats show no source toggle or selection.

## 2026-12-07 — Pi and omp: Resume a session… from the start button

Both buttons now list the workspace's earlier sessions (shared `ChatSessionPicker`, the Past conversations list) and open the chosen one: Pi in a chat or as `pi --session <file>`, omp as `-r <file>` (in its per-launch folder when it came from one). A session already open focuses its tab; omp sessions in omp's own store are not detected as open. Host reads are bounded and cancelable (`AgentSessionScan`). Codex already has Continue and Resume (its own picker, no ellipsis). Checks: `--agent-resume`, `--omp`, `--pi`, `--agent-consistency`. Not run: a real Pi or omp turn (no model key), macOS, Android, Browser.

## 2026-12-07 — A2UI: right-click a link to copy it

A2UI buttons that call `openUrl` offer "Copy link" and "Open link" on right click (the shared surface view, so pane and chats). Open link uses the same confirm bar as a click. `--a2ui-render` checks the menu in light and dark. Chat replies, Markdown preview and Visualize already had Copy link (`--markdown-copy-link`, `--claude-chat-ui`); only Chat's menu says "Copy link" without "Open link". Not verified: macOS, the running app, a real popup.
