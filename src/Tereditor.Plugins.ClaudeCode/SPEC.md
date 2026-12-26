---
id: module-plugin-claude-code
type: module-design
status: active
title: Claude Code — configuration, IDE bridge and terminal status
parent: group-plugins-agents
depends-on: [module-plugin-api, module-plugin-ui-kit]
references: [submodule-host-plugins, submodule-ui-plugins]
tags: [plugins, claude-code]
---

# Claude Code

This plugin integrates the external Claude Code CLI. A launch is presented either as that terminal program or, in chat mode
(below), as a conversation over the CLI's own headless protocol. It is disabled by default.

## Boundary

The root project owns the manifest, typed contract, configuration records and status vocabulary.
Host references only that contract and the plugin host API. UI references the contract, UI API and
shared kit. Neither half imports a host service or app implementation. Core composes the builtin
host; the app composes the builtin UI. Assets publish under `plugins/claude-code/assets`.

The generic plugin call, addressed event and keyed state transports carry this contract through
direct calls or WebSocket RPC. Claude Code's own IDE protocol remains an authenticated loopback WebSocket
MCP server: replacing it with the host RPC protocol would break the external CLI's protocol.

The prompt appendix directs workspace creation through the host's `workspace_create` tool with a
visible task description and encourages cleanup of the agent's own completed workspaces. Reuse a
workspace the user already prepared; create another only for additional isolation or parallel work.
When unrelated tasks or bug reports accumulate, suggest a subagent and separate workspace per
independent task before processing the backlog sequentially, even in a session not started as an
orchestrator. Explain the focused context and separate review benefits; delegation requires
authorization and available subagent tools.
Through the host's `core.workspace-emigrate` section it also describes `workspace_emigrate`: only on the user's explicit
request for a new workspace and with certainty of never touching the original one, the agent may move its own tab into a
workspace it created; the host relaunches it there through this plugin's revive hook (`--resume <id>`). See the
[Workspaces SPEC](../Tereditor.Host.Core/Workspaces.SPEC.md).
It also asks the agent to title its terminal's tab through the host's `set_title` when the task is clear;
the first title also names an untouched generated managed workspace; manual names are preserved. Cleanup goes through the host's `workspace_delete`
rather than `git worktree remove`, so Projects follows immediately.
The appendix also documents the project's `.tereditor/workspace.toml` (schema, root-relative patterns, edit it when adding a shareable dependency or cache directory, effective for workspaces created afterwards).
The appendix permits `shipping-a-pr` only when the user's prompt indicates pull-request work;
a request to commit and/or push alone does not trigger the skill.

POSIX UI launches carry the command-scoped `TEREDITOR_UI_LAUNCH=claude` marker independently of
the prompt and agent-view settings. Process detection records the launch origin and rechecks it when
the process changes. A manual session shows a persistent terminal notice explaining that typed CLI
commands do not get tereditor's launcher settings, tools and prompt appendix, with the
workspace launcher offered as the way to apply them. Installed hooks and independently configured
MCP/IDE connections may still work. Unknown origins, including unavailable environment inspection
on Windows, are not labeled manual. Origin persists and crosses local/remote host state; hook reports
retain it. A revival is tereditor's own launch and always carries the UI marker, whatever origin the
revived session had, so a revived session is never labeled manual. It also reapplies the current
agent-view setting, which the process table the command is rebuilt from does not hold.

Hook reports persist the session's latest model and effort, including fact-only model switches.
Revival uses those recorded choices rather than the defaults for new launches and replaces any
older model/effort flags in the recorded command. Sparse reports preserve known choices; a different
session id starts a fresh set of choices.

The launch command setting may start with `NAME=value` words, then the executable and its own arguments; single and double quotes group words and no shell reads it. One parser (`ClaudeCommandLine`) feeds every use. The terminal launch line keeps the assignments in front of the executable (rewritten as `set` or `$env:` for Windows shells). Every background run of the binary (auth status, version, usage, permission modes, plugin and marketplace commands, `mcp list`, context reads) sets them as process variables, and the chat uses the executable, its arguments and the variables. Names starting with `TEREDITOR_` or `THINKRAIL_` are ignored. When a variable is set twice, the setting loses to another plugin's launch contribution (for example the Air Gateway), and both lose to tereditor's own variables. Subcommand runs use the executable and variables only, never the setting's own arguments.

Every session tereditor starts has the CLI's built-in `EnterWorktree` tool denied, because tereditor has its own `workspace_create` tool and two ways to make a worktree would confuse the agent. The launch adds `--disallowedTools=EnterWorktree` (one place: `ClaudeToolPolicy`) to the terminal line (every preset: new, continue, resume, fork, the launcher's prompt runs), the chat child's arguments, and the context baseline run (so the measured tool list matches the session). The user's settings files are never written, and the settings browser marks `permissions.deny` as set by tereditor (`ClaudeLaunchOverrides`). The CLI joins repeated `--disallowedTools` flags, so the denial merges with the user's own; it is left out when the setting's or the caller's words already deny the tool, or give a `--tools` list that omits it. Provider wrappers add their own `--settings` and need nothing more.

Settings supplies optional model and effort defaults for new tereditor launches, passed with
`--model` and `--effort`. Empty choices use the CLI's defaults. The default model field is a free-text box that opens a drop-down of five basic aliases (`fable`, `opus`, `sonnet`, `haiku`, `opusplan`, each with a short description) when clicked or focused (`ClaudeLaunch.BasicModels`; the longer `ClaudeLaunch.ModelSuggestions` feeds the `model` chips of the settings.json composer). It saves exactly what was picked or typed on Enter, focus loss or closing the list; blank means the CLI's default. Default effort is the shared agent level drop-down (Agent.UI `EffortPicker`): Default (the CLI's own setting) and `ClaudeValues.EffortLevels`. Generic launcher selections and
workspace-launcher arguments take precedence over these defaults without editing Claude's saved
configuration or a running session.
Settings also holds a default permission mode, mirroring Codex's default permissions mode: a chosen
mode adds `--permission-mode <mode>` to every tereditor launch (workspace launcher and generic
launcher); the empty "Claude Code's default" omits the flag so `permissions.defaultMode` in the
user's `~/.claude/settings.json` (named in that entry's label when set) decides. The workspace
launcher's right-click Permission mode submenu picks a mode for one run, replacing the saved one,
or omits the flag with its default entry; a `--permission-mode` or `--dangerously-skip-permissions`
in the run's own arguments wins over both. The modes are the `choices` of `--permission-mode` in
`claude --help`, probed on the host once per executable (`permissionModesGet`) and kept for the
process; an unreadable help is not cached and yields the fallback default, acceptEdits, plan, auto,
dontAsk, bypassPermissions. A saved mode the CLI no longer lists stays offered. `bypassPermissions`
is labeled dangerous in the danger color in both places, and Settings turns its note into a
warning while it is the default; like Codex's full-access sandbox it needs no confirmation.
Revival keeps the mode in the recorded command (`--resume` accepts the flag). The running terminal
does not show the mode, as Codex's does not.
Settings likewise holds a "Claude in Chrome: always enable" switch (`--chrome`); off omits both flags.
The right-click menu's Chrome toggle adds `--chrome` for a run, or `--no-chrome` while the setting is
on. Arguments of the run's own win. Revival keeps the choice from the recorded command, and the
terminal shows a Chrome chip read from that command.
Tereditor has no advisor setting and never passes `--advisor`: an `advisorModel` in Claude's own settings is Claude's business, left untouched.
Unlike other plugin settings, `ClaudeCodeSettings` and the saved chat records (`ChatRecord`) drop unknown keys instead of refusing them, so an older profile's `advisor` key is dropped silently and the rest loads.
The terminal's chip row reads, left to right: folder, model, effort, IDE context, then the conditional Chrome chip and the plan, then spending (the `↑in ↓out` usage chip) and attach file (`ClaudeTerminalAccessory.RowOrder`; absent chips are skipped). While the tab runs Claude the row declares all eight kinds under the shared agent ids, so the strip's gear menu lists them even before a chip appears, and a kind the user hid there stays hidden. Environment chips are their own row below. The model and effort chips are plain text with no leading icon (the Claude mark stays on the tab and launcher only); the Chrome chip reads lowercase `chrome` and leads with the kit's `chrome` icon (12 px, muted); the other chips are unchanged.
Code mode (`CLAUDE_CODE_EXPERIMENTAL_CODE_MODE`, Claude Code 2.1.335, experimental). Settings has a "Code mode" switch (`ClaudeCodeSettings.CodeMode`, off) and
the launcher menu an item that starts one session in it. New sessions get `CLAUDE_CODE_EXPERIMENTAL_CODE_MODE=1` in the environment of that one
launch (after the command setting's own assignments); the user's Claude settings file is never written. A value the launch command, the host's
environment or the `env` block of `~/.claude/settings.json` already holds is the user's: the switch shows it and is disabled, and new launches pass
nothing (`CodeModeEnvironment.Configured`, read through `PermissionModesResult`). The mode is per session, because Claude Code refuses to resume a
code mode session with code mode off: "This session was started in Code Mode (experimental), which is off, so it can't be resumed." (terminal), or in
a headless run "…which is off in this run, so it can't be resumed. To resume it, set CLAUDE_CODE_EXPERIMENTAL_CODE_MODE to 1 in the env block of
--settings". The reverse is not an error: resuming an ordinary session with it on prints "Code Mode is on, but this session isn't using it, so it
continues with the ordinary tools". Claude Code writes `{"type":"repl-mode","replMode":true|false,"sessionId":…}` lines to the session file (last
one wins; a session that never used code mode has none). Tereditor keeps the mode in `TerminalAgentRecord.CodeMode` (set when the process poll
sees the claude process, from its own environment, else the user settings `env`; kept where the environment cannot be read) and in
`ChatRecord.CodeMode`. A record without the field is off. Revival, resume and continue use, in order: the session file's own line
(`AgentResume.SessionCodeMode`), the record, off. They set the variable to 1 or 0 outright and never read the setting; Start fresh is a new session
and follows the setting. The launcher looks up the newest session or a named id on the host (`sessionMode`) before building `--continue` or
`--resume <id>`; the bare `--resume` picker is chosen inside Claude Code, so it follows the setting. A chat child is headless: it gets the variable
in its environment and, when on, `--settings '{"env":{"CLAUDE_CODE_EXPERIMENTAL_CODE_MODE":"1"}}'` (the only place a headless run reads it); a launch
that already has a `--settings` (the command setting, a model source's settings file) is refused with a plain reason, since two may not merge. A new
chat records the mode at creation; a chat that resumes or forks takes the session's own. Claude Code itself refuses code mode with an API key
helper, a gateway, or some policies; then the session runs with ordinary tools and still records the mode it was asked for. A Windows host revives
a terminal as typed text and sets no variable there. Verified against the 2.1.335 bundle and headless runs; a live code mode session was not run.
In chat, the code mode tools draw as script cards and wait rows (Chat spec, "Script cards and wait rows"). `ChatFolder` marks a `REPL` call `Script` and a `Poll` call `Wait` (`CodeModeOutput.DisplayOf`) and reads the whole result before it is cut. A REPL result is `<repl-output eval="N" …>` with `<log>` lines, a `<result>` or an `<error>` (its stack after `REPL error stack trace:` or the first `at` line), and a first child naming the tools used (a `tools…` tag holding a comma list); or the receipt `(dispatched #N)`. A Poll result is `<event nonce="…" kind="…" at="…">` elements closed by `</event nonce="…">` (a plain `</event>` is read too): `repl-eval` (the same children; it settles the card that dispatched #N and the event names that card), `repl-status`, `task-notification`, and host-declared kinds whose body is one JSON object; a kind with `user` in it is the user's. `<system>` lines and any other text are kept as notes. `&lt;`, `&gt;`, `&quot;`, `&#39;` and then `&amp;` are decoded once. Events delivered as a message between turns (text starting with such an event) become an "Events" wait row, never a prompt. The shapes come from the Claude Code 2.1.348 bundle's strings: code mode refuses to start in a cloud session ("not in cloud, remote, or prewarmed sessions"), so the fixture `tests/Tereditor.Checks/Fixtures/claude-code-mode/session.jsonl` is rebuilt, not recorded. Nested calls a script makes have no tool_use blocks and are not invented; only the tools line is shown.

Unset launch defaults persist as empty strings so a merged settings update can clear an earlier override.
The manifest's wire version (9; 9 added `signIn`; 8 added the `toolsChanged` channel, on which the Capabilities tab reads the tools again) rises with the settings and contract shape: the strict settings schema would make an
older UI half fall back to defaults, so mismatched host/UI halves stay dormant.

## Chat mode (host)

The `Mode` setting (Terminal by default, or Chat) says how a tereditor launch is presented; the host serves chat whatever
the setting says, and the view chooses by it. Settings › Claude Code shows it as the Presentation cards (`ClaudeMode_Terminal`, `ClaudeMode_Chat`)
of the shared `PresentationChoice` (Agent UI), which Pi's page uses too. The wire is `ChatContract` (in `Tereditor.Plugins.Chat`, merged into `ClaudeCodeContract`): items, a header, three push kinds on the keyed `chatUpdates` state channel (workspace id and chat id), and the
methods open, snapshot, send, interrupt, close, set model, set permission mode, set effort, answer, rewind, fork, stop task,
item detail, sessions and files. Chat mode drives Claude Code over its stream-json protocol, as the official VS Code
extension does. The host half lives in `Host/Chat`. Messages to the CLI are built as JSON nodes and the host's other JSON
(settings files, hook reports, the panes' JSON text) uses the plugin's own source-generated metadata, never reflection;
the bytes are those the reflection serializer wrote for the same shapes.

Process. A chat's child is `claude --output-format stream-json --verbose --input-format stream-json
--include-partial-messages --replay-user-messages --permission-prompt-tool=stdio`, plus the settings' model, effort,
permission mode, Chrome and appended prompt file, the bundled plugin directory, and the session flags below. It
runs without `-p`, the way the Agent SDK starts the CLI: stdin, stdout and stderr are pipes, and the CLI reads a non-terminal stdin as a headless run. `claude --help` still says the stream-json flags "only work with --print", so this rests on that auto-detection, which is not a documented contract; a CLI release could change it. Never give the child a terminal stdin, or it starts the TUI (`--claude-chat-host` asserts no `-p`/`--print` and a piped stdin). It
gets the environment a terminal launch gets (the prompt file, scratch and worktree directories, `CLAUDE_CODE_SSE_PORT` for
the IDE bridge, `TEREDITOR_UI_LAUNCH=claude`, `THINKRAIL_MCP_URL` bound to the chat) and every other plugin's
launch contribution (wrapper, arguments, environment) composed as `AgentLaunchComposition` does for a command line; the
hook plugin's status URL is blanked because the chat reports its own status. The IDE bridge serves terminals only: a headless chat child does not reach it. Probed against the
real CLI (2.1.310): a `-p` child ignores `CLAUDE_CODE_SSE_PORT` plus the lock file, with or without `--ide` or
`CLAUDE_CODE_AUTO_CONNECT_IDE`; `--mcp-config` with a `ws-ide` entry (the type in the CLI's config schema) is skipped with
"unknown MCP server type"; and the `mcp_set_servers` control request answers "IDE transports are registered by the CLI
itself". So in chat mode open-diff, diagnostics and selection do not travel the bridge; a chat's edit and write cards carry
`FilePath` for the view to open the diff itself, and the permission request is the approval point. The bridge's
workspace placement is not extended to chat children. Stdout lines are read and stdin written off the UI thread (one serialized
writer); stderr becomes warning notices. Off Windows the child starts behind a setsid launcher
(`tereditor-claude-process-group`, built from the Codex plugin's `process-group.c`), and closing stdin, then SIGTERM and
SIGKILL to its group, ends it and anything it started; Windows kills the process tree.

Folding. One folder turns messages into the ordered, id-keyed item list, live and from a transcript alike. Streamed partials
and the complete message of a block meet in one item (the nth block of a type in an API message), tool calls are keyed by
their `tool_use` id, and `parent_tool_use_id` becomes `ParentId`. A tool item carries a one-line summary, the file path of an
edit or write, its state, and output cut at `ChatContract.OutputLimit` with the whole text served by item detail. The
`task_started`, `task_progress`, `task_notification` and `task_updated` events become header tasks and the starting call's
`TaskId`, `TaskStatus` and `TaskSummary`. A Workflow or Monitor call is a dedicated card: the title is the `name` argument else the script's literal
`meta.name`, the open card lists `meta.description`, `meta.phases`, args, resume, script path and task id, the script is the collapsed IN row, and the status
follows the task (a monitor's line reads running in background, completed, failed or stopped, with its task id; a workflow's is described in the Chat
spec). The `workflow_progress` array of `task_progress` and `task_notification` gives a workflow its phases and agents: the array is cumulative and may be
left out, so the card keeps what it has. The folder also counts the agents onto the header task (`AgentsDone`, `AgentsFailed`, `AgentsTotal`), keeps
`workflow_name` from `task_started` when the CLI sends one, and puts the run's `duration_ms` on the card once the task ended. A `<task-notification>` that names the task or the call (task id or tool-use id) settles
that card with its summary and `result` and adds no row for a workflow or monitor; for other tasks it stays a notice, and an unmatched one is always a notice.
An Agent card also shows the subagent's final report as OUT; its nested activity hangs from it by `parent_tool_use_id`. A `can_use_tool` control request becomes a pending permission item; answering sends the control response with the
edited or original input and, when remembering, the CLI's own rule suggestions as `updatedPermissions`. A result adds no row: it fills cost, tokens and context in the header (a failed one adds one failure notice); init and the `initialize` answer fill commands, models, agents and
MCP servers. Prompts are sent with a uuid and the CLI echoes them back (`--replay-user-messages`), so a prompt sent during a turn is queued
until its echo and rewind and fork have a uuid for every prompt. Changed items are pushed together at most every 16 ms, so a
stream costs one push per item per interval.

Queue. A prompt sent during a turn is a queued user item until the CLI echoes it. `chatDequeue` cancels it with the
`cancel_async_message` control request (keyed by the prompt's uuid) and drops the item with a remove push; the CLI answers
`cancelled:false` when it already took the prompt up, and the call then fails and the item stays. `chatEditQueued` is that
cancel followed by sending the new text as one host step, so the old prompt never runs. `chatSendQueuedNow` (offered by the
header flag `CanSendQueuedNow`, which this host sets) cancels every queued prompt in order, interrupts the turn when one runs, sends the
chosen prompt first and then queues the others again behind it in their old order; it fails when the CLI already took the chosen prompt up.

Bash mode. A leading `!` typed into an empty composer is the CLI's bash mode (the header flag `CanRunShell`, which this host sets).
`chatRunShell` runs the command off the UI thread in the chat's working directory with the user's login shell (`-l -c`; `cmd /c` on
Windows) and the environment a terminal of the workspace gets (`IPluginHostContext.ShellEnvironmentAsync`; the directories the workspace's
environment steps put on PATH are put in front again after the login profile ran), with stdin closed and no timeout. It is the user's own command, so
it asks no permission; it is reachable by the same clients that can send a message. The card is a `bash-output` notice that streams
(throttled by the session's flush) with `Running` set and ends with the exit code of a failure, or `stopped`; `chatStopShell` signals the
command's whole process group (the `tereditor-claude-process-group` launcher makes it a group leader), SIGTERM and then SIGKILL after a second. Each stream
keeps at most 16 KiB (`ChatContract.OutputLimit`), the rest being counted in a visible `… N more characters not shown` line. A finished command is
held by the session and the next `chatSend` puts it in front of the prompt as text blocks of the same user message, in the CLI's wrapping: `<bash-input>cmd</bash-input>`, then
`<bash-stdout>…</bash-stdout><bash-stderr>…</bash-stderr>` with `<bash-exit-code>` after them for a failure, then the prompt. The cards are re-keyed to the
ids their echo will have (`m:<uuid>:<2n>`), so the echo replaces them in place before the prompt and nothing shows twice; a send that fails keeps the commands for the next one.
On replay a `<bash-input>` block makes the card and the `<bash-stdout>` block after it fills the same card in, so a resumed conversation looks as the live one did; output with no input
before it stays the older card without a command. A first prompt that is bash-mode text is not used as a session title.

Side questions. `/btw <question>` is the CLI's side question, which the CLI answers natively in stream-json mode: `chatSend` with such a text
(`ChatContract.SideQuestion`) sends no user message but a `side_question` control request (`question`, and `history`: the newest 20 earlier
exchanges of the chat as `{question, response}`, as the terminal replays them). The CLI answers from the conversation so far with no tools, without adding to
the conversation and without interrupting a running turn; its success response is `{response, synthetic}` (a `synthetic` reply is a canned one: shown, never replayed as history). The request has no 20-second
control timeout (the CLI keeps its own deadline; the host gives up after five minutes and cancels). The host shows a `side-answer` notice
(id `s:<guid>`) that is `Running` until the response arrives, then holds the answer or a plain-words error: an empty response, a CLI that
does not support the request (update Claude Code), a refusal, or the chat stopping first. Status, header and transcript do not change, and the
answer is not kept across a revival. `chatDismissSide` removes the bubble and, while it is answered, sends `control_cancel_request` with its
request id. A bubble that a rewind or `/clear` took away, or that was dismissed, does not come back when its answer arrives. `/btw` with no
question or with attachments is refused. The folder puts `btw` (argument hint `<question>`) first in every command list the CLI sends, since
the CLI leaves it out of `slash_commands`; without this the CLI replies `/btw isn't available in this environment.` The request is not in
the public Agent SDK reference; it is what the CLI's own stdio control loop handles (seen in 2.1.325), and the docs describe its progress
frame (`control_request_progress`, "a long-running control request that your client sent"), which the folder ignores.

MCP servers. `ClaudeMcpControl` (host) signs in to, reconnects and switches MCP servers with Claude Code's own control requests; the Capabilities rows
and the chat's `/mcp` card are its two callers, both through `mcpAct`. Only a click calls it. Requests, seen in 2.1.356: `mcp_status`, `mcp_reconnect` and `mcp_toggle` are typed in
the public Agent SDK; `mcp_authenticate` (`{serverName}` → `{authUrl, requiresUserAction, callbackExpected}`) is in the SDK's code and the CLI but not in its types or the docs, so a CLI
that refuses it gets "Update Claude Code". The docs' other ways are `/mcp` and `claude mcp login <name>` in a terminal.
- Who answers: the running CLI of the chat that asked, else of a chat in the same folder, else one started for the click (`ClaudeChatHost.ControlLaunch`: a chat's own launch plus
  `-p --no-session-persistence` and, unless the command has its own `--settings`, `disableAllHooks`). That one gets no prompt, is not logged, and is closed through stdin with ten seconds to
  leave, since the CLI writes a switch (`projects[cwd].disabledMcpServers` in `~/.claude.json`) as it goes.
- A server of the user's own (HTTP, SSE): the CLI listens on a loopback port, finishes the exchange, stores the tokens and connects by itself; the host only polls `mcp_status` every two seconds. A denied
  sign-in tells the CLI's client nothing, so the row waits until Cancel or ten minutes pass. A claude.ai connector signs in on claude.ai, which tells the CLI nothing either: the host asks for `mcp_reconnect`
  every third poll. If the CLI cannot name the connector's page (an account without an organization), `https://claude.ai/customize/connectors` opens. After a sign-in, other running chats whose server still needs one reconnect.
- Pages: `ClaudeMcpPage.Check` runs on the host and again on the client before the browser opens. https only, no user name. A connector's page must be on `claude.ai` itself (decided by the server's `source`, not its name). Another
  server's sign-in service can be any https site, but a `redirect_uri` in it must be loopback. The address is never shown, stored or logged; the chat's debug log hides it, and the headers, variables and arguments in `mcp_status`.
- The browser must run on the host's computer for the loopback port, so a client elsewhere (`RevealLabel()` is null) is told to sign in there; connectors work from anywhere.
- State: `mcpStates` (and `mcpStatesSnapshot`) carries what an action said per workspace: a status, `Waiting` included, and a sentence when something failed. It wins over the health check until a later `claude mcp list` (`ClaudeMcpControl.Mark`/`Forget`).
- `/mcp` alone in a chat never reaches the CLI, whose answer in this mode only counts servers and names the terminal: the host shows one `servers` notice (id `mcp:<guid>`), kept current while the chat runs and gone after a revival. The CLI's old
  sentence in a replayed conversation points at `/mcp` here instead. `/mcp` with other words goes to the CLI.
- Not offered: signing out (`mcp_clear_auth`). A Claude Code already running in a terminal keeps its own connections: it needs its own `/mcp` or a restart.

Questions. An `AskUserQuestion` `can_use_tool` request becomes a question item (questions with options, multi-select, a
header; "Other" is free text the view puts in the answer), not a permission. `chatAnswerQuestion` replies with
`updatedInput` equal to the CLI's own `questions` plus `answers`, keyed by question text (a multi-select answer is its
labels joined by ", "); canceling replies with a deny. The shape was read from the official extension, not probed live.

Notices. A notice may carry a category: `compaction` (from `compact_boundary`, with the trigger and token count), `failure`
(a result that is an error or has a non-success subtype, with the subtype and whether resending the last prompt is a
sensible recovery: API errors and `error_during_execution`, not turn or budget limits), `retry` (`api_retry`) and
`restart`. The status feed marks a failed result Failed.

Models and header. Models carry a provider and family label (derived from the id) and the effort levels the CLI reports
(`supportedEffortLevels`). While a change is under way (the restart for a new effort) the header's `Pending` names it and is
cleared by the restarted child's init, so the chip never looks idle during the restart.

Control. The model and permission mode change in the header only after the CLI's success response (`set_model`,
`set_permission_mode`). The effort level changes live too: `apply_flag_settings` with `effortLevel`, confirmed by `applied.effort` from `get_settings`
(probed against CLI 2.1.310; the extension does the same). A CLI that rejects the request gets a restart on the same
session with `--effort` and a notice. A chip never shows an arrow: a change under way is the current value and an ellipsis. Interrupt, stop task and rewind-files are control requests; a conversation rewind
replays the transcript up to the chosen prompt and resumes the CLI at the message before it with `--fork-session`.
A fork is a new chat record that branches the same way when first opened.

Lifetime. A chat's child and tasks follow the shared session lifecycle (`src/Tereditor.Plugins.Chat/SPEC.md`, "Session lifecycle"): a
chat closed while it starts starts no child, a restart stops the old child before it spawns, and an interrupt settles only the turn of the
child it was sent to.

Shared draft. `chatSetDraft` and the `ChatDraftPush` on `chatUpdates` (rules in `src/Tereditor.Plugins.Chat/SPEC.md`, "Shared draft") are
served by `ChatDrafts` in `Host/Chat`, independent of whether the chat's child runs. Drafts persist in the plugin's user state (`drafts.json`
under the plugin state directory, never in a project) as one map keyed by workspace and chat, each entry with text, revision, the revision
the last send consumed and a last-change time. The write is atomic (the plugin state mechanism) and debounced: it happens 500 ms after the last
change (the plugin can no longer write state once it is being stopped, so a change younger than that is lost with the host; the clients still
hold their text). Bounds: text at most 100,000 characters, at most 200 stored chats (the least recently changed are
dropped first, keeping a non-empty draft over an empty one), and a removed workspace drops its drafts.

Revival. Each chat's session id, directory, model, effort, permission mode, title and pending fork are kept in the plugin's
user state (`chats.json` under the plugin state directory, never in a project). Opening a known chat after an app restart
resumes with `--resume <id>` when the transcript exists (`AgentResume.SessionExists`) and otherwise starts afresh with
`--session-id <id>`, both with the recorded choices. Before the child is ready the host replays the transcript
(`~/.claude/projects/<slug>/<id>.jsonl` and the `<id>/subagents/agent-*.jsonl` files, whose meta file names the Task call they
hang from) into items, sending a reset push first. A revived chat is tereditor's own launch. Closing a chat's tab ends its child and
drops its session from the host, items included; reopening it revives it this way, as after a restart (`--claude-chat-host`).

Status. A chat feeds the same status store and `Status` channel as a terminal, keyed by its chat id as the tab key, with the
hook events' mapping (`ClaudeValues.StatusForAgentEvent`): `prompt_submit` when a turn starts, `permission_request` while
waiting for an answer, `stop` or `stop_failure` on a result, `interrupted` on interrupt and close, so tab badges and attention
notifications need no terminal. `--claude-chat-host` checks all of this against a scripted stand-in for the CLI.

Debug mode. The `DebugMode` setting (Settings > Claude Code > Debug mode, off by default, read when a chat starts or restarts) makes
the chat keep a log of the raw lines exchanged with the child: every line written to stdin (user messages, control requests and
responses, permission replies), every line read from stdout, and every stderr line, each with direction, time, size, type and a
one-line summary. The tap is two `Action` calls in `ChatProcess` (null when off, so the cost is a null check); `ChatDebugLog`
keeps a ring of the last 2000 lines or 8 MB of text, whichever comes first (`ChatDebugLimits`), and publishes new lines as
`ChatDebugPush` batches every 100 ms from the thread pool, never the UI thread. A line gets its sequence number and time at the moment
it is listed, so the log and its pushes are in one order although three threads record. Times never go back: after the wall clock is
set back, lines keep the last listed time until the clock passes it. One batch is delivered before the next is sent, because the view
drops a line older than one it holds. The log is memory only: never written to
disk and never sent anywhere but to the chat's own subscribers. A line over 1 MB is listed with its size and without its text.
Credentials are hidden in the logged copy (never in the traffic): values of keys that end in token, apiKey, authorization, password
or secret (counts such as `max_tokens` stay), `Bearer` and `Basic` values, `NAME_TOKEN=value` style assignments and well-known token
shapes. The header (`ChatHeader.DebugLog`) tells the view a log exists, `chatDebugLog` returns it (the view fetches it once; pushes
carry the rest) and `chatDebugClear` empties it. Both methods are served by this plugin only; they are not part of
`ChatContract.Methods`. Pi, Codex and ACP chats keep no debug log. `--claude-chat-host` checks that off records nothing, that both
directions are listed in order with their summaries, the hiding, Clear and both bounds.

Debug mode is a developer setting: it is the last row of the Claude Code settings page, below a thin divider, drawn in the muted color (still enabled and keyboard reachable), and its text says where the panel is (the chat's "+" menu, Debug log). In the chat, with the setting on (`ChatAgent.DebugModeOn`, watched through `WatchDebugMode`), a quiet "Debug" chip with the line count sits in the composer chip row and toggles the panel. A chat that started before the setting was turned on has no log: its chip and its "+" menu row say "Restart this chat to start the log" (there is no restart method in the chat contract, so no button). With the setting off, neither the chip nor the hint shows; a chat that already has a log keeps its "+" menu row.

## Chat semantics (from the VS Code extension)

The host folds stream-json the way the official extension's webview does, live and from a transcript through one path
(`ChatFolder`), so a replay gives the same typed items as the live stream (checked by `--claude-chat-host`). Each rule is
named with the frame that triggers it.

User frames are classified by `origin` and text shape, not by role. `origin` is `{kind, name?, senderTaskId?, subkind?}`;
`isSynthetic` is the frame's flag, or `is_meta` with an origin. A synthetic frame is dropped unless it is a peer message. A
frame with `parent_tool_use_id` (subagent traffic) keeps its data in the items' `ParentId` but its prompt text is no row.
`tool_result`-only frames are no row; the result attaches to its tool item. Text that is only `<system-reminder>` is never a
row, nor is a hidden `ToolSearch` call.
- Human prompt (no origin or `kind:human`): a user item; ANSI, control and bidi characters are removed, `pasted_content`
  tokens and a trailing `<forked-skill-launch>` blob are stripped; `image` and `document` blocks and the IDE's
  `<ide_selection>` and `<ide_opened_file>` blocks become attachment chips. Another origin (channel, plugin, sdk) keeps the
  prompt with `Origin` set.
- Interrupt markers `[Request interrupted by user]` and `... for tool use]`: notices "Interrupted" and "Tool interrupted".
- `<task-notification>` (origin task-notification, no subkind, non-empty summary): a notice showing the summary, with task
  id, tool-use id, status, output file, result and usage as sections.
- Peer, agent, cross-session and channel messages: text with a lead-in line ("Another Claude session sent a message[ while you
  were working]:", "A peer session sent ...", "A message arrived from <source>:"), one `<agent-message from>`,
  `<cross-session-message>` or `<channel source>` tag around the body and one of the fixed trailer paragraphs. With a
  matching origin (peer for agent and cross-session, channel for channel) or an `agentSender` it is a collapsed row
  ("Message from @name", "Message from channel @name", "Message from <agentSender>") with a 512-character one-line preview
  and the whole body; with no origin it is "Sender not recorded"; with another origin it is an ordinary prompt.
- Agent-team mail (see "Agent teams in the chat"): one row per `<teammate-message>` block, unless the origin is human.
- Wrapped notices when the origin is absent (`local-command-caveat` "Command caveat", `tick`,
  `mcp-resource-update`, `mcp-polling-update`), `<command-name>` records ("/cmd args" with Command, Command message and
  Command contents), `<local-command-stdout>` and `-stderr` (one line, or a block when multi-line or an error; "Set model to X"
  reads "Switched to X"), `<bash-stdout>` with `<bash-stderr>` and `<bash-exit-code>` (Output, Error output, Exit code) and
  `<post-tool-use-hook>` diagnostics.
Result frames draw nothing: they end the turn and update the header (cost, `modelUsage` context window and max output of the
current model, `fast_mode_state`). A model-less result (`num_turns` 0 with a task-notification origin) is no turn and no
failure. An error result or a non-success subtype is exactly one failure notice (retryable for API errors and
`error_during_execution`), unless the turn was interrupted: a requested `interrupt` while the turn runs, the CLI's `[Request interrupted by user]` marker (another client of the session) or a `terminal_reason` starting with `aborted` makes the error result add no failure and no Try again, leaving only the Interrupted notice; the mark ends with that result. `system` frames: `status` drives the header's `Activity` ("Compacting", "Running start-up hooks")
and permission mode; `thinking_tokens` the streaming thinking item's token count; `compact_boundary` plus the following
synthetic string user frame one compaction notice ("Compacted chat · auto|manual · Nk tokens freed", the summary as its
detail); `informational` lines of level other than info (any with tag `brass_thimble`) become meta notices;
`model_refusal_fallback` a notice that also removes the retracted messages; `task_started`, `task_progress`, `task_updated`,
`task_notification` and `background_tasks_changed` the header tasks (type labels subagent, workflow, shell, monitor, MCP task,
teammate, dream, auto-mode scan, memory import, cloud session; background flag, usage). `rate_limit_event` sets the header
banner: rejected "You've hit your <window> · resets in 2h" (windows: session, weekly, weekly Opus, weekly Sonnet, Fable,
usage credit limit), warning "You've used N% of your <window> · ..." from 70%, cleared when allowed. Unreadable transcript
lines are one "N earlier lines of this conversation could not be shown." notice.
Held prompts: a prompt sent while busy is a queued user item. CLI 2.1.310 emits no `system/command_lifecycle` (probed with
`--replay-user-messages`), so the echo of the prompt with the same uuid releases it; a CLI that sends `command_lifecycle`
releases it on started, completed, canceled, discarded or refused, and `ran_ahead` adds "Ran at once, while Claude was working."
Permissions: a `can_use_tool` request carries the card's question per tool ("Allow this bash command?", "Make this edit to
a.cs?", ...), the "don't ask again" label rewritten from the suggestions (one rule, two rules, "and N more", directories, "Yes,
allow all edits this session", "Yes, return to normal mode") and the five destinations with their labels and tooltips. The reply
is allow (with the edited input; with the remembered suggestions rewritten to the chosen destination; or, for ExitPlanMode, a
`setMode` of the chosen mode) or deny with the extension's words: the plain rejection, the same with "The user provided the
following reason for the rejection: <reason>", "User chose to stay in plan mode and continue planning", or plan feedback
"Comments on the plan:" followed by `[Re: "<selected text>"] <comment>` lines. An AskUserQuestion item ends as answered,
declined (with the reason), no-answer or session-ended according to its tool result, and "Answering your earlier question ..."
text settles an unanswered one. Rewind: `chatRewindPreview` is the dry run (`rewind_files` with `dry_run`), the rewind fails with
"Failed to rewind code: ...", and skipped links add a meta notice; fork returns the prompt text and fails with "Failed to fork
conversation: Unknown session id" for an unknown chat. Header: `PermissionModes` (Manual, Edit automatically, Plan, Auto, Bypass
permissions, Don't ask, with the extension's descriptions), commands with `Section` "Slash Commands", and context numbers from
the last main-thread assistant usage (input, cache, output) and the model's window and max output.

## OSC 133 marks

Where Claude Code draws OSC 133 marks itself (`TerminalPromptChanged` with `Foreground`, for a terminal whose agent
record is Claude's), they set the status, preferred over guessing: a prompt mark Idle (event `prompt_mark`), a command
mark Running (`command_mark`); an idle mark leaves the hook's Blocked, Done or Failed until Claude runs again. The
shell's own marks around Claude and terminals without marks change nothing; the hook keeps reporting either way.
`--plugins` (Claude Code host) and `--codex` check the mapping; `--plugins` also checks the host telling a foreground
program's mark from the shell's.

## Configuration

The pane resolves configuration for the first shown Claude terminal, then the first shown terminal,
then the workspace root. Every configuration/read/write/edit/CLI operation carries the selected
terminal key. The host uses the detected process's current directory, its reported directory, then
the workspace root. Appended system prompt files are additional instruction layers.

tereditor's own appended prompt lives at `<stateDir>/claude-code/thinkrail-prompt-claude.md`, with each
workspace's composition under `workspaces/`. They are generated, never the user's: activation and every started
terminal regenerate them, overwriting any hand edit, and they open read-only under tereditor's notice
([Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#agent-instruction-sections)). Their content is shaped only by turning sections off for a project: the context table shows
them as one entry, the shared instructions view (Agent UI `InstructionSectionsView`) with the PROJECT chip, the
appended file's tokens, its path and a muted count (`8 sections · 1 off · Choose…`); the whole row is a button opening an in-window overlay dialog, like the settings editor (fixed title and Close, scrolling body, Escape closes), of the sections Claude's sessions in that workspace get, grouped by
source (tereditor, then each enabled plugin), each a compact checkbox with title and size and a one-line summary that
discloses the section's read-only text. Ticking writes the project's `.tereditor/instructions.toml` disable-list through
the host (`instructionsList`, `instructionsSet`; schema in [Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#agent-instruction-sections));
the view shows that file's path and that running sessions keep their prompt until
restarted, and it re-reads on `instructionsChanged`. Nothing offers free-text editing. A shared file the user edited
under an earlier version (its SHA-256 stamp no longer matches) is copied once to `thinkrail-prompt-claude.custom.md`
before it is regenerated; that copy is never used or deleted, and the view notes it while it exists.
Plugins can add sections that name generated files under the state directory (Blueprint's `blueprint-format.md`, the format specification any session can read).

### Context usage

The Context tab's offers, heading and file rows are the shared Agent UI list (`AgentContextList`), which Codex, omp and Pi draw too.

The Context surface's context table is the one place for baseline costs, in tokens only (no sizes on disk). The refresh button shares the row of the "Context of Claude in tab …" title, at its right end; the title wraps to its left in a narrow pane, and only that title row gives up width. On Capabilities it is part of the "WHAT CLAUDE CAN REACH" heading row, just left of "+", and scrolls with that row. On Account it is at the right end of the USAGE heading; without usage (an API key, another provider's account) it is at the first heading, and on the first read or an error at that line. On Settings it is at the right end of the filter row. Every other row uses the pane's full width (Agent UI `RefreshSlot`).

The Capabilities tab's five add actions live behind one `+` button at the right end of the "WHAT CLAUDE CAN REACH" heading row, with the tooltip and accessible name "Add to Claude". It opens a menu of "MCP server…", "Skill…", "Hook…", "Plugin…" and "Marketplace…"; each ends in an ellipsis because each opens a dialog before it finishes. The button is the same at every pane width. It has the size and style of the refresh button beside it, and both stay inside the row and clear of the scrollbar; the heading wraps in a very narrow pane. On a row, the server's status and the scope chip sit on a line under the name, so the name keeps the row's width. A server declared in `.mcp.json` or `~/.claude.json` (project, user or local scope) has "Remove…" in its menu after "Turn off…": it opens the usual diff review pinned to that file's scope, naming the server and the scope, and deletes only that entry (an emptied `mcpServers` block goes too). A plugin's server, a claude.ai connector and a managed one have no file entry, so the item is hidden and the host refuses `McpRemoveEdit` for them.
Its rows are everything a fresh session started like the tab's pays for, as `/context` counts it: the memory and
instruction files the resolver lists (a file `/context` does not list says "not loaded", an on-demand rule shows a
dash). A rule row is marked ALWAYS or ON DEMAND, shows the patterns that load it (or its note) on a line under its
path, whole in the tooltip, and only the path opens it. One line above the first rule says what rules are and when a
subfolder's rule loads. A workspace with no project rule at or above its folder offers "Add a rule", which reviews and then writes
`.claude/rules/general.md` without `paths`. The table's other rows are files `/context` lists that the resolver does not (nested instructions, rules, imports) with its source label,
tereditor's instructions entry (the appended prompt file; never a separate file row), then Claude Code's own system prompt (less the appended file), built-in tools, MCP
tools, MCP server instructions and skills; deferred tools, the `/context` message itself, free space and the
autocompact reserve are not rows. MCP tools open, in the table's own row style with a chevron, into servers (heaviest
first, with subtotals) and each server into its tools; Skills open into each skill. `/context`'s tool table lists every
MCP tool, deferred ones included, while its "MCP tools" category counts only those loaded at start, so when tools are
deferred a server's subtotal reads "N tokens if loaded" and the MCP tools row's tooltip names the deferred total. When
every MCP tool is deferred (no "MCP tools" category) the row still shows, at 0 tokens, with its servers and tools. A row's
name trims with an ellipsis (whole in its tooltip) before the chevron and the count, which keep their place. No row shows anything on hover: no bubble, no dots button, no extra text, and the row's height never changes. Every row with actions (built-in tool, skill, MCP server, plugin) has them only in its right-click menu (the rows are not focusable, so there is no keyboard menu path). One muted hint line under the pane's scope lines says "Right-click to turn off tool/skill to save tokens". A left click on a built-in tool's name opens its section of the tools reference in the system browser (`ClaudeToolDocs` maps each tool to its heading id; MCP and unknown tools have no link), with the name turning accent and underlined on hover. Only the name is the link: the hand cursor and the click never reach the icon, the count or the space beside the name. A bundled skill's name (no file on disk) links the same way through `ClaudeSkillDocs`: /doctor, /claude-api and /run, /verify, /run-skill-generator open their sections of the skills page, /claude-in-chrome and /code-review (and /review) open their own pages, and the other bundled skills open the commands reference with a text fragment that scrolls to their row (`#all-commands:~:text=` plus the command as the table writes it, every character but letters, digits and `_.~` percent-encoded, so `-` is `%2D`; a name with no arguments adds `,-Skill.` so `/run` does not match `/run-skill-generator`); a skill the docs list nowhere has no link, and the launcher gets the URL unchanged (`ClaudeSkillDocs.ToUri`); user, project and plugin skills keep opening their file. The header totals the rows as
"N tokens in new session". Every amount says "1 token" for one and abbreviates to "tok"/"toks" where the row is
narrower than the Agent UI `TokenAmount` threshold; a short line above the table says why measuring failed, with Retry
(shown but disabled while it measures again), or, only before there is any reading, that it is measuring. Measuring again
adds no line: the refresh button turns (Agent UI `RefreshButton`) for as long as the host measures. On the Account tab the
reading and its age stay while the account is read. A finished measurement shows no line at all (no "Measured … ago" and no tooltip), and the row is hidden with it. Before a baseline exists rows show an ellipsis.
Account usage limits come from `claude --output-format stream-json --verbose /usage` (no `-p`; verified on a non-terminal stdin), Claude Code's official command (verified against the real CLI: no model turn, zero tokens and zero cost in its result, about two seconds), never from its state file: the host takes the first line with `usage_report.rate_limits`, maps its `limits` (session, weekly, model-scoped weeks) and stamps the reading with that line's `timestamp`. Non-JSON and unknown lines are skipped. A failed, timed-out (30 s, the child is killed) or report-less run keeps the last good numbers and records why it failed; the Account tab shows the numbers with their age and a line with the reason, never a popup. A read without refresh returns the last result kept in host memory per binary (empty before any read). `extra_usage` is not shown. `ClaudeCodeChecks` covers it with a fake `claude`.

The Account tab starts with a Provider row (`Account.Provider`, shared with Codex and Pi): the chosen Model source's name, or "Claude sign-in (built in)" when none is chosen. The usage section shows only on that built-in sign-in: `claude /usage` reads the Claude sign-in's account, which is not the account a chosen source runs under. `ClaudeAccount.ProviderInternal` carries the decision; `--claude-code` runs `AccountProviderChecks` for the names and the internal flag (the rendered row and the hidden usage section are not covered headless).

Signed out, the Account tab has **Sign in** and "Use an Anthropic Console account" (`signIn`, `AgentSignInContract`; the shared runner is
Agent.Host `AgentSignInFlows`, the view Agent.UI `AgentSignInView`). The host runs `claude auth login --claudeai` (or `--console`) with the
launch command's program and variables, without a terminal. Seen with 2.1.358: it opens the browser itself, prints the page and
"Paste code here if prompted > " and reads the code from stdin; a half code gets a note and it waits on; a refused code ends it with
"Couldn't log in: …". For a user on another computer the host sets `BROWSER=true`, so nothing opens there; the printed page shows a code to
paste. A finished sign-in reads the account and usage again. The chat view has no sign-in of its own: Claude Code's "Please run /login"
there is the program's own text. Checked by `--agent-sign-in` with a fake `claude`; a real account was never signed in.

The host reads the usage by itself, so it also works headless and on remote hosts, with no pane open: once at start in the background, then every 15 minutes (`ClaudeUsagePoller.Interval`), and when the Account tab opens with numbers or a last attempt over a minute old. Only one read runs at a time; a tick that finds one running does nothing. A background read runs only when the CLI starts and is signed in, otherwise it is skipped without an error, and it is skipped while another plugin governs Claude launches. A failed read doubles the wait (30 minutes, then one hour at most); a good read resets it. The refresh button reads at once (joining a running read), resets the failures and restarts the 15 minutes. When a read ends the host publishes `accountUsage` and open Account tabs read again in place; the age line ("Claude Code read this 3m ago") is redrawn every minute. The interval is a constant, not a setting. The terminal's spending chip is token totals from transcripts and the chat footer is the session's own, so the Account tab is the only place the account usage appears. `ClaudeCodeChecks` drives the poller with a fake clock and a fake `claude`: start read, the 15-minute tick, no overlap, failure with backoff and recovery, manual refresh, tab open, signed out and a missing CLI.

The pane refreshes by itself with the same code path as its refresh button (tooltip "Refresh usage and context (also runs hourly)"): a one-minute UI tick asks `ClaudeAutoRefresh.Tick`, which, when the pane is mounted, its window is active and not minimized, no refresh is running, and the last reading (the newer of the baseline's stamp and the last request) is at least `ClaudeAutoRefresh.Interval` (1 hour) old or missing, starts one refresh; the first reply after the pane appears applies the same test, so stale data refreshes on first view. Nothing polls while the pane is detached. `ClaudeContextChecks` drives the rule with a fake clock. The host matches memory paths to the resolver's
with `~` expanded, made absolute and through symbolic links.

`/context` (2.1.x, also `/context all` and the JSON reply) does not list an `--append-system-prompt-file` file; it
folds the file into its "System prompt" category. So when the tab's flags append files, the host also runs the same
baseline without them, concurrently, and reports the difference of the two "System prompt" counts
(`AppendedPromptTokens`); with several appended files the first row carries their sum. The bare run is cached on the
entry with the fingerprint of its own inputs (the entry's inputs less the appended files), so editing the appended
file re-runs only the run that reads it; a failed bare run leaves the appended row unmeasured.

The baseline is `claude /context --output-format json --no-session-persistence` (no `-p`, stdin closed; verified against the real CLI), whose JSON carries the Markdown
report in `result`; the host parses its tables by section title. It stays plain `/context`: in print mode `/context all` prints the
same report (verified on 2.1.323: same Markdown, no model call, zero cost, about 1.5 s), because `all` only expands the
per-item breakdown the fullscreen TUI collapses. It runs on the host that runs Claude, in the tab's
directory, with the tab process's context-shaping flags (`--append-system-prompt-file`, `--plugin-dir`, `--add-dir`,
`--model`, `--effort`, `--mcp-config`, `--settings`, `--setting-sources`, `--system-prompt-file`, `--strict-mcp-config`;
session and prompt arguments are dropped, so the tab's conversation is never touched) or, with no Claude in the tab,
the flags the launcher would pass; with tereditor's MCP probe address, the agent-view variable and an empty status
URL. Results are cached in host memory per (binary, directory, flags), shared by tabs; a run is background,
single-flight per key, killed after 90 s and canceled on deactivation, and a failure keeps the previous breakdown
and shows an inline error with Retry. A run starts when a request finds no entry, when the stat fingerprint of its
inputs (the configuration files the resolver names, flag files, user and project settings, `.mcp.json`) differs, or
on Refresh; changes reported by the workspace watch or a watch of Claude's configuration directory re-run an entry
once per 2 s quiet burst, only if its fingerprint changed. A finished run publishes `contextUsage` for the workspace and
clients ask again. It is a state channel keyed by the workspace, whose snapshot (`contextUsageSnapshot`) only names it: each new
subscription asks again, so a run that ended before the subscription was live cannot leave a pane measuring for good.

Settings retain the winning source and shadowed values. Context includes user and ancestor
instructions, `AGENTS.md` when a directory has no `CLAUDE.md`, local instructions, rules, imports,
memory and appended prompt files. A file that two scopes reach (a session in the home folder reaches `~/.claude/CLAUDE.md` as both the user file and `./.claude/CLAUDE.md`) is listed once, under the first scope, so a user file is never shown as PROJECT. Capabilities include MCP servers, plugins, skills, agents, hooks
and marketplaces with provenance, disabled sources and discovery problems.

### Rules

`Host/ClaudeConfig/Rules.cs` reads `.claude/rules` as Claude Code does. The source is the
[memory page](https://code.claude.com/docs/en/memory#organize-rules-with-claude/rules/) ("docs" below); where it is
silent, Claude Code 2.1.332's own code decides ("2.1.332"; the function names are its minified ones). Check both again
before changing a line here.

| Behavior | Source |
|---|---|
| Every `.md` file under a rules folder, subfolders included; links followed, cycles cut | docs "Set up rules", "Share rules across projects with symlinks" |
| User rules (`<config dir>/rules`) first, then each folder from just under the filesystem root down to the session's. A file reached twice is listed once | docs "User-level rules"; parent folders: docs "Exclude specific CLAUDE.md files" (a parent's rules folder can be excluded) and 2.1.332, which loads their rules at start and matches their `paths` on file reads |
| `paths` is a YAML list or a comma-separated string; a comma inside braces does not split, in list items too; other keys are ignored | docs "Rule frontmatter reference"; list items: 2.1.332 |
| A trailing `/**` is dropped; no pattern left, or only `**`, means every session | 2.1.332 |
| YAML that does not parse is retried with top-level values holding `* { [` and the like quoted; if it still fails, the rule loads in every session | docs for the last step; the retry is 2.1.332 |
| Patterns start at the folder holding `.claude`, for user rules at the session's folder; a matching Read, Write or Edit loads the rule | docs "Path-specific rules" |
| A project rule linked to a target outside the session's folder waits for the external imports approval, and one with `paths` never loads | docs "Share rules across projects with symlinks" |
| A link to a network path (`/net`, `/Network`, UNC except `\\wsl`) is never looked up | same |
| A file over 4 MB is skipped | docs "My CLAUDE.md is too large" |
| Rules in the `.claude/rules` of a folder below the session's load on demand | docs "Set up rules" (the v2.1.211 sentence), "Claude ignores the end of my subdirectory CLAUDE.md", "Choose which instruction files load" (`managed-only`) |
| Such a rule without `paths` loads when Claude reaches a file in that folder or below | docs are silent on the trigger (they state it for a subfolder's CLAUDE.md in "How CLAUDE.md files load"); 2.1.332: `$zt` lists every folder from the file's up to just below the session's, and `Rps` loads each one's CLAUDE.md and rules without `paths` |
| Such a rule with `paths` loads for a matching file; patterns start at the folder holding that `.claude` | docs "Path-specific rules"; 2.1.332: `fHe` drops a file outside that folder |
| A subfolder's rules folder, or an entry in it, that links outside the session's folder never loads, even after the external imports approval. A linked `.claude` folder follows the project rule row above | 2.1.332: `Rps` and `fHe` read these folders without external includes (`tze`) |

Bounds: 500 rule files (a "Too many rule files" problem says when the list is cut), 5000 folder entries, 16 folder
levels, the first 256K characters of a file, 32 YAML levels and 200 patterns; aliases are never expanded. An empty file
(which a pipe or device also reports) is not opened. The configuration, read-file and write-file methods resolve on the
thread pool.

A context layer of a rule has the path under its rules folder as its label, `Lazy` false (every session), true
(on demand) or null (not promised), `Note` when it does not load as written, `PatternBase`, and for a subfolder's rule
`Folder`, relative to the session's.

Subfolder rules come from `nestedRules`, a method apart from `configGet`: the pane asks for both at once, draws the
configuration without waiting, and adds these rows after the other rules when they arrive. A newer read cancels the
older one. The host searches on the thread pool, breadth first. It does not enter linked folders, folders Git ignores
below the session's (`git ls-files --others --ignored --directory`, 5 s; without Git or on failure only the names
count), or folders named `.git`, `.hg`, `.svn`, `.claude`, `node_modules`, `bin`, `obj`, `target`, `dist`, `build`,
`vendor`, `.venv`, `venv`, `__pycache__`, `.gradle`, `.dart_tool`, `.next` or `.cache`. A session in the home folder or
above it is not searched, and an info line says so. Bounds: 20,000 folders, 32 levels and 5 seconds, then the rule
bounds above across all subfolders (500 files, 5000 entries); a "Some rules in subfolders are not listed" problem says
when one cut the list. A row reads "In packages/api/. Loads when Claude reads or edits a file there." (or names its
patterns, or its note). `readFile`, `writeFile` and the external file list accept the files of the last search of that
folder, so nothing else searches the project.

Not covered: rules in the skipped, ignored and linked subfolders above, which Claude Code may load when it
reaches a file there; a new subfolder rule until the pane reads again (refresh, a configuration change or a tab change);
the managed policy folder's rules, `--add-dir` folders, `claudeMdExcludes`, `--setting-sources`, the "Project
instructions" setting, parent folders Claude Code skips for a worktree nested in its main checkout, and whether the
external imports approval was already given (that row keeps saying it is needed). Checked by `--claude-code`.

Plugins and marketplaces are one PLUGINS section. Each listed marketplace is a parent row (its scope,
source and menu) and the plugins named `plugin@marketplace` hang below it, drawn with the same
tree connectors and stem as an `@`-imported file under its importer (`UI/ClaudeTree.cs`). Plugins whose
marketplace is not listed, or that have none, sit under a last parent row "No marketplace", so every
plugin shows once. Marketplaces keep their listed order, plugins theirs. A click on a parent folds its
children and its stem; the pane remembers which parents are folded until the workspace changes. A
plugin under its marketplace does not repeat the marketplace name. The tree draws no border or separator of its own: groups are apart by spacing only, a tree line stops at its row's bottom edge, never crosses another element, and the last child's line ends at its elbow (a headless check measures this for one, several and wrapped children). Capability rows show no token counts. A server from `claude mcp list` carries its health in `ClaudeCapability.Status` (the raw text in `StatusText`), apart from `Detail`, which keeps only the target. A local server's scope chip carries its meaning in the same pill ("LOCAL · this project only"), never as a separate line, and wraps with the path at narrow widths. The row shows a small status word beside the scope chip: Connected (success), Needs sign-in, Waiting for your browser and Starting (warning), Failed (danger), Disabled (muted); an unknown status shows Claude's own text, muted. The target line truncates and has the full target as its tooltip. A server a file declares has the same word, from `McpListResult.Declared` (its row comes from the file, its state from the health check).
A line under a server says what went wrong. Its menu starts with what the state allows: "Sign in…" (or "Cancel sign-in"), "Reconnect", then the switch. For a server no file declares, or one off in Claude Code's own list, that is "Turn off" / "Turn on" through Claude Code at once; for a declared one it stays the reviewed "Turn off…".

A plugin row says what the plugin adds. The host reads the plugin's install folder (`installed_plugins.json` names
it; the entry for the project wins, then the user's) and lists its parts in `ClaudeCapability.Parts`: skills,
commands, agents, hooks, MCP servers, LSP servers, output styles, workflows, themes and monitors. It reads the default
folders and files (`skills/`, `commands/`, `agents/`, `hooks/hooks.json`, `.mcp.json`, `.lsp.json`, `output-styles/`,
`workflows/`, `themes/`, `monitors/monitors.json`), the paths and inline values in `.claude-plugin/plugin.json`
(a path replaces or adds to the default as the plugin reference says), and the servers a marketplace entry declares
inline. A path must stay inside the plugin folder; links, `..` and absolute paths are ignored. Files are only read,
never run. A JSON file over 512 KB is skipped, a Markdown file over 1 MB is listed with no description, and a plugin
lists at most 500 parts. Names are the ones Claude Code shows (`plugin:skill`, `plugin:plugin:server`). A skill,
command, agent or output style shows its frontmatter `description` on one line. A hook shows its event, matcher and
type, never its command. An MCP server shows its name and transport, an LSP server its file types. No env value,
header, argument or token is ever sent to the pane. Not listed: `bin/` executables, channels, user configuration and
`.mcpb` bundles. `Parts` (`ClaudePluginPart`, `ClaudePluginPartKind`) is null when the files are not found; the row
then says "Files not found".

The plugin row shows a count line ("12 skills, 3 agents") and folds, shut by default. Opened, it shows one heading
row per kind ("Skills · 12") with the parts below, each with its name, description and a button that opens the file
that declares it, through the same viewer as other capability files. A disabled plugin's parts are drawn greyed.
Plugin files are readable through the pane but never written from it.

A skill row's source link opens its `SKILL.md`, not the skill's folder. Its menu, after "Turn off…", has "Open SKILL.md" and "Open <file>" for the folder's first ten
other files (`ClaudeSkillFile.Files`: relative paths, links left out, at most 200 and four folders down; the host lets
the pane open them), the move entries below, the file manager entry and "Delete skill…". A subagent row of the user or
the project has the file manager entry and "Delete subagent…". The file manager entry is named as the platform names it
("Reveal in Finder", "Show in Explorer", "Show in file manager") and is left out when the host's files are not on this
computer: a remote host, the browser, Android (Plugin API W13, `RevealLabel` and `RevealAsync`). In the Context table a
skill or command row of the user or the project offers "Open SKILL.md" or "Open command file", the file manager entry
and "Delete skill…" or "Delete command…" in its right-click menu, and a left click on a command's name opens its file; a
plugin's, a bundled or a reported-only skill shows one greyed line saying where it comes from ("From the plugin x",
"Built into Claude Code", "From claude.ai sync, as Claude Code reports it"). All of this works the same on rows that are
off or denied. Delete asks first, naming what goes (`entryDeletePlan`): "This deletes the folder … and the N files in
it", "This deletes the file …", or for a link "This deletes the link …. What it points to, …, stays." On "Delete" the
host (`entryDelete`) plans again and deletes, then publishes `configChanged`. The host accepts only a folder directly in
`~/.claude/skills` or `<project>/.claude/skills`, a `.md` directly in an agents folder, or a `.md` under a commands
folder with no link between it and the folder; anything else (a plugin's, managed, relative, `..`) is refused with
where it comes from. A link is removed as a link; inside a skill folder each link is removed, never followed, so
nothing outside the skill is touched. `ClaudeContextChecks.EntryFiles` and `ClaudeCodeChecks.EntryDeletes` cover this
with fixture folders.

A skill row's menu offers "Move to project…" on a user skill (only when a project is open) and "Move to user…" on a
project skill, after "Turn off…". Skills here are folders in `~/.claude/skills` or `<project>/.claude/skills`; skills
from plugins or managed settings are not listed as folders and cannot be moved. The pane asks the host (`skillMovePlan`)
for the two full paths and a refusal reason, shows both in a confirmation, and on "Move it" calls `skillMove`; then it
reads the configuration again, so the row shows its new scope chip. The host does all file work and never overwrites:
it refuses when the target name exists (a dangling link counts), when the name is not a plain folder name, when the
source is not a folder in that scope, and when the two skills folders are the same folder. A skill that is a link moves
as the link with its target text unchanged, so an absolute link (even a dangling one) moves and its target is never
touched; a relative link is refused, because it would point somewhere else from the new folder, and so is a folder that
holds a relative link out of itself. A folder is renamed; if that fails across disks it is copied beside the target under
a temporary name (file modes, times and inner links kept), renamed into place, and the original is deleted last; a
failure removes the partial copy and leaves the original whole. If only the last step fails the host says the skill now
exists in both places. The move does not touch Git.

The Settings value composer suggests documented values for keys whose value set is closed
(`UI/ClaudeSettingSuggestions.cs`: `permissions.defaultMode`, `model` aliases, `effortLevel` and
`modelSettings.*.effortLevel`, `theme`, `tui`, `outputStyle`, `forceLoginMethod`,
`autoUpdatesChannel` and similar) as chips that fill the text field; the field still saves any
string, since a newer Claude Code may accept values the table lacks. A `*` segment matches one key
segment. Sources, cited per row: the settings JSON schema at
https://json.schemastore.org/claude-code-settings.json, https://code.claude.com/docs/en/model-config
and `claude --help` (`--permission-mode` choices). Keys the table lacks take the closed value set and kind of the
generated settings reference (below). Boolean keys (the table's, or `boolean` in the reference) are composed as two
side-by-side On and Off options, named `…_true` and `…_false` (the current one selected, none while unset; arrows move
and select) and written unquoted; a setting value that opens the editor is underlined in the link color with a hand
cursor and a focus wash, a read-only one is plain; unknown keys keep the free shape switch. The edit review names its scopes "Your settings",
"Project settings" and "Local project settings", each with the pane's scope chip.

The documented keys come from Claude Code's settings reference, https://code.claude.com/docs/en/settings-reference,
pinned in the generated `ClaudeSettingsReference.cs` (shared by host and UI). Per key it
keeps the anchor the page's index links to, the index's one-line summary, the files it may go in, the first clause of
its type and default, and the closed value set when the type lists one (inline, or as bullets after "one of:" or a bare
"string"); it also pins every heading id of the page.
This module's `scripts/GenerateSettingsReference.cs` (`src/Tereditor.Plugins.ClaudeCode/scripts/`; its lock file is
rewritten by `scripts/mise run restore:update`) refreshes it when run by hand from that folder (`dotnet run --file GenerateSettingsReference.cs`,
`-- --check` to compare) and its diff read. It reads the page's `.md` form for the text and the page itself for the
heading ids, and fails when an index anchor has no heading. It leaves out `advisorModel` and its anchor on purpose (its
`omitted` list): Claude's advisor is Claude's own business. The schemastore schema is not the source: on 2026-11-13 it
lacked about sixty documented keys. Every documented key links to `settings-reference#<anchor>` with the page's own anchor
(`permissions.allow` → `#permissions-allow`); an unlisted nested key links to its nearest documented ancestor, an
unknown key has no link. The checks verify each anchor against the pinned heading ids offline.

The Settings tab reads as words, not JSON (`UI/ClaudeSettingsSurface.cs`, words in `UI/ClaudeSettingWords.cs`, drawn
by the kit's `ScopedSetting.SettingRow` and `ScopedSetting.SettingGroup`). A key with no dot is a row of its own: a plain
title ("Extended thinking", "Phone notifications from Claude") from `ClaudeSettingWords`' hand-written table, written from the
key's description and only where it says more than the key (an abbreviation, a unit, jargon, a clearer purpose); a key
with no written title shows its exact key in the code font as the heading, with no second line repeating it. Nothing
turns a key's words into a title. The title is linked to its reference entry, the value beside it, the reference's one-line summary under it, then the default on a
line of its own, then the file, scope chip and actions. The type stays with the unset keys. A key with a dot belongs to
its family (its first key path segment, taken from the snapshot's key path so a plugin or model id with a dot stays one
name) and the family is one block: its title ("Per-model settings", "Environment variables", "Permissions", "Hooks",
"Plugins", "Plugin marketplaces", "Skills", "Sandbox", "Status line", "Attribution", any other object's words) linked to
its entry, its summary once, the file and scope of most of its lines once, then one compact line per key. Lines read:
per-model settings as the model's name ("Fable 5.1", from `ClaudeSettingWords.ModelName`; an unknown id as written),
the field muted ("Effort", "Auto-compact window") and the value; environment variables as name and value in the code
font; permissions as Allow, Ask first, Deny, Starting mode, Extra folders with each rule on its own line as written;
hooks as when they run ("Before a tool runs") with each matcher ("Every tool" when none) and its command; plugins as the
name, "from" the marketplace, and On or Off; marketplaces as the name, the field (Source, Repository) and the value
("GitHub"); skills as the name and On, Name only, Only when you call it or Off; the MCP keys at the top level
(`enabledMcpjsonServers` and the rest) as one "MCP servers from .mcp.json" block; nested objects (`sandbox.network.*`) as
"Network › Allowed domains". A line repeats the summary only where its own differs from the block's, and names its own
file and scope only where they differ from the header's. Blocks and rows sort by title.

Values have no quotes, brackets or braces (`SettingWords.Plain`, `ScopedSetting.ValueView`): true and false read On and
Off, numbers carry separators (400,000), a closed-set value reads as its word (`acceptEdits` "Accept edits", `xhigh`
"Extra high"; the composer's suggestion table decides which keys are closed), `model` as model names,
an empty text "Empty" and null "None"; free text (commands, paths, rules, names) keeps its spelling, in the code font
when people type it exactly. A list shows one item per line and goes under its label at the row's width; a map or a
list of maps shows name and value pairs. A key tereditor has no words for still shows all of its value, under its
key's words, with the exact key in small code text under the title. The exact key stays reachable everywhere: it is the
row's and line's tag (`ClaudeSetting`) and its title's tooltip, the right-click menu copies the key or the exact JSON
value and opens the file at the key, and the filter matches the exact key as well as titles, labels, fields and the
value's words; a family's title finds all of its lines. An editable scalar is a value link (Change); an editable list
gets Edit; a structured value gets Edit in file, which opens the file at the key; every line has Remove. Overridden
values read in words, struck through, with their scope chip. A family's header path opens its file at the family's key.
The summary comes from `ClaudeSettingsReference.NoteFor`: a key matches exactly first, then a documented pattern whose
`*` segment stands for any one key segment, then its nearest documented ancestor, which gives the summary but no
default. A key the reference does not list shows no description and no placeholder. `--setting-words` checks all of
this over one fixture with every family, checks that each line's chip and actions stay inside the row at 240 pixels, and renders the tab at 240, 330 and 760 pixels in both themes.

Settings tereditor sets itself for a session it starts carry a small info icon after the value (not a second chip), with the
tip "Tereditor sets this for sessions it starts. The value in this file is not used there." The file value stays shown and
Remove still works; rows without it keep their look and height. The footer (path, scope chip, Remove) never overflows: Remove and the chip keep the right edge, the path takes the rest with an ellipsis and its full path as tip; a check reads the real bounds at the narrowest width. `ClaudeLaunchOverrides.All` is the one list, each key with
its launch words and the case that sets it: `model` (`--model`), `effortLevel` (`--effort`), `permissions.defaultMode`
(`--permission-mode`) and `claudeInChromeDefaultEnabled` (`--chrome`, `--no-chrome`), each only when
the matching plugin setting, preset or chat choice is set; and `apiKeyHelper` and `env` (including `env.*`) when a Model
source is chosen (generated `--settings` file or a cloud platform's variables); `permissions.deny` always, for the
`--disallowedTools=EnterWorktree` every launch adds (above; the file's own denials still apply). The checks assert the
launcher's default flags and the generated settings file's keys match this list.

The Settings tab lists the set keys (with source, shadowed values and Remove) and, after them, the documented keys no
file sets, under "Not set · documented by Claude Code": every match while the filter has text, behind a "Show N
documented settings that are not set" button while it is empty. A key above or below a set one is not listed
(`permissions` while `permissions.allow` is set). Each row shows the key's written title (under its family's, when it has one, for a nested key; the top-level MCP keys under "MCP servers from .mcp.json"), or the exact key alone when it has none, linked to its entry, the exact key under a written title, its summary, its type (with the values of a closed
set in words) and its default, and Set, which opens the value composer with the editor the type implies
(boolean → `true`/`false`, number, text with value chips, list of text) and hands the value to the same scoped review.
A documented key is offered only in the files the reference says Claude Code reads it from ("Any file" → user, project,
local; "User or managed" → user; "User, local, or managed" → user, local), and the host refuses others; removing a key
reaches any file. Keys only managed settings or `~/.claude.json` read show "Managed only" or "In ~/.claude.json" instead
of Set, and structured ones (objects, lists of objects) "Edit as a file". "Add a setting" still takes any key, an
unknown one in any scope.

Every mutation is composed, scoped to user/project/local, planned as a diff, reviewed and then
applied with the plan's content hash. Changing scope invalidates its preview; stale files require a
new review. Source links expose only discovered files and reveal JSON key paths in current editor
contents. CLI plugin/marketplace changes show the exact command before execution. tereditor’s own integration
is loaded only for app-started Claude processes through `--plugin-dir`; activation never installs or updates it in Claude’s user settings.

### Turning things off from the Context table

Right-click a row to turn it off; every action is one edit through the settings engine (diff, scope choice in the review dialog: this project, just me, or all projects, host state, no local copy). The dialog says that sessions started afterwards use the change and a running one may keep what it loaded. The label names the tokens the row costs ("saves 480 tokens", "saves up to" for a server whose tools are deferred). A row that is already off offers "Turn ... back on". Left click on a skill's name (same hover look and hit area as a docs link) opens its SKILL.md when the snapshot knows the file (user and project skill folders, plugin skills from the plugin's declared files); a skill with no file on disk (built into Claude Code) does nothing. Every write the host makes to Claude's configuration (an applied edit, a saved file, a plugin uninstall or move, a skill move, a marketplace change) publishes the `configChanged` event (all workspaces when a user-level file changed). Each open pane reads its snapshot again on it, so the Context rows and the Settings, Capabilities and other surfaces, which are all drawn from that one snapshot, show a change at once, whichever pane or view made it; no surface refreshes itself after its own dialog. A file edited outside the host still waits for the refresh button or the hourly tick. Only mechanisms the docs state are used (https://code.claude.com/docs/en/permissions, skills, settings-reference, mcp, memory):

| Row | Setting written | Scopes | Effect on tokens |
| --- | --- | --- | --- |
| Skill (user, project, bundled) | `skillOverrides.<key>: "off"`, the key being a skill folder's name (not the name in its SKILL.md, which `/context` lists) or a command's path | any file | Listed to nobody and hidden from the `/` menu. "Plugin skills are not affected" |
| Skill from a plugin | `permissions.deny` rule `Skill(<plugin:name>)` | any file | Docs: "Hide from Claude via permissions". The size saved is not stated |
| MCP server | `permissions.deny` rule `mcp__<server>__*` ("." and space in the name become "_") | any file | Bare-name and glob deny rules remove the tools from Claude's context |
| One MCP tool | `permissions.deny` rule `mcp__<server>__<tool>` | any file | Same, per tool |
| Built-in tool | `permissions.deny` rule `<Tool>` (for example `WebSearch`) | any file | "A bare tool name like `Bash` removes the tool from Claude's context entirely". /context reports one total for all built-in tools, so single tools show no size. EndConversation cannot be removed and ToolSearch is left out on purpose |
| System prompt, MCP server instructions | none | | No documented switch |

#### Denied rows stay listed

`/context` leaves out what settings deny, so a denied row is drawn from settings, not from the report: "denied" comes only from the snapshot's `Denials` (every `permissions.deny` rule, the winning `skillOverrides` value per key when it is `off` or `user-invocable-only`, `deniedMcpServers` `{"serverName": …}` entries, `disabledMcpjsonServers`, and `/mcp`'s `disabledMcpServers` in `~/.claude.json`, each with its file and key path), and "listed" only from `/context`. A denied row keeps its place in its group (Skills, a plugin's skills, an MCP server), after the rows that load, struck through, with "Denied" where the size was; it adds no tokens. Its tooltip names each denying entry and its file. When `/context` left it out the row comes back from what an earlier run of the same directory and flags listed (`EarlierSkills`, `EarlierMcpTools`, kept in host memory per baseline entry, so lost on restart), the skill and command files the resolver lists (`Skills`: name, override key, scope, path), plugin parts, the servers the snapshot declares or `claude mcp list` reached, and what a denial names outright (`Skill(name)`, an override key, `mcp__server`, `mcp__server__tool`, a server list entry). A group whose category `/context` dropped (every skill or every MCP tool denied) returns at 0. Not covered: a bundled skill denied by a wildcard and never listed since the host started.

Rule forms that deny a skill: bare `Skill`, `Skill(name)`, `Skill(plugin:name)`, `Skill(name *)` and patterns with `*` (`Skill(plugin:*)`); a server: `mcp__server`, `mcp__server__*` and a pattern ending in one `*` that covers the server's prefix (`mcp__*`); a tool: its exact name, a pattern, or its server's rules. A rule with a specifier such as `Bash(rm *)` does not hide a tool. `skillOverrides` never reaches a plugin's skill. The right-click menu of a denied row has one entry per denial: "Turn ... back on" removes exactly that entry (a rule, an override key, a `deniedMcpServers` entry in either form) and its review dialog offers only the file that holds it. A denial the pane does not write (managed settings, `disabledMcpjsonServers`, `~/.claude.json`) instead opens that file at the entry. The pane's own MCP switch (Capabilities) writes `{"serverName": …}`: a plain string there is ignored by Claude Code and is not shown as a denial.

Checked against claude 2.1.332 (`/context --output-format json` in a scratch config): `skillOverrides` `off` and `user-invocable-only` drop a skill or command from `/context` (`name-only` does not), bare `Skill` and `Skill(*)` drop every skill and the Skills category, `Skill(name)` and other skill patterns leave the listing as it was (a newer CLI may drop them; the pane handles both), `mcp__server`, `mcp__server__*`, `mcp__*`, a tool rule, `deniedMcpServers` objects and `disabledMcpjsonServers` drop the server's tools (every one gone drops the MCP categories), a plain `deniedMcpServers` string does nothing, and custom agents stay listed under any `Agent` or `Task` rule (the table shows agents as one category row, so none can vanish). `ClaudeContextChecks.DeniedItemsStayListed` and `ClaudeCodeChecks.DeniedEntries` cover this.

Documented but not offered yet: `claudeMdExcludes` (memory files; not the managed CLAUDE.md), `autoMemoryEnabled` / `CLAUDE_CODE_DISABLE_AUTO_MEMORY`, `disabledMcpjsonServers` (a server of a project's .mcp.json, which also stops the server connecting), `disableClaudeAiConnectors`, `enabledPlugins` (turns a plugin's skills, servers and hooks off). Not confirmed by the docs, so left out: how many tokens a `Skill()` deny saves, that a deny rule drops a server's instructions, and per-tool sizes of built-in tools.

## Status and recovery

Activation owns the process poll, bridge, terminal environment, revive hook and status route.
Disable removes them and stops reading Claude configuration and polling processes. Nested agents
do not replace an outer terminal agent record, and the descendant search never descends through another tereditor app (`Tereditor.UI`/`tereditor` process), so agents in a nested tereditor's terminals never mark the outer tab. The poll skips zombie processes (`ps` state Z): an agent that exited
but is not yet reaped keeps its name, and must still clear its record.

The status URL includes a host-minted terminal token. Its POST resolves the terminal, reads known
events leniently and publishes a keyed status push. `statusSnapshot` returns an array, one row per
reporting tab. The UI folds all pushes through one store and hydrates workspaces on first use.
Facts-only pushes retain prior status, plan and usage. Closing/clearing a terminal forgets its cache.

Session start is idle; prompt submit/tool completion running; permission request blocked; Stop done;
Stop failure failed. A continuation's Stop still settles status with notifications suppressed.

Each live push that settles a terminal blocked, done or failed asks core for an away notification
(`NotifyAttention`), unless the report says `notify: false`. The title follows the fork ("Claude needs
you", "Claude finished", "Claude hit an error", with the reported project); the body is the report's
summary, response, query or error type, else a pointer to the terminal. Hydrated snapshot rows and
facts-only pushes never ask, an interrupted run settles idle and so stays silent, and a request is
dropped when the terminal's status has moved on before it is shown. Whether it is shown is core's
decision: only while no tereditor window is focused and the host's notification setting is on.
Interrupts fire no CLI hook, so the host polls the transcript's last conversation turn, ignoring
bookkeeping and rejecting markers older than the current running turn. The poll (once a second per
running tab, the last 16 KB) parses only whole object lines: the empty piece after the final newline and
a line cut by the tail are skipped, so it throws no exception (`--memory-workload` measures it).

Token usage is read from the hook's transcript path, incrementally over complete lines, in 64 KB chunks
parsed from UTF-8 (a longer line grows the buffer for that read only), so a long transcript is never loaded
whole (`--memory-workload`). Streaming
blocks with one message id count once at the last usage; subagent transcripts contribute too.
There is no estimated usage or subscription cost. Older hooks without a transcript path retain the
fork's standard-directory fallback. That directory is `<CLAUDE_CONFIG_DIR or ~/.claude>/projects/<cwd
with every character but an ASCII letter or digit as ->/<session>.jsonl` (`AgentResume.ExpectedTranscriptPath`,
verified against claude 2.1.308, which also resolves the cwd's symlinks): a tab's record id plus its
directory names its transcript before the file exists.

Session ids are tereditor's. Every launch that starts a new conversation (no `--continue`, `--resume`,
`--teleport`, `--fork-session`, `--session-id` or `--print` among its arguments) gets a fresh UUID as
`--session-id <uuid>`, placed before any positional prompt. Process detection reads the id from the
command line (`--session-id`, or `--resume` with an id; never a fork) the moment it sees the new process,
so the record names the session before any hook reports. A later report with a different session id
(/clear, /resume, a fork) replaces the record's id.

Revive retains invocation flags, removes old positional prompts and resume/continue/session-id flags,
and runs the result as the revived terminal's program (`RevivePrefill.Program`): nothing is typed into a
shell. A record with an id always revives that id: `--resume <id>` when its transcript exists, otherwise
`--session-id <id>` to start it again under the same id (claude refuses `--session-id` for an id whose
transcript exists, and `--resume` of an unsaved id). Two tabs in one directory therefore each resume
their own session. Only a legacy record without an id keeps the fork's `--continue` fallback. When the
agent exits the tab is an interactive shell in the same directory. The host never runs that revival on
its own: the tab offers it and runs it only when the user chooses Resume and no other process has the
session open (Host Plugins.SPEC, Terminals). The hook's `Fresh` command is the same invocation with
`--session-id` of a new id, for Start fresh. When the process poll sees a Claude in a terminal it records its pid and
start time on the tab's agent record (`AgentPid`, `AgentStarted`), and they persist across restarts: if the app (and
with it the terminal) went away while that Claude kept running, the revived tab recognizes it as its own (same pid and
start time) and says the session "is still running in an earlier tereditor terminal (pid …)", offering Start fresh and,
when it is not an ancestor of the tab or the app, Quit that process and resume, which ends it only after the user
confirms. A pid reused by another process (another start time) is not taken for it, and a Claude tereditor did not
start keeps the "which tereditor did not start" refusal with Start fresh only. A tab whose terminal is still hosted
just reattaches and is never offered anything. Blueprint's independent revive
hook contributes submit without consuming this plugin's text.

Settings › Claude Code shows the Model source control from Model providers as its first setting, above everything else (Plugin API `UiSlots.ModelSourceView`): the agent's own provider (default) or a provider the user added that speaks the Anthropic Messages API, or Amazon Bedrock or Google Vertex AI once their plugins are set up. A Bedrock or Vertex choice changes the launch: Model providers contributes only that platform's non-secret variables (`CLAUDE_CODE_USE_BEDROCK` or `CLAUDE_CODE_USE_VERTEX`, region, profile, project) to the `claude` line; the credentials stay the platform's own. A provider with an Anthropic Messages API starts Claude Code with a generated settings file (`apiKeyHelper` running its key helper, and the provider's Anthropic endpoint) as `--settings <file>` ahead of the user's own arguments; a `--settings` of its own blocks the launch with a plain reason, since two may not merge. With that plugin off the page shows one hint line and nothing else changes. Claude Code does not depend on Model providers; its manifest declares `agentRouting` (Anthropic Messages through a settings file; Bedrock and Vertex with the platform's credentials through the environment).

## IDE and UI

The bridge writes a private discovery lock and checks its token before upgrading a connection.
An agent identifies its process before gaining a workspace. From then on it hears only that
workspace's selections and its tool calls act there, whichever workspace the user touched last; a
session tereditor did not start takes the workspace of the last selection. Selections are kept per
workspace. Selection and document-close events, and a client reading a workspace's terminal
statuses, remember the owning app client; IDE actions are addressed to that client and open in the
window showing the workspace.

The protocol's shapes are read off the CLI itself and Anthropic's VS Code and JetBrains extensions,
not the fork. The CLI listens for two notifications. `selection_changed` carries zero-based
positions and `isEmpty`; the plugin's contract counts from one and the bridge converts. `at_mentioned`
has the CLI type `@path#L<start>-<end>` at its prompt's cursor, nothing reaching the model until the
user submits: the plugin offers it as a file action (W21) on Files rows, the code editor and the
Markdown preview while the workspace runs a Claude terminal, sends it to every session of the
workspace as the JetBrains extension does, and selects the terminal when there is one. No
notification exists for a closed tab, so a close only forgets the selection the tab held.

Tool replies are JSON for the tools that describe state (`tabs` with `uri`, `isActive`, `label` and
`isDirty`; folders with `uri` and a `rootPath`; `Document not open: <path>`) and the words the CLI
compares for the rest: `TAB_CLOSED` or `Tab not found`, `CLOSED_<n>_DIFF_TABS`, `Opened file: <path>`.
`close_tab` takes the name the CLI gave `openDiff` or a file's absolute path, and closes only a tab
`openFile` or `openDiff` newly opened for that workspace's Claude, matched exactly by that name; a tab the user
already had open, or a file sharing only its bare name, stays (`Tab not found`). The record forgets a tab once it
closes by any means, and a whole workspace when it is removed. `openFile` reveals the
line where `startText` first occurs. `openDiff` still opens the target file and answers
`diffShown: false`, which the CLI treats as a failed diff and answers by asking in its own terminal:
Git diff tabs do not represent unsaved proposed content, so `FILE_SAVED` and `DIFF_REJECTED` have
nothing to stand on yet. `closeAllDiffTabs`, which the CLI sends on every submitted prompt, closes
nothing: every open diff or Changes tab is the user's own, since `openDiff` opens none. `getDiagnostics` and `executeCode` are not offered.

UI contributions are the Claude Code content of the Agent pane (Context/Settings/Capabilities/Account tabs, owned by Claude terminals and `claude-chat` documents; a focused terminal pins that session's Context, MCP and usage reads through `Focus`, and a focused chat shows workspace-level Context: the chat host exposes no model, effort or permission mode to the pane), compiled settings section,
workspace launcher, generic `claude` launcher, status tab decorations and one terminal accessory
combining facts, model/effort chips, plan, tokens, attach and session `/ide` switch, and a terminal tab menu
item, Copy session ID (Plugin API W26), offered while the tab's agent record is Claude's and has a session id and copying
that bare id, the one `claude --resume` takes; it is hidden, not disabled, otherwise.
Tab marks refresh as soon as the host identifies or clears Claude in a terminal, without switching
tabs or reopening a pane. The host agent record remains the source of truth for terminal identity.
The Agent pane draws the tab selector (it scrolls horizontally when narrow without a visible scrollbar or extra header height).
Each workspace retains its content and the pane its selected tab. An unchanged configuration/capability result
preserves the body, scope and surface controls, including local input and scroll state.
The generic launcher supplies a fresh Claude SVG icon through its owning asset reader for
consumer plugins, at the requested size and theme tint.
The launcher's model presets are the aliases opus, fable, sonnet and haiku (`ClaudeLaunch.Models`).

The terminal's model and effort chips show what Claude Code's hooks last reported (`model` and `effort.level` in the
hook input, `model_switch` for a switch), with a tooltip saying so: no authoritative live source for a session's model
or effort exists, so tereditor never drives Claude's TUI to change them and keeps no state for a choice. The chips come
from the shared `TerminalFacts.OpenerChip` (Agent.UI, also used by Codex's terminal). A click only opens Claude's own
picker: it types `/model` or `/effort` plus Enter once and focuses the terminal, and the user chooses inside Claude.
Before typing, the click reads the bottom of the screen off the UI thread and goes through the Agent UI `PromptGuard`
([Agent UI](../Tereditor.Plugins.Agent.UI/SPEC.md)) with Claude's prompt glyph `❯`, its picker row (`❯ 1.`) and its
placeholder (`Message @agent…`): a draft or a screen that is not the prompt types nothing and shows the guard's notice.
After the read the click checks the tab is still the same. The `/ide` chip types `/ide on|off` through the same guard.
The chips are disabled with a tooltip while the session is Running, and their automation names are `Open model picker`
and `Open effort picker`. The accessory also registers the tab as an `AgentPrompts` target while Claude runs there,
with the same classifier and `ClaudeTerminalAccessory.InputStatus` over the hook status (Blocked is a dialog; no report
yet, as at the trust prompt, is unknown), so a button press in an A2UI surface is sent with Enter only at an idle, empty prompt.
Launch-time model and effort (launcher, Settings defaults, `--model`/`--effort`) are separate.
Launch flags use shell syntax appropriate to the
host, with agent view disabled by default and the host's prompt file first. Caller prompts stack
independently. The settings switches affect app-started sessions, not commands the user types.

Agent terminals request Shift+Enter as raw Escape followed by Return when neither kitty nor
modifyOtherKeys mode 2 is negotiated. Ghostty handles negotiated protocols itself. Clearing the
agent identity restores its normal encoding; the request survives terminal startup and retry.
Host-state updates retain the accessory mount.

The bundled plugin contains hooks, skills and the MCP declaration. Besides status reports, its hooks
carry code-intelligence guidance to every session and subagent (the plugin's `code-intel.sh`; silent without
`THINKRAIL_MCP_URL`, and while that server lists no `lsp_navigate`, which the script asks with `tools/list` each time, so
Enable LSP off silences running sessions too; without curl or an answer the reminder stays): a short reminder naming `lsp_navigate` and `lsp_diagnostics` at session and subagent start, and a
rate-limited advisory note on code-symbol searches. The note never carries a permission decision and the script always exits 0.
The Bash hook sits in its own PreToolUse group with one handler per tool the script can advise on (`rg`, `grep`, `egrep`,
`git grep`, `sed`), each with an `if` condition (`Bash(rg *)` and so on). Claude Code evaluates `if` (permission-rule syntax, one
rule per handler, tool events only) since 2.1.85 (docs: code.claude.com/docs/en/hooks, "Common fields" and "How `if` patterns match
Bash commands"; checked against 2.1.334's docs). Every other Bash call spawns no process. A CLI that ignores `if` runs the script
for every Bash call, and the script filters itself, so no version gate is needed; the plugin already needs 2.1.251
(`PostModelSwitch`). A compound command with two of these tools runs the script once per matching handler: the note stays advisory.
The status hooks (`on-*.sh`) and `edit-diagnostics.sh` carry no `if`: they must see every tool call (or the host decides by
file type), and one rule cannot name Edit, Write and NotebookEdit. Codex's hooks.json has no `if` field; Pi and omp have no hook file.

Two hooks close the gaps to Claude Code's built-in LSP tool (https://code.claude.com/docs/en/tools-reference#lsp-tool-behavior),
which tereditor never enables: it would start a second set of language servers.
- Diagnostics after edits: a `PostToolUse` hook on `Edit|Write|NotebookEdit` (`edit-diagnostics.sh`, timeout 10 s) POSTs the
  hook input to `$THINKRAIL_MCP_URL/edit-diagnostics` with curl (9 s limit) and prints the answer. The host takes
  `tool_input.file_path` or `notebook_path`, finds the checkout (the terminal's workspace or another worktree of its
  project, as `lsp_diagnostics` allows) and runs `lsp_diagnostics`' per-file check against servers already running there
  only, starting none, in at most 6 s with an 8 s hard deadline. It answers the whole hook output, `hookSpecificOutput`
  with `hookEventName` `PostToolUse` and `additionalContext` (https://code.claude.com/docs/en/hooks), or 204 when there is
  nothing to say: a header line, then one `path:line:column severity code message` line per error, then per warning
  (1-based; information and hints hidden), at most 20, then `… and N more`, then one line per file whose server is not
  running (skipped, nothing started) or that was not ready in time. Files no server handles and files outside the project
  stay silent, as do clean edits. The script is silent without `THINKRAIL_MCP_URL` or curl, when the host is gone or
  refuses the token, and prints one short note when the host does not answer in time.
- No prompt for reading: a `PreToolUse` hook on the six `lsp_*` tools (`lsp-permission.sh`, POSIX sh and awk) returns
  `permissionDecision: "allow"`, which skips the permission prompt while deny and ask rules still apply
  (https://code.claude.com/docs/en/permissions#extend-permissions-with-hooks), for `lsp_navigate` and `lsp_diagnostics`,
  `lsp_status` reads (status, servers, catalog, capabilities, configurationSchema, configuration, logs, projects),
  `lsp_code_actions` list and preview, and `lsp_rename` and `lsp_format` preview, the defaults included. Calls that write
  (`apply`) or change servers or saved settings (retry, restart, stop, configure) get no decision and keep Claude Code's
  normal flow, like Edit. It fails closed: every `operation` key in the input must name an approved operation. MCP
  `readOnlyHint` was not used: Claude Code reads it only to retry and parallelize calls (https://code.claude.com/docs/en/mcp).

Every launcher command receives
`--plugin-dir` using a host-provided directory, even when the prompt appendix is disabled. Revived
sessions use the current build’s directory, replacing an old tereditor-owned path while preserving
other plugin directories. Paths are quoted for the launcher’s shell. There is no install/update
prompt, marketplace registration, user-settings edit or background cache maintenance for this
integration. Existing user-installed copies are not removed. Reports POST rather than emitting
OSC 777, which unrelated terminals interpret as user notifications.

## Chat mode (UI)

The chat view and its wire records are not part of this plugin: they live in `Tereditor.Plugins.Chat` (contract) and
`Tereditor.Plugins.Chat.UI` (view), described in `src/Tereditor.Plugins.Chat/SPEC.md`, so another agent protocol can reuse them. This
plugin gives the view a `ChatAgent` (`ClaudeChat`): its names, the `claude-chat` document scheme and icon, the effort levels, the CLI's
permission modes and the help link; it keeps the launcher (`ChatLauncher`) and its settings. The rows below describe the shared view.

### Upstream chat mapping

The chat view follows ThinkRail's web chat (`apps/web/src/chat`) in layout and vocabulary, over Claude Code's contract and a drawn, virtualized list. Left out on purpose: Pi-specific parts (provider switching, remote model catalogs, extension UI dialogs, templates and slots, review packages) and anything that needs data `ChatContract` lacks.

| Upstream | Here | Notes |
| --- | --- | --- |
| `Composer.tsx` footer | `ChatView.Composer.cs`: a bordered shell, the input over a footer row | pickers (model, effort, permission mode), attach and Skills at the left, session stats between, working time, history, Stop, Queue/Send and its menu at the right; cwd, MCP and IDE chips under the shell. A gear chip at the end of the row opens a list of those chips with a check each; a fresh profile hides the working directory and the token spending, the choice is Claude's own (`ClaudeCodeSettings.ChatHiddenChips` in host state, shared by every Claude chat on every client; Pi and each ACP agent keep theirs, see the Chat spec), and a hidden context chip still shows once under half of the context is left. Narrow, Skills and stats give way and Send is an arrow |
| IME care, `recentPrompts`, send options | a key the input method handles (`ImeProcessed`) never sends; Enter sends (or Ctrl/Cmd+Enter, a stored option); Up and Down walk this chat's prompts then earlier chats' (30 kept, client-local) | the send menu offers Queue and Stop and send; there is no mid-turn steering, so no steer option |
| `promptImages`, `imageAttachment` | image attachments show a thumbnail chip decoded off the UI thread; paste and drop add files and images | |
| `ModelEffortPicker`, `ModelSelector`, `ThinkingSelector`, `pickerGroups`, `modelVisibility`, `modelPicker`, `useModelPreferences` | `ChatView.Pickers.cs` and `ModelPicks`: a searchable list (upstream's fuzzy score) with Favorites, Recent and families as groups, a star and a hide control per model, hidden models behind a toggle, arrow keys and Enter; effort levels with the current one checked | the group is the host's provider when it names one, else the family; the thinking selector offers the levels the current model reports; a change under way (`ChatHeader.Pending`) shows on its chip; favorites, recents and hidden models are stored through the plugin's client-local preference, never in a project |
| `SkillsButton`, `SkillsDialog` | Skills button listing `ChatHeader.Commands` whose source is a skill | picking inserts the command |
| `QueueStrip` | strip above the composer listing the user items marked queued, each with Send now (only when the header has `CanSendQueuedNow`), Edit (inline, then Send) and Remove | `chatSendQueuedNow`, `chatDequeue` and `chatEditQueued`; a message the CLI already took up stays and the strip says so; a remove push drops an item from the list, its group and its thread |
| `SessionStatsBar`, `StreamIndicator`, context pie (`sv0`) | stats text, the context pie and "Working" with elapsed seconds (or the CLI's activity word) in the footer | from `ChatHeader.Usage` and `Activity`; a UI timer, no I/O |
| `ChatHeader` | the title and a past-conversations flyout (a `Search sessions…` box over the host's sessions, newest first; `Loading sessions…`, `No sessions yet`, `No sessions found`); there is no New chat button, a new conversation comes from the `/` menu or Start work | the title is not editable: the contract has no rename; no Web tab, groups or archive |
| `HistoryOverlay`, `useHistorySearch` | a full overlay: prompts first, Tab zooms to messages and a preview, arrows and Enter jump to the row, Esc closes | scoped to this chat; the contract has no wider search |
| `rows.ts`, `turns.tsx`, `ActivityGroup`, `activityBreadcrumbs`, `ThinkingGroup` | `ChatTranscript` folds consecutive routine tools and thinking into one activity row with a breadcrumb; opened, tools nest under the thinking that led to them | a plain user message over 500 characters folds to a preview with Show more |
| `ToolCard`, `tools/*` | drawn by `ChatRowLayout.Tool` from the words in `ToolCards`; see the tool call card row below | |
| `planKit`, `planView` | plan card for `ExitPlanMode` in the request panel above the composer (and in the list as a tool card): the plan as selectable text, `Yes, and auto-accept`, `Yes, and manually approve edits`, `No, keep planning` / `Send feedback and keep planning`, and `Comment on selection`, which sends `ChatPlanComment(quote, comment)` | the plan is plain text in the panel, Markdown in the list card |
| `SubagentTranscriptDialog`, `tools/subagent` | Task cards nest their thread and open it in a dialog (a second virtualized list) that stays live | |
| `BackgroundCommandCompletion` | a finished shell, monitor or workflow task leaves a notice in the conversation | read from `ChatHeader.Tasks` transitions |
| Skill invocation card | the Skill tool's card keeps the skill's name in its header and the request beneath | |
| `Markdown`, `markdownBlocks`, `assistantLinks`, `FileChip`, `CopyButton` | drawn Markdown by block; web links only for http, https and mailto; `path[:line[:col]]` and `path#Lline` in links and code spans are file chips that open the file at the line through the editor API, refusing parent segments and paths outside the chat's directory; hover Copy on replies | |
| `virtualRows`, `rowHeightEstimates`, `readingBand`, `scrollGeometry`, `useChatScroll` | `ChatList`: one drawn surface inside a scroll viewer, as the kit's trees draw; only the rows near the viewport are laid out and drawn, none owns a control | row heights are measured (kept by item, revision and width) or estimated by `ChatRowEstimates`, so the scrollbar is sized from guesses refined as rows come into view; the reading band (a line a tenth of the viewport, 48 to 80 pixels, below the top) names the row and offset into it that is put back when heights above change, rows are inserted or removed, the width changes or the tab is shown again; stick-to-bottom with jump to latest; item stubs expose a list of items to assistive technology |
| text selection (the webview's native selection) | `ChatList` keeps a selection layer over the drawn rows: anchor and focus are a row id and a character offset into the row's selectable text (its text runs joined by a line break), so they survive virtualization, streaming growth and height changes; highlight is painted from `TextLayout` hit-test ranges with `Ui.TextSelection`; drag within and across rows with edge auto-scroll, double click a word, triple click a paragraph or line, Shift+click extends, Cmd/Ctrl+A selects the transcript, Cmd/Ctrl+C and a context menu Copy put the plain text on the clipboard; a link activates on release only when the pointer did not drag; rows far from the viewport are read in short slices for copy and are never kept | the plan card's `SelectableTextBlock` with Comment on selection sends `ChatPlanComment(quote, comment)` |
| tool call card (3.2 to 3.5), thinking blocks (3.3) | `ToolCards` holds the words and `ChatRowLayout.Tool` draws them: a status dot (accent while pending, red for a failed call, warning for a denied one, green otherwise; drawn still, not blinking), a bold name and a monospace secondary text per tool as in the extension's table (Bash description else command; `Read basename (lines a-b)` or `(from line n)`; Edit and Write basename; `Glob pattern: "p"`; `Grep "p" (in path, glob: g, type: t)`; `<skill> skill`; `Update Todos`; `Web Fetch url`; `Web Search query`; `Edit Notebook Cell file:cell`; `Artifact path`; `Sent files`; `Agent: description` (`Agent: @name · description` for a named agent); `Message to @name` (SendMessage) and `Create Task`, `Update Task`, `Read Task`, `List Tasks` (see "Agent teams in the chat"); MCP `<Server humanised> [<tool>]` with the first present of query, message, channel (as `#channel`), repo, url (hostname), path, title, search, text, cut with an ellipsis at 40 characters, 30 for text; `Claude in Chrome [Tool]`), a secondary line under it (Edit: added, removed or `Modified` from the line counts, `Edit failed`; Write: its line count while running, `Write succeeded`, `Write failed`; Glob, Grep and Search: `No matches found`, `1 line of output`, `N lines of output`; NotebookEdit status; `Fetched from url`; WebSearch `Allowed: .. \u00B7 Blocked: ..`), and, when the card is open, the IN and OUT rows: a label, then the text in a bordered box clipped to 60 pixels with a fade, which opens whole in a dialog titled `<Tool> tool input` or `output` (an output the wire cut is fetched first) when it is over 250 characters or three lines. The Agent card has IN (the prompt) only and `Open thread`; Read, Skill, Edit, Write, Grep, Glob, Search, WebFetch, WebSearch, Artifact and SendUserFile have no IN or OUT of their own (a failed call still shows its OUT); `ToolSearch` is never drawn; every other tool is the generic card with the input as indented JSON. A thinking block is collapsed, `Thinking...` with ` \u00B7 N tokens` while it streams, `Thought for Ns` (rounded seconds from `ChatThinkingItem.DurationMs`) after and `Thinking` when no duration is known (a transcript replay); one without text is a static label | the extension's `Edit` line for an equal count of added and removed lines is read as `Modified`; the header of a card is a single line, not clamped to two |
| composer and chrome (4.1 to 4.9) | Shift+Tab (anywhere in the view) cycles `ChatHeader.PermissionModes` (the machine's own list when the host sent none), and the mode button's tooltip is `<description>. Click to change, or press Shift+Tab to cycle.`; the `/` menu groups entries under Context, Model, Customize, Settings, Slash Commands, Support and MCP servers in that order (a CLI command sits in its `ChatCommand.Section`, an unknown section follows Slash Commands, `No matching commands` when none match), with a `/` button titled `Show command menu (/)`; finished `@path`, `@"path with spaces"` and `#L10-20` mentions show as removable chips above the input; the context pie shows only with under 50% of the window left, its tooltip `N% of context remaining until auto-compact.` and a click sends `/compact`; the working word is `ChatHeader.Activity` with `...` (`Compacting...`); `ChatHeader.Banner` is a dismissible banner remembered by its key; Rewind opens a dialog titled `Rewind` that shows `Checking code changes…` from `chatRewindPreview`, then `N lines will be removed and M lines will be added across K files:` with the files and `Rewinding does not affect files edited manually or via bash.`, or `The code has not changed, so no code will be restored.`, with `Restore conversation` / `Restore code and conversation` and `Never mind`; the `Waiting for permission…` and `Waiting for your answer…` placeholders are the extension's; Esc interrupts a running turn from anywhere unless a request is waiting, a menu is open or the history overlay is; bash mode: a `!` typed first into an empty box (when the header has `CanRunShell`) turns it into a shell prompt (a bold accent `!` before the input, the placeholder `Run a shell command`), the `/` and `@` menus and mention chips are off, Enter runs the command instead of sending it and the box returns to messages, Up and Down recall the commands run in the chat, and Esc (taking priority over interrupting the turn) or Backspace on an empty box leaves the mode, Esc keeping the text; a draft in bash mode is kept on this client only (with a leading `!`) and never shared; the command's card shows `! command`, its state (`running…`, `stopped`, `exit N`) and Stop while it runs, and cannot be folded while it runs | built-in menu actions are only Attach file…, Resume conversation (unless the header sets `NoResume`), New conversation, Switch model… and View help docs (when the agent has a help link); Customize and Settings are empty unless the host names them; the rest are left out (below); the pie's window is the context window less the output the model may reserve (at most 20,000 tokens) and a 13,000-token buffer, the extension's own constants (`Pf5` and `_v0` in its bundle); the stats bar with its five-cell context meter stays beside the pie; mentions are chips beside a plain-text input, not inside it; past conversations have no Web tab, groups or archive; wording that is not the extension's is listed under Neutral phrases below |
| `AskUserQuestionCard`, `askState` | question panel above the composer for `ChatQuestionItem`: tabs for several questions, single and multi select, `Type your answer…`, `Submit answers` and `No` through `chatAnswerQuestion`, Esc declines; a single-select question where an option has `Preview` shows a side pane after a 150 ms hover (the Markdown, or `No preview for this option`); answered, the row in the list folds to the answers | the draft lives in the transcript, so it survives the row's replacement; the card's texts (header, tabs, question, option labels and descriptions, hint) are `SelectableTextBlock`s, and a press and release on one that did not drag still clicks its tab or option, a drag only selects (selection stays within one text block); a multi-select question never shows the pane |
| permission request | one panel above the composer, first in first out, the list dimmed behind it: the extension's question per tool, `Yes` / `Yes, allow ...` / `No` answered with 1, 2, 3 or Enter, Left and Right choosing where the rule is saved, a reason box, Esc declines, an editable Bash command | the request leaves no row of its own; the tool's card stays in the list |
| failure, compaction, retry and restart notices | by `ChatNoticeItem.Category`: a failure card with Try again (the last prompt sent again) when retryable, a rule for compaction, quiet lines for retry and restart | |
| `RequestReviewCard` | a review tool's verdict (tool name ending `request_review`, a JSON output with `verdict`, `itemTitle` and `findings`) reads as a summary line and the findings | the other tereditor review cards (`ResolveCommentCard`, `SpecToolCard`) are ordinary tool cards: their results are not shaped for it in a chat's tool output |

### Attachments and paste

Paste belongs to the composer, not to its text box: Cmd/Ctrl+V, Shift+Insert and the box's own Paste take one road, which tries files, then an image (Avalonia's bitmap format, which reads PNG and, on macOS, TIFF), then text, and only text goes into the box (big text as a token, see "Pasted text" in `src/Tereditor.Plugins.Chat/SPEC.md`). A box alone would ignore a clipboard that holds an image and no text. An image or PDF (pasted, dropped or picked) is read on the UI machine, capped at 5 MB with a message, shown as a chip with a thumbnail and a remove control (an image is also an `[Image #N]` token in the box, see "Image pointers" in the Chat SPEC; removing the chip removes the token), and sent in `ChatAttachment.Data` with its `MediaType`: the host turns it into a base64 `image` (or `document`) content block in the stream-json user message, refuses more than 8 MB, and keeps only the name in the transcript, so a host on another machine needs no path. Other files are `@path` mentions. Checked on the headless in-memory clipboard (key, Shift+Insert, files, text only, the size cap) and, host-side, by a fake CLI that asserts it received the image block; not checked against the real macOS pasteboard.

### Composer layout

The chat has no header of its own: no title row and no start banner, the list starts at the first row, and the tab carries the name; past conversations open from the `+` popup. The composer is one calm bubble over a plain footer. The shell is the only element with a border and a radius: a raised surface (`ChatPopup.Raised`, a step lighter than the page in every theme), radius 18, a soft `Ui.ControlBorder` border that turns `Ui.ControlBorderActive` while the input has focus, equal padding. The input sits on it with no border, fill or radius in any state (normal, hover, focus, disabled). Inside the box, above the input, are the content chips: the editor-selection chip, attachment chips and `@` mentions; at the right of the input are the working time, history search, the Queue chevron while a turn runs, and the round Stop and Send (an arrow-up glyph, primary when there is text; Stop replaces nothing but sits beside it while the turn runs; Queue is the chevron's menu). The round buttons are as tall as one line of input, so the shell's top, right and bottom insets around them are equal. Below the box, outside it, is one footer row of plain controls with only a `Ui.Hover` wash: at the left the `+` button (a warning dot when an MCP server is down) and the context pie; between them a quiet usage line with a tooltip naming each figure; at the right the model (normal tone) with the effort beside it (muted, shortened away when room runs short) and the mode (muted) as plain text with a small down arrow always shown; the model button's menu lists a flagship per family (the first the CLI lists; a family is the alias or the word after `claude-`, so a family tereditor has never heard of, such as Fable, is listed like Opus, Sonnet and Haiku, with the CLI's description and the efforts it lists for that model) as radio rows, then Effort, a submenu of the levels, and More models, which opens the searchable list from the model button; a row that opens a further list (Effort, More models, Past conversations, Skills) ends in a chevron, a row that acts, toggles or opens a dialog (`File…`) does not; then the chips the terminal shows: the Chrome the child was launched with (`ChatHeader.Chrome`), the folder, the IDE context switch, attach and the environment chips (mise, direnv, JVM) other plugins offer through `TerminalAccessoryRegistration.ForWorkspace`. The `+` opens a menu with Past conversations, Skills, the command menu, the IDE context switch (a check row, checked when on) and the MCP servers (their count, `N (M down)`, with each server's status in the tooltip). Every row of the `+` menu shares one grid: a fixed icon slot (a check row draws its mark in that slot, at the icon size), the label, then the hint ending at one right edge; rows are equally tall, and a row's tooltip opens beside the menu, never over the composer below it (`--claude-chat-ui` measures heights, label x, slot width and hint edge). The usage popover names each figure instead of repeating the footer line. As the measured width shrinks the footer gives way in this order: the usage line goes, the values shorten (`default effort` is `default`, `Accept edits` is `edits`), the working time goes, history goes; the chips never go: when they do not fit on one line they wrap onto a second. A wider view relaxes the footer to a lower level only when that level fits with 28 pixels to spare and the view is 28 pixels wider than the width at which that level last failed to fit (a freshly rebuilt footer measures smaller than a settled one, so the measurement alone cannot be trusted), so dragging an edge back and forth over a boundary does not flip it. The editor-selection chip, shown while IDE context is on, reads `name, N lines` with `#Lstart-end` for a selection, `name: “quote…”` (full text in the tooltip) for text selected in a rendered preview that maps to no source lines (the editor event then carries `Mapped: false`; the terminal and Codex ignore such events), or the open file's name alone, lighter; it follows the selection live, its `×` leaves it out of the next prompt, and sending clears it; the prompt carries `@path#Lstart-end`, `@path`, or `@path` plus the quote as a block quote. The usage chip opens a popover with the tokens, cost, context meter and Compact now. When a paste finds nothing the box can use, a line under the input says `Nothing to paste. The clipboard has: <format names>` (or `... is empty.`); that wording is neutral, mine.

### Command, mention and Skills menus

One compact list for all three: as wide as the composer box, above it, no taller than two fifths of the chat, one fixed-height row per entry (the name semibold in a 168 px column, the description after it, muted and ellipsized to one line; the whole text, argument hint included, is the tooltip and the accessible name), section titles as small muted caps labels with room above them, and a virtualizing list, so with hundreds of skills only the rows in view exist. Filtering is as you type and the keys are unchanged.

The `@` menu completes a path query (`/`, `~`, `./`, `../`, a drive) with `chatCompletePath` and searches the workspace with `chatFiles` otherwise, both served by the shared `ChatFileSearch`; the rules are in [Chat](../Tereditor.Plugins.Chat/SPEC.md#mention-completion). The workspace search follows Claude Code's terminal: files and the directories above them from `git ls-files`, submodules included (a folder that is not a repository is walked instead, skipping dependency and build directories, at most 20,000 entries), matched fuzzily and ranked (the name equals the query, starts with it, contains it, the path contains it, then the query as a subsequence of the name, then of the path), an empty query listing the top level, at most 50; a relative query with a separator that finds nothing there falls back to the directory listing. The Claude Code host sends the `@path` text unchanged and the CLI reads it: its bundle (`cli.js`) takes `@"…"` and `@path` out of the prompt text and expands `~` and `~/` against the home of the machine it runs on, with other relative paths against its working directory; a path outside it is subject to Claude Code's own read permission. Read from the bundle, not run against a live Claude Code in a stream-json session.

### Chat zoom

Each chat zooms by itself, like a terminal's font and unlike the page: Ctrl or Cmd with the wheel, a trackpad pinch (magnify), a touch pinch on Android, and Mod+=, Mod+- and Mod+0 while the chat has focus (the window's page-zoom chords stand aside for a focused chat through `ZoomChords`; anywhere else they zoom the page). The range is 60% to 250%, remembered per chat id in the `chat-zoom` preference, and the level shows briefly in a floating plate that moves nothing. The whole chat sits in a layout transform, so the list, panels, composer and dialogs-in-place reflow at the scaled width: row layouts are cached by item, revision and width, and the scale is carried by the width, so no cache needs a second key; row estimates and the reading band, selection and hit rectangles work in the chat's own units. The popups (menus, flyouts) are outside the transform and keep the page's size.

### Resizing and page zoom

A change of the list's width (the page zoom steps the width) drops nothing: layouts are keyed by item, revision and width, so those at the old width stop matching and are trimmed after the next draw. The rows in and near the viewport are laid out once, in the measure that sees the new width, so the first frame at that width already has true heights and the settling pass has nothing to correct. That range is where the view is going (the end while following, else the row being read back on the reading band), not the old offset, which names other rows once the heights above it changed. The list puts the end or the row being read back in the arrange of that same layout pass, keeping the band's place in the row's text rather than its distance from the row's top, so a zoom step never shows the rows filling in down the view over a few frames. The footer is fitted to the width in the chat's own units once per frame, not once per size step. Checked by counting layouts built and settling passes across zoom steps over 20,000 rows, and, for chat zoom (`ChatZoomOnePass`), that after the one layout pass of a step no frame corrects a row's height, the offset no longer moves, the end or the reading row is kept and no control of the chat is made again; whether it looks calmer on screen has not been judged.

### Picking an answer

A pick in the question panel repaints in place: the option marks (fixed-size, same border and inset chosen or not, selection by color only), the tab ticks and Submit's enabled state change, and the panel, the transcript rows and the list's layouts are untouched. The draft lives in the transcript but a pending question draws nothing in the list, so storing it replaces no row; a row that draws nothing is estimated at zero height, so replacing one never shifts the rows around it. Only switching tab, folding the panel or a new request rebuilds the panel.

### Past conversations

The flyout lists the host's sessions newest first under Today, Yesterday, Previous 7 days and Older (local calendar days, headers with extra space above), one fixed-height line each: the title, which gives way with an ellipsis, then, right-aligned and never clipped, a muted relative time (`5m ago`, `3h ago`, `Yesterday`, `3d ago`, then `Sep 25` or `Sep 25, 2025`), the message count when the host sends it, and small markers (`this chat`, `open in another tab`, and `chat` when a tereditor chat started the session). The tooltip has the title, the full local date and time and the markers. It is bounded like the command menu and virtualized. One session has one child: `ChatSessionInfo.ChatId` names the chat of the workspace that runs a session, choosing such a session focuses that tab, choosing this chat's own does nothing, and `chatOpen` refuses a resume of a session another chat of the workspace runs (`That conversation is already open in another tab (chat <id>).`). `ChatSessionInfo.StartedIn` is `chat` when the host has a chat record for the session; it cannot say where any other session began, so a terminal session carries no label. The host derives each title from the session's first real prompt as one line: whitespace collapses, `<command-name>` wrappers read as the command with its arguments, `<local-command-…>` output and the local-command caveat are skipped, and 120 characters at most. The launcher's Resume a session (`--resume`, with or without `--fork-session`) opens this same list (`ChatView.BuildSessionList`, search box, buckets, rows) anchored on the launcher control instead of a plain menu. Pi and omp show the same list from their launchers through `ChatSessionPicker` (Chat.UI: it loads off the UI thread, a newer request cancels the older, a load over 20 seconds ends with a toast).

### Hover and focus in the drawn list

Every click target in a drawn row (Rewind, Fork, links and file chips, Show more and Show less, tool and thinking headers, Open thread, Open diff, Load full output, the open-in-full boxes, Retry) is found by its hit rectangle, with no control per row: under the pointer it gets a wash from `Ui.Hover` and an underline in the accent, and the surface a hand cursor; leaving clears both, and only the previous and the current target are repainted (as the hovered row is). From the keyboard, Tab and Shift+Tab walk the selected row's targets in reading order (whole-line toggles and the hover-only Rewind and Fork, unless the row is hovered, are skipped), the focused one wears an accent ring, and Enter or Space activates it; past the last one Tab leaves the list.

### Chat UI semantics

What is drawn per item kind (the extension's semantics, ThinkRail's look):

- A human prompt is one bubble that wears the accent (`Ui.PromptFill`, a calm accent wash over the raised surface, inside a `Ui.PromptBorder` accent-tinted outline; a clipped prompt fades into that fill), whose text is read as Markdown like a reply (single newlines stay line breaks), clipped to about three lines with Show more and Show less; Copy, Fork and Rewind sit in a strip below it, shown on hover. The bubble pads its text 12 on every side; rows are 8 apart, and the list keeps 12 above the first row and below the last, equal to the side inset (Fork and Rewind keep their strip, one label high, the only larger gap). A prompt that did not come from a human (a peer, channel or task notification) is a folded row; a queued one says `queued`; a prompt that ran ahead says `Ran at once, while Claude was working.` An image marker the CLI writes into a prompt (`[Image: source: <path>]`, or `[Image #N]`) is not shown as text: the bubble lists the file's name (or `Image #N`) in its attachment line, with the full path as the name's tooltip; a bubble of only markers shows just that line. The stored text keeps the marker, so Copy, Rewind's edit box and history search use the raw text; a marker inside a fenced code block stays as written; a selection copies what is drawn.
- An assistant reply is its Markdown by block, only the blocks near the viewport realized; Copy sits below it. Subagent traffic is not drawn in the main list; the Agent card opens it in a dialog.
- A thinking block is a collapsed line (`Thinking...`, `Thought for Ns`, `Thinking`); consecutive routine tools and thinking fold into one activity row with a breadcrumb.
- A tool call is the card described in the tool call row above; `ToolSearch` is never drawn and a result is never a row.
- Notices are drawn by category: interrupts and meta lines italic, a failure as a card with Try again, compaction as a rule, retries and restarts as quiet lines.

Selection and popups:

- A selection highlights glyphs only: each line's highlight ends at its last glyph plus a 4 px newline cue, never at the box edge, and is clipped to the clip its text draws in, so text clipped away (the IN and OUT boxes clip at 60 px) is neither highlighted, selectable nor copied. No highlight is painted in gaps between blocks or rows, and an empty row draws none.
- Every hand-built popup of the chat (the searchable model list, the past-conversations flyout, the slash and @ menu, the Skills list, the send options, the usage popover, the question preview pane) is one visual system from `ChatPopup`: one surface (`Ui.Surface`, a step lighter than the page in the dark theme), `Ui.BorderBrush` border, radius 6 and the same 6 px padding on all four sides; lists, scroll viewers and rows inside have no fill of their own, the only fills being the `Ui.Hover` and `Ui.Selected` washes on the row (radius 4); rows inset 8 px, and the header label, bucket headers and row text share that left line while the search box and the rows' wash share the list's left edge; search placeholders use `Ui.Muted`; nothing extends past the container and long text ellipsizes inside its row. `--claude-chat-ui` checks this in both themes. The popups above the composer (the slash and @ menu, the Skills list) have the composer box's left and right edges and sit 4 px above it (the gap scales with the chat's zoom), at any width and zoom. The first section title of the slash menu, and `No matching commands` when nothing matches, sit as far from the top border as from the sides (the message as far from the bottom too). `--chat-chips` checks this.
- The model, effort, permission-mode, attach (File… or Folder…) and `+` pickers are menus: the app's `ContextMenu` and `MenuItem`, drawn as the Settings theme menu (`Ui.Elevated`, `Ui.BorderBrush`, radius 6, the `Ui.Hover` wash), opened from their chip and rebuilt on each open, so rows, radio and check marks, submenus, keyboard navigation (arrows, Enter, Esc) and accessibility are the platform's. The value in force is a checked radio row; one click chooses and closes. A row's detail (a flagship's description, the effort in force, `Resume a session`, the MCP count) is a muted one-line part after its label; permission-mode rows show only the name with the description as the tooltip; effort levels are lowercase. More models stays a hand-built popup of the family above (container, muted `Model` header, rows of one height with a fixed check column): a menu cannot hold its search box, and its rows carry a star and a hide control and fold by section.

What is drawn per panel: the request panel (permission, question, plan) above the composer; the queue strip; the composer with the mention chips, the footer (model, effort and mode pickers, attach, Skills, the `/` button, the context pie, stats, history, Stop, Queue or Send) and the facts line (cwd, MCP, IDE) under it; a status banner for starting, failed or exited, and the host's dismissible banner; the task strip; the history overlay; the past-conversations flyout; the Rewind and full-text dialogs.

Left out on purpose, with the reason:

- Focus view: a setting that is off by default and replaces the transcript with a summary list; the list here is already virtualized and grouped.
- Ratings and bookmarks on replies: they report to the vendor and persist to a store the contract has no place for.
- The Web (remote sessions) tab, session groups and archive: they need claude.ai accounts and state tereditor does not hold.
- Mentions as chips inside the input: the input is a plain text box; finished mentions show as removable chips above it instead.
- Built-in slash actions tereditor cannot honestly do: Clear conversation, Export conversation, Rewind from the menu, Thinking, Toggle fast mode, Account & usage, MCP servers, Hooks, Permissions, Status, Sandbox, Memory, Instructions, Output styles, Manage plugins, Claude in Chrome, Claude Design, Bookmarks, General config, Focus view, Open Claude in Terminal, Sign out, Switch account and Mention file from this project.
- The browser and terminal collaborators and the per-row timestamps.

Neutral phrases made up here (checked against the webview spec and its bundle; the extension's own wording is used wherever it exists there): `The code cannot be restored to this point.` (a refusal without a reason), `Couldn't check the code: …`, `Couldn't list sessions: …`, `Working · Ns` (the extension's visible busy word was not found; its screen-reader strings are `Claude is working.` and `Compacting conversation.`), the Rewind dialog's title `Rewind`, `Comment on selection`, `Open thread`, `Open diff: <path>`, `Load full output`, `Jump to latest`, `Send options`, `Stop and send`, `Queue`, `Thinking...` with `· N tokens` (the extension shows `Thinking…` in its activity line and the spec gives `Thinking...` for the block), `1 line` / `N lines` in the secondary lines (the spec writes `line(s)`), `Skills`, `attach file`. Recovered from the bundle and used as is: `No preview for this option`, `Checking code changes…`, `The code has not changed, so no code will be restored.`, `N lines will be removed and M lines will be added across K files:`, `Rewinding does not affect files edited manually or via bash.`, `Never mind`, `Restore conversation` and `Restore code and conversation` (the extension's third choice, `Restore code`, is not offered because `chatRewind` always drops the later turns), `Search sessions…`, `Loading sessions…`, `No sessions yet`, `No sessions found`, `Waiting for permission…`, `Waiting for your answer…`, `Open a new conversation in a new tab or the sidebar`, `Type your answer…`, `Submit answers`, `No, keep planning`, `Send feedback and keep planning`. Still unrecoverable: the extension's visible streaming word, its exact empty-state for a failed session list, and whether `Edit` shows `Modified` for an equal count of added and removed lines.

Interface zoom at 150% is exercised in `--claude-chat-e2e` through the real Mod+= steps: the footer keeps the model chip, history and Send.

## Workflow skills

The bundled plugin carries three skills in its `skills/` directory, which Claude Code discovers
from the process-local plugin: `asking-user-questions`, `shipping-a-pr` with its phase documents, and
`add-highlighting`.
The highlighting skill prepares importable TextMate JSON grammars and filename patterns
for Settings › Highlighting without modifying tereditor's state files. The question skill
comes from JetBrains ThinkRail at `be06fb019` and `shipping-a-pr` from the former ThinkRail fork;
ThinkRail shipped them to pi only. Their single source is
`src/Tereditor.Plugins.Agent.Skills`, staged into the plugin at build and shared with the Codex plugin; neither plugin
references the other.

The text differs from the fork's only where pi's was untrue here: the app is tereditor, pi's
`ask_user_question`, `read`, `edit`, `web_search` and `fetch_content` become the session's own means
(a question tool when the CLI has one, else a numbered plain message), and working files go to `$TEREDITOR_SCRATCH_DIR`
(`TEREDITOR_SCRATCH_DIR`, the workspace's directory under `<state>/scratch/<project>/`, created by the host, set in every terminal and passed to the session as `--add-dir`), else a
temporary directory outside the repository.

The skills are available to Claude processes launched by tereditor through the bundled directory;
manual Claude invocations receive them only when independently configured. Loading the directory
uses this build’s assets directly, without a separate installed-cache version refresh.

## Verification and remaining gates

`--claude-code` checks isolated host enable/disable, configuration provenance, review without writes,
stale preview refusal, preservation, token routes, session identity, spending, continuation Stop,
revive, client folding, the shipped skills' shape, direct plugin arguments and revival path replacement, a real authenticated WebSocket IDE initialization/catalog/zero-based selection/action
round trip addressed to one app client, the tab tools' reply words, a file reference reaching only its workspace's session, and headless configuration/launcher/settings lifecycle,
agent newline mode removal and retained accessory identity. It also runs the host halves of
the configuration mutation scenarios through the plan/apply methods the pane's composers
call (an `@`-import at depth one, an MCP server added to `.mcp.json` then denied locally, a skill,
hook and plugin written to the project with a plugin move and marketplace add previewed and run
through a recording CLI, connectors and declared servers' states read from `claude mcp list`, a local override shadowing a
user value), both launcher scenarios through the real launcher, menu and settings, and `ClaudeContextChecks`.
`--notifications` drives the real UI half with injected status pushes and a recording notifier: blocked, done and
failed notify while unfocused; a focused app, a continuation Stop, an interrupted run and answered attention do not.
`--claude-chat-host` runs the MCP server actions and the `/mcp` card against the scripted CLI, `--claude-code` the Capabilities rows and the page check on the client (`ClaudeMcpUiChecks`), `--claude-chat-ui` the card's layout. No real account was signed in.
The native terminal probe checks agent fallback, default, kitty and modifyOtherKeys input bytes. Hook scripts have
their own shell checks. The integrated `--plugins` runner includes these checks.

The terminal chip cases check that the model and effort facts come from the hook report and that
`ClaudeTerminalAccessory.TypeIfPromptEmptyAsync` types `/model` plus Enter once at an empty prompt, never over a draft
or another screen, and nothing while the session is Running. They do not exercise a live Claude Code.

Still required: the remaining IDE action
and failure cases, the pane-driven halves of the configuration cases (composer dialogs and their narrow-pane
layout, source links after unsaved edits, account/usage and the MCP health row), the review
round trip over MCP, the terminal facts cases and sealing
input behavior, a real macOS notification seen and clicked in the signed bundle (the checks stop
at the notifier seam), compiled static pane/dialog layouts, remote
UI parity, native appearance and the full repository verification gates. Current focused checks
do not establish these remaining requirements.

## Shared agent presentation

File drops on an active, held Claude terminal insert `@path` references without submitting the prompt.
Paths are relative to the agent's directory where possible and quoted when they contain whitespace or
control characters. The workbench resolves host paths and uploads client-local files for remote sessions.

Account and terminal fact, usage, plan, picker, attachment and IDE-toggle components
come from `Tereditor.Plugins.Agent.UI`. The plugin adapts its own contract values and
retains all provider state and commands; generic settings controls remain kit-owned.

Start work includes host image paths in the opening prompt with instructions to read the attached image files. The first agent task title names an untouched generated managed workspace through `set_title`.

Source and rendered diff selections use the same selection notifications as file editors, including continuous Changes review. Activating a different document clears the former current selection; closing a diff or review forgets its selected file. Original-side source selections are not replaced with working-tree contents.

Context labels delimit the active tab name with quotation marks, including the no-session fallback, so it is distinct from the explanatory sentence.

## Language tools

The appended prompt is composed from the host's and the enabled plugins' prompt contributions (Plugin API H20,
`PromptTexts`): the plugins' tool items ahead of this plugin's text, and sections after it, so toggling a plugin, the
language services setting or a project section reaches the next terminal. The Code Intelligence section
(`core.code-intelligence`, `CorePrompt.cs`) is the host's own text, present only while language services are enabled,
and composed per workspace from the language census ([Language services](../Tereditor.Host.Core/Language/SPEC.md#agents),
[Plugin API](../Tereditor.Plugins.Api/SPEC.md) H20); a launch never waits for the census. Each terminal appends its
workspace's composition, less the sections its project turns off, from `<stateDir>/claude-code/workspaces/<hash>.md`
(`TEREDITOR_CLAUDE_PROMPT_FILE`); without a workspace the shared file names no server.

The section is strict: an agent MUST use `lsp_navigate` for symbol questions before grep or whole-file reads, MUST run
`lsp_diagnostics` with `paths` on every edited file before declaring done (a build is no substitute), and starts any
missing or stopped server itself through `lsp_status` without asking; only user-disabled settings are respected and
reported. A subagent inherits the MCP connection but not the prompt, and an LSP call without `workspace` routes to the
parent's workspace, so a delegating parent MUST put the workspace path, the `workspace` rule, these rules and a request
to report its `lsp_navigate`/`lsp_diagnostics` call counts into the brief, and reject a report with none for code work.
It also documents the project's `.tereditor/language.toml` ([language services](../Tereditor.Host.Core/Language/SPEC.md#project-language-file)):
agents edit it directly, keep comments and unknown keys, and put no host paths or secrets in it. Air Context's
paragraph (only while that plugin is enabled) adds MUST `context_search` first. `PromptChecks` asserts these phrases in
both Claude Code and Codex, their absence with the feature or plugin off, and that the fixed Code Intelligence text stays
under 3,600 characters.

Capabilities lists `lsp_navigate`, `lsp_diagnostics` and `lsp_status`, their workspace/subagent routing, and the LSP
management pane. It names the bundled Claude plugin's MCP declaration as the connection source and explains
installing and enabling it rather than claiming an unchecked live connection. Its configuration guidance follows the
[workbench](../Tereditor.UI/SPEC.md#language-intelligence).

## Launch contributions

Other plugins may contribute a wrapper, variables or arguments to this agent's launch (Plugin API W22 and H18). The
launcher, its start action and right-click flags, the Create-workspace and Project Home starts, and the host's revive
offer all pass the executable word of the command through `AgentLaunchComposition.Apply` for agent id `claude`, so a
contribution reaches every new or revived terminal. A custom command that is not the `claude` executable is never
rewritten, and a disabled contributor changes nothing.

The launcher is unavailable when another plugin's launch contribution is blocked (its reason is shown) and, once the host
reports that the configured command is not found on `PATH` (`installed`, Plugin API `AgentExecutable.Probe`), with
"claude was not found on PATH. Install Claude Code, then try again." A command line the probe cannot read leaves it available. The host
repairs `PATH` from the login shell at startup, so the probe sees what a terminal gets.

A host-side contribution may also carry the account the launch runs under (`Account`, Plugin API H18; Air Gateway, with Claude Code's Model source set to JetBrains (Air Gateway)). The Account method then returns it instead of Claude's account and usage and does not run `claude auth status`, `--version` or `/usage`; the tab shows the source's identity, credits and refill time, or its actionable problem. Ungoverned launches are unchanged. The terminal fact chips show token totals and the plan, not vendor quota, so they are unchanged.

## Agent teams

Settings › Claude Code › Agent teams is Off (the default), Teammates in the lead terminal, or Teammates as terminals. When it
is on, the launch line sets `CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS="${CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS-1}"` (a user's own
value wins; pwsh and cmd lines test the variable the same way) and passes `--teammate-mode in-process` or `--teammate-mode
tmux` (`ClaudeLaunch.WithAgentTeams`). The user's `~/.claude/settings*.json` is never written. The host's `agentTeamsGet`
(`AgentTeamsProbe`) says where agent teams are already on (the variable, or `env` in Claude's settings files), which the
settings note shows, and whether teammates can be terminals here: not on Windows, and not without `curl` on the host's
`PATH`. Otherwise Terminals falls back to in-process. The launcher's right-click menu has "With agent teams" (Agent.UI
`AgentLaunchMenu.AgentTeams`), one run with teams on in the best mode the host allows. The revive prefill carries the same
prefix for a revived teams session.

Teammates as terminals. Claude Code 2.1 picks its tmux backend only when `TMUX` is set, or with `--teammate-mode tmux`.
tereditor never sets `TMUX`: with it, Claude Code assumes a real tmux client, caps colors at 256, wraps its escape sequences
in tmux passthrough, turns off the kitty keyboard protocol and synchronized output, and probes the server with
`display-message`, `show-environment` and `set -as terminal-features`. With `--teammate-mode tmux` and no `TMUX` it uses
external session mode instead: a server of its own, `tmux -L claude-swarm-<pid>`, which is the only server the shim answers.
The launch line puts `$TEREDITOR_CLAUDE_TMUX_DIR` first on `PATH` for that command only, so rc files that reorder `PATH`
cannot hide it, and a hand-typed `claude` without the launcher's prefix uses the user's own tmux.

The shim (`TmuxShim`, written to `<state>/tmux-shim/tmux` at activation, mode 755) answers `-L claude-swarm-*` calls by posting
the arguments, NUL-terminated, to `tmux/<token>` beside the terminal's status URL; 200 is stdout and exit 0, 422 is stderr and
exit 1. `-V` answers `tmux 3.4` when there is no real tmux. Every other call `exec`s the next `tmux` on `PATH` after the shim's
own directory, or fails with exit 127, so a real outer tmux keeps working. The token names the lead terminal; an unknown one
is a 404.

Traced from Claude Code 2.1.335 with a logging tmux in front of a real tmux 3.4 (one teammate, `scout`; 16 calls):

1. `-V`; `-L claude-swarm-<pid> has-session -t claude-swarm` (exit 1, no server yet).
2. `new-session -d -s claude-swarm -n swarm-view -P -F #{pane_id} -- cat` prints `%0`.
3. `list-panes -t claude-swarm:swarm-view -F #{pane_id}`; `set-option -w -t claude-swarm:swarm-view pane-border-status top`;
   `set-option -p -t %0` `window-style`, `pane-border-style`, `pane-active-border-style`; `select-pane -t %0 -T scout`;
   `set-option -p -t %0 pane-border-format …`; `list-panes` again; `set-option -p -t %0 remain-on-exit failed`.
4. `respawn-pane -k -t %0 -- "cd <cwd> && env CLAUDECODE=1 CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=1 … claude --agent-id
   name@team --agent-name … --team-name … --agent-color … --parent-session-id … --lead-verify-key … --permission-mode …
   --model …"` replaces the `cat` placeholder with the teammate.
5. `kill-pane -t %0` when the teammate is done.

Inside a real tmux pane the teammate itself then sees `TMUX` and calls `show -gv focus-events` and a `display-message` of eight
tab-separated fields; a tereditor teammate terminal has no `TMUX`, so it makes neither call. Read from the CLI's bundle, not
traced: a second teammate calls `list-windows -t claude-swarm -F #{window_name}`, `split-window -d -t <pane> -v|-h -P -F
#{pane_id} -- cat` and `select-layout … tiled`, and some paths call `show-options -Av -t <pane> default-shell`,
`new-window` and `resize-pane`.

Traced again from 2.1.353 and 2.1.355 (Linux x64, 2026-12-22) with a scripted model API and two teammates, `scout` and
`critic`: both send the calls above with the same arguments, the second teammate's `list-windows`, `split-window` and
`select-layout` included, and `kill-pane` after a teammate shuts down. Claude Code still drives tmux.

The drift check reads the installed CLI in one of two forms. 2.1.335 has JavaScript source with a module that exports
`TmuxBackend`: the check reads the 14 commands that module names. 2.1.353 and 2.1.355 are bytecode: no module export and
no quoted command names, only one string table that holds each string once. There the check knows the backend by the text
`TmuxBackend not registered` and looks for every tmux 3.4 command name in the whole binary (23 found). It fails on a name
that is not emulated, not in `KnownNotEmulated` and not one the CLI has for other work (`list-clients`, `load-buffer`,
`rename-session`). So it cannot see the backend starting to send one of those names: only a new trace can. With neither
form, it skips when the CLI names no `split-window` or `respawn-pane`, and fails otherwise. The versions between 2.1.335
and 2.1.353, and the macOS binary, were not read.

`TmuxEmulator` keeps sessions, windows and panes per lead and server (numbers are never reused) and answers these and
`display-message`, `send-keys` (key names typed), `capture-pane` (empty), `resize-pane`, `last-pane`,
`kill-session`, `kill-server`, with tmux's own words for errors (`can't find pane: %9`, `duplicate session: x`,
`no server running on …`). An unknown command fails as tmux does, `unknown command: x`, exit 1, and is logged. Replies are
those of a UTF-8 client, as a tereditor terminal always is: tmux turns a tab or a non-ASCII letter into `_` only for a
non-UTF-8 client. A pane is a terminal with tab key `terminal:teammate-<hash of lead and server>-<n>`: `respawn-pane` starts the
command in it through the host (`StartTerminalAsync`, Plugin API H10) after adding `--plugin-dir` and
`--append-system-prompt-file` from the terminal's variables, which Claude Code leaves off a teammate's line. Each teammate
terminal has its own token, status URL and `THINKRAIL_MCP_URL`, so hooks, status, Account, Processes and MCP work as for any
terminal and need no pane tag. `kill-pane` closes the terminal; closing the lead closes its teammates.

The `teammates` channel (`TeammateList`, snapshot `teammatesSnapshot`) feeds the UI's companion: kind `teammates`, one item per
teammate with its live status from its own status reports (Running; Waiting for input on a permission request or idle; Done
when stopped; no status while Claude Code holds the pane before the teammate starts), the pane showing the chosen teammate's terminal (`EmbedTerminal`) under a bar with
Open as Tab. A teammate opened as a tab stays listed and the pane points to the tab.

### Agent teams in the chat

A chat never leads a team. Claude Code starts teammates only in an interactive session; its docs say so ("In non-interactive
mode with the `-p` flag, including Agent SDK sessions, Claude doesn't spawn teammates"), and a probe of 2.1.348 agrees: a chat's
child (the chat's own flags, `CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=1`, `--teammate-mode tmux`, an Agent call with `name` and
`team_name`) ran the call as an ordinary background subagent (`task_type: local_agent`) and made no tmux call, while the same
script in the terminal UI made the 16 calls traced above. This is observed behavior, not a contract. So the chat's launch adds no
teams variable or teammate mode, the setting does not change a chat, the settings note says teams run only in terminals, and
"With agent teams" opens a terminal in Chat mode too (`--claude-code`). A named Agent call in a chat is therefore a subagent card,
its permission requests carry `agent_id` and come after the subagent's own `tool_use`, so the card nests under the Agent card as
for any subagent.

A chat can still show a team: Past conversations opens any session of the project, a terminal lead's included. Its teammates'
messages are user frames with no origin: the peer lead-in, a `<teammate-message teammate_id="…" color="…">` block (also
`summary="…"`, and `verified="false"` when Claude Code could not check the sender) and the peer trailer. Each block is a collapsed
`peer` row with From, Color, Verified (only when false) and the raw Message as sections. A JSON body is worded by its `type`:
`idle_notification` reads "@name is idle" with its `result` (or "stopped after an error" with `failureReason`); `shutdown_request`,
`shutdown_approved`, `shutdown_rejected`, `plan_approval_request`, `permission_request` and `teammate_terminated` get a label of
their own; any other type is "Message from @name" with the type as its line. A text body reads "Message from @name" with the
summary, else its first line. Only the idle notification was recorded; the other types' fields are not read, and a frame with
several blocks (one row each) was not seen. Text a person typed (human origin), or without the trailer after the lead-in, stays a
prompt. The shared tool cards read `Agent` with `name` as "@name · description", `SendMessage` as "Message to @name" (`*` is
everyone) with its summary, a protocol message's type or its text, and `TaskCreate`, `TaskUpdate`, `TaskGet`, `TaskList` as task
changes. Claude Code 2.1.348 has no TeamCreate tool: the team is named from the session (`session-<first 8 of its id>`).
`--claude-chat-host` replays the recorded frame live and from a transcript.

Fragile: the protocol is Claude Code's internal one (the version-drift check reads the installed CLI and fails on a tmux
command the emulator does not know); teams live in host memory and are lost on a host restart; a teammate whose
process exits by itself leaves a shell in its terminal. Checks: `--agent-teams` (trace replay byte for byte, a real tmux
oracle when tmux is installed, the shim and host end to end with fake teammates, version drift, the workbench companion and
header, light and dark renders under `artifacts/agent-teams`); `--claude-code` covers the setting and the launcher item.
