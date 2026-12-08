---
id: module-plugin-codex
type: module-design
status: active
title: Codex builtin
parent: group-plugins-agents
---

# Codex builtin

Originally ported from the former ThinkRail fork's Codex plugin (wire version 3; workspace naming and its
prompt/last-message report fields are removed).
Disabled by default. Host and UI communicate only through plugin contracts. Pi subscription
invitation is excluded by the tereditor product contract; a Codex chat component is not built yet.

## Acceptance contract

- The host persists the latest session model and effort from status reports and rollout turn
  contexts. Sparse reports preserve known choices for that session; a different session id starts
  fresh. Revival restores its recorded model and effort, replacing older launch overrides.
- Settings supplies optional model and effort defaults for new tereditor launches. Empty choices
  use Codex's defaults. Default effort is the shared agent level drop-down (Agent.UI `EffortPicker`):
  Default and the `model_reasoning_effort` values Codex's config docs list. Model uses `--model`; effort uses the per-launch
  `-c model_reasoning_effort="…"` override. Generic launcher selections, model presets and custom
  arguments take precedence without editing Codex's saved configuration or a running session.
  Unset defaults persist as empty strings so merged settings updates clear earlier overrides.
  tereditor wire version 6 covers this, the daemon extension and the writable-roots read below: mismatched host/UI halves stay dormant
  rather than having the older strict schema silently fall back to defaults.
- Settings › Codex has "Use the shared Codex daemon" (`SharedDaemon`, host state, default on). Off, every
  UI launch and revival adds `--no-daemon` (standalone). On, a launch attaches with `--remote unix://` only
  when the `daemon` method reports the daemon running at the CLI's own version; tereditor never starts,
  stops or restarts the daemon. A missing, stopped, mismatched, slow or unqueryable daemon falls back to
  `--no-daemon`, and the launcher menu's start shows an info notice with the reason. The `daemon` method runs
  `codex app-server daemon version` off the caller's thread with a 5 s timeout (the process is killed) and
  shares and caches its answer for 10 s. The launcher dialog's synchronous launch and the revive hook cannot
  wait, so they use the last answer (standalone before the first) and refresh it in the background. Revival drops
  an old `--no-daemon` or `--remote unix://` and re-decides; other `--remote` endpoints and a custom-argument
  `--remote`/`--no-daemon` are kept and not doubled. Windows has no Unix socket and always stays standalone.

- Codex fills the Agent pane (`AgentPaneRegistration` `codex`, owned by Codex terminals; the focused terminal is the session the tabs describe, through `Focus`) with the Context, Settings, Capabilities and Account tabs; the pane draws the switcher. Trust gates the
  project TOML layer; source provenance and shadowed values remain visible. Edits preserve comments
  and bookkeeping and reject changes beyond the requested leaf. Instructions follow override/base
  precedence and never overwrite existing files. External file access uses the generic plugin API.
  Each workspace retains its pane and selected surface; unchanged results preserve the body and local
  input/scroll state. The Account surface retains its control until an explicit account refresh.
- Where Codex draws OSC 133 marks itself (`TerminalPromptChanged` with `Foreground`, for a terminal whose agent record
  is Codex's), they set the status: a prompt mark Idle, a command mark Running; an idle mark leaves the hook's Blocked
  or Done. The shell's own marks around Codex and terminals without marks change nothing, and hooks keep reporting.
- Hooks install idempotently without granting trust. Status comes from lifecycle events; rollout
  facts carry actual token counts and update_plan records. Nested agents preserve the outer record.
- Launch and editable revival preserve quoting and supported options, refresh terminal MCP ownership
  and apply permission defaults. Both run as the terminal's program through the login shell, so nothing
  is typed (Host Terminals.SPEC, Terminal programs); Windows types the revival offer as before. The
  codex CLI (0.163.0) has no way to preassign a session id, so Codex keeps discovering its id from hooks
  and the rollout, and revival without one keeps `resume --last`. The host offers the revival and runs it only on
  Resume (Host Plugins.SPEC, Terminals); the hook's `Fresh` command is the same launch without `resume`. IDE slash commands submit Enter separately after 250ms.
  The embedded MCP server is registered as `tereditor`, matching Claude Code and the protocol identity.
  Revival replaces launcher-owned overrides under both the current name and legacy `thinkrail`;
  the existing `THINKRAIL_MCP_URL` environment contract remains compatible with running shells.
  Launcher MCP configuration always approves `set_title`, `spec_get`, `spec_graph`, `spec_grep`,
  `spec_validate`, `blueprint_check`, `lsp_navigate`, `lsp_diagnostics`, `lsp_status`, `lsp_code_actions`, `lsp_rename` and `lsp_format` for that session. Revival refreshes these overrides without
  accumulating them; disabling launcher MCP drops them. Other tools retain their configured policy.
  The launcher's right-click menu offers With custom arguments: Start passes the typed shell arguments
  to this run, Cancel starts nothing, and the last submitted arguments are prefilled during this app session.
  On Android, where nothing right-clicks, a tap opens that menu and Start Codex is its first item.
- The prompt appendix directs workspace creation through the host's `workspace_create` tool with a
  visible task description and encourages cleanup of the agent's own completed workspaces. Reuse a
  workspace the user already prepared; create another only for additional isolation or parallel work.
  When unrelated tasks or bug reports accumulate, suggest a subagent and separate workspace per
  independent task before processing the backlog sequentially, even in a session not started as an
  orchestrator. Explain the focused context and separate review benefits; delegation requires
  authorization and available subagent tools.
  Through the host's `core.workspace-emigrate` section it also describes `workspace_emigrate`: only on the user's
  explicit request for a new workspace and with certainty of never touching the original one, the agent may move its
  own tab into a workspace it created; the host relaunches it there through this plugin's revive hook (Codex's resume).
  See the [Workspaces SPEC](../Tereditor.Host.Core/Workspaces.SPEC.md).
  It also asks the agent to title its terminal's tab through the host's `set_title` when the task is clear;
  the first title also names an untouched generated managed workspace; manual names are preserved. Cleanup goes through the host's `workspace_delete`
  rather than `git worktree remove`, so Projects follows immediately.
  The appendix also documents the project's `.tereditor/workspace.toml` (schema, root-relative patterns, edit it when adding a shareable dependency or cache directory, effective for workspaces created afterwards).
  The appendix permits `shipping-a-pr` only when the user's prompt indicates pull-request work;
  a request to commit and/or push alone does not trigger the skill.
- POSIX UI launches carry the command-scoped `TEREDITOR_UI_LAUNCH=codex` marker even when MCP and
  the prompt appendix are disabled. Process detection records the launch origin independently of those
  settings and rechecks it when the process changes. It skips zombie processes (`ps` state Z), so an exited agent not
  yet reaped clears its record. Manual sessions show a persistent terminal notice:
  tereditor intentionally does not apply launcher settings, tools or the prompt appendix to typed CLI
  commands; the workspace launcher applies the user's settings. Existing hooks and separately configured
  MCP/IDE connections may still work. Unknown origins (including unavailable process inspection on Windows)
  are not labeled manual. Origin persists and crosses local/remote host state; status reports retain it.
- Instructions follow Codex's AGENTS.md discovery: the first non-empty `AGENTS.override.md` /
  `AGENTS.md` in `$CODEX_HOME`, then one file per directory from the nearest repository root down to
  the visible Codex tab's CWD, with `project_doc_fallback_filenames` appended; without a repository
  only the CWD counts. The pane describes the first shown Codex terminal (its process CWD, then its last
  hook-reported CWD, then the worktree), including a terminal visible beside the focused editor, under
  "Context of Codex in tab …" (the title wraps; the refresh button sits at the right end of that row, never on a row of its own; on the other tabs it floats at the right end of the tab's first row) with the directory, or "No
  Codex in tab …" / "No terminal open" with "Showing what a new session here would load". Files inside
  the worktree keep relative editor paths; others open by their registered absolute paths, and the
  external-file registry covers every live Codex tab's chain. Edits and creation offers stay
  workspace-scoped.
- **Tell Codex it is running in tereditor** defaults on for POSIX launches. Activation refreshes
  `<stateDir>/codex/thinkrail-prompt-codex.md` with the running build's text; it is generated, never the
  user's. The Context pane ends with the shared instructions view (Agent UI `InstructionSectionsView`): one
  entry with the PROJECT chip (and, while a prompted session is shown, the launch file's size and path) that
  and a muted count (`N sections · M off · Choose…`) opens a popup (flyout) of the sections Codex sessions in the workspace get, by source, each a compact checkbox with size and
  a summary disclosing its read-only text; ticking writes the project's `.tereditor/instructions.toml` disable-list through the
  host (`instructionsList`, `instructionsSet`, `instructionsChanged`; schema in
  [Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#agent-instruction-sections)). Nothing offers free-text
  editing: the file is rewritten on activation and before every terminal, overwriting hand edits, and opens read-only
  under tereditor's notice. A file edited under an earlier version is copied once to `thinkrail-prompt-codex.custom.md`
  before it is regenerated; the copy is never used or deleted, and the view notes it while it exists. Spec tools are suggested only when available and the project uses a spec graph;
  projects without specs require no spec workflow or unsolicited spec creation.
  The file describes tereditor's tools and the project's
  worktree folder (`TEREDITOR_WORKTREES_DIR`), like Claude Code's appended system prompt. Prompted launches also pass
  `-c 'sandbox_workspace_write.writable_roots=[...]'` (not `--add-dir`, which makes Codex exit with an error under a read-only sandbox; the override is ignored there, issue #59): the workspace's host-side scratch directory (`<state>/scratch/<project>/<workspace>`,
  created by the host, nothing inside the project) stays writable under Codex's workspace-write sandbox.
  Your own writable roots are kept: `-c` would replace the list in your `config.toml`, so the host reads
  `sandbox_workspace_write.writable_roots` from `$CODEX_HOME/config.toml` (`writableRoots`; a table, a dotted key or an inline table;
  at most 64 KiB; nothing else is read or logged) and the override lists your roots in their order, then the scratch folder.
  No file or no key means the scratch folder alone. The override is left out, and the scratch folder is then not granted,
  when the file is too large or cannot be parsed, when the key is not a list of strings, when the profile in use (`--profile` or
  the config's `profile`) sets its own `writable_roots` (how Codex layers profiles is not relied on), and when you already list the
  scratch folder. A launch made before the first answer arrives, such as the first click after startup, passes no override too.
  Project `.codex/config.toml` roots are not read. Revival strips the override with the rest and builds it again. Each terminal
  gets the file's text as the JSON string `TEREDITOR_CODEX_PROMPT_JSON`, which the launch line expands
  into Codex's additional `developer_instructions`; a launcher-supplied prompt continues the same
  string rather than adding a second override. Only these launches tag their inherited status URL with
  `thinkrail_prompt=1`, so the first hook records the fact in the agent's command; process detection
  also recognizes the injected header before hooks report. The Context pane shows the file as that entry,
  never as a separate file row. Revival strips the generated override and reapplies the current setting once;
  changing the setting never affects a running session. Windows keeps the launcher prompt alone.
- Workflow skills: activation copies `choosing-a-workflow`, `brainstorming`, `asking-user-questions`, `spec-graph`,
  `writing-specs`, `setting-up-a-project`, `importing-a-codebase`, `starting-a-new-project`, `shipping-a-pr`
  and `add-highlighting` to `$CODEX_HOME/skills/<name>/`, where Codex discovers a
  user's skills; there is no session-scoped skill root to point a launch at, so every Codex session sees
  them while the plugin is active. The text is the former ThinkRail fork's workflow skills and JetBrains ThinkRail's
  workflow and spec-graph skills as adapted in `src/Tereditor.Plugins.Agent.Skills`, the one source shared with Claude Code (see that
  plugin's spec for the adaptation); the fork shipped skills to pi only. `<stateDir>/codex/skills.tereditor-default`
  holds a SHA-256 stamp per installed file. A file matching its stamp is tereditor's: refreshed when the
  shipped text changes, restored when missing, removed when no longer shipped. An edited file is the
  user's and is never overwritten or removed, and a skill directory whose `SKILL.md` tereditor never wrote
  is left whole. Disabling the plugin removes the unedited files and the directories that leaves empty.
  The disposer cannot tell disabling from host shutdown, so the files may also go when the app quits and
  return on the next start; a second running host is not considered.
- The Account tab starts with a Provider row (`Account.Provider`, shared with Claude Code and Pi): the chosen Model source's name, or "OpenAI sign-in (built in)" when none is chosen. Air Gateway's launches read "JetBrains (Air Gateway)". `CodexChecks` `--codex` runs `AccountProviderChecks`.
- While another plugin governs Codex launches (an `Account` on its launch contribution, Plugin API H18; Air Gateway, with Codex's Model source set to JetBrains (Air Gateway)), the Account method returns that source's account instead and never starts the OpenAI account read or `codex app-server`; the tab shows the source's identity, credits and refill time, or its actionable problem. Ungoverned launches are unchanged. The terminal fact chips show session token totals and the plan, not vendor quota, so they are unchanged.
- App-server and IDE bridge messages are built as JSON nodes, and the configuration, rollouts and skills stamp file
  use the plugin's own source-generated metadata, never reflection; the bytes are those the reflection serializer
  wrote for the same shapes (the IDE context keeps its camel-case names). `config.toml` is read through generated
  Tomlyn metadata for the untyped table, with the meaning the reflection reader gave it (`--project-toml`).
- Account and model reads use retained bounded app-server connections. Failures invalidate children
  and pending requests; disable and command changes stop descendants. No credential cache is saved.
  POSIX app-server launches enter a private session/process group through a plugin-owned exec helper.
  The host sends TERM to that group, then KILL after one second, including after the leader crashes.
  The helper ships beside the host assembly; Windows retains process-tree termination. Acceptance
  covers normal stop and leader exit with a descendant that ignores TERM, without using a shell to
  interpolate the configured executable or its arguments.
- IDE v0 IPC owns or joins a router, isolates workspaces, rebases subdirectories, requests fresh
  frontend editor snapshots and rejects unsupported versions. Unavailable frontends time out.
- File drops on an active, held terminal insert file/folder references without submitting the prompt.
  The plugin formats paths relative to the agent's working directory and quotes spaces/control characters;
  the workbench supplies host paths and uploads client-local files for remote sessions.
- UI lifetimes preserve status, selection, terminal focus and per-session model choices. File attach
  is relative to reported cwd without Claude's @ prefix. Static layouts use compiled XAML.

## Current implementation and remaining gates

The registered launcher supplies fresh Codex glyph controls at the consumer's requested size and
theme tint, retaining its own asset reader across plugin boundaries. SVG tint resolves on
attachment and follows theme changes, including for glyphs created before a theme is applied.

Instruction-context template acceptance preserves the fork's three missing-file offers, the summed
byte count, ordered instruction rows, user/project scope, full source-path tooltips and source links
that open the reported relative path. Offer creation still opens project files and refreshes the
snapshot. The offers, heading and instruction rows are the shared Agent UI Context list (`AgentContextList`), so
they look as Claude Code's do; C# supplies snapshot values and callbacks. Offers for files that exist are not drawn. Sizes stay bytes, since Codex reports no tokens.
Capability templates preserve hook installation/trust messages and the install action, each configured
MCP server's target, scope and source link, and the launcher's own MCP explanation. Static geometry
and fixed copy belong in compiled XAML; installing hooks still refreshes the host snapshot.

Recovered contract/host/UI draft is registered with its asset and Tomlyn2.10.1 dependency. Shared
setting calls are adapted to the current kit. Shared account rows and usage windows now use compiled
XAML in the kit. The settings section, pane header/navigation, instruction offers/totals/rows and
capability frames also use compiled XAML. Context checks cover all three offers, override precedence,
user scope and external source links; capability checks cover installation, manual trust and configured
MCP targets/source links. Configuration value cells, row actions, the trust line, the no-match line, notices and the terminal
accessory row (the model-and-effort chip, slots for the kit's usage/plan/IDE/attach chips) are
compiled frames too; the kit's shared setting rows and chips stay kit-owned. The settings list reads as words like
Claude Code's (`CodexSettingsSurface`): a top-level key is a row under its hand-written title (`CodexSettingsSurface.Titles`, by documented key, only where Codex's public
configuration reference describes the key and a plain title says more than the key: "Command run on notifications";
the words come from that description, never from a guess at the key's meaning) or, with none, under its exact key in the code font with no second line, a table (`features`, `tui`) or a named family (`profiles.<name>`, `projects.<path>`, every
documented `<name>` table) is one block with a compact line per key (the profile's name, the project's folder with `~`,
then the field), enum values read as words ("On request", "Workspace write", "Trusted"), booleans On and Off, lists one
item per line, with no quotes or brackets. The exact key stays the row's tag, tooltip and Copy key, the filter matches
it as well as the words, and a title never has the key's words (`--setting-words` fails on one). Settings observers restart on remount, with host changes both while detached and after
reattachment covered by WebSocket RPC checks.
The terminal-driving per-session model picker is retired for the same reasons as Claude Code's (screen-scraped, no
authoritative live source). The row declares its kinds to the strip's gear menu under the shared agent ids (`model` for the model-and-effort chip, `usage`, `plan`, `ide`, `attach`), tagging the slots, so a kind hidden there is hidden here too. The terminal shows ONE model-and-effort chip (unlike Claude's two): `TerminalFacts.OpenerChip` in Agent.UI owns the look, the tooltips, the disabled-while-Running rule and the accessible name. It reads `gpt-5.5 · high` from what Codex last reported (the model; `CodexStatusPush.Effort`: the hook payload's `reasoning_effort`/`effort`, else the rollout turn context's effort; kept across sparse pushes), omits the effort while unknown, and reads `model` before Codex has reported anything, so it is always present. Its tooltip is "Change model and effort (/model)" plus the reported value. Codex has no separate effort command, so a click only opens Codex's own `/model` picker: `CodexTerminalCommands.SubmitAsync` types `/model`, then Enter separately, and
the terminal is focused; tereditor never picks a model. The click and the `/ide` chip first read the screen tail and `PromptGuard.Classify` with Codex's `›` glyph and example prompts (`CodexTerminalCommands.Prompt`): a draft refuses with "Clear the prompt first: it holds a draft.", no recognisable prompt (including an open `› 1.` picker) refuses with "Not at the prompt.". The accessory also registers the tab as an `AgentPrompts` target (Agent UI kit spec) while Codex runs there, with `CodexTerminalFacts.InputStatus` over the status (Blocked is a dialog), so an Agent UI button press is sent with Enter only at an idle, empty prompt. Codex draws no box border, so a draft whose first line is empty is not seen; the session-start automatic `/ide on` is not guarded. The chip is disabled while the session is Running. The `/ide
on|off` entry uses the same submit under a `HoldInput()` hold released on every outcome. `--codex` covers the typed
bytes and the release with a fake terminal, and the E2E clicks the chip against the command-input fixture.
The earlier descendant snapshot teardown passed its resistant-child regression. Its replacement
uses a private POSIX process group, with new leader-crash and immediate-stop regression cases.
The .NET build and focused account/configuration/IDE/UI checks pass with that replacement, including
the leader-crash regression. The helper copies transitively beside the checks executable; macOS
compilation follows the requested arm64 or x64 RID with separate native caches. Published placement
and teardown remain to be verified. Account and usage controls carry the upstream licenses.

Focused `--codex` logic and real WebSocket RPC UI checks pass: skill installation (idempotent, edits and the
user's own skills kept, refresh, removal on disable), account, configuration edits/external files,
context offers, IDE request/reply, launcher options, session-only model selection, lifecycle badges,
separate IDE submission, rollout usage and plan. Raw terminal fixtures own their mode and read through
libc so .NET's console reader does not restore canonical input. The model menu retains its trigger
while the catalog arrives and refreshes an open menu when choices change.

The editor state behind the replies is Agent UI's `EditorContextTracker`, which omp's IDE context reads too.
IDE context replies follow the fork's one-reply-per-frontend model as closely as one app context allows:
the active window answers for its workspace and is focused only while the app is; when the active window
shows another workspace (or Home), a background window showing the requested workspace still answers
unfocused, so the host's 1200 ms fallback finds it. Open tabs are the union of every window's editors for
that workspace, where the fork lists only the answering frontend's. The fork's "ChatGPT in Pi" subscription
notice is not ported because Pi is out of scope.

A live status push that settles a terminal blocked (`PermissionRequest`) or done (`Stop`) asks core for
an away notification through `NotifyAttention`, worded by the shared `AgentAttention` ("Codex needs
you", "Codex finished", scoped to the reported CWD's folder). Codex has no failed status, its hooks
carry no summary, and `Interrupt` settles idle, so a canceled run stays silent. The fork's Codex plugin
raises no desktop notification; this follows its Claude Code plugin so both agents behave alike.
`--notifications` covers it with injected pushes and a recording notifier.

Full source-to-draft audit, reactive Start work presentation, editor reload, Windows IPC, native/published/full-suite
gates remain open. The actual fork index exposes reactive launcher models despite stale prose saying otherwise.
Private protocol fixtures do not establish compatibility with an installed real CLI.

## Shared agent presentation

Account and terminal fact, usage, plan, picker, attachment and IDE-toggle components
come from `Tereditor.Plugins.Agent.UI`. The plugin adapts its own contract values and
retains all provider state and commands; generic settings controls remain kit-owned.

A Codex terminal tab's menu offers Copy session ID (Plugin API W26) while the host's agent record carries the session id
Codex reported; it copies that bare id and is hidden otherwise.

Start work passes host image paths through the launcher options to `--image`, shell-quoted separately from the prompt. The first agent task title names an untouched generated managed workspace through `set_title`.

IDE snapshots include selected diff files as read-only editor context. Continuous Changes uses the selected file within its owner tab; source-side paths, ranges and selected text are retained while the terminal has focus, and closing the owner forgets them. An empty Changes review does not invent a file context.

Context labels delimit the active tab name with quotation marks, including the no-session fallback, so it is distinct from the explanatory sentence.

## Language tools

The prompt appendix directs navigation and post-edit inspection through `lsp_navigate` and
`lsp_diagnostics`, with `lsp_status` for initialization and recovery. Every call carries the edited
workspace, including delegated agents inheriting the parent's MCP connection. Delegation passes
that path and the inspection instructions. Launch and revival approve these three tools for the session.

Capabilities explicitly lists `lsp_navigate`, `lsp_diagnostics` and `lsp_status` under the injected
thinkrail MCP server, states whether new-launch MCP is enabled, and explains workspace/subagent routing.
Its guidance follows the [workbench’s LSP configuration guidance](../Tereditor.UI/SPEC.md#language-intelligence).
The Windows launcher limitation is explicit; this description does not claim a live connection.

Agent instructions request `lsp_diagnostics` with `paths` for every edited file or
`scope: "workspace"` for project source files, including unopened files. Agents must inspect
per-file checked/pending/skipped/error coverage; scans use running servers only.

Agent guidance explains discovering language servers and explicitly starting each needed server through MCP before mixed-language diagnostic scans, while respecting disabled settings.

System instructions prefer LSP over grep for available semantic navigation, advertise hover,
qualified symbol outlines/body reads and paged source excerpts, and prefer edited-file diagnostic
scans. Text search remains available for strings, configuration, unknown owners and incomplete
or unsupported semantic results; delegated agents are told to write the workspace path, the `workspace` rule and the LSP guidance into the subagent's brief (a subagent inherits the MCP connection, not the prompt). Agents start any language server a task needs without asking, unless language services are disabled.

The system prompt advertises workspace LSP configuration inspection, save and targeted restart,
including library settings and clangd compiler configuration. Saved configuration is visible in
the workspace LSP pane and copied independently from Default for new workspaces.

A separate paragraph of the system prompt documents the project's `.tereditor/language.toml` (portable
server options shared through the project; see the [language services](../Tereditor.Host.Core/Language/SPEC.md#project-language-file)
spec): agents edit it directly, keep comments and unknown keys, and put no host paths or secrets in it.

The instruction text is composed from the host's and the enabled plugins' prompt contributions (Plugin API H20, `PromptTexts`): the plugins' tool items ahead of the text above, and sections after it. The Code Intelligence paragraphs (`lsp_*` tools and `.tereditor/language.toml`) are the host's own text, contributed by the host as a section after this file's text only while language services are enabled. The file is rewritten on activation and for each started terminal, so toggling a plugin, that setting or a project section reaches the next terminal. The Code Intelligence section is composed per workspace: it names only that project's language servers (at most four, ranked by file count from the language pane's bounded census, with their ids for `lsp_status retry`), says that `lsp_status servers` lists the others instead of listing the catalog, and gives examples on a real type, member and file of the primary language (picked from the file names most files share, read without starting a server). The census runs in the background and is cached per workspace (in memory and under the host's language storage); a launch never waits for it, so a workspace's first session gets the generic text and later sessions the project's. Without a workspace (the shared file) the section names no server and uses placeholder examples. Each terminal's `developer_instructions` carry its workspace's composition, less the sections its project turns off.

Agent LSP guidance prefers qualified outline queries over guessed positions, dependency scope and
bounded source retrieval with the returned URI/source provider. Reuse warm sessions and poll import
readiness; retain text-search fallbacks for incomplete or unsupported semantic results.

tereditor prompt appendices carry the tool guidance enabled plugins contribute (Air Context's context_search/status/index paragraph while that plugin is enabled), then LSP for known symbols/current drafts. Launch commands preapprove the three Air Context tools through the terminal-local MCP override whether or not the plugin is enabled, since the override names tools and the plugin may be turned on later; global Codex configuration is unchanged. The Air Context plugin triggers indexing only for recognized UI-launched agents.

Revival removes and regenerates the three Context approval overrides with the existing tereditor MCP flags, so repeated resumes cannot accumulate them.

Generated MCP flags use shell continuation lines below the canonical PTY input limit, preserving individual overrides. Revival recognizes those standalone continuations; initial agent launch does not depend on the shell entering raw input mode first.

The prompt file is composed from the template and the enabled plugins' tool guidance (H20) on activation and for every terminal the plugin
starts, so a plugin turned off leaves nothing in it. The Air Context paragraph is the plugin's own.

Settings › Codex shows the Model source control from Model providers as its first setting, above everything else (Plugin API `UiSlots.ModelSourceView`): the agent's own provider (default) or a provider the user added that speaks the OpenAI Responses API. The choice is recorded by Model providers, which adds `-c model_provider` and `model_providers.tereditor-<id>.*` overrides to new Codex launches (its SPEC, Codex launch seam); the key is read by Codex through the `provider-key` helper, never put in a launch word. With that plugin off the page shows one hint line and nothing else changes. Codex does not depend on Model providers; its manifest declares `agentRouting` (OpenAI Responses through configuration overrides).

## Launch contributions

Other plugins may contribute a wrapper, variables or arguments to this agent's launch (Plugin API W22 and H18). The
launcher, its start action and right-click flags, the Create-workspace and Project Home starts, and the host's revive
offer all pass the executable word of the command through `AgentLaunchComposition.Apply` for agent id `codex`, so a
contribution reaches every new or revived terminal. A custom command that is not the `codex` executable is never
rewritten, and a disabled contributor changes nothing.

The launcher is unavailable when another plugin's launch contribution is blocked (its reason is shown) and, once the host
reports that the configured command is not found on `PATH` (`installed`, Plugin API `AgentExecutable.Probe`), with
"codex was not found on PATH. Install Codex, then try again." A command line the probe cannot read leaves it available. The host
repairs `PATH` from the login shell at startup, so the probe sees what a terminal gets.

The appendix is strict: it says an agent MUST use `lsp_navigate` for symbol questions before grep or whole-file reads, MUST run
`lsp_diagnostics` with `paths` on every edited file before declaring done (a build is no substitute), and CAN and MUST start any
missing or stopped server itself through `lsp_status` catalog/retry without asking the user, waiting while it initializes; only
user-disabled settings are respected and reported. A delegating parent MUST put the workspace path, the `workspace` rule, these
rules and a requirement to report its `lsp_navigate`/`lsp_diagnostics` call counts into the brief, and MUST reject a report with
none for code work. Air Context's paragraph (only while enabled) adds MUST `context_search` first. `PromptChecks` asserts these
phrases in both agents and their absence with the feature or plugin off.

Agent detection never descends through another tereditor app (`Tereditor.UI`/`tereditor` process): a Codex in a nested tereditor's terminal does not mark the outer tab. The poll is shared with omp, in [Agent host](../Tereditor.Plugins.Agent.Host/SPEC.md).
