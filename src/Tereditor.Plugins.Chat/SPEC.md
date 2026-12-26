---
id: module-plugin-chat
type: module-design
status: active
title: Chat (shared contract and view)
parent: group-plugins-agents
---

# Chat (shared contract and view)

The conversation records and the drawn chat view that an agent plugin's chat mode uses. It has no plugin of its own: each agent plugin
serves the wire contract from its host half and registers its own editor document for the view. Three plugins have a chat mode: Claude Code
(stream-json), Pi (RPC) and ACP (the Agent Client Protocol). The seams below are what each agent protocol plugs into.

## Boundary

- `Tereditor.Plugins.Chat` owns `ChatContract` (items, header, push kinds, the methods and the `chatUpdates` state channel), `Ack` and
  the chat hosts' session lifecycle (below; internal, visible to the three chat hosts and the checks, not plugin API).
  It depends only on the Plugin API. A plugin lists `ChatContract.Methods` and `ChatContract.Updates` in its own `PluginContract`, so
  every method keeps the plugin's id as its namespace on the wire.
- `Tereditor.Plugins.Chat.UI` owns `ChatView`, the transcript list, composer, pickers and dialogs (internal; visible to the Claude Code,
  Pi and ACP UI projects and the checks), `ChatDocuments` (registering a plugin's chat document, opening chats) and `ChatAgent`.
- A `ChatAgent` is how a plugin describes itself to the view: display and short name, document scheme, icon, the terminal agent kind (so a
  session a terminal already runs is not resumed in a chat), a help link, the end of the "host has no chat handler" message, effort levels,
  `PickersWhenOffered` (the model and mode chips show only once the agent has listed something; ACP sets it), and the permission modes it offers with their words (`Modes`, `DescribeMode`). `ChatMode.Dangerous` marks a mode offered only while the
  session already runs in it.
- Chips under the input: an agent declares the chips its chats can show (`ChatAgent.Chips`, keys in `ChatChips`: environment,
  working directory, IDE context, Chrome, attach file, permission mode, context usage, token spending). The gear's popup opens by the gear and stays there while a toggle moves the gear (Kit `PinnedFlyout`); a second click on the gear closes it. It lists only those,
  and a chip the agent leaves out never shows, whatever the header says. A chip that is only sometimes there (ACP's mode picker before the
  agent lists modes) is declared and keeps its toggle. The view names no agent.

  | Chip | Claude Code | Pi | ACP |
  | --- | --- | --- | --- |
  | Environment, working directory, IDE context, attach file, context usage, token spending | yes | yes | yes |
  | Chrome (Claude's `--chrome` launch fact) | yes | no | no |
  | Permission mode | yes | no: one fixed mode | yes, once the agent lists modes |

  Each agent keeps its own choice of hidden chips (`ChatAgent.ChipChoices`) in its plugin's settings namespace, which the host stores and
  broadcasts: `ClaudeCodeSettings.ChatHiddenChips`, `PiSettings.ChatHiddenChips`, and `AcpSettings.ChatHiddenChips` keyed by ACP agent
  entry id (one choice per configured ACP agent). Null or absent hides the defaults (`ChatChips.DefaultHidden`: working directory, token
  spending). A toggle writes that one member through `UpdateSettingsAsync` (`ChatChipChoices.Member`), so the other settings are
  never re-sent; every chat of the agent, on every client, applies the choice on the settings broadcast. An ACP chat whose agent this
  client does not know yet asks the host (`chatAgents`), shows the defaults until the answer, and refuses a save until then rather than
  storing it under another agent. `--chat-chips` checks the popups per agent, an ACP chat whose agent arrives late, and the choices in
  host state through a real workbench. It also checks that the slash menu and the Skills list share the composer box's edges.
  The strip behind the chips has no fill of its own: the chat footer's chip row (`ChatChips`) sits on the chat page (`Ui.Surface`) and only the chips are
  drawn (`Ui.ChipFill`). A terminal's accessory strip is the one exception, because it is part of the terminal and fills with the terminal's own
  canvas (`Ui.Terminal`); the rows on it (Claude Code, Codex, environment) paint nothing. `--chat-chips` compares the strip's pixels with the surface
  around it in light and dark for Claude Code, Pi and ACP chats and for a terminal strip, and renders the footers to PNG.
- A code span or Markdown link in a reply that names a file (`path`, `path:line[:col]`, `path#Lline`, an absolute path or a `file://` address inside the chat's directory or the workspace) is a link only once the file is found: the view asks `Files` in the background, first in the chat's own directory (`Cwd`, for example a worktree the chat runs in), then in the workspace, and keeps the answer per reference (a miss is asked again after 15 seconds). Until then, and when nothing is found, it stays plain code. Layout never waits: it reads the answers from memory and the view lays rows out again when a file turns up. A click looks again; a file that is gone shows "File not found in this workspace" and stops being a link.
- A right click on a link in a row offers "Copy link" above Copy. A web link copies as written. A file link copies the file a click opens, from the answers already in memory: workspace-relative, or absolute when it was found in the chat's own directory, with `:line` when the reference names one; a reference not yet found copies as written. `--claude-chat-ui` (`CopiesLinks`) checks it.
- A right click anywhere in the chat's transcript, empty space below the last message included, ends the menu with "Copy Whole Conversation" (`ChatList.MenuItemsAt`; a subagent's dialog does not offer it). It copies every item in order as plain Markdown (`ChatConversationText`), read from the items, not the rows, so folded rows and rows far off screen are in it: `## You`, `## Assistant`, `### Thinking` (only a block with text), `### Tool: Name` with `Input:` and `Output:` blocks, and notices (so "does not show the earlier messages" travels with an ACP resume that has no replay). A subagent's items carry "(subagent)". Replies are their Markdown source. Every block sits in a fence one backtick longer than the longest run inside it (at least three). An image is "[image]", another attachment "[attachment: name]". Queued messages, permission and question requests and result markers are left out. A tool output the wire cut is fetched whole with `ItemDetail` first (a toast says so); if that fails the text says "[output cut: the rest could not be loaded]" and a toast names the error. The items and the whole outputs are read on the UI thread, then the text is built on the thread pool in slices, a toast says how many characters were copied, and a newer copy or closing the view cancels the older one. Check: `--chat-copy`.
- Chat rows read inline Markdown with their own scanner (`Markdown.Inline`), not the kit preview. Inline styles compose: code inside bold, italic, strikethrough or link text keeps its monospace face with the weight, slant and decorations around it, and no marker is copied.
- An opened thinking block (`ChatThinkingItem`, whichever agent sent it: Claude Code, Pi, ACP) is read as Markdown with the reply's reader and the same link rules, in a quiet style: muted italic body, headings at body size in bold, bold stays bold, inline code and fenced code stay upright. It is laid out as blocks that are realized only near the viewport, like a reply. While it streams there is no caret, and a marker still open in the last block (`**Prepar`) closes at the end so no asterisks flicker in; a finished block keeps unclosed markers as written. Images are not fetched (there is no image syntax). Copy and selection return the text as shown, without markers or fences. Check: `ThinkingMarkdown`.
- Allowed dependencies: Chat -> Api; Chat.UI -> Chat, Api.UI, Kit, Agent.UI. Plugins depend on Chat (and their UI on Chat.UI); the host
  core, UI, Android, Browser and the checks reach it through them. The host never depends on Chat.UI.
- The launcher (which presets start a chat, the resume menu) stays in the plugin: it knows the agent's command line, the view does not. A launcher that has no chat view yet shows the sessions the host lists with `ChatSessionPicker` (Chat.UI): the Past conversations list at the start button, loaded off the UI thread and canceled by a newer request. Pi and omp do this; omp, which has no chat mode, references Chat and Chat.UI for that list and for `ChatContract.Sessions` only (the boundary check allows it).

## Session lifecycle

The Claude Code, Pi and ACP chat sessions share one lifecycle (`ChatLifecycle`). Its rules:

- Closing a chat that is still starting leaves nothing behind. A start is a `ChatRun` with a token; closing or starting again ends it
  at once. A process or connection the start makes afterwards is released as soon as the start hands it over, and a start that has not
  made one yet makes none.
- One writer, an async loop and never a thread, decides what the session holds. It releases what an earlier start held (last taken
  first) before the next start runs, so a restart never has two agents.
- `Close` returns once what was already held is released; it does not wait for a start still under way. Disposal cancels and awaits
  every task the session started (starts, readers, flush and timeout timers, shell commands, side questions, turns and served agent
  requests) and every release. A start or connector that ignores its token delays disposal until it ends. A release itself is
  bounded: Pi gets one second to hear that its open dialogs were canceled before it is closed, so a Pi that reads nothing cannot
  hold up its own close.
- Pushes and status reports are posted under the session's lock and run outside it, in order, on a second loop. A snapshot is
  answered after everything posted before it, so it is never followed by an older push. Nothing is pushed after disposal. Claude
  Code still saves its chat record under the session's lock: a save queued behind the pushes could miss a host that is stopping.
- A host runs `chatOpen` and `chatClose` of one chat one at a time, in arrival order (`ChatTurns`). Opening a chat that is starting or
  running changes nothing, so two quick opens start one agent. ACP replaces a connecting agent only when the chat chose another one.
- A restart that a change asks for (effort, rewind) is dropped when the chat was closed since the change began. What an operation of an
  earlier child concludes later (an interrupt) does not touch the new child's turn.

`--threading-races` forces these orders through the sessions and hosts; the fixed cases run in the gate as `threading-races`. The gate
case `chat-lifecycle` drives `ChatLifecycle` and `ChatTurns` directly: release before the next start, a late resource released at once,
no restart after a close, outbox order, and disposal that waits for a canceled task and for a start still under way.

## Semantics

The semantics of the records and the view are those of the Claude Code chat (`src/Tereditor.Plugins.ClaudeCode/SPEC.md`, "Chat mode"
sections). A host that cannot do something the contract offers (queue editing, send-now on a queued message, rewind, fork, permission requests) answers that method with
an error and never produces the items that would make the view offer it: without the header flag `CanSendQueuedNow` there is no Send now button, with no message `Uuid` there are no rewind or fork buttons, and
with no permission or question items there is nothing to approve. The view's wording is neutral where it cannot know the agent
("Assistant"); anything else comes from the `ChatAgent`.

## Tab activity

A chat tab wears the mark an agent terminal's tab wears, whether or not its chat view is open: a turning spinner (the terminal's, 8 by 8) while a turn
runs or the agent works on something else (compacting), a warning dot ("Needs your input") while a permission or question waits, and nothing
otherwise (a finished turn, a failure or an idle chat leave no dot; the transcript says it). The mark is the tab decoration's adornment, always
returned for a chat tab and hiding itself, so a change never rebuilds the rail. The chat view subscribes only while its tab is open, so the host
publishes the state on its own small channel: `chatActivity` (state, scoped by `workspaceId`; snapshot `chatActivitySnapshot`, which lists every chat
the host has seen, idle ones included, so a client replaces a stale state after a reconnect). The host half feeds a `ChatActivityBoard` with the header
pushes it sends anyway and publishes one `ChatActivityPush` when a chat's activity changes; the UI half's `ChatActivityTracker` keeps one subscription
per workspace a chat tab was seen in, and nothing polls. ACP and Pi serve the channel; Claude Code reports a chat on its own status channel under the
chat id, as a terminal, and maps Running to working and Blocked to attention. Pi has no permission status, so it only shows the spinner. Codex and omp
have no chat. These tabs do not count in the quit confirmation of agents in a turn.

## Bash mode

A host that can run a user's shell command sets the header flag `CanRunShell` and serves `chatRunShell` and `chatStopShell`; the composer offers
bash mode only then (a leading `!` is plain text otherwise). `chatRunShell` starts the command and returns at once; the host streams one
`ChatNoticeItem` of category `bash-output` whose `Command` is the command, `Running` says whether it still runs, and whose `Output`,
`Error output` and `Exit code` sections hold what it printed (each cut at `ChatContract.OutputLimit` with a note naming what was left out) and,
for a failure, the exit code (`stopped` when the user ended it). `chatStopShell` ends the running command. Only one command of a chat runs at a time.
The finished cards are not a turn: the host carries them in front of the user's next message.

## Failure card action

A `ChatNoticeItem` of category `failure` may carry an `Action` (`ChatNoticeAction`: a `Label` and a `Command`). The view draws it as a button on the card. Pressing it opens a terminal that runs the command, for example a sign-in the user starts. Android and the browser draw no button, because they have no terminal to open. A card with no `Action` is unchanged.

It may also carry `Requests` (`ChatNoticeRequest`: a `Label` and an opaque `Request`), one button each. Pressing one hands the request to the agent plugin (`ChatEnvironment.RunRequest`); the view shows a problem it reports and does nothing else. The host brings the same chat back with its own pushes, so the view never opens the chat again for it: that would replace a sign-in still under way (ACP's sign-in card, `src/Tereditor.Plugins.Acp/SPEC.md`).

## Failure details

A failed or exited chat's `ChatHeader.Error` is one short line; `ChatHeader.ErrorDetail`, when the host knows more, holds the rest as plain text with credentials hidden by the host (`ChatSecrets`, shared with the debug log). The banner then shows Details beside Restart: a popup with the whole text, selectable in the code font, and Copy. A failure card (`ChatNoticeItem.Detail`) draws a closed Details row that opens to the same text. Today the ACP host fills both (`src/Tereditor.Plugins.Acp/SPEC.md`, "Failures"). `--acp` and the transcript gate case check the banner.

## Extension UI and one-mode hosts

A host can show what an agent's extensions ask or set. A text question without options (`ChatQuestion.Placeholder`, `Prefill`, `Multiline`) is
a text card; an empty text is a valid answer. `ChatHeader.Statuses` become footer chips and `ChatHeader.Widgets` text blocks above or below the
composer, one per key. When a host lists exactly one permission mode there is nothing to choose, so the view draws no permission picker; two or
more show it.

## Side questions

A host may answer `/btw <question>` itself: it shows a `ChatNoticeItem` of category `side-answer` whose `Label` is the question, `Text`
the answer (Markdown), `Running` true while it is answered and `Level` Error when it failed, in plain words. It is no turn: the agent never
sees it, nothing is added to the conversation, a revival does not bring it back, and the running turn goes on. The view draws it as a tinted
card apart from the conversation, with the question, the answer, a note that it is not added, and Dismiss, which calls `chatDismissSide`
with the item id; the host drops the item and cancels a question still being answered. `ChatContract.SideQuestion` says whether a text is one
(a leading `/btw` alone or followed by whitespace); the view sends such a text as typed, without the editor-selection mention in front.

## Servers card

A notice of category `servers` lists an agent's MCP servers: `Label` is the title, `Text` a line under it (while it reads, or when there is nothing), and each `ChatServerRow` has a name, a state in words, a `ChatServerTone` for its color, an optional
message and its own `ChatNoticeRequest`s, which work like the ones above. The host replaces the notice in place as states change. Only Claude Code's `/mcp` sends it today.

## Mention completion

`Files` searches the workspace for an `@` query. `CompletePath` (`ChatPathParams`: workspace, chat, the text as typed) lists one directory for a path query (`/`, `~`, `./`, `../`, a drive): directories first, then files, filtered by the last segment, at most 50, resolved against the chat's working directory and the host user's home; a missing directory is an empty list. A host that cannot serve it fails the call and the view uses `Files`. The method is additive, so the host protocol version does not change.

Every chat host (Claude Code, ACP, Pi) serves both methods through `ChatFileSearch`: `FindAsync` for `Files`, `ListPath` for `CompletePath`. `FindAsync` ranks the files the host lists (`IPluginHostContext.ListFilesAsync`), so files in checked-out submodules are found too. Both run on the host that runs the agent, so `~` is that machine's home, off the UI thread, and a listing reads at most `MaxScanned` (5000) entries and stops when canceled. The view treats a quoted mention as one word: after `@"` the text up to the next quote is the query, a chosen folder with spaces inserts `@"/a/My Docs/` with the quote still open (so the next level lists inside it), and a chosen file closes the quote and adds a space (`ChatView.MentionToken`, `MentionInsert`). Choosing a folder always opens its next level, from either search. The text goes to the host as typed; each host turns it into the form its agent takes (see the ACP, Pi and Claude Code specs). Check: `--chat-mentions` (host listing and Pi's message, then the menu in the Claude Code, ACP and Pi chats with the four prefixes, a folder with spaces, the sent text, and the ACP composer rendered with a list in light and dark under `artifacts/chat-mentions`).

## Pasted text

A text paste of more than 10 lines or more than 1,000 characters goes into the composer as one token, `[Pasted text #N +K lines]`
(`+1 line` for one), and the view keeps the text beside the draft (per chat, client-local, like the local draft copy). N counts the
draft's big pastes from 1 and starts again after a send; K is the paste's line count. A send replaces every token by its text, so the
agent and the transcript get what was pasted (the whole message is trimmed), and history recalls that text. The token is one unit: Backspace after it and Delete
before it remove it whole, and a caret moved into it goes on to its edge (a selection is left alone). A token edited by hand no longer
matches and is plain text. Cmd+Shift+V (Ctrl+Shift+V), and "Paste as plain text" in the box's menu, paste the text itself; "Expand
pasted text" in that menu puts back the token at the caret, or every token when the caret is on none. Bash mode always pastes plainly.
Press the paste shortcut again (Cmd+V, or Ctrl+V on Windows and Linux; Shift+Insert and the menu's Paste count too) within 3 seconds
of a paste that became a token, and the token is replaced by the full text. This only works while the box is as that paste left it: the
caret still sits at the end of the token, nothing was typed or moved, and the clipboard holds the same text. Any other key, edit or
caret move ends the window. While it is open the paste note says "Press Cmd+V again to paste all N lines" and names Cmd+Shift+V; the hint
is not shown on Android, which has no paste key.
The shared draft carries the expanded text, so a host restart or another client shows the pasted text in full; a rebuilt view in the same
process keeps the tokens.

## Image pointers

A pasted, dropped or picked image goes into the composer as one token at the caret, `[Image #N]`, with a space on each side that needs
one. The view keeps the image (bytes, media type, path) beside the draft, per chat and client-local, and the token is the only handle:
an image is sent exactly when its token is in the text. N counts the draft's images from 1 and starts again after a send; a new number
goes past every `[Image #N]` already in the box, so a token recalled from history is never confused with
a new one. Backspace and Delete next to a token remove it whole, and a caret moved into it goes on to its edge. Deleting the token, or
the close mark of the image's preview chip (still drawn, with its thumbnail), drops the image; Undo that brings the token back brings the
image back too, because the view keeps it until the send. A token typed by hand with no image behind it is plain text. A file image is
read off the UI thread and the send waits for it. A PDF is still a chip. In bash mode an image is refused with a note.
The text keeps the pointer: the agent gets `[Image #1]` in the prompt and the image as a content block (Claude Code `image` block,
ACP `image` block, Pi `images` entry), and the attachment is named "Image #N", so the transcript bubble shows the pointer in the
text and draws no second chip for it.

Up or Down recall of a sent message brings back its text and its images: its `[Image #N]` tokens resolve to the images it was sent
with, under the same numbers, and the send carries them again. The draft's own images wait beside it and come back on Esc or on Down past
the newest entry, so a draft's image never answers a recalled token. Images live in memory only: they are not written to the project or to
host state (the persisted recent prompts keep text alone), so after a restart a recalled token is plain text. Kept images stay under 64 MB
across all chats, the oldest dropped first. A pointer whose image is gone recalls as plain text, and the composer's note says so.

## Shared draft

The composer's unsent text is host state, so one user on several clients (a desktop and a phone) sees and edits the same draft. It is
text only: no carets, selections or typing indicators are shared, and two people are never assumed to type at once. Attachments are not
shared: they may be bytes held in the client's memory (`ChatAttachment.Data`, up to 8 MB), so each client keeps its own and the draft
record's `Attachments` stays null (reserved for path-only attachments later).

A workspace row dragged from the rail, or a Files pane entry, dropped on a chat writes its absolute host path at the caret (over a
selection), quoted like a mention when it has spaces or quotes, with a space around it as needed; it is never sent and makes no
attachment chip. The chat sets the kit's `FileDrop.InsertPath`; the workbench accepts only paths from its own rail or Files pane and
outlines the composer (`FileDrop.Active`) while one is over. Files from outside the app are not accepted yet.

- Record. `ChatDraft(Text, Revision)` with `Attachments` (reserved, null) and `Origin`. `Revision` is a monotonic long per chat that
  never goes back, also across a clear and a host restart; revision 0 is "the host has never stored a draft for this chat".
- Reading. The `chatSnapshot` list starts with a `ChatDraftPush` (kind `draft`: workspace, chat, draft), also for a chat whose child is not running; later changes
  arrive on `chatUpdates` as the same push. A host that does not serve the draft answers `chatSetDraft` with an error and never pushes one;
  the view then keeps its draft client-locally (a static per-process map) and stops syncing.
- Writing. `chatSetDraft(ChatSetDraftParams: workspace, chat, BaseRevision, Text, ClientId)` returns the new `ChatDraft`, whose `Origin`
  is the `ClientId`. Today the host is last-writer-wins on the whole text: it ignores `BaseRevision` for ordering, assigns the next
  revision and broadcasts, unless the text equals the current one, when it changes nothing and returns the current record. Text over
  100,000 characters is refused. A client ignores a push whose `Origin` is its own id (the reply already told it the revision) and a
  push whose revision is not newer than the highest it knows.
- Reserved extension (not implemented). Host-ordered edit operations replace last-writer-wins without changing clients that already send
  `BaseRevision` and read `Revision`: `ChatSetDraftParams` gains an optional `Edit` (`replace range [Start, End) with Text, against
  BaseRevision`); the host transforms it over the edits applied since `BaseRevision`, applies it, and the push carries the edit with the
  new revision. A client that sends whole `Text` keeps working because the host treats it as one replace of the whole range.
- Persistence. The Claude Code host keeps the drafts in the plugin's user state (see the Claude Code SPEC), bounded and saved after a short
  debounce; a client reload, another device or a host restart shows the draft again. The Pi host keeps one draft per chat in memory only,
  so a host restart loses it. The ACP host serves no draft, so its view keeps the draft client-locally. It is cleared when the message is sent and when the
  chat's workspace is removed.
- Send. `ChatSendParams` carries `DraftRevision` and `ClientId`. The host claims the revision atomically: a send whose `DraftRevision` is
  at or below the revision a previous send already consumed is refused with `ChatContract.AlreadySent` and sends nothing; otherwise it
  sends what the client typed (also from a stale revision), and then clears the draft and pushes an empty draft with a new revision. A
  send that fails releases the claim and keeps the draft. A send without `DraftRevision` (a launcher prompt, a queued edit) neither
  checks nor clears.
- Client apply rule. The client sends its text about 250 ms after the last keystroke, on focus loss, on detaching and before a send, with
  the async request, never on the UI thread's I/O. A remote draft replaces the input only when the input equals the text the client last
  sent or applied and nothing is in flight; the caret keeps its logical place (at the end stays at the end). Unsent or in-flight local text
  wins for that moment and is sent again as the next revision. While the input has focus and the user typed within the last 400 ms the
  replacement waits (the text box exposes no composition state cheaply), then applies only if the input is still clean. History recall
  (Up/Down) and its stash make the input differ from the last sent text, so a remote draft never replaces a recalled prompt.
  Input history is one state machine (`InputHistory`, per chat, kept across tab switches): Up recalls only from the first line and Down only
  from the last; on a draft or an edited recalled entry the first Up only moves the caret to the start, a second recalls; the draft (text and
  selection) is stashed and comes back on Down past the newest entry or on Esc; editing a recalled entry never touches the stash; sending clears it.
  "First" and "last" line are the text layout's visual lines, so soft-wrapped lines count. When not browsing, Up on the first line with the caret
  after the start moves the caret to the start (then recalls, if there is history), and Down on the last line with the caret before the end moves
  the caret to the end; elsewhere Up and Down are plain caret movement, one line.
  The view
  shows a quiet note under the input when a send is refused as already sent.

## Debug log

A host may keep a log of the raw lines it exchanges with its agent process (today only Claude Code, with its Debug mode setting on). It is optional: `ChatHeader.DebugLog` says the host keeps one, `chatDebugLog` (`ChatKey` to `ChatDebugLogResult`) returns it oldest first, `chatDebugClear` empties it, and new lines arrive as `ChatDebugPush` (kind `debug`) batches on `chatUpdates`, not in the snapshot. Both methods stay out of `ChatContract.Methods`; a host that serves them adds them to its contract. A `ChatDebugEntry` is a sequence number (increasing, never reused after a clear), time, direction (to the agent, from it, stderr), size in bytes, type, a one-line summary and the text with credentials already hidden by the host, so a remote client never receives them. The view drops a push it already holds (sequence not newer) and keeps the last `ChatDebugLimits.MaxEntries` (2000) lines or `MaxChars` (8 MB) of text, whichever comes first. With a log, the "+" menu has a "Debug log" check row that opens `ChatDebugPanel` over the transcript: a "Credentials are hidden" note, a count, Copy all and Clear, a filter box (matches a line's type or summary), a "Stream events" toggle (`stream_event` lines are hidden until it is on), and a virtualized list whose rows show direction, time, size and summary, open to the read-only pretty-printed JSON (first 64,000 characters; Copy has all) and have their own Copy. `--claude-chat-ui` checks the panel and `--claude-chat-host` the host half.

## Serving another agent protocol (ACP)

The ACP plugin (`src/Tereditor.Plugins.Acp/SPEC.md`, Early support) implements this mapping; the gaps listed below are the ones it lives with.

An ACP agent needs no view change: its plugin supplies a `ChatAgent` and a host half that serves `ChatContract` over the ACP connection
(stdio JSON-RPC to the agent process). The mapping:

| ACP | ChatContract |
| --- | --- |
| `initialize`, `session/new`, `session/load` | `Open` (new, resume by `ResumeSessionId`, `AgentId` for a chat that has no agent yet); `Sessions` lists the agent's sessions (`session/list`) or the ones tereditor started; capabilities decide which items and methods exist, and `ChatHeader.NoResume` hides the past-conversations row and command for an agent that opens no session (ACP spec, "Earlier conversations") |
| `session/prompt` turn | `Send`; `ChatStatus` Running for the turn, Idle on its stop reason (`end_turn`), a Failure notice for `refusal` or an error; `session/cancel` is `Interrupt` |
| `agent_message_chunk` | a `ChatAssistantItem` with `Streaming` growing in place by id, then final |
| `agent_thought_chunk` | `ChatThinkingItem` |
| `user_message_chunk` (replay on load) | `ChatUserItem` |
| `tool_call` / `tool_call_update` | `ChatToolItem` keyed by `toolCallId`: `kind` and `title` give `Name` and `Summary`, `status` maps to `ChatToolState`, content and locations to `Output` and `FilePath`; `ParentId` comes from Claude Code's adapter meta (`_meta.claudeCode.parentToolUseId`; see the ACP plugin spec) and is null otherwise |
| `session/request_permission` | `ChatPermissionItem` (options become the answers, `RequestId` the JSON-RPC id), answered with `Answer`; the call stays open until answered |
| `plan` | an assistant item or a notice; the contract has no plan record |
| `available_commands_update` | `ChatHeader.Commands` |
| session modes and `current_mode_update` | `ChatHeader.PermissionModes` and `PermissionMode`, set by `SetPermissionMode`; the words come from the agent's `ChatAgent.DescribeMode` or from the mode names the agent sends |
| session models and the model config option | `ChatHeader.Models` and `Model`, set by `SetModel` |
| other config options | `ChatHeader.Options` (select or boolean, with the agent's labels and descriptions), set by `SetOption`; the method is not in `ChatContract.Methods`, only a host that offers options serves it |
| `usage_update` | `ChatHeader.Usage` |

The ACP client methods the agent calls (`fs/read_text_file`, `fs/write_text_file`, `terminal/*`) are served by the host half from the
workspace, never by the view.

### ChatContract gaps for ACP

- Permission options: `ChatPermissionItem.Options` lists `{id, label, kind}` as the agent sent them. When it is not empty the card shows exactly
  those answers and `ChatAnswerParams.OptionId` names the chosen one; `Allow` only repeats whether its kind is an allow. Claude Code leaves
  `Options` empty and keeps its own three answers. `ToolKind`, `Locations` and `Diffs` carry what the call is. ACP has no rejection reason, so such a card has
  no reason box. An option's `Warning` is the agent's own warning about that answer (Antigravity's "allow always" for a risky tool, read by
  ACP only where a child plugin names it): plain text the card shows under the answer, prefixed "<agent> warns:".
- Plans: no record for an agent's task plan with entry status; today it is text.
- Content blocks: user and tool content are text, images and documents (`ChatAttachment`); ACP resource links, embedded resources and
  audio have no record. Tool diffs (`Diff` content) reach a tool card only as `FilePath` and `-`/`+` lines of text; a permission card has the old and new text.
- Tool kinds: tool cards pick their layout by Claude Code tool name (Bash, Edit, Read, Grep, ExitPlanMode...). An ACP tool has a `kind`
  (read, edit, execute, search, fetch...) but its own title; the card falls back to the generic layout until the kind drives it.
- tereditor's own MCP tools (server `plugin_tereditor_tereditor`, `tereditor` or `plugin:tereditor:tereditor`) read "tereditor [LSP navigate]" with a short line from the call's input (operation and query, first path, search query, title, id, description); the long `workspace` argument is never shown, in the header or the expanded IN row.
- Header fields that only Claude Code has (`Chrome`, `ChatQuestionItem`'s AskUserQuestion shape, rewind and fork by message uuid,
  `StopTask`) are simply never set by another host; ACP has no equivalent of rewind or fork except `session/fork` where offered.
- Session list: `ChatSessionInfo` has id, title and time, which fits `session/list`; paging and `cwd` filtering are not modeled.
- Model and mode discovery assume the header carries the lists; the ACP host flattens the agent's session config options (with categories
  and values) into models and modes, and gives every other option a chip (`ChatHeader.Options`).
- Authentication (`authenticate`, agent auth methods) has no contract method; the ACP host shows it as a failure card whose buttons are
  `ChatNoticeRequest`s ("Failure card action" above).
- A chat tab registers its document with `HostsCompanions`, so the app embeds companion panes (the `visualize` live view, for one) beside the conversation as it does for a terminal; the chat view itself knows nothing of them.

## Narrow layouts and selection

A chat document asks the dock for 360px beside another document (`ChatView.MinDocumentWidth`, the dock's minimum widths). Below that (phone, narrow window) the composer keeps its placeholder on one line cut with an ellipsis, Send stays inside the view, the footer chips give way by density level and, when they still do not fit beside the "+", flow one by one (`ChatFooterPanel`, `ChatChipFlow`): as many as fit stay on the first row beside the "+" and pie, the rest continue on rows that start at the left edge under the "+" (the "+" button has no side padding, so its glyph and the continuation chips share that edge). The "+" and pie are chip height, one chip gap apart, and centered on the first chip row with the first chip one gap after them; the usage hint adds no margin of its own; when all fit in one row they stay at the right; a chip is never squeezed or clipped (one wider than the pane shortens with an ellipsis), never overlapping, and rows keep a text column of at least `ChatRowLayout.MinTextWidth` (120px) so text wraps between words. The input has no minimum width and clips at its own edge, so it never runs under Send. `--claude-chat-ui-composer` (`NarrowComposer`) lays the composer out from 200 to 600px, idle and running, at 100% and 150% zoom, and asserts the icon gaps, the first chip gap, the icons' vertical center on the first chip row, the left edge shared by the "+" and row 2, no chip leaves the footer, no two controls overlap and the input ends before the send controls. Real macOS font metrics and the screenshot's zoom are not covered by it.

A row's hover-only controls show while the pointer is over it. A selected prompt also keeps Rewind and Fork visible; selecting a reply does not show its code-copy buttons. A selected, focused row wears an accent frame around its content: for a prompt the bubble plus its Rewind and Fork strip, for a reply its text. The frame uses the card radius of the prompt bubble. Around a prompt it sits `SelectionPad` (3px) outside the bubble on all four sides; around a reply or any other row it sits `TextSelectionPadX` (6px) outside at the sides and `SelectionPad` above and below, so it never touches the text.

Keyboard focus on a link (a code span that names a file, or a web link) is a background wash, never an outline: a link that wraps is one Tab stop, and the wash covers each of its lines inside that line's box, so it never crosses the selection frame or the text beside it. Hover washes a link without growing past its line box. Other targets (buttons, copy) keep their accent outline. Check: `WrappedCodeLinkFocus`.

At most one hover box and one focus ring exist, and each fits its row. Both keep a target (kind, argument, group) with the bounds it had in the layout it was found in; every frame the list matches the target to the row's current layout and moves the outline to where the target is now, or drops it when the target is gone (a folded or reflowed row, a removed row, a row scrolled out of the drawn range). The focus ring also ends when another row is selected, by key or by pointer. Check: `--chat-outline`.

The background-item strip above the transcript (`ChatTaskStrip`) holds only running tasks: subagents, shells, monitors and workflows. Each task is one 26px line (`ChatTaskUnit_<id>`): its chip, then a 26px stop button 2px to the right, with 2px between lines. The strip never takes more than a quarter of the chat height, and never more than three lines on a pane shorter than 480px; past that the list (`ChatTasksScroll`) scrolls inside itself, so the thread keeps its room and every stop button stays reachable. With more than three running items the strip shows one summary row (`ChatTasksSummary`, for example "5 subagents · 7 shells running") with a chevron, and the list is folded. The chevron row opens and folds the list; the choice is kept while the chat is open. The cap is read from the chat's size and applies on every resize; the strip does no I/O. Every agent chat shares this view. Check: `--claude-chat-ui` case `StopButtonsStayWithChips` (12 items at three pane sizes: collapsed summary, toggle, cap, scrolling, compact rows).

A workflow (`ChatToolItem` named `Workflow`) reads at a glance, closed. The header is "Workflow", its name and, while it runs, its phase (that of the latest running agent). Under it is one line: the done count ("3/6"), a thin bar (done in green, then failed in red) and the state ("Running", "Done", "Failed" or "Stopped"), with the number failed and, once ended, the duration. The task id is never in that line: it is its tooltip and a line of the open card. A closed card then shows a chip per agent with its label and state (a turning spinner, a check, a cross, a circle for one not running) and its latest text as the tooltip; past 16 chips the failed and running agents keep their places and "+N more" counts the rest. Failed agents are also written out under the chips (three at most, then "+N more failed"), and so is the reason of a run that failed as a whole. The open card replaces the chips with one row per agent under its phase: its latest activity, or its short result or error. Drawn rows cannot turn a mark, so the list lays a `ChatSpinner` over each running agent in range; an ended run has none. In the strip a workflow keeps one title, its name (else its description), with the count ("3/6") and any failures, never the latest agent's name. Check: `--claude-chat-ui` case `WorkflowDisplay`, `--claude-chat-host`.

"Jump to latest" shows only when the view let go of the end and is more than a quarter of a screen above it, so never when the conversation fits. Showing a row in a conversation that fits keeps following the end. Check: `WorkflowDisplay`.

Text starts at the same x in every kind of row. A prompt's bubble sits `Pad` (12px) from the edge and pads its text by `BubblePad` (12px); every other row (reply text, lists, code blocks, thoughts, tools, errors, attachments, notices, streaming) insets its column to `TextStart` (`Pad` + `BubblePad`, 24px) and mirrors that on the right, so the scrollbar side stays balanced. A check measures this from 900px down to 200px (`TextStartsAlign`).

Search history is a row of the composer's "+" menu, not a button in the prompt box; it opens the same prompt and conversation search. It has no keyboard shortcut.

## Find in chat

Find in Chat (`ChatView.Find.cs`, `ChatFind`, `ChatList.Find.cs`) opens the kit's find bar (`FindBar` with an `IFindSource`) at the top right of the transcript: the same look, the count as `3/17` (screen readers hear "3 of 17"), Enter for the next match and Shift+Enter (or Mod+G and Mod+Shift+G) for the previous, both wrapping, and Escape to close. It has no case toggle, because the editor's find has none; matching ignores case. The bar is made the first time it opens.

- Opening. The keymap action Find in Chat (`KeymapActions.FindInChat`, Mod+F: Command-F on macOS, Ctrl+F elsewhere) runs only while the keyboard focus is inside the chat (the transcript, the composer or the bar): the view is an `IFindScope` and the window asks `FindScopes.Focused`. An editor or document with its own find handles Mod+F before the chord reaches the window, and with the focus in a terminal or anywhere else the chord goes on unused. On macOS, Edit › Find in Chat does the same and is enabled while a chat has focus; Edit › Find keeps the Command-F key equivalent and forwards the chord to the focused control, which in a chat reaches this command.
- What is searched. Every row of the transcript, not only the rows laid out: each row's selectable text as it reads unfolded (prompts, replies as rendered text, not Markdown source, so a link's address is not a match; tool call titles, input and the output the card shows; thinking text; notices). A tool output cut by the card or the wire is searched as far as the card shows it. A subagent's own messages live in its thread dialog, which has no find bar.
- Threads. Row texts are read on the UI thread in slices of about 8 ms and kept by row revision, so a later query reads nothing again; the matching runs on the thread pool over that copy. A newer query or a closed bar cancels the run, and a stale result is dropped.
- Matches are a row id and an offset into that text, like the selection, so they outlive virtualization. Every match the drawn rows show gets a faint wash in the theme's warning hue and the current one a stronger wash with an accent ring; the selection is left alone.
- The current match. A new query starts at the first match from the top of the viewport down. Stepping scrolls the match into the upper third of the viewport unless it is in view, through the reading anchor, so the list lets go of the end and heights corrected above do not move the match away. A match inside a folded tool call, thinking block or long prompt opens that block; the count does not change.
- Streaming. While the bar is open, changed rows are searched again 150 ms after the last change; the current match stays the same match, and the view does not move.
- Escape in the bar closes it and does not interrupt a running turn. Closing clears every highlight and gives the focus back.

Check: `--chat-find` (an 800-row chat: the count over folded and never-drawn rows, link text but not link address, the wrap both ways, a match far above the viewport scrolled into view, the exact highlights the drawn rows show, folded thinking and tool blocks and a long prompt folded under "Show more" opened by stepping, a streamed match joining the count, a refresh overtaking a new query, Mod+G, no match, Escape while running, highlights cleared on close, and the command's focus scope; then a 20,000-row chat where no stretch of UI-thread work passes 250 ms and a second query reads no row again). `--commands` presses Mod+F through the workbench window in both platform spellings: it opens find only with the focus in a find scope. Only a real macOS run shows that Command-F from the menu bar reaches the chat and that the native Edit menu enables Find in Chat by focus.

## Inline A2UI

A reply or tool result may carry A2UI 1.0 messages (`application/a2ui+json`). `ChatA2ui` finds them: an ACP or MCP
`resource` block with that MIME type (`text`, or a base64 `blob`), or tool output that is nothing but A2UI messages
(each with `"version": "1.0"` and one known kind). ACP folds both into `ChatAssistantItem.A2ui` or `ChatToolItem.A2ui`;
the Claude Code and Pi folders read tool results the same way. The payload is JSON Lines, at most 512 KB; a streamed
block appends. Unverified: whether Claude Code's stream-json and Pi's RPC pass an MCP `resource` block through as such;
a resource flattened to text is still found when the text is only A2UI messages.

The chat view does not render A2UI itself: `ChatInline` gives each row with a payload a slot, and the renderer the
Visualize plugin registers while it is on (`ChatInlineRenderers.RegisterA2ui`, a `ChatInlineRenderer`) fills it. With no
renderer registered, the slot shows the payload as plain text (`ChatPlainPayload`, at most 4000 characters): nothing is
parsed, loaded or run. A registration or its end makes every embed again with the new renderer, without a restart.
The row layout reserves the embed's measured height (`ChatRowLayout.EmbedTop`), the list places the control in that
slot and hides it out of range, and a height change lays out that row again. Embeds are kept across layouts (at most 50
per list), so a grown payload patches in place and keeps focus and caret. The list's selection and keys leave the
embed alone. A renderer reaches the composer and the link opener through `IChatInlineHost` (`ChatView.InsertPrompt`,
unsent, and the chat's workspace and id); `ChatPrompts.Insert` does the same for the Visualize pane. A mounted chat is
also an `AgentPrompts` target (Agent UI kit spec), through which a surface's button press is sent: `ChatPrompts.InputStatus`
makes a pending permission or question (or `AwaitingPermission`) a dialog, Running and Starting busy, Idle idle, and
Failed or Exited unknown. While Running a press goes at once (`SendsAtOnce`) as a `chatSend` with `Now`: Claude Code
and Pi take it into the running turn and do not stop it; ACP cannot, so it stops the turn (one "Interrupted", the agent's
echo of the cancel is dropped) and runs the press first, and the other queued messages follow it in order. A sent
press is its own `chatSend` without `DraftRevision`, so the user's draft stays in the
composer and is never claimed. A user bubble that starts with `[A2UI action "name" on surface id]` shows as
`Pressed "name" on surface id`; the item keeps the raw text. Chat.UI references no A2UI project.

## Checks

The view is covered by `--claude-chat-ui` and `--claude-chat-e2e` (two views of one host for the shared draft), the records and the Claude Code host by `--claude-chat-host`, the
chips by `--chat-chips`, mentions by `--chat-mentions`, find by `--chat-find`, the ACP and Pi hosts by `--acp` and `--pi`, and the
project and dependency rules by `--conformance` (the boundary table).

Every chat host registers a handler for each `ChatContract` command the view sends (a tab's rename is `SetTitle`), or answers with a sentence when it cannot do it. `--chat-commands` scans the view's sources for the commands it requests and fails when the ACP or Pi host has no handler; the commands the view sends only when a header flag offers them (`SetDraft`, `RunShell`, `StopShell`, `DismissSide`, `SetOption`, `DebugLog`, `DebugClear`) are exempt. It also renames an ACP chat. ACP keeps the name in the chat's record and the agent's own title no longer replaces it; Pi sends `set_session_name`.

## Script cards and wait rows

`ChatToolItem.Display` says how a call draws: `Card` (every tool so far, unchanged), `Script` or `Wait`. The agent's plugin sets it and reads the result into `Script` (`ChatScriptOutput`: eval number, dispatched and settled, logs, value with `ValueIsJson`, error and stack, tools, notes) or `Events` (`ChatScriptEvent`: kind, short label, text, the script result and the dispatching call's id, `FromUser`). The view never parses agent text for these. A script card's header is the call's `description`, else its first code line, then `#N` and a timeout the call set; the line under it says what the script did ("Returned 7 lines, logged 2 lines", "Failed: …", "Running in the background as #4", "Finished later. …"). The dot stays in progress while a dispatched script runs. Open, it shows the code, logs, result, error (stack after three lines folded), notes and a link to the row that delivered a late result; each block has a copy button that copies it whole and shows its first `ChatRowLayout.ScriptLines` lines, with "Show all N lines" opening the full text. Code and JSON are colored with the editor's TextMate grammars through `SyntaxRuns` on the thread pool (`ChatSyntax`, kept by text); a row laid out first draws plain and is laid out again when the runs land, and colors come from the theme at layout time. A wait row is one muted line ("Waiting for events…", then the labels joined: "Script #4 finished, status, task finished, user message"); open, it lists the events, a user's message in the prompt colors after "You:", and "Show script" jumps to the dispatching card. All of it is selectable text, so find and copy reach it. Covered by `ClaudeChatCodeModeChecks` (`--claude-chat-host`, and the `CodeModeRows` part of `--claude-chat-ui`).

## Queued messages

A message queued behind the running turn shows only in the queue strip above the composer (text, attachment names, Edit, Remove, Send now), never as a bubble. The view keeps it out of the rows; when the host releases it (`Queued` cleared: sent to the agent, or echoed by a steering backend) it gets its row at the end of the list, once, with its images. A removal push or a reset drops it from the queue. Editing a queued message opens a full-width box (Enter sends, Escape cancels) with Send and Cancel in a right-aligned row under it, inside the strip's margins at any pane width.

## Code is monospaced

A command, script, path, tool input or output is drawn in the app monospace font at normal weight, in tool rows, the request panel and tooltips, for every backend. A request the agent titled with a long or multi-line command (ACP) shows the short bold question "Allow this action?" and the command in a scrolling box of at most `ChatPopup.CodeMaxHeight`. A tooltip for a path or command (`ChatPopup.CodeTip`) is bounded and cut to `TipMaxChars` with an ellipsis.
- Rows that open a submenu or a popup (Effort, More models, Past conversations, Skills) share one chevron at the right edge (`ChatPopup.SubmenuItem`, `ChatPopup.Item(submenu: true)`); the theme chevron is hidden. Check: `--claude-chat-ui` (same glyph, size and right edge).
