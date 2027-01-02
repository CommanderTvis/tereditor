# Continuation log

Recent task outcomes that a later session may need to continue: what landed, what was checked, and what was not.
Durable facts belong in a comment at the code they protect or in `website/docs`, and open work is in [STATUS.md](STATUS.md).
Code is the source of truth.

Rules for adding to it: one short entry per landed task (heading `## 2027-01-02 — Readable diff in the permission card

Removed and added lines now sit in place, colored and wrapped, for Claude Code and ACP alike; a Write is compared with the
current file. Checked headless (`--claude-chat-ui`, `--acp`) and on one rendered frame. Not tried in the real app.

## 2027-01-02 — Search hit lands on its line

A hit in Markdown switched to source and scrolled by screen row. It now stays in the preview at that block, and the editor
scrolls by document line. Checked headless (`--case SearchE2E`). `EditorWorkbenchChecks.LargeDiff` and
`SyntaxHighlightChecks` time out on this Mac without these changes too.

## 2027-01-02 — Find bar over the searched pane

In Split the Markdown find bar sat over the preview even when it searched the source. It now opens over the searched pane.
Checked headless (`--markdown-find`); the user's report was from the real app, which was not retried.

## 2027-01-02 — Drag a file tab out

A tab drag that leaves the window becomes a copy-only file drag (local host only). Checked headless on macOS
(`--files`, dock and tab cases); the drop into Finder or another app is not tried.

## 2027-01-02 — Search in folder

A folder's menu searches only that folder, an ignored one included (host protocol 38). Checked headless on macOS
(`--case SearchE2E`, `--lsp-ui`, `--files`, `--rpc-codec`). `--case SyntaxHighlightChecks` times out on this Mac.

## 2027-01-01 — Files: create from blank space

Only rows had a menu. A right-click on the blank space of Files now offers New file… and New folder… at the workspace root.
Checked headless on macOS (`--files`); not seen in the running app.

## 2026-12-29 — "Add a custom provider" is whole in the Settings card

`SettingsBody.FillHeight` ignored the section heading above the page, so Model providers and ACP ran past the card and cut the
button under the list. It now subtracts what sits above, and the floor is 300 (was 360) so the smallest card fits.
Checked headless on macOS (`--providers-ui`, `--acp`); not seen in the running app.

## 2026-12-29 — Memory the live app keeps

Closing Settings frees its controls (a class-based style on every control pinned them), Claude Code usage keeps sums instead of a record
per message, only network clients make a terminal keep its resume ring (`TerminalAttachRequest.Resumable`), and chats hold long outputs
compressed (`ChatFullTexts`) and script parts cut (`ChatDetailParams.Part`). Linux soak, 8 rounds: live heap 59.0 to 45.5 MB.
`ConserveMemory` stays 5: 6 and 7 add half-second blocking collections. Numbers: `performance/memory-budget.md`. Not measured on macOS.

## 2026-12-30 — Skia terminal declares itself like Ghostty did

The Skia terminal answered XTVERSION `libghostty`, DA1 `62;22`, DA2 `1;0;0` and no XTGETTCAP TN or color scheme, and the shell's window
size had no pixel fields. Now XTVERSION is `ghostty <version>`, DA1 adds 52 where OSC 52 reaches a clipboard, DA2 is `1;10;0`, TN is
`xterm-256color` (the TERM every host shell gets), `CSI ? 996 n` follows the theme, and the grid's pixels reach the PTY (`ResizeWithPixelsAsync`,
`TerminalInput.PixelWidth/Height`). Already right: the Kitty graphics probe is answered before DA1, `CSI ? u`, 14t/16t/18t; replays
filter all of them. Checked on macOS (`--terminal-replay`, `--ghostty-skia`, `--terminals`, `--rpc-codec`). Host shells get
`TERM_PROGRAM=ghostty` since 2027-01-01. Not seen in the running app, not run on Linux or Windows.

## 2026-12-29 — Agent settings trim long values

Agent settings values show at most 2 lines per entry and 5 list entries, with "Show N more" / "Show more" to expand. Edit, copy and the
tooltip keep the full text. One shared control (`TrimmedText`, `ScopedSetting` list helpers) serves Claude Code, Codex, Pi, omp and ACP
(`AgentSettingsList.Entry`). Checked headless on macOS (`--setting-words`, format); not seen in the running app.

## 2026-12-29 — A2UI and Visualize pictures zoom like Mermaid

Image components in A2UI surfaces (feature and header variants, not icons, avatars or images inside buttons) and the Visualize pane draw
in `PanZoomView` through the new `PictureDecode`/`PictureContent`: Ctrl/Cmd+wheel, trackpad and touch pinch, drag pan, double-click
fit/zoom, full screen. Vector SVGs stay sharp. Checked headless on macOS (`--a2ui-render`, `--visualize-pane`, `--visualize`); not seen in the running app.

## 2026-12-29 — Files: Cmd+Backspace moves the selection to Trash

`DrawnTree.Remove` runs on Command+Backspace (macOS) or Delete (elsewhere) with the tree focused and a selection; Files wires it to
the row menu's Move to Trash, confirmation included (`TrashPathsAsync`). The tree selects one row at a time, so the batch path
(one confirmation, folders swallow selected children) is only reached by the check, which sets multi-select itself. Checked headless
on macOS (`--files-trash-key`, `--conformance`, format); not run on Windows or Linux, not seen in the running app.

## 2026-12-29 — ACP Account section is laid out like Claude Code's

`AcpSignInSection` draws signed-in ways as account rows, then the provider, and folds absent logins and variables under "Other ways
to sign in". Children mark their account values (`AcpSignInState`); the settings page uses the same section. It no longer says nothing
was found while a login exists, and it checks again when shown. Checked headless on Linux (`--acp`, pictures); not seen on macOS or
with a real Antigravity.

## 2026-12-29 — Running servers lists only the shown workspace

The Code Intelligence pane's Running servers section filters the host-wide `running` listing in the view (rows, count, MiB; no
workspace heading; applied at once on a retarget). The Processes view and the Settings memory budget stay host-wide. Checked by
`--lsp-limits`; not seen in the running app.

## 2026-12-29 — Forge pane no longer keeps a stale answer after tea changes

A forced read of tea's logins joined a run already under way (the file watcher starts one), so a removed or changed tea could
read as fine for a minute. It now waits for a run that starts after the call. It made `forge-sign-in` fail once in a full run;
a check in that case reproduces the order (`--case forge-sign-in`).

## 2026-12-29 — One selection across the text of an A2UI surface

`DocumentSelection` (UI.Kit) is the Markdown preview's cross-block selection, now also the surface view's: drag, Shift+click,
Select All, Copy and the reported selection, joined by newlines. Button and input words take no part. No auto-scroll while
dragging past the edge. Checked headless on Linux (`--a2ui-render`); not seen on macOS or inside a live chat.

## 2026-12-29 — Selection shows over inline code (A2UI) and diff marks (Markdown preview)

The framework paints the selection under run backgrounds, so those hid it. Runs now use `FilledTextBlock.SetFill`, never
`Run.Background`, in selectable text; selected characters take no fill. Checked headless on Linux (`--a2ui-render`,
`--drawn-rendering`); not seen on macOS. Chat draws its own text and has no run fills.

## 2026-12-29 — Skia is the only terminal renderer the app starts

The renderer setting and its stored preference are gone. Metal stays for checks and benchmarks behind `MetalTerminals` (nothing in the
app calls it). The `ghostty-*` memory counters became `terminal-surfaces` and `terminal-surface-count`. The user refused any loss, so
Skia then gained Kitty images, ligatures, Shift-click and Option-drag selection, all link schemes, 10 MB scrollback and off-thread
parsing. Ghostty has no OSC 66 or Sixel in either renderer. Open choices: scrollback (Metal's default was 50 MB) and the 320 MB
image ceiling. Checked on Linux; macOS (with the clipboard changes in `GhosttyClipboard.m`), Windows, Android and Browser have not been built.

## 2026-12-29 — Three more races the full suite showed

A canceled sign-in said so before its program had ended (`AgentSignInFlows`). A file name in a chat's tool row stayed plain text for good when
its lookup ended before it was awaited, inside the row's layout (`ChatView.CheckFile`). The Blueprint recovery check looked for the author's
tab as soon as the launch line was built. Linux only.

## 2026-12-29 — Start button clicks survive another tab's agent starting

The random `antigravity-ui` failure was an app bug. When the host recognized an agent in some terminal, `DockSurface.RefreshChrome` drew the
strips again and took the start button out of the tree. A press in progress then lost its click, and an open menu closed. The redraw now waits
for the release or the menu. A layout change (a tab opening) in the middle of a press still redraws at once. Checked headless on Linux:
`--antigravity` forces the three cases. Not checked on macOS or Windows.

## 2026-12-29 — ACP Account section is laid out like Claude Code's

`AcpSignInSection` draws signed-in ways as account rows, then the provider, and folds absent logins and variables under "Other ways
to sign in". Children mark their account values (`AcpSignInState`); the settings page uses the same section. It no longer says nothing
was found while a login exists, and it checks again when shown. Checked headless on Linux (`--acp`, pictures); not seen on macOS or
with a real Antigravity.

## 2026-12-29 — No chat for an agent that is not downloaded or on PATH

ACP (Freehand too, through `AcpChildProfile.Missing`), Claude Code and Pi chat starts look for the program first
(`ChatDocuments.Refuse`): a toast says why and the agent's settings page opens. Restored tabs still show the start's error.
Checked headless on macOS (`--chat-start`); not seen in the running app.

## 2026-12-29 — Files tree: screenshot drags no longer move folders

`DrawnTree` and `DrawnTreeLabel` now start drags only from a real left-button press in an active window past the 6 px threshold, clear pending drags on missed releases (`!IsLeftButtonPressed`), capture loss, Escape, window deactivation, detach or recycle, and re-verify before `DoDragDropAsync`. `FileDragging` requires a live drag session on drop, updates open tabs on move, confirms folder moves with `Dialogs.Confirm` (Cancel focused) and offers a 15 s Undo toast. `PathDragging`, `DockDragging` and `RemoteSurface` cancel on deactivation too. Checked headless on Linux (`--file-drop`, `--path-drop`, `--dock-input`, `--file-transfer-actions`, plus 359/367 gate cases passing; 8 external-plugin cases blocked by missing Linux Landlock LSM). Not verified on a real Mac (`Cmd+Shift+4` `screencaptureui`), Windows, Android or Browser.

## 2026-12-29 — Antigravity and ACP child plugins configure on their own settings pages

While an ACP child plugin (Google Antigravity, Freehand) is on, its ACP chat settings move onto that plugin's own Settings page via `AgentChats.CreateSettings` and shared `AcpAgentEditor` / `AcpChildSettingsView` controls (without duplicating Freehand's managed launch command/args or hiding its owned env vars). `Settings › ACP` collapses each active child plugin (installed entries and uninstalled registry ids via `AcpAgentList.ChildRegistrations`) to at most one handoff row linking to that plugin's Settings page; turning the plugin off returns it to generic ACP settings immediately. Agent pane links (`AcpAgentPane.SettingsLink`, `AcpSettingsTab`) and the New ACP chat menu (`AcpLaunchMenu`) link to each active child's own Settings page, and `website/docs/content/use/agents.xml` is updated. Checked headless on Linux (`--acp`, `--antigravity`, `--freehand`, `--agent-consistency`, `--agent-pane`, and the full argument-free suite); not verified on macOS, Windows, Android, Browser, or live CLIs.

## 2026-12-29 — Forge: Open in browser works on plain http

`ForgeSite.Allows` takes http when the site's own root is http (same host, port and path, no user info); an https root still refuses it.
This covers the button, the tab menu and the web links inside Forge tabs. The graph's CI badge, the host's pull request address and
compare page for Gitea stay https only. Checked on Linux (`--gitea`, fake tea, launcher replaced); no real browser or app run.

## 2026-12-29 — ACP Account section is laid out like Claude Code's

`AcpSignInSection` draws signed-in ways as account rows, then the provider, and folds absent logins and variables under "Other ways
to sign in". Children mark their account values (`AcpSignInState`); the settings page uses the same section. It no longer says nothing
was found while a login exists, and it checks again when shown. Checked headless on Linux (`--acp`, pictures); not seen on macOS or
with a real Antigravity.

## 2026-12-29 — Git window check opens Changes and runs in CI

`GitUiChecks` timed out since 042a7cb5 (2026-10-21), which moved the Changes tab into Files as its Changed switch. The app was right,
the check was old: it now opens Files, then Changed. It hid because it needed `TEREDITOR_TEST_GIT_SOURCE` and the folder the `projects`
case left behind, which runs in another CI shard. Both cases now make their own clone (`GitCloneFixture`), of a small generated
repository without the variable. Full suite passed on Linux with and without the variable. The other cases that need the variable
(Changes, scopes, diffs, rendered diff, live refresh, workspace tabs, branch graph) still skip in CI: about five minutes in all.

## 2026-12-29 — ACP Account section is laid out like Claude Code's

`AcpSignInSection` draws signed-in ways as account rows, then the provider, and folds absent logins and variables under "Other ways
to sign in". Children mark their account values (`AcpSignInState`); the settings page uses the same section. It no longer says nothing
was found while a login exists, and it checks again when shown. Checked headless on Linux (`--acp`, pictures); not seen on macOS or
with a real Antigravity.

## 2026-12-29 — File type icon cards show sample icons

Each card in Settings > Appearance draws folder, C#, Markdown, JSON and image icons through the tree's code
(`WorkbenchWindow.FileIconSamples`), in place of the description, which is now the tooltip and help text. Hidden shows only its title.
Plugins' own file icons are left out of the samples. `OptionCard.Preview` is the kit's new property. Checked headless on Linux
(`--file-icons`, one screenshot, full suite); not seen on macOS.

## 2026-12-29 — ACP Account section is laid out like Claude Code's

`AcpSignInSection` draws signed-in ways as account rows, then the provider, and folds absent logins and variables under "Other ways
to sign in". Children mark their account values (`AcpSignInState`); the settings page uses the same section. It no longer says nothing
was found while a login exists, and it checks again when shown. Checked headless on Linux (`--acp`, pictures); not seen on macOS or
with a real Antigravity.

## 2026-12-29 — Antigravity terminal row has no model chip

The row under a terminal running `agy` shows usage, the IDE context switch and attach; its model chip and `/model` opener are gone, since
Antigravity's own screen shows the model. The host still records the model and effort. The plugin checks now restore the process-wide
`LanguageSupport` roster they change: a leftover roster had failed `lsp-settings` after `plugin-host` in one full run. Checked on Linux:
`--antigravity`, `--ui` (terminal chips), `--agent-consistency`, and the full argument-free suite once (365 cases passed). Not seen in the
running app, on macOS or on Windows.

## 2026-12-29 — ACP Account section is laid out like Claude Code's

`AcpSignInSection` draws signed-in ways as account rows, then the provider, and folds absent logins and variables under "Other ways
to sign in". Children mark their account values (`AcpSignInState`); the settings page uses the same section. It no longer says nothing
was found while a login exists, and it checks again when shown. Checked headless on Linux (`--acp`, pictures); not seen on macOS or
with a real Antigravity.

## 2026-12-29 — Instrumented build logs its own memory; heap report with type names

`instrumented-native` writes `~/.tereditor/logs/memory.log` by itself (`MemoryLog`, owners in `MemoryOwners` and `ChatMemory`);
`scripts/mise run heap-report` names a NativeAOT heap by type, statics owner and root paths. Linux now keeps symbols in the
instrumented build. Checked on Linux: `--memory-log`, the report on a test binary and on the headless host, an instrumented publish.
Not checked: macOS (footprint and graphics values, vmmap load address, Mach-O symbols), the app's log in a real run.

## 2026-12-29 — Agent pane gear opens Plugins at the Agents group

The gear after the agent chips opens Settings › Plugins scrolled so the Agents heading is at the top (`UiPages.PluginGroup`, the page id
`Plugins#<category>`, also for other plugins). It works from closed or open Settings; the other Plugins links are unchanged. Checked headless
on Linux with `--plugins-settings` (the category link on a real workbench) and `--agent-pane` (the gear's target); not seen on macOS or Windows.

## 2026-12-29 — Antigravity can bypass permissions

Antigravity 1.6.2 takes `--dangerously-skip-permissions` for `agy` and `agy acp`; its ACP modes (default, accept-edits, plan) have none that
skips. So a chat's Bypass is a launch argument, and switching it restarts the agent (`AcpChatSession.SwitchBypassAsync`). Checked: the real
ACP server with a fake model on localhost ran a command unasked only with the flag; Linux checks. Not checked: a real account, a terminal
turn (agy wants a Google sign-in), older ACP versions, macOS, Windows.

## 2026-12-29 — Docs site: plain scrolling no longer changes detail

The wheel over a sentence zoomed it without a key, by design until now. Only Ctrl/⌘ wheel and pinches zoom (`website/docs/src/gestures.ts`),
Safari's gesture events included. `bun run check` runs `gestures.test.ts`. Checked in WebKitGTK and Chromium on Linux, not in real Safari
(its pinch events there were made by hand). Not deployed: `pages.yml` is dispatched by hand.

## 2026-12-29 — Antigravity chats start with dotted MCP server names

Antigravity refuses a session call for an MCP server name outside `^[a-zA-Z0-9_-]+$`. Its child profile sets `PlainMcpNames`, so ACP sends
a rewritten, unique name. Any ACP agent that answers -32602 naming a user server is asked again without it (ACP wire version 12). With the
Antigravity plugin off, that fallback drops such a server instead. Tereditor only reads `~/.gemini/config/mcp_config.json`. Checked on
Linux with a fake agent; not with a real Antigravity or on macOS.

## 2026-12-29 — Dependabot: only the Go compress update was worth taking

`klauspost/compress` is 1.20.2 in both Tailscale nodes (GHSA-fpmh-frq8-7rj8, a zstd decoder panic); 1.21.0 adds features only.
Skipped #82 semver (the CSS server never loads it), #81 papaparse and #71 fast-xml-parser (just-bash's browser build has no `xan`
or `yq`), #74 ws (not in any bundle). Each has an advisory, so Dependabot alerts stay. Built Browser and the WASM node on Linux;
the Android node needs the NDK and was not built.

## 2026-12-28 — AI chat: Chrome tools, and the Agent pane sees chats

A Claude chat passes `--chrome` when tereditor's setting or Claude Code's own `claudeInChromeDefaultEnabled` is on, and `--no-chrome` for a
run without it (`ClaudeChatHost.Launch`): headless runs do not apply the CLI default. `/chrome` in a chat says how to turn it on. The Agent pane
of Claude Code, Pi and ACP agents describes the focused or shown chat (`AgentChatFollow`, `AgentSessionHeading`); with neither chat nor
terminal it says "No session is open". Claude Code wire version 11. Checked on Linux with the fake CLI (`--claude-chat-host`,
`--claude-chat-e2e`, `--agent-pane`); not with real Chrome, a real CLI, or on macOS.

## YYYY-MM-DD — topic`, at most about ten lines:
what changed, checks run, what was not verified). Keep roughly the last twenty entries; when adding one, delete the
oldest, and delete any entry whose facts have moved into the code, `website/docs` or STATUS.md or that a later entry supersedes. No
build logs, step-by-step progress or rebase notes.

## 2026-12-29 — Global tabs above all projects

`global-tabs` (off by default) shows a strip on the main column for terminals and agent chats in the host's home folder (`GlobalTabs.cs`).
Terminals live in the host's terminal catalog under `global-terminal:` keys, chats in `HostState.GlobalChats`; protocol 37. `~` stays no
project (`HostState.OnlyGlobal` and the guards that use it). File links open only inside the open project, redo close does not cover
global tabs, and the phone layout has no strip. Checked headless on Linux (`--global-tabs`); not seen on macOS or with real agent CLIs.

## 2026-12-28 — AI chat: file tool rows open their file

The file name in a Read, Edit, Write or notebook row (also Pi's and ACP's, and the steps of an opened activity group) opens the file, at
the first changed line each agent reports (`ChatToolItem.FileLine`) or a read's offset. Missing or outside files stay plain text, like
reply links. Long paths lose leading folders, not the name. Checked headless on Linux (`--chat-tool-files`); not seen on macOS, and the
line fields are checked against sample messages, not live CLIs.

## 2026-12-28 — Chat notices show inline code

Notice lines (the model switch chip and other notice kinds) draw backtick spans as code (`Markdown.Inline(codeOnly: true)`); all other
text stays as written, and command output keeps its backticks. Checked on Linux headless (`--chat-copy`); not seen on macOS.

## 2026-12-28 — The plugin sandbox on macOS and Windows

CI run 52345611461 failed on both. macOS: `(deny file-read-data …)` beat the later `(allow file-read* …)`, so a plugin could write its storage and not load its code
from it. The deny rule now leaves the plugin's folders out (`require-not`), and `--plugin-sandbox` reads the profile's text on every system
(`SeatbeltText`). Windows: System32 opens itself to app packages with two entries, which the code read as closed (`FolderAccess`). Tereditor never changes permissions
under Windows or Program Files now, and leaves out a folder of PATH that Windows does not open (`PluginSandbox.ProgramFolders`). `TEREDITOR_PLUGIN_SANDBOX_TRACE=1` writes the
sandbox to the plugin's log, and failed checks print it with the macOS kernel's refusals. Checked on Linux only: nothing here has run on macOS or Windows yet.

## 2026-12-28 — Agent usage loads by itself

Claude Code, Codex and ACP agents draw usage with one control (`AccountUsage`, Agent.UI): percent used, "Session (5 hr)" before "Weekly (7 day)",
age, and after a failed read the last numbers with the reason (Codex too now). Antigravity and Freehand name
their provider first. `AgentUsagePoller` (Agent.Host) holds Claude Code's freshness rules;
ACP agents run by them only while their Account tab is on screen. Check usage is gone; ACP wire 11. A read of all programs together takes
at most 20 s, a program that hung is asked last next time, and a process left behind with the output open no longer holds up a read
(`ProgramOutput`, also Claude Code's). Checked on Linux with fake programs: build, format, `--acp`, `--antigravity`, `--codex`, `--claude-code`,
`--agent-consistency`, `--agent-refresh`, the full suite, the browser build. Not checked: a real `agy`, Android, macOS, Windows (its installer's folder is not searched).
## 2026-12-28 — The Context pane measures once

`claude /context` ran without end: with `--plugin-dir` Claude Code counts the plugin's use in `~/.claude.json` (`pluginUsage`) on every start, and the
baseline compared that file by size and time. It now compares only what shapes the context (`ContextState` in `ContextUsage.cs`). Automatic
runs of one entry also keep five minutes apart; a refresh and an edit made through the pane do not wait.
Known, not changed: Claude Code files a worktree's or subfolder's local MCP servers under the main checkout, and the pane looks them up by folder.
Checked on Linux: real Claude Code 2.1.358 (19 runs in 20 s before, no loop after), build, format, the full suite. Not checked: the app itself, macOS, Windows.

## 2026-12-28 — Add a skill from a repository

Every agent with a skills folder (Claude Code, Codex, Pi, omp, Antigravity, Freehand) has "Add a skill…" in its Capabilities tab. One host
implementation (`src/Tereditor.Plugins.Agent.Host/Skills`) downloads with git without a checkout, plans, and writes after a review of every file;
one dialog (`AgentSkillDialog`). Agent plugins name their folders with `context.AgentSkillFolders`. The source is kept in the state directory's
`skill-sources.json` and shown on the row. Not built: updating installed skills, skills.sh catalogs and archives. omp's project folder
(`.omp/skills`) was not checked against omp. Checked in the cloud with fixture repositories (`--agent-skills`), never with a real download,
on macOS or on Windows.

## 2026-12-28 — Antigravity usage in every mode

Check usage asks the ACP entry's program when it serves ACP as `acp`, else the terminal's program, `agy` or `antigravity` (PATH, `~/.local/bin`,
Homebrew, `/usr/local/bin`), and names the one that answered. Tab-separated output reads like the JSON. The sign-in buttons wrap. ACP wire 10.
Checked on Linux with fake programs: build, format, `--acp`, `--antigravity`, the full suite. Not checked: a real `agy` 1.6.4, macOS, Windows
(its installer's folder is not searched).
## 2026-12-28 — Sandbox and permissions for external plugins

An external plugin's process runs in Landlock and seccomp (Linux), Seatbelt (macOS) or an AppContainer (Windows), applied before its code loads; without
one it does not start. The manifest's `permissions` (`projects.read`, `projects.write`, `network`, `programs`, `agents`) are shown when the user turns the
plugin on, and again when the list grows or the folder changes. The answer is `PluginGrants` in the host's `state.json`. The host checks each call too.
`--plugin-sandbox` tries to break out from inside, with and without each permission; CI runs it on all four systems. It found that a root host's
capabilities opened other processes' memory, so the helper drops them all. Checked in the cloud: Linux x64 only, as root, and the helper alone as another
user. Not checked: macOS, Windows, ARM64, the packages and the AppImage, which wait for CI. What each system leaves open: `plugins-sandbox-limits`.

## 2026-12-27 — Noticed defects in terminals, agents and settings

Thirty-three of 35 reported defects are fixed. Agent variables and prompt files are named `TEREDITOR_MCP_URL` and `tereditor-prompt-*.md`.
Embedded web servers no longer take SIGTERM from the app (`EmbeddedLifetime`). `workspace_delete` removes only workspaces the calling terminal
made. BLUEPRINT.md opens without starting an agent, and Blueprint types only at an idle prompt. Without soft wrap a pane narrower than the line
width scrolls sideways; diffs still wrap at the pane. Open: ignored browser input at scale 1.4 did not reproduce in Chromium (device scale 1.4,
interface zoom 1.4, both, and after a resize). Checked in the cloud: build, format, docs, the full suite. Not seen on a real device:
pasting an image into Ghostty on macOS, Ctrl+Shift chords on Windows, SIGTERM to the packaged app.

## 2026-12-27 — Documentation redesign

`website/docs` was reworked for readers: headlines only on chapters, long chapters' sections and map boxes (the build refuses mixed or repeating lists), one-line facts merged into short paragraphs, Install on the first level, shortcuts shown for the reader's system, the bar names the chapter. Checked: `bun run check`, site build, headless Chrome at 1200 and 390 px. Not checked: Safari, Firefox, a real phone, zoom flicker. Most statements were carried over without a new check against the code.

## 2026-12-27 — Review, forge and CI view defects

Review: Keep and Revert sit in a lane beside the code, cards leave out the patch's header lines, and Viewed ends when a file's content changes (`ReviewViewed.cs`). The outline and the Changes list no longer cut counts, a long branch name no longer pushes Publish out of the top bar, and the conflict dialog fits its buttons. CI: a search goes on past pages without a match, a workflow chosen by name works on later pages, narrow run rows put branch and time under the title, Gitea's unknown results and missing times say so, and a rerun gets its own log. The default branch offers no Open PR. A forge on plain http still gets no Open in browser: that is a deliberate rule with its own checks. Checked in the cloud: build, format, focused modes, full suite. Not seen in the running app.

## 2026-12-27 — Packages run a person's own plugins

Every desktop package carries the plugin runner for its platform with the .NET 11 runtime, so Developer Mode needs nothing installed; the folder is also the plugin SDK, whose path Settings › Plugins shows with a Copy button (an AppImage copies it to `~/.tereditor/plugin-sdk`). macOS: `Contents/Resources/plugin-runner`, signed before the bundle. Windows: `client/plugin-runner`, shared by the standalone host. The headless archives and image stay without it. `check:packaged` builds Hello against the package's SDK and runs it in the shipped host with .NET hidden. Checked in the cloud on Linux x64 only; macOS, Windows and ARM64 wait for CI's packaged checks. The documentation texts follow.

## 2026-12-27 — Shuffled check runs no longer hang

With `--order-seed`, host cases ran after the headless setup and waited under Avalonia's synchronization context, so the weekly flaky run hung. A gate case now runs under the context of the place it is written, and the gate restores context, directory and environment after each case. The `results` case covers it. Also fixed: three cases that left static state behind, a wrapped-links check that did not wait for the grid resize, and a product race that could drop the added PATH folders. Checked in the cloud: seeds 1, 2 and 3 over all cases, in twelfths of the gate. Not checked: whole thirds in one process, as the workflow runs them, and the workflow itself.

## 2026-12-27 — Zoomable documentation on the website

`website/docs` holds the documentation as XML; `scripts/mise run site:build` checks it, builds it with the pinned bun and puts it under `docs/` of the site, and the home page links to its topics. A page starts as one sentence, every click adds detail, and each sentence says something on its own; `tereditor.md` beside it is the same text for agents. The old `docs/` folder is gone; a missing link in old commits or issues has its text there. Diagrams stay only where connections are the point. `terms.xml` explains uncommon words under the pointer. Checked locally: types, content, site build, headless Chrome at 1200 and 390 px. Open: screenshots from a Mac and an Android phone are missing (`shot:` comments in the XML); the plugin pages change once the packages include the plugin runner.

## 2026-12-27 — Trust gaps: JDK consent, copied venv, device secret

Every runtime download for a plugin asks first, the JDK included, also at launch before the plugins started; Freehand's Download no longer asks again for uv. A `.venv` copied from another checkout is not activated and shows a `venv copied` chip that says how to make a new one (a copied conda prefix is still activated). A paired device's secret works only from its own Tailscale node, checked at each connection, and revoking it closes its connections. Checked in the cloud: build, format, `--runtimes`, `--runtimes-ui`, `--freehand`, `--environment`, `--tailscale`, each new case also against the old behavior. No real tailnet, macOS or Windows. Open: language servers' own archives still download on start without a prompt.

## 2026-12-27 — Bugs found while the specs were removed

Nineteen small fixes: local adapters hop off the UI thread, ACP answers never pick a lasting option by themselves, agent edits keep file modes, held language servers get no requests, Settings names the program that starts, Claude and Pi chat drafts survive a restart, linked folders find their Claude sessions, Git Graph refuses option-like commit names. A workspace cut from HEAD now has the caller's branch as its base and review target, from the tool and the dialog alike. Checked in the cloud: build, format, focused modes; each new check failed on the old code (the two label fixes have none). Open: `--branch-graph` with `TEREDITOR_TEST_GIT_SOURCE` set fails in its same-project switch, on the old code too. The Browser text fix was not built.

## 2026-12-22 — Claude settings reference regenerated

The reference matches the live docs: 264 keys, 16 new, none dropped; `advisorModel` stays omitted. `feedbackDrafts` is now a removed key, so it is not offered. The generator also reads closed values listed under a bare "string". Checked in the cloud: build, `--setting-words`, `--claude-code`, `--settings`, format. Not seen in the running app.

## 2026-12-21 — Antigravity usage and chat layout fixes

Antigravity's Account tab has a Check usage button that runs `antigravity usage --json` (never on its own, self-update off) and shows quota bars or the raw text; the parser follows the CLI's changelog, real output not seen. Chat: background subagents and shells fold into one capped, compact list; Effort and More models share one submenu chevron; the queued-message editor fits any pane width. Checked in the cloud (focused modes) and CI; none seen in the running app.

## 2026-12-21 — Fixes: Tailscale, Cmd+, in terminal, Codex, Air Gateway, Claude pane, Freehand, Advisor

Tailscale pairing shows the CLI's own message instead of a JSON error. Bound app chords such as Cmd+, win over a focused terminal (not proven on a real Mac). Codex skips the writable-roots override when launched with `--remote`. Air Gateway settings page tidied, with a "What is Air Gateway?" link. The Claude pane has one + button with an add menu. Freehand download used `uv tool run tool install`; now only uv's program is used. Claude Code's Advisor is removed (Omp keeps its own); the two Claude reads skip unknown keys so old profiles keep settings and chats. Checked in the cloud (focused modes) and CI. Open: agent teams check drifts against Claude Code 2.1.353.

## 2026-12-21 — Public website: one designed home page and Launch button

`scripts/mise run site:build` (`scripts/tasks/site.cs`) assembles `artifacts/site` from the authored page in `src/Tereditor.Browser/pages/site` (layout of commandertvis.github.io, IBM Plex Sans self-hosted, sections: one 1100px page width, a flat near-black Launch button, what it does with the README highlights as text-and-framed-screenshot rows, screenshots, install with nightly links, links). It copies repository images, sends repository links to GitHub and fails on a missing one. After previews the user dropped the README render and the separate download page. `pages.yml` publishes the site at the root and the browser client under `app/`, with the COOP/COEP worker scoped to `app/`. Checked in the cloud: build, light/dark/phone screenshots, worker scope and 404 redirect on a stub app. Not run: the workflow and the real WASM bundle under `app/`.

## 2026-12-20 — Plugin demo and plugin focus

`plugins:demo` opens Stress test as the first tab of the right pane (on a Mac the left side holds only Projects, so it sat behind four tabs). Fixed: a plugin still starting counted as off (pane jumped to Projects); keyboard focus jumped into another plugin's view when a view closed. A rail-retention check race fixed. CI green on 78997483. Not seen live after the last fix.

## 2026-12-20 — Plugin graphics quality

External plugin frames draw straight from the shared slot with no copy, paced to the renderer. A popup render-pass race is fixed (`--plugin-surface` 5/5). Buffer kinds are negotiated; drag-out and stress samples added. Checked on Linux only; GPU textures, resize and a live run of the demo are open. The `plugins:demo` command commit is held for approval.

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
