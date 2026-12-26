---
id: module-plugin-agent-ui
type: module-design
status: active
title: Agent UI — shared agent plugin components
parent: group-plugins-agents
depends-on: [module-plugin-ui-kit]
tags: [ui, plugins]
---

# Agent UI

Presentation code that agent plugins share lives in `Tereditor.Plugins.Agent.UI`: terminal facts and account parts for Codex and
Claude Code, the Agent pane and settings page parts of Pi and omp, and the Presentation choice of Claude Code and Pi. Each plugin UI project references this module;
none depends on another plugin.

## Boundary

The module depends on Avalonia, the general UI kit, the base plugin API's value
types (for the instruction sections) and the UI plugin API (the pane and settings parts of Pi and omp read the plugin's UI context). It has no host, app, contract or provider-specific dependency. Providers supply facts and callbacks;
the module owns no session, account or terminal state.

- `AgentConfigPane` is the base of Pi's and omp's content in the Agent pane: the first row (the title when the agent shows one, the
  compact Early support badge and a reload button at the right end), the workspace move (`Retarget` drops the old rows and any reply
  in flight, and reads again only while on screen), watching and reading only while on screen, and opening a file with a
  "Couldn't open" notice on failure. `Registration` builds the `AgentPaneRegistration`: it owns the terminals that run the agent
  and, when given, its documents.
  It also has the terminal-ownership test (`Runs`) and the workspace strip's start button (`StartButton`).
- `RefreshButton` is the refresh button of every agent pane (the first row of Pi's and omp's, Claude Code's and Codex's own; ACP agents'
  panes have none; Settings > ACP uses it on its registry status line). The owner sets `Work` ("Refreshing", or "Measuring" for Claude Code's context) while what the shown tab draws is being
  read, and clears it when that succeeds, fails or is canceled. Meanwhile the 16 px icon turns about its center, the tooltip and
  accessible name say the work, a press does nothing, and no text line repeats it: the values already shown stay in place. A first read with
  nothing to show may keep its text. The turn is a style animation, which Avalonia pauses while the icon is not visible; after the work the
  icon finishes its turn (one timer shot), so a short run still shows one without delaying the result. The app has no reduced-motion
  setting. A canceled read stops the icon too; a canceled Codex read also leaves what is shown. Checked by `--agent-refresh`.
- `RefreshHost` and `RefreshSlot` place that button inside a tab (Claude Code and Codex): the button takes width from one row only, never from the whole tab. A slot with a heading keeps the heading's height; an empty slot sits in a row that already holds buttons. The button stays in its host while a tab's rows are built again, so it keeps its turn, focus and tooltip. It moves between hosts only when the shown tab changes. `--agent-refresh` checks every pane and tab at 260, 340 and 600 px.
- `AgentConfigPane` subclasses set `Reading` around their reads; a move to another workspace clears it.
- `EarlySupportBadge` is the compact tag of both panes and both settings pages.
- `AgentConfirm.ShowAsync` is the confirmation an agent pane shows before it installs, uninstalls or deletes something (omp's and Pi's
  Capabilities tabs): a title, a plain explanation, the exact facts (source, command, profile, path) in code type, then Cancel and the
  action. Cancel has the focus; Escape, Cancel and closing answer no.
- `TereditorToolsRow` is the one row every agent's Capabilities tab (Claude Code, Codex, Pi, omp, ACP agents and their child plugins) uses for the tools tereditor itself provides; no agent draws its own. It is compact and drawn like an MCP server row: one line holds the name "tereditor tools · MCP", a colored status word (`TereditorToolsState`: Provided green, Off and Not confirmed muted, Unavailable amber) and, docked at the right end, a small chip button (`Chips.Button`) with the tool count ("29 tools…", `TereditorToolsRow.OpenName`) that opens `TereditorToolsPopup`; the name and status wrap inside their own space on a narrow pane, so the chip stays on the first line. The provenance ("Provided by tereditor in every session it starts." or the reason it is off or unavailable) is one muted 11 px note directly under it, with no gap, and the row has a tight bottom divider. Height cap with a one-line note: 44 px at 420 px wide, 72 px at 280 px wide. No tool name or description is ever drawn in the tab. The popup is a dialog (`TereditorToolsPopup.Tag`) that says how many tools come from how many sources, then lists the tools by source with the shared `AgentToolsSection` (name, first sentence of the description, at most 110 characters), in a scroller. An agent passes the state, an optional list of `AgentToolGroup`, a reason and its name; without groups the row offers `DefaultGroups` (the three language tools under "Code intelligence (LSP)"); an empty list shows no button. Claude Code, Codex, Pi and omp do not build the row themselves: they add `TereditorToolsView`, which reads the list through the one host call `AgentToolsContract.Tools` (`tools`, served by each agent's host with `AgentToolsReader.Serve` from `Tereditor.Plugins.Agent.Host`; ACP serves the same method and adds the agent's recorded support) and shows the same row and count for all of them. The view reads nothing while it is built and nothing at startup: the request goes out off the UI thread the first time the tab is shown (`Refresh()` asks again when the workspace shown or Enable LSP changed; an open tab, ACP's too, does that by itself through `WatchHost`), an answer for a workspace that is no longer shown, or from a view that was replaced, is dropped, and a failed read shows its sentence with no button and is asked again at the next showing. Only an agent in the `Provided` state lists tools; `Off` and `Unavailable` show the row with their reason and ask nothing. The list is the server's own `tools/list` for a session of that workspace, so a disabled plugin's tools and tools off for the project are not in it. A view listens for `AgentToolsContract.Changed` (`toolsChanged`) only while it is shown: a change makes it ask again, and so does being shown again, for what it missed; ACP's Capabilities view does the same. Controls are named `TereditorTools` (the row, class `TereditorToolsRow.RowClass`, tagged with the state), `…Name`, `…Status`, `…Provenance` and `…Open`; the popup's are prefixed `TereditorTool`. `--agent-consistency` scans the plugin UI sources for a copy of the words and for an agent plugin that does not use the row or whose host does not serve the shared call, drives `TereditorToolsView` (nothing asked while built or for Off and Unavailable, one request when shown, a stale answer dropped, a failed read without a button) and checks that Pi's and omp's tabs count the host's list, asked once, fails when a tool name appears as text in a Pi or omp tab or in a row built with any groups, checks the one chip and the popup's grouped list, and caps the row's height at two pane widths.
- `AgentToolsSection` is the list of the tools with a one-line description each, grouped by the plugin that contributes them, shown in ACP's tools popup (the shared row names the tools; the popup, opened from the row's details button, describes them): a TEREDITOR TOOLS heading with the count, each tool with its name in code type and a description from `ShortDescription`.
- `AgentMcpForm` is the MCP server form shared by Claude Code's Add an MCP server dialog and ACP's Add and Edit popup: name, How it runs (Command, HTTP, SSE), command and arguments or URL and `Name: value` headers, `KEY=value` environment (for remote servers too unless `envWithRemote` is false); control names take a prefix; a malformed header or environment line is named, not dropped. `AgentCapabilityItem.Edit` adds an Edit… entry to a row's menu.
- Every agent's pane is laid out like Claude Code's, tab by tab, with these parts. What an agent cannot do is left out; it is never drawn another way.
- `AgentCapabilities` is the Capabilities tab of every agent but Claude Code, which draws the same look itself (`ClaudeCapabilitiesSurface`):
  - `Header`: the title row "WHAT PI CAN REACH" (33 high, a rule under it) with one 24 px "+" button at its right end when the agent can take an
    addition. Its menu holds one entry per kind; an entry that opens a dialog ends with an ellipsis. The tereditor tools row comes next.
  - `Section`: a band (`Band`: header background, small capitals, 11 px) over the rows of one kind. A kind with nothing in it has no band. The order
    is MCP servers, Plugins or Packages, Skills, then what only some agents have, then Hooks. `Fill` shows the bands or, with none, the one
    sentence "No additional capabilities are configured here." (`NothingText`).
  - `Row` (`RowClass`): the name (13 px) with OFF and the "…" menu at its right; under it the version and chips, the path (a link when the editor
    opens it, else text) with the scope chip, exact words in code type (`Detail`) and prose (`Description`); a rule under the row. The menu has a
    remote server's sign-in first when it has one (`SignIn`), Edit…,
    Turn off or Turn on (`ToggleLabel`, no ellipsis: it acts at once) and a removal, which asks first.
  - `Hint`: remarks about the whole tab (which files a change touches, what tereditor gives the agent) go at its foot.
- `AgentInstallDialog` is the add dialog of omp and Pi, opened from the "+" menu: the source, an option such as Pi's Project settings, the
  hint, Cancel and Install…. A refused source keeps it open with the reason. It returns what was typed; the owner asks with `AgentConfirm`
  and runs the change. A source that was canceled or failed is there again the next time. `AgentChangeStatus`, under the tools row, shows a
  running change with Cancel, then the last result in code type (red for a failure). Control names come from the tool's prefix
  (`OmpExtension…`, `PiPackage…`).
- `AgentSettingsList` is the Settings tab of agents whose settings tereditor only shows (ACP agents, omp, Pi): one line about where to change them,
  the filter, then the kit's `ScopedSetting.SettingRow` for each.
- `AgentLaunchMenu` is the right-click menu of an agent's start button: shared presets (`Continue`: "Continue the last session",
  `Resume`: "Resume a session…" (the ellipsis is there because it opens tereditor's list of the workspace's sessions, `ChatSessionPicker` in Chat.UI, before anything starts), `AgentTeams`: "With agent teams", with their action icons), read again each time the menu opens, a click that starts a new session, and on a touch
  screen a tap that opens the menu with a plain start first (as Codex's button). Pi, omp and Antigravity use it. Claude Code
  and Codex keep their own menus, which add models, forks and permissions; Claude Code's takes the `AgentTeams` preset's label.
- `Account.Surface` and `Account.Section` lay out every agent's Account tab: small capital headings, 16 between sections, 4 between rows, in the order
  ACCOUNT, USAGE, then the program ("PI CLI") with its Version row. `Account.UsageWindow` shows "42%" beside its label. `Account.Reading` is the age of a
  usage reading ("Codex read this 5m ago.") with the exact time as its tip.
- `AgentSignInView` is the Account tab's **Sign in** for a program with its own browser sign-in (Claude Code, Codex): the button, then the
  progress, the page's link with Open page and Copy link, the one-time code to type there or a field for the code the program asks for,
  Cancel, and the reason for a failure. It opens no page without a click (the program itself may, after the click on Sign in). It asks the
  host while it is shown; a view that comes back, or a new one, takes up the sign-in that runs. A redraw keeps a half typed code.
- `AgentContextList.Intro` is the first line of a Context tab without a session to name: "Showing what a new Pi session here would load".
- `Account.Version`, `Account.Missing` and `Account.MissingNote` are the Account tab words omp and Pi share: "1.2.3", with "(pinned, managed by
  tereditor)" for the copy tereditor downloads; while the program is missing, the download's progress or error, that the pinned copy is not
  downloaded, or that the command is not installed with its reason, then where the program comes from.
- `PresentationChoice` is the Presentation setting of an agent that starts in a terminal tab or in the chat view (Claude Code, Pi, Antigravity): two
  `OptionCards`, Terminal ("Run the agent in a terminal tab.") then Chat with the plugin's own description, card ids `Terminal` and `Chat`.
  It raises the user's pick and saves nothing; `Show` never raises. Where the host has no terminal for the agent (`NoTerminal` with a reason),
  it offers only Chat and shows the reason in the plugin's note line; a saved terminal choice shows as Chat and stays saved.
- `EffortPicker` is the effort, reasoning or thinking level row of every agent settings page (Claude Code, Codex, Pi): a
  13 px label, a full-width drop-down with one line per level (the agent's Default first, then its own levels), the
  selected level's plain description under the box (hidden when it has none), then the page's note. Its own styles fix
  that typography whatever the page sets. A saved value the agent does not list gets an item marked "Set earlier" until
  the saved value changes. `Show` and `SetLevels` never raise `Chosen`; a user's pick of another level, by pointer or
  keyboard, raises it once and the page saves through the host. omp and ACP agents have no level setting.
- `AgentSettingsPage` with `AgentSourceSection` is the settings page of an agent that runs from a system
  command or a pinned download: the source as two option cards, the download's line, error,
  progress with Cancel, Download or Update and Remove download (a button that cannot act is hidden, not dimmed; focus moves to Cancel or the source cards if its button hides), the command box, saving settings and text boxes, and asking the host
  for the state on show, on a source change and each half second while a download runs. It asks for a download only on a click on
  Download. The plugin supplies its requests, its other settings and its words, including the first line a download shows (`DownloadStarting`: "Looking for Bun…" by default, "Looking for uv…" for Freehand). A page can set `RuntimeFirst` (`bun` for Pi and omp): a click on Download then turns Runtimes on and downloads that runtime ("Downloading Bun…"), then asks the host for the agent in one flow; Cancel stops either step, and a failure of the runtime shows in the row with Download kept (`Failed`).

- `Account` and `AccountSeverity` present account headings, rows, usage windows,
  reset times and reading timestamps. Account rows and usage windows use compiled XAML. A row keeps at least 12 px between label and value and trims a long value with an ellipsis and a tooltip. `Account.Governed`
  presents the account of an agent whose launches another plugin governs (source, identity, plan, credits bar and
  line, or one actionable problem message) from plain values; the provider maps the plugin API's governed account onto it.
- `TerminalFacts` presents directory and model facts, token usage, plan progress,
  pickers, file attachment and the session IDE-context toggle. File-reference quoting escapes control
  characters so a dropped filename cannot submit or split the prompt. The directory chip shows the path in full, as
  the terminal does (a long one loses its middle), with no home abbreviation. Every chip, the companion buttons above
  the rows included, is the kit's `Chips` family and takes its gap from the `ChipGap` layout role: rows share one left
  edge and one row gap. A chip is filled with the terminal background nudged 10% towards the text color and its label is in the normal text
  color; the chat's chip strip is exactly the terminal's default background, so the chips float on it in every theme.
  `TerminalFacts.ChipKinds` names the chip kinds agent terminals share under one id each, whichever agent shows them, so the
  terminal strip's gear menu hides a kind in every agent's row; the chats keep their own chip choice under the input, one per agent (Chat spec).
- `AgentStatusBadge` is the small mark on an agent's terminal tab (Codex, Antigravity): `AgentTabStatus` running, blocked, done or failed, its
  accessible name ("Codex is working"), and nothing for none. The provider maps its own states.
- `AgentIdeUI` is the app's half of an agent's editor context (omp, Antigravity): it answers the host's request from `EditorContextTracker`, keeps
  each terminal's switch and draws its chip. The host half is `AgentIde` in Agent.Host.
- `AgentChats` lets an agent plugin start a chat that another plugin serves, without either knowing the other: a source (`IAgentChatSource`, ACP) says
  which plugin ids it serves, gives an icon and starts, continues or resumes a chat. UI thread only.
- `EditorContextTracker` is the editor state an agent's IDE context reads (Codex's `/ide`, the prompt context of omp and Antigravity): each workspace's
  open editors, the active one and its last selection, kept per workspace so focusing a terminal keeps them; a closed editor drops its
  selection, a selection that maps to no lines in an editor is dropped, and a standing selection in a plugin's own document
  (`PluginDocumentSelection`) is the active one. `Read` answers from memory on the UI thread, or nothing when the app does not show the
  workspace, and says whether the app is focused on it, so a focused window's answer wins.
- `InstructionSectionsView` is tereditor's instructions as one context-table entry: a row with the PROJECT
  scope chip, a muted count (`8 sections · 1 off · Choose…`) and a size and source line the provider fills
  (`SetEntry`). The row is a button (hand cursor, hover fill, keyboard-activatable) which opens an in-window overlay dialog (the settings editor's `DialogWindow`: fixed title and Close, a body that
  scrolls, Escape closes) holding the instruction sections for one agent and workspace, grouped by source; nothing expands inline in the table. Each
  section is compact: a checkbox with its title and token estimate (characters / 4), the id only as the checkbox
  tooltip, and its description as a one-line disclosure that opens the read-only text inline; no preview box.
  Sections load when the view is created (for the count) and again whenever the dialog opens.
  The provider supplies the list and toggle
  calls (run off the UI thread) and refreshes it on its change channel; stale results are dropped, a refused
  toggle re-reads the file, and a file with diagnostics disables the checkboxes. It shows the project file's path, that running sessions keep their instructions, and a note while earlier hand
  edits are kept aside. It has no text editing. A re-read updates each section's row in place, keyed by section id (checkbox, title, size, text), so an open
  disclosure and the reader's place survive a settings change; the list is laid out again only when the set or grouping of sections changes.
- `AgentContextList` (with `AgentContextFile`, `AgentContextNames`, `AgentContextLabel` and `AgentTree`) is the Context tab's list for every agent, drawn as Claude Code's
  tab draws it: files the agent can create first, each a flat full-width row (title, one line of words, a rule under it, no bordered button);
  then the heading row (CONTEXT, CTX where narrow, the agent's total docked right, a rule under it); then a row per file: the size docked right,
  a glyph (a stem and tree guides for a file an `@`-import hangs under), the name that ellipsizes with its scope chip after it, and the path under it,
  which is the only link (hand cursor on the text, click opens the file; the whole path in the tooltip). The agent supplies the size control (a
  token count, bytes, "not loaded", or none), badges and lines under the path, and the names of the parts for its tests. A workspace with no file shows
  one note and no heading. Rows have no hover fill and no row menu: Claude Code's row menus belong to its tool and skill rows, not its files. What an
  agent has no data for is left out (Pi has no size and no offers; ACP has no file list). `--agent-context` checks that each agent uses it.
- `TokenAmount` draws a token count as "1 token"/"N tokens", or "tok"/"toks" when offered less than its
  narrow width; it measures both and draws the one that fits, changing no property during layout.
- `ManualLaunchNotice` is a compiled terminal notice explaining intentionally absent launcher
  additions and the workspace launcher alternative. Providers show it only for a known manual origin;
  independently configured hooks and MCP/IDE connections remain available.
- `TokenUsage`, `TerminalTodo` and `TerminalTodoStatus` are presentation values,
  adapted from each provider's contract by its UI half.
- `AgentAttention` words an away notification for an `AgentAttentionReason` (blocked,
  done, failed): "*agent* needs you", "*agent* finished" or "*agent* hit an error",
  scoped " — *project*" when one is known, with the first detail the agent reported as
  the body or "Open the terminal for details." It returns text only; the provider decides
  when to ask and hands the result to the plugin API.

`PromptGuard` is the guard every chip that types a slash command into an agent goes through. `Classify` is a pure function over
the screen's bottom rows (`PromptState.Empty`, `Draft`, `NotAtPrompt`): it reads the line after the prompt glyph, tolerating a box edge and
no-break spaces, counts text between that line and the box's bottom border as a multi-line draft, ignores the agent's
placeholders and hints of a kind every agent shows (`Press up to edit queued messages`, `Try "…"`, `? for shortcuts`, matched by
family), and answers `NotAtPrompt` for an open picker row or when no prompt line exists. `MayTypeAsync` reads the tail off the UI thread,
re-checks the tab and notifies the refusal ("Clear the prompt first: it holds a draft." / "Not at the prompt."). It never
types speculatively. `TerminalFacts.ActionFactChip` builds a read-only fact chip whose click
runs a caller action, with no menu and no chevron. `TerminalFacts.OpenerChip` is the one owner of the model and effort chips of every agent terminal (Claude Code, Codex): the label is what the agent last reported, the tooltip says so ("Click to open <agent>'s <command> picker", or that the agent is working), the chip is disabled while it works, its accessible name is "Open <model|effort> picker", and the click only runs the plugin's guarded opener.

`AgentPrompts` is the one rule for sending text to an agent on the user's behalf (today a button press in an A2UI surface). An
agent tab registers an `IAgentPromptTarget` while it is mounted in this client: the Claude Code and Codex terminal
accessories through `TerminalPromptTarget` (serving only while `ITerminalAccessoryApi.AcceptsInput`, so a view that only
watches another client's terminal is no target; their `PromptGuard` classifier, bracketed `ITerminalAccessoryApi.Paste`, then
Enter written alone 250 ms later, because Codex's paste-burst handling and Claude Code's paste detection can read a
return in the same burst as part of the paste), and a mounted chat (Chat spec; `SendsAtOnce` skips the screen read and the settle wait while the turn runs, and `SubmitNowAsync` sends it as a send-now). `Decide` is a pure function over the
agent's `AgentInputStatus` (from its own hooks: Claude Code's Blocked and Codex's Blocked are `Dialog`, Running is
`Busy`, Idle, Done and Failed are `Idle`, no report yet is `Unknown`), whether it queues safely while busy, and the
`PromptState`:

| Status | Empty prompt | Draft | No prompt on screen |
| --- | --- | --- | --- |
| Idle, or busy and queues safely | submit | insert after the draft, unsent | wait |
| Unknown | insert, unsent | insert after the draft, unsent | wait |
| Busy and does not queue | wait | wait | wait |
| Dialog | wait | wait | wait |

A terminal never counts as queuing safely: Claude Code queues typed prompts, but a permission dialog can open between
the screen read and Enter, and Enter would answer it. `StepAsync` decides early from the status alone (busy or dialog
needs no read), then reads the screen under `HoldInput`, re-checks that the target still serves the tab and the text is
still wanted, decides again with the status as it is after the read, and only then writes. Waiting writes nothing; the
caller offers the text again later. A draft whose first line is empty is not seen in Codex (no box border), so there a
press can be submitted together with such a draft; Claude Code's box border makes its multi-line drafts visible. Claude Code 2.1.339's first-run theme picker (`❯ ✔ Auto (match terminal)`, before any hook) reads as a draft, so an unknown state there gets the text pasted unsent rather than held; an agent that has called the `a2ui` tool is past that screen.

## Pi and omp: differences that stay

Pi and omp share the pane base, the badge, the Context list, the Capabilities layout and add dialog, the Settings list, the confirmation, the Account words, the settings
page with its source and download section, and the start menu. Labels, order, spacing and wording match. What differs comes
from the tools:

| Part | omp | Pi | Why |
| --- | --- | --- | --- |
| Context tab | token estimates, imports nested, offers to create AGENTS.md or RULES.md | no totals and no offers | omp's reader follows imports and counts bytes / 4; Pi's files have no imports |
| Settings tab | code intelligence and profile, from Settings, omp | the project's trust and the keys of Pi's settings files | omp has no settings file tereditor reads; Pi has two |
| Capabilities: list | plugins (Turn on/off, Uninstall…), extension files (Delete…) | MCP servers, packages (Remove…), skills, extensions, prompt templates, the open chat's commands | omp's `plugin enable/disable` exist; Pi turns resources on and off only in its interactive `pi config`; only Pi has an RPC chat that lists commands |
| Capabilities: add | profile line, a folder is linked, inner blanks, 500 characters | Project settings (`-l`), no blanks, 300 characters | omp acts on a profile; Pi writes the source into a settings file |
| Account | Use my omp sign-in (profile import) | trust state | only omp runs a separate tereditor profile; only Pi has project trust |
| Badge tip | basic support | early support | the support levels the project states |
| Settings page | approval mode, advisor, MCP profile, own code intelligence | presentation, thinking level, codemode | each tool's flags |
| Default source | Managed, pinned | System command | as each plugin shipped; the cards are in the same order |
| Starts | terminal only | chat (default) or terminal | Pi has an RPC mode |
| Start menu | Continue, Resume a session… (terminal) | Continue, Resume a session… (chat or terminal) | both open the same list of the workspace's sessions; omp has no chat, so there is nothing to add there |
| Terminal session | own folder per launch (`--session-dir`), revived with `-r` on the folder's newest file | `--session-id` in Pi's store, revived with it | Pi takes a session id; omp does not |
| tereditor tools | the tereditor profile's `mcp.json` | a per-run `-e` extension | omp's profile owns its MCP file; Pi has none tereditor may write |
| IDE selection | an extension adds it to each prompt, with a tab switch | not yet | see below |

IDE selection for Pi: Pi 1.7.0 has the same `before_agent_start` hook, which may return a message (Pi's own `docs/extensions.md`, in its npm package), so omp's extension
fits with `event.messageType === "user"` in place of omp's `event.reason` and without omp's `ctx.agent.kind`. The switch, the chip and the text are
shared now (`AgentIde` in Agent.Host, `AgentIdeUI` here). It would still take a route and a terminal variable for Pi, the file on Pi's `-e` list, and
checks. It is not built.

Generic scoped settings and value composers remain in the general UI kit.
Provider protocols, configuration, launch behavior and state remain plugin-owned.
The public surface is recorded in `PublicAPI.Unshipped.txt` and checked by
`Microsoft.CodeAnalysis.PublicApiAnalyzers`.

## Acceptance

Moving the components preserves control names, callbacks, formatting, theme brushes
and compiled layouts. Release compilation checks both consumers and the public
surface; `--codex` and `--claude-code` exercise the provider UI integrations. `--agent-consistency` measures the
Capabilities tabs of omp, Pi and Codex beside the real Claude Code surface at the same width (`--acp` does it for the Antigravity pane): the title row's
height, rule and text, the "+" size, the band, and the first row's name must be equal. It also checks both Account tabs' `Account.Version`, Pi's start button `AgentLaunchMenu` (omp's uses the same presets), Pi's package
confirmation end to end, and renders each tab of the three panes side by side. `--pi` checks the shared parts through Pi's pane and settings
page (`AgentUiChecks`, the Presentation cards included), and `--omp` through omp's. The gate case `agent-effort-pickers` (also in `--pi`) builds the Claude Code,
Codex and Pi settings pages over fake hosts and checks that each level is one `EffortPicker` with the agent's own levels, the same
label, box size and order, a keyboard pick saved once and broadcasts saving nothing; with `TEREDITOR_CHECKS_KEEP=1` it also
captures the pages in light and dark, closed and open, under the checks root's `artifacts/effort-pickers`.
