# tereditor

**Know your harness. See what your coding agent sees.**

<img src="docs/screenshots/desktop-workbench.png" alt="The tereditor workbench: projects and agent worktrees with their diff counts on the left, an orchestrating Claude Code terminal and its task board in the center, the file tree and the Claude Code context pane on the right" width="900">

> [!NOTE]
> tereditor is an alpha version. The desktop app targets macOS first, and Windows, Linux, Android and web builds ship too.

## Highlights

<table>
<tr>
<td width="38%" valign="top">
<b>Claude Code without the configuration chaos</b><br><br>
Instructions, skills, tools and settings are scattered across files and layers. The Claude Code pane’s Context tab lists everything a new session starts with and what each item costs in tokens, and Settings edits go through a diff you review first.<br><br>
<a href="docs/agents.md#panes">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/claude-code-context.png" alt="The Claude Code pane's Context tab with instruction files, system prompt, tools and skills, each with its token count" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Worktrees that are ready to work</b><br><br>
Create a <a href="https://git-scm.com/docs/git-worktree">Git worktree</a> for a task yourself, or hand an agent several tasks at once and it creates a separate worktree for each through <a href="https://modelcontextprotocol.io">MCP</a> tools. Agents work in the workspace you prepared when a task needs no isolation, and they remove the worktrees they made once the work is preserved. New worktrees start with your <a href="https://mise.jdx.dev">mise</a>, <a href="https://direnv.net">direnv</a> and Python environments applied, and chips under each terminal show what was applied.<br><br>
<a href="docs/agents.md#worktrees">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/start-work.png" alt="The Start work dialog with New worktree selected, a project picker, a base branch of origin/main, a workspace name, the Claude Code command and a box for what to work on" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>See what your agents are running</b><br><br>
The Processes pane shows language servers, agents and everything they started as a tree, with CPU and memory for each row. You can stop one process or a whole group. tereditor also guards against runaway programs, because macOS has no out-of-memory killer of its own. It warns when a terminal nears its memory limit, then stops the biggest program and tells you what it stopped and why. Your shell stays alive, and your agent is the last thing it stops.<br><br>
<a href="docs/agents.md#processes">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/processes.png" alt="The Processes pane with a tree of language servers, AI agents and the processes they started, CPU and memory for each row, and buttons to stop the selected process or its group" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Your PC from your phone</b><br><br>
The Android app is a client for tereditor on your PC. You can browse and edit files, read Markdown and diffs, and use the host's terminals and agents while the work keeps running there. The phone needs only a free Tailscale account (Tailscale app not needed).<br><br>
<a href="docs/android.md">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/android-pair.png" alt="Two Android screens, the Tailscale connect screen and a Claude Code terminal on the host" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Agents show, not just tell</b><br><br>
Diagrams, option comparisons, tables, forms and choices, in one pane beside the terminal or chat. You can answer there, and the answer goes back to the agent. Forms and layouts use <a href="https://a2ui.org">A2UI</a> 1.0.<br><br>
<a href="docs/agents.md#visualize">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/agent-visualization.png" alt="A view an agent drew beside its terminal: tabs, formatted text, a table, code and a diagram" width="100%">
</td>
</tr>
<tr>
<td width="38%" valign="top">
<b>Language servers for cloud Claude Code</b><br><br>
Headless tereditor runs inside a cloud session of Claude Code on <a href="https://claude.ai/code">claude.ai/code</a>. The cloud agent gets the same code tools as an agent on your desktop: go to definition, find references and diagnostics from real language servers, so it does not have to guess with grep. Paste one setup script into a cloud environment.<br><br>
<a href="docs/headless-cloud.md">Docs →</a>
</td>
<td width="62%">
<img src="docs/screenshots/cloud-environment.png" alt="The cloud environment editor on claude.ai/code, named Tereditor, with a limited network list of 9 domains and a setup script of 136 lines" width="100%">
</td>
</tr>
</table>

### Agents

- <img src="docs/icons/claude.svg" alt="" height="20" align="top"> [Claude Code](https://code.claude.com/docs/en/overview) runs in a workspace terminal, or as a chat over its stream-json protocol. Its pane shows the context it starts with, settings, capabilities and account.
- <picture><source media="(prefers-color-scheme: dark)" srcset="docs/icons/codex-dark.svg"><img src="docs/icons/codex-light.svg" alt="" height="20" align="top"></picture> [Codex](https://github.com/openai/codex) runs in a workspace terminal, with launchers, resume and status. It has no chat view yet.
- [Pi](https://github.com/earendil-works/pi) has early support. It opens as a chat over Pi's RPC mode, or runs Pi's own interface in a terminal when you choose Terminal. Settings › Pi can download a pinned Pi, which runs on Bun. Its pane installs and removes Pi packages.
- <picture><source media="(prefers-color-scheme: dark)" srcset="docs/icons/omp-dark.svg"><img src="docs/icons/omp-light.svg" alt="" height="20" align="top"></picture> [omp](https://omp.sh) has basic early support. It runs in a workspace terminal, from a pinned copy that runs on Bun or from your own command.
- Agents over the [Agent Client Protocol](https://agentclientprotocol.com) (ACP) have early support, in the chat view. Each ACP agent has its own chip in the Agent pane. Each agent handles its own sign-in, and tereditor does not ask for credentials.
- Model providers keeps your provider API keys. It can start Claude Code, Codex, Pi and omp with a provider, when the agent takes that provider's API.

## Install

Nightly builds are on the [releases page](https://github.com/CommanderTvis/tereditor/releases/tag/nightly).
Intel and AMD computers need an x86-64-v2 processor (SSE4.2 and POPCNT).
Every night also gets a dated release, such as [nightly-2026-11-15](https://github.com/CommanderTvis/tereditor/releases/tag/nightly-2026-11-15), whose links never change. Old days stay.

- On macOS, use [Homebrew](https://brew.sh) through the
  [tap](https://github.com/CommanderTvis/homebrew), or download the disk image:

  ```sh
  brew trust --tap commandertvis/homebrew
  brew tap commandertvis/homebrew https://github.com/CommanderTvis/homebrew
  brew install --cask commandertvis/homebrew/tereditor
  ```

  If you downloaded the disk image, macOS blocks the first launch. Move tereditor to Applications, then run this command in Terminal. It tells macOS to allow this download. Homebrew does this for you.

  ```sh
  xattr -dr com.apple.quarantine /Applications/tereditor.app
  ```

- On Windows, download the x64 or ARM64 ZIP, right-click it and choose Extract All. Then open `client\tereditor.exe`.
  Windows may show “Windows protected your PC”, because the app has no publisher signature. Click More info, then Run anyway.
  WinGet also works through the
  [WinGet source](https://github.com/CommanderTvis/winget). First
  right-click the Start button and choose Terminal (Admin) or Windows PowerShell (Admin):

  ```powershell
  winget source add --name commandertvis --arg https://commandertvis-winget.vercel.app --type Microsoft.Rest
  winget install --id CommanderTvis.Tereditor --exact --source commandertvis --scope user
  ```

- On Linux, download the AppImage for x64 or ARM64 (Ubuntu 22.04 or newer, glibc 2.35+).
- On Android, install the APK, a client for a tereditor host on another machine ([Remote hosts and clients](docs/android.md)). It even works in Android's desktop mode, with the same layout as the macOS app.

To build from source, see [Building](docs/develop/building.md).

## More

The [documentation index](docs/README.md) lists every page. Start with [Install](docs/install.md), [Using tereditor](docs/using.md)
and [Agents](docs/agents.md).

Inspired by ThinkRail. Thank you.

P.S.: The name joins TERminal and EDITOR.
