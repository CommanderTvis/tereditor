# Continuation log

Recent task outcomes that a later session may need to continue: what landed, what was checked, and what was not.
Durable facts belong in the owning module `SPEC.md` files and open work is in [STATUS.md](STATUS.md); this file is not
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
table; a key with none is its own heading in the code font and no line repeats it; Pi shows keys only. `--setting-words`
fails on a title that restates its key. Checked: build, format, `--setting-words`, `--claude-code`, `--codex`, `--pi`, merge lane in shards.

## 2026-12-02 — Claude Code hook `if` conditions

The plugin's Bash code-intelligence hook (PreToolUse) now has one handler per tool it advises on (`rg`, `grep`, `egrep`,
`git grep`, `sed`), each with an `if` rule, so other Bash calls start no process. Other hooks kept: they need every event.
`--claude-code` asserts the rules and that `if` sits only on tool events. Not run: the real CLI (no API offline), Windows/macOS.

## 2026-12-02 — Changed in a plain folder: inset message, no Git toolbar

- A folder that is not a Git repository shows “This folder is not a Git repository.” in Files › Changed and the Changes review
  tab: inset 12 px, wrapping, top-aligned (`Ui.Note`); the Git-only toolbar is hidden there.
- Checks: `--case plain-folder-panes`, `files-modes-ui`, `review-toolbar`, `ci-coverage`; format verify.
- Full suite: one unrelated `ChangesBranchSwitchChecks` timeout; cause not found. Not checked: macOS and Windows rendering.

## 2026-12-02 — Blueprint: a large idea fits, scrolls and reaches the agent as a file

An idea over 1,500 characters is written exactly as typed to `BLUEPRINT-IDEA.md` (never over another file: `-2`, `-3`) by the host and the agent
gets a short prompt naming it; the limit is 200,000 characters with a plain message in the dialog and the host. The start field scrolls past
240 px; the pane header's idea is a plain-text scroll box of at most 160 px. `BlueprintLargeIdeaChecks` covers it; build, format,
`--blueprint`, full suite and browser build were run. Not verified: real agent reading the file; macOS rendering; a real window.

## 2026-12-02 — Blueprint: choice controls start at the card edge

Multi-choice option rows now span the card under the label; only the single-choice dropdown shares a row with its label. Check boxes stretch and align to the first line of the title. `OptionLayout` checks row edge, text width and spacing at 240 and 700 px. Unchecked: macOS rendering.

## 2026-12-03 — Changes: the last comparison pick wins when picks race

- Picks reach the host one at a time; superseded picks are dropped, and older snapshots cannot re-point Changes.
- A gated state service forces both orders; both fail on the old code, pass now. Stall cause open; `workbench` and `codex-host` each failed once in a full run, cause open.
- Checked: build, format, `--changes`, `--changes-menu`, `--changes-branch-switch`, full gate `--lanes 3`. Not checked: Browser, Android, macOS, Windows.

## 2026-12-03 — Memory: a long-day soak and four leaks

`--memory-soak` replays a workbench day and prints heap by phase; `--memory-leaks` holds fixes to counts. Fixed retained dialogs, tab strips, environment chips, and closed chat items. Heap after 30 rounds: 299 to 91 MB ([memory budget](performance/memory-budget.md)). Checked on Linux: build, format, focused modes, full suite. Not verified: macOS, Metal, the running app.

## 2026-12-03 — Changes review: file list can be a tree

The review outline has a List | Tree switch. It shares the Files pane's Changed tree; folders show +/− totals and collapse, with indent capped at four levels. The choice is the profile setting `ChangesOutlineTree`. Checked: build, `--review-toolbar`, format, full suite (shard 2 had unrelated failures under concurrent shards). Not checked: macOS, Windows, a real pointer click on a folder row.

## 2026-12-03 — Forge pane icon: cloud, not pull request

The Forge pane's core tool icon is now `cloud`; the Changes button keeps the pull-request glyph. Specs say cloud. Checked: Release build, format, rail and icon modes. Not checked: app window itself.

## 2026-12-03 — README agents: Pi, omp and ACP

README Agents now names Claude Code, Codex, Pi, omp and ACP, plus Model providers, checked against plugin specs and manifests. Docs only: links, anchors and whitespace checked. Not updated: `docs/agents.md` and `docs/plugins.md`.

## 2026-12-03 — User docs without internal details

README and user pages under `docs/` lost class, tool, setting-key, protocol and build details. Contributor facts moved to `docs/develop/agent-reference.md`. Docs only: links, anchors and whitespace checked.

## 2026-12-03 — Diffs: inline when split halves are too narrow

Split diffs draw inline when each half would show under 60 visible code columns and return at 72; the Split choice stays, dims and says why. Checked on Linux: build, format, `--diff-width`, `--review-presentation`, `--review-toolbar`, `--diff-virtualization`; full suite in 3 shards (one width fixture corrected). macOS and CI not verified.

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
