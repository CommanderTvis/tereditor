---
id: module-plugin-freehand
type: module-design
status: active
title: Freehand (Early support), an ACP child with a launcher
parent: module-plugin-acp-children
depends-on: [module-plugin-acp]
tags: [plugins, agents]
---

# Freehand (Early support)

A builtin plugin for Freehand (https://github.com/microsoft/FreeHand, MIT; PyPI `freehand-ai`, command `freehand`; macOS and Linux only). It is
a child of the ACP plugin ([Children.SPEC.md](../Tereditor.Plugins.Acp/Children.SPEC.md)): the chat is ACP's chat over `freehand acp`, and the
agent's pane is ACP's chip for the Freehand agent, drawn from what this plugin answers. Unlike Antigravity it has a UI half too, for the terminal
launcher and Settings › Freehand. The manifest says `Support = early`, `EnabledByDefault = false` (it adds a launcher, and Freehand runs commands
without asking), `Headless = No`, `UnavailableOn = [pureWeb]`, `ManagedDownload = true`, `DependsOn = [acp at ACP's wire version]` and
`agentRouting` OpenAI Responses, Anthropic Messages and OpenAI Chat, each with an API key, injected on the command line.

Facts come from the source of `freehand-ai` 0.1.5 (the PyPI sdist and wheel, SHA-256 of the wheel below), read on 2026-12-14. The repository's
`docs/` (acp.md, usage.md, config.md, security.md) could not be read: github.com and codeload.github.com answered 403 through the network proxy,
and the sdist ships no `docs/`. Everything below is the code's behavior; where a fact was observed by running the real package, it says so.

## What Freehand does (0.1.5)

- One tool, bash, and no sandbox and no approval prompt: every command runs without asking. `freehand acp` serves ACP v1 (`acp.py`):
  `initialize` answers `agentInfo.name: "freehand"`, `loadSession: true`, `mcpCapabilities.http: true` and no `authMethods`; it reads no
  `systemPrompt` and no `_meta`. `freehand -c` continues the newest session of the folder, `--resume <id>` a given one.
- Home: `$FREEHAND_HOME`, default `~/.freehand` (`runtime/auth.py`). It holds `config.json` (settings, MCP servers, hooks, project trust),
  `auth.json` (the ChatGPT sign-in and saved API keys, mode 600), `sessions/<id>/` (each with its own `prompt.md`, the system prompt, loaded
  once when the session starts), `skills/` and `AGENTS.md` (the user's instructions).
- Instructions: the first message of a session carries `<home>/AGENTS.md`, then `AGENTS.md` (or `CLAUDE.md`) of each folder from the repository
  root down, each cut at 40,000 characters, the skills and the MCP server names (`session.context_block`). Project files and skills load only in a
  folder the user trusts (`projects` in config.json, asked by the terminal interface; an ACP session never asks, so an untrusted folder gets none).
- MCP servers: only from `config.json` `mcp_servers` (`{command, args, env}` or `{url, headers}`; `${NAME}` in `env` and `headers` comes from the
  environment). The model reaches them from bash with `freehand mcp tools|call`. Over ACP, `session/new` may add servers, but a name that a global
  server also has is refused (`acp_mcp.validate`; the whole `session/new` answers -32602, observed).
- Hooks (`hooks.py`): `on_session_start`, `pre_bash`, `post_bash`, `post_turn` from config.json. `on_session_start` runs after the session's
  folder exists and before its `prompt.md` is loaded (`control.py` and `ui.py`: `hooks.attach`, then `agent.start()`), for the terminal and the
  ACP server alike; `freehand -p` runs no hooks.
- Provider: global flags `--provider openai-responses|anthropic|openai-chat|copilot`, `--api-base`, `--api-key-env`, `--model`, `--effort`, before
  the command, for the terminal and `acp`. A key is read from the variable `--api-key-env` names, else from `auth.json`. Bash gets the whole
  environment unless `shell_environment_policy` filters it (`runtime/shellenv.py`).
- `freehand status` prints the sign-ins and key names without any secret (it prints the ChatGPT account's e-mail address). Windows: `cli.main`
  refuses to start and points to WSL.

## tereditor's Freehand folder

Everything lives in `<state>/freehand` (`FreehandLaunch.Folder`; state is `TEREDITOR_STATE_DIR`, else `~/.tereditor`). The user's own
`~/.freehand` is never read or written, and nothing is written into a project.

- `home/` is the `FREEHAND_HOME` of every launch: Freehand's own sign-in, settings, sessions and skills for tereditor. Default taken (open
  question 1): an owned home, because terminal sessions get MCP servers and extra instructions only from files in the home, and writing those into
  `~/.freehand` would also change Freehand outside tereditor (and a `tereditor` server there would break every chat, above). The cost: the user
  signs in once more there (start the Freehand launcher and type `/login`, or run `<program> login`), and their own `~/.freehand` AGENTS.md, skills and hooks do not load.
- `home/config.json`: only three keys are tereditor's (`FreehandHome.MergeConfig`), set under Freehand's own lock file `config.lock` and written
  through a file beside it only when they changed: `mcp_servers.tereditor` (the tereditor executable's `--acp-mcp-bridge` mode with
  `env: {TEREDITOR_ACP_MCP_URL: "${THINKRAIL_MCP_URL}"}`), one entry of `hooks.on_session_start` (tereditor's hook, after any of the user's) and
  `FREEHAND_PROVIDER_KEY*` in `shell_environment_policy.exclude`. Every other key is Freehand's. A file that is not a JSON object is left alone,
  and the log says why.
- `bin/freehand`, the program every launch runs (`FreehandHome.ProgramScript`): it exports `FREEHAND_HOME`, names `instructions.md` in
  `TEREDITOR_FREEHAND_INSTRUCTIONS_FILE` (unless the instruction text is already set), stops with `FREEHAND_TEREDITOR_BLOCKED`'s reason when it is
  set, runs the Model source's key helper when `FREEHAND_KEY_HELPER` is set (the key goes into the variable `FREEHAND_KEY_VARIABLE` names, which must
  be `FREEHAND_PROVIDER_KEY_` and capitals, digits or underscores; the helper's variables are unset), and runs the Freehand in use (or prints why there is none and exits 1). It never holds a key.
- `bin/session-start`, the `on_session_start` hook (`FreehandHome.HookScript`): it reads the session id from the event, and replaces everything
  after the line `<!-- tereditor instructions -->` in that session's `prompt.md` with `TEREDITOR_FREEHAND_INSTRUCTIONS`, else the file in
  `TEREDITOR_FREEHAND_INSTRUCTIONS_FILE`. A session id that is not a plain name, a missing file or no text changes nothing. A resumed session
  gets the current text.
- `instructions.md`: the text a terminal gets: a header, the tool list and the sections for agent id `freehand`, without a workspace (a launcher
  line does not know it). A chat gets the workspace's own text from ACP (below).

The host writes all of it at activation, on every `status` read, after a settings change and when the Model source changes (it compares the
in-memory launch contributions every 5 seconds, since no event says so). All of it runs off every UI thread.

## tereditor's tools and instructions

- Terminal: the terminal has `THINKRAIL_MCP_URL` already, so the home's `tereditor` server reaches the same per-terminal address Claude Code and Pi
  terminals get (hidden tools of disabled plugins included). The hook adds `instructions.md` to the system prompt.
- Chat: the child profile names two launch variables (`AcpChildProfile.McpVariable = THINKRAIL_MCP_URL` and `InstructionsVariable =
  TEREDITOR_FREEHAND_INSTRUCTIONS`). ACP sets them on the agent's process to the chat's MCP address and the workspace's instruction text, and leaves
  its own `tereditor` entry out of `mcpServers`, which Freehand would refuse beside the home's server of that name. The user's ACP MCP servers are
  passed as for every agent. The agent's support then reads `both`.
- Observed with the real 0.1.5 (scratch home written by this plugin's code, a fake OpenAI Chat endpoint, the real `Tereditor.UI --acp-mcp-bridge`
  against a POST-only JSON MCP route): `freehand mcp tools tereditor` and `mcp call` work through the bridge; over ACP the first request's system
  prompt ends with the instruction text once, the first message lists `tereditor`, a key from the helper authorizes the request and is not in its
  body, and a bash command the model runs sees `THINKRAIL_MCP_URL` and `FREEHAND_HOME` but not the key variable. A session started under
  provider A and loaded again with provider B's source keeps A's address (Freehand keeps a session's provider settings) and sends no key, not B's. The terminal interface was
  not run (it needs a TTY); it takes the same `hooks.attach` path in `ui.py`.

## Launcher and chat

- Launcher "Freehand" (terminal): `[Model source variables] <state>/freehand/bin/freehand [Model source flags] [--model m] [--resume id]`
  (`FreehandLaunch.Line`), the model from the launcher, else Settings › Freehand. Unavailable with the reason on Windows, while the host has not
  answered ("Freehand is still being checked."), and when no Freehand is found; a blocked Model source prints its reason.
- Chat: the host keeps an ACP agent `freehand` (custom, "Freehand") whose command is the program and whose arguments are the Model source's flags,
  the model and `acp` (`FreehandHost.SyncAgentAsync`). What the user set on it (on or off, mode, folder, their own variables) stays; only the
  program, the arguments and tereditor's variables (`FREEHAND_KEY_HELPER`, `FREEHAND_KEY_PROVIDER`, `FREEHAND_TEREDITOR_BLOCKED`) change, and only
  when they differ. An OpenAI Chat source with no model stops the chat's start with a reason (Freehand's ACP server would not ask). The profile
  matches only this agent (`AgentIds`, no `AgentNames`): a custom ACP agent the user made for `freehand acp` runs in Freehand's own home, which has
  no `tereditor` server, so it stays a plain ACP agent. Turning the plugin off withdraws the profile; the ACP agent stays (deleting it at
  every stop would also delete it at shutdown). While the plugin is on the user cannot remove the agent; with it off they can.
  The app asks for the status when the plugin starts, which writes the agent again.

## Where Freehand comes from

`FreehandSettings.Source`: `system` (default; the `freehand` on PATH or the command typed, used as it is) or `managed`.

- Managed: the pinned 0.1.5, downloaded only when the user presses Download on Settings › Freehand (`FreehandContract.Install`); a start never
  downloads. uv comes from Runtimes for tooling (`ResolveRuntimeAsync(Uv)`: the user's pin, the downloaded copy, or PATH, with the usual consent).
  The host runs `uv tool install --no-config --managed-python --python 3.12 --exclude-newer 2026-12-10T00:00:00Z --index-url https://pypi.org/simple
  "freehand-ai @ <wheel URL>#sha256=11a1023f73d8fad74734b9d394146d7d37f535961f4dca448632d537637ca06a"` with `UV_TOOL_DIR`, `UV_TOOL_BIN_DIR`,
  `UV_PYTHON_INSTALL_DIR` and `UV_PYTHON_BIN_DIR` inside `<state>/freehand/managed/0.1.5` and `UV_NO_CONFIG`, so uv checks the wheel against the
  SHA-256, and the Python and every file stay in that folder. Freehand does not pin its dependencies; `--exclude-newer` resolves them as of the
  release's upload day. The copy counts once `freehand --version` reported 0.1.5 and the marker is written; a failure or Cancel deletes the folder,
  Remove deletes all of `managed`, and so does turning the plugin off (the home stays). The process is reported to Runtimes. Observed: this exact
  command and environment with uv 0.11.32 downloaded CPython 3.12.13 into the folder and gave a working `freehand 0.1.5` in about 3 seconds; the
  host code that runs it (`FreehandManaged`) was not run against real uv. It takes only uv's program from Runtimes, never its `Args` (`tool run`,
  the way Runtimes runs tools): with them the command was `uv tool run tool install …` and failed with "Package `tool` does not provide any
  executables". A fake uv in the `freehand` check pins the command line. A failure says what failed and what to do.
- No Bun or npm path exists: the package has only a Python entry point, and the npm package named `freehand` is an unrelated library.

## Settings › Freehand

The Model source control first (`UiSlots.ModelSourceView`), then the source cards and the download (the shared `AgentSettingsPage` with "Looking
for uv…" as its first line), then the model. The page says, in plain words, that Freehand runs every command without asking and has no sandbox
or approval prompt, and on Windows that Freehand does not run there.

## Model source

Model providers contributes to launcher `freehand` in both halves (`ProviderLaunch.ForFreehand`, Providers SPEC): `--provider` (OpenAI Responses
preferred, then Anthropic Messages, then OpenAI Chat), `--api-base`, `--api-key-env FREEHAND_PROVIDER_KEY_<PROVIDER ID>`, and for OpenAI Chat a
`--model` (the source's, else the provider's first); for a provider that needs a key, the variables `FREEHAND_KEY_HELPER` (the `provider-key`
helper's path), `FREEHAND_KEY_PROVIDER` (the provider id) and `FREEHAND_KEY_VARIABLE` (the variable to fill). The key is only in Freehand's
process environment, read by the program from the helper at start. The home's `shell_environment_policy` keeps it out of the environment of the
agent's commands; Freehand has no sandbox, so a command could still read it from the Freehand process itself. This is the one agent whose key reaches a process
environment: Freehand reads a key only from a variable or its own `auth.json`, and tereditor never writes a key into a file.

## Agent pane (ACP's chip for the Freehand agent)

- Context: tereditor's instructions (`instructions.md`, with how a chat and a terminal get them), the home's `AGENTS.md`, then each project
  `AGENTS.md` or `CLAUDE.md` from the repository root down, marked when the folder is not trusted; a folder with neither is offered an empty
  `AGENTS.md`.
- Capabilities, in ACP's pane and the shared layout: skills (`<home>/skills`, and in a trusted folder `.agents/skills` and
  `.freehand/skills` of the repository root and the folder), the home's MCP servers (program or scheme, host and port, and variable or header
  names only; `tereditor` named as tereditor's) and hooks (event and program only).
- Settings: the home, provider, model, reasoning effort, the API address's host, the project's trust and "Commands: Run without asking", each with
  its file, read-only.
- Account: from `freehand status` run in the home with a 10 second limit: ChatGPT signed in or not, each API key name and whether it is in the
  environment or saved, GitHub Copilot when set up, and the model provider (the Model source's name, else the provider of new sessions). The e-mail
  address and every other word of the output are dropped; `auth.json` is never opened.
- Notes (`FreehandFiles.Gaps`): files go in the first message, not the system prompt; one tool, so the agent decides when to use tereditor's tools;
  nothing can be turned on or off from the pane; settings are read-only; the sign-in lives in tereditor's home; no usage numbers.

## Gaps

- `freehand -p` (headless) runs no hooks, so it gets no instructions; tereditor does not launch it.
- A terminal's instructions are not per workspace (a launch line does not know it); a chat's are.
- ACP sessions never ask for project trust, so a project's `AGENTS.md` and skills reach a chat only after the folder was trusted in a terminal.
- No tab mark or revive for a terminal running Freehand, no resume list, no away notices for the terminal (ACP's chat has them).
- The user's `~/.freehand` sign-in, skills and AGENTS.md are not shared.
- Not run: Freehand's -32000 "session is running in another Freehand process" against ACP's sign-in card; the settings page and launcher have no
  headless check; the launcher drops a launcher's opening prompt and system prompt, and offers no Continue item.
- The pane shows a generic pen glyph, not Freehand's mark.
- macOS was not run (CI covers the build only).

## Checks

`--freehand` (`FreehandChecks`, gate case `freehand`): the manifest and profile; the terminal line and the ACP arguments, blocked sources; the Model
source's flags for OpenAI, Anthropic and an OpenAI Chat provider with its model, a missing helper, no key in any contribution; the home's config
merge (Freehand's keys and the user's hook kept, tereditor's server, hook and exclude, no second write, a file that is not JSON left alone); the
program and the hook run by `/bin/sh` over a fixture `freehand` (the home and the file variable, the helper's key in Freehand's variable only, a
failing helper, a blocked source, no Freehand, the hook's append, replace, file fallback and refusals); and ACP with the Freehand host in the real
plugin runtime: the status, the ACP agent and the user's choices on it, a chat whose launch variables hold the MCP address and the instructions with
no `tereditor` in `mcpServers` and support `both`, the pane's answer from a fixture `freehand status` with no e-mail address in the answer or the log,
nothing written into the project, and the profile withdrawn when the plugin is turned off. The shell parts do not run on Windows.
