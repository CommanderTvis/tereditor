---
id: submodule-host-terminals
type: submodule-design
status: active
title: Terminals — host-owned PTY sessions
parent: module-host-core
---

# Terminals — host-owned PTY sessions

## Responsibility

Host-owned shells rooted in a workspace, one per terminal tab, and the recent output replayed when a
client attaches. A shell outlives every client that shows it. `PtyTerminalService` implements
`ITerminalService`; each attachment is an `ITerminalSession`. It also keeps the catalog of terminal tabs
its clients share (`ITerminalCatalogService`). Clients are opaque ids; which window places a tab where is
frontend-local and never reaches this service.

Closing a project ends its sessions across all workspaces, including detached shells, and revokes
their MCP identities. The host waits for shell shutdown before completing the project-close change.

## Boundary

- Owns: the session table keyed by session id, the PTY (`PtySession`: `posix_openpt`, `posix_spawn` of
  the shell as a new session leader, a wait thread and a read pump), exclusive attachment with takeover
  (`HostedTerminal`), the output recorder (`TerminalRecorder`), foreground-process detection and the
  recording store (`TerminalRecordingStore`, one file per hex session id in the optional recordings
  directory) and the catalog (`TerminalCatalogStore`, `catalog.json` in the same directory).
- Supports attaching to shells, checking foreground activity, closing sessions, and managing
  workspace terminal catalogs and subscriptions. The relay can set raw mode and window size.
  An in-memory catalog supports platforms without PTYs and embedder-supplied terminals.
- Forbidden: UI and transport types. Output reaches clients only through the attachment they hold.

## Decisions

- POSIX shell selection: an existing `SHELL` file wins, else `/bin/zsh` on macOS, else `/bin/sh`. It starts as a
  login shell (`-l`) in the workspace root, matching Terminal.app; the PTY supplies interactivity. The
  environment is the host's minus `TEREDITOR_TOKEN`, any `TEREDITOR_*_STATUS_URL`/`THINKRAIL_*_STATUS_URL` or
  `TEREDITOR_*_IDE_URL`/`THINKRAIL_*_IDE_URL` (an outer tereditor's per-terminal identity, which would make an inner
  agent report to the outer tab; plugins add their own after), the Claude Code session markers of an app started
  from inside Claude Code (`CLAUDECODE`, `CLAUDE_CODE_SESSION_ID` and the like, which would make a new Claude take
  itself for a child and stop saving transcripts) and allocator diagnostics, with 256-color/truecolor `TERM` and a UTF-8 locale
  when none is set. `USER` and `LOGNAME` are stamped from the uid: the PTY registers no utmpx record, so a
  login shell without `LOGNAME` would ask `getlogin()`, which reads whatever stale record the reused device
  carries and can name another user.
- Once the host's MCP endpoint is listening (`McpEndpoint`), each session gets a random token, stable for
  its session id, and its shell gets `THINKRAIL_MCP_URL=<endpoint>/mcp/<token>` — the name the ThinkRail
  Claude Code plugin's `.mcp.json` expands, so an agent in the terminal reaches the spec tools of that
  terminal's workspace. `McpOwner(token)` resolves it to the workspace and tab; closing the session forgets
  the token. A shell
  started with no endpoint has the variable removed rather than inheriting one. This applies to POSIX and Windows shells.
- A shell is keyed by a stable session id the client derives from workspace and tab, never by a
  connection or a view. Attach is get-or-create under one lock, so concurrent attaches never start two
  shells. A resume (`Offset >= 0`) never starts a shell: a session that no longer exists is an error.
- Ownership is the host's, not a window's. Any client may attach; holding is exclusive with takeover.
  A PTY has one size, so the new attachment becomes the holder and the previous one completes
  `Detached`. Only the holder may write, resize or kill; a displaced client's input is
  ignored and it is told again that it is detached. A resuming client that lost the session to another
  client receives a detached attachment and never takes the session back; reclaiming is an explicit
  gesture ("Take it back").
- A yielding attach (`TerminalAttachRequest.Yield`) never takes: it starts a session that does not exist and
  joins one whose last attachment left, but where another client's attachment holds the session it returns
  already detached, with no replay, and the session keeps its holder and its grid. The same client's own
  attachment does not stop it, so a retried or resumed attach still lands. This is how a client shows a tab it
  did not create; the remote reply marks the attachment detached in its first message.
- A yielding attach that also asks to watch (`TerminalAttachRequest.Watch`) becomes a watcher where the plain
  yielding one returns detached (`ITerminalSession.Watching`). Any number of clients watch one session. A
  watcher receives the same fresh snapshot as any new view, including recorded live alternate-screen
  contents, and then every chunk the holder receives; its input, resizes and kill are dropped without detaching it, it never completes `Detached`, and it stays a
  watcher when the holder leaves or changes. The shell's exit reaches every watcher, and watching an exited
  session reports the exit after its final screen. `Grid` is the holder's grid as of the last chunk read; a
  resize with no output reaches a watcher as an empty chunk, a redraw nudge does not. A resume with `Watch`
  keeps watching whoever holds the session and replays only what was missed. After a take-over the previous
  holder is detached as before; watching again is its client's next attach.
- Each attachment has its own queue bounded by the resume window. A holder that falls behind pauses the
  PTY producer without dropping bytes or splitting escape sequences. A watcher never blocks delivery; it
  loses everything queued and, when it reads
  again, receives a terminal reset (RIS) and a snapshot taken at that moment, so a stalled watcher costs the
  host one marker and nothing per chunk, and its view is never left mid-sequence. Terminal query replies come
  only from the holder: a watcher's writes are dropped on the host, and snapshots carry no queries.
- A shell ends for exactly six reasons: its tab is closed (`CloseTabAsync`, or `CloseAsync` by session
  id; for a user close through `CloseTabForUndoAsync`, once the undo timeout passes), its workspace is
  removed, its workspace's or project's folder is deleted (the tab stays and opens a fresh shell once the
  folder is back; see [HostState.SPEC.md](HostState.SPEC.md)), it exits, the host stops, or a client kills it. Detaching, closing a window or dropping a connection kills nothing. There is no idle
  culling and no abandoned-client reap. A shell that exits while detached keeps its final output and exit
  status for the next attach; the exit code is the shell's, or 128 plus the terminating signal.
- Busy means a process other than the shell owns the terminal's foreground process group (`tcgetpgrp`);
  a builtin running in the shell itself reads as idle. Closing a busy tab asks first; an idle tab closes
  immediately.
- A password prompt is Ghostty's heuristic (canonical and not echo): the
  PTY's line discipline, read with `tcgetattr` on the held slave descriptor, has `ICANON` set and `ECHO`
  clear, as sudo, ssh and gpg leave it while reading a secret. A shell at its line editor runs non-canonical,
  so it never reads as one. `IsPasswordInputAsync` answers it on demand (the client polls a focused terminal),
  false for an unknown, exited or Windows session; a remote host serves it as a unary RPC and an older host
  reads as false. The client turns it into secure keyboard entry ([Terminal/SPEC.md](../Tereditor.UI/Terminal/SPEC.md#secure-keyboard-entry)).
- Attach and resize refuse a grid outside 1–32,767 columns and rows (`TerminalGrid.Require`) before
  session lookup or PTY work, so a refused attach leaves no session. The remote adapter applies the same
  check before sending, which keeps the exception identical on both paths; the server ignores an
  out-of-range resize from a client that bypassed it. Dimensions are integers and input is bytes by type,
  so upstream's runtime string-input check has no equivalent here.
- A shell that cannot start reports fixed guidance chosen by where the shell came from: `SHELL`
  ("Couldn’t start the shell configured by SHELL. Fix or clear SHELL in the host environment, restart
  tereditor, then retry.") or the host's own choice ("Couldn’t start the configured shell. Check the host’s
  shell installation, then retry."). The native error, the executable path and the value of `SHELL` stay
  on the host as the inner exception. Because macOS execs the shell from a trampoline, the host checks that
  the shell is an executable file before spawning; otherwise an unusable shell would read as one that
  exited. A missing workspace folder keeps its own message.
- Shell integration (host setting `ShellIntegrationEnabled`, Settings › Terminal, on by default, read when a POSIX shell
  starts) loads tereditor's own scripts (`src/Tereditor.Host.Core/shell-integration`, written for tereditor, shipped to
  the app's `shell-integration/` by the Host.Core build on every platform): zsh through `ZDOTDIR` naming the script's
  directory (a user's value kept in `TEREDITOR_SHELL_ZDOTDIR`; its `.zshenv` restores or unsets `ZDOTDIR`, then sources
  the user's `.zshenv`, so zsh reads the rest of the user's files as usual), bash with `--posix` before the login option
  and `ENV` naming `tereditor.bash` (`TEREDITOR_SHELL_INJECT`, `TEREDITOR_SHELL_BASH_ENV`, and `HISTFILE` with
  `TEREDITOR_SHELL_HISTFILE_UNEXPORT` when unset; the script leaves POSIX mode, restores them and sources
  `/etc/profile` and the first of `~/.bash_profile`, `~/.bash_login`, `~/.profile` for a login shell, else
  `/etc/bash.bashrc` and `~/.bashrc`). Interactive shells only: OSC 133 `A` and `B` wrap `PS1` as non-printing text
  and are re-applied at every prompt after the user's own hooks (prompt themes rebuild it), `C` before a command runs
  (zsh `preexec`; bash a DEBUG trap from the first prompt, chained before a user's trap), `D;<status>` before the next
  prompt only when a command ran (an empty Enter reports nothing), all terminated by BEL; OSC 7
  `file://<host><percent-encoded cwd>` at startup and on every directory change. Sourcing a script twice is a no-op. fish
  (4 and later marks its own prompts) and elvish get nothing; Apple's /bin/bash 3.2 ignores `ENV` in POSIX mode and is
  left alone. In bash a command that is only a subshell, such as `(exit 3)`, runs no DEBUG trap and so is not marked.
  A host without the scripts injects nothing. Inherited `GHOSTTY_*` and `TEREDITOR_SHELL_*` variables are always
  removed, so with the setting off a shell gets none. `--shell-integration` checks real zsh in a fixture HOME locally and
  remotely, the setting off, a user ZDOTDIR whose `.zshrc` sets its own `precmd` and `PROMPT`, Apple bash and the bash
  and fish plans; a bash 4 or later was not available to run the bash script live under injection (it was run under
  Apple's bash 3.2 through `--rcfile`).
- The host reads shell integration from the output it records (`TerminalShellState`, per session, under the output lock,
  sequences split anywhere): the working directory from OSC 7 (`file://` percent-decoded, `kitty-shell-cwd://` raw; a host
  name other than this machine's, as an ssh session reports, is ignored) or a `cwd=` option on an OSC 133 mark. A new
  shell whose attach names `DirectoryFrom` (a session of the same workspace) starts in that directory when it still exists,
  else in the workspace root, as Ghostty's window/tab/split-inherit-working-directory (default true) do; the session stays
  keyed to its workspace. Relative file links resolve in the reported directory first, then the shell process's, then the
  launch directory. Local and remote hosts alike: the attach field crosses the wire (`TerminalInput` member 13).
- File links survive a path that a program wrapped itself. A screen that breaks its own output ends a row inside the path with
  no wrap flag, so the text a client sends has the path's pieces on separate lines. When a name runs to the end of its row
  (blanks that pad the row do not count), the scanner joins it with the first name on the next row, after that row's
  indent, up to four rows. The join counts only when the joined path exists; then it wins over the folder in front of the
  break. The result is one link per row, all with the same path, line and column, so each row keeps its link wherever the
  rest scrolls. A name that merely follows on the next row is not joined. Soft wraps (the wrap flag) are joined by the client
  instead, so one logical line arrives as one line.
- The same model gives every client the shell's state (`ITerminalService.ShellStatusAsync`, RPC `ShellStatusAsync`):
  Prompt after OSC 133 A, Input after B, Running after C, Prompt again after D; the last exit code (`133;D;<code>`); the
  last 256 finished commands as host output positions (C to D) with their exit codes; the directory; and whether any mark
  arrived (`Marked`), so consumers fall back to their own signals without one. A D with no command since the last (zsh
  closing an empty prompt) records nothing. Busy (close confirmation) is false while marks say the shell waits at its
  prompt, as Ghostty skips confirmation there; otherwise the foreground process group decides as before. A client of a
  host that predates the call reads no status.
- Marks that arrive between the shell's C and its D are the running program's (an agent drawing its own prompt):
  `TerminalShellState.Foreground` says so, and a D there counts as the program's only while it still holds the terminal
  (`tcgetpgrp`), else it is the shell's and ends the command. Plugins hear changes as `TerminalPromptChanged`.
- Killing sends SIGHUP to the shell's process group, then SIGKILL if it does not exit. An agent runs in a process group of
  its own under job control and may ignore SIGHUP, so first the shell's descendants and the terminal's foreground
  group are captured (`ProcessTable`), hung up with the shell, given 2 s, and SIGKILLed if still running (matched by pid and
  command line). Stopping the host disposes every terminal this way. A SIGKILL or crash of the host cannot do it; the
  stray is then found by the next resume (Plugins.SPEC), by its tab's recorded agent pid and start time even after its
  shell is gone. Processes that daemonised out of the tree are not found.
- Not tmux: sessions are never hosted in tmux, so there is no extra dependency and no competing tab model. Claude Code's
  agent teams still get terminals of their own: the Claude Code plugin answers the tmux commands Claude Code sends for its
  teammates (`TmuxEmulator`, see the plugin's SPEC, Agent teams) and starts each teammate with `StartProgramAsync`. The
  user's own tmux keeps working: only calls for Claude Code's teammate server reach the plugin.

## Windows processes

Windows 10 (1809+) / Windows 11 x64 or ARM64 uses ConPTY behind the same hosted-session
interface as POSIX. PowerShell 7 (`pwsh.exe` on PATH) is preferred, with Windows
PowerShell as fallback; an existing `SHELL` executable still overrides the choice.
PowerShell receives `-NoLogo` and loads its normal profile; POSIX shells receive
their login option. Executable paths are quoted using Windows argument rules.
The Unicode environment block compares names case-insensitively and excludes
the host token even when a plugin contributes a differently cased spelling.

The shell is created suspended, assigned to a kill-on-close job, then resumed.
Closing a terminal ends its entire job. A dedicated reader drains the output pipe
while the wait thread closes ConPTY, including its final frame; the host reports
exit only after output drains. Attachments, replay, bounded delivery, watching,
takeover and catalog persistence are shared with the POSIX backend.

Windows has no POSIX foreground process group: any live child of the shell means
busy, including background jobs. Process ancestry for plugin workspace resolution
comes from a Toolhelp snapshot. Current-directory discovery is unavailable, so
without an OSC 7 report terminal file links resolve absolute paths only; the
initial workspace is not misreported as the shell's directory after a `cd`.

ConPTY lifetime follows Microsoft's
[pseudoconsole guidance](https://learn.microsoft.com/en-us/windows/console/creating-a-pseudoconsole-session),
including draining output while closing the pseudoconsole.

## Plugin seams

`PtyTerminalService` implements `IPluginTerminalSeams` for the plugin runtime
([Plugins.SPEC.md](Plugins.SPEC.md)):

- An attach may name its tab key (`TerminalAttachRequest.TabKey`); the session then knows its `TerminalRef`
  (the full workspace root and the tab key). `SessionFor(TerminalRef)` is the same hash the app derives a
  session id from, so a tab nobody attached this run still maps to its session.
- Tokens are per session id and stable: `Token(TerminalRef)` mints or returns one, also for a tab with no
  shell yet, and `ForToken` and `McpOwner` resolve it. Closing the session forgets it.
- No plugin hook, host setting, folder check, process spawn, process-table read or file write runs under the service's lock;
  the lock guards in-memory state. The catalog is read there through its last published snapshot, never its save lock. A recording is written after it is released. An attach that starts a shell first reserves its
  session id; further attaches for it wait for that start and join its shell, or start one if it failed, while other
  sessions are unaffected. Closing the session meanwhile (or its workspace or project) refuses the start: no shell is
  spawned and the attaches waiting for it fail. A close that arrives while the spawn itself runs lets the spawn end, then
  the commit finds the reservation closed and ends the shell it made; the attach fails and no tab keeps a process. An
  attach made after the close starts a shell of its own. `threading-races` case `spawn-under-terminal-lock` holds a slow
  spawn and a slow folder check and runs list, attach, resize and close of other terminals meanwhile.
- Before a shell starts for a known tab with none running, `EnvironmentPreparer` is awaited; the plugin runtime
  resolves the workspace environment there (see `Plugins.SPEC.md`) and the synchronous `EnvironmentContributor` only
  reads the result. Hooks of different sessions may run at once.
- `ReviveGate` may hold a prefill back and answers with what publishes the offer; the service runs it once the shell is
  registered, so an answer to the offer always finds the shell. A close that comes while the offer is
  published waits for it and reports the session closed once, after the offer, so the offer is forgotten with the tab; a
  close before the offer drops it unpublished. `threading-races` case `revived-tab-closed-reports-once`.
- Shell environment hooks (`ShellEnvironmentHooks.cs`): when the resolved environment carries a script for the shell being started
  (`TEREDITOR_SHELL_INIT_<SHELL>`, from mise's and direnv's steps), zsh is pointed at shim start-up files through
  `ZDOTDIR` that source the user's own `.zshenv`, `.zprofile` and `.zshrc` and then run the script (giving `ZDOTDIR` back,
  unset when the user had none), and fish gets a vendor snippet through `XDG_DATA_DIRS` that runs it before the user's
  `config.fish`. No dotfile is edited and the shell is started as before. Other shells get the resolved variables at start
  only. The shim files live under the state directory's `shell-integration` and are rewritten when stale.
- Both apply to one zsh: the hooks run first and the shell-integration injection last, so its `.zshenv` keeps the hooks'
  shim `ZDOTDIR` in `TEREDITOR_SHELL_ZDOTDIR`, restores it and sources the shim's `.zshenv`; zsh then reads the shim's
  `.zprofile` and `.zshrc`, which run the user's files and the plugins' script. Inherited `TEREDITOR_SHELL_*` variables are
  dropped before plugin contributions are added, so the hooks' `TEREDITOR_SHELL_INIT_*` and `TEREDITOR_SHELL_INTEGRATION`
  survive.
- When a shell starts for a known tab, `EnvironmentContributor` adds variables after core's own (never
  `TEREDITOR_TOKEN`), `RevivePrefill` may hand the creating attachment a `TerminalPrefill` (or a program, below), and `Lifecycle`
  hears `TerminalSpawned` with the shell's pid and later `TerminalExited`. Closing a session calls
  `SessionClosed` with its id and, when known, its tab.
- `StartProgramAsync` starts a tab's shell running a program with no client attached (the host attaches as its own
  yielding client at 120x32 and lets go at once); a tab whose shell runs is left alone and the tab need not be in the
  catalog. Claude Code's agent-team teammates start this way. `CloseTerminalAsync` ends a tab's shell as `CloseAsync`
  does. Both throw `NotSupportedException` on a host without them.
- `Write` types into a tab's shell host-side, ignoring attachment; `List` is the process table of known tabs
  (pid null once exited) and `WorkspaceForProcess` walks a pid's ancestors (`/proc` on Linux, one `ps` on
  macOS) to a live shell's workspace.

## Owned processes

- The registry is switched on by the Processes plugin (`OwnedProcesses.SetEnabled`, via H27; [its SPEC](../Tereditor.Plugins.Processes/SPEC.md)) and is off
  without it: nothing can be reported and tab close, quit and the stale sweep stop nothing. Switching it off forgets the records without stopping the processes.
- An agent reports a long-running process it started with the `owned_process_report` MCP tool (a Processes plugin tool) and
  withdraws it with `owned_process_release`. `PtyTerminalService.Owned` (`OwnedProcesses`) is the registry, keyed by the
  reporting terminal. Only reported processes are ever stopped; nothing is guessed from a process tree.
- A record is the terminal, pid, command line, description and the process's start time. A record counts as its
  process only while a live process with that pid has that start time (1 s tolerance), so a reused pid is never
  signalled. Reporting refuses pid 1 and below, the host, any terminal's shell, a dead pid and a process the host
  user cannot signal; a host running as root, which may signal everything, also refuses a process that does not
  run as root. Reporting a pid again replaces its record.
- Stopping, off every caller's thread: SIGTERM to the process group when the process leads one (`getpgid(pid) == pid`),
  else to the pid; after a short grace (3 s, settable for checks) SIGKILL, and it waits for the process to be gone.
  Windows runs `taskkill /T /F` (best effort). A record that no longer matches a live process is dropped silently.
- Stops happen when the owning tab's session ends (`EndAsync`: tab closed after its undo window, workspace or project
  removed or its folder deleted, an emigration moving the tab), when the service is disposed (a clean quit or host stop), and on release.
- Records persist to `owned-processes-<host pid>.json` beside the terminal recordings (memory only without a recordings
  directory), with the host's own start time. At start a sweep reads every such file whose host is no longer running
  (pid and start time must not match a live process), stops each record that still matches its process, and deletes the
  file; files of a live host are left alone, so two tereditor instances do not touch each other's processes.
- `HostState.OwnedProcesses` (terminal, pid, description; never persisted in `state.json`; protocol 16) lets every
  client show them. The windows toast a new report, and the quit confirmation counts them: quitting or closing the last
  window asks when any exist, even with no agent mid-turn, and says how many will be stopped.
- `--owned-processes` covers: a real `sleep` reported and stopped by closing its tab, by disposing the service and by
  release; refusals (pid 1, a shell, the host, a dead pid); and a record whose start time differs surviving both the
  stop and the sweep.

## Memory guard

tereditor's own out-of-memory killer for the programs started in its terminals. The operating system gave the user none (macOS
has no OOM killer at all), and a runaway compiler or test run can take the machine down before anything reacts. The guard lives in
the host, so a headless host and a remote host protect their terminals exactly as the desktop host does; clients only show the result.

Who owns it. The guard belongs to the Processes plugin (Settings › Plugins). The plugin's settings hold its switch and limits, and the plugin gives
the host its limits through `IProcessHost.ManageMemoryGuard` while it is enabled. The sampler, the escalation and the notices still run in this module,
because they need the host's process table, signals and terminal sessions, which no plugin entry offers yet. The switch is off until the user turns it on (a new profile, or settings that never named it). Plugin disabled, or its Memory guard switch off: the
guard samples nothing, ends nothing, shows no banner and no notification, and the Processes pane has no memory-against-limit line and no Memory guard group;
whatever banners and events it had are cleared at the next sample. `PtyTerminalService.SetGuardPolicy` takes the limits (a function read at every sample, so a
change applies at once); without one the guard is off.

Limits per terminal. The Settings per-terminal limit is the default. A terminal can have its own (Processes pane: "Memory limit for this terminal…" with Automatic, 2 to 64 GB or No limit),
stored with the plugin's settings in host state (`TerminalLimits`, keyed by the tab's workspace and tab key), so it survives a restart and every client sees it. Automatic removes the entry: the terminal
follows the Settings value live. The policy carries the entries as `TerminalRef → MiB` (-1 for none); `GuardTarget.Terminal` selects one, and `TerminalMemoryLimits.LimitFor` gives the bytes
(an own value below 64 MB or above 1 TiB is ignored and the default applies). A terminal with no limit never warns or crosses its limit and shows "no limit" (pane, `processes_status`), but the total
limit and system memory pressure still apply to it; the pressure rule compares against half of the default limit. The total limit can be off too (`TotalMb` -1, "Off"); it stays optional and automatic (60% of memory) by default.
The master switch off stops everything, whatever own limits are set. Entries of closed tabs stay in the settings (a tab key is not reused), and are harmless.

What it watches. Every few seconds (3 s) the host measures each live terminal's process tree: every process below the terminal's
shell, plus every process that kept the shell's session or controlling terminal after its parent exited (a build server is reparented
to init once the command that started it returns, and would otherwise escape). The shell itself and the host are never counted as
offenders and never ended. Memory is the physical footprint on macOS (what Activity Monitor shows) and the resident set elsewhere.
Sampling uses system calls and the process filesystem; no process is launched per sample. With no terminal, the guard does nothing.

Limits, the Processes plugin's settings (Settings › Processes), on by default and shared by every client of the host:

- A per-terminal limit for the whole tree: automatic is a third of physical memory, never under 4 GiB and never over 32 GiB, or a fixed size. ILC and csc legitimately use 4 to 8 GB, and 8 GB on 24 GB still leaves the system room.
- A total limit across all terminals of the host: automatic is 60% of physical memory, or a fixed size.
- Settings and the status tool name an automatic limit in this host's numbers, worded by the code that enforces it (`TerminalMemoryLimits.Describe*`):
  "8 GB (a third of 24 GB)", "14 GB (60% of 24 GB)", and with a bound "4 GB, the minimum (a third of 8 GB is only 2.7 GB)" or "32 GB, the maximum (a third
  of 128 GB would be 43 GB)". The machine's memory keeps one decimal ("15.5 GB"). Physical memory is `PtyTerminalService.PhysicalBytes`, the guard's own
  source, so a remote or browser client shows the host's numbers; a host that does not know its memory (a browser tab) gives no wording, never a guess.
- System memory pressure makes the guard act on the single biggest terminal, only when the platform reports it as critical (macOS pressure level 4, not the level-2 warning that ordinary load reaches; under 5% of memory available on Linux; the runtime's high-load threshold elsewhere) for 5 samples in a row (about 15 s). The event names the measurement ("the system is nearly out of memory (macOS memory pressure level 4 (critical), 5 samples in a row, this terminal uses 5 GB)"). It acts only when that terminal uses at least half its own limit, so an
  unrelated memory hog does not cost the user a small editor session. Its victim is chosen as under "Which process": the largest process that is neither protected, an agent nor a spared build tool.
- Build tools are protected by default: dotnet, csc, VBCSCompiler, MSBuild, cl, link, ld, clang, clang++, rustc, cargo, go, javac, kotlinc, gradle, and java with a gradle ancestor (by executable name, `.exe` ignored; node and bun are not listed, since a process name does not tell a build from a server). The per-terminal limit and system pressure only warn about them (the "Protected" event, once per episode) unless the tool runs away: its terminal is over twice the limit, or has been over the limit for 15 minutes. Settings › Processes lists them. The user's `protect` names add to them and are never ended.
- A grace period (10 s, `graceSeconds`, no control in Settings) between asking a process to stop and killing it, and a list of protected program names.
- Stored as `memoryGuard`, `perTerminalMb`, `totalMb`, `graceSeconds` and `protect` in the plugin's settings. A value out of range reads as its default. A state file that still holds the retired host setting `terminal-memory` (wire member 34) has its values copied once into the plugin's settings when it loads; a value the plugin already holds wins, and the old key leaves the file.

Escalation, never silent. Each terminal is in one of four states.

1. Ok. Below 80% of its limit nothing is said.
2. Warned. From 80% of the limit the terminal gets a warning naming it and its largest process ("Terminal in app uses 7.9 GB of 8 GB:
   node"), once per crossing: the warning clears only below 70%, so a program hovering near the line does not repeat itself.
3. Terminating. Above the limit the guard sends a stop request (SIGTERM; on Windows a close request) to the single largest process
   below the shell (see Which process) and says "Memory guard stopped node (pid 4242, 9.2 GB): this terminal used 9.5 GB, over its
   limit of 8 GB". The process has the grace period.
   If it is gone and the terminal is under the limit, the terminal is Ok again.
4. Killing. After the grace period a process still running is killed (SIGKILL, on Windows terminated). On the next sample, if the terminal
   is still over its limit, everything below the shell except protected programs and agents is killed, children first, and the terminal
   says so. An agent is killed here only when it alone is over the limit.

The shell and its PTY always survive, so the user keeps the terminal and its scrollback. Nothing the guard says is written into the
terminal's output: a line there lands inside the program's screen (an agent's interface, even its input line) and is painted over or
mistaken for the program's own. Instead every step shows in the terminal tab's banner row above the surface, the same row the resume
offer of a revived agent uses ("Memory guard stopped VBCSCompiler (pid 79503, 2.3 GB): the system was under memory pressure"), with a
cross to dismiss it. Several steps before a dismissal collapse into one banner, "Memory guard stopped 3 processes in this terminal. Latest:
…" (only stops and kills count; warnings show but do not), whose button lists them all (the newest 20; the count keeps the rest); the line's tooltip lists them too. A dismissal hides the
banner for every client of the host, and the guard's next step shows it again, counting from one. A dismissal names the newest step
its client showed, so a step that arrived meanwhile stays. The banner is host state, not terminal output (`HostState.GuardNotices`,
never persisted): desktop, remote, browser and Android clients all show it, a client that attaches later sees it, and it ends with its
terminal. Each step is also sent to the host's clients as a notification ("tereditor memory guard: stopped node … because …. To keep it running, add node to Protected processes in Settings > Processes.") and kept in
a short list of recent events that the Processes pane shows with each terminal's memory against its limit. Every line names the
process, its pid, its memory and the reason, so the user can tell the guard ended it and not a crash. Program notifications switched off
in Settings silence the desktop notification but not the banner or the Processes pane.

Every step is also appended, as one JSON line (time, kind, terminal name, workspace, the event text), to `~/.tereditor/logs/memory-guard.log` (about 256 KB, then moved to `.1`, one copy kept; written on the guard's own thread, never throws). The in-memory list holds 50 events and goes with
the guard's switch, a restart and the terminal; the file does not, so `IProcessHost.MemoryGuardReport` (the Processes plugin's read-only `processes_status` MCP tool) can answer after the fact why a build in a terminal died with exit 143 or 137: guard on or off, the effective limits, each terminal of the
host against its limit with its state and largest program, and the newest 50 events from the file. It names only terminals tereditor started and carries no command line or environment.

Which process. The largest one is chosen, never the shell. A recognized agent (Claude Code, Codex, omp, Pi, goose) is what the user is working
with, so when it is the largest the guard ends its heaviest subprocess instead (a build, a test run, a language server it started), then,
when it has none, the heaviest other program in the terminal. The agent itself is ended only as a last resort: when it alone is over
the per-terminal limit, so no subprocess could bring the terminal back under; then it gets the stop request and the grace period first. An agent under that limit with
nothing else to end is only warned about, once, whatever the reason (also the total limit and system pressure). Agents are recognized by
name and by executable path against the one list of agent executables the Processes pane also uses (`claude`, `codex`, `omp`, `pi`, and
`goose`, the ACP registry's agent that ships its own binary; Pi and ACP chats run as host children, not in a terminal, so the guard never
sees them). The path matters because a native Claude Code runs as a binary named after its version (`…/claude/versions/2.1.3`); an agent
started through a generic runtime (an npm install runs as `node`, an ACP adapter under `bun` or `python`) is not recognized. A protected program is never ended: if it is the largest,
the terminal is only warned, once.
Before the kill the guard checks the process is still the one it sampled (same start and name), so a reused pid is never hit.

What the guard cannot do, honestly.

- It samples. A program that allocates gigabytes between two samples overshoots the limit by that much before the guard sees it, and
  the stop request then takes the grace period. The limits stop runaway growth, not a single enormous allocation; a machine that
  runs out of memory inside one interval is beyond it.
- It sees processes through parent links, the shell's session and its controlling terminal. A process that detached from all three
  (a daemon that started its own session) is not counted and cannot be ended by the guard.
- A hard per-process or per-terminal limit needs operating-system support, which the guard does not use. Windows Job Objects can enforce
  one (a job memory limit on the terminal's process tree), and Linux can with a cgroup v2 memory limit when the user's cgroup is
  delegated; both would make the system itself deny the allocation instead of the guard reacting afterwards. Neither is wired in. macOS has no equivalent.
- The Windows implementation (toolhelp snapshot, working set, a close request then termination) is not exercised by the local checks;
  only CI covers it.
- Memory counted is what the system charges the process, not what the program thinks it uses; shared memory is counted once per process that maps it on Linux.

## Exit

- Ghostty's default (`wait-after-command = false`, Surface.zig `childExited`) closes a surface when its
  command exits, whatever the code, unless the run was abnormal: at most `abnormal-command-exit-runtime`
  (250 ms), with any code on macOS and only a non-zero one elsewhere; Ghostty then keeps the surface to
  show the failure. The host follows it: when a cataloged session's process exits, it closes the tab as
  `CloseAsync` does (catalog, recording and session go, every client's tab follows the catalog) unless the
  host setting `TerminalKeepAfterExit` is on or the exit was abnormal. Runtime counts from the attach that
  started the shell. A shell that fails to start never had a session and keeps its tab with Retry.
- The service takes the setting as a delegate from its composer (app and remote host); without one it
  keeps every exited tab, as a host that predates the setting did.
- `TerminalExitChecks.cs` covers the default close for code 0 and non-zero, keeping, persistence, the wire
  and the abnormal rule; `SharedTerminalsE2E` covers the close across two clients, focus and Retry.

## Replay

- The snapshot size is the host setting `TerminalReplayKb` (0–1024 KiB, default 64), read when a shell
  starts, so a change applies to terminals opened afterwards. Zero keeps no snapshot: a fresh view shows
  an empty screen over the live shell. The service takes the size as a delegate from its composer and has
  no dependency on the state store; without one it uses 64 KiB.
- A fresh view receives a bounded snapshot of the main screen: raw bytes, never the alternate
  screen (tracked as a stream, since a switch can split across reads), never a mode sequence itself,
  preceded by a reset and the last observed private modes other than mouse tracking. Resize events are
  never replayed. While the shell is live and a full-screen program is still on the alternate screen, the
  snapshot is followed by that screen's mode, its separately retained live output, and the program's
  mouse and alternate-scroll modes (1000, 1002, 1003, 1006, 1007), so a reattached view keeps wheel and pointer input. They never enter the
  snapshot itself, and leaving the alternate screen forgets them: a later view must not inherit an exited
  program's mouse tracking. Live alternate output obeys the same configured replay byte bound, drops
  historical queries, and is discarded on leaving that screen; it is never persisted or revived into a new
  shell. This is bounded byte replay, not an unbounded VT screen model: very long incremental sessions
  can outlive retained history. Watching never triggers a resize/redraw or input in the holder.
- Saved-screen snapshots omit cursor/status, device, keyboard, color, mode, geometry and capability
  queries, and every Kitty graphics command the terminal would answer (all but `q=2`): an agent's
  `a=q` probe replayed into a revived tab once typed `ESC _ Gi=31;OK ESC \` ahead of the resume
  command, which zsh read as insert-last-word plus junk. Repainting historical output must not send their replies into a new shell or corrupt its
  editable agent-resume command. The same filtering covers old recordings loaded from disk and both
  local/remote renderers. Incomplete trailing control sequences wait for a later complete snapshot;
  ordinary text, styles, titles and links remain. Live output and exact-offset resume bytes are unchanged.
- A resuming client receives exactly the bytes after its position while the 1 MiB resume window still
  holds them, else a fresh snapshot. Replay and the switch to live output happen under the output lock,
  so every byte reaches an attachment exactly once.
- Grid updates are change-only. A fresh view on an unchanged grid still needs the foreground program to
  repaint, and resizing to the same size sends no SIGWINCH, so attach narrows the grid by one column and
  restores it 50 ms later — not in the same tick, which a full-screen program would observe as no change
  and repaint incrementally over a stale buffer. The restore is skipped when the shell exited or a real
  resize landed meanwhile.

## Catalog

- Which terminals exist is shared state, keyed by workspace root and a client-minted tab key; the session
  behind a tab is `TerminalTab.SessionFor(root, key)`, the same for every client. Output stays addressed
  to one attachment; the catalog and terminal signals are the only terminal state that is broadcast.
- Reservation and attachment are separate. `ReserveAsync` records a tab without starting anything and is
  idempotent, its title included. Attach remains the only way a shell is born and does not touch the
  catalog, so a client reserves a tab before it shows one; a session no tab names is allowed (the relay,
  checks) and simply is not shared. Upstream's attach also adds an unknown tab; here that would let a
  client that missed a close resurrect the tab.
- A change is validated and applied, saved, then published. A reservation that cannot be saved is undone
  and reaches nobody; a removal that cannot be saved still takes effect and is reported through
  `LastError`.
- Bounds: at most 256 tabs per workspace, a key of 1–500 characters and a title of 1–1000. Loading
  truncates an oversized workspace, drops invalid or duplicate keys and repairs an invalid title to
  "Terminal"; a corrupt file starts empty.
- The initial terminal is optional and supplied by the client. `OpenWorkspaceAsync` on a workspace the host has not
  heard of records the client's tabs, keeping an empty list when it brings none; a known
  workspace only gains tabs it lacks and never that key again, so closing the initial terminal is final
  for every client. A workspace whose terminals were all closed stays known and empty. This replaces
  upstream's pending marker: the workspace record's `InitialTerminalPending` exists but the catalog does not
  consume it ([Workspaces.SPEC.md](Workspaces.SPEC.md)). It also lets a client that predates the catalog bring
  its existing tabs.
- Every change returns the complete snapshot it produced, and `WatchAsync` yields the current one and then
  each later one, keeping only the latest for a slow watcher.
- `CloseTabForUndoAsync` (the remote request's `Undoable` flag) is a user's close of a live tab: the tab
  leaves the catalog and every client sees it gone, but its live shell keeps running, detached, for the
  host setting `TerminalUndoCloseSeconds` (default 5, Ghostty's `undo-timeout`; 0–600, zero disables). Each
  close has its own timer, started before the tab leaves the catalog, so no watcher sees the tab gone while its
  session is not yet waiting for undo. Reserving the same tab within it restores it with the same session; afterwards
  the shell ends as `CloseTabAsync` ends it. An exited shell, a timeout of zero, an implementation without
  undo (the interface default, a memory catalog) or a host that predates the flag close outright. A tab still
  waiting for undo is ended, not saved for revival, when the host stops; a workspace removal ends it too. Expiry takes
  the session out in the same step that decides it, so a tab restored then starts a new shell instead of joining one
  about to end. That tab's new shell waits until the expiry has reported the session
  closed (the plugin runtime then forgets its agent record and title), so a restore is either complete (inside the
  window: same shell, record and title) or a fresh tab; the report never lands on the new shell. Every end of a session
  works this way (a plain close, a shell exit, a workspace or project close), and a start also waits for the old shell to
  stop, up to its kill grace. A missing folder fails an attach before any hook runs. `threading-races` case
  `undo-expiry-forgets-restored-tab`.
  With close-on-exit wired (`keepAfterExit`), a shell that exits while its tab waits for undo ends at once,
  whatever the setting or the abnormal rule, so undo never returns a finished program; a tab closed by its
  shell's exit leaves the catalog through `CloseAsync`, never `CloseTabForUndoAsync`, so it is not undoable.
  `TerminalUndoCloseChecks.cs` covers restore with output written meanwhile, expiry, zero and host stop,
  locally and through a real WebSocket RPC host.
- `CloseTabAsync` removes the tab and ends its shell; `CloseAsync` by session id does the same for the tab
  that session belongs to. `CloseWorkspaceAsync` forgets the workspace and ends every shell started in
  that folder, cataloged or not, with their recordings. The composition root calls it when
  `HostStateStore.WorkspaceRemoved` fires after a worktree removal.
- `TerminalCatalogChecks.cs` covers all of this locally and through a real WebSocket RPC host, including a worktree
  removed through the project host.

## Terminal signals

Ghostty's apprt actions `progress_report`, `desktop_notification` and `ring_bell`, read by the host so every renderer
and every client sees them. `TerminalSignalParser` scans each session's live output on its read pump (never a
replay or recording), keeping escape state across reads: OSC 9;4;state[;percent] (states 0–4, percent clamped to
0–100), OSC 9;text other than a ConEmu command number (iTerm2), OSC 777;notify;title;body, OSC 99 (kitty's basic
subset: title and body payloads, base64 `e=1`, chunks joined by `i=` until `d` is not 0, urgency read and not
shown; queries, icons, buttons, sounds and close are ignored and nothing is answered), and BEL outside OSC, DCS, SOS,
PM and APC strings, at most one per 100 ms as in Ghostty. A full reset (RIS) removes the progress, as Ghostty's does.
Bytes still reach clients unchanged; an OSC over 4 KiB is dropped.

`TerminalSignalHub` keeps the progress of every session and fans signals out through `WatchSignalsAsync` on the
catalog service: a new watcher receives every current progress first, then each signal, and a slow watcher loses
its oldest (1024 queued). A progress with no further report for 15 s is removed (Ghostty's macOS surface timer), as
is a session's when its shell's output ends or it closes. Remote clients receive the same stream over
`ITerminalCatalogRpc.WatchSignalsAsync`; a host that predates it answers Unimplemented and the client shows no
signals. `MemoryTerminalCatalog` has no shells and reports `NotSupportedException`. `--terminals` and
`--terminal-signals` check parsing, the timeout, local and remote delivery and exit.

## Program titles

- The host follows OSC 0 and OSC 2 (BEL or ST terminated) in each tab's output as it records it, with a bounded
  scanner that survives chunk boundaries; OSC 1, an over-long (4 KiB) or canceled sequence and every other OSC are
  ignored. A leading status glyph followed by whitespace (Claude Code's `✳`, its spinner frames `◐ ◑ ✻ ✽ ✶ ✢ ·` and
  braille U+2800–U+28FF) is dropped so every client shows the bare title; a glyph elsewhere, or one not followed by
  whitespace, stays, and user renames and `set_title` are never touched. Control characters become spaces and the title is cut to the catalog's 1000-character bound.
- Programs retitle often (Claude Code animates its title while it works), so a tab's latest title is published at most
  once a second and only when it changed. Publishing is `SetTerminalTitle` with the program source: it is the weakest
  title (user rename > `set_title` > program, [HostState.SPEC.md](HostState.SPEC.md)), lives only in memory and reaches
  every client through the ordinary state broadcast. An empty title clears the program's title; a title that arrives
  after its session closed is dropped. Sessions without a tab key (relay, checks) are not followed.
- `--terminals` checks the scanner and, through local and remote adapters, that a shell's title reaches the client,
  that clearing works, that a status glyph leaves a program title but not a user rename, and the precedence over agent and user titles.

## Backpressure

- Delivery is pull-driven end to end: the read pump hands chunks to the session through a bounded queue
  and blocks when it is full, so the kernel holds the program back; the WebSocket RPC call writes one chunk, awaits
  the transport's flow control and only then takes the next. There is no drain latch to miss, which is why
  upstream's WebSocket latch and one-second buffered-byte reconciler have no counterpart.
- A reader coalesces already queued, contiguous output up to 128 KiB before yielding it. This reduces
  framing and browser thread transitions without waiting for more output. Resizes and watcher
  resynchronizations remain ordered boundaries; the position describes the last byte in the batch.
- Output buffers are pooled. The read pump reads into one reused buffer per session and copies each read
  once into a right-sized `ArrayPool` array, a reference-counted chunk. The recorder parses it in place and
  copies it into its resume ring and snapshot buffers; every attachment that queues the chunk
  holds a reference and releases it once its reader moves past it or delivery drops it. A reader batches
  into one pooled buffer of its own. So a chunk `ITerminalSession.ReadAsync` yields is valid only until the
  reader asks for the next; a reader that keeps bytes longer (the Skia view's queue, the RPC message)
  copies them. `--pty-output-allocations [seconds] [remote]` streams two shells at a fixed rate and fails
  when the embedded host allocates more than 0.3 bytes per delivered byte (copying each chunk twice cost
  about 3; pooled, about 0.15).
- The resume ring grows with the output, from 16 KiB in powers of two up to the resume window (1 MiB), so a quiet
  shell holds a few KiB instead of 1 MiB; until it first wraps its bytes are contiguous, so growing is one copy, and from
  then on it is the fixed ring (`TerminalRecorder`; `terminal-host` checks every resume position across growth and wrap).
- An attachment whose reader stops reading keeps at most the resume window (1 MiB) queued. Beyond that the
  holder pauses the PTY read pump until space is available, preserving every byte. Detach, takeover and
  explicit close release a stalled pump; it never waits while holding the terminal output lock.
- An RPC connection sends a heartbeat every 15 s (`RpcPeer`; the remote terminal adapter can set the interval)
  and fails when nothing answered for three intervals. A connection that stays open but carries nothing (a
  slept machine, a dropped route) fails within that time and the session reconnects and resumes from its position; the attachment it left behind is displaced
  by the resume and was bounded meanwhile.
- `TerminalBackpressureChecks.cs` floods a session nobody reads, locally and remotely, and stalls a proxied
  connection without closing it.

## Terminal programs

- A creating attach may name a program (`TerminalAttachRequest.Program`, carried over RPC), and a revive
  hook may return its prefill as one (`TerminalPrefill.Program`); the request's wins. On POSIX the shell
  is started as `<shell> -l -i -c <script>` (the macOS trampoline keeps `-l`; Linux keeps the `-` argv0),
  so PATH and every rc file apply as at a prompt and the program line keeps the shell's syntax. The script
  (`TerminalProgram`) runs the program, prints `[exited with status N]` for a non-zero status, then
  `exec`s `<shell> -i`: an interactive, non-login shell in the same directory that inherits the login
  shell's environment without running the profile twice (macOS `path_helper` would reorder PATH again).
  fish gets the same script in its own syntax; every other shell is treated as POSIX.
- Nothing is typed for a program: the creating attachment carries no prefill, and an attach that joins a
  running session ignores its program. A revived program's terminal replays the recorded screen first,
  then the program's own output.
- Windows keeps the typed policy: a requested program is handed to the client as a submitted prefill, a
  revive hook's program as the non-submitted offer it would otherwise be.
- `TerminalHostChecks` covers a program locally and remotely (no typed line, status, shell in its
  directory, no rerun on join) and a program revival over a recorded screen.

## Revival

- With a recordings directory, `DisposeAsync` saves the snapshot of every session, exited ones included,
  and every recording still pending, before ending the shells. Writes are atomic (temporary file, then
  rename) and best effort. At start only the names are listed: an empty recording, one over 1 MiB (the largest
  replay size) plus the mode preamble, one with an unreadable name and all but the newest 256 are deleted.
  A recording's bytes are read when its session attaches, outside the service lock, so screens nobody reopens
  cost no memory.
- An attach that is canceled or fails while the revival is prepared lets go of what it took: the shell keeps running
  with no holder, so its output drains into the recording and the next attach, yielding or not, holds it.
- Listed recordings wait in a pending set. The first attach of a session id reads its file, starts a new shell and only
  then consumes the entry: `TerminalRecorder.Restore` re-parses the bytes like live output, so modes are
  tracked again rather than copied and the alternate screen and mouse modes stay absent. The attach reports
  `Created` and replays the old picture (queries filtered as under Replay); no redraw nudge runs. A failed spawn
  keeps the pending recording.
- Revival is keyed to the catalog. Membership is on disk after every change, so an unclean exit gives back
  the right tabs with blank screens. On start, once a catalog file exists, a recording that no cataloged
  tab names is deleted rather than left for the cap to evict; a directory that never had a catalog keeps
  every recording until its clients have brought their tabs.
- `CloseAsync` drops the pending entry and deletes the file. Without a recordings directory nothing is
  persisted. The local app uses `<profile>/terminals`; a remote host uses `<state directory>/terminals`
  and none without a state directory.
- Checks cover local and remote (stopped and restarted host) revival, close, failed spawn then retry,
  alternate screen and mouse hygiene, corrupt, oversized and surplus files, and the recorder round trip.
- `TerminalReplayChecks.cs` covers the replay size: validation, clamping, zero, a larger size locally and
  through a remote host, and a large screen surviving a host restart.
- `TerminalQueryReplayChecks.cs` covers historical query filtering, split reads and live replies.
- `TerminalLimitChecks.cs` covers refused grids on attach and resize and the start guidance, locally and
  through a real WebSocket RPC host.

## Bounded child runner

`ChildProcess.RunAsync` is the one way Core runs a prompt-free child (Git and `gh`).

- On POSIX the child is spawned with `posix_spawn` as the leader of a new session, with standard input
  on `/dev/null` and both output streams piped. One thread owns it from spawn to reap, so both streams
  are read from the first byte and neither can fill and stall the child.
- Completion is the child's exit (`waitpid`), not the end of its pipes. After the exit the pipes get a
  250 ms drain grace, so a grandchild that keeps them open costs that much and never turns a success into
  a timeout; a successful child's descendants are left running.
- The budget is clamped to zero through 2^31-1 ms. Expiry and cancellation send SIGKILL to the child's
  process group, and nothing is killed otherwise. Expiry throws `ExpiredException` (a `TimeoutException`)
  with the time waited and whatever the child wrote to standard error; cancellation throws
  `OperationCanceledException`.
- The environment is read at each spawn with the caller's overrides applied (null removes a variable),
  and the program is resolved against that `PATH`, so an environment repaired after startup reaches every
  later child. A bare name is found with `ExecutableSearch` (absolute entries only); one missing while the host is still
  resolving the login shell's `PATH` waits for that first ([Host core](SPEC.md)). A program that is missing or cannot
  start throws `Win32Exception`.
- Standard output is returned as bytes and decoded as UTF-8 on request; standard error is text.
- Windows has no session to detach from: the same contract runs over `System.Diagnostics.Process`, with
  the process tree standing in for the group.
- `-- --process` checks exit status and both streams, opaque and multi-megabyte output, a grandchild
  holding the pipes, the own-session leader with no terminal, group kill on expiry and on cancellation,
  the live environment and overrides, a missing program, a clamped budget, and Git's prompt-free
  environment and three timeout messages.

## Not built

- An accepted-input activity signal carrying the owning workspace to the host lifecycle. Input that
  actually reaches the PTY counts; displaced, exited or otherwise ignored writes must not reactivate
  a workspace ([Workspaces.SPEC.md](Workspaces.SPEC.md) owns the lifecycle).
- A Settings shell picker. The shell is chosen automatically (see Decisions and Windows processes).
- A streaming variant of the bounded child runner that relays output while the child runs, closing the
  stream only after a zero exit and failing it after a nonzero exit, expiry or failed launch, so a
  truncated relay is never mistaken for a complete one, and canceling it kills the child. Nothing here
  streams a child's output yet; it belongs with the streamed byte route ([Git.SPEC.md](Git.SPEC.md)).

## File references in terminal output

`FindFileLinksAsync` scans a bounded text (at most 16,384 characters: a hovered line or the visible viewport)
on a worker with a character scanner (`TerminalFileLinks`, after the approach of
[IntelliJ's terminal filters at bf3ace2df](https://github.com/JetBrains/intellij-community/tree/bf3ace2df/plugins/terminal/backend/src/com/intellij/terminal/backend/hyperlinks/filter),
without a regex path matcher) and checks each candidate on the host's filesystem. Parsing never invokes the
shell or searches recursively.

- Accepted forms: absolute paths, `~/` paths (the host's home), local `file://` URLs, relative paths and bare
  names, each optionally followed by `:line`, `:line:column`, `:start-end` (the start is the target) or
  `: (line, column)`. HTTP(S) URLs are skipped. Spaces in absolute paths keep the longest existing candidate;
  prose punctuation is left out of the span.
- Relative names resolve first against the absolute directories named earlier in the same text (the last
  four, most recent first, files only), then against the directory the shell last reported (OSC 7, see
  Decisions), then the shell process's own (Darwin process info or Linux `/proc`, so a foreground agent does
  not change it), then on POSIX the launch directory. Windows without a report links absolute paths only.
- The result carries UTF-16 spans, absolute paths, one-based line/column and whether the target is a
  directory, through both adapters; which directories to show is the client's choice. Unknown sessions
  yield no links.
Exact files found for a session are admitted for document reading and saving in its workspace,
including files outside it; unrelated paths retain the ordinary containment checks.
Those external-file admissions expire when the terminal session closes or the host stops.

The terminal service accepts PNG clipboard uploads (up to 16 MiB) for an existing session and writes a unique
file under the host profile clipboard directory with private permissions. The response is a host path;
browser-local files are never offered to host shells.

## Windows verification scope

Cross-compilation checks Windows imports, PowerShell parsing, quoting, path/profile and Git fixtures, but is not
runtime proof. The packaged `--windows` run is: CI runs it for x64 on every push and for ARM64 in the nightly, covering
ConPTY, the Recycle Bin, the native editor and Skia without a real window. It does not cover clipboard, IME, editor or
desktop client use by hand (open in [STATUS.md](../../STATUS.md#not-tried-yet)).

The Windows runtime check's intermittent `RESUMED_<pid>` miss has no proven cause. Both passing and failing CI
runs show the shared RPC connection ending when the first session is disposed, so the drop alone is not the
fault. On failure the check appends a timeline (session events plus `RpcPeer.Ended` reports naming each abnormally
ended connection and why) and the resumed session's byte count to its message; success stays quiet.
