---
id: module-plugin-pi
type: module-design
status: active
title: Pi builtin
parent: group-plugins-agents
---

# Pi builtin

Early support for the Pi coding agent (https://github.com/earendil-works/pi), shown as a chat tab in the shared chat view
(`src/Tereditor.Plugins.Chat/SPEC.md`), or with Settings › Pi › Presentation set to Terminal, as Pi's own interface in a terminal tab (below). Disabled by default; the manifest declares `Support = early`. Pi runs as a child
process of the host, so a browser tab reaches it only through a host. By default tereditor installs nothing:
it runs the `pi` the host finds on PATH (or the configured command). Settings › Pi can choose the pinned Pi instead (below).

Facts below come from Pi's own documentation, shipped in the npm package `@earendil-works/pi-coding-agent` 1.7.0 (read from the managed copy at `~/.tereditor/pi/managed/1.7.0`). Paths such as `docs/rpc.md` in this spec name files of that package, not of this repository: `docs/rpc.md`, `docs/providers.md` and `docs/session-format.md` for the protocol, `docs/rpc-commands.md` for the commands, `docs/configuration.md`, `docs/skills.md`, `docs/packages.md`, `docs/security.md` and `docs/mcp.md` for what a session loads). They are verified by the checks against a fixture `pi` that speaks the protocol, not against a real Pi run. A real Pi 1.7.0, downloaded and checked as the Download button does, was started once by hand in RPC mode with no key (2026-11-29): it answered `get_state`, `set_thinking_level`, `get_available_models`, `get_commands`, `get_messages` and refused `prompt` with "No API key found", every line JSON.

## Acceptance contract

- Process: a chat's child is `pi --mode rpc [contributed arguments] [--session <file>] [--model <pattern>] [--tools +codemode] [-e <tereditor-mcp.mjs>]`
  in the workspace directory, with the host's environment (`ProcessPiLink`). The thinking level goes over RPC, not as a flag. Commands go to stdin and events and responses come back on stdout as LF-delimited JSON; stdout is read by line (never split on
  Unicode separators). Closing stdin, then killing the process tree, ends it. Stderr is kept (the last lines) to explain an exit.
- Lifetime: the shared session lifecycle (`src/Tereditor.Plugins.Chat/SPEC.md`, "Session lifecycle"). Opening a chat that is starting or
  running changes nothing; a Pi that arrives for a chat closed meanwhile is closed at once. Once Pi's output ends, every waiting and later
  command fails at once. Closing cancels Pi's open dialogs with a write bounded to one second, then closes Pi.
- Start: `get_state` (model, thinking level, session file and id, name), then `set_thinking_level` when one was chosen, `get_available_models`
  and `get_commands`; a resumed session then `get_messages`, replayed into the same items a live turn folds to. A missing `pi` fails the chat
  with an install hint; each response has a 30 s bound.
- Folding (`PiFolder`): `agent_start`/`agent_end` are Running/Idle; a user `message_start` is the prompt (it releases a message the host showed
  as queued); assistant text and thinking blocks are items keyed by message and content index and grow with their deltas; a tool call is an item
  keyed by Pi's tool call id, Pending at `toolcall_end`, Running through `tool_execution_*` (the update's accumulated output replaces the last) and
  Done or Failed at the end; output over `ChatContract.OutputLimit` is cut and served whole as item detail; `edit` and `write` carry the file path.
  Usage and cost accumulate in the header; compaction shows as the header's activity; retries and extension errors become notices.
- Mentions and files: Pi's RPC `prompt` has only `message`, `images` and `streamingBehavior` (Pi's `docs/rpc-commands.md`); `@file` is a command-line form. The `@` menu is the shared one (`chatFiles`, `chatCompletePath` on Pi's host). The message keeps the text as typed and appends `Attached: <absolute path>` for each finished `@path` that exists on the host (`~` against the host's home, relative against the chat's folder; a path outside the folder is fine, Pi's read tool takes any path), and for a picked file; a picked file the host lacks (UI on another machine) is not sent and the chat says so. Pi's own handling of `Attached:` lines is the model reading them, not a protocol feature; not run against a real Pi.
- Sending while a turn runs sends `prompt` with `streamingBehavior: steer` and shows the message queued until Pi echoes it. A queued row goes when Pi has taken the message up: its echo (also with appended `Attached:` lines) releases it, and a `queue_update` that stops listing a row it listed drops it. When a run ends, rows Pi's last `queue_update` does not list go; when the session ends, all go; a reset or resume clears them. `chatDequeue` (X) on a row Pi already took answers success and drops the row, with no error; on a row Pi still holds it fails, since Pi cannot take a message back. The chat view also drops a row the host answers for. omp shares this code. Stop is `abort`. The
  model (`provider/id`) and thinking level changes are confirmed by Pi before the header shows them.
- Extension UI (Pi's `docs/rpc-extension-ui.md`): a dialog request (`select`, `confirm`, `input`, `editor`) is a card in the chat. `select` and `confirm`
  are permission-style cards with Pi's options (Yes/No for a confirm), answered with `value` or `confirmed`; `input` and `editor` are text cards
  (hint, prefill, several lines for `editor`), answered with `value` (an empty text is still a value). Esc, or closing the chat, answers
  `cancelled`; Pi's own timeout settles the card without a reply. `notify` is a notice of its level; `setStatus` a chip in the footer, and
  `setWidget` a text block above or below the composer, both by key and cleared when the text or lines are omitted; `setTitle` sets the chat's
  title; `set_editor_text` sets the composer draft (the host keeps one draft per chat). A method the docs do not list is logged and gets no reply.
- Permissions: Pi has no permission modes of its own. The one mode ("Runs tools freely") is information, not a choice, so the chat shows no
  permission picker for it, and the chip gear does not offer one. Pi's chats offer the environment, working directory, IDE context, attach
  file, context usage and token spending chips (no Chrome: that is a Claude launch flag); the choice is `PiSettings.ChatHiddenChips`. An approval extension (Pi's examples `permission-gate.ts`, `protected-paths.ts`) gates tool calls through the dialogs
  above; tereditor bundles none.
- Not offered: questions beyond extension dialogs, rewind, fork, queue editing and background tasks (their methods answer an error).
- Sessions: Pi stores sessions under `~/.pi/agent/sessions/--<path with / as ->--/` (or `PI_CODING_AGENT_DIR`). The sessions list shows that
  directory's files newest first, titled by the session's name or first prompt; opening one resumes it with `--session`. The host remembers each
  chat's session file so reopening its tab continues it.
- tereditor tools: each chat's `pi --mode rpc` gets `-e ~/.tereditor/pi/tereditor-mcp.mjs` (a fixed extension the host writes atomically; never `~/.pi` or the project) and `THINKRAIL_MCP_URL` set to the host's MCP address keyed to the chat, the same address Claude Code chats get. The extension calls Pi's `pi.registerMcpServer("tereditor", { url, exposure: "codemode" })`, so the project tools (lsp_*, context_*, workspace_*, processes_status, resources) reach Pi through its codemode tool (`tools.mcp__tereditor__<tool>`), which Pi's MCP support turns on by itself. It works with the system and the pinned Pi (both read `-e`), a user's own `tereditor` entry in `mcp.json` wins by Pi's rule, and the browser-tab launch gets none. The pane's MCP SERVERS section lists it as a read-only row with the TEREDITOR scope while a chat runs.
- Launcher: "Pi" in the agent launchers opens a chat tab, or a terminal in terminal mode (Terminal presentation, below); Settings › Pi has the Pi source, the command, the Presentation, a default model, a thinking level, a Codemode switch and the version read from `pi --version`. Model providers and keys are managed only in Settings › Plugins › Model providers; Pi has no provider or key page of its own.

Settings › Pi shows the Model source control from Model providers as its first setting, above everything else (Plugin API `UiSlots.ModelSourceView`): the agent's own provider (default) or a provider the user added that speaks an API Pi takes. With a provider chosen, Model providers writes Pi's `models.json` in tereditor's own agent directory (`<state>/providers/pi/agent`) with the key as a `!command` for the `provider-key` helper, and the chat's `pi --mode rpc` child runs with `PI_CODING_AGENT_DIR` set to that directory (an agent launch contribution; sessions are listed from it). The key is never in an argument or the environment, and `auth.json` is never written. With none chosen or the plugin off, the child runs with Pi's own agent directory. With that plugin off the page shows one hint line and nothing else changes. With Air Gateway on, JetBrains (Air Gateway) is one more choice of that control (Central declares wiring for Pi): Pi is not wrapped in `central run`: it runs as itself (the system command or the pinned copy, both stay selectable) with Central's extension, the one `central add pi` writes (`~/.pi/agent/extensions/jetbrains-central.ts`, which Pi loads itself, or the per-run `~/.jetbrains-central/pi/jetbrains-central.run.ts`, which the chat passes as `-e` only when the global file is absent, so it never registers twice). Without either file the contribution is blocked with a reason and the chat does not start; the Air Gateway pane has Connect Pi to JetBrains AI (`central add pi`) and Disconnect Pi (`central remove pi`). A contribution's `Arguments` follow `--mode rpc`. Only a Model source that replaces the executable with its own launcher blocks the pinned Pi (`PiChatHost.ManagedBlock`); a contribution blocked with a reason stops the chat from starting. This follows the former ThinkRail fork's `docs/central-integration.md` and `packages/shared/src/jbcentral.ts` (the reference for the extension, the `central --version` and `central status` reads, and `central remove pi`). Pi does not depend on Model providers; its manifest declares `agentRouting` (Anthropic, OpenAI Responses and OpenAI Chat through its models file).

## Terminal presentation

`PiSettings.Presentation` is `chat` (default; settings saved before it existed read as chat) or `terminal`. Settings › Pi shows it below Pi source
with the Presentation cards Claude Code's page uses (`PresentationChoice` in [Agent UI](../Tereditor.Plugins.Agent.UI/SPEC.md)): Terminal, then Chat.

- Starts: in terminal mode every start runs Pi's terminal interface in a terminal tab in the workspace folder: the launcher (its `Open` runs first
  for Create workspace and Project Home and falls back to the line), the start button on the workspace strip, the workspace and project menus that
  start a launcher, and a resume (`LauncherCommandOptions.ResumeSessionId`). In chat mode they open a chat. The launcher's line
  (`TerminalCommand`) is the terminal line in both modes, for a start that has no chat (an edited command, Blueprint).
- Start menu: the start button's right-click menu is the shared `AgentLaunchMenu` (Agent.UI; a tap opens it on a touch screen, with a plain
  start first). Both presentations offer Continue the last session and "Resume a session…". Continue in a terminal is `pi -c`; in a chat it
  resumes the newest session the host lists (`ChatContract.Sessions`), or starts a new one with a notice when there is none. Resume lists this
  workspace's sessions (the host reads Pi's store for the folder, 50 newest, title from the session's name or first prompt; `ChatSessionPicker`,
  the chat's Past conversations list) and opens the chosen one: a chat resumes it, a terminal runs `pi --session <file>` (no `--session-id`,
  which Pi refuses beside `-c`, `-r` and `--session` (Pi's `docs/cli.md`, Constraints), and no opening prompt). A session a Pi chat of the workspace runs
  focuses that chat; one a Pi terminal runs (the tab's recorded id or file, `PiLaunch.SessionMatches`: Pi names files `<timestamp>_<id>.jsonl`) focuses that tab.
  Pi's own `-r` selector can include other directories (Tab); this list is the workspace's folder only. A tab started with `-c` names no
  session on its command line, so its revive starts a new session. Verified against Pi 1.7.0 (the pin): `--session <path|id>`, `--continue`, `--resume` and
  `--session-dir` exist in `--help`, and a session file written in the documented format (`~/.pi/agent/sessions/--<path>--/<timestamp>_<id>.jsonl`) is read by
  `pi --export`. Opening one with a real model turn was not run (no model key here). omp's launcher menu uses the same presets.
- Line (`PiLaunch.Line`, shared by the UI and the host's revive): `[TEREDITOR_UI_LAUNCH=pi] [VAR=value…] pi [contributed arguments]
  [--session <file> | -c | --session-id <id>] [--model <m>] [--thinking <level>] [--tools +codemode] [-e <extension>] [--append-system-prompt <text>]
  [-- @image… prompt]`, from Pi's `docs/cli.md` (1.7.0). A new start gets its own `--session-id` (Pi 0.76.0 or later; Pi prints a one-line warning
  that it creates the session); a resume opens the session file with `--session` and sends no opening prompt. Model, thinking and Codemode come
  from the settings, the launcher's model wins over the setting, and the system prompt is the launcher's (Create workspace, Blueprint).
- Program: the same Pi as a chat. System runs the Command. Managed runs the program `~/.tereditor/pi/shim/bin/pi` that the host writes
  (`ManagedBunPackage.WriteProgram`, shared with omp): it runs the pinned copy on the Bun that is already there, with Bun's environment,
  `PI_SKIP_VERSION_CHECK=1` and `PI_SELF_UPDATE_COMMAND`, or prints why it cannot (not downloaded, no Bun) and exits 1. The host writes it on
  each status read (looking Bun up, never downloading it) and after a download; Remove deletes it. Until the host has named it, a terminal start
  runs no Pi ("Pi is still being checked."). A start with the pinned Pi not downloaded shows the Download sentence as a toast and opens nothing.
- Model source: the launch contributions apply to the `pi` word as for the other agents (`AgentLaunchComposition.Apply`): the source's
  `PI_CODING_AGENT_DIR` (its models file and key helper) and JetBrains (Air Gateway)'s `-e` reach the process; a blocked contribution runs only the
  line that says why. With Managed, a source that starts its own Pi blocks the start with the chat's sentence (`PiLaunch.ManagedBlock`), and the
  launcher is unavailable with that reason. A custom command whose program is not named `pi` keeps its words (no source applies), and a Windows line
  carries no variables.
- tereditor's tools: the line loads the host's `tereditor-mcp.mjs` with `-e` (`PiStatus.McpExtension`; the host writes it on a status read), and the
  extension reads the terminal's own `THINKRAIL_MCP_URL`, so the terminal gets the same project tools as a chat.
- Tab: the host's process poll (`AgentWatch`, a descendant named `pi`, or Bun running the pinned copy) gives the terminal an agent record of kind
  `pi` with the session from the command line (`PiLaunch.SessionOf`) and whether the UI started it. The tab then wears Pi's mark, the Processes
  pane and away notices name it "Pi", and a revived tab runs `--session-id <id>` (or `--session <file>`) again, with Start fresh as a new session.
  None of this reads the Presentation, so changing it leaves open chats and terminals alone.
- No terminal: where Pi runs inside the browser tab (`PiLinks.InTab`) the host reports `PiStatus.NoTerminal` ("Pi runs inside this browser tab, and a
  browser tab has no terminal for it. Here Pi always opens as a chat."). The page then offers only Chat and shows that line; a saved Terminal choice
  stays saved and starts chats.
- Not in a terminal, compared with a chat: the chat view itself (history list, image attachments after the start, review of the transcript, the
  model and thinking pickers, extension dialogs as cards, the activity mark), the pane's Capabilities and its TEREDITOR MCP row (they read open
  chats), and the model suggestions from open chats. Pi's own interface has its equivalents (`/model`, its dialogs, `/resume`).

## Pi mark

Pi's plain mark (`assets/pi.svg`, the pi.dev press-kit badge) follows the text color. `assets/pi-color.svg` is the same 4 by 4 block drawing in the brand colors, measured from the logo on pi.dev (no official colored asset, and no license text for one, ships in the managed Pi package, so the colors are measured, not copied): salmon top bar `#E39586`, yellow foot `#E9C069`, blue stem `#6198BB`. These are the design constants `Ui.AgentPalette("pi")`; the Agent icons setting (Colored) paints them in place of `currentColor`, in the same path order, on every theme. The reference has no deeper variants, so none are invented: the yellow and salmon are light on a light theme (about 1.7 and 2.4 to 1 against white) and the blue holds up (about 3.1 to 1); `--file-icons` checks the constants and the on and off drawing.

## Pi source

`PiSettings.Source` is `system` (default; nothing changes for a setup that never touches it) or `managed`. Managed runs the pinned Pi that tereditor downloads, and never falls back to the system one.

- Pin: `PiManaged` holds the exact version of `@earendil-works/pi-coding-agent` (1.7.0) next to the npm registry's `dist.integrity` of that release. There is no update-pins task for it: change both constants together, from `https://registry.npmjs.org/@earendil-works/pi-coding-agent/<version>`.
- Download: the host runs `bun install --ignore-scripts --no-progress --registry=https://registry.npmjs.org/` in a temporary folder next to the final one, with a `package.json` that names the exact version. Bun comes from Runtimes for tooling. The click on Download is the consent: the page first turns Runtimes on and downloads the pinned Bun (`TurnOnRuntimeAsync("bun")`, "Downloading Bun…" in the row, an error shown there with Download kept), then asks the host for Pi. The host's own lookup (`ManagedDownloads.ResolveBunAsync`) uses a Bun that is there, else downloads the pinned one, and never raises the consent card, which sits outside Settings where it cannot be clicked; its answer's environment (Bun's cache in the host's cache, no config or `.env` from the working directory) goes to the install and the launch. After it Bun's `bun.lock` must contain the pinned integrity, else the copy is deleted and the download fails with a sentence. The folder is then renamed to `~/.tereditor/pi/managed/<version>` with a record of the pin; a folder of an earlier pin is deleted after the update. One download runs at a time. Cancel kills Bun and leaves no partial folder. Nothing is downloaded until the user presses Download on the Pi page (`PiContract.Install`); a chat start, `pi install` and `pi remove` never download Pi or Bun.
- Launch: `bun --bun <package>/dist/bundle/cli.js --mode rpc …`, the equivalent of `bunx --bun @earendil-works/pi-coding-agent@<version>` from the installed copy, in the workspace directory. The process is reported to Runtimes (`TrackRuntimeProcess`), so turning Runtimes for tooling off stops it before Bun is deleted. A Model source that starts its own Pi (a launch contribution that replaces the executable) cannot start the pinned Pi: with Managed chosen, the chat and the package runner are blocked with a sentence that names the source and points to the Pi source setting (`PiChatHost.ManagedBlock`). The Managed card stays visible. JetBrains (Air Gateway) does not replace Pi: it adds Central's extension. A model source's environment (the agent directory) still applies. A copy that is not downloaded fails the chat with "Pi is not downloaded yet. Open Settings, choose Pi and press Download."; a Bun that is not there fails it with a sentence that points to Runtimes (the launch only uses a Bun that is already found, it never starts Bun's download); the chat does not run any other Pi.
- No self-update (managed copy only): only the page's Update button changes the version. The chat and the package runner of the pinned Pi get `PI_SKIP_VERSION_CHECK=1` and `PI_SELF_UPDATE_COMMAND`, both from the package's `docs/environment-variables.md`. Pi 1.7.0 checks for a newer version only in its interactive screen and has no background update; it still asks pi.dev for its model catalog at start, which only `PI_OFFLINE` stops, and tereditor does not set that; the variable covers a Pi screen started from inside a chat. `pi update` runs the command in place of any installer and of the user's `selfUpdateCommand` setting; the command only prints that tereditor keeps this version. Pi still asks pi.dev for the latest version when someone runs `pi update`, and afterwards says what `pi --version` on PATH reports. A `pi` on PATH that a chat's tools start inherits both variables. A System command Pi gets neither. `pi update --extensions` still updates packages.
- Page: the Pi source choice (Managed, pinned, then System command; `AgentSourceSection`) comes before the Launch command box; Managed hides the box and shows the pinned version, "downloaded", "not downloaded yet" or "an earlier version is downloaded", Download or Update (not shown when the pinned copy is downloaded), Remove download (not shown when nothing is downloaded), and while a download runs a line, a bar with no end (Bun reports no sizes) and Cancel in place of both buttons. The page asks the host for the state each half second while a download runs, so it shows the state of a download that runs. A failure stays on the page as a red line.
- Off: turning the plugin off deletes `~/.tereditor/pi/managed`.
- Shared with omp: the download and its host requests are `ManagedBunPackage` and `ManagedDownloads` in
  [Agent host](../Tereditor.Plugins.Agent.Host/SPEC.md), and the source part of the settings page is `AgentSettingsPage` in
  [Agent UI](../Tereditor.Plugins.Agent.UI/SPEC.md). `PiManaged` adds the pin, the folder and the chat's launch. Neither plugin
  depends on the other.

## Pi pane

Pi's content in the Agent pane (`AgentPaneRegistration` `pi`; the pane draws the chips and the four tabs) follows Claude Code's configuration pane (`src/Tereditor.Plugins.ClaudeCode/UI/ClaudeConfigPanel.cs`): the same kit,
scope chips and hints, with the tabs Context, Settings, Capabilities and Account. `PiConfigPanel` only reads through the host (`PiContract.Config`,
`PiConfigReader`), and it changes one thing: packages, with `pi install` and `pi remove` (`PiPackages`), started the way a chat starts Pi (the chosen
Pi, the managed copy on Bun, or a Model source's wrapper), in the workspace directory, with stdin closed, through the runner omp's plugin changes
use (`AgentChanges` in Agent.Host): one argument and no shell, `NO_COLOR`, one change at a time (a second answers "Another change is still
running."), five minutes at most, and `PiContract.CancelPackageChange`; the bound and Cancel kill the whole process tree.

- What a session loads: the context file of each directory, the agent directory first, then the working directory's ancestors from the top down. A
  directory has one: the first of AGENTS.override.md, AGENTS.md, AGENTS.MD, CLAUDE.md, CLAUDE.MD that exists. Extensions (`extensions/`), skills
  (`skills/` with a SKILL.md, `~/.agents/skills`, `.pi/skills`, and `.agents/skills` from the working directory up to the repository root),
  prompt templates (`prompts/*.md`) and MCP servers (`mcp.json`) come from the agent directory (USER) and from `.pi` in the working
  directory (PROJECT). Project resources are listed as not loaded until the project is trusted; context files load regardless.
- The Context tab uses the shared Agent UI list (`AgentContextList`): the CONTEXT heading with no total (Pi measures no tokens) and one row per
  instruction file. Pi offers no file to create.
- Trust: the closest decision in `trust.json` of the agent directory for the working directory or a parent. It is shown only, on the Settings and Account tabs; the pane points to
  `/trust` and never writes `trust.json`.
- Settings: the keys of both settings.json files, read-only, in the shared `AgentSettingsList`; the line above the filter names the project's trust and points to `/settings` in a Pi chat and to Settings, Pi.
- Capabilities, in the shared layout (`AgentCapabilities`, Agent.UI): the title row with "+" (Package…), the tools row, how a change goes, then MCP
  SERVERS, PACKAGES (both settings files), SKILLS, EXTENSIONS, PROMPT TEMPLATES and COMMANDS (what the workspace's open Pi chat reports with
  `get_commands`, with where each comes from; with several chats, the one that lists the most). A project resource or package of an untrusted
  project is OFF, since Pi does not load it. Only a package has a menu (Remove…). At the foot: to open a chat when none is open, where changes go
  and the agent folder. Package… opens the shared `AgentInstallDialog`: the source, Project settings (adds `-l`) and Install….
- Package changes ask first with the shared `AgentConfirm` dialog, Cancel focused: Install… names the source, the command (`pi install <source>
  [-l]`, `PiPackageSources.CommandLine`), the settings file it lands in, and that Pi downloads the package and runs its code on this computer;
  Remove… names the package, the command and the file. The dialog returns the source and the scope, and exactly those go to the host.
  A source that is empty, longer than 300 characters, has a blank or a control character, or starts with a dash (`PiPackageSources.Valid`, the
  shared `AgentArgument.Valid`) is refused in the add dialog, before the confirmation, and again on the host. The host removes only a package a settings file of
  the workspace lists now, in the scope asked. A browser tab's Pi has no package changes (the tab says so and Package… is off). After a change the
  result says to start a new Pi session; the pane never sends `/reload`. omp's tab takes blanks inside a source (a folder path) and 500
  characters; Pi takes no blanks, so a source stays one word in Pi's settings file.
- Live: while the pane is on screen it follows the host's `configChanged` event (`PiContract.ConfigChange`, the workspace id), which the host sends when a chat starts to be open, lists other commands or ends (closed, exited or failed), and not on other header pushes. The pane then reads the configuration again for every tab; it asks for the version (`pi --version`) only when it has none. A workspace switch drops the old workspace's rows at once. The read never downloads anything.
- Notes (loading, empty, hints) wrap and are never cut off (`Ui.Note`); remarks about the Capabilities tab sit at its foot.
- Model list: the chat's model picker lists what Pi's `get_available_models` returns (Pi's own catalog, in its order, oldest first). The picker leads with one model per family, so only the newest model of each provider and family keeps its family name (`PiChatSession.LeadingByFamily`); the rest are in "More models".
- Settings › Pi lists Managed, pinned before System command, and names the command box Launch command, as Settings › omp does.
- Settings › Pi › Model (--model) is a text box with a suggestion list like Claude Code's default model: Pi's documented forms (a pattern, `pattern:thinking`, `provider/id`) plus the models the open Pi chats listed through `get_available_models` (`PiStatus.Models`); any text is accepted. Settings › Pi › Thinking level is the shared agent level drop-down (Agent.UI `EffortPicker`): Default (Pi's own setting) and the levels Pi's docs list (`off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`; `PiSources.ThinkingLevels`), with the selected level's description under the box; a saved value outside the list gets an item of its own. Pi source is two `OptionCards` (Managed, pinned; System command).
- Pane header: the Early support badge (its tip says what works) and a reload button at the right end of that row, above the tab content, so every tab shows it (the Account tab does not repeat the badge). Like omp, Claude Code and Codex the pane has no title of its own; the pane's agent picker names Pi. Reload reads the configuration and the version again. The header, the workspace move, the watching and opening files are the shared `AgentConfigPane`; a file that cannot be opened is said in a notice.
- Account: a Provider row first, the chosen Model source's name or "Pi's own provider (built in)" when none is chosen (the name is the launch contribution's `Provider`, `AgentLaunchComposition.ProviderName`), then the Pi version in omp's words (`Account.Version`: "1.7.0", with "(pinned, managed by tereditor)" for the pinned copy) or, when Pi is missing, omp's missing state (`Account.Missing` and `MissingNote` in red and muted, with an Install from GitHub link for the system command), then the project's trust state. The chat header shows the model and thinking level.
- Scope chips read USER and PROJECT (`-l` maps to PROJECT) and carry the plain scope, so they are colored as omp's and Claude Code's are. Click a row's file path to open the file; only the path is the link.
- Not offered: turning single resources on or off, changing trust, and `/reload`.

## Not yet

The browser-tab launch (`PiLinks.InTab`) passes neither the codemode flag nor tereditor's tools. Permission-style gating beyond an extension's
dialogs, and rewind and fork through Pi's `fork` and session tree.

## Checks

`--pi` (gate case `pi`): the manifest, the folding of recorded events and stored messages, a session against a fixture `pi` (start, state, models,
commands, a streamed turn, model and thinking changes, close, a missing binary, the version probe) and the sessions list, a launch contribution that replaces the executable or blocks the start, a browser tab's Pi receiving the contributed variables whatever the command setting, the managed launch's switches against updates, and codemode: a fresh setting is on, and the launch carries `--tools +codemode` (the managed launch too). Codemode needs Pi 1.1.0 or later (the `+name` form of `--tools`); the system command is not probed for it. The pinned Pi runs against a fixture `bun`, with no network: a download whose lock file lacks the pinned integrity is refused and leaves nothing, cancel leaves nothing, two requests share one download, the install arguments, folder and environment, an earlier copy replaced, no second download, the launch as `bun --bun cli.js --mode rpc …` with the process tracked, a blocked launch passed on, a start with nothing downloaded failing with the Download sentence and running no Bun, a missing Bun failing the chat with the Runtimes sentence, Remove, and the system source unchanged. The pane's reads (`PiChecks.Config`: a fixture home and project, the trust gate, the nearest trust decision, the scope labels and the agent directory choice) and the package runner (`PiChecks.Packages`: the arguments, a fake `pi` that records its arguments and working directory, a failed install, a blocked launch, one change at a time, Cancel and the time bound killing the tree). The `--pi` mode and the gate case `pi-pane` also run `PiChecks.PaneLive` headless: the pane over the real plugin host and a fixture `pi`, opened before any chat, follows a chat that opens, ends by itself, opens again and closes and a workspace switch, does not probe the version again, stops listening off screen, and shows its hint wrapped.

`--agent-consistency` (gate case `agent-consistency`): `PiPackageChecks` drives the Capabilities tab over the real Pi host and a fake `pi` that
logs each call: the host refuses an option-like or two-word source and a removal the settings do not list, in the add dialog an option-like source is refused
with the reason, the install dialog names the source, `pi install npm:@s/p -l`, the project settings file and that code runs on this computer, nothing
runs while it is open or after Cancel, Install runs exactly those words, a failure shows red, Cancel stops a running install and its process tree,
and Remove… asks and runs `pi remove`. `AgentConsistencyChecks` measures Pi's, omp's and Codex's Capabilities tabs beside Claude Code's and checks both
Account tabs the shared version words, Pi's start menu (Continue and Resume presets, a plain start first on touch) and the launch line's `-c` form with no
`--session-id` or prompt (the menu's Resume opens tereditor's list of sessions, never Pi's own `-r` selector), and renders each tab of omp's, Pi's and Codex's panes side by side, light and dark, wide and narrow, to `artifacts/agent-consistency/`.

`PiTerminalChecks` (in `--pi` and the gate cases `pi` and `pi-pane`) covers the terminal presentation: the setting's default, also for settings saved
without it, and its round trip; the launch line with and without a model source (run through a shell into a fixture `pi` that records its arguments,
the agent directory and the UI marker), a blocked contribution, a custom command, the pinned Pi's program and its block; resume and revive
(`--session`, `--session-id`, Start fresh) and the session read from a command line; the program written for a missing Bun and a missing copy, with
no download, and removed with it; the browser tab's status and fall back to chat; the UI's line, availability and "still being checked".
`AgentUiChecks.PiPresentation` checks the page's cards, the save, and the browser tab's note.

`--agent-resume` (`AgentResumeChecks`, shared with omp): "Resume a session…" over a fixture Pi store, the bounded session reader
(`AgentSessionScan`), the `--session <file>` line, the already-open match, and the picker rendered light and dark to `artifacts/agent-resume/`.
