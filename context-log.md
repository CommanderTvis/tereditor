# Continuation log

Recent task outcomes that a later session may need to continue: what landed, what was checked, and what was not.
Durable facts belong in the owning module `SPEC.md` files and open work is in [STATUS.md](STATUS.md); this file is not
a second contract and code is the source of truth.

Rules for adding to it: one short entry per landed task (heading `## YYYY-MM-DD — topic`, at most about ten lines:
what changed, checks run, what was not verified). Keep roughly the last twenty entries; when adding one, delete the
oldest, and delete any entry whose facts have moved into a spec or STATUS.md or that a later entry supersedes. No
build logs, step-by-step progress or rebase notes.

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

## 2026-12-07 — A2UI 1.0 client: Agent UI plugin and inline chat

New engine `Tereditor.A2ui` (all 18 basic-catalog components, 14 functions, checks, actions, 1.0 only), native
renderer `Tereditor.A2ui.Avalonia` that patches in place, and the builtin Agent UI plugin (`a2ui`, `a2ui_read`,
companion pane, web-media setting). A2UI in chat replies and tool results draws inline (ACP, MCP, Claude Code, Pi)
through a renderer the plugin registers; with the plugin off, chats show the payload as plain text.
Checks: `--a2ui-conformance`, `--a2ui-render`, `--a2ui-plugin`, `--plugins`, chat transcript case, full suite,
browser build. Not verified: Android, NativeAOT, macOS and Metal; the Claude Code and Pi resource shapes come from
their docs, not live sessions. Video and audio show a card with an Open button, no player.
