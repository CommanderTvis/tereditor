---
id: module-plugin-acp
type: module-design
status: active
title: ACP builtin (Early support)
parent: group-plugins-agents
---

# ACP builtin (Early support)

Early support for the Agent Client Protocol (https://agentclientprotocol.com): tereditor is the client, an ACP agent is a child process
speaking JSON-RPC over stdio, and the conversation is shown in the shared chat view (`src/Tereditor.Plugins.Chat/SPEC.md`, "Serving another
agent protocol"). Disabled by default; the manifest declares `Support = early`, its label is "ACP" and
`UnavailableOn = [pureWeb]`, because an agent is a child process of the host and a browser tab has none. The Android and browser clients reach
a host's ACP chats through the chat contract like any other client.

The agent is untrusted code. It is never sandboxed by tereditor; the rules below limit what the client methods give it.

Child plugins add one agent's own files, settings and account to its pane: [Children.SPEC.md](Children.SPEC.md).

## Protocol (stable version 1)

- Framing: one JSON-RPC 2.0 message per line (`AcpConnection`); either side sends requests and notifications; requests from the agent run
  concurrently so a waiting permission prompt never blocks reading; a request pending when the agent's output ends fails with
  `AcpClosedException`.
- `initialize` sends `protocolVersion: 1`, the client capabilities (`fs.readTextFile`, `fs.writeTextFile`, `terminal`) and `clientInfo`. An
  agent answering another version is refused by name (`AcpVersionException`). Agent capabilities read: `loadSession`, `sessionCapabilities.list` and `sessionCapabilities.resume`, prompt capabilities
  (`image`, `audio`, `embeddedContext`), `mcpCapabilities.http`, `sessionCapabilities.systemPrompt`, `authMethods`, `agentInfo`.
- Messages to the agent are built as JSON nodes; the registry and icon cache records use the plugin's own
  source-generated metadata, never reflection, with the bytes the reflection serializer wrote.
- Tereditor's tools and instructions (`AcpSessionSetup`): every session start, `session/new` and `session/load` alike, passes `mcpServers` and `systemPrompt` from what the agent advertised, never from its name. The host builds the setup off the UI thread when the session starts. Tools: when `mcpCapabilities.http` is true, one entry `{type: "http", name: "tereditor", url, headers: []}` whose url is the host's MCP address keyed to the chat (the same `/mcp/<token>` a Claude Code chat gets, token from `TerminalToken` for the chat's tab); otherwise, since every agent must take stdio, the stdio form `{name: "tereditor", command, args, env: [{name: "TEREDITOR_ACP_MCP_URL", value: url}]}` that runs the bridge (below); `mcpServers` is `[]` only when the host has no MCP address or cannot tell its own executable. Instructions: when `sessionCapabilities.systemPrompt` is a present object, `systemPrompt: {mode: "append", content: [{type: "text", text}]}` with the text the Claude Code and Codex plugins also compose (a header, the enabled plugins' tool guidance, the host's and plugins' sections, less those the project turns off), asked for agent id `acp`. `systemPrompt` is an unstable ACP field (adapters since claude-agent-acp 0.108 and codex-acp 2.7 take it; both pinned registry versions do), like `session/set_model` and `auth/status`. No first-prompt preamble stands in for an agent without it: that would fake a system prompt in the transcript. A `_meta` path is used only where a child plugin's profile names it and the agent advertises it there ([Children.SPEC.md](Children.SPEC.md)); an agent that advertises both gets the standard field only. A child may instead name launch variables (`McpVariable`, `InstructionsVariable`): the chat's MCP address and the instruction text then go into the agent's environment when it starts, and tereditor's entry is left out of `mcpServers` (Freehand, which refuses a session server named like one of its own). After `initialize` the host records the agent's `agentInfo.name` in `AcpAgentEntry.AgentName` (a child plugin may match a custom agent by it) and what the agent can take in `AcpAgentEntry.TereditorSupport` (`both`, `tools`, `instructions`, `none`; blank before the first chat), kept across edits and reinstalls like `KnownModes`, and the agent's pane shows one line from it (`AcpEntryText.SupportLine`). The agent's Capabilities tab (`AcpCapabilitiesView`) shows that line, then the shared `TereditorToolsRow` (Agent.UI: header, status word, provenance, one count button such as "5 tools…"; no tool name in the tab) whose button opens the shared `TereditorToolsPopup` listing the tools by source with descriptions, headed by the count and sources (for example "5 tools from 4 sources"): the `tools` method (`AcpToolListing`) sends one `tools/list` to the probe address (`/mcp/<token>` keyed to the workspace and the chat id `acp-capabilities`, never a real chat), the same server and table a session gets, and groups the reply by each tool's `_meta["tereditor/source"]` (the host's Workspaces and Code intelligence groups, then each enabled plugin by its label; a tool with none is under Other). In the popup `AgentToolsSection` (Agent.UI) draws the groups with each tool's name and the first sentence of its description (at most 110 characters). Support `instructions` or `none` shows the row as Unavailable with one plain reason and makes no tools request; blank support (before the first chat) shows the row as Not confirmed, its provenance line saying support is known after the first chat; a list that cannot be read is the row as Unavailable with the error as its reason. Child plugins (Antigravity) add their own sections under this row and never a tools row of their own. Check: `--acp` (`AcpCapabilitiesChecks`; `TEREDITOR_CHECKS_KEEP=1` renders the tab narrow and wide, light and dark, with and without MCP, under `artifacts/acp-capabilities`).
- The tool list on the Capabilities tab is the shared agent call `AgentToolsContract.Tools` (method `tools`, `AgentToolsReader` in Agent.Host posts `tools/list` to a probe address keyed to the workspace and groups by source); ACP adds the agent's recorded support to the answer. The user's MCP servers (`AcpMcpServer`, methods `mcpServers`, `saveMcpServer`, `removeMcpServer`): kept in the plugin's state file `mcp-servers` under the user's tereditor directory, never in a project; each is for one agent (`AgentId`) or every ACP agent (blank), and can be disabled; removing an agent removes its own servers. Names are unique ignoring case and never `tereditor` (`AcpMcpRules`, checked by the form and the host). `session/new`, `session/load` and `session/resume` pass tereditor's own entry first, then each enabled server that reaches the agent: stdio `{name, command, args, env: [{name, value}]}` always, `{type: "http"|"sse", name, url, headers: [{name, value}]}` only when the agent declared `mcpCapabilities.http` or `.sse`. A skipped server is logged by name; env and header values are never logged. After `initialize` the host records the forms the agent took (`AcpAgentEntry.McpTransports`), and `mcpServers` returns them for the asked agent so a tab read before the chat still marks what it did not take; `TereditorSupport` counts only tereditor's entry. A change applies to chats started or reopened afterward; a running chat keeps what it started with, and the tab says so. The Capabilities tab's MCP SERVERS section (`AcpMcpSection`) lists the servers that reach the agent in the shared capability rows (scope, form, off and not-taken chips, env and header names but no values) with Edit…, Disable or Enable, Remove… and Add an MCP server…; the popup (`AcpMcpDialog`) is the shared `AgentMcpForm` (Claude Code's fields) plus For: this agent or all ACP agents. Checks: `--acp` (`AcpMcpServersChecks` through the real chat host and fixture agents; `AcpCapabilitiesChecks` for the tab).
- The stdio bridge (`AcpMcpBridge`): a hidden mode of the tereditor executable, `tereditor --acp-mcp-bridge` (the same kind of entry as `--terminal-relay`; under `dotnet` the host passes the entry assembly first). The host's MCP route is one POST per JSON-RPC message with JSON in and out, GET answers 405 and there is no SSE, so the bridge is a relay: each stdin line is posted to the URL in `TEREDITOR_ACP_MCP_URL` (the token never appears in arguments), the reply becomes one stdout line, and a notification (202 or an empty reply) writes nothing. Requests run at the same time. A failed post or an error status with no JSON body answers a request with a JSON-RPC error for its id so the agent never waits; stdin closing ends the bridge once running requests finish. Remote hosts: the address is the host's loopback address, and the agent and its bridge are started by the plugin's host process on that same machine, so the loopback address is reachable there; this holds for any host that is the tereditor desktop executable. A host binary without the mode (the headless host, where ACP is off) is not covered, and an agent a client starts on its own machine is not either.
- Session: `session/new` (modes, models and config options of the answer fill the header), `session/load` when the agent advertises
  `loadSession` and the chat has a stored session id (the replayed updates rebuild the transcript), `session/resume` when it advertises only
  `sessionCapabilities.resume` (no replay; the chat says the earlier messages are not shown), otherwise a new session starts. A start that
  is refused for a sign-in keeps the session it was to open (`target`), so the retry opens it and never a new one,
  `session/prompt` for a turn, `session/cancel`, `session/set_mode`, `session/set_model`, `session/set_config_option`. Messages sent while the
  agent is starting or taking another turn are held in order and shown in the queue strip. They run when the agent is ready. The user can edit
  or remove them, or send one now, which interrupts the current turn and puts the chosen message first. A message stays visible if startup fails.
- Pickers: the chat shows what the agent offers and nothing else. An option with category `mode` or `model` (or id `mode` or `model` when it has
  no category) fills the mode or model picker, and is set with `session/set_config_option`; `session/set_mode` and `session/set_model` are used only
  when the agent offered `modes` or `models` instead. Config options replace `modes` and `models` for the same purpose. Grouped select values are
  flattened; a group becomes the model's provider. Every other select or boolean option gets a chip of its own whatever its category
  (thought level, model parameters, permissions, custom ones), set by `chatSetOption`; a select of exactly on and off reads like a switch
  ("Allow All off"). An agent may offer no model list at all: GitHub Copilot CLI sends only a mode option, an Allow All select and `modes`, so it
  has Mode and Allow All chips and no model chip. The answer of `session/set_config_option` and every `config_option_update` carry the full set of options and
  replace what is shown. The client advertises boolean options. An agent that offers no model and no mode gets neither chip.
- Chips under the input: ACP chats offer every chip but Claude's Chrome launch fact (the mode picker keeps its toggle even before
  an agent lists modes). The choice is one per configured agent, `AcpSettings.ChatHiddenChips` keyed by entry id (`AcpChipChoices`); a chat
  whose agent this client does not know asks `chatAgents`. The default-agent box writes only `defaultAgent`, so it keeps the chip choices.
- Updates folded by `AcpFolder`: `user_message_chunk`, `agent_message_chunk` and `agent_thought_chunk` (grow one item until another kind of update
  arrives), `tool_call` and `tool_call_update` (keyed by `toolCallId`; text content, diffs as `-`/`+` lines with the file path for the card,
  terminal references), `plan` (one assistant item replaced in place, entries as a checklist), `available_commands_update` (slash menu),
  `current_mode_update`, `config_option_update`, `session_info_update` (title), `usage_update` (context size and cost). An unknown kind is
  logged and skipped; a payload that does not read as the protocol says is logged and costs the chat nothing else. An update whose session id is not
  the chat's own is left out.
- Slash commands (spec: Slash Commands, version 1): `available_commands_update` replaces the list in the header (name without a leading slash,
  description, `input.hint` as the argument hint), and the composer's "/" menu shows it. A chosen command is sent as the text of the first
  `text` block of the next `session/prompt` ("/web query"), before any other block; the agent recognizes it. Nothing is sent as a separate method.
- Subagents: ACP version 1 has no subagent record (the `subagent_update` of version 2 is not spoken; the client negotiates version 1 only).
  The one convention folded is Claude Code's adapter: every update of a subagent carries `_meta.claudeCode.parentToolUseId`, the id of its Task
  (or Agent) call, and a tool call carries `_meta.claudeCode.toolName`. A call named Task or Agent keeps that name (its title is the summary), so
  the shared chat view draws an Agent card that opens the subagent's thread; every message, thought, tool call and checklist stamped with the parent
  becomes an item with `ParentId` of that call and is shown only in the thread. The card's state is the call's status and its result the call's
  output. A permission request is never nested, so it stays visible in the main list. A turn that is canceled, refused or fails settles the calls
  still running as failed. Other adapters report no parent, so their subagent work stays a flat list of calls.
- Stop reasons: `end_turn` is Idle; `cancelled` adds one interrupt marker (the agent's own "The request was canceled by the client.", as a message tail or an error, is dropped when the user asked for the stop; other text and errors stay); `refusal` and errors add a failure notice; `max_tokens` and
  `max_turn_requests` add a warning.
- Permissions: `session/request_permission` becomes a permission card with the agent's own title; the call stays open until the user answers. Where the agent's child plugin names an option `_meta` key (`OptionWarningKey`), the `title` and `message` there become the option's `Warning`: one plain line, control and format characters removed, cut at 300 characters (`AcpChildren.OptionWarning`). The key is asked at each request, so it is gone once the child stops.
  The card shows the tool kind, the files with their lines, the command, path or pattern of the raw input, the agent's text, and a short diff for
  each file change (a new file shows all its lines), with the whole raw input one fold away. Its buttons are the agent's options, in its order and
  with its names, and the answer carries the chosen option id, so `reject_always` works. ACP cannot send a reason, so the card has no reason box.
  Nothing is auto-approved. Allow answers with the agent's `allow_once` option, or `allow_always` when the user asks to remember it and the
  agent offered one; deny answers `reject_once`. An agent that offers no option of the wanted kind is answered as canceled. Canceling a turn
  answers every waiting request as `cancelled`, as the protocol requires.
- Away notifications (`AcpAttention`): from the chat activity the host already publishes, for every ACP agent. A chat seen working that then waits for the user is "<agent> needs you" (blocked); one seen working that goes idle is "<agent> finished" (done). A snapshot raises nothing, and the workbench shows it only while the app is not focused and the chat's tab is open; a click selects that tab. A workspace's chats are watched once one of its chat tabs has been drawn. The wire cannot tell a failed or canceled turn from a finished one, so both read "finished".
- Client methods (`AcpClientMethods`): `fs/read_text_file` (with `line` and `limit`), `fs/write_text_file`, `terminal/create`, `terminal/output`,
  `terminal/wait_for_exit`, `terminal/kill`, `terminal/release`. Every path and every terminal working directory is resolved, symbolic links
  included, and refused when it leaves the workspace root. A terminal runs its command directly (no shell), merges stdout and stderr, cuts the
  front of its output at the agent's byte limit and is killed when released, when the chat closes or when the agent exits.
- File system details: a call's `sessionId` picks that session's roots (the workspace folder), checked at the time of use; an unknown id is
  refused. A read of a file that an editor holds with unsaved changes returns the buffer text (`line` and `limit` apply to it): the host pushes
  `buffer` to the client that opened the chat, the UI half answers with `bufferReply` from `IPluginEditors.UnsavedText`, and no answer in two
  seconds means the disk text. A write goes to disk; an open editor sees it as any external change (a clean buffer reloads, a dirty one shows the
  changed-on-disk banner and is never replaced). A write to a file that controls execution or approval (`AcpSensitivePaths`: Git hooks and
  config, `.claude`, `.codex`, `.vscode`, `.cursor`, `.idea`, `.tereditor`, `.mcp.json`, shell start-up files, `.envrc`, and the folders the agent's child plugin names while it is on) first asks on the chat's permission card
  with the change as a diff; a denial answers the agent with an error. Relative paths stay accepted.
- Process: `ProcessAcpTransport` starts the agent in the workspace directory (or the entry's directory) with the entry's environment added; closing
  stdin and then killing the process tree ends it. It keeps the last 20 stderr lines and gives the exit code once the process ended. An exit shows
  the chat as Exited with a retryable failure notice; opening the chat again starts a new agent and resumes the stored session through
  `session/load` when the agent can.
- Failures (`AcpFailure`, every agent): a failed step (`starting`, `initialize`, `session/new`, `session/load`, `session/resume`,
  `session/prompt`, or the agent exiting while it runs) gives a short line ("The agent couldn't open the earlier conversation: Internal error:
  <reason>") and details: the step, the agent and version, the JSON-RPC message and code, the error's `data` (pretty-printed, cut at 4,000
  characters), the exit code and the last stderr lines. The reason is the message plus the first readable line of `data` (a string, or a string
  under `details`, `detail`, `message`, `reason`, `error` or `description`, one level deep; a Python traceback gives its last line); an exit gives
  the exit code and the last stderr line. The line is `ChatHeader.Error` (one line, 300 characters at most) and the details `ErrorDetail`; a failed
  turn's notice carries them as `Text` and `Detail`. Both pass through `ChatSecrets` with the entry's environment values, tereditor's MCP
  address and token, and the env and header values of the user's MCP servers for that agent (each header value also by its last word, the
  key after "Bearer" or "Token") as known secrets, and web address queries are hidden. The plugin log gets the same text at Warn. A sign-in refusal shows
  the sign-in card instead and no details, since the agent's words there can hold a sign-in address. `AcpConnection` reads `error.data`, reads an
  odd `code` or `message` as far as it goes, and drops a message with fields of the wrong type instead of ending the connection.
- History on a failed open: `session/load` clears the chat before the replay; when it fails, the conversation is put back as it was (what the
  replay streamed is dropped) and a failure notice says the earlier conversation did not open, whether the messages shown are from before
  or none are shown, that Restart tries again and that a new chat starts fresh. A chat started again (Restart, or opening a chat whose agent
  exited) starts from what the chat showed, so a failed replay there keeps it too. The record keeps the session id, so Restart sends
  `session/load` again; there is no automatic fall back to a new session.
- Lifetime: the shared session lifecycle (`src/Tereditor.Plugins.Chat/SPEC.md`, "Session lifecycle"). Closing a chat cancels its connect and
  disposes a connection that arrives anyway; opening a chat that is connecting to the same agent changes nothing.

## Registry

- Source: `https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json`, schema version `1.0.0`
  (`{version, agents[], extensions[]}`; each agent has `id`, `name`, `version`, `description`, optional `repository`, `website`, `authors`,
  `license`, `license_url`, `icon` and `preview`, and a `distribution` with any of `npx` and `uvx` (`{package, args?, env?}`) and `binary` (per
  `darwin|linux|windows`-`aarch64|x86_64` target: `{archive, cmd, args?, env?, sha256?}`). The per-agent schema is `agent.schema.json` of the
  registry repository. `tests/Tereditor.Checks/Fixtures/acp-registry.json` is a trimmed real copy.
- Cache (`AcpRegistryCache`) under `~/.tereditor/acp/registry`: a copy younger than the registry's 5 minute `max-age` is not refetched; a stale
  one is revalidated with `If-None-Match` and `If-Modified-Since` (a 304 keeps it); offline, or when the answer is not a registry, the saved copy
  is shown with a note; only with no copy at all a built-in two-agent seed stands in, and says so. Files are written beside and moved into place.
- Install (`AcpInstaller`): the settings page asks for a plan first (source, exact command line, SHA-256, license, repository) and shows it;
  `Install` needs `Confirmed` and the agent, distribution kind and version of that plan, or it refuses (the registry may have moved on), so every
  agent and every version needs its own confirmation. npx entries run with Bun (`bunx <package>`, started as `bun x`) and uvx entries with uv (`uv tool run <package>`), both found by `IPluginHostContext.ResolveRuntimeAsync`: the path the user pinned, an install on PATH, or the copy the Runtimes for tooling plugin downloads on first use, checked against its SHA-256. No Node or npx is needed. `npx` itself starts an npx entry only when no Bun is available and `npx` is on PATH. When neither is available, the chat fails with the plain message the host gives (for example that Bun is not installed and Runtimes for tooling is off, and where to turn it on); it never fails silently. Both are pinned by the
  registry. Turning the ACP plugin off deletes everything it downloaded: `~/.tereditor/acp/agents`, `registry` (the registry copy and icons) and `bun`. The agent list, the user's sign-ins, keys and settings stay. A binary is downloaded over https only, checked against the registry's SHA-256 (a mismatch discards it; a missing checksum is
  said so in the plan), unpacked with the platform's `tar` into `~/.tereditor/acp/agents/<id>/<version>/` and its command must stay inside
  that directory. The registry's `preview` channel is ignored.
- Entries for agents tereditor supports directly (a small id list in `AcpRegistry`: Claude and Pi adapters) get a Not recommended tag with the
  reason, sort after the others, and say so in the install confirmation. Their list rows show a small muted Not recommended tag after the version, with the reason as tooltip. A row shows the version once (after the name, never inside it); name trims, version, tag and action keep their width. They stay installable. Manually added agents are never flagged.
- Icons: the registry gives each agent an `icon`, an https url of a 16x16 monochrome SVG on the registry's own host that uses `currentColor`.
  `AcpIconCache` (the host half, under `~/.tereditor/acp/registry/icons`, one `.svg` and one `.json` of validators per agent id) fetches only
  urls that are https, on the registry's host and default port, with no credentials, with no redirect followed, a 10 second timeout and a 64 KB
  cap, and revalidates with the ETag like the registry (a copy younger than 12 hours is not refetched). `AcpIconRules` refuses a document that is
  not well-formed SVG XML, declares a doctype, contains `script`, `foreignObject`, `image`, animation or embedding elements, an event handler, an
  `href` that is not a `#fragment`, or a CSS `url()` or `@import` that is not a fragment; an icon that turns unsafe is dropped with its old copy.
  Ids that are not plain file names are skipped. The UI asks the host (`icons`, never with urls) after the list is shown and draws the SVG with
  the theme's text color for `currentColor` (hard-coded colors stay); until then, with no icon, for a rejected one and for custom agents it
  draws the generic ACP glyph. Agent icons (Settings, Appearance): Plain draws the registry SVG with every hard-coded fill, stroke and stop color turned into the text color; Colored keeps the colors the registry icon carries (`currentColor` stays the text color). Every registry icon is monochrome (checked on all 48 in the registry), so `AcpBrandIcons` gives the agents whose brand color is known that color where the host reads icons (`AcpIconCache.LoadAsync`), for every place that draws them; only Junie (green `#21D789`, approximated: no official SVG was available) so far. An icon with a hard-coded fill is left alone. The generic ACP glyph is the ACP brand mark: white on a dark theme when Colored, the text color on a light theme (the site's own light treatment is not confirmed) and when Plain. This covers the New ACP chat menus, the Agent pane chips, the settings list and detail and the chat tabs; open icons redraw on the setting's broadcast and menus draw the current choice when they open. The New ACP chat menus read icons from disk only. The chat header keeps the plugin's own icon. A chat tab wears the icon of the agent it talks to: the UI asks the host (`chatAgents`, a chat id to agent id map per workspace) and draws the cached SVG through a tab decoration (`TabDecoration.IconSvg`) in the tab's text color. The tab strip, the tab list and the rail use the same decoration. A chat with no known agent, a custom agent, or an agent with no icon on disk keeps the generic ACP icon. Reading the tab icons fetches nothing. Starting a chat for a registry agent does: when that agent's icon is not on disk, the host fetches that one icon in the background through the same `AcpIconCache` (same url rules, size cap, checks, timeout and atomic write), once per agent per run. The chat start never waits for it and a failure is only logged at debug level, without its message. A custom agent does nothing. The UI then asks `agentIcon` (an agent id, answered with that one icon or nothing) and redraws the tabs when the icon arrives.
- Settings layout: Settings > ACP fills the height of the settings body, so only the agent list (and the pane, when it is taller) scrolls; the trust notice and the status line stay fixed. It is a dense list on the left and a large pane on the right (`MasterDetail`, the list is resizable), under the registry trust warning and the status line. The search is pinned at the top of the list's rail and the list scrolls under it; Refresh and Add custom agent sit under the list; the pane has the full height. The status line gives the registry time in plain words ("Fetched 2 minutes ago", "Saved copy from 3 days ago"), never a raw ISO stamp. The trust warning (`AcpInstallPlan.TrustNote`) shows once on the page, in the banner above the list; the intro, a registry agent's pane and an installed agent's pane do not repeat it (the install confirmation still carries it). The list (`AcpRows.Combined`) has Installed agents (registry installs and custom ones, by name) pinned
  under an Installed heading, followed by the registry agents that are not installed under a Registry heading. An installed registry agent
  appears once, in the pinned group. The search filters both groups by name, description or id, and installed matches stay on top. A row shows the
  agent's icon, name, version (Custom for a custom agent), one line of description and, at the right, Install (or Not on this machine) for a registry row, or
  a mark for an installed one (a red alert when the host knows something is wrong: the program path does not exist, or the last start of a chat failed,
  `AcpAgentList.Problems`; an Update button for Update available, a refresh icon with the tooltip "Update to <version>"; a check otherwise, tooltip "Installed, no update available"). Selecting a row shows its pane; nothing expands under the row. A registry row's pane shows the
  description, version, kinds, links, license, the trust notice and Install; a finished install selects the installed row. If the registry cannot be read, installed agents still show with a plain message. An installed agent's pane holds:
  name, tags (Registry or Custom, Not recommended, Update available, Off, Default), description, version, source, website and repository links (https only), license,
  install status and location, what was verified, a switch to offer it in the launcher, a switch to make
  it the launcher's default, the executable override with a Use default arguments switch and the arguments one per line (a registry agent), or
  its command and arguments (a custom agent), environment, working directory, the command line that will run, Update to or Reinstall, and
  Remove. Fields save when they lose focus. Update and Reinstall keep the user's overrides, working directory and environment. The row's Update button and the pane's Update to button do the same: plan, confirm, install that one agent; the row says Updating… (the pane button is off) until the host answers, then shows the new version; a failure shows "Update failed: <reason>" on the row (with the problem dot) and in the pane, keeps the old version and brings the button back. An agent without a newer registry version has no update button and nothing is requested for it. Remove asks in
  the overlay and deletes a registry install's files under `~/.tereditor/acp/agents/<id>` (nothing outside it). There is no "use the program on
  PATH" choice: a registry binary has no name to look up, and uvx agents already run through the PATH.
- Version lines: a registry install's detail page shows its version once. The Version line is left out when the source line already names that version as a whole (`AcpRows.NamesVersion`, for example `@github/copilot@1.0.121`); a download with no versioned source keeps it. An installed version behind the registry shows in the status line as `Installed X. Version Y is available.`. The agent pane's Context tab drops its Version line when the Runs line names the version.
- Add custom agent: a popup in the overlay with name, command, arguments, environment and working directory. It refuses an empty name or command,
  a name already in the list, an environment line that is not NAME=value, and a relative working directory; Add selects the new agent.
- Checks on a download: the registry's schema has an optional `sha256` per binary target and nothing else to verify (no signature, minisign,
  cosign or digest fields).
  A checksum the registry lists is always checked, after the download and before anything is written or unpacked, with a fixed-time compare;
  a mismatch, a value that is not 64 hex digits, or a download that is not https refuses the install. The plan, the confirmation, the detail
  pane and the entry say what applied: SHA-256 verified, No checksum from the registry, Version pinned or Not pinned. Packages get no check
  beyond the pinned version. No signature scheme exists to implement. `AcpInstallPlan.TrustNote` (third-party programs, run with the user's access, install only trusted ones) is in the confirmation and once at the top of the registry browser.
- Install confirmation: the plan is shown in the in-window dialog (`DialogWindow`), over the window that has the Install button, with the name
  and version, source, command, checksum, license, repository and the explanation; Escape and Cancel install nothing.
- Default agent: a switch in the agent's pane writes `AcpSettings.DefaultAgent` (the plugin's settings, written through `UpdateSettingsAsync`) names the agent a click on the New ACP chat
  button starts. Without a usable default the click starts the only agent, or opens the picker. A default whose agent was removed is kept and
  ignored (the settings say so), so adding it back restores it. Right-click lists every agent in order with the default marked, and ACP settings;
  on a touch screen a tap opens that menu. This is the split of the Claude Code launcher.
- Custom agents: command, arguments, environment and working directory typed in the settings page; adding one is the confirmation.
- Credentials: tereditor never shows a field for them and never reads a secret.
- Default mode: an agent's pane has a "Mode for new chats" choice (`AcpAgentEntry.DefaultMode`; blank, shown as "Agent's default", keeps the agent's own). The choices are the modes the agent listed in its last chat (`KnownModes`, kept by the host when a session opens, so an edit from an older copy cannot wipe them); with fewer than two known modes the control is not shown at all. The pane's "Runs:" line comes from `AcpEntryText.Resolve`, the same function the launcher uses: a registry npx agent shows `bunx <package>` when Bun is provided (npx only when it cannot be), uvx and binaries show as they run. After `session/new` a chat switches to the default through the normal mode request when the agent lists that mode and is not already in it; a refusal is logged and the agent's own mode stays. Cause of issue #63: GitHub Copilot sends its modes (URL-valued ids) in `session/new`, so the chat's Mode chip worked, but no settings page had a place to choose one for new chats.
- Signs in with: each agent's pane has a "Signs in with" list, and the failed-start card repeats it. The host (`signIn` method, `AcpSignIn`)
  lists, in the agent's own order and from names and file existence only: variables set in the launch environment (the host's merged with the
  entry's own; names, never values), a stored credential file that exists, the GitHub CLI account, and what the agent said. The first source
  known to be there is marked "checked first", and only for an agent whose order is documented. A tooltip gives the reason: what is not set, what was
  skipped and why, and the order. The list says what is available and in which order the agent checks it (one source shows as plain text, several as bullets). It never claims which source the agent used.
  - Table (`AcpSignIn.Known`, documented facts only). `github-copilot-cli`: `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN`, then the OAuth
    token that `copilot login` keeps in the OS keychain (service `copilot-cli`), then the GitHub CLI login as the last fallback. A variable
    silently overrides a stored login. With `COPILOT_PROVIDER_BASE_URL`, `COPILOT_PROVIDER_TYPE` or `COPILOT_PROVIDER_API_KEY` no GitHub login is
    needed; the line names the variable. An agent not in the table shows only variables of its own entry whose names look like credentials
    (TOKEN, KEY, SECRET, AUTH, PASSWORD, CREDENTIAL), unmarked, and no GitHub CLI. A row can also list credential files under the home folder.
  - GitHub CLI: `gh auth status --hostname github.com`, run on the host with a 5 second limit, with the token variables removed from its
    environment. Only the account name is kept from the output; `gh auth token` is never run. The answer is cached for 30 seconds.
  - Keychain: never queried. Asking for an item that another program stored can raise a permission prompt, and the prompt would be a surprise
    while the user is only looking at settings. Once the agent has answered `initialize` in this app run, or a start has failed, the list says
    "A stored login, if you ran `copilot login`", as something that may be there. Nothing is marked "checked first" after such a line.
  - The agent's own answer: after `initialize` the host keeps `authMethods` in memory (name, description, and for a terminal login its label).
    They show as "The agent offers this sign-in". If the agent advertises `agentCapabilities.auth.status` (the unstable `auth/status`), it is
    asked once at start and its accounts show as "The agent says it uses". The settings pane never starts an agent to ask.
  - Terminal login: a method of `type: "terminal"` runs the entry's program and arguments plus the method's `args`; a method with
    `_meta["terminal-auth"]` (GitHub Copilot CLI 1.0.112 sends this with no `type`) runs its own `command`. A bare command that is the entry's program
    is the entry's launch command. The line has the method's own variables first, every part quoted for the shell, and never the entry's
    environment. "Run in terminal" opens a terminal tab with that line (the tooltip shows it all); the user signs in there. Nothing is run
    without a click and nothing is typed for the user. The settings pane asks again when the window gets focus back, and "Check again" asks at once.
  - Protocol sign-in: a method that is not a terminal login (`type: "agent"`, the default) is signed in by the agent itself (https://agentclientprotocol.com/protocol/authentication: the client sends `authenticate` with only `{"methodId": ...}` and must not send a terminal method; after success new sessions work). From the settings pane, the button named after the method (its own name, for example "Log in with Google") calls the host's `authenticate` method (`AcpAuthenticate`): the host starts the agent once, apart from any chat, sends `initialize`, checks the method id is one the agent offered and not a terminal login, then `authenticate` (5 minute limit). `initialize` also says `clientCapabilities.auth.terminal: true`, so an agent may offer `type: "terminal"`. The start or a prompt counts as needing a sign-in on `-32000` or on a refusal whose text says authentication is required, and the card is shown even when the agent listed no methods.
  - Ready right after sign-in (`AcpChatSession`): a chat waits for a sign-in when the agent refused its start, or refused a prompt (the prompt is not a failed turn: it waits, and the card shows). The card's buttons are `AcpChatSignIn` requests: a button named after the method, per protocol method, "Run in terminal" for a terminal login, and "Try again". The host answers each at once (`chatSignIn`, `watchSignIn`) and the chat reports the rest, so no call waits for the user in the browser (a remote client's calls have a 60 second deadline).
    - The method button runs `authenticate` on the chat's own connection, as the protocol has it (a chat whose agent exited starts it first). Then a chat with no session opens one on that connection; an agent that refuses it again is asked again a few times over about 15 seconds (`SettleDelays`, for an answer that comes before the login is usable), then started again once.
    - After a sign-in made outside the chat, the chat starts its agent again (the protocol asks a client to reconnect after a terminal login, and an agent may read a stored login only when it starts) and resumes its session (`session/load` when offered; otherwise a new session, and the chat says the agent does not know the earlier messages). The triggers: the settings pane's sign-in succeeded (every waiting chat of that agent), the watched terminal tab's command ended (its shell reaches its own prompt, the shell exits or the tab closes; plugins get no exit status, so a failed login shows the card again), and Try again.
    - The prompt that waited is sent once, by the host, when the chat is ready; refused again right after a sign-in on the chat's connection, the agent is started again once first. A launcher's first prompt that the start never took is still the view's, sent when the chat is idle. The composer keeps what the user typed. Opening the chat again while a sign-in or a start after one runs returns it as it is, so a second client or Restart cannot cut it. The sign-in is over in the same step that makes the chat ready (its session opens with nothing waiting, or the waiting prompt's turn ends), so a message sent as soon as the chat shows Ready goes, even while the chat still switches to the agent's default mode; one sent before the waiting prompt went is refused so it cannot overtake it (`AcpSignInChecks`, a held `session/set_mode`).
    - A failed `authenticate` shows "The sign-in did not work" and the log gets only the error code: the agent's words can hold a sign-in address or a code.
  - Junie (4171.7, read from its package with `javap`; the agent was not run and nobody signed in): it offers `jetbrains-account` ("Junie Account", browser) and `junie-cli` (`_meta["terminal-auth"]`, an interactive Junie whose Account screen signs in). Its v1 session checks the sign-in when a prompt is prepared (`AcpSessionAuthGate.awaitAuthenticated`), not in `session/new`, and refuses with `AUTH_REQUIRED` and "Authentication is required before this operation can be performed.". Its browser sign-in waits for the login to settle and saves it before it answers. Cause of "only the next chat works": the chat opened fine, the prompt failed as a turn with no sign-in card, and the sign-in made in another process never reached the running chat, while a new chat started a process that read the stored login. Assumed, not proven: that a running Junie does not pick up a login another process stored; the fix restarts it either way.
  - Checks: `--acp` (`AcpChecks.SignIn`): a fake `gh` that records its arguments, a sentinel token that must appear nowhere, credential files in a temp home, and the fake agent in its terminal, `auth/status` and not-signed-in modes.
  - Checks: `--acp` (`AcpSignInChecks`): the real host in the plugin runtime with fixture agents that refuse at `session/new` or at the prompt, keep the login in the connection only, read a stored login only at start, or answer `authenticate` early; every entry point (the card's sign-in, the settings pane, Run in terminal with its tab's events, Try again); the prompt sent once; no address or token in the chat or the log; and the chat view rendered headlessly over that host, ready after the card's sign-in with the typed text kept.

- Prompt content (`AcpPromptBuilder`): the text comes first, then one block per chip. Paths are host paths in `file://` URIs; a folder link ends with a slash. An editor or preview selection is an embedded `resource` (label `path:start-end` or `path (selected text)`, then the text; the range also rides in `_meta.tereditor`) when `promptCapabilities.embeddedContext` is on, else a `resource_link` plus the text in a fenced block. A selection over 100000 characters is linked with its range and the chat says so. A picked file or folder is a `resource_link` (a file with its size), never embedded. A finished `@path`, `@"path with spaces"` or `@path#L1-5` in the text is resolved on the host (`~` is the host's home, a relative path starts at the workspace). A file that exists becomes an embedded `resource` when the agent takes embedded context and it is under 100000 characters of text, else a `resource_link`; a range is an excerpt; a folder is a link. A path outside the workspace is sent the same way, because the user typed it; when it can only be a link the chat warns that the agent may not be able to open it (the client's file methods stay inside the workspace). An explicit path (`/`, `~`, `./`, `../`) that does not exist gets a notice and stays text. A picked or dropped file whose path the host lacks (a host on another machine) is not linked; the chat says it was not sent. The `@` menu works in this chat through the shared `chatFiles` and `chatCompletePath` handlers (`ChatFileSearch`). Images go inline only with `promptCapabilities.image`; without it a picked image is linked and a pasted one is dropped, and the chat tells the user. The editor's own context (chip kinds `selection` and `file`, sent as chips because `ChatAgent.StructuredContext` is on) is left out, with a note, when the file is outside the workspace or Git ignores it; a file the user picks is sent anyway. The chat view shares the chips and `ChatMentions` with the Claude Code chat.

## Agent pane

An ACP agent's Context tab lists no files unless a child plugin serves the agent: ACP gives tereditor no list of the files an agent reads, so the agent reports its own context in the chat. With a child, the tab draws the files the child lists with the shared Agent UI context list ([Children.SPEC.md](Children.SPEC.md)).

Each enabled ACP agent is its own chip in the Agent pane, with its own name and icon, beside Claude Code, Pi and omp (`AgentPaneRegistration` `acp` with `Agents`; there is no ACP chip and no second row). The ACP default agent (`defaultAgent`) comes first among them, and with `default-agent` set to `acp` the ACP chips come before the others. `AcpAgents` keeps the list in memory: read from the host once at activation and taken from every list the host returns (the settings page's read, add, edit, removal and install, and the New ACP chat button's read), so a chip appears, is renamed or goes away as soon as the user changes the agent. Chip icons are the ones on disk (`AcpTabIcons`; the settings page's icon read adds to them); nothing is fetched for a chip. A focused `acp-chat` document selects the chip of the agent it talks to (`AcpTabIcons.AgentOf`; a restored chat selects it once the host has said). Each chip's content describes that agent only. Tabs: Context (the agent's name, version, command and folder; the chat itself reports the rest, or the child plugin's files when one serves the agent), Settings (the mode for new chats, read only), Capabilities (the support line, tereditor's tools line and popup, and the user's MCP servers; see Protocol; then the skills, hooks, MCP servers and plugins a child plugin lists, read-only) and Account (the "Signs in with" list and sign-in actions of the settings page, then the child plugin's sign-in sources and, when the child names a usage command, its Check usage section; the actions run the same sign-in check the settings page runs, which may ask the GitHub CLI for the account). Every tab links to Settings › ACP, which keeps what is not about one agent: adding agents, the registry, install, custom agents and every edit. The add button after the chips ("Add an ACP agent") opens it too; with the plugin on and no agent, the pane shows no ACP chip, says no agent is set up yet and shows that button. A turned-off agent ("Offer this agent in the New ACP chat button and the Agent pane") has no chip. `--agent-pane` checks the real registration against a recording context: no host request from chips appearing or the Context and Settings tabs; Capabilities asks only for the tools and the MCP servers.

## Not yet supported

- Writes shown as a diff on the tool card: a write through `fs/write_text_file` has no tool call to attach to, so only a tool's own diff content is drawn; the write itself reaches an open editor through the file watcher.
- The terminal service: agent terminals are plain child processes owned by the chat, not terminal tabs, and are not in the owned-process
  registry (that registry is keyed by a terminal tab).
- Junie's real sign-in has not been run against the real agent: its behavior above is read from its package, and the mechanisms are checked against fixture agents.
- A terminal login's exit status: plugins are not told it, so the end of the command is the signal. A login that keeps running (Junie's interactive screen) needs Try again or closing the tab.
- The keychain and any credential file of an agent other than Copilot: not looked up by ACP, because the facts are not verified. A child plugin may name an agent's login files; the Antigravity child shows its two by existence only, on the Account tab below the sign-in list.
- The `preview` channel and the registry's `extensions` are not used.
- A plan record (plans are text), audio prompts from the composer, images in
  agent output, `session/fork` and `session/close`, steering a running turn (a queued message waits for the turn, or interrupts it
  when sent now), and a headless UI check of the chat view with streamed ACP output (`AcpSignInChecks` renders the view only for the sign-in card; the chips and the
  approval card are covered by `--claude-chat-ui`; the ACP folding is covered by `--acp`). A thought level is an option chip, not the model menu's effort.
- Unstable ACP methods and extensions other than the ones named above (`session/set_model`, `auth/status`, `systemPrompt`), and vendor `_meta` fields other than those a child plugin's profile names.

## Earlier conversations

Resume works for every agent that can open a stored session, the same way Claude Code and Pi chats do: the launcher's right-click menu and the
chat's "Past conversations" list (the shared "+" menu row and the "Resume conversation" command) show the workspace's sessions, newest first,
with title and time; a chosen session opens in a new chat tab of its agent and its history is replayed. A session another chat runs focuses that tab.

- What the agent declares decides everything (`AcpAgentInfo.ResumeSupport`, kept on `AcpAgentEntry.Resume` after every `initialize`, preserved across
  reinstalls): `list` (it can open a session and `sessionCapabilities.list` is present), `own` (it can open one, through `loadSession` or
  `sessionCapabilities.resume`, but cannot list) and `none`. Blank means the agent has not started yet.
- `none` shows nothing: the chat header carries `NoResume`, so the shared view leaves out the "Past conversations" row and the "Resume conversation" command, and the
  launcher offers no item. A blank entry shows nothing in the launcher until the agent has started once (capabilities are only known from `initialize`); a chat's own list
  is always there because the chat is connected.
- Listing (`ChatContract.Sessions`, optional `ChatId` or `AgentId` in `ChatSessionsParams`; the agent is the one the chat chose, or the one named): for `list` the host starts
  the agent apart from any chat (like a sign-in, no session, no client methods), sends `initialize`, then `session/list` with `cwd` set to the workspace folder, follows
  `nextCursor` for at most ten pages, and ends it, all within 20 seconds. It also drops sessions whose `cwd` is another folder. A failure is logged and the list falls back to the
  sessions tereditor knows. For `own` the list is those sessions: `AcpSessionNote` (workspace, agent, session id, title and time; the title is the first line of the first message, the time is the last message sent; 100 per agent and workspace, newest kept) in the plugin's state key `history`, written when a message is sent.
  A row carries the agent (`ChatSessionInfo.AgentId`) and, when a chat of the workspace runs the session now, that chat.
- Opening: the chat opens with `ResumeSessionId` and `AgentId` (`ChatOpenParams`); the host gives a chat that has no agent yet that one and stores the session id in the
  chat's record before the start, so a start that fails keeps its target. The launcher chooses the agent (`chooseAgent`) first. The stored session id is opened again after a restart
  (`session/load` on the new process), which is also how a closed tab comes back.
- Registry agents, as read from `initialize` of the pinned versions (2026-12-07; no agent was signed in, so `session/load` against a real stored session was not run):

| Agent (version) | `loadSession` | `sessionCapabilities` | Resume offered |
| --- | --- | --- | --- |
| github-copilot-cli 1.0.121 | yes | close, list | list |
| claude-acp 0.115.0 | yes | additionalDirectories, close, delete, fork, list, options, resume, status, systemPrompt, title | list |
| codex-acp 2.13.0 | yes | additionalDirectories, close, delete, fork, list, options, resume, systemPrompt, title | list |
| pi-acp 0.0.35 | yes | delete, list | list |
| auggie 0.37.0 | yes | list | list |
| qwen-code 0.29.5 | yes | list, resume | list |
| kimi-code 2.9.0 | yes | additionalDirectories, close, delete, fork, list, resume | list |
| qoder 1.1.106 | yes | additionalDirectories, close, delete, fork, list, resume | list |
| bob 2.1.0 | yes | close, delete, list, resume | list |
| dimcode 0.5.38 | yes | close, fork, list, resume | list |
| dirac 0.6.4 | yes | close, delete, fork, list, resume | list |
| nova 1.1.70 | yes | agents, close, delete, fork, list, resume, search, tools | list |
| minimax-code 0.8.4 | yes | close, fork, list, resume | list |
| kilo 7.8.32 | yes | close, fork, list, resume | list |
| glm-acp-agent 1.19.0 | yes | close, fork, list, resume | list |
| gemini 0.72.0 | yes | none | own |
| codebuddy-code 2.189.0 | yes | none | own |
| deepagents 0.1.7 | yes | modes, commands (not session methods) | own |
| agoragentic-acp 1.3.0 | no | none | none |
| cline, grok-build, factory-droid | not known | no answer to `initialize` within 25 seconds | not known |
- Not probed: agents shipped only as binaries or through uvx (amp, antigravity, autohand, cortex-code, corust, crow-cli, cursor, devin, fast-agent, goose, harn, junie, kimchi, kimi, kiro, minion-code, mistral-vibe, muse-code, opencode, poolside, stakpak, vtcode) and sigit; their support is read from `initialize` at their first start. Rows are from the registry's pinned versions started with `initialize` only, in a clean home. Not run: `session/load` replay against a real Copilot session (needs a sign-in).
- GitHub Copilot CLI 1.0.121 (npm `@github/copilot`): `initialize` answers `loadSession: true` and `sessionCapabilities: {close, list}`; `session/list` answers `{sessions: []}` without a sign-in; `session/new` and `session/load` answer `-32000 Authentication required`; `session/resume` is method-not-found. Its sessions live under `~/.copilot` (a `session-state` name is in its binary; this was read, not observed, because no session could be created).

## Checks

`--acp`: the manifest and Early support label; framing, version negotiation, session new, prompt streaming, cancel, load and crash against the
in-process fake agent (`tests/Tereditor.Checks/AcpFakeAgent.cs`); the folded transcript; permission answers by option id and cancellation; the pickers for an agent that offers only config options, only modes or only models and the request each one sets; fs and terminal
methods and their confinement (including a symbolic link and `..`); registry parsing against the fixture, the cache, offline fallback and
seed; registry icons (url rules, unsafe SVGs, size cap, cache and offline, the generic glyph); the row model and search; the install confirmation facts; the agent list model, detail model and tags, the add popup's validation, checksum and trust checks, the launcher's default, removed default, turned-off agents and menu; install confirmation, version mismatch, checksum failure and unpacking; the settings page's text forms; the safety warning appearing once, the search pinned in the rail while the list scrolls, relative registry times; the Sign in with buttons, `authenticate` carrying only the chosen method id and never a terminal method, and a refusal in Junie's words. `--acp` also runs `AcpResumeChecks`: an agent that lists (paged, another folder dropped) and loads, with the replay and the chat that runs a session named in the next list; one that loads but cannot list (its own sessions, titled by the first message, and no `session/list` sent); one that opens none (nothing offered, `NoResume`, the agent not started again to ask); one that only resumes (`session/resume`, no replay, the notice); a restart over the same state that loads the stored session; the launcher's rules and labels. Checks never launch a real agent
or download from the registry.
