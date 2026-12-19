---
id: product-goal
type: goal-and-requirements
status: active
title: tereditor product contract
---

# tereditor product contract

tereditor is a workbench for desktop, Android and browsers: open a workspace, read its specs and files,
review changes, and run tools in terminals. A workspace keeps a task's files, branch and terminals
together.

The desktop app can host work on its own machine or connect to a remote host. Android and browser
clients connect to a remote host, where files, Git operations and terminal shells live. All clients
use the same host operations. See the [Android](src/Tereditor.Android/SPEC.md) and
[browser](src/Tereditor.Browser/SPEC.md) contracts.

```mermaid
flowchart LR
    Project[Open a project] --> Home[Project Home]
    Home --> Default[Work in the project folder]
    Home --> Task[Create a workspace for a task]
    Default --> Work[Read files and specs, review changes, use terminals]
    Task --> Work
```

Read this contract by activity:

- [Agents in scope](#agents-in-scope) names the coding agents and chat modes.
- [Files, projects and settings](#files-projects-and-settings) describe everyday work.
- [Git comparisons](#git-comparisons) explain what the change lists measure.
- [Terminals](#terminals) describe shell ownership, reconnects and closing behavior.
- [Layout](#layout-contract) and [shared state](#windows-and-shared-host-state) describe what moves or persists.
- [Markdown](#markdown) describes reading documents and diagrams.
- [Extensions](#runtime-and-managed-extensions) record runtime requirements and platform limits.

The [architecture overview](ARCHITECTURE.md) explains ownership and boundaries. Linked module specs
carry the detailed contracts; reading source code is not required to follow this document.

## Design reference

The default layout is the visual target. The code editor is a managed port of Scintilla drawn with Skia; tab,
toolbar and pane chrome needed for visual and docking fidelity remains in scope.
Keep the same C# host architecture; the app and the remote host ship as NativeAOT binaries.

## Agents in scope

Codex and Claude Code terminal integrations are in scope. So are chat modes over Claude Code's stream-json,
Pi's RPC mode and the Agent Client Protocol (ACP, early support), which share one chat view; there is no other
embedded AI chat UI. Pi has early support: its side pane reads Pi's files and runs `pi install|remove`, and a
pinned Pi can be downloaded through the Runtimes plugin. omp has basic (early) support: a pinned omp can be
downloaded and run on the Runtimes plugin's Bun. Model providers keeps the providers' API keys, and every
agent's Account tab names the model provider it runs under. Each integration is a builtin plugin; see
[agent plugins](docs/architecture/group-plugins-agents.md).

## Git comparisons

Choose the question first; the list, counts and opened diffs must all answer that same question.

```mermaid
flowchart TB
    Scope[Choose a comparison] --> Target[All changes against a target]
    Scope --> Uncommitted[Uncommitted changes]
    Scope --> Commit[One commit]
    Target --> Base[Merge base of target and HEAD to working content]
    Uncommitted --> Head[HEAD to working content]
    Commit --> Parent[First parent to selected commit]
```

### Comparison baseline

Explicit Git target comparisons measure the working tree from the merge base of
the target and HEAD, including staged, unstaged and untracked files. Snapshot
counts and opened diffs must use the same baseline; target-only commits must not
appear as local deletions. Unrelated histories fall back to the resolved target,
while invalid refs and failures resolving the comparison remain errors. Verify local and
WebSocket RPC parity using disposable clones of existing commits; no new commits or
benchmark runs are needed for these regression fixtures.

### Failures stay visible

A genuine plain folder may report that it is not a Git repository. Corrupt Git
metadata and probe/read failures must remain visible as errors, with Retry in
Changes. Git failure must not prevent opening accessible workspace files.

### Working changes and commit history

Uncommitted includes staged, unstaged and untracked files. Its diff measures the
current working content against HEAD, rather than only the index-to-working-tree
delta. All changes and Uncommitted keep separate diff tabs for the same path.
Each scope's file list and counts use that same range. Edits that cancel between
the index and working tree disappear from Uncommitted while remaining in Staged.
Changing scope and staging actions must refresh the selected range, with stale
responses rejected independently of the comparison target.
Commit snapshots and diffs compare the selected commit to its first parent;
without an available parent they show the commit's entire tree. Working edits
and untracked files never enter a commit scope. Invalid or unknown commit ids
remain errors. The commit picker must retain the independent comparison target.
Catalogs contain at most 200 commits in target-to-HEAD order, with
display-text sanitization. A selected commit uses a short SHA label and full
subject tooltip. Scope, target and commit selection belong to their workspace;
switching scopes preserves the target and switching worktrees restores selection.
Workspace Git target, scope and selected commit persist in the global profile.
Commit catalogs are reloaded from Git rather than persisted as stale derived data.
The host exposes commit listing independently of working-tree snapshots. Restoring
a commit selection must use that lightweight call, with direct local and WebSocket RPC
parity, cancellation and the same capped range and sanitized metadata. Index
failures must not prevent listing otherwise accessible commits.
Profiles without query state retain the default scope; malformed saved selections
must not prevent opening the workspace.

## Terminals

A terminal tab is a view of a host-owned shell. Switching workspace or closing a window does not
end that shell while the host keeps running. Closing the terminal tab does.

```mermaid
flowchart TB
    Shell[Host-owned shell] --> View[Attached terminal view]
    View -->|Close window or lose connection| Detached[Shell remains available]
    Detached -->|Attach again| View
    View -->|Close terminal tab| Ended[Shell ends]
    Shell -->|Natural exit or host stops| Ended
```

### Display and renderer choice

On macOS, Settings → Terminal chooses Metal (default) or Skia (fallback) rendering.
The Windows 10/11 and Linux desktop clients (x64 and ARM64) use Skia exclusively, with either an embedded
host or a remote host. Standalone Windows hosts use the same service interfaces.
Windows shells use ConPTY and a host-owned job object; see the host terminal contract. All
integrations live in the reusable `Ghostty.Avalonia` project, with no tereditor
dependency. Changing the renderer rebuilds attached views on their existing host
sessions and leaves displaced clients waiting for explicit Take it back.

The nightly prerelease publishes the macOS disk image, the Android APK and the Linux x64 AppImage; these three
gate the release, and a failed gate keeps the previous nightly release available. The Linux ARM64 AppImage, the
headless host archives and the unsigned Windows x64 and ARM64 ZIPs (each with the desktop client and standalone
host) attach when their jobs pass their packaged NativeAOT checks (`--linux`, `--windows`) and are listed as
missing otherwise.

The reusable library retains its NSView control for consumers and benchmarks.
tereditor does not instantiate or offer NSView rendering.

Metal texture tabs keep Ghostty's Metal renderer and import its completed
IOSurface textures into Avalonia's Skia compositor. Avalonia owns input, clipping
and overlays; no raw native terminal view is hosted in the window. The internal
platform view required by libghostty remains unparented. A native read lease preserves each
frame until GPU sampling finishes, with no export copy, snapshot copy or CPU readback. The app
prefers Avalonia's Metal backend; texture creation or drawing failure falls back to Skia on the same host session.
Fallback does not change the saved renderer preference.

Skia tabs use pinned libghostty-vt for emulation and input encoding and draw its
cells, cursor and selection through Avalonia's Skia compositor. They attach to
the host terminal service in-process; Avalonia handles input and clipboard.
The desktop native build supports macOS, Windows and Linux. Image protocols, hyperlink
activation, cross-cell ligatures and terminal accessibility text are not provided
by the Skia path.

### Local and remote connections

Shells belong to the host. The host PTY
(`posix_openpt`, `posix_spawn` of the user's login shell as a new session leader in
the worktree) reports output, exit status and whether a foreground process is
running; the host's session token is removed from shell environments. A tab's
session id derives from its workspace and tab id, and each window is a client.
Local Metal texture tabs use an in-process Ghostty I/O backend attached directly to
the app's PTY service, with no relay process, socket, serialization or RPC. Input,
output, resize, busy queries and close all stay in process; Skia fallback uses the
same direct service. Shells remain ordinary host-owned child processes.
A remote Metal texture tab runs the tereditor executable in `--terminal-relay`
mode as its child: the relay reads the endpoint, token, session and client from a
private one-use file named by an environment variable (never argv), puts its
terminal in raw mode, attaches over authenticated code-first WebSocket RPC streaming and
forwards SIGWINCH resizes to the remote host. The
relay reports the real exit code through a status file.

### Reconnect and takeover

Attaching replays recent output: a fresh view gets a bounded snapshot of the main
screen (never the alternate screen or a mode sequence, preceded by the observed
private modes other than mouse tracking) and nudges the foreground program to
redraw; a reconnecting client resumes from its last output position, so nothing is
shown twice. Replay and the switch to live output happen atomically. A lost
connection reconnects for up to 30 seconds; input typed before the loss is noticed
can be lost, as with ssh. Output reaches only the attached client. Attaching from
another window or client takes the session over and the previous one shows
"This terminal is open somewhere else" with Take it back; a displaced client's input
is ignored and its reconnects never take the session back. Closing a window or a
connection detaches; closing a tab ends the shell. Closing a project ends all its
workspace shells and releases cached document controls in every connected window;
saved tab layouts remain, and reopening starts fresh shells. A shell that exits while
detached keeps its final output and exit status for the next attach. Local shells
end when the app quits and remote shells when their host stops; restored tabs
start new shells after a restart.

### Opening, closing and clipboard

New workspaces start with no terminal. An explicit terminal or agent launch places its tab
in a workspace tab group listed in Projects. A shell that cannot start shows its reason and
Retry restarts that tab; an exited shell's tab says so. Closing a busy terminal asks first;
an idle tab closes immediately. Terminals remain independent and survive workspace switches
without a second shell. There is no bottom zone or bottom-toggle shortcut.

Terminal background and foreground follow the workbench's surface and text
colors, including live dark/light changes without restarting the shell. Command-V
pastes clipboard text, or saves PNG/TIFF clipboard images as distinct PNG files in
the active profile's `clipboard` directory and pastes a shell-quoted file path.
Saved images remain available after the terminal closes.

Acceptance requires live shell output and nonuniform pixels in Ghostty's
Metal-backed IOSurface, plus native keyboard input, resizing, retained sessions,
workspace isolation and disposal checks. Headless docking tests alone do not
establish terminal execution or GPU rendering.

## Runtime and managed extensions

Open-world managed extensibility is a product requirement, including on iOS:
extensions may contain C# assemblies and dependencies unknown when the app is
built or published. A predefined extension catalog or requiring every extension
to be compiled into the app does not satisfy this requirement. Extensions are
not limited to a small scripting language. Substantial interpretation overhead
is acceptable when required by the platform.

C# formatting follows the checked-in `.editorconfig` generated by the pinned SDK's
`dotnet new editorconfig` template. CI enforces it with
`dotnet format Tereditor.slnx --verify-no-changes --no-restore`.

The desktop app and the remote host ship as NativeAOT binaries with no runtime assembly loading. External
extensions need a JIT runtime, so they run in a separate plugin runner process with its own runtime
([Plugin security](src/Tereditor.Plugins.Api/Security.SPEC.md)). Keep nullable reference checking enabled.

Publish the latest reviewed build to the single canonical macOS package
`artifacts/tereditor.app`. Do not create feature-named or versioned review
bundles; the user wants one latest package.

macOS plugin assets live in `Contents/Resources/plugins`; `Contents/MacOS/plugins` links there so
the host's executable-relative lookup stays consistent. Claude's `.claude-plugin` metadata directories
are resources, and must not be treated as native code bundles during signing.

On iOS, run bundled code precompiled where supported and interpret newly loaded
managed code without JIT or dynamically generated executable native memory.
Extensions have no direct access to iOS APIs. Their supported integration surface
is the platform-neutral C# host contract; the host remains independent of any agent or
model provider. This API boundary is a design requirement, not a claim that arbitrary managed
code in the same process is automatically sandboxed.

Avalonia remains the UI stack. CoreCLR remains the preferred runtime; no migration
to Mono is authorized by this specification update. Runtime selection can differ
by platform without replacing the shared C# host or Avalonia UI. Mono AOT with
interpretation is an iOS fallback candidate if the preferred CoreCLR path cannot
meet the requirements. There is no iOS build yet; the desktop plugin runner does not establish
iOS compatibility.

Before committing to the iOS runtime, a Release build must run on a physical
iPhone with JIT unavailable, load an assembly absent from the published app,
resolve its managed dependencies and invoke it through the host contract.
Exercise reflection, generic types and asynchronous calls across that boundary.
Verify the exact Avalonia/runtime/toolchain combination; simulator execution or
MAUI support alone is insufficient evidence. No benchmark is required for this
acceptance check.

App Store distribution is intended. Interpretation and the absence of direct
iOS API access do not by themselves establish App Store approval. Evaluate the
extension distribution model against Apple's current rules separately from the
technical device check; do not promise approval or silently remove open-world
extensibility to obtain it.

Technical references:

- [Avalonia iOS support](https://docs.avaloniaui.net/docs/platform-specific-guides/ios).
- [Microsoft runtime and compilation guidance](https://learn.microsoft.com/en-us/dotnet/maui/deployment/runtimes-compilation?view=net-maui-10.0): .NET 10 Mono and .NET 11 CoreCLR iOS execution models; MAUI guidance is not proof of Avalonia integration.
- [Mono interpreter configuration](https://learn.microsoft.com/en-us/dotnet/maui/macios/interpreter?view=net-maui-10.0).
- [Apple App Store Review Guidelines](https://developer.apple.com/app-store/review/guidelines/), particularly 2.5.2 and 4.7.

## Files, projects and settings

Use compiled Avalonia XAML for static window layouts, reusable styles and
templates where it fits. Keep runtime docking construction, host wiring,
interaction logic and genuinely dynamic content in C#.

Functional document and tool tabs: select, close/hide, preview/keep, reorder,
overflow search, middle-click close, context actions, keyboard navigation and
focus. A filesystem tree opens Markdown as a native selectable preview and
other text in the code editor (the managed Scintilla port, on every platform).
The editor wraps at the bounded line width and follows live width and theme changes.
An empty center group shows the workspace placeholder: default workspace or created
workspace, its branch, and what is scoped to it. A created workspace's “· from {base}”
explains itself on hover: the ref the worktree was cut from is also the one its changes
are measured against.

### Projects and workspaces

Projects: native directory picker and explicit host-path dialog (remote);
recent/open project navigation; per-project workspace/worktree selection;
persist restored selection. Opening or clicking a project shows its Project Home
(no workspace selected) with Create workspace and Work in project folder; with no
project the Welcome offers Open project. A missing restored workspace falls back to
its Project Home, a missing project to the Welcome. Project rows have a context menu
(right-click, Shift+F10, Menu key) with Start work… and Close project…, which asks
for confirmation and moves the project to Recents without touching
the repository. Mod+Alt+N opens the Start work dialog (Mod+N is a new untitled file): a new worktree
at `<project>-worktrees/workspace-N` from a searchable base branch grouped by Local
and each remote, or the project folder itself. Opening it prefetches a stale or
missing remote default; a failed fetch reports Git's error. Workspace rows have a
hover kebab and right-click menu anchored to it: Open in a detected editor, Copy
path, and for worktrees an inline display rename shared through the host and
removal. The Default workspace is never removable; removing the active workspace
returns to the previously selected one. The Files tree compacts single-directory runs. Git: working/staged/untracked/renamed files,
branch comparison, read-only diffs, refresh and worktree listing/switching. Every path is
rendered as two truncatable halves (dir + basename), so a long basename can never push
the counts out of the box. The dir prefix yields completely before the basename
gives up a pixel. File and folder labels truncate before the reserved counts and action gutter
in both List and Tree views; resizing preserves the gap. See [Panels.SPEC.md](src/Tereditor.UI/Panels.SPEC.md).
Markdown diffs offer a Source|Preview toggle: Preview shows one merged
document with insertions and deletions marked and long unchanged runs collapsed, merged off the UI thread, canceled when
the file changes again, and replaced by an error placeholder if the merge fails.
Files and folders can be dragged from the file tree into agent terminals and chat composers as paths or attachments,
or onto tree folders to move or copy. External drops copy into the workspace; remote clients
upload their bytes to the host. Drops never submit a prompt or overwrite an existing path.

Worktree changes on disk refresh Files, Specs, Changes, open diffs and open documents
live; a write storm coalesces into a few refreshes. A clean editor tab reloads in place;
one with unsaved edits keeps them and reports the conflict when saved.
Stage/unstage and create/remove worktrees are supported. Removal requires an
explicit confirmation and Git refuses dirty, main or locked worktrees.
The workbench does not create commits itself. The branch's Remote block publishes or pushes the branch
through the host, never with force ([UI spec](src/Tereditor.UI/SPEC.md)); pull requests belong to the Review
panel and a repo hosting plugin.

### Settings and appearance

Settings: dialog proportions and styling, live appearance, separate file
and Markdown line widths (draft inputs validated to 40–240 symbols and applied with
Save or Enter), group limits and project preferences.
Settings shows no inactive controls for features that do not exist.

Themes: bundled `*.theme.json` manifests (Dark, Light, Minimal Dark, Minimal Light, High
Contrast Dark, High Contrast Light) live in `Assets/Themes` and are discovered
at startup; adding a theme means adding one manifest ([Themes](src/Tereditor.UI/Rendering/Themes.SPEC.md)). Fixed mode pins one theme;
Match system follows the operating system's appearance through an explicit light
and dark pair, chosen separately. Host state stores the opaque theme id, mode and
pair; legacy dark/light/system values migrate. A theme swap updates the workbench,
dialogs, Markdown, diffs, Mermaid diagrams, the Scintilla editor and Ghostty
(ANSI palette, cursor, selection and contrast floor) without reopening documents.

## Layout contract

One persisted frontend frame owns center topology, auxiliary groups, tool
placement, side ratios, visibility/folds and restore targets. Workspace
views own canonical document membership, order, preview slots and selection.
Switching workspaces retains geometry. Removing/merging groups remaps every
retained workspace; closing the final tab preserves empty groups.

Default layout: left 18% with Projects, right 28% with one pane of Files, Specs, Review, Agent and Forge, Files shown; Changes lives in Files as its Changed mode.
The main column holds one center group and never splits: tabs combine there only as tab groups (panes).
A saved layout with a split center merges into its first group, keeping every tab and tab group.
Auxiliary groups default to six per side, configurable 1–32.
Auxiliary panel minimum extent is 120px; folded constraints use 27px divided
by the whole stack extent, with separator space removed during projection. Expanded
side regions have an 8% width minimum and snap closed below the 4% midpoint,
retaining their last expanded width. Side resize projects through the left, center and right groups.
Only the dragged side's ratio is committed, capped at 70% and below the opposite saved ratio's remaining
space; untouched compression and viewport constraint adjustment remain local.

### Dragging and resizing

Pointer drag drafts do not mutate persistent state. Drop performs one legal
move: strip insertion/join, side before/after group or hidden-side restore. Tools are auxiliary-only;
documents are center-only. Escape/lost capture/outside drop cancel; no duplicate
resources, illegal previews or partial changes. Valid targets show accent hints
and the hovered target shows the actual destination. Existing groups may stay empty.
Drop selection considers every legal tab insertion half, strip append, pane
creation/join and restore target independently. Overlapping targets use the
mean distance from the pointer to their four corners; only the
winner is active. A disabled insertion target does not disable a legal enclosing
header append. Drag eligibility is cached only for the current projection epoch;
local changes and cancellation discard it.
Resize hides sides below minimum and preserves restore size. The bottom zone is retired,
including its automatic terminal, alignment controls, shortcut and hidden drop target. Older profiles
move nonterminal document tabs from bottom groups into the center before validation; live terminal
tabs return from the host catalog without starting a second shell.
Center tabs live only under their workspace in Projects; hiding Projects never adds editor tabs.
Split groups retain their tab lists there, and new workspaces start with no terminal.

### Keyboard and tab navigation

Keyboard/context menus provide selection, keep, close/hide, movement, split,
new/remove/merge group, fold, visibility and resizing. Ctrl+F6 cycles
visible groups. Tool tab headers are 32px, with active
accent underline, bounded widths, hidden horizontal scrollbars, active reveal
and searchable overflow. Search appears only when the strip overflows, as a
288px dropdown aligned to the magnifying-glass button, with title/icon rows,
path-aware filtering, keyboard navigation, single-click selection and Escape
dismissal. Singleton tools have no inline close glyph. Specs compact spaced
em/en dashes to middle dots and reveal the spec type on hover or keyboard focus.

Application state lives in `~/.tereditor`, independent of the opened project.
`TEREDITOR_PROFILE` remains an explicit override for isolated checks.

## Windows and shared host state

The browser client has parity with the desktop remote workbench: the same projects and workspaces,
docking, source editing, previews, Git and Review, terminal sharing, agent integrations, settings and
compatible plugin UI. It runs as a client of a host, or as the Playground with a host inside the tab. Native terminal/editor dependencies compile
to WASM; browser platform services adapt window presentation, clipboard, notifications and local view
state. Its contract and acceptance gates are in `src/Tereditor.Browser/SPEC.md`.

Multi-client means the windows of one app process plus the clients of one remote
host. There is no daemon; separately launched local processes stay independent.
An app with an embedded host can start serving authenticated WebSocket RPC immediately from Settings → Host,
and stop or restart serving without restarting the app. It shares its existing host services with
remote clients while every local window retains direct in-process adapters, controls and shells.
Serving starts off, defaults to loopback, and has an explicit bind address, port and session token.
The listener and token are session-only; app exit closes it before releasing host resources.
New window (header menu, Mod+Shift+N) opens another window at the
current project's Home. Windows of one app share the app-owned host composition:
one shared-state subscription, the terminal factory, and a project session per window.

The optional builtin Tailscale plugin pairs clients without copying IP addresses, ports or session tokens.
Desktop clients discover hosts by name; Android clients enter the host's MagicDNS name once. First-time
pairing requires host approval and subsequent launches remember the device. See
[Tailscale](src/Tereditor.Plugins.Tailscale/SPEC.md).

### Shared values

The host owns shared state: appearance mode, fixed theme and system pair, file and
Markdown line widths, keymap presets, workspace display labels, the open
project list and recents, and workspace lifecycle. Every change goes to the host
and applies when its broadcast arrives, so every window and client converges on
the same snapshot; a control keeps showing the host's value until then. Snapshots
are complete: a client receives the current one on subscribe and again after a
reconnect, so it rehydrates whatever it missed. Local clients receive in-process
events; remote clients use a code-first WebSocket RPC server stream and resubscribe after
a dropped transport. Closing a project elsewhere moves a window on to the next
project's Home or the Welcome; removing the workspace a window shows returns it to
Project Home with a notice; creation and renames update every rail. An inline
rename left open keeps its draft across broadcasts, commits nothing when unchanged,
and commits after a reconnect when submitted offline. A startup restore that fails
while the host is unreachable keeps the remembered location and retries on reconnect.

### Window preferences and restoration

Each window keeps its own frame, group limits and
last location. `profile.json` stores them as
one `Windows` entry per open window, restored at launch; closing a window while
others remain forgets its entry, quitting keeps every entry. Interface size, page zoom, hidden
files, rail expansion and Git selections remain app preferences in the profile.
Local shared state persists in `~/.tereditor/state.json`; the first launch seeds it
from the profile's pre-host fields and clears them only after the file is written.
A remote host persists its own state in `TEREDITOR_STATE_DIR`, default
`~/.tereditor/host` on the host machine. Remote calls name the workspace root the
client opened, so remote clients never share a current project and resume after
reconnecting without server sessions.

## Markdown

CommonMark/GFM headings/anchors, paragraphs, emphasis, links, inline/fenced code,
lists/tasks, blockquotes/callouts, tables, rules and images. Text selectable across blocks,
relative document navigation, safe external link launch, local image loading,
frontmatter shown as a properties block and bounded configurable line width.

Markdown file tabs render, don't read. A `.md`/`.markdown` file tab (from the file tree
or the Specs panel, the same open path) opens rendered by default. Its view toggle offers
Preview, Source (the code editor, showing the complete file including frontmatter and fenced
code) and Split where the pane is wide enough. The choice is per tab, survives tab switches, and is not
persisted across reload. Mode switches retain the views; disk reloads preserve
mode, source editor identity and scroll position. Closing the tab disposes the views.
Rendered diffs stay read-only. See [Rendering/SPEC.md](src/Tereditor.UI/Rendering/SPEC.md).
` ```mermaid ` fences render on macOS, Windows, Linux and Android through Merman's native library (the
browser through its WASM build) as vector diagrams
themed from the current appearance tokens, with a full-screen pan/zoom view; where the
library cannot load, the source shows with an unavailability message. Invalid diagrams show
"Diagram failed to render" with Merman's message above the source as a code block;
other fences stay code. The rendered diff keeps diagrams as source.

## Verification

Meaningful pure layout transition/invariant tests, pointer cancellation/drop
tests with headless Avalonia input, local/remote host parity, git integration in
isolated fixture repositories, settings persistence, project switching, and
Markdown structure tests. No benchmarks unless explicitly requested.
Build/format checks, packaged NativeAOT binary checks, the checks' own runtime assembly loading/code emission checks,
published GUI smoke and reference screenshots at matching logical dimensions.
Native typography/compositing differences must be measured and reported;
do not declare pixel-perfect equivalence without comparison evidence.



## Language intelligence

Workspace language servers provide navigation, semantic highlighting and inspections in the code
editor and through agent MCP tools. Servers provision on demand on the host, reuse supported caches
across workspaces, and keep branch-specific drafts and diagnostics isolated. Agents and subagents
explicitly target the directory they are editing. The detailed contract is
[Workspace language services](src/Tereditor.Host.Core/Language/SPEC.md).


The Air Context plugin optionally exposes JetBrains Context semantic discovery through
tereditor's own tools. Explicit per-workspace cloud enablement precedes automatic
tereditor agent-launch indexing; login/cache remain vendor-managed and shared. No
global agent installer/hooks or global watcher controls are used. Known-symbol and
dirty-buffer work remains with LSP. [Air Context](src/Tereditor.Plugins.AirContext/SPEC.md)
records current artifact, consent, lifecycle and verification limits.
