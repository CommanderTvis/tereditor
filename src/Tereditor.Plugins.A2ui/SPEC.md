---
id: module-plugin-a2ui
type: module-design
status: active
title: Agent UI — A2UI 1.0 surfaces an agent sends, as a builtin plugin
parent: group-plugins-viewers
references: [module-plugin-api, module-plugin-ui-kit]
tags: [plugins]
---

# Agent UI — A2UI 1.0 surfaces an agent sends, as a builtin plugin

## Responsibility

Let an agent in a terminal or chat show interactive [A2UI](https://a2ui.org) 1.0 surfaces (basic catalog v1.0, MIME
type `application/a2ui+json`) and get the user's answers back. The `a2ui` MCP tool takes A2UI messages; the surfaces
open as a companion pane of the calling tab. `a2ui_read` returns them with the user's edits. A2UI 0.9.x is refused.

Projects: `Tereditor.Plugins.A2ui` (manifest, wire contract, settings), `.Host` and `.UI`. The protocol lives in
`Tereditor.A2ui` (`src/Tereditor.A2ui/SPEC.md`), the drawing in `Tereditor.A2ui.Avalonia`. The plugin is builtin and on.

## Host half

- What agents are told: one text, `A2uiStore.TextFeatures` (what a Text renders, our extensions included, and that it
  shows no HTML or images) and `A2uiStore.MediaRules`, goes into both the `a2ui` tool description and the instruction
  item (`A2uiHost.Guidance`, a tool-list prompt contribution, so a disabled plugin adds nothing). Claude Code, Codex and
  ACP agents that take a system prompt get the item; Pi, omp and other ACP agents see only the tool descriptions.
  `PromptChecks` requires the shared text to name each extension. Add a new Text extension there.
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
- Each change publishes `changed` per workspace: per tab, the engine snapshot, a sequence number and the batch that made
  the last step. Snapshots persist in plugin state (`surfaces`) with the agent's folder; a closed terminal's tab goes.
- `media` loads an image for a client: a relative path, absolute path or `file:` URL only inside the agent's folder or
  the workspace (symbolic links resolved), or a web address the client asked for after the user's click or setting.
  Images only, at most 10 MB. `data:` URLs are decoded by the client.

## UI half

- `A2uiClients` keeps a client engine session per tab. A publish one step ahead applies its batch (a patch), any other
  restores the snapshot; the renderer's view patches controls by key either way, so focus, caret and scroll stay.
- The companion `Agent UI` is offered while a tab has surfaces; a tab's first surface opens it. `ItemDetails` lists the
  surface titles (metadata `title`, else the id) and marks the shown one; a new surface comes to the front. The pane's header is one row: the title,
  Preview and Source, and the only close control, a small ×. It deletes the shown surface on the host, and the agent learns it
  on its next call; the next surface, if any, comes to the front. It sets `CompanionChrome.OwnsClose`, so the frame draws no ×
  of its own. The strip above the pane hides and reopens the pane itself.
- `A2uiPane.ViewHost` sends renderer output to the host off the UI thread. It asks the host to hand an action back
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
  surface, with Discard while presses wait and Dismiss otherwise.
- Settings: `Always load web images` (`LoadWebMedia`, off). Off, a web image shows its address and a Load button.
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
- The pane header has Preview and Source buttons, the Markdown view's (`Ui.ModeButton`). Source shows the surface's component
  list and data model as indented JSON (`A2uiSession.SourceText`) in the read-only, highlighted editor frame: selectable and
  copyable. It follows later updates while it shows; Preview brings back the same drawn view. Chats do not have the toggle.
- Selection reaches the agent like a file selection. It was never wired before: the view only had selectable blocks. The pane
  reads the selection on pointer release and key up (`A2uiSurfaceView.ReadSelection`) and after each refresh. The `transcript`
  method has the host write the surface's shown text (each prose block and table cell on its own lines) to a private file under
  `<state dir>/a2ui/`; the pane then reports an editor selection of that file through `IPluginEditors.ReportSelection`, mapped
  to the lines of the selected block. So Claude Code's IDE bridge, Codex, omp and the chat chip take it as they take Visualize's
  Markdown drawing. An empty selection, a patch that rewrote the selected text, the Source view and a closed surface report
  none. Selection lives in one text component or table cell at a time: the view has no selection across blocks. Chats that
  show A2UI have no selection forwarding. The files go with their surface or tab, and a week-old leftover is swept at startup.
- Tabs headers use the size and density of the app's other tab strips: 12 px text in a 28 px row, one row that scrolls
  sideways when the tabs do not fit (`A2uiStyles.axaml`). Every tab stays reachable by scroll or keyboard.

## Turning it off

The plugin is on by default and depends on no other plugin. Off in Settings › Plugins: the runtime lists neither tool
and refuses a call through a tool handle listed earlier; the companion, its strip and the settings section go; chats
show A2UI payloads as plain text (no parsing, no controls, no network). The host's stored surfaces stay on disk and
come back when it is turned on again, without a restart. Outside this plugin, only the builtin lists (`BuiltinPlugins`
in Host.Core and the UI) name it; the chat folders' `ChatA2ui` only recognizes the MIME type and is chat data.

## Trust

Agent surfaces are untrusted. They run no code: functions are the basic catalog's 14 plus `@index`, regexes run
under the engine's limits, and there is no HTML. `openUrl` opens only http and https, and only after the user confirms
the address in the pane. A right click on a button whose action is `openUrl` (a link, in the pane and inline in chats) offers
"Copy link" and "Open link", the labels Markdown links use; Open link asks the same way a click does. A Markdown link
`[label](https://…)` inside a Text component is a real link too (http and https only; other addresses stay plain labels): a
click without a drag asks first, a right click offers the same two items, and Text stays selectable. Text inside a button
leaves the click to the button. Video and audio have no player: a card shows the address and an Open button (web addresses
open in the browser, local files are revealed). Sizes are bounded by the engine's limits (`A2uiProtocol`).

## Checks

`--a2ui-conformance` (engine), `--a2ui-render` (renderer), `--a2ui-submit` (sending a press: idle, busy, dialog,
draft, unknown, discard, chats, user presses only), `--a2ui-plugin` (this plugin, and `A2uiToggleE2E`: off and
on again in a workbench through the Settings › Plugins switch) and the chat checks `PromptInsert` and `InlineA2ui`
(plain text without the renderer) in `claude-chat-ui-transcript`.
