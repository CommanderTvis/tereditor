# tereditor instructions

C# solution (`Tereditor.slnx`): Avalonia workbench over a transport-independent host, with builtin plugins. Detail on demand: `website/docs/content/develop/` (the developer documentation as XML: `setup.xml` what the repo provisions versus what the machine needs, `code.xml` project map and workbench partials, `change.xml` host-change layers and state, `checks.xml` check modes, `build.xml` builds and artifacts), `scripts/README.md`, `STATUS.md`, `context-log.md` (latest entries for continuation state), `gotchas.md` if present.

## Hard rules

- Flaky checks are not tolerated. A check that fails once is a bug in the check or the code: investigate the first failure and fix the root cause. Never rerun CI to get green, add retries, sleeps or skip lists, or call a failure a known flake.
- Never push unless the user asks. Preserve the commit-signing presence check; do not change Git configuration to work around a concurrent operation.
- CI babysitting. Every agent that pushes, or causes pushes or workflow dispatches (`ci.yml`, nightly, any workflow), MUST watch every run they trigger until all jobs finish. A push is not done until CI is green.
  - Poll with `gh run list` / `gh run view --json`, sleeping at least 60s between polls (Monitor or ScheduleWakeup, never a busy loop).
  - Read failures with `gh run view --job <id> --log-failed`, filtered by grep; never dump whole logs.
  - Diagnose, fix, and re-push or re-dispatch, but only where the user's push permission covers it.
  - If still red, report exactly what and why (flaky/infra versus regression).
  - Report final run URLs and job conclusions.
  - Dependabot runs are excluded unless the push changed dependency locks.
- Inspect Git status before editing; leave other tasks' changes alone.
- Commit messages are short: one subject line of at most 72 characters in the form `Area: what changed for the user` (imperative or plain statement, for example `Rail: pinned projects sit on top`). No body by default; add one only for a non-obvious why, at most three short lines, and never a list of files, checks, symbols or verification steps (the diff and CI carry those). Write it so someone who did not see the work understands the change from the subject alone; no jargon of the session (workspace numbers, agent names, "per the brief"). The attribution trailers the task gives stay.
- Reference related GitHub issues in commit messages (`#46`, `Refs #46`), but never with a closing keyword (`Fixes`, `Closes`, `Resolves` and their variants): the user closes issues.
- Reuse the prepared workspace. For isolation use the tereditor `workspace_create` tool and work in its path (it does not switch the terminal). `workspace_delete` only workspaces you created, after preserving their work; keep Default, others' workspaces and workspaces with active agents. New workspaces clone the git-ignored paths in `.tereditor/workspace.toml` (schema: `WorkspaceClone.Rules` in `src/Tereditor.Host.Core/WorkspaceClone.cs`); add an entry only for per-checkout output worth cloning. Build caches never live in the checkout (no `.tools`): they go under the machine-wide `TEREDITOR_CACHE_DIR` (`mise.toml`), keyed by their inputs and written atomically or under a lock, since every worktree shares them (`scripts/README.md`).
- The UI thread never waits and does no Git, process, network or filesystem work, at startup or after (status, diffs, branches, worktrees, fetch, clone, spec indexing, plugin requests, profile reads). The embedded host is in-process, so awaiting a local adapter runs Core on the caller's thread until its first real async step: wrap such calls in `Task.Run` or make the adapter hop. No `.Result`, `.Wait()`, `GetAwaiter().GetResult()`, `Thread.Sleep`, `WaitForExit`, or a `lock` held across I/O. Return to the dispatcher only to apply results, after checking they still belong to the current workspace and were not superseded or canceled. Long operations show progress and are cancellable. Handlers, constructors and `Build*`/render methods read in-memory state only.
- Do not run the C# files in `scripts/tasks` directly; use `scripts/mise run <task>` (`scripts/mise tasks` lists them).
- The project has no specs: code is the source of truth. An invariant the code cannot show (why, ordering, threading, security, facts about external programs) lives in a short comment or doc comment at the symbol it protects; update it with the code. Do not add `SPEC.md` files. Keep the host independent of the UI; remoteness is an adapter choice, never a mandatory local daemon. No UI dependency in host projects.
- Keep user state in `~/.tereditor`, not project directories. Shareable project config is the exception: the project's `.tereditor/` as TOML (`language.toml`, `instructions.toml`; each parsing type in `src/Tereditor.Host.Core` documents its schema).
- Keep settings, presets, workspace labels, project list/recents and workspace lifecycle in host state (`IHostStateService`): change them through the host and update the UI on broadcast (`HostSync.cs`), never by writing a local copy.
- Static UI layouts, styles and templates go in compiled `.axaml`; dynamic docking and host/interaction wiring go in C#. Edit authored design sources (`src/Tereditor.UI/Rendering/Design`), not generated C#.
- Shared UI sources must compile for Android and Browser: desktop-only code goes under `#if !ANDROID && !BROWSER` or in files those projects exclude (see `website/docs/content/develop/code.xml`).
- Codex and Claude Code terminal integrations are in scope, so are chat modes over Claude Code's stream-json, Pi's RPC mode and the Agent Client Protocol (ACP, early support), sharing one chat view (no other embedded AI chat UI); Pi has early support (its side pane reads Pi's files and runs `pi install|remove`; a pinned Pi can be downloaded through the Runtimes plugin) and omp basic (early) support (a pinned omp can be downloaded and run on the Runtimes plugin's Bun the same way), and Model providers keeps their API keys. Every agent's Account tab names the model provider it runs under.

- All agent UIs look and behave the same: Claude Code is the reference. The same thing (usage bars, account rows, settings, capabilities, buttons) uses the same shared control with the same layout and wording in every agent's pane, never a look of its own. Usage and similar readings load by themselves; no agent asks for a button press that Claude Code does not.

## User-facing text

- Anything a user reads in the app (toasts, labels, errors, settings text, README and docs prose) uses simple grammar: short sentences, plain words, active voice.
- Use American English (AmE) spelling everywhere: color, behavior, favorite, center, gray, canceled, customize, organization. Code identifiers, settings keys and wire fields keep whatever they already are.
- Menu items (context menus, plugin-contributed items included) end with an ellipsis (`…`, one character) when their action opens a popup before it can finish: a dialog, prompt, confirmation, modal or floating card asking for input, or a system file or folder picker. Judge by what the handler does. No ellipsis when the action finishes at once, opens a document, pane or window, opens a web link, renames inline, opens a submenu, or shows a popup only sometimes. The same command keeps the same label in every menu. An item that moves files to the trash says "Move to Trash" (also on Windows); one that deletes for good says "Delete".
- Use em dashes and semicolons sparingly. Prefer a full stop or a colon. Do not join a notification title and its message with a dash.

## Build, format, check

- Toolchains come from mise (`scripts/mise`), installed on first use into mise's own data directory, which all worktrees share; there is no bootstrap step. `dotnet` below is the pinned SDK on PATH: a tereditor terminal gets it from the mise plugin, elsewhere prefix `scripts/mise x --`. `scripts/tool <name>` prints where a pinned tool lives. `global.json` must name the version `mise.toml` pins.
- Build (compiler and warnings-as-errors gate; also builds native libraries whose inputs changed): `scripts/mise run build`.
- Threading gates fail every build of `src/`: blocking task waits and `Thread.Sleep`, `ContinueWith` or `StartNew` without a scheduler, `async void` outside event handlers. An allowed site states its reason; rules and forms: `src/Tereditor.Analyzers`.
- Packages: nuget.org only (`nuget.config`; `scripts/README.md`, NuGet packages). Locked restore; each project's `packages.lock.json` is committed (Android and Browser are not locked). Change packages with `scripts/mise run restore:update`; versions are pinned in `Directory.Packages.props`.
- Format touched files: `dotnet format Tereditor.slnx --no-restore --include <files>`, then verify the whole solution with `scripts/mise run format` before committing: a scoped `--include` verify misses whitespace and final-newline errors that CI (whole-solution `--verify-no-changes`) reports. Style comes from the checked-in `.editorconfig`.
- Checks: `dotnet run --project tests/Tereditor.Checks -c Release [-- <mode>]`. Mode list: `website/docs/content/develop/checks.xml`; add a mode in `tests/Tereditor.Checks/Program.cs` when a change has none.
- Browser WASM and Android build separately from `Tereditor.slnx` (`scripts/mise run browser`, `scripts/mise run android`).
- A build target of a project that has a `.csproj` in its directory runs file-based scripts with `dotnet run --file <script>`, never `dotnet run <script>`: the latter runs the project itself, which re-enters the target without end (`website/docs/content/develop/build.xml`, Memory).
- Agents never run `scripts/mise run native` and never launch the app: that task is the user's own NativeAOT build, it bypasses the `queue-heavy` compile queue and needs several GB.
- Documentation-only edits need whitespace and path verification, not a build or the gate.
- A UI (headless Avalonia) check never runs inside an async check that `Program.cs` blocks on with `GetResult()`: Avalonia installs its own synchronization context, so later awaits wait on a dispatcher nobody pumps and the run hangs. Call UI checks from the mode's branch in `Program.cs`, after the headless setup.
- A build or tool that dies with exit 143 was sent SIGTERM; the terminal memory guard is one possible sender (`processes_status` MCP tool, `~/.tereditor/logs/memory-guard.log`). Check there before retrying.
- Report only checks actually run; name anything blocked.

## Verification budget

- Iterating: run only the focused mode for what changed, and format-check touched files.
- Run the full suite (argument-free) once per batch of related changes, after focused modes pass; never after each small fix or "to see what breaks". Never rerun tests on a byte-identical slice, including after a rebase.
- The suite runs from build output: never build, format, check out or rebase in a tree whose suite is running. Run long suites from a separate workspace; check `pgrep -fl Tereditor.Checks` first and identify each process's checkout.
- A failure ends the run: fix the cause, rerun its focused mode, then do one full run.
- After rewriting commits, verify the final tip only (Release build plus full suite).
- Fixture Git repos run unsigned under `IsolatedGit.ForProcess`; a signing prompt during checks is a harness bug, not a reason to wait.

## Scratch files

- Put temporary files in the agent scratchpad or the OS temp directory (a task-specific subdirectory, removed when the task ends, including after failed checks); never in the checkout. The checks do this themselves via `CheckRoot` (`TEREDITOR_CHECKS_ROOT`, `TEREDITOR_CHECKS_KEEP=1`). `.bench` (git-ignored) holds only tiny persistent files such as `checks-last-run.txt`, which `--last-failed` needs. Keep no historical logs, captures, copied trees, build outputs, caches or archives. Never delete another active task's files.
- Record a short dated outcome per landed task in `context-log.md` (follow its header rules: about ten lines, prune old or superseded entries). Keep scratch evidence only if the user asks.

## Startup performance

Minimize launch-to-interactive-workspace time. Resolve only the identity needed for routing before mounting and restoring documents; load independent panel data progressively.

- Defer full Git snapshots, recursive scans, spec indexing, network requests, nonessential profile writes, hidden panels and inactive documents. Enumerate only files visible UI needs.
- Run blocking I/O and substantial parsing in the background. Async alone does not move work off the UI thread, and awaiting it before mounting still blocks startup.
- Release the project-switch gate before optional Git/indexing refreshes. Cancel superseded work; reject stale workspace results.
- Reuse the initial control tree, restore visible documents first, update only affected panel contents, and preserve dock chrome, tab instances, focus and pointer targets during deferred refreshes.
- Git or indexing failures must not block opening accessible files.
- Measure window creation, first presented frame and usable content separately; readiness logs do not prove presentation. Check the rendering backend and publish settings before tuning Skia/JIT/GC. Benchmark only when asked.
- Verify fresh and restored profiles, project-switch races, and usability during deferred loading.
