---
id: module-plugin-omp
type: module-design
status: active
title: omp builtin
parent: group-plugins-agents
---

# omp builtin

Basic ("Early support") integration of the omp coding agent (https://omp.sh). Disabled by default. The manifest
declares `Support = early`, which Settings › Plugins shows as an "Early support" badge on the card; the Agent pane content and
Settings › omp wear the same badge. omp fills Context (context files and offers), Account (version and missing state in the words Pi's Account uses, `Account.Version` and `Account.Missing` in Agent.UI; install link; sign-in import), Settings (code intelligence and profile, in the shared `AgentSettingsList`) and Capabilities (extensions, below). Host and UI talk only through the plugin contract (wire version 5, with the shared `tools` call that lists tereditor's tools on Capabilities). omp comes from one of two
sources (below): a pinned copy tereditor downloads and runs on Bun, or the `omp` the host finds on PATH (or the configured command).

Facts below come from omp's docs: CLI https://omp.sh/docs/cli, context files https://omp.sh/docs/context-files,
MCP https://omp.sh/docs/mcp, settings and profiles https://omp.sh/docs/settings and https://omp.sh/docs/env, sessions
https://omp.sh/docs/sessions, roles https://omp.sh/docs/roles, code intelligence https://omp.sh/docs/code-intelligence.
No real omp run backs them; the checks use a fixture `omp`.

## Acceptance contract

- Source: Settings › omp has an "omp source" choice of two option cards, "Managed, pinned" (run the omp that tereditor downloads, on Bun from Runtimes) or "System command"
  (run the omp on PATH, the Launch command box). The setting is blank by default: the managed omp while Bun is available (a pinned path, one on PATH or the
  Runtimes for tooling plugin, which is on by default and would download it; the host asks without starting a download) and the system command
  when it is not, which the page says. A choice of the user stands. The managed omp is the npm package `@oh-my-pi/pi-coding-agent` at the exact version
  19.2.1 (integrity `sha512-9bDPzpbd…` checked against Bun's lock file; its `omp` binary is `dist/cli.js`; engines `bun >=1.4.4`, the Bun
  Runtimes pins), installed with `bun install --ignore-scripts --registry=https://registry.npmjs.org/` into `~/.tereditor/omp/managed/<version>`
  (never the user's global Bun packages), one download at a time with progress, cancel and a plain failure message, and run as `bun --bun cli.js`.
  It downloads only when the user presses Download on the page (`OmpContract.Install`); that click is also the consent for Bun: the page turns Runtimes on and downloads the pinned Bun first, then omp, in one progress flow with errors in the row, and no consent card is raised (see Pi's spec); a start (the start action, Core's Create-workspace and Project Home starts) never downloads: it shows a toast
  that omp is not downloaded yet and points to Settings. It never blocks the chip: a managed omp counts as usable once downloaded or while Bun is available. A
  launch line starts the host's `omp` program (`~/.tereditor/omp/shim/bin/omp`, `omp.cmd` on Windows), which runs the copy with Bun's environment, or prints
  that omp is not downloaded or Bun is missing and exits 1. It keeps the word `omp`, so other plugins' launch contributions (a Model source's
  environment and `--profile` signal) still apply; a contribution that replaces the executable runs its own omp instead. The version probe, the setup
  wizard switch, the sign-in import, the revive line and the Agent pane's usability all follow the source. The wizard switch waits for the download, and
  detection also counts a `bun` process whose command line holds the managed script. Turning the plugin off deletes the download and the program.
  Windows quotes the program with forward slashes and is not verified.
- No self-update (managed copy only): only the page's Update button changes the version. The program adds
  `shim/settings.yml` to the run's `PI_CONFIG_FILES`, the variable omp's settings docs give wrappers, after any entry it
  inherits, so it wins over the user's global and project settings. It sets `startup.checkUpdate` and `update.auto` to
  false: no version request, no "Update Available" notice, no background update. It also puts its own folder first on the
  run's PATH, and `shim/manager.json` names tereditor as the keeper of that install, so `omp update` (typed in a session,
  or run through the program) says so and changes nothing. `manager.json` is read from omp's source
  (omp's `src/cli/managed-install.ts`), not from its docs: check it on each pin change. The program does not start omp without
  both files. Nothing is written to the user's omp files, and nothing changes in the terminal itself. A System command omp
  gets none of this. Not blocked: `omp update` typed in the shell after omp ends, or in a shell inside a session that
  moves another `omp` ahead on PATH, runs the user's own omp, which updates itself and never the managed copy.
  `omp update --plugins` still updates plugins. omp's setup wizard can still ask about auto update and save the answer in
  the user's settings; the managed run ignores it. An `omp` started from inside a managed session inherits the settings.
- Launch line (`OmpLaunch.Line`, shared by the launcher, the start action and the revive prefill):
  `[TEREDITOR_UI_LAUNCH=omp] omp [--profile tereditor] [--session-dir <dir>] [-r <file> | -c] [--model <m>]
  [--approval-mode <mode>] [--advisor] [--no-lsp] [--extension <IDE context extension>] [--append-system-prompt <text>] [@image…] [prompt]`.
  Other plugins' launch contributions wrap the executable word as for the other agents.
  Precedence of the resume words: `ResumePath` (`-r <file>`), then `Resume` (a bare `-r`), then `Continue` (`-c`); any of them drops the opening prompt and images.
- Start action menu: a click starts omp. A right-click (a tap on Android, with "Start omp" first) opens the shared `AgentLaunchMenu` (Agent.UI) with `OmpUI.LaunchPresets`, the same Continue and Resume presets and
  icons as Pi, Claude and Codex, items named `OmpLaunch_continue` and `OmpLaunch_resume`: "Continue the last session" (`-c`: omp opens the newest session of the project) and "Resume a session…" (opens
  tereditor's list, `ChatSessionPicker`, the chat's Past conversations list, and runs `-r <file>` on the chosen session; `-r <path>` is the documented
  form in `omp --help` 19.2.1: "by ID prefix, path, or picker if omitted"). Continue goes through the download check and `OmpUI.LaunchLine` as the click does;
  it leaves out `--session-dir`: a fresh per-launch folder is empty, so `-c` would start a blank session. The list is read by the host (`OmpSessions`, over
  `ChatContract.Sessions`, off the UI thread, canceled with the request, 50 newest of the 1500 newest files looked at, which on a busy machine can push an old session out of the window) from omp's default store, tereditor's profile store
  and the per-launch folders; it keeps the sessions whose header `cwd` is the workspace folder (the header is the first `session` line: omp 19.2.1 writes a `title` slot line before it once a session has a title, which then names the session; checked against files written by omp's own `SessionManager`, with `--session-dir` files directly in the folder) and skips another client's (`origin`) and subagent files (sub-folders). A session in
  a per-launch folder runs again in that folder (`--session-dir <folder> -r <file>`), so the tab records the folder as for any start of tereditor; a session in omp's own store runs
  with `-r <file>` alone, its tab has no folder and its revive runs `-c` in omp's store, which opens that store's newest session for the folder (not verified to be the picked one when another session was written since). A tab that runs a per-launch
  folder is focused instead of starting a second omp on the same files; a session in omp's own store has no record to match, so a second start is not detected (limit). A fuller palette would add: resume a tab's own session folder, resume as a new
  session (`--fork`), a model per launch, the approval mode per launch and custom arguments, as Claude's menu has, and `--advisor` per launch.
- Settings: command (default `omp`), model, approval mode, advisor, "Give sessions tereditor's tools" (default on) and
  "Use omp's own code intelligence" (default off). Model and approval mode are free text with suggestions: the
  `--approval-mode` values `omp --help` lists (omp 18.12.6: `always-ask`, `always-ask-cached`, `write`, `yolo`), and
  for `--model` the built-in roles as `@role`
  plus the example selectors from the roles page. Blank values pass no flag, leaving omp's configuration in charge.
- MCP: omp has no per-launch MCP flag or config-file variable. Launches with MCP on use the omp profile `tereditor`,
  whose `~/.omp/profiles/tereditor/agent/mcp.json` tereditor owns and rewrites whole (atomically, only when it
  differs) on activation, on settings changes and for each terminal: one `tereditor` HTTP server whose URL is
  `${THINKRAIL_MCP_URL}`. omp expands `${VAR}` when it loads the file, so one static file serves every terminal's own
  MCP endpoint. The profile replaces omp's global scope: it has its own sign-in, settings, sessions, caches and
  user-level context files. The pane says so; users run `/login` once in a tereditor omp tab, use provider API key
  variables, turn MCP off to launch with their default profile and no tereditor tools, or press "Use my omp sign-in in
  tereditor" (Settings › omp points to it).
- Setup wizard: a fresh profile would show omp's first-run setup wizard even with provider keys exported. When MCP is
  on, the host (once per command per host run, in the background, never blocking a launch; one 10 s bound; honoring
  `TEREDITOR_OMP_HOME` and the plugin's command) runs `omp --profile tereditor config get startup.setupWizard` and, only
  when it is `true` and `config get setupVersion` is `0` (never completed), `config set startup.setupWizard false`.
  A completed wizard, a user who re-enabled it, a missing omp or any failure leaves the profile alone (a log line only).
  Launches need `/login` or the sign-in import button.
- Sign-in import: the button shows only while omp is installed and MCP is on, and runs only when pressed, never
  automatically. The host (off the UI thread, one run at a time, 60 s bound) pipes `omp auth export` (default profile;
  an inherited `OMP_PROFILE` is removed) into `omp --profile tereditor auth import -` (syntax from `omp auth --help`,
  omp 18.12.6: export writes JSON to stdout, `-` reads stdin). The credentials stream process to process: tereditor
  never writes them to disk or logs and never sends them to clients; the result carries only success or the first
  error line, at most 160 characters with token-like runs masked. The button is disabled while running and the pane
  shows progress, then the result. Any authenticated client may trigger it; it changes the host's own omp profile.
  `TEREDITOR_OMP_HOME` also becomes omp's `HOME` for these runs, so checks never touch the real `~/.omp`.
- Code intelligence: by default launches pass `--no-lsp`, so sessions use tereditor's shared language servers through
  the `lsp_*` MCP tools instead of starting omp's own; the setting keeps omp's servers. The pane says which applies.
  A possible follow-up is bridging omp's `lsp.json` to tereditor's servers with a proxy command, so omp's built-in
  `lsp` tool reaches the shared servers.
- Sessions: omp cannot take a caller-chosen session id. Each UI launch gets its own session folder,
  `--session-dir "$TEREDITOR_OMP_SESSIONS/<32-hex id>"`, where the host sets `TEREDITOR_OMP_SESSIONS` in every
  terminal to `<plugin state>/sessions` under `~/.tereditor`. The agent record's session id is that folder name, read
  from the process arguments. Revival resumes the folder's newest `*.jsonl` with `-r <file>`, or starts again in the
  folder when none was saved; the generic launcher's resume continues with `-c` in the folder. The host offers the
  revival and runs it only on Resume (Host Plugins.SPEC, Terminals); the hook's `Fresh` command starts in the same
  folder without `-r`. Sessions in these
  folders do not appear in omp's own session picker, but they do in tereditor's "Resume a session…" list. Windows launches keep omp's default store.
- The Context tab draws these files with the shared Agent UI list (`AgentContextList`), as Claude Code does: offers for missing files as flat rows
  above the heading, the heading with the summed estimate (files omp skips add nothing), then a row per file with its scope chip (`import` for an
  import, nested under its importer), the path link and a token estimate (bytes / 4, said so in the tooltip) or "shadowed" or "cycle".
- The pane and the launcher ask the host from the thread pool, never from the UI thread (the status, context, sign-in import and file creation
  reads too), and apply the answers on the UI thread.
- Context files (host, off the UI thread): per scope and directory depth the highest-priority provider with a file
  wins (native `.omp/AGENTS.md`/`AGENTS.md`, claude `.claude/CLAUDE.md`, agents `.agent(s)/AGENTS.md`, gemini
  `.gemini/GEMINI.md`, github `.github/copilot-instructions.md`; ancestors walk agents then `AGENTS.md`; user scope
  native, then `~/.codex/AGENTS.md`, then `~/.config/opencode/AGENTS.md`). Shadowed files are listed and marked.
  `RULES.md` applies at user and project level; `SYSTEM.md`/`APPEND_SYSTEM.md` come from `.omp/` before the user
  directory. User-level files come from the profile's agent directory while MCP is on. Rows are ordered most general
  first with a token estimate (bytes / 4). `@path` imports (at a line start or after whitespace, outside inline code and
  fences, relative to the importing file, `~/` and absolute accepted) are nested rows under their importer, at most five
  hops; a file already on the import chain is shown as a cycle and not followed; an unreadable import is not a row.
  The pane offers "Add AGENTS.md", "Add .omp/RULES.md" and "Add .omp/APPEND_SYSTEM.md" when missing; adding never
  overwrites an existing file. This model follows the docs, not omp's code.
- Version and missing binary: the host runs `<command> --version` on a pool thread with a 10 s bound. The pane shows
  `v<version>`, or "omp is not installed" with the reason and an "Install from omp.sh ↗" link (`Ui.WebLink`); the launcher reports
  itself unavailable with the same hint. The managed omp reports its pinned version from disk and, while it is not downloaded, "omp is not downloaded yet"
  (or the download's progress or error) without the install link.
- Agent detection: a 2.5 s process poll (shared with Codex, in
  [Agent host](../Tereditor.Plugins.Agent.Host/SPEC.md)) records an `omp` descendant of a tab's shell
  as an `omp` agent record and clears it when the process leaves; zombie (`Z`) rows are skipped. A record of another
  agent kind is left alone. The search does not descend through another tereditor app (process name `Tereditor.UI`/`tereditor`), so an agent in a nested tereditor's terminals never marks the outer tab; a tereditor run as `dotnet Tereditor.UI.dll` is not recognized by name. If an omp build runs under another process name (for example its runtime's), it is not
  detected; this is not verified against a real install.
- Air Gateway does not govern omp: Central serves Claude Code, Codex and Pi only.
- Shared with Pi: the pinned download and its host requests, the `--version` probe and the writing of owned files are in
  [Agent host](../Tereditor.Plugins.Agent.Host/SPEC.md); the Agent pane's first row (the badge and the reload button), workspace
  move and file opening, the start button, terminal ownership and the source part of the settings page are in
  [Agent UI](../Tereditor.Plugins.Agent.UI/SPEC.md). Neither plugin depends on the other. The Account tab names the model provider
  first: the chosen Model source's name, or "omp's own provider (built in)".
- Colored mark: while Agent icons is Colored, every omp mark is the gradient drawing `Ui.AgentDrawing("omp")` (pink
  `#f84fcc`, violet `#9362f4`, cyan `#00dbe4`, from the top left to the bottom right) in place of the plain mark: the
  mark of the oh-my-pi repository (MIT: the path of `OmpMark.tsx` in `packages/collab-web`, which is the plain mark's,
  and the gradient of its `tokens.css` in sRGB; omp.sh shows the same colors), kept as `assets/omp-color.svg`. It is
  bundled, so nothing is read from the network. One drawing serves light and dark themes; against white its cyan end is faint (about 1.7 to 1), its pink and violet about 3 and 4 to 1.
- Mark: the manifest icon is `asset:omp.svg`, omp's π mark from the omp.sh site header redrawn as one `currentColor`
  path, so Settings › omp, the plugin card, its Agent pane chip and omp terminal tabs (workbench and Projects)
  wear it. The launcher's icons and the start action draw it in a theme brush and follow theme changes; the kit's
  terminal glyph stands in until the asset is read, and a failed read is never remembered: it is retried (six
  attempts, a growing delay) and on the next glyph built, so no launcher icon keeps the stand-in permanently.

- Capabilities (extensions; facts read from omp 19.2.1's source, not this repository: `cli/plugin-cli.ts`, `extensibility/plugins/loader.ts` and `manager.ts`,
  `discovery/builtin.ts` and `helpers.ts`, pi-utils `dirs.ts`): the tab lists what omp would load for a launch in the workspace, read from files
  on the host off the UI thread. Listing starts no process, runs no extension code and reaches no network.
  - Profile: the one launches use. `tereditor` when the line gets `--profile tereditor` (MCP on, or a Model source), otherwise the one omp
    takes from the host's environment (`OMP_PROFILE`, then `PI_PROFILE` only when `OMP_PROFILE` is unset; an invalid name is the default).
    The tab names it ("Changes act on omp's "tereditor" profile…" or "…your default omp profile…") and the plugins folder. Each change
    carries the profile the tab showed, and the host refuses it when launches now use another.
  - Plugins: per plugins folder, `package.json` dependencies plus `omp-plugins.lock.json` plugins, each read from `node_modules/<name>`;
    only packages with an `omp` (or `pi`) manifest load; a lock-only entry counts only as a link. Off when the lock file says
    `enabled: false` or the project's `.omp/plugin-overrides.json` lists it in `disabled`. Folders: the profile's
    `~/.omp[/profiles/<name>]/plugins` (`$PI_CONFIG_DIR` renames `.omp`; on Linux and macOS `$XDG_DATA_HOME/omp[/profiles/<name>]` once that
    folder exists), and the project's `<dir>/.omp/plugins` of the nearest folder with `.omp`, else the Git root (a project plugin
    shadows a user one of the same name). Marketplace plugins come from each folder's `installed_plugins.json` and are listed by their
    `name@marketplace` id. Simplified against omp: discovery ceilings other than the home directory, legacy project folders and an
    agent folder moved by `PI_CODING_AGENT_DIR` are not followed.
  - Extension files: top-level `*.ts`/`*.js` files and folders (linked ones too) with an `index.ts`/`index.js` or a `package.json`
    declaring extensions, in the profile's `agent/extensions` and the workspace's `.omp/extensions` (not when the workspace is the
    home directory), plus the paths a `settings.json` `extensions` list names (listed only). `config.yml`'s list and the
    `disabledExtensions` setting are not read; the tab says omp loads the files unless that setting turns them off.
  - Changes run only on a click, on the host, one at a time (another is refused), canceled by the pane's Cancel (the process tree is
    killed): `omp [--profile <p>] plugin install|uninstall|enable|disable <target>` with the command launches use (the managed copy's
    program or the system command; refused while the managed omp is not downloaded), no shell, the target as one argument, stdin
    closed, the workspace as working directory, `NO_COLOR=1`, never `--force`. Install is bounded at five minutes, the others at 60 s.
    The pane shows omp's last twelve output lines (color codes removed) and the list read again. The runner is `AgentChanges` (Agent.Host),
    which Pi's package changes use too; the source rule is `AgentArgument.Valid` (plugin API) with omp's limits.
  - The tab uses the shared layout (`AgentCapabilities`, Agent.UI) with the `OmpExtension` prefix: "+" with Plugin… (the shared
    `AgentInstallDialog`), PLUGINS, EXTENSION FILES, and the profile, plugins folder and file notes at the foot. Pi's tab is built from the same parts; the differences that stay between the two tabs are listed in the Agent UI spec.
  - Install: the source the user types (npm package, `github:user/repo`, git URL, `name@marketplace`, or a folder, which omp links).
    UI and host refuse an empty source, surrounding blanks, control characters, more than 500 characters, and a leading `-` (omp's
    plugin parser drops such words, so `--force` would silently change the command). The confirmation ("Install this omp plugin?")
    names the source, the exact command, the profile and the plugins folder, and says omp downloads the plugin or links the folder
    and runs its code on this computer (Bun installs it, then omp loads its extensions to check them).
  - Uninstall, enable and disable take only an id the host lists again at that moment; only the profile's own plugins (and user-scope
    marketplace ones) offer them, enable and disable only with a lock entry. "Uninstall…" asks first; uninstalling a link removes only
    the link (checked with the real omp). Turn on and Turn off edit omp's records and ask nothing.
  - "Delete…" on a loose file asks first and names its path; the host deletes it only when it finds it again as a direct child of
    one of the two extensions folders. A file is deleted for good (plugins have no trash route on the host), a link loses only the
    link, a real folder is never deleted (its row says to remove it yourself).

Settings › omp shows the Model source control from Model providers as its first setting, above everything else (Plugin API `UiSlots.ModelSourceView`): the agent's own provider (default) or a provider the user added that speaks an API omp takes. With a provider chosen, Model providers writes `models.yml` in the `tereditor` profile with the key as a `!command` for the `provider-key` helper, and the launch line gets `--profile tereditor` (once, with or without MCP, also with a custom command; an agent launch contribution read as a signal). The profile's setup wizard switch is prepared as for MCP. The key is never in the line, and omp's credential database is never written. With none chosen or the plugin off, the line is the one omp builds itself. With that plugin off the page shows one hint line and nothing else changes. omp does not depend on Model providers; its manifest declares `agentRouting` (Anthropic, OpenAI Responses and OpenAI Chat through its models file).

## IDE context

An omp terminal tereditor starts gets the editor selection with each prompt, as Codex's `/ide` and Claude Code's IDE bridge do.
omp has no IDE protocol, so tereditor uses omp's extensions (omp 19.2.1's `src/extensibility/extensions/types.ts`): every launch
line tereditor composes (the launcher, the start action, Core's starts, the revive prefill and its fresh start) loads
`~/.tereditor/omp/ide/tereditor-ide.mjs` with `--extension` (not `--trusted-extension`, which turns off the user's own extensions).
The host writes that file atomically on activation and leaves it alone while it is current (`OwnedFile`); it is the same for every
launch and holds no address or token. Its path reaches the UI in `OmpStatus.IdeExtension`; a line built before the first status read
loads none.

- Address and authentication: the host gives every terminal `TEREDITOR_OMP_IDE_URL`, the plugin's route on the host's loopback
  server (bound to 127.0.0.1 only) keyed to the terminal's token (`TerminalToken`, valid until the terminal closes), the way Codex's
  status hooks report. The token is in the terminal's environment only: never on a command line or in a project file. It is per
  terminal, not per omp process: an omp started later in the same tab uses the same address. An outer tereditor's
  `TEREDITOR_*_IDE_URL` is stripped from an inner one's terminals (Terminals spec).
- The extension: at load it says hello (`GET <address>/hello`, 2 s bound), so the tab knows its omp has it. In the TUI omp may
  bind it only after the composer accepts input (omp's `startup-deferral.ts`); the hello still comes at startup, before the first prompt. On omp's
  `before_agent_start` for a prompt (not a revived subagent, not a subagent session: `ctx.agent.kind`), it reads the address
  (2.5 s bound) and, on 200, returns the text as one custom message (`customType` `tereditor-ide`, not shown in omp's transcript,
  attributed to the user). omp sends it to the model as a user message right after the prompt. With no address, a dead or hung
  host, a 404 (plugin off, unknown token) or any error it adds nothing; a prompt is never failed and waits at most 2.5 s.
- The route (`GET ide/<token>`): an unknown token is 404, any other method 405. A switched-off tab is answered 204 at once, before
  any app is asked. Otherwise it publishes `ideRequest` for the token's own workspace and tab; each app answers from
  `EditorContextTracker` (the state Codex reads: the active file editor and its last selection, a plugin document's standing
  selection included; an editor with no file gives nothing). A focused window wins at once, else the last unfocused answer after
  1200 ms; none is 204. Only the terminal's own workspace is ever read.
- The message: Claude Code's wording, so the model treats it as context that may not matter. A selection is
  `<ide_selection>The user selected lines A to B from <path>:` the text, then "This may or may not be related to the current task.";
  a selection that ends at a line start leaves that line out. Text that maps to no lines (a rendered preview) is dropped by the
  tracker, as for Codex, so the "this text in <path>" form `Format` keeps never comes from the app today. No selection is
  `<ide_opened_file>The user opened the file <path> in the IDE. …</ide_opened_file>`. Paths are relative to the workspace when inside
  it. The text is the editor's, unsaved edits included, as for Codex. tereditor cuts it at 20,000 characters with a note saying how
  long it was. This cap is new: Codex's bridge bounds only its whole IPC frame (8 MiB, over which the context is dropped), and Codex
  itself handles the text after that; omp would put all of it in the prompt. A `</ide_` inside the text or path is
  broken (`< /ide_`), so selected text cannot close its block.
- The chip: a terminal running omp shows the shared IDE context chip (`TerminalFacts.IdeContextChip`, the same words as Codex and
  Claude Code; chip kind `ide`). Each tab's switch lives in the host (`ideContext`, broadcast on `ideChanged`), on by default; it
  resets when the tab's omp leaves (seen by the 2.5 s process poll) or the terminal closes. The chip reads "IDE context on" only after the hello; before it (an omp
  started by hand, by a custom command that drops the flag, or before the extension loaded) it is off, disabled, and its tooltip
  says the omp gets no IDE context.
- Not covered: an omp started by hand gets nothing (no extension); started in the same tab within one poll of the previous omp's exit,
  its chip can still read on until the poll sees the change. A custom command gets the flag like any composed line, so it must take
  omp's flags. Only omp 19.2.1 is proven (print mode and the TUI); the lowest version with `--extension`, `before_agent_start` and
  `ctx.agent` is not known (the package changelog starts at 18.16.0): an omp without the flag refuses it, one without the event never
  asks, one without `ctx.agent` would also add the selection to subagents. Windows launches load no extension (the POSIX quoting
  would reach omp as part of the path), so Windows omp tabs get no IDE context. Turning the plugin off leaves the file; the route then
  answers 404 and running extensions add nothing.

## Not yet

Hook-based status (running/blocked/done), usage, tereditor's appended instructions (so no generated
instructions file) and skills, and a settings editor for omp's `config.yml` are out of this basic integration.

## Checks

`--omp` (gate cases `omp-host`, `omp-ui`): the managed omp against a fake Bun and a fake package (no network: source default, pinned package and entry, no download while only an earlier pin's copy is there, the settings and PATH of a run, `manager.json`, no start without them, install in the download folder, checksum refusal,
cancel, one shared download, earlier-pin replacement, version from disk, usability before the download, launch program output and arguments, the program kept as `omp` under a contribution, wizard switch and sign-in import through it, removal, detection of the managed Bun process); launch argv for profile (also with a model source's contribution), session folder, model, approval mode, advisor and
`--no-lsp` (and its omission), resume lines and Windows; context resolution with nested, cycle-safe, depth-limited
imports, shadowing, ignored code/e-mail tokens and offers; the profile MCP file; the setup wizard switch (set once, not again, skipped when setupVersion > 0, failures and hangs tolerated); the version probe against a fixture
`omp` and a missing one; zombie-safe detection; newest-session lookup; and end to end the
Early badge, version, notes, nested rows, an Add offer, the start action's argv and its right-click Continue and Resume lines (a menu render in both themes), the omp mark (not the terminal glyph) on the start action and an omp terminal tab, the sign-in import against a fixture
`omp` (data lands in the fixture profile, nothing else persisted, a failure shows a masked message) and the
missing-binary state. IDE context (`OmpIdeChecks`): the `--extension` word and its quoting, the extension file written once and replaced
whole, the message text (lines, one line, outside path, unmapped, open file, the cap, closing tags), and end to end the start action's
`--extension`, the terminal's loopback address with no token in argv, the chip off until hello then on, the open file, a plugin
document's selection, another workspace's selection not served, a wrong token (also for hello), POST, the cap, the switch off and on,
and 404 with the plugin off; no `--extension` on Windows. The opt-in `--omp-real` also runs the pinned omp 19.2.1 on Bun against a fake OpenAI-compatible provider
with a real terminal's address: the selection reaches the provider request beside the prompt. The
Settings › Plugins card badge is covered in `--plugins`.

`--omp-extensions` (gate case `omp-extensions`): against a fixture profile and a fake `omp` that logs its argv,
no network: the rows (off by lock file and by project overrides, link, non-omp package and bad names left out, marketplace id, loose file,
folder not deletable, link, project file, settings path), no omp started by listing, the profile choice and folders (environment order,
XDG, project folder), install argv as one word with no shell, refused option-like and blank sources, a stale profile refused, omp's error
without color codes, cancel kills the tree, the time bound, one change at a time, uninstall, enable and disable only for listed ids,
deletion of a file or a link only; and end to end the profile line, the rows and labels, the refused option in the add dialog,
the install confirmation (its words; Cancel runs nothing), the error shown, Cancel of a running install, delete and uninstall
confirmations, and Turn on. It renders the tab empty and with items to `artifacts/omp-extensions/`. Checked once by hand against the
real omp 19.2.1 in an isolated home: a folder install links it, the reader's row matches `omp plugin list --json`, disable shows as
off, uninstall removes only the link.

`--agent-resume` (`AgentResumeChecks`, shared with Pi): "Resume a session…" over both of omp's stores (omp's own and the per-launch folders),
the title line, the `-r <file>` lines, the already-open match, and the picker rendered light and dark to `artifacts/agent-resume/`.
