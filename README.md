# tereditor

**Know your harness. See what your coding agent sees.**

A GUI for what a terminal agent cannot do in a TUI: clickable forms, real diagrams, a live view of its context. Unlike Claude Desktop, it is not tied to one vendor and does not use Electron.

<img src="docs/screenshots/desktop-workbench.png" alt="The tereditor workbench: projects and agent worktrees with their diff counts on the left, an orchestrating Claude Code terminal and its task board in the center, the file tree and the Claude Code context pane on the right" width="900">

> [!NOTE]
> Alpha. macOS first. Windows, Linux, Android and web builds ship too.

## Highlights

<table>
<tr>
<td width="38%" valign="top">
<b>Claude Code without the configuration chaos</b><br><br>
See everything a new session starts with, and what each item costs in tokens. Review every settings change as a diff.<br><br>
<a href="docs/agents.md#panes">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/claude-code-context.png" alt="The Claude Code pane's Context tab with instruction files, system prompt, tools and skills, each with its token count" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Worktrees that are ready to work</b><br><br>
You or your agent create a <a href="https://git-scm.com/docs/git-worktree">Git worktree</a> per task. Your <a href="https://mise.jdx.dev">mise</a>, <a href="https://direnv.net">direnv</a> and Python environments are already applied.<br><br>
<a href="docs/agents.md#worktrees">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/start-work.png" alt="The Start work dialog with New worktree selected, a project picker, a base branch of origin/main, a workspace name, the Claude Code command and a box for what to work on" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>See what your agents are running</b><br><br>
Agents, language servers and everything they started, with CPU and memory. Stop one process or a whole group. A memory limit stops runaway programs.<br><br>
<a href="docs/agents.md#processes">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/processes.png" alt="The Processes pane with a tree of language servers, AI agents and the processes they started, CPU and memory for each row, and buttons to stop the selected process or its group" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Your PC from your phone</b><br><br>
Files, diffs, terminals and agents from your PC, on Android. Needs a free Tailscale account, not the Tailscale app.<br><br>
<a href="docs/android.md">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/android-pair.png" alt="Two Android screens, the Tailscale connect screen and a Claude Code terminal on the host" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Diagrams and forms a terminal can't draw</b><br><br>
The agent opens a diagram, a comparison or an <a href="https://a2ui.org">A2UI</a> form beside its terminal. You click an answer, and the agent gets it.<br><br>
<a href="docs/agents.md#visualize">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/agent-visualization.png" alt="A view an agent drew beside its terminal: tabs, formatted text, a table, code and a diagram" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Language servers for cloud Claude Code</b><br><br>
Definitions, references and diagnostics on <a href="https://claude.ai/code">claude.ai/code</a>, instead of grep. Paste one setup script.<br><br>
<a href="docs/headless-cloud.md">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/cloud-environment.png" alt="The cloud environment editor on claude.ai/code, named Tereditor, with a limited network list of 9 domains and a setup script of 136 lines" width="100%">
</td>
</tr>
</table>

### Agents

- <img src="docs/icons/claude.svg" alt="" height="20" align="top"> [Claude Code](https://code.claude.com/docs/en/overview): terminal or chat.
- <picture><source media="(prefers-color-scheme: dark)" srcset="docs/icons/codex-dark.svg"><img src="docs/icons/codex-light.svg" alt="" height="20" align="top"></picture> [Codex](https://github.com/openai/codex): terminal.
- [Pi](https://github.com/earendil-works/pi): terminal or chat. Early support.
- <picture><source media="(prefers-color-scheme: dark)" srcset="docs/icons/omp-dark.svg"><img src="docs/icons/omp-light.svg" alt="" height="20" align="top"></picture> [omp](https://omp.sh): terminal. Early support.
- [Google Antigravity](https://antigravity.google): terminal or chat. Early support.
- Any [Agent Client Protocol](https://agentclientprotocol.com) (ACP) agent: chat. Early support.

[Bring your own model provider](docs/agents.md#model-providers): add its key once, then choose it per agent.

## Install

Get the [nightly build](https://github.com/CommanderTvis/tereditor/releases/tag/nightly).

- macOS (Apple silicon): the `.dmg`, or [Homebrew](https://brew.sh):

  ```sh
  brew trust --tap commandertvis/homebrew
  brew tap commandertvis/homebrew https://github.com/CommanderTvis/homebrew
  brew install --cask commandertvis/homebrew/tereditor
  ```

  If you use the `.dmg`, move the app to Applications, then run:

  ```sh
  xattr -dr com.apple.quarantine /Applications/tereditor.app
  ```

- Windows: extract the ZIP and open `client\tereditor.exe`. If Windows blocks it, click More info, then Run anyway.
  Or use WinGet in Terminal (Admin):

  ```powershell
  winget source add --name commandertvis --arg https://commandertvis-winget.vercel.app --type Microsoft.Rest
  winget install --id CommanderTvis.Tereditor --exact --source commandertvis --scope user
  ```

- Linux: the AppImage (Ubuntu 22.04 or newer).
- Android: the APK, a [client](docs/android.md) for tereditor on another computer.

[Details](docs/install.md) · [Build from source](docs/develop/building.md)

## More

[Documentation](docs/README.md) · [Using tereditor](docs/using.md) · [Agents](docs/agents.md)

Inspired by ThinkRail. Thank you.

P.S.: The name joins TERminal and EDITOR.
