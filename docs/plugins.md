# Plugins

Plugins add tools to the workbench and connect terminal agents to your project. Turn them on or off in Settings ›
Plugins without restarting the app, where they are grouped by the categories below.

## Builtin plugins

### Agents

| Plugin | Default | What it does |
| --- | --- | --- |
| Claude Code | Off | Runs Claude Code in the terminal with an IDE bridge, live status and a pane for its context, settings, capabilities and account. |
| Codex | Off | Runs OpenAI Codex in the terminal with live status and tereditor's MCP tools. |
| omp | Off | Very early support. Runs [omp](https://omp.sh) in the terminal with tereditor's MCP tools and shows its context files. |
| Processes | On | Shows language servers, agents and the programs they started as a tree with CPU and memory, and stops the long-running programs agents start when their terminal closes or tereditor quits. |
| Code Intelligence | On | The language features: Settings > Code Intelligence, the Language tool window, and hover, go to definition, usages and diagnostics in the editor, and hover, go to definition and usages in diffs. The language server plugins and Air Context need it, so switching it off turns them off too, and switching it on again brings back the ones that were on. Agents and headless tereditor keep their language tools. |
| Air Context | Off | Semantic code search through [JetBrains Air Context](https://www.jetbrains.com/air/context/). Indexing is cloud processing that you enable per project. |
| Air Gateway | Off | Adds JetBrains (Air Gateway) to Model providers. A Claude Code, Codex or Pi that chooses it as its Model source starts through [JetBrains Air Gateway](https://www.jetbrains.com/air/gateway/) with the Central CLI. |

### Environment

| Plugin | Default | What it does |
| --- | --- | --- |
| mise | On | Gives every terminal and agent the tools and variables of the workspace's mise configuration, including a new worktree's. |
| direnv | On | Gives every terminal and agent the environment of the workspace's `.envrc`, including a new worktree's. |
| Python | On | Activates the workspace's own `.venv` in every terminal and agent. |
| JavaScript | On | Puts the workspace's `node_modules/.bin` on PATH. |
| JVM | On | Points `JAVA_HOME` and PATH at the JDK that `.sdkmanrc` or `.java-version` chooses. |
| Environment chips | On | Shows the environments applied to a workspace's terminals as chips under each terminal. |

### Specs and documents

| Plugin | Default | What it does |
| --- | --- | --- |
| Visualize | On | Gives the terminal agent a live drawing surface for Mermaid diagrams and option comparisons. |
| Agent UI | On | Shows the forms, cards and choices an agent sends with A2UI 1.0, beside its tab. Your answers go back to the agent. See [Agent UI](agent-ui.md). |
| Specs | Off | Shows the project's specs in a Specs panel and gives agents tools to keep them up to date. |
| Blueprint | Off | Authors interactive Blueprint specs and reacts to their edits. |
| EPUB Reader | Off | Opens `.epub` books with a table of contents, scrolling and paginated modes, and search. |

### Version control and integrations

| Plugin | Default | What it does |
| --- | --- | --- |
| Git Graph | On | Shows the project's branch graph, with its commits and worktrees, as a side tool. With GitHub or Gitea on, each commit shows its checks status. |
| Gitea and Forgejo | On | Shows issues, pull requests, Actions, releases, milestones, labels and notifications of a Gitea or Forgejo server in the Forge pane. It works through the `tea` command-line tool, for servers you added with `tea login add`. |
| Tailscale | Off | Pairs clients on your tailnet. See [Pair over Tailscale](tailscale.md). |
| Discord | Off | Shows what you're working on as Discord Rich Presence. |

### Language servers

Each language has its own plugin, enabled by default, and terminal agents reach the servers through MCP.

| Language | Server |
| --- | --- |
| C and C++ | clangd |
| C# | Roslyn |
| CSS | VS Code CSS |
| Dart | Analysis Server |
| Go | gopls |
| Java | Eclipse JDT |
| Java and Kotlin | IntelliJ |
| JavaScript and TypeScript | TypeScript LS |
| Kotlin | Kotlin LS |
| PHP | Intelephense |
| PowerShell | PowerShell Editor Services |
| Python | Pyright |
| R | languageserver |
| Ruby | Ruby LS |
| Rust | rust-analyzer |
| Scala | Metals |
| Shell | Bash LS |
| Swift | SourceKit-LS |

tereditor downloads most language servers when you first need them. The IntelliJ server asks you to accept its terms. It is licensed by JetBrains: every build has a free 30-day trial, then it needs an IntelliJ IDEA Ultimate subscription. Dart and
Swift use the SDK you installed.

## Notes

- The agent plugins integrate external command-line tools, which must be installed on the machine running the
  workspace.
- Agent sessions run in terminals; the Claude Code plugin can also show a session as a chat tab.
- Switching a plugin off also switches off the plugins that require it. Switching it on again brings back exactly those that were on before. One you had turned off stays off, and one you switch yourself meanwhile keeps your choice.
- PDFs preview with built-in support and need no plugin.

[Agents](agents.md) explains how the agent plugins, omp's profile and Air Gateway work.

## Keyboard shortcuts from plugins

A plugin's actions appear under Plugins in Settings › Keymap. You can bind them like any other action. Your shortcuts
stay when you turn the plugin off, and they work again when you turn it on.
Examples: Open Processes (Ctrl/Cmd+Alt+Shift+P), the Claude Code and Codex configuration panes, and the GitHub and Air
Gateway settings pages.

## External plugins

External plugins are not supported yet. tereditor lists the ones it finds in Settings › Plugins, but it cannot turn them on.
