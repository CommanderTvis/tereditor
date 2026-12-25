---
id: module-plugin-antigravity
type: module-design
status: active
title: Google Antigravity (Early support), a chat through ACP or the agy CLI in a terminal
parent: module-plugin-acp-children
depends-on: [module-plugin-acp]
tags: [plugins, agents]
---

# Google Antigravity (Early support)

A builtin child of the ACP plugin ([Children.SPEC.md](../Tereditor.Plugins.Acp/Children.SPEC.md)) for Google's Antigravity ACP server
(registry id `antigravity-acp`), and the `agy` CLI in terminal tabs ([Terminal](#terminal)). For the chat it tells ACP about the agent and
reads the agent's own files; ACP sends what it says on the wire and draws its data in the agent's pane. The UI half holds the launcher, the
settings page and the terminal tab's parts, never a pane. The manifest says `Support = early`, `EnabledByDefault = true` (it does nothing until
ACP is on; ACP is off by default), `Headless = No`, `UnavailableOn = [pureWeb]` and `DependsOn = [acp at ACP's wire version]`:
it starts after ACP and stops before it, and turning ACP off turns it off. Turning it off alone withdraws its profile at once.

Facts come from antigravity-acp 1.5.2 (`agy_acp_server.par`, Linux x86_64, checked against the registry's SHA-256): read from its Python
modules, never run, and nobody signed in. Where a fact is the harness guide's and not the ACP server's, this says so.

## Profile (`AntigravityProfile`)

- Matches the registry id `antigravity-acp`, and a custom agent whose `agentInfo.name` is `antigravity-acp` (the server's `initialize`
  answers `name: "antigravity-acp"`, `title: "Google Antigravity"`).
- Instructions: the server advertises `agentCapabilities._meta.antigravity.systemPrompt.append: true` and reads a string at
  `_meta.antigravity.systemPrompt.append` of `session/new`, `session/load` and `session/resume` (`system_prompt.py`, `request_meta.py`). It does
  not advertise the standard `systemPrompt`, so without this child it gets no tereditor instructions. ACP sends the text there only when the
  agent advertises it and has no standard field; support then reads `both`.
- Plan: `_meta.antigravity.tier.name` of a session answer (`tier_info.py`); ACP shows it on the Account tab as the agent said it.
- Permission warning: `OptionWarningKey = "agy.security.warning"`. The server puts `{severity, risk, title, message}` there on the
  "Allow Always (risky)" option of a high-risk tool (`server.py`); the card shows the title and message under that answer.
- Launch variable: `GEMINI_HOME` (the agent's home is `$GEMINI_HOME` when set and not empty, else `~/.gemini`; `paths.py`).
- Protected folders and files: `.agents`, `.agent`, `_agents`, `_agent`, `.gemini`, `.aiexclude` and `.antigravityignore` anywhere in the workspace. A write the agent makes there through
  `fs/write_text_file` asks on the chat's permission card first, because those folders hold its hooks (which run commands), rules, skills and
  settings.

## Terminal

Facts come from the official Linux x86_64 build of `agy` 1.6.4 (its download matched the published SHA-512), its own help and docs, and runs
with an empty home. Nobody signed in and no terms were accepted: `agy -p` ran against a local fake of the Gemini endpoint, and the full-screen
interface only up to its Terms of Service page. What was not seen says so.

### Starting

- `AntigravitySettings.Presentation` is `Chat` (default, as Pi's) or `Terminal`, the first setting of the page. Antigravity signs in and picks
  models by itself, so the page has no Model source. The start button, the launcher entry, the right-click menu (the shared Continue and
  Resume presets) and blueprint starts follow it; tabs that are open stay as they are. A chat start goes to ACP through `AgentChats`
  (Agent UI); with no Antigravity agent in ACP the launcher says to add one. The button is hidden when neither an agent nor `agy` is there.
- The program is the Launch command (default `agy`), found on PATH or by its path, and probed with `--version`. A missing one shows the reason
  and a link to antigravity.google, and a start opens no terminal. tereditor never downloads it.
- The line (`AntigravityLaunch.Line`): `TEREDITOR_UI_LAUNCH=antigravity agy`, then `--settings`, `--no-server`, `--add-dir`, `--model`,
  `--effort` (none to max), `--mode` (`accept-edits`, `auto`, `plan`; any other stored value is dropped), and one of `--conversation <id>`,
  `--continue` or `--prompt-interactive <text>`. `--dangerously-skip-permissions` is never passed. A blueprint's system prompt goes at the head
  of the first message, since the CLI has no flag for one.
- `--settings` and `--add-dir` need 1.6.0 (`--no-server`) and a POSIX shell. An older version, or Windows, starts plainly and the page says so.

### The terminal's folder (`AntigravitySession`)

Each terminal has one folder in the plugin's state directory (`sessions/<hash of workspace and tab>`), named in `TEREDITOR_ANTIGRAVITY_DIR`,
readable by the user only, deleted when the tab closes and swept after 14 days. It is all tereditor writes: nothing under `~/.gemini` and
nothing in the project. A typed `agy` gets the variable, which changes nothing by itself.

- `AGENTS.md`: tereditor's instructions. `--add-dir` makes the folder a workspace folder, and its rules reach the system prompt.
- `.agents/mcp_config.json`: tereditor's MCP server at the terminal's own address (the CLI expands no variable in `url`).
- `.agents/hooks.json`: a `PreInvocation` hook that posts to the plugin's `prompt` route. The answer adds the editor selection as a system
  message before the first model call of a prompt (`invocationNum` 0), and nothing after that.
- `settings.json`, for `--settings` (this session only): `title.command`, which the CLI runs with the session's state on each change. The script
  posts the state to the `status` route and prints the window title. The user's own title command, read from their settings, keeps the title.

The CLI blocks a folder's hooks and MCP servers until the folder is trusted. Whether it asks for an `--add-dir` folder was not seen; the page
says it may. The folder keeps its name for the life of the tab, so one answer should last. The trust list is never set by tereditor.

### State, record and resume

- The state's `agent_state` and `tool_confirmation_pending` give idle, running, blocked, done and failed; an unknown state says nothing. The tab
  shows them with the shared `AgentStatusBadge`, and an away notification follows. The account address in the state is dropped when it is read.
  The state of a real turn was not seen.
- `conversation_id` goes on the terminal's agent record. A revived tab runs `--conversation <id>`; with no id it starts a new session. It never
  uses `--continue`, whose newest conversation of the folder could be another tab's.
- "Resume a session…" lists the conversations tereditor's terminals reported for the workspace (50 at most) whose file still exists.
  `agy conversations list` names no folder, so others are not listed. Picking one that runs in a tab focuses the tab.
- `AgentWatch` recognizes a typed `agy` too. Its row shows the shared manual launch note, and its id is known only when its command names one.

### Prompts and files

`AntigravityPrompt` reads the prompt box: a line that starts with `>` between two rules. A suggestion list under the box also uses `>`, so
only an empty box with none counts as empty. Enter is sent only while the reported state is idle or done. The layout is from the CLI's docs
and its program, not from a signed-in session. File and image paths are typed as `@path` mentions. The chips are model and effort (a click
types `/model`), tokens, the IDE context switch and attach.

### Pane

The profile names the program (`AcpChildTerminal`), so ACP's pane serves a terminal tab with the chip of the Antigravity agent, or with an entry
of its own while no agent is set up. All four tabs and Check usage work the same.

The CLI also sends the OSC 7501 and OSC 9;4 sequences. tereditor reads neither.

## Context (`AntigravityFiles`)

The harness guide's rule files, which the pane lists with size: `<home>/GEMINI.md` (user), then from the repository root (the nearest folder up
with `.git`; only the agent's folder when there is none) down to the agent's folder, each folder's `GEMINI.md`, `AGENTS.md` and
`.agents/rules/*.md` (project). A file over 24,000 bytes says Antigravity reads only the first 24,000. A folder with neither `AGENTS.md` nor
`GEMINI.md` is offered an empty `AGENTS.md`. The tab says ACP does not confirm that Antigravity reads them (its ACP server passes no rule paths to its harness).
Imported files are not listed.

## Capabilities (`AntigravityCapabilities`)

What the ACP server loads besides rules, in its order, each row opening its file:

- Skills (`resolve_skills_paths`): `<home>/config/skills`, `<folder>/.gemini/skills`, `<home>/antigravity-cli/skills`, `<folder>/.agents/skills`;
  each `<name>/SKILL.md`, named by its front matter `name` (else the folder) with its `description` (a YAML block over several lines reads as one).
- Hooks (`hooks.py`): `<home>/config/hooks.json` (user), then `<folder>/{.agents,.agent,_agents,_agent}/hooks.json` (project, no walk up).
  Named hooks with `enabled` and the events `PreInvocation`, `PostInvocation`, `PreToolUse`, `PostToolUse` (matcher groups) and `Stop`; the
  Gemini form `{"hooks": {"BeforeTool": [...]}}` is one hook named `default` on `PreToolUse`. A row shows the event, the matcher and the
  program only (a `./` path resolved against the file's folder), never its arguments. The files merge as `merge_hooks_configs` merges them:
  the workspace files in order, then the global one over them; a name defined again takes the later file's `enabled` (Python truth, true
  when absent), and an event keeps the first file's handlers, so a later file's handlers for it say "not loaded". A disabled hook is "off". Workspace hooks run only in a
  trusted workspace: trust is `<home>/antigravity-acp/trusted_workspaces.json` (`{trusted, untrusted}` by real path) or
  `AGY_ACP_DISABLE_WORKSPACE_TRUST` of 1, true or yes in the agent's environment (a launch variable); otherwise the row says "needs trust".
- MCP servers (`mcp_servers.py`): `<home>/config/mcp_config.json`, `{"mcpServers": {...}}` or the bare map. A row shows the program (only when `command` is a
  string) and the `env` names, or the address's scheme, host and port and the `headers` names; never an argument, a value or a URL's path. An entry with only
  `serverUrl` says the server does not read it.
- Plugins: `plugins/<name>/plugin.json` under `<home>/config` and `<folder>/.agents`, as the harness guide places them, marked not confirmed.

A `~` at the start of `GEMINI_HOME` is the user's home. Files that are not JSON are skipped, as the agent skips them.

## Settings (`AntigravitySettings`)

Read-only facts, each with its file (a link when the file exists): `<home>/antigravity-acp/settings.json` and its `auth.type`, `gcp.project`,
`gcp.location`, `telemetry.enabled`, `telemetry.target` and `telemetry.outfile` (`settings.py`). The agent reads the file as Hjson; tereditor
reads JSON with comments and trailing commas, and a file it cannot read that way shows no values, never a guess. The workspace's hook trust
(above), with a note when `AGY_ACP_DISABLE_WORKSPACE_TRUST` is set, and whether the folder has an `.aiexclude` (the agent also reads them in
subfolders). `.aiexclude` and `.antigravityignore` are protected like the five folders: the agent itself write-protects them.

## Account (`AntigravityAccount`)

Below ACP's sign-in list. Each login is found by a file, by existence and modification time only: never opened, read or exposed to the
editor. A found login reads "Signed in" with the date it last changed; none found reads "Not signed in".

- Google login: `<home>/antigravity-cli/antigravity-oauth-token` (seen on a Mac after a real sign-in: mode 600, rewritten at sign-in; the ACP
  folder held no `acp_token.json`), or `<home>/antigravity-acp/acp_token.json` (where the ACP server's code says it keeps it).
- Gemini Enterprise login: `<home>/antigravity-acp/acp_business_token.json`, from the ACP server's code only. No real Enterprise sign-in was
  seen, so this location is not confirmed and the row says so.
- API key and Agent Platform: no file. `GEMINI_API_KEY`, `GOOGLE_API_KEY`, `GOOGLE_CLOUD_PROJECT` and `GOOGLE_CLOUD_LOCATION` show as set or
  not set. These are the profile's credential variables: ACP sends the child only the names of those set and not empty (the entry's own
  value first, then the host's), never a value. Antigravity's docs say the CLI does not store the API key.

Antigravity's docs say the CLI keeps a login in the system keychain; a login kept only there is not seen (the keychain is never queried).
Nothing is marked as tried first: the agent picks the method. The plan name is slice 1's. The sign-in buttons and list lines use the method
names the agent gives ("Log in with Google"), with no words added.

### Usage (`AntigravityUsage`)

Facts from Antigravity CLI 1.5.32 (`cli_linux_x64.tar.gz` from the ACP registry, SHA-256 checked; its help and changelog were run with an empty
home and nobody signed in, its program's strings read). The registry now ships this Go CLI, which serves ACP as `antigravity acp
--process-per-session`; the facts above are from the older Python `antigravity-acp` 1.5.2.

- Over ACP the quota is only text: `/usage` in a chat answers context use, token counts and the account's quota "without making a model call"
  (changelog). Tereditor does not read that chat text.
- `antigravity usage [--json | --output-format text|json|stream-json]` is the CLI's own command, "Show account quota usage". Signed out it
  prints `Error: Please sign in to view account usage. Launch the CLI without arguments to sign in.` on the error stream and exits 1. Even
  then it wrote logs, an installation id and updater files under `<home>/antigravity-cli`. The CLI asks Google's quota service with its own
  login; tereditor never sees the token and calls no Google address itself. Whether a check counts against a quota is not confirmed (the
  ACP `/usage` makes no model call).
- Signed in, `agy usage --json` prints one line: `status`, a `response` with a tab-separated summary, token counts in `usage`, and
  `command.data.groups[]` (`name`, `description` naming the models, `buckets[]`). A bucket has `id`, `name`, `window` (`weekly` or `5h`),
  `remaining_fraction` (0 to 1) and, for a group in use, `reset_time` (RFC 3339). Captured on a real account; `AcpChildrenChecks.Usage.cs`
  holds that output. The reader takes only `command.data.groups[]`. Each group is a heading with its models, each bucket a row: "Weekly" or
  "Five hours" (another window keeps the bucket's name), "N% left" or "No number given", and the reset when there is one. A missing or
  reshaped field is left out. JSON with no quota shows its `response` text, else all of it, as does output that is not JSON (control and
  format characters out, 2,000 characters at most); a failure shows the program's first error line.

The profile names `usage --json` for programs launched with `acp` first, so a registry install gets Check usage, and a wrapper or the old
Python server runs nothing and says to update or reinstall the agent in Settings › ACP with its default arguments, or to type /usage in a
chat. The host log gets the number of quotas and the exit code only, never the program's words. The run sets
`AGY_CLI_DISABLE_AUTO_UPDATE=true` (unless the agent's entry sets it): without it the CLI starts a background update that replaced its own
program in place (1.5.32 became 1.6.1 here), which would change the checked registry install. Whether a chat's `antigravity acp` updates itself
too was not checked.

## Gaps against the Claude Code plugin

`AntigravityGaps` is the one list; the pane shows each under its tab. Context: ACP does not confirm that Antigravity reads the rule files; imported files are
not listed. Capabilities: workspace hooks wait for trust; no subagents and no tool filter, and tereditor cannot turn items on or off (edit the
files); plugins are not confirmed for ACP; servers from the IDE's own settings are not listed. User-configured MCP servers that ACP passes
to the agent are another job's work and not repeated here. Settings: shown, never changed; the ACP server starts telemetry at `initialize`, and no
code in its archive calls `settings.read_telemetry`, so the `telemetry.*` settings may not turn it off (not confirmed: the Go harness was not read). Account: no quota numbers and no cost over ACP (only the text of `/usage`; Check usage asks
the CLI instead); a login in the macOS keychain is not seen. Notifications: a failed or canceled turn reads "finished". Not reachable at all: subagents (the
browser subagent's steps carry no parent id), the tool filter (`_meta.antigravity.enabledTools`), a status line in the chat and plugin install
(Antigravity CLI only), and forms to edit its files (Open in the editor instead). The plugin shows a generic code glyph, not
Antigravity's own mark, which tereditor does not ship.

## Checks

`--antigravity` (`AntigravityChecks`): the launch line with every setting, the modes and what never reaches the line, versions, ids read from a
command; reported states with the account address dropped; the prompt box; the folder's files, modes, scripts without tereditor, and the sweep;
ACP's terminal entry; revival with and without an id. Then a real terminal with a fixture `agy` (POSIX): a missing program, the start's arguments,
folder and variables, the badge, record and prompt target, the hook and its switch, the pane, resume by id, continue, a typed `agy`, tools off,
the switch back to chat, and an unchanged `~/.gemini` and project. `--agent-consistency` holds it to the parts the other agents share.

`--acp` (`AcpChildrenChecks`): ACP and this plugin in the real plugin runtime over the fake agent advertising the field. The child waits for
ACP, registers when it starts and again after ACP or itself comes back, and withdraws when either stops; the text goes to the field on new and
load, never twice when the standard field is also advertised, not at all when the agent does not advertise it or the child is off; a custom
agent matches by name; the plan reaches the sign-in list; writes to the five folders ask first and do not once the child is off. The
Context tab: the files in order with the cut note, `GEMINI_HOME` from the entry, no key from the environment in the answer or the log, the
offer and its creation, a refused path, a child that never answers, and the headless tab asking nothing for an agent without a child. Capabilities: skills, hooks (events, matchers, program only, off, the BeforeTool form, the merge across files, the trust mark cleared by the trust file through a
link and by the variable), servers by program or bare address with names only, a `serverUrl`-only entry, a command that is not a string, the plugin mark, a sentinel in
every argument, value, header and address part that reaches no answer, and the headless tab's sections and shared rows. Settings: missing
files, the values with comments and trailing commas, no values from an Hjson-only file, the trust verdict, `.aiexclude`, a protected
`.aiexclude` write, and the headless tab's rows. Account: a login file with a sentinel token shows as signed in with its change time and never opens (the CLI token in the real layout and the older ACP file), no file shows not signed in, `GEMINI_HOME`
moves it, a key in the entry's environment shows as set with its value nowhere, the host's environment is empty in the fixture, and the
headless tab draws no link for a login file. Usage: the reader over the captured output (groups, models, remaining percent, reset times and
their absence), missing and reshaped fields, the `response` fallback, the real signed-out answer, a silent failure, plain text with control
characters, JSON without a quota, the cut; over a fake `antigravity` in the real runtime (Unix), reading the tab runs nothing, a press runs `usage --json` once and later
reads reuse it with self-update off, a failure keeps the numbers and their time with the reason and a sentinel in its output reaches no log line, a slow program is stopped, two presses share one run, and a
program without `acp` gets no button and is never run; the headless tab's hint, the button while it runs, group headings, rows and bars, the reading's
age, the text fallback, a failed press that keeps the tab, and the reason without a button.
