# Continuation log

Recent task outcomes that a later session may need to continue: what landed, what was checked, and what was not.
Durable facts belong in the owning module `SPEC.md` files and open work is in [STATUS.md](STATUS.md); this file is not
a second contract and code is the source of truth.

Rules for adding to it: one short entry per landed task (heading `## YYYY-MM-DD — topic`, at most about ten lines:
what changed, checks run, what was not verified). Keep roughly the last twenty entries; when adding one, delete the
oldest, and delete any entry whose facts have moved into a spec or STATUS.md or that a later entry supersedes. No
build logs, step-by-step progress or rebase notes.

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

## 2026-12-03 — Memory: a long-day soak and four leaks

`--memory-soak` replays a workbench day and prints heap by phase; `--memory-leaks` holds fixes to counts. Fixed retained dialogs, tab strips, environment chips, and closed chat items. Heap after 30 rounds: 299 to 91 MB ([memory budget](performance/memory-budget.md)). Checked on Linux: build, format, focused modes, full suite. Not verified: macOS, Metal, the running app.

## 2026-12-03 — macOS app menu: the system gear on Settings…

- Settings… now gets AppKit's `gearshape` symbol image on native macOS menu items; none before 26.
- Checks: `--about`, `--case ci-coverage`, format, merge lane in three shards (304 passed, 0 failed).
- Not run here: `--mac-app-menu`; it proves a synthetic native menu, not the real exported menu bar.

## 2026-12-05 — Android APK on Pixel 8

Fixed the Android build's unresolved `TreeViewItem.Tag` cref by referencing inherited `Control.Tag`; built and installed the Release APK on Pixel 8. Hardened Blueprint, counter, runner, Git-isolation and diff-width checks after failures. Focused modes and whole-solution format passed. Full local suite still times out waiting for `DiffNewText` in `EditorWorkbenchChecks.LargeDiff` (also reproduced in its focused mode); follow-up CI is not yet verified.

## 2026-12-03 — Blueprint: Cmd/Ctrl+F opens find
The Blueprint pane had no find bar. It now hosts the shared `FindBar` over its document; option and control text is selectable
(no pointer input) so matches are marked. `FindBar` also steps with Mod+G / Mod+Shift+G, and Edit > Find reaches it from a
focused text field. Check: `--blueprint-ui` (find section, light and dark PNGs under the check root). Not verified: macOS native menu.

## 2026-12-03 — Claude Code: code mode remembered per session
- Settings switch, launcher menu item, `TerminalAgentRecord.CodeMode` and `ChatRecord.CodeMode`; revive, continue, resume and chat resume set the variable to 1 or 0 from the session's own file or record, never the setting. Facts in the Claude Code SPEC.
- Checks: see the commit report. Not run: a live code mode session, macOS, Windows.

## 2026-12-07 — ACP detail: the version once

A registry agent's detail page no longer repeats its version: the Version line is dropped where the source line names it (npm or PyPI spec), kept for a download with no versioned source, and an update reads "Installed X. Version Y is available." The Agent pane's Context tab follows the same rule. Checked: Release build, `--acp` (detail page renders light and dark, four fixtures), format. Not checked: full suite, macOS, the Pi and omp settings pages (their version lines sit beside managed-download notes, not a Source line).

## 2026-12-07 — Forge Actions: filter row no longer overlaps

- The runs table header (count, auto-refresh, filters) is one wrapping row; the sidebar hides below 560 px. Issues, pull requests and generic views already wrap their chips.
- Checks: `--github-browser` (new width sweep, 1280 to 320 px, both themes, renders), format, full suite.
- Not verified: macOS, Metal and packaging (CI only). Run rows at very narrow widths are still cramped.

## 2026-12-07 — Agent pane: ACP Capabilities lists tereditor's tools

- ACP sessions already got tereditor's MCP server (HTTP, or the stdio bridge) in `session/new` and `session/load`; the tab was only empty. It now shows the support line and the tools grouped by plugin, read from the server's own `tools/list` (tools carry `_meta["tereditor/source"]`); an agent that cannot take MCP gets one plain note.
- The Capabilities tabs of Claude Code, Codex, Pi and omp list no tereditor tools (Claude Code's Context tab lists its measured MCP tools; Pi's Context has one read-only `tereditor` row). Left as is: each would need its own list request; `AgentToolsSection` is ready for them. The stdio bridge only runs where the host process is the desktop executable (`Tereditor.UI` handles `--acp-mcp-bridge`).
- Checks: build, format, `--acp`, `--agent-pane`, full gate in three shards. Not run: macOS, Metal, packaging.

## 2026-12-07 — Rail rows drag their path into shells, agents and chats
- Workspace and project rows drag (mouse, past about 6 px; click unchanged) with `WorkspacePathFormat`; plain shells (new, also for Files pane entries), agent terminals (`FileDrop.InsertPath`) and chat composers (caret text, outlined) take the quoted host path, never Enter. `ITerminalBackend.Paste` brackets in Skia only.
- Checks: `--path-drop` (new, rail drag, exact strings, invalid targets, light and dark renders), `--file-drop` updated. Not run: macOS, Windows, a live shell's bracketed paste, Android, browser drags.

## 2026-12-03 — Claude Code agent teams: teammates as terminals
- Settings › Claude Code › Agent teams (off, in the lead, as terminals) and a "With agent teams" launcher item. Teammates as
  terminals answers Claude Code's `tmux -L claude-swarm-*` calls through a shim on the launch line's `PATH` and the plugin's
  `tmux/<token>` route; `TMUX` stays unset (`--teammate-mode tmux`). Trace, commands and fragile points: Claude Code SPEC, Agent teams.
- Teammates are a companion of the lead; companions with several items share one selector header (Plugins UI SPEC, W6).
- Checks run on Linux: build, format, `--agent-teams` (replay, real tmux 3.4 oracle, shim end to end, drift against CLI
  2.1.335, workbench companion and renders), `--claude-code`. Not run: macOS, Metal, Windows (in-process only), a real team in the app.
