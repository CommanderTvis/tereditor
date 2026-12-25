---
id: module-plugin-visualize
type: module-design
status: active
title: Visualize — what an agent shows beside its tab: drawings and A2UI surfaces, as a builtin plugin
parent: group-plugins-viewers
references: [module-plugin-api, module-plugin-ui-kit]
tags: [plugins]
---

# Visualize — what an agent shows beside its tab, as a builtin plugin

## Responsibility

Give an agent in a tereditor terminal or chat a place to show things, in one pane beside its tab. It has two kinds:

- The live drawing: the `visualize` MCP tool takes a diagram with raw Mermaid, comparison cards, hand-written SVG (`svg`) or
  Markdown (`markdown`). Calling again replaces that tab's drawing in place.
- Surfaces: the `a2ui` tool takes interactive [A2UI](https://a2ui.org) 1.0 messages (basic catalog v1.0, MIME type
  `application/a2ui+json`), and the user's answers go back to the agent. Later messages patch a surface. A2UI 0.9.x is refused.

The two never replace or hide each other. Many agents can each hold their own pane at once, which is the point.

Three projects under `Contract`, `Host` and `UI`: `Tereditor.Plugins.Visualize` (the manifest, the settings and the wire contract,
shared by both halves), `Tereditor.Plugins.Visualize.Host` and `Tereditor.Plugins.Visualize.UI`. The A2UI protocol lives in
`Tereditor.A2ui` (`src/Tereditor.A2ui/SPEC.md`), its drawing in `Tereditor.A2ui.Avalonia`; the drawings' cards live in the UI kit.
The plugin is builtin and on by default.

## The pane

- One companion of kind `visualization` per tab, offered while the tab has a drawing or a surface. Its strip is one entry, titled
  by the item that changed last, with "· N visualizations" when there are several (`CompanionRegistration.ShowsAllItems`).
- `VisualizeItems` merges both state channels into one ordered list per tab: `drawing` and `surface:<id>`. An item keeps the place
  of its first appearance; a drawing the host already held when the client looked leads. An update never moves an item.
- An item the user pressed, scrolled to, zoomed, typed or selected in is chosen (`VisualizeItems.Choose`; the choice outlives a
  closed pane). While it is listed no update of another item moves the view, and no first drawing or surface takes the pane from
  another companion. A button at the edge the changed item is beyond says "Updated: <title>" and goes there, which chooses that
  item. It names the last change not seen yet and goes once half a pane of the item (or all of a smaller one) shows.
- An item that is deleted keeps its place for a while, because agents often delete and create again under the same key: while the
  turn that deleted it runs (`AgentPrompts` status busy or dialog), and 20 s when no such turn is known. The end of the turn ends
  the wait. Meanwhile the chosen item, and whatever would leave an open pane empty, stays on screen as it was, takes no input and
  reports no selection; other items go at once. Created again, it has its place, is still chosen, and is not a tab's "first". One
  the user closes with its × is not waited for. When a chosen item is really gone its neighbor shows and the choice ends.
- `VisualizationPane` holds one `PaneItem` per entry in one scrollable column (`ItemColumn`): `DrawingItem` or `SurfaceItem`. Items
  are never moved to another parent, so a value being typed, focus, caret, a diagram's zoom and scroll positions survive every
  other item's update.
- One item fills the pane and the column does not scroll: a diagram pans and zooms at full height, a surface scrolls by itself.
  With several, each takes the height it needs. A diagram or SVG, and a surface's Source view, take at most 70% of the pane's height
  (at least 200 px), so a neighbor stays in sight. Comparisons and Markdown show whole.
- A new revision of the drawing is laid out unseen (`DrawingStack`) until its diagrams are drawn, and then takes over in one step
  with the zoom, pan, scroll position and keyboard focus (`VisualizationCard.Keep`). When the middle of the view no longer lies on
  the new diagram it is fitted. A comparison's options are matched by name: an option keeps its diagram's zoom, and marked text
  that still reads the same stays marked and is reported for the new revision. Zoom of a diagram inside a Markdown drawing and
  marked Markdown text are not kept. A revision that does not render leaves the picture up for the host's rollback; if none comes
  within a second the error shows. A surface keeps its controls while it is gone or has no root (`A2uiSurfaceView.KeepsLast`).
- Without a choice the item that changed last comes into sight: the column scrolls to its top when less than half a pane of it (or all of a
  smaller one) shows. It is followed while it still grows (a diagram draws late) until the user presses, scrolls or types. While a
  text field in the pane has focus nothing scrolls away from it. When an item above changes its height, what the user looks at stays
  where it is.
- One × at a time closes "the pane": a lone surface's header holds it (it deletes the surface, `CompanionChrome.OwnsClose`);
  for a drawing or a column the frame draws it and it only hides the pane. In a column each surface's own × deletes that surface.
- A tab's first drawing and a tab's first surface each open the pane, except as said above. Later updates leave it as the user left it.
- A selection in any item is the agent's current selection, one at a time: the last one made, also when the user goes back to one
  that is still marked. Each item reports as an editor of its own (`visualize:<workspace>:<tab>`, plus `:<surface>`), and one that
  ended is reported before the new one.

## Drawings

- Owns: the in-memory per-terminal store (`VisualizationStore`: record, read and per-workspace maps, keyed
  workspace and tab, `Revision` counting rewrites so a client can tell an update from an echo), persistence over
  the host context's `ReadState`/`WriteState` (`visualizations`, keyed workspace then agent session id), and the
  `visualize` tool registered through `Tool`. The runtime binds the tool to the terminal whose MCP token made the
  call and hands it as `PluginToolContext.Terminal`, so the tool never resolves its owner itself; a call from
  outside a terminal is refused. The tool validates the call's shape beyond what the parameters record captures
  (`VisualizeParams.ShapeError`: a diagram needs non-blank Mermaid, an `svg` call a non-blank `svg`, a `markdown` call a non-blank `markdown`, a comparison a non-empty list of named
  options) and answers with the title, the revision, and the fact that calling again updates in place, the
  sentence that teaches the agent the iteration loop. The parameters record's `[Description]` attributes become
  the schema's field descriptions.
- `visualize_read` (no arguments, bound to the calling terminal the same way, refused outside one) answers JSON
  for that terminal's view only: `shown`; when shown, `revision`, effective `title`, the stored arguments field for
  field (`type`, `requestedTitle` when one was given, `mermaid`, `svg` or `markdown` as sent, or `options`), `render` (`ok`, `error` with
  `renderError`, or `pending` while no client has reported this revision), and `selection` (the text the user has
  selected in the pane for this revision, null when none); `rejected` (`revision`, `error`) when the latest call
  was refused and rolled back. It is a separate tool rather than an action on `visualize` because `visualize`'s
  schema requires `type`. Verdicts, refusals and selections are in-memory beside the store,
  forgotten with the workspace; an adopted drawing reads `pending` until a pane reports it.
- `visualize_clear` (no arguments, bound to the calling terminal the same way, refused outside one) removes that
  terminal's own view for good: the drawing, its verdict, selection and last refusal leave memory, its Markdown file is
  deleted, its record under the agent session id is deleted (so a restart or a resume does not bring it back), and the
  workspace map without it is published, so the drawing leaves the pane and `visualize_read` answers `shown: false`; surfaces stay, and so does the pane while there are any. A
  detached drawing's Visualization tab stays open and shows its "No visualization" placeholder. With nothing shown it
  succeeds and publishes nothing. A later `visualize` call draws again from revision 1. It is a separate tool, like
  `visualize_read`, because `visualize`'s schema requires `type`. The plugin turned off removes the tool with the others.
- The renderer decides, and the agent hears it. Mermaid is parsed where it is drawn, so whether a diagram is
  valid is not something the host can answer. The tool run therefore waits (5 s) for a client to report, through
  the `report` method, what it made of that revision, and answers with the parse error as an error result when
  it failed. A refused drawing is rolled back: the last one that rendered is restored and published again, so an
  iteration's typo does not cost the user the picture they had, and the next attempt reuses the revision number
  the pane never showed. No client watching is not a failure: the wait times out and the drawing stands. A
  comparison has no Mermaid to fail on and settles the moment it is shown. Hand-written SVG gets the same verdict:
  the kit's `SvgSanitizer` refuses it with a reason, which is the render error.
- Hand-written SVG (`type: svg`, or an option's `svg` beside `mermaid`, which wins) is sanitized before it is
  parsed and draws through the same Svg.Skia path and pan/zoom view as Mermaid output. Refused: over 2 MB (UTF-8)
  or 10000 elements, malformed XML, DTDs and entities, processing instructions, a root other than `<svg>`,
  elements outside the SVG namespace, `script`, `foreignObject`, `iframe`/`object`/`embed`/`audio`/`video`,
  animation (`set`, `animate*`, `discard`), `handler`/`listener`, any `on*` attribute, `href`/`xlink:href`
  other than `#fragment` (or, on `<image>`, a `data:` PNG/JPEG/GIF/WebP/BMP), CSS `url()` other than `#id`,
  `@import`, `expression(` and `javascript:`. The XML reader has no resolver, so nothing is fetched from the
  network or filesystem. Theme: the root gets the pane foreground as `color` unless it sets one, and
  `currentColor`, `var(--fg)`, `var(--bg)`, `var(--accent)`, `var(--muted)` and `var(--border)` in attributes and
  `<style>` become the pane's text, surface, accent, muted and border colors (an unknown variable takes its
  fallback), re-applied on theme change. A missing `xmlns` is supplied.
- Markdown (`type: markdown`) draws `markdown` with the kit's `MarkdownPreview`, the same renderer as the Markdown
  preview (tables, HTML tables, code, fenced Mermaid, theme colors), with no workspace: images and links resolve to
  nothing. It cannot fail to render, so it settles when shown. It is a top-level type only, not a comparison field.
- A Markdown drawing is also a real file on the host, so what the user selects in it is an IDE selection like one in a
  file's Markdown preview. The source is kept exactly, with no title added, in a `visualize` folder of the host's state
  directory (private to the owner: folder and file are readable by nobody else), under one stable name per workspace and
  tab. It is written whole to a temporary name and moved over the old file, and only when the text changed, so a board
  that redraws often does not churn the disk. The file goes when the drawing is replaced by another kind, when the
  terminal closes (a resume of its agent session writes it again) and when the workspace is removed; files an earlier run of this host wrote and no live drawing
  owns are swept when the host half starts (the host remembers which it wrote, so another host sharing the folder is left alone). If the file cannot be written the drawing stays in memory only and still works.
  The drawing carries the file's path and `visualize_read` names it, so the agent can read it. The pane reports a
  selection as an editor selection of that file, mapped to source lines exactly as the file preview maps it (whole
  lines of the blocks touched; text that maps to none is reported unmapped), and reports it cleared when the selection
  collapses or the revision changes. Claude Code's IDE bridge, its chats and Codex's IDE context all take such a selection of a plugin's own document as the current one (one shared rule) until the user selects in or activates a real editor. Because the file lives on the host, a remote client reports the host's path. Diagrams,
  SVG and comparisons have no text source to quote, so they stay in memory and report only through `visualize_read`.
- The title names the companion once: `title`, else "Diagram", "SVG", "Markdown" or "Comparison". The arguments travel verbatim as
  JSON: the UI half renders them with the kit's `VisualizationCard`.
- A drawing belongs to the conversation, not to the tab. The live view is keyed by terminal, but every drawing
  is also written under the agent session id the terminal's agent record carries. When `OnTerminal` delivers a
  `TerminalAgentChanged` naming a session that has one, the store re-attaches it to the tab now reporting and
  publishes it as if just drawn, so resuming that agent session finds its diagram whatever terminal it resumed
  into, and a host restart does not lose it. An adopted drawing is flagged `Adopted`: the UI half does not open its pane (the saved layout keeps whether the user closed it, so closing by hand sticks across a restart); the next call draws normally and opens it. Re-adopting is idempotent: a tab already holding that revision is
  left alone. A tab that drew before it said which session it is is bound to that session when the event
  arrives, so the order of drawing and identifying never decides whether a resume can find it. Removing a
  workspace (`WorkspaceRemoved`) forgets both indexes.
- The store lives as long as the host half's module and an activation only connects its publisher, session
  lookup and persistence, so turning the plugin off and on keeps the live views.
  `BuiltinPlugins.All` builds a fresh module per read, so each host runtime in a process has its own store.
- The wire (`VisualizeContract`) for drawings: method `report` (the render verdict), method `get` (the snapshot for the
  `changed` state channel, keyed `workspaceId`; its result is the whole per-workspace map, not one terminal's
  entry, since the channel's key is workspace-only), method `select` (the pane's selected text for a shown revision;
  one for another revision is dropped), method `hosting` (a chat tab that hosts companions opened or closed, below). Every mutation publishes the whole workspace map on
  `changed`; the UI half keeps its own per-workspace map built from that.
- UI half: the companion's availability predicate subscribes to both state channels for the workspace it is asked about. A tab's first drawing calls
  `FocusCompanion`, so it opens the pane; a later revision only calls `Invalidate`, so the companion's
  title follows the drawing and a pane the user closed stays closed. One cleared and drawn again soon is a later revision here. The pane renders the card interactively (a diagram pans and
  zooms in place) and reports the verdict back through `report` once per shown revision, and the selected text (the kit's
  `VisualizationCard.SelectedText`: diagram labels or card text) through `select` after each pointer release or key
  when it changed. A publish for another
  terminal of the same workspace leaves an open pane, and its zoom, alone.
- A chat's child (its MCP token names the chat id as its tab key) is drawn like a terminal while the chat's tab is
  open: a chat tab is a companion host (the Chat plugin registers its document with `HostsCompanions`), the app reports
  the open and the close of such a tab to the companion's `HostChanged`, and the UI half passes that to the host half
  with the `hosting` method. The host half keeps those (workspace, chat id) pairs; a pair is host-side state only, so a
  host restart forgets it until the tab mounts again. The drawing is then a companion pane inside the chat tab (same
  split, close button, resizable width, strip above the body and per-chat view state as a terminal's) and the tool answers
  "in tereditor".
- A caller that is neither a live terminal nor an open companion-hosting tab (a chat whose tab is closed or not yet
  mounted, or any other token holder) is detected by the host at call time against the host's terminal list and its
  hosting pairs (`TerminalVisualization.Detached`, default false, so old payloads and adopted drawings are terminal
  ones; a tab that adopts a drawing clears it). Such a drawing is not a
  companion: the UI half registers the `visualization` document scheme and, when a detached drawing's revision
  arrives while it watches (it watches every workspace, not only those with terminals), opens one editor tab per
  workspace and key titled with the drawing's title at that moment. The tab renders the same pane, bound live to
  its key, so a later call updates it in place and the render and selection reports work unchanged; an update
  neither reopens nor refocuses a tab that exists, and closing it (the `Closed` hook) only forgets that it was open,
  so the next revision opens one again while `visualize_read` still answers. A workspace's first snapshot opens no
  tab (layout restore brings the tabs back, the pane shows "No visualization" until the store answers or if it
  holds nothing, e.g. after a host restart, since a chat has no agent session record to persist under). The seam
  opens tabs only in the active window's workspace, so a drawing made in another workspace waits until it is active.
  The tool's answer then says "in a Visualization tab" where a pane is told "in tereditor". Agents that run
  without a terminal and without a token still get "only available from a terminal".

## Surfaces: host half

- `A2uiStore` keeps one engine session per workspace and tab key (a terminal's tab, or a chat's id). The host engine
  validates and stores every message, answers `callRendererFunction`, and holds the data model the user edits (`edit`).
- `a2ui` (bound to the calling tab by its MCP token) takes `messages` (an array of message objects, at most 2 MB
  in all) and an optional `waitSeconds` (0 to 600). The result holds `surfaces` (id, component count, root present),
  `messages` (errors and renderer function responses this call produced, in the protocol's shapes and codes),
  `warnings` (integrity: dangling or unreachable components), `sinceLastCall` (client errors, agent function calls and
  `surfaceClosed` notes the agent has not seen) and, when it waited, `action` or `waited`.
- An action goes to the tab's waiting `a2ui` call. Without one, it becomes one line of text (`[A2UI action "name" on
  surface id] {json}`, controls replaced, cut at 4000 characters, always starting with `[`, so it is never a slash or
  shell command). When the client says it delivers it (`A2uiSendParams.ClientDelivers`: the user pressed the button in
  that client, which has the tab's `AgentPrompts` target), the text is handed back. Otherwise it is typed into a live
  agent terminal with no Enter (`A2uiSendResult.Typed`, which the pane states), or handed back for the chat's composer.
- Each change publishes `surfaces-changed` per workspace: per tab, the engine snapshot, a sequence number and the batch that made
  the last step. Snapshots persist in plugin state (`surfaces`) with the agent's folder; a closed terminal's tab goes.
- `media` loads an image for a client: a relative path, absolute path or `file:` URL only inside the agent's folder or
  the workspace (symbolic links resolved), or a web address the client asked for after the user's click or setting.
  Images only, at most 10 MB. `data:` URLs are decoded by the client.

## Surfaces: UI half

- `A2uiClients` keeps a client engine session per tab. A publish one step ahead applies its batch (a patch), any other
  restores the snapshot; the renderer's view patches controls by key either way, so focus, caret and scroll stay.
- A surface's header is one row: the title (metadata `title`, else the id), Preview and Source, and a small × that deletes the surface
  on the host; the agent learns it on its next call.
- `SurfaceViewHost` sends renderer output to the host off the UI thread. It asks the host to hand an action back
  only for the user's own Button press (`IA2uiViewHost.Send`'s `userAction`, set by the renderer's click handler alone)
  and only when `AgentPrompts.Find` has a target for the tab here. That text goes to `A2uiDelivery`. Any other returned
  prompt goes into the chat's composer through `ChatPrompts.Insert` (the chat must be mounted in this client);
  otherwise it is copied to the clipboard with a note.
- `A2uiDelivery` (one per activation) queues presses per tab and offers each in order through `AgentPrompts.StepAsync`
  (the rule is in the Agent UI kit's spec): idle at an empty prompt sends it (a terminal: bracketed paste, 250 ms, then
  Enter); a draft or an unknown state puts it in unsent; busy without a safe queue, a dialog or no prompt on screen
  writes nothing and keeps it. Kept presses are offered again every second; after a send the next waits 3 seconds, so
  the hooks can report the turn it started. A tab the host listed with surfaces and lists no more drops what waits; a
  tab it never listed (a chat with only inline A2UI) is left alone. The pane shows the note for its tab under the
  column, with Discard while presses wait and Dismiss otherwise.
- A link question sits at its surface's top and a modal in its middle; the pane scrolls to it when it opens.
- Settings (Settings › Visualize): `Always load web images` (`LoadWebMedia`, off). Off, a web image shows its address and a Load button.
- `A2uiChatRenderer` is registered with `ChatInlineRenderers` for the activation: chats draw A2UI in replies and tool
  results with a client session per row. A press goes through `A2uiDelivery` to the chat (a notification when it
  waits or goes in unsent), else into the composer; edits stay local, web images follow `LoadWebMedia`, and local
  files do not load inline.
- A Text component shows simple Markdown, and GFM tables as our extension (the basic catalog has no table component). A
  table needs a header row and a delimiter row (`|---|:-:|`); alignment follows the colons. It draws with the Markdown
  preview's table (`MarkdownTables`: borders, header and zebra fills, theme colors, light and dark) and scrolls sideways in a
  narrow pane. Cell text is A2UI text: links ask before they open, text is selectable. Tables of more than 200 rows or 24
  columns stay plain text. The Text control is a host panel, so a patch between prose and tables keeps the same control.
- Fenced code blocks in Text (``` or ~~~ with an optional language, GFM rules: a closing fence of the same kind and at least the
  same length, an unclosed fence runs to the end, a fence inside a line is inline code) are also our extension. They draw as the
  Markdown preview's code text (`MarkdownPreview.Code`: code font, lines and indents kept, no wrapping) in a framed box that
  scrolls sideways in a narrow pane. The code is selectable and part of the selection transcript. `--a2ui-render` checks it.
- A ```mermaid block in Text draws as a diagram, also our extension, in the pane and in chats: `MermaidBlock` (UI kit) renders it
  with the app's Merman renderer off the UI thread (no download, no network; the browser build uses its own platform renderer) in
  the theme's colors, renders again when the theme changes while it shows, and shows it as the Markdown preview does: natural
  width up to the pane's, at most 480 px tall, Ctrl or Cmd with the wheel to zoom, drag to pan, and full screen. A diagram that
  does not render says why and shows its source as a code block. `--a2ui-render` checks both, light and dark.
- A surface's header has Preview and Source buttons, the Markdown view's (`Ui.ModeButton`). Source shows the surface's component
  list and data model as indented JSON (`A2uiSession.SourceText`) in the read-only, highlighted editor frame: selectable and
  copyable. It follows later updates while it shows; Preview brings back the same drawn view. Chats do not have the toggle.
- Selection reaches the agent like a file selection. `SurfaceItem`
  reads the selection on pointer release and key up (`A2uiSurfaceView.ReadSelection`) and after each refresh. The `transcript`
  method has the host write the surface's shown text (each prose block and table cell on its own lines) to a private file under
  `<state dir>/visualize/`, beside the Markdown drawings' files (`VisualizationFiles` owns both and sweeps leftovers); it then reports an editor selection of that file through `IPluginEditors.ReportSelection`, mapped
  to the lines of the selected block. So Claude Code's IDE bridge, Codex, omp and the chat chip take it as they take Visualize's
  Markdown drawing. An empty selection, a patch that rewrote the selected text, the Source view and a closed surface report
  none. Selection lives in one text component or table cell at a time: the view has no selection across blocks. Chats that
  show A2UI have no selection forwarding. The files go with their surface or tab.
- A press anywhere on a clickable control works it once, on its words too: a Button and a Modal's trigger make every Text inside
  them take no pointer input (`RenderClickable`, decided again at each refresh, since a component can move), and checkbox labels
  and options are made that way. Such words cannot be selected; all other text, a card's and an open modal's too, can.
- Tabs headers use the size and density of the app's other tab strips: 12 px text in a 28 px row, one row that scrolls
  sideways when the tabs do not fit (`A2uiStyles.axaml`). Every tab stays reachable by scroll or keyboard.

## What agents are told

One prompt contribution, `visualize` (H20, order 10, `VisualizeHost.Guidance`): when to draw, when to send a surface, that both show
together, and `A2uiStore.TextFeatures` (what a Text renders, our extensions included, and that it shows no HTML or images) and
`A2uiStore.MediaRules`, which are also in the `a2ui` tool description. A disabled plugin adds nothing. Claude Code, Codex and ACP
agents that take a system prompt get the item; Pi, omp and other ACP agents see only the tool descriptions. `PromptChecks` requires
every rule and bounds the length. Add a new Text extension to the shared text.

## Dependencies

- Allowed: the plugin API's root (contract), host (host half) and UI (UI half) entries, `Tereditor.A2ui` (both halves), and in the UI
  half `Tereditor.A2ui.Avalonia`, the UI kit, the Agent.UI kit (`AgentPrompts`), `Tereditor.Plugins.Chat.UI` (`ChatInlineRenderers`, `ChatPrompts`) and Avalonia.
- Forbidden: any other plugin, any `Tereditor.Host.*` or `Tereditor.UI` project.

## Turning it off

The plugin depends on no other plugin. Off in Settings › Plugins: the runtime lists none of the five tools and refuses a call through a
tool handle listed earlier; the pane, its strip and the settings section go; chats show A2UI payloads as plain text (no parsing, no
controls, no network). The host's stored drawings and surfaces stay and come back when it is turned on again, without a restart.
Outside this plugin, only the builtin lists (`BuiltinPlugins` in Host.Core and the UI) name it; the chat folders' `ChatA2ui`
only recognizes the MIME type and is chat data.

## Trust

Agent surfaces are untrusted. They run no code: functions are the basic catalog's 14 plus `@index`, regexes run
under the engine's limits, and there is no HTML. `openUrl` opens only http and https, and only after the user confirms
the address in the pane. A right click on a button whose action is `openUrl` (a link, in the pane and inline in chats) offers
"Copy link" and "Open link", the labels Markdown links use; Open link asks the same way a click does. A Markdown link
`[label](https://…)` inside a Text component is a real link too (http and https only; other addresses stay plain labels): a
click without a drag asks first, a right click offers the same two items, and Text stays selectable. Text inside a button
leaves the click to the button. Video and audio have no player: a card shows the address and an Open button (web addresses
open in the browser, local files are revealed). Sizes are bounded by the engine's limits (`A2uiProtocol`).

## Chats

Chats show a `visualize` call as an ordinary tool card (its title and type) and draw it in the chat tab's companion
pane (above), not inline, so the kit's card has no chat states (running, error result). A2UI content in a reply or tool result shows
inline through `A2uiChatRenderer`; an `a2ui` call's surfaces show in the pane.

## Framework adaptations

- The state channel and render report cross the existing plugin WebSocket RPC adapter remotely and remain typed
  calls in embedded mode. Register the pending render verdict before publication: an embedded client
  may report synchronously where a remote one sends a WebSocket message.
- The kit renders Mermaid off the UI thread through the pinned Merman native library (macOS, Windows, Linux,
  Android; the browser client uses its WASM build) instead of browser Mermaid. Pan and zoom use the same gesture math as PDF Preview (25–600%, toolbar factor 1.15).
  Comparison, diagram, error, navigation and companion frames are compiled Avalonia XAML.
- Diagram text and comparison cards are selectable and copyable in the pane (see the UI Kit spec).
- Theme rerenders update the existing diagram navigation control, retaining its zoom and scroll.

## Checks

`--visualize-pane` (both kinds in one column: filling, bounds, order, coming into sight, typing, clearing, closing, selections),
`--visualize-choice` (the chosen item, the Updated button, drawing again, deleting and creating again, the first item and other
companions, marked text), `--visualize-host`, `--visualize`, `--visualize-selection` (drawings), `--a2ui-conformance` (engine), `--a2ui-render` (renderer),
`--a2ui-submit` (sending a press: idle, busy, dialog, draft, unknown, discard, chats, user presses only), `--a2ui-plugin` (surfaces in
this plugin, and `A2uiToggleE2E`: all five tools off and on again in a workbench through the Settings › Plugins switch) and the chat
checks `PromptInsert` and `InlineA2ui` (plain text without the renderer) in `claude-chat-ui-transcript`.

## Remaining verification

Terminal ownership acceptance uses the HTTP MCP URL emitted by a real host PTY, then calls tools/list
and tools/call through that token. Unknown tokens are refused. A drawing reaches the owning terminal's
companion while another window is active and leave unrelated terminals without a drawing.

The focused checks also cover the Markdown file: exact content, privacy, no rewrite for unchanged text, one file per tab, removal on replacement, terminal close and workspace removal, the orphan sweep, the in-memory fallback, and in the companion the selection reaching the editor-event stream with that path and the source lines, then clearing.

The focused checks cover `visualize_clear` (own view only, session record, Markdown file, publish, idempotent, redraw, refusal outside a terminal) and `visualize_read` (nothing shown, diagram, comparison, failed parse, selection, another
terminal's and no terminal's call, over the runtime's MCP table), shape/schema fields, revisions, whole-workspace snapshots and streams, timeout,
cancellation, immediate embedded reports, refusal/rollback and revision reuse, session binding/adoption,
workspace removal and host restart, and chat callers: the flag and both answers, a registered chat tab being a pane host and its close returning to a tab, adoption by a terminal clearing it. The chat view inside the companion frame (pane arriving, close, reopen at the same width) is a headless Claude chat UI check; the strip and the window wiring (`FocusCompanion`, the layout key) need real windows and are not covered. Headless local and WebSocket RPC windows cover diagram/comparison companion
mounting, title, toolbar/wheel zoom bounds, theme navigation retention, close/reopen and rollback.
The WebSocket RPC fixture's terminals now run on that remote host's PTYs: their emitted HTTP MCP URL lists
and calls visualize, refuses unknown tokens and returns renderer refusals. Both local and WebSocket RPC
cases deliver an update to the owning terminal's closed pane while another window stays active, leave it closed until its strip is pressed; the unrelated
window does not receive the drawing.

The same E2E drives a chat caller (a synthetic call carrying a chat id's terminal token, as the chat host's child would send; the
fake child of the chat checks cannot call MCP tools): one document tab per key, in-place update of the same pane, no
terminal tab or companion, layout remount through disabling and enabling the plugin, the placeholder, and a tab
reopening after it was closed. Focus preservation on update is not asserted.

The local and WebSocket RPC companion checks also cover every comparison option's description, pros, cons and
single recommended badge; one versus two columns across the 640 boundary as the companion width changes;
drag panning of a zoomed diagram; splitter resizing that expands the diagram viewport, with width restored
after close/reopen; a second terminal of the same workspace receiving only its own drawing;
and disabling then re-enabling the plugin, which unmounts every button and pane and resubscribes from scratch.
The UI activation owns its per-workspace subscriptions and releases them in its disposer, since a companion
availability predicate has no unmount of its own.
These companion checks run wherever Merman loads (macOS, Windows, Linux); the Linux gate jobs in CI run them. They
widen the window so the terminal can give the companion more than 640 and still keep its own minimum.

Remaining before marking the port complete: deterministic remount render cancellation (the view cancels its
render on detach, but no check holds a render in flight), a terminal shown in two windows at once, native
appearance, published output and the full suite.
