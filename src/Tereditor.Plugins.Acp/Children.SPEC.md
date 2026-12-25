---
id: module-plugin-acp-children
type: module-design
status: active
title: ACP child plugins
parent: module-plugin-acp
---

# ACP child plugins

The ACP plugin talks to any agent that speaks the Agent Client Protocol. ACP covers the conversation, and nothing about the agent's own files:
its instructions, skills, hooks, MCP servers, settings or account. A child plugin adds that for one agent, so its side pane can reach the
level of the Claude Code plugin. Antigravity (`antigravity-acp`) is the first child; [Freehand](../Tereditor.Plugins.Freehand/SPEC.md) the second, with a launcher of its own.

## What the Claude Code plugin gives, and what is shared

| Area | Claude Code plugin | Shared today | For an ACP agent |
| --- | --- | --- | --- |
| Instruction files | Resolver lists every file a session loads (`ClaudeConfig/Resolver.cs`) | Drawing: `AgentContextList` (Agent.UI) | The child reads the files; ACP draws them |
| Tereditor instructions | Appended prompt, per project sections | Composition in the host; `InstructionSectionsView` | ACP already composes the text; delivery depends on what the agent advertises |
| Settings files | Settings editor over every scope | Row widgets in UI.Kit | The child reads values; ACP shows them read-only with Open |
| Hooks | Bundled status hooks and the user's hooks | No | The child lists the user's hooks |
| Skills | List, create, turn off, move, delete | Workflow skills in Agent.Skills | The child lists them |
| Subagents | Agent files, agent teams | No | Only when the agent reports a parent on the wire |
| Slash commands | Listed from files | `ChatHeader.Commands` | Generic: `available_commands_update` |
| MCP servers | `.mcp.json`, connectors, add and toggle | Tereditor's own server; `AgentToolsSection` | The child lists the agent's own config; user-added servers come from the ACP MCP feature |
| Plugins | Marketplaces through the `claude` CLI | `AgentCapabilities` (Pi, omp) | The child lists them when the agent loads them |
| Account and usage | `claude auth status`, usage poller | `Account`, `AccountFrames` | Generic sign-in list; the child adds credential sources and plan facts, and may name the program's own usage command (Check usage) |
| Notifications | From hook status | `AgentAttention`, `NotifyAttention` | Generic from chat status (built: `AcpAttention`) |
| IDE bridge | Claude's lock file and WebSocket MCP | `EditorContextTracker` | ACP's `fs/*`, `terminal/*` and prompt selections already cover it |
| Sessions | Resume, revive | `ChatSessionPicker` | Generic: `session/list`, `load`, `resume` |
| Chat mode | stream-json | `ChatContract`, `ChatView` | Generic |
| Model provider | Providers slot | `UiSlots.ModelSource` | Not applicable for most: an ACP agent signs in by itself. A child with a UI half can embed the slot (Freehand passes the source on its agent's command line) |
| Status line | A settings key only | No | Not applicable |

## Antigravity: what it has

Sources: the registry entry (`antigravity-acp` 1.5.2, binary only, license proprietary, website https://antigravity.google/docs/ide/extensions);
the Linux x86_64 archive, checked against the registry's SHA-256: `agy_acp_server.par` (a Python 3.14 zip application; the ACP server's
modules are under `google3/cloud/developer_experience/antigravity_extensions/acp_server/`, marked Apache 2.0) and `localharness_external` (a
Go binary; it carries the product guide as text); the public docs (https://antigravity.google/docs/skills,
https://antigravity.google/docs/rules-workflows). The agent was not run and nobody signed in, so everything below is read, not observed.

`<home>` is `$GEMINI_HOME` when it is set and not empty, else `~/.gemini` (`paths.py`). The value comes from the agent's launch environment.

| Area | Antigravity over ACP | Where | Reachable |
| --- | --- | --- | --- |
| Tereditor instructions | Takes appended text at `_meta.antigravity.systemPrompt.append` (a string) on `session/new`, `load` and `resume`; advertises `agentCapabilities._meta.antigravity.systemPrompt.append: true`. It does not advertise the standard `systemPrompt`, so tereditor sends it nothing today | `system_prompt.py`, `request_meta.py`, `server.py` `initialize` | Wire |
| Rules | `GEMINI.md` and `AGENTS.md` walked up from the working directory to the repository root; `.agents/rules/*.md`; the global `<home>/GEMINI.md`. Each file is cut at 24,000 bytes | Harness guide. The ACP server passes no rule paths, so the harness finds them; not verified for the ACP surface | Files |
| Skills | `<home>/config/skills`, `<cwd>/.gemini/skills`, `<home>/antigravity-cli/skills`, `<cwd>/.agents/skills`, plus the same two project folders of each additional directory. A skill is `<name>/SKILL.md` with `name` and `description` front matter | `server.py` `resolve_skills_paths` | Files |
| Hooks | `<home>/config/hooks.json`, then `<cwd>/{.agents,.agent,_agents,_agent}/hooks.json` (no walk up). Named hooks with `enabled` and the events `PreInvocation`, `PostInvocation`, `PreToolUse`, `PostToolUse`, `Stop`; tool events group handlers under a regex `matcher`. A file of the Gemini CLI form `{"hooks": {"BeforeTool": [...]}}` becomes one `PreToolUse` hook. Commands are split like a shell line and run without a shell, 30 second default timeout. Workspace hooks run only in a trusted workspace; the agent asks through a permission request and keeps the answer in `<home>/antigravity-acp/trusted_workspaces.json`. The guide also names `SessionStart`; the ACP server does not run it | `hooks.py`, `workspace_trust.py` | Files |
| MCP servers | `<home>/config/mcp_config.json`, `{"mcpServers": {name: {command, args, env} or {url, headers}}}` (an entry with only `serverUrl` is not loaded). A server the client passes in `session/new` replaces a global one of the same name. HTTP and SSE are advertised. An enterprise admin can drop or rewrite servers | `mcp_servers.py` | Files and wire |
| Plugins | `plugins/<name>/plugin.json` bundles in a customization root, switched in `config.json` | Harness guide only. The ACP server passes no plugin paths: not verified that it loads them | Files |
| Settings | `<home>/antigravity-acp/settings.json` (Hjson): `auth.type`, `gcp.project`, `gcp.location`, `telemetry.enabled`, `telemetry.target`, `telemetry.outfile`. Never holds credentials | `settings.py` | Files |
| Model, mode, thought level | Config options with `thought_level` | `config_options.py` | Wire, generic |
| Slash commands | `/plan`, `/usage`, `/logout` | `server.py`, `usage.py`, `logout.py` | Wire, generic |
| Account | Methods: Log in with Google, Gemini Enterprise, Gemini API key (`GEMINI_API_KEY`), Agent Platform (`GOOGLE_API_KEY`, or `GOOGLE_CLOUD_PROJECT` and `GOOGLE_CLOUD_LOCATION` with application default credentials). Logins: a real Google sign-in wrote `<home>/antigravity-cli/antigravity-oauth-token`; the ACP code names `<home>/antigravity-acp/acp_token.json` and `acp_business_token.json` (a macOS keychain module also exists). The plan arrives as `_meta.antigravity.tier` (`name`, `id`, `upgradeUri`) on the answers to `authenticate`, `session/new`, `load` and `resume`. Advertises `auth.logout` | `server.py`, `tier_info.py`, `paths.py`, `oauth/` | Wire, file existence |
| Usage | `usage_update` with `used` and `size` (no cost). Over ACP, quota only as the text of `/usage`. Antigravity CLI 1.5.32 (`antigravity acp`) also has `antigravity usage --json` | `token_usage_tracker.py`, `usage.py`; CLI help and changelog | Wire, generic; Check usage |
| Sessions | `loadSession`, `list`, `resume`, `additionalDirectories`; stored under `<home>/antigravity-acp/conversations` | `session_store.py` | Wire, generic |
| Errors | An exception the server does not handle answers -32603 "Internal error" with `data.details` set to the exception text, and the traceback goes to stderr; a pydantic validation failure of the request answers -32602 with `data.errors`; an unknown session in `session/load` or `resume` answers -32002 with `data.details`, `geminiHome` and `expectedPath`. Tereditor shows all of it (ACP `SPEC.md`, "Failures") | bundled `acp/connection.py`, `server.py` `_restore_session` | Wire, generic |
| Subagents | A browser subagent runs inside the agent; its steps are not sent with a parent id | `server.py` | Not reachable |
| Permission cards | The `allow_always` option carries `_meta["agy.security.warning"]` (`severity`, `title`, `message`) | `server.py` | Wire |
| Tool filter | `_meta.antigravity.enabledTools` and `disabledTools` on session requests | `tool_filter.py` | Wire |
| Files the agent ignores | `.aiexclude` rules | `server.py` | Files |
| Telemetry | Starts at `initialize`; `telemetry.*` in settings and `installation_id` | `telemetry.py`, `main.py` | Files |
| Status line, plugin install | Antigravity CLI only | Docs | Not reachable |

## The contract

A child is a builtin plugin with a host half; it may also have a UI half for what is not about the pane (Freehand: a terminal launcher and a settings page with the Model source; Antigravity: the same for its CLI, with the tab's status and chips), never for the pane itself. Its manifest says `DependsOn = [new(AcpManifest.Id, AcpContract.WireVersion)]`, so it
activates after ACP, is switched off with it (the settings cascade), and can call ACP's methods and subscribe to its channels. ACP cannot
call a child, and no control crosses between plugins, so ACP draws everything with the shared Agent.UI parts from data the child supplies.
Builtins are compiled in: there is no runtime loading, nothing reflects over a type, and every message is a record in a source-generated
JSON context, so the whole design is NativeAOT safe.

What a child supplies:

- A profile, sent with `childRegister` when it activates and removed with `childWithdraw` when it stops: its plugin id and label, the
  registry ids and `agentInfo.name` values it serves, the launch variables it needs to see (names only, for example `GEMINI_HOME`), the
  `_meta` path where the agent advertises appended instructions and the `_meta` path where it takes them, the `_meta` path of the plan name in
  session answers, extra folders whose writes ask first, and credential facts for the sign-in list (variable names, files under the home).
- Launch variables, for an agent that takes neither instructions nor a `tereditor` server on the wire as ACP sends them: `McpVariable` (ACP sets
  it on the agent's process to the chat's MCP address and leaves its own `tereditor` entry out of `mcpServers`; the agent's own configuration,
  which the child keeps, names the server) and `InstructionsVariable` (ACP sets it to the workspace's instruction text; the child's own hook in the
  agent reads it). They are set when the process starts, from the child that serves the agent then, and the support line counts them.
- A terminal program (`AcpChildTerminal`: the terminal record's kind, the command, its version and tereditor support), for a child that also
  runs its agent's CLI in terminal tabs. The pane then serves those tabs: with the chip of the child's agent when one is set up, else with an
  entry of its own (origin `terminal`, in `AcpAgentList.Terminals`, never in the agent list or a start menu). That entry has the four tabs
  and Check usage; what is about an ACP process is left out.
- Answers about the agent's files: ACP publishes `childAsk` (a query id, the agent id, the workspace folder, the requested launch variables)
  and the child answers with `childAnswer` within a few seconds: context files, skills, hooks, MCP servers, plugins, settings values, the
  workspace's trust state, and notes on what the agent cannot do. Paths, names, descriptions and values only: never a secret, never a token's
  content, never an environment value that is not one the child named.

What ACP provides for every child:

- A way to start its chat from its own launcher: ACP registers an `IAgentChatSource` with `AgentChats` (Agent UI), which finds the child's agent,
  gives its icon and starts, continues or resumes a chat with it. No plugin calls another's UI.
- Matching an agent to a child, and sending the instructions where the profile says when the agent advertises it (support then reads `both`).
- The plan name from session answers on the Account tab.
- Check usage, when the profile names `UsageArgs` (and the launch arguments start with `UsageFirstArg`, when set): the Account tab shows a
  Check usage button; a press calls `childUsage`, which runs the agent's own program with those arguments (the entry's environment, standard
  input closed, the profile's `UsageVariables` under the entry's own, 30 seconds, both streams cut at 64 KiB, never twice at once per agent) and hands the output to the child in a `childAsk` with
  `UsageOutput`. The child answers `AcpChildAnswer.Usage` (quotas with percent used or a value, reset times, an optional group with a note, else the output as plain text, or a
  problem). ACP stamps the time and keeps the last reading in memory for this run of the app; a failed check keeps the last numbers with the
  reason. Nothing runs when a tab is read, and nothing runs in the background. Another program form says why and shows no button.
- The pane: Context draws the files with `AgentContextList`, Capabilities the skills, hooks, MCP servers and plugins, Settings the values,
  Account the sign-in list with the child's sources. Each row opens its file in an editor. With no child, or the child off, the pane is as before.
- Writes the agent makes through `fs/write_text_file` to the child's folders ask first, like `.claude` today.

While a child is on, the agents it serves cannot be removed: ACP's `removeAgent` refuses and Settings › ACP says why, whether the agent is a
registry install, a custom one or one the child set up. With the child off they are removed as any other; an agent the child set up (Freehand's)
stays in the list until then, and the child writes it again when it is turned on again.

Switching the child off withdraws its profile at once: the instructions go back to the standard path only, and the pane drops the child's
sections. Switching ACP off switches every child off.

## Antigravity child: slices

Each slice builds, is checked and is committed on its own. Sizes are rough.

1. Contract and instructions (small). `childRegister`, `childWithdraw`, the profile, the Antigravity plugin with its manifest and profile.
   ACP sends `_meta.antigravity.systemPrompt.append`, reads the plan name and asks before writes under `.agents`, `.agent`, `_agents`,
   `_agent` and `.gemini`. Checks with the fake agent advertising the field.
2. Context tab (medium). `childAsk` and `childAnswer`; the child lists `<home>/GEMINI.md` and each `GEMINI.md`, `AGENTS.md` and
   `.agents/rules/*.md` from the workspace up to the repository root, with size and the 24,000 byte cut.
3. Capabilities tab (medium). Skills of the four folders, hooks of the five files with events and matchers, MCP servers of
   `mcp_config.json` (names, command or url; variable names only), plugins marked as not verified for this agent.
4. Settings tab (small). `settings.json` values, telemetry, the workspace's hook trust, `.aiexclude` present, each with Open.
5. Account tab (small). Credential sources: the two login files by existence, `GEMINI_API_KEY`, `GOOGLE_API_KEY`, `GOOGLE_CLOUD_PROJECT`
   by name; the plan name.
6. Generic ACP (small): attention notifications from chat status for every ACP agent; the security warning on the permission card.

Not built, and why: subagent threads (no parent id on the wire), quota numbers over ACP (only `/usage` text; Check usage asks the CLI instead, see Built 7), a status line and plugin install
(Antigravity CLI only), editing Antigravity's files from forms (Open in the editor first; forms later if wanted), and the tool filter.

## Built

Defaults taken: every open question's default below. Status by slice:

1. Built. `AcpContract.ChildRegister` and `ChildWithdraw` (wire version 6), `AcpChildProfile`, `AcpChildren` (profiles by plugin id, matched at
   the time of use by registry id or by the `agentInfo.name` kept in `AcpAgentEntry.AgentName`), `AcpSessionSetup.Decorate` (the text at the
   profile's path on new, load and resume, only when the agent advertises it and lacks the standard `systemPrompt`), the plan in
   `AcpSignInInfo.Plan`, and the profile's folders asking first in `AcpClientMethods`. Check: `--acp` (`AcpChildrenChecks`).
2. Built. `childAsk` (an event channel: query id, child id, agent id, workspace id and root, the agent's folder, the values of the named
   launch variables, the entry's own before the host's) and `childAnswer`; the pane's `child` read waits 5 seconds, then says the child did
   not answer. `AcpAgentList.Children` names the child of each agent and `childrenChanged` tells the UI to read the list again, so a tab asks
   the host only for an agent with a child. The Context tab (`AcpContextTab`) draws the files with `AgentContextList`, the offer to create a
   missing file (`childCreate`: only a path the child offers now, inside the agent's folder, created empty, then opened) and the child's notes.
   The child exposes the files it listed to the editor (`ExternalFiles`, by workspace id and root).
3. Built. `AcpChildAnswer.Items` (`AcpChildItem`: kind skill, hook, mcp or plugin, name, path, scope, detail lines and a mark: `off`,
   `needs trust`, `not loaded`, `not confirmed`). The Capabilities tab draws one band per kind in the shared layout (`AgentCapabilities`), the agent's own MCP
   servers in the same band as those the user added in tereditor. Its rows are read-only, each opening its file; the item files are exposed to the editor too.
4. Built. `AcpChildAnswer.Values` (`AcpChildValue`: tab, label, value, the file, whether it may open, a note). The Settings tab (`AcpSettingsTab`) lists
   them after the agent's mode, command and folder in the shared `AgentSettingsList`, the file as a link (or plain text when it must not open).
5. Built. `AcpChildProfile.CredentialVariables` and `AcpChildAsk.SetVariables` (names of those set and not empty, never values); the
   Account tab (`AcpAccountTab`) draws the child's values as `Account.Row`s below the sign-in list. Login files show as text and are never exposed to the editor.
6. Built. Away notifications for every ACP agent from chat activity (`AcpAttention`, the workbench now holds and reveals plugin document
   tabs), and `AcpChildProfile.OptionWarningKey`: the warning on a permission option reaches the card as `ChatPermissionOption.Warning`.
   Checks: `--acp`, `--terminal-signals`, `--claude-chat-ui`.
7. Built. Check usage: `AcpChildProfile.UsageArgs` and `UsageFirstArg`, `AcpContract.ChildUsage`, `AcpChildAsk.UsageOutput`,
   `AcpChildAnswer.Usage` and `AcpChildInfo.CanCheckUsage`, `UsageUnavailable` and `Usage` (`AcpChatHost.Usage.cs`). The Account tab draws the
   quotas with `Account.UsageWindow` (a value as an `Account.Row`, a group as a heading), the reading's age with `Account.Reading`, the text fallback and the
   problem, and the button ("Checking…" while it runs, off the UI thread). The answer to `/usage` in a chat is not read: it is chat text only.
8. Built. Terminal tabs: `AcpChildProfile.Terminal`, `AcpAgentList.Terminals` and `ChildPlugins` (wire version 9), used by Antigravity. Checks: `--antigravity`, `--acp`.

## Open questions

Each has the default taken when nobody answers.

1. Share the user's `~/.gemini` or give tereditor's Antigravity its own `GEMINI_HOME`? Default: share, as the Claude Code plugin shares
   `~/.claude`. Skills, hooks and logins then work in both places.
2. ACP draws a child's data, or a child gets its own chip? Default: ACP draws, so every child looks the same and needs no UI half for its pane.
3. List Antigravity plugins although the ACP server may not load them? Default: list them, marked "Not confirmed for this agent".
4. Forms for adding skills, rules, hooks and MCP servers? Default: not now. Open the file in the editor; a missing `AGENTS.md` gets a Create action.
5. Child on by default? Default: yes. It does nothing until ACP is on and an Antigravity agent is installed.
6. Telemetry: show its setting only; tereditor never changes it.
