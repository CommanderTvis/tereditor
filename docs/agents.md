# Agents

Claude Code, Codex, omp and Google Antigravity run in workspace terminals. tereditor adds a pane for each agent, tools they can use, and
the environment their shells start with. [Plugins](plugins.md) lists the plugins behind this.

## Panes

Claude Code and Codex get their own side panes. For Claude Code the pane has four tabs.

- Context lists everything a new session starts with, from instruction files and memory to tools, MCP instructions and
  skills, with the token cost of each item.
- Settings edits user, project or local settings with suggested values. Every change is shown as a diff to review before
  anything is written.
- Capabilities lists what is configured. Plugin and marketplace commands show the exact command first. The menu of an
  MCP server signs in to it, reconnects it or turns it off.
- Account shows your usage windows and the CLI version. When Air Gateway launches Claude Code, it shows that
  source's account instead.

In a Claude Code chat, type `/mcp` to see your MCP servers with the same buttons. "Sign in…" opens the sign-in page in your
browser, and Claude Code keeps the sign-in. The browser must run on the same computer as tereditor's host, except for
claude.ai connectors. A Claude Code that already runs in a terminal sees the new sign-in after its own `/mcp` reconnect or
a restart.

Claude Code's code mode is experimental and off by default. Turn it on in Settings › Claude Code, or right-click the
Claude Code start button and choose "In code mode (experimental)" to start one session in it. In code mode Claude writes
and runs JavaScript that calls its tools. A session keeps the mode it started in, and Claude Code can resume a code mode
session only with code mode on. tereditor remembers the mode of each session and uses it again when you resume it, continue
the last session or reopen a terminal or chat after a restart, even if you changed the setting since. If your launch
command, your environment or `~/.claude/settings.json` already sets `CLAUDE_CODE_EXPERIMENTAL_CODE_MODE`, tereditor leaves
it alone and the switch shows that value. The "Resume a session" picker cannot know the mode before you choose, so it uses
the setting; if that is wrong, Claude Code tells you and you can start it again from the menu.

<img src="screenshots/claude-code-context.png" alt="The Claude Code pane's Context tab with instruction files, system prompt, tools and skills, each with its token count" width="360">
<img src="screenshots/claude-code-account.png" alt="The Claude Code pane's Account tab with session and weekly usage bars and the CLI version" width="360">

<img src="screenshots/claude-code-settings.png" alt="Editing permissions.defaultMode in the Claude Code pane, with the allowed values as choices and a Review the change button" width="520">

The Codex pane shows its instructions and settings, shares editor context through `/ide`, and shows its status.

When Claude Code or Codex is not signed in, press **Sign in** on the pane's Account tab. The program opens its own page
in your browser. You can also copy the link. Paste the page's code into the tab if Claude Code asks for one. On a remote
host, Codex shows a one-time code that you enter on its page. tereditor stores no credentials.

## Worktrees

You can create a worktree yourself. Start work offers a new worktree on its own branch from a base you pick, or the
project folder itself. Agents can create them too.

- Agents work in the workspace you prepared. When a task needs isolation or parallel work, they create another one and
  give it a description that becomes its label in Projects.
- In a project with submodules the new workspace gets them from the copies on your computer. The agent is told which ones
  are not checked out.
- An agent's terminal stays where it is. The first title an agent sets also names an unnamed generated workspace and
  its branch.
- Agents tell tereditor about long-running programs they start, such as dev servers and watchers. tereditor stops those
  programs when their terminal closes or it quits, and quitting tells you how many it will stop. Nothing else is
  stopped. If a build or server in a terminal dies, the Processes pane shows whether the memory guard ended it. The
  Processes plugin provides the pane and the guard; turn it off in Settings › Plugins to turn all of it off.
- Given several unrelated tasks, an agent can use a separate workspace and subagent for each.
- When the work is preserved, agents remove the workspaces they created. They never remove a workspace with unsaved
  changes, the Default workspace or someone else's workspace. The branch is kept.
- Language servers can start in the background for a new workspace.

<img src="screenshots/start-work.png" alt="The Start work dialog with New worktree selected, a project picker, a base branch of origin/main, a workspace name, the Claude Code command and a box for what to work on" width="520">

New workspaces can start with git-ignored paths such as `node_modules` cloned from the Default workspace. List them in
`.tereditor/workspace.toml` at the project root:

```toml
version = 1

[clone]
include = ["node_modules", "**/obj"]
```

`*` and `?` match inside one folder name, and `**` matches across folders. A name without `/` matches at any depth. An `exclude`
list next to `include` wins over it. Changes affect new workspaces only.

## Turn off instruction sections

tereditor adds instruction sections to each agent session. To turn one off for a project, use the agent's Context tab. tereditor
saves the choice in `.tereditor/instructions.toml` in the project's main checkout. Commit the file to share it with your team.
It holds `version = 1` and a list of section ids, for example `disabled = ["core.workspaces"]`. Sections not listed stay on.
If the file has an error, tereditor reports it and does not change it. Running sessions keep the text they started with.

## Processes

The Processes pane (Ctrl/Cmd+Alt+Shift+P) lists language servers, AI agents and the processes they started as a tree,
with CPU and memory for each row. Select a row and choose Stop selected, or choose Stop group. The project's processes
show by default; turn on All projects to see every project's. CPU is the percentage of one core, so a program that uses
several cores can show more than 100%. Memory is what Activity Monitor shows on macOS and the working set elsewhere.

The memory guard protects your machine from runaway programs in terminals. It is off until you turn it on in Settings > Processes. Each terminal can have its own limit: select it in the Processes pane and choose Memory limit for this terminal…. macOS has no out-of-memory killer, and a
compiler or test run can take the whole machine down. The guard watches each terminal's programs.
From 80% of the terminal's memory limit it warns. Over the limit it asks the biggest program to stop, and ends it if it
does not. Compilers and other build tools (dotnet, csc, cargo, gradle and more) are only warned about unless they run
away, and you can add programs to Protected processes. It acts on the whole system only when memory is nearly gone. It never ends the shell, and it ends an agent only when the agent alone is over the limit. Every step shows
in a banner above the terminal and in the Processes pane, so you can tell the guard stopped a program and not a crash.
Turn the guard off, or change its limits, in Settings › Processes. Turning off the Processes plugin in Settings › Plugins turns the guard off too.

## Environments

A new worktree starts without what the main checkout had set up. The environment plugins apply it to every shell, so
terminals and the agents inside them are ready.

- mise applies the tool versions and variables from your mise configuration.
- direnv applies the `.envrc` environment. In a new worktree it allows the file itself, but only when the `.envrc` is
  the same as the Default workspace's and already allowed there.
- Python applies pyenv versions, an in-project `.venv`, `venv` or `env`, a conda prefix, and poetry or pipenv
  environments kept elsewhere. A `.venv` copied from another checkout is not activated, because it still points there.
- JavaScript puts the workspace's `node_modules/.bin` on PATH.
- JVM points `JAVA_HOME` at the JDK that `.sdkmanrc` or `.java-version` chooses.

Chips under each terminal show which environments applied, in the order they ran, such as `mise`, `direnv`, `venv`,
`node_modules` or `JDK 21`. A chip's tooltip lists the variables it set. A configuration that cannot apply shows up as a
chip too, for example `mise missing`, `direnv blocked` or `venv copied`.

## Code intelligence

Agents can use the same language servers you do.

- They find definitions, references, implementations, symbols and callers.
- They read errors for the files they edited, or for the whole workspace.
- They apply quick fixes and refactorings, rename a symbol everywhere, move a file and fix its imports, and format files. Each change is previewed first and only touches files inside the workspace.
- They can see which servers run and start them.
- Java and Kotlin use IntelliJ's analysis, and other languages use their own servers. See [Plugins](plugins.md).

Optional semantic search runs through [JetBrains Air Context](https://www.jetbrains.com/air/context/).

- It is off until you enable it per workspace.
- Indexing sends source to JetBrains.

## Agent teams

Claude Code can run a team: a lead session that starts teammates. Turn it on in Settings › Claude Code › Agent teams, or
right-click the Claude Code button and choose With agent teams for one run.

Teams run only in terminals. Claude Code does not start teammates in a chat, so With agent teams opens a terminal even when
Claude Code is set to Chat. A chat can open a team lead's past conversation: each teammate message is a row that names the
teammate, for example "@scout is idle" with its report.

- Teammates in the lead terminal keeps every teammate inside the lead, as Claude Code does by default.
- Teammates as terminals gives each teammate a terminal of its own. It shows beside the lead, in the same pane as a
  visualization. Choose a teammate from the list at the top; each one shows whether it is running, waiting for input or done.
  Open as Tab moves a teammate to a tab of its own.

tereditor does not change your Claude settings. If you already turned agent teams on yourself, Settings says so and keeps
your value. Teammates as terminals needs macOS or Linux and `curl`; on Windows teammates stay in the lead terminal. Your own
tmux keeps working.

## Visualize

An agent can show things in one pane beside its terminal or chat: a Mermaid diagram, a comparison of options, forms, cards,
tables and choices. It updates them as the discussion develops, and your answers go back to it. With several things, the pane is one
column you scroll, and what changed last comes into view. The agent can also remove its diagram, and it stays gone after a
restart until the agent draws again.
You can close the pane yourself with its close button; it stays closed, and the button in the strip opens it again.

<img src="screenshots/visualize.png" alt="Claude Code answering in a terminal while the companion pane beside it shows the diagram it drew of tereditor's layers" width="720">

See [Forms and cards from agents](agent-ui.md) for how your answers reach the agent.

## omp

[omp](https://omp.sh) has very early support.

- It starts in a workspace terminal with tereditor's tools, and a pane lists its context files with token
  estimates.
- With tereditor's tools on, omp starts with a separate `tereditor` profile that has its own sign-in, settings and sessions, apart from your
  default profile.
- Settings › omp can import your existing sign-in.

## ACP agents (Early support)

Any agent that speaks the [Agent Client Protocol](https://agentclientprotocol.com) can be used in the chat view. The plugin is off by default
(Settings › Plugins › ACP, marked Early support) and is not available in a browser tab.

- Settings › ACP is one list. Installed agents (registry installs and custom ones) are pinned at the top, with Update, Configure (links, license,
  status, executable, arguments, environment, working directory, reinstall) and Remove, and the registry agents not yet installed follow with Install.
  You cannot remove an agent that a plugin uses, such as Freehand's. Turn the plugin off first.
  Search filters both groups. A red mark means the program is missing or its last start failed. Add custom agent opens a popup. Each agent shows its
  icon from the registry (the generic ACP mark until it arrives, and for agents you add yourself).
- Agents from the registry are third-party programs that run on this machine with your user's access, and even registry binaries need to be trusted.
  A checksum shows the file is the one the registry lists. It does not show the agent is safe. Installing first shows where the code comes from,
  its version, the exact command and what is verified (SHA-256 verified, no checksum from the registry, version pinned, or not pinned), and needs
  your confirmation for each agent and each version. A binary is checked against the registry's checksum when it has one, and refused on a
  mismatch. The registry has no signatures. Claude and Pi adapters are tagged Not recommended because tereditor supports those agents directly.
  You can still install them.
- Switch on "Start this agent when the New ACP chat button is clicked" in an agent's pane to make it the default. A click on the ACP button in the workspace's tab strip starts it at once. Right-click the button to list
  every agent, with the default marked, and start any of them. With no default the click asks (or starts the only agent).
- In the Agent pane, each ACP agent has its own chip with its name and icon, next to Claude Code, Pi and omp. Its tabs show that agent's details,
  and its Settings tab links to Settings › ACP. The gear after the chips opens Settings, Plugins. With the plugin on and no agent yet, the pane offers "Add an ACP agent", which opens Settings › ACP. A focused ACP chat selects its agent's chip.
  An agent with "Offer this agent in the New ACP chat button and the Agent pane" switched off has no chip.
- Start a chat with the ACP button in the workspace's tab strip. It runs in the workspace folder; it can read and write
  files and run commands there, and every permission it asks for is shown to you.
- Each agent handles its own sign-in, and tereditor never asks for credentials. An agent's pane lists "Signs in with": the sources it can use, in the order
  the agent checks them. It shows the names of variables that are set (never their values), a stored login file that exists, and your GitHub CLI account
  for GitHub Copilot. Hover a line to see why. The list says what is available. The agent does not tell tereditor which one it used.
- tereditor does not look into the OS keychain, because that can ask you for permission. Once the agent has started, the list says "A stored login, if you ran
  `copilot login`".
- If the agent offers a sign-in in the terminal, press "Run in terminal". It opens a terminal tab with the command shown in the tooltip. Sign in there, then
  press "Check again". A chat that fails because the agent needs a sign-in shows the same list and button.
- Some remote MCP servers need you to sign in. On the agent's Capabilities tab, such a server says "Needs sign-in". Open its "…" menu and choose "Sign in…". Your browser opens,
  and tereditor waits for you to finish there. A chat that fails for this reason names the server and has a "Sign in…" button. After you sign in, the chat continues.
  "Sign out" in the same menu deletes the sign-in from this computer.
- tereditor keeps the sign-in in a private folder on this computer, next to your model provider keys. It gives the agent the access token when a chat starts.
  If the token ends during a long chat, press "Try again" on the message. If you set your own Authorization header, tereditor uses that and offers no sign-in.

## Google Antigravity (Early support)

[Antigravity](https://antigravity.google) runs as a chat or in a terminal. Turn on the ACP plugin first (Settings › Plugins › ACP).

- It opens as a chat by default. The chat uses the Google Antigravity agent you install in Settings › ACP.
- To use Antigravity's own interface, choose Terminal under Presentation in Settings › Google Antigravity. Every start then runs `agy` in a
  terminal tab in the workspace folder. Tabs that are already open stay as they are.
- tereditor does not download `agy`. If it is missing, the settings page links to the install page. You can also enter the path of the program.
- In a terminal it gets tereditor's tools, instructions and your editor selection. They come from a small folder in tereditor's own data, so your
  `~/.gemini` files and your project do not change. Antigravity may ask you to trust that folder. This needs `agy` 1.6.0 or later, and it does not work on Windows yet.
- The tab shows when Antigravity works, waits for you or is done. A tab that comes back after a restart opens its own conversation again.
- Right-click the start button to continue the last session or pick an earlier one. The list has the conversations that ran in tereditor's terminals.
- You can choose a model, a reasoning effort and a mode (accept-edits, auto or plan) for new terminals. tereditor never skips permission questions for you.
- The Agent pane works the same for the chat and the terminal, with Check usage on the Account tab.

## Freehand (Early support)

[Freehand](https://github.com/microsoft/FreeHand) runs in a terminal or as an ACP chat. Turn on the ACP plugin first, then Freehand
(Settings › Plugins). It runs on macOS and Linux, not on Windows.

- Freehand runs every command without asking. It has no sandbox and no approval prompt.
- tereditor gives Freehand its own home folder in tereditor's data. Sign in once there: start Freehand and type `/login`. tereditor
  does not use or change your own `~/.freehand`.
- A project's `AGENTS.md` and skills load only in a folder you trust. Freehand asks for that only in a terminal, so start it
  there once before you use the chat.
- Use the `freehand` you installed, or press Download in Settings › Freehand to get the pinned copy.

## Pi

[Pi](https://github.com/earendil-works/pi) has early support. It opens as a chat tab by default.

- Start Pi from the agent launcher. the chat runs your installed Pi in the workspace folder.
- To use Pi's own interface instead, choose Terminal under Presentation in Settings › Pi. Every start then opens a terminal tab with
  the same Pi, model source and tereditor tools. Tabs that are already open stay as they are. Where Pi runs inside the browser tab,
  there is no terminal for it, so Pi always opens as a chat there.
- The chat shows replies, thinking, tool calls with their output, and the model and thinking level, which you can change.
  Earlier Pi sessions of the directory are listed and can be resumed.
- The Pi pane (side tool) lists what a Pi session here loads: instruction files, extensions, skills, prompt templates and MCP servers, each marked USER or PROJECT. It shows the project trust state and the open chat's commands. On the Capabilities tab, "+" adds a package with `pi install`, and a package's menu removes it with `pi remove`. Change trust with `/trust` in Pi; the pane does not change it.
- Pi asks no permission for its tools, so there is nothing to approve. Rewind, fork and extension dialogs are not available yet.
- It is not available in a browser tab.

## Model providers

Settings › Plugins › Model providers is the one place for provider keys. Add a key for a listed provider, or add one that is not listed.
Then choose it as the model source on an agent's settings page. Claude Code, Codex, Pi, omp and Freehand start with that provider, and the key is never on a command line. Keys are never shown again after they are saved,
and a Claude subscription sign-in is not offered: Anthropic takes an API key from the Claude Console.
Claude Code is offered only providers that work with Anthropic's API format. Your own arguments and variables in the Claude Code command keep working. If the command has its own `--settings` option, the launch stops with a message: remove it or clear the source.

The OpenAI plugin adds an OpenAI row there: paste an API key, or press Sign in to run `codex login` in a terminal. Choose a
Model source on the Codex page to start Codex through a provider; The key never appears in the launch command.

The Amazon Bedrock and Google Vertex AI plugins add their rows to the provider list there. Fill in the region (and the project for Vertex), then choose the platform as the
Model source on the Claude Code page. Claude Code then runs on that platform with your own credentials (an AWS profile, or `gcloud auth application-default login`).
tereditor stores no secret for them. Other agents are not offered these platforms yet, and Claude Code does not run on them in a Windows shell yet.

## Air Gateway

[JetBrains Air Gateway](https://www.jetbrains.com/air/gateway/) can serve Claude Code, Codex and Pi instead of
their own accounts.

- Turn on the Air Gateway plugin, then choose JetBrains (Air Gateway) as the Model source on the page of each agent
  that should use it. Other agents are not offered it. It applies to terminals and chats you start afterwards.
- The JetBrains (Air Gateway) provider in Settings › Plugins › Model providers shows Central's sign-in, credits and access sources.
- tereditor starts each agent through your own Central CLI and does not change the agents' own configuration.
- An agent with a custom command in its settings keeps that command and does not run through Air Gateway.
- Switching the AI access source affects every app that uses Central on your computer.
