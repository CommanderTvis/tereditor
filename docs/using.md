# Using tereditor

## Get started

1. Open a project with **+** in Projects or ⌘O (Ctrl+O on other platforms). It opens on its Project Home.
2. Create a workspace with ⌘⌥N (Ctrl+Alt+N on other platforms), or work in the project folder.
3. Click a folder's name in Files to expand it. Single-click a file to preview it, and double-click or press Enter to
   keep it in a tab.
4. Use Changes to review diffs.

## Workspaces

- Keep each task in its own Git worktree. Create, switch, rename and remove workspaces from Project Home.
- Start work offers a new worktree on its own branch from a base you pick, or the project folder itself.
- Claude Code and Codex can create and remove their own worktrees too. See [Agents](agents.md).
- Drag a workspace or project row into a terminal or a chat box to paste its full path, quoted when needed. Nothing is sent (mouse and trackpad only; on a phone or in the browser use Copy path).
- Settings › Projects can list a workspace an agent created under the terminal or chat that created it (off by default). Every window and client shows the same choice.
- New worktrees start with your mise, direnv and Python environments applied. Chips under each terminal show what was
  applied. The gear at the end of the chips chooses which chips show, in every terminal.

## Layout

- Arrange tabs and split panes to suit the task.
- Open another window with ⌘⇧N. Each window keeps its own layout, while projects and settings stay the same in all of them.
- Choose a bundled theme, including high contrast, or follow the system with your preferred light and dark pair.
- File-type icons are built in. Turn them on or off in Settings › Appearance. Agent icons are plain by default; the Agent icons choice there shows Claude Code, Pi, omp and ACP in their brand colors, and ACP agents from the registry in the colors of their own icons. Other agents stay plain.
- Settings › Editor sets how code reads and indents in every window: the font (any monospace font on this device or a
  typed family name; the bundled font stands in where a font is missing), the line height (1.0–2.0 times
  the font's own), Indent with (spaces or tabs) and Indent size. Detect from file, on by default, follows a file's own
  clear indentation, and a `.editorconfig` file wins over both. Diffs use the
  same font and line height; terminals keep their own font.

## Keymap

- Settings › Keymap picks the keymap preset: the built-in IntelliJ one (the macOS or the Windows/Linux version, whichever matches your system) or a custom one. The choice applies at once to every window.
- New preset duplicates the selected preset under a name you type; Rename, Duplicate and Delete work on custom presets. Deleting the active one returns to IntelliJ. IntelliJ itself is read-only: the first edit makes a custom copy and switches to it.
- Select an action and press Edit (or double-click it), then press the new shortcut. Escape cancels; Backspace or Delete clears it. Each action holds up to two shortcuts. A shortcut another action uses is reported by name and can be reassigned; keys terminals need (for example Ctrl+C) are refused. Reset to preset puts a row back to the preset the copy was made from.
- Actions are grouped by area (General, Navigation, View, Tabs and windows, Chat, Language), and each plugin's actions form a group of their own under Plugins. Click a group to collapse it; search looks across every group and opens the ones with a match. The page shows how many shortcuts are used twice, and Reset group puts a whole group back to its preset in a custom preset.
- Language covers the editor's language-server actions: Go to Declaration (⌘B or F12; F12 on Windows and Linux), Go to Type Declaration (⌘⇧B), Go to Implementation (⌘⌥B), Find Usages (⌥F7), Document Symbols (⌘F12), plus Workspace Problems and the language server controls, which have no shortcut until you give them one. The editor's context menu and the Edit menu show the current shortcuts.
- A plugin's actions keep your shortcuts when the plugin is turned off: they stop working and the page lists them as plugin not available, then come back when you turn the plugin on again.
- Chat has Find in Chat (⌘F; Ctrl+F on Windows and Linux). It works only while an AI chat has focus, so an editor or terminal keeps its own ⌘F.
- Text-editing keys, terminal keys, chat composer keys, find in editors and documents, and save are not part of the keymap.

## Files and editing

- Edit text files with TextMate syntax highlighting and save with ⌘S.
- Read Markdown with tables, images, callouts and Mermaid diagrams, or edit its source.
- Read PDFs alongside your code, with selectable text, zoom and refresh when the file changes.
- Save or discard edits before closing a modified tab or window.
- A failed save keeps your text, and tereditor never overwrites a file that changed on disk without telling you.

## Git

- Review staged, working, branch and commit diffs.
- Review Markdown changes as rendered documents as well as source diffs.
- Stage and unstage files.
- Open a pull request or push updates to one from the Review panel (the Review plugin, off by default: turn it on in Settings › Plugins).

## Submodules

- Files marks a submodule with a box. Point at it to see its branch and commit, and the commit the project records when they differ.
- Opening a project never downloads anything. A submodule that is missing says "not checked out". Right-click it and choose **Check out submodules**.
- A new workspace gets its submodules from the copies on your computer. If a commit is not there yet, one button fetches it. **Clone repository** checks out submodules for you.
- Changes shows a moved submodule as one row with the old and new commit. Click it to see the commits between. Files you changed inside a submodule are listed under its name, and you can stage or revert them there.
- **Go back to recorded commit** checks out the commit the project expects. It refuses when that would lose work.
- Search, go to file and the `@` list in agent chats find the files inside submodules.
- The Forge pane also lists the repositories of checked-out submodules, by path, under the project's own. Pick one to see its issues, pull requests, runs and releases. The tabs carry the submodule's path. tereditor remembers your pick for each project.
- Push and Publish warn you when the project uses submodule commits that you have not pushed yet. tereditor never pushes a submodule for you: open it as its own project to do that.
- tereditor does not delete a workspace silently when a submodule in it has work that exists nowhere else.

## Terminals

- Open a terminal from a pane's + menu.
- Option types special characters. To use it as Alt, turn on Option key acts as Alt in Settings › Terminal (macOS).
- Closed a tab by mistake? Press ⌘⇧T or ⌘Z (Ctrl+Shift+T or Ctrl+Z on other platforms) within 5 seconds. A terminal comes back with its shell
  still running. Change the time under Undo close in Settings › Terminal.
- When a shell exits, its tab closes, unless the shell failed right after it started. To keep such tabs, choose Keep the tab with
  an exit notice in Settings › Terminal.
- If another client uses a terminal, you see it live but cannot type. Choose Take over to use it here.
- On macOS, tereditor turns on secure keyboard entry while a focused terminal asks for a password. Turn it off in
  Settings › Terminal.
- Shell integration works in zsh and in bash 4 or later. fish 4 marks its own prompts. The bash that comes with macOS (3.2)
  gets no integration.
- ⌘V pastes an image as a quoted file path. The PNG file is saved under `~/.tereditor/clipboard`.
- Quitting the app ends local shells.
- Change the terminal renderer in Settings without restarting your shells. If Metal rendering fails, the app
  switches to Skia and keeps the shell running.

See [Terminal rendering](terminal.md) for how terminals draw.

## Language servers

Share language server settings with your team: put them in `.tereditor/language.toml` in the project and commit the file.

```toml
version = 1

[servers.python]
autoStart = true
[servers.python.settings.python.analysis]
typeCheckingMode = "strict"
```

- Each server can have `autoStart`, `arguments`, `buildTool`, `compilationDatabasePath`, `compilerFlags`, `includePaths`,
  `initializationOptions` and `settings`. `${workspaceFolder}` stands for the workspace folder.
- Your own settings on this computer win over the file. The file cannot choose which program runs. Do not put secrets or
  absolute paths in it.
- To turn language servers off for one run, start tereditor with `TEREDITOR_LSP_DISABLE=1`.

## Agents and remote

- [Agents](agents.md) covers the agent panes, worktrees and environments, and [ACP agents](agents.md#acp-agents-early-support) (early support).
- In the Claude Code chat, a dynamic workflow or monitor is one card: its name, description, phases, status and result, with the script folded away. Its completion updates that card instead of adding a message.
- In Claude Code's code mode, each script is one card titled by its description. Open it to see the code in color, then what it logged, what it returned (JSON is indented and colored) and any error, each with a copy button. A long stack trace is folded. A script that keeps running says so, and its card fills in when the result comes. A wait for events is one quiet line, such as "Script #3 finished, user message". Open it to see the events, with a link back to each script.
- Find text in an AI chat with ⌘F (Ctrl+F on Windows and Linux) while the chat has focus, or with Edit › Find in Chat. It searches the whole conversation, including tool output and thinking. Enter goes to the next match and Shift+Enter to the previous one; the count shows which match you are on. A match inside a folded tool call or thinking block opens it. Escape closes the bar.
- [Remote hosts and clients](remote.md) covers working on a host from another desktop or [Android](android.md).
