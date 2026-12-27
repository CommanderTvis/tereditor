# Plugins

Plugins add tools to the workbench and connect terminal agents to your project. Turn them on or off in Settings ›
Plugins without restarting the app, where they are grouped by the categories below.

## Builtin plugins

### Agents

| Plugin | Default | What it does |
| --- | --- | --- |
| Claude Code | Off | Runs Claude Code in the terminal with an IDE bridge, live status and a pane for its context, settings, capabilities and account. |
| Codex | Off | Runs OpenAI Codex in the terminal with live status and tereditor's MCP tools. |
| Google Antigravity | On | Early support. Runs Google's Antigravity as a chat or in a terminal with tereditor's MCP tools. It works only while the ACP plugin is on. See [Agents](agents.md#google-antigravity-early-support). |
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

### Documents

| Plugin | Default | What it does |
| --- | --- | --- |
| Visualize | On | Gives an agent one pane beside its tab for diagrams, option comparisons, forms, cards and choices. Your answers go back to the agent. See [Agents](agents.md#visualize) and [Forms and cards](agent-ui.md). |
| Blueprint | Off | Writes a plan with an agent in `BLUEPRINT.md`. It is Markdown you can read anywhere, with live controls in the app. The agent hears of your changes. |
| EPUB Reader | Off | Opens `.epub` books with a table of contents, scrolling and paginated modes, and search. |

### Version control and integrations

| Plugin | Default | What it does |
| --- | --- | --- |
| Git Graph | On | Shows the project's branch graph, with its commits and worktrees, as a side tool. With GitHub or Gitea on, each commit shows its checks status. |
| Gitea and Forgejo | On | Shows issues, pull requests, Actions, releases, milestones, labels and notifications of a Gitea or Forgejo server in the Forge pane. It works through the `tea` command-line tool, for servers you are signed in to. Add a server under Settings › Gitea and Forgejo, with your browser or an access token. When a server no longer accepts a login, press Sign in again in that login's row. |
| Tailscale | Off | Pairs clients on your tailnet. See [Pair over Tailscale](tailscale.md). |
| Discord | Off | Shows what you're working on as Discord Rich Presence. |

A project can have several git remotes on different servers, for example GitHub and a Forgejo backup. The Forge pane names the repository
it shows, and with several you choose one above the list. tereditor remembers the choice for each project. If one server cannot be read,
the pane says why and offers Retry, and the other keeps working. Publish, Push, Sync and Open PR use the remote that your branch tracks,
and the header shows its name.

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

## Your own plugins (Developer Mode)

Developer Mode runs plugins from folders on your computer, such as a plugin you are writing. It is off by default.

1. Open Settings › Plugins and turn on Developer Mode.
2. Under Plugin folders, add a folder. It can be one plugin (a folder with a `tereditor-plugin.json`, such as your
   plugin's build output), or a folder that holds plugins, one per subfolder named after the plugin's id.
3. Your plugin appears in the list, off. Turn it on.

Each plugin runs in its own process. If it crashes or hangs, only that plugin stops: its card says why, and Retry
starts it again. tereditor stops a plugin that uses more than 2 GB of memory, or whose window part stops responding
for 15 seconds. A method that does not answer within 60 seconds fails for its caller, and the plugin keeps running.
On a running plugin's card, Restart starts a new process and Log shows what the plugin wrote lately. Reload, at the top
of the page, reads the folders again and restarts each plugin whose files changed, so after a rebuild you click Reload.
Removing a folder unloads its plugins. Turning Developer Mode off stops them all.

These plugins run with your full trust. There is no sandbox, no signature check and no permission prompt: a plugin can
read your files and run programs, as any program you start can. Only add folders with code you trust.

Plugins from `~/.tereditor/plugins/<id>/` are listed too and follow the same switch.

### Try the demo

From a checkout, `scripts/mise run plugins:demo` builds tereditor and the samples, makes a throwaway folder in your temp
directory with its own profile (Developer Mode on, the Stress and Hello samples added and turned on) and an empty
workspace, and starts tereditor on it. Your own `~/.tereditor` is not touched. The Stress test panel is already open on the right
side, with its Misbehave buttons at the top; press them. Hello opens on the right too. The folder's path is printed; delete it when you are done.

### Write your own plugin

A plugin is a folder with a manifest, `tereditor-plugin.json`, and the .NET assemblies it names. The
[Stress sample](../samples/plugins/stress) shows many kinds of controls (text, input method, lists, menus, a dropdown,
sliders, dragging in and out, the clipboard, animation) and has buttons that make it misbehave on purpose (lag, freeze,
hang, loop, crash, exit, use all memory, flood, a huge popup, nonstop repaints, a slow start), so you can see how
tereditor copes. The
[Hello sample](../samples/plugins/hello) is a complete one: an agent tool, a method, a counter it remembers in a state
file and pushes on a channel, and a side tool that shows the counter and adds to it.

A plugin has two halves, and either may be left out:

- The host half (`PluginHostModule`) runs next to the project's files. It answers methods (`context.Method`), pushes
  on channels (`context.Publish`), offers agents MCP tools (`context.Tool`), and keeps settings (`context.Settings`,
  `context.OnSettings`) and state files (`context.ReadState`, `context.WriteState`).
- The UI half (`PluginUIModule`) adds side tools, settings sections, file viewers and header items. It calls its own
  host half with `context.RequestAsync` and listens to its channels with `context.Subscribe`. It is drawn in the
  plugin's process with Skia, and tereditor shows the pixels: through shared memory when the plugin runs on your own
  computer, and as compressed tiles from a remote host. Your input goes back to the plugin. Use the UI kit's controls
  and brushes (`Ui`) to follow the theme, or draw your own control, as the sample's sketch does. A color you write as a
  literal does not follow the theme. If you draw outside the kit's brushes, draw again on `Ui.ThemeChanged`: subscribe
  when your control attaches and unsubscribe when it detaches. State the `Placement` of every menu and flyout, and use
  `Ui.Segment` for a switch between options.

The two halves share a contract (`PluginContract`): the method and channel names, the settings type and a wire
version. Both may live in one assembly, as in the sample.

tereditor reads and writes your types as JSON without reflection. Name every type of a method, channel, setting, state
file or tool in a `JsonSerializerContext` and give it to the contract, or to the host half's `Json` property. Name a
`PluginJson.EnumConverter` for each enum. A type you leave out fails with an error that names it. Anonymous objects do
not work.

The manifest names the halves and what the plugin contributes:

```json
{
  "id": "hello",
  "label": "Hello",
  "icon": "puzzle-2-line",
  "version": "1.0.0",
  "apiGeneration": 3,
  "wireVersion": 1,
  "host": "Tereditor.Samples.Hello.dll",
  "ui": "Tereditor.Samples.Hello.dll",
  "assets": "assets",
  "contributes": { "sideTools": [{ "tool": "hello", "label": "Hello", "icon": "puzzle-2-line", "defaultSide": "right" }], "fileViewers": [] }
}
```

Names are written in camelCase, and tereditor refuses a manifest with a field it does not know. These fields matter most:

| Field | What it means |
| --- | --- |
| `id` | Lowercase letters and digits, with hyphens between words. In a folder that holds several plugins, it must equal the subfolder's name. |
| `icon` | The name of a Remix icon, or `asset:` and the path of an SVG or PNG file in your assets folder. |
| `description`, `category` | Optional. A sentence for the plugin's card, and the group it is listed in. |
| `wireVersion` | A number you raise when a method or channel changes. A plugin that depends on yours names the exact version. |
| `dependsOn` | Other plugins yours needs, each with its `id` and `wireVersion`. Your plugin runs only while they do. |
| `headless` | `yes` if the host half also works in headless tereditor. |
| `contributes.sideTools` | The side tools your UI half adds. Set `requiresGit` to hide one where there is no Git repository. |
| `contributes.fileViewers` | The files your viewers open, by `extensions` (without the dot) and `names`. Set `read` to `none` if the viewer reads the file itself. |

A plugin you add is always off until you turn it on, whatever its manifest says.

`apiGeneration` must equal the generation of the tereditor you run; when it changes, rebuild your plugin. The plugin
API carries no compatibility promise yet, so a new tereditor may need changes to your plugin.

### Build it

The SDK is `sdk/plugins/Tereditor.Plugin.props` in a tereditor checkout. It references the plugin API, the UI kit and
Avalonia from tereditor's own build without copying them, so your build output is exactly the plugin folder.

1. Build tereditor once: `scripts/mise run build`.
2. Make a class library that imports the SDK:

   ```xml
   <Project Sdk="Microsoft.NET.Sdk">
     <PropertyGroup>
       <TereditorRoot>/path/to/tereditor</TereditorRoot>
     </PropertyGroup>
     <Import Project="$(TereditorRoot)/sdk/plugins/Tereditor.Plugin.props" />
   </Project>
   ```

3. Put `tereditor-plugin.json` (and an `assets` folder, if you have one) next to the project file. Build with
   `dotnet build -c Release`.
4. Add `bin/Release/net11.0` to Plugin folders, and turn the plugin on. After each rebuild, click Reload.

To build the sample: `scripts/mise x -- dotnet build samples/plugins/hello -c Release`, then add
`samples/plugins/hello/bin/Release/net11.0` as a plugin folder.

Compiled XAML (`.axaml`) needs Avalonia's build tasks: add the `Avalonia` package at the version tereditor pins in
`Directory.Packages.props`. Build your UI in code, as the sample does, to avoid that.

### What a plugin can use today

A plugin's own methods, channels, MCP tools, settings, state files, assets and log work, and so do its UI half's side
tools, settings sections, file viewers, header items, notifications and calls to its own host half. The rest of the
host API (terminals, workspaces and their files, Git, language servers, environments, agent launch, prompts and HTTP
routes) and the rest of the UI API (menus, commands, terminals, prompts) are not available to external plugins yet:
calling them throws `NotSupportedException` with a message that names the member. Text copied in a plugin goes to your
clipboard; paste into a plugin with the paste shortcut. You can drop text and files from tereditor onto a plugin's
view; a plugin gets the files as their paths. You can also drag text out of a plugin that runs on your own computer; files
arrive as their paths. Copying and dragging out of a plugin on a remote host do not work yet.

A plugin's settings are stored as JSON. tereditor does not check them; the plugin reads them with its own types. They
cannot have a field named `enabled`: only you turn a plugin on or off. Settings and state files stay when you turn a plugin
off or replace it.

### Where it works

| Where tereditor runs | External plugins |
| --- | --- |
| The desktop app, built from source (`scripts/mise run build`, `mise run dev`) | Yes. The plugin runner is built beside the app. |
| The desktop app as an optimized build (`scripts/mise run native`) | Yes. The runner is published beside the app. It needs the .NET 11 runtime installed (or `DOTNET_ROOT` set). |
| The packaged app (`.dmg`, Linux and Windows packages) | Not yet: the packages do not include the plugin runner. Set `TEREDITOR_PLUGIN_RUNNER` to a runner you built to try one. |
| A remote host | Yes, when its runner and the .NET runtime are found as above. Every connected client shows the plugin. |
| Headless tereditor | Only plugins whose manifest says `"headless": "yes"`, and only their host half. |
| The browser Playground | No. It has no plugin runner. |
| The browser and Android apps connected to a host | The host runs the plugin's host half, but these apps do not show its UI half yet. |

The plugin runner is a separate program that runs on the .NET 11 runtime. tereditor looks for it in `DOTNET_ROOT`,
then in the usual install locations. If it is missing, the plugin's card says so.
