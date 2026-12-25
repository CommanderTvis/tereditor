---
id: module-plugin-blueprint
type: module-design
status: active
title: Blueprint — the interactive spec, its author and change reactor
parent: group-plugins-workbench
depends-on: [module-plugin-api, module-plugin-ui-kit]
tags: [v1, plugins, blueprint]
---

## Goal

A blueprint is a Markdown
file at the workspace root, `BLUEPRINT.md`, whose real design decisions are live A2UI
components. The raw file stays readable: words stand where a component belongs. Its author is an interactive Claude Code or Codex terminal beside the
document. The host writes reader changes and tells that author to reconcile the rest.
The contract still names a Pi agent (`BlueprintAgentId.Pi`) and a chat author (`BlueprintChatAuthor`) so old
records read, but authoring only ever starts a visible Claude Code or Codex terminal.

## Boundary

The contract assembly owns the manifest, ten methods, keyed channel and document
records. The host owns parsing, serialization, reconciliation, prompts, records,
file changes and `blueprint_check`. The UI owns the store, author opening, start
dialog, file redirect and companion. Each half references only its plugin API entry,
the contract assembly, the A2UI engine (`Tereditor.A2ui`) and, in the UI, the UI kit and the A2UI renderer
(`Tereditor.A2ui.Avalonia`). Those two are shared libraries, not the Visualize plugin: Blueprint works with that plugin off. Neither half imports app or host
implementation projects. The app and host register their respective builtin halves.
The plugin depends on no other plugin and works in a project that holds no other documents.
It is builtin and disabled by default; a stored explicit choice is kept.

## Document format

The first block of the file is one fenced `yaml` block (`yml` too; three or more backticks or tildes, at the left edge). It
holds the A2UI 1.0 tree and nothing else: `surfaceId`, optional `catalogId` (the basic catalog), `components` (a list, each
with an `id`) and `dataModel` (the current values). There is no frontmatter: nothing used it. The title is the first `# `
heading. The rest is prose with references, each an HTML comment on its own lines:

```
<!-- A2UI object ref database

Database: choice between
SQLite — zero setup,
Postgres — concurrent writers
Chosen: SQLite — zero setup
-->
```

- **Ids** follow A2UI: a letter or `_`, then letters, digits and `_`. A plain number is refused with that reason.
- **Place.** A comment starts a line at the left edge (up to three spaces) and may directly follow a paragraph. A comment inside
  code, a list or a quote is not a reference. `<!-- A2UI object ref id -->` is a reference without its description yet.
- **Children.** A reference brings its whole subtree. Every referenced component is a root; `root` has no meaning here. A
  component is referenced at most once.
- **Truth.** The YAML is the truth. The description comes from one function per component kind (`A2uiDescription`), is
  rewritten at every save and never read. `-->`, `--!>` and `<!--` in a value are escaped in it. A comment that never closes is
  reported and never rewritten.
- **Problems** carry a line: invalid YAML, unknown, duplicate or unused ids, a reference to nothing, a second reference, a stale
  or missing description (with the right text), unknown components and properties, wrong types, a missing binding value.
  With a tree that cannot be read the text still shows, with one message above it.

Changes are byte-exact (`BlueprintYamlEdit`): a new value replaces only its own node, so key order, comments, quoting style, line
endings and a byte order mark stay. A list changes only the items that differ. A backtick run in a value never closes the fence. A
file that is not UTF-8 shows and is never written.

The file is untrusted. The YAML is read from parser events into a plain tree (`BlueprintYaml`): no object construction, and tags,
anchors, aliases, merge keys, complex keys, duplicate keys and further documents are refused, so nothing can refer to itself
(GHSA-r5w3-c3gf-w53h). Bounds: 2 MB per file, nesting depth 48, 50,000 YAML values, 200 references, 2000 components, 5000 drawn
nodes, 20,000 characters per description.

The author instructions are a system appendix, source-specific opening prompts
and reconciliation prompts. They show one complete example and ask for a fixed
heading structure, explicit decisions, rejected alternatives, rendered Markdown/Mermaid
and `blueprint_check` after every rewrite.

## Host contract

| Method | Behavior |
| --- | --- |
| `open` | Resolve a known workspace and source; return its state, opening prompt and system appendix. Existing files use the existing-blueprint opening. |
| `setAuthor` | Persist the terminal author and publish the current file. |
| `get` | Restore a persisted record or an existing file; return the same payload shape as the state channel. |
| `set` | Write one or more data model values and their descriptions, then deliver reconciliation. Only a value an input in the text binds to, of that input's type, is accepted. A value the file already has does nothing. |
| `act` | Tell the author which button the user pressed and what it sends. `ok` is false when there is no author terminal to tell. |
| `media` | Load an image of a component: a path inside the workspace, or a web address after the user's click. |
| `edit` | Stage a passage without writing. The caller sends the text it started from; repeated edits keep the original. |
| `confirmEdits` | Write the staged document and deliver one reconciliation prompt for its text edits. |
| `discardEdits` | Drop staged text and reread the file. |
| `close` | Forget its live/persisted tracking, leaving the file in place. |

`changed` is a state channel keyed by `workspaceId`, with `get` as its snapshot.
Nullable `state` and `author` are explicitly serialized even when null, because the
records' constructors require those fields and the strict plugin serializer respects constructor
requirements. All polymorphic sources, authors, document blocks and
change records cross the generic plugin RPC as their declared `kind`.

Sources are an idea (nonblank trimmed brief), this project's existing code, or a
document inside the workspace. A takeover document must exist and is stored as a
relative path. Existing `BLUEPRINT.md` avoids revalidating an obsolete source path.

A large idea is handled on the host, so a remote host behaves like a local one. An idea of at most
1,500 characters (`BlueprintContract.IdeaInlineLimit`) is the opening prompt's own text. A longer one is written exactly
as typed (UTF-8, no byte order mark, line endings and outer whitespace kept) to `BLUEPRINT-IDEA.md` at the workspace root
through a temporary file, before the session opens. A file of that name that holds the same idea is reused; one that
holds other text is never replaced, and the idea takes the next free name (`BLUEPRINT-IDEA-2.md` and so on). The opening prompt is then short and names that file, so the text is never a
command-line argument or a terminal paste. The limit is 200,000 characters (`MaxIdeaLength`, about 100 pages): the text
box lays the whole text out on the UI thread, and a larger source belongs in a document. Over it, the dialog shows
`IdeaTooLong` and keeps the start button off; the host refuses the same text with the same message. Nothing is truncated.

Records under the plugin state namespace persist source, agent, terminal author and
reported agent session. They survive host restarts. Closed records suppress automatic
restoration. The host watches the workspace, rereads the file on matching/truncated
filesystem events and reports differences from the last published document.

Saving never loses another writer's change. The host reads the file, applies the user's change to that text, then opens the file,
compares it with what it read and writes only when it is the same; otherwise it applies the change again to the new text, a
bounded number of times, and then refuses. It writes in place, so the file keeps its mode and a link stays a link. (Another program that
saves between the comparison and the write, microseconds apart, can still be overwritten where the system does not enforce
file sharing.) A value whose input is gone is refused. A staged passage follows its text to its new place; when the text itself
changed, the edit is marked as a conflict, is never written, and stays until Revert. When a rewrite changes a value the user had set,
the change says so (`youSet`); the file is not forced back.

Setting and confirming deliver exactly the reconciliation text plus Return through
the host's terminal write capability. Delivery does not require an attached client.
Text from the file loses its control characters first, so it cannot drive the terminal.
The plugin writes to the terminal outside its state lock, which its revive hook also takes; a separate delivery lock keeps
the messages in the order of the choices.
Agent-session events update only the matching author terminal. Its revival hook
contributes `submit: true`, composed with the first text offered by another plugin.

`blueprint_check` lists the components in the text with their values, then every problem with its line (at most 50). It needs no
workspace registration and changes nothing.

The host half contributes the `blueprint_check` item to the agent instructions (H20, order 30) on activation, so a disabled plugin leaves it out.

It also writes the Blueprint format specification (one complete example, the YAML block, references, descriptions, writing rules, `blueprint_check`) to `blueprint-format.md` in the plugin's own directory under the state directory (`<stateDir>/plugin-state/blueprint/files/`) on every activation, a generated read-only file like the system prompt files, and contributes a short section (`blueprint-format`, order 30) naming its absolute path. That lets the user say "use a blueprint" in any Claude or Codex session, not only those the plugin starts. The file and the session appendix are built from the same text (`BlueprintPrompts.Format`), so they cannot drift. A disabled plugin, a project that turns the section off in `.tereditor/instructions.toml`, or a host without a state directory leaves no section. The headless host declares the plugin and writes the file the same way.

## UI

Two start actions open one dialog: a workspace action resolves its project, and a
project action works from Project Home and, for a folder that is not a Git repository, from the empty Default workspace (Blueprint needs no Git: starting it creates no repository, branch or worktree). Sources are An idea, This project and A
document. Changing sources retains the idea text and selected document. Canceling
the document picker preserves any previous selection. Remote document selection asks
for a file on the host, with file-specific title, explanation and confirm action.
The author selector offers registered `claude` and `codex` launchers. It starts on the
user's default agent (host setting `default-agent`, read as `PluginAppSettings.DefaultAgent`)
when that is Claude Code or Codex; otherwise Claude Code is the default when both are
available, and Codex is selected when it is the only launcher. A fresh authoring session with no
recorded agent starts the default agent the same way, when its launcher is available.
The selected agent chip comes from its launcher's label and icon factory. It is absent
when no launcher is registered and updates its disabled state
and reason when the launcher invalidates. Removing and restoring a launcher mounts a
fresh icon; availability changes retain it. Pi/chat is excluded. The chosen agent is
persisted and used for fresh recovery and exact recorded-session resumption; recovery
never sends a Codex session to Claude or vice versa. Entering the project's Default
workspace and checking for an existing
blueprint precede starting a new author. The start button reads `Draft it` for an idea,
`Take it over` for the project or a document, and `Starting…` while it runs. A refused
start, such as a document outside the project, is a `Could not start the blueprint`
notification naming the host's reason, and the dialog stays open. If a session exists, Draft reopens that author
and keeps its original source, ignoring a newly entered idea or document selection.
The workspace action resolves a linked worktree's project and enters that project's
Default workspace; it does not create a separate Blueprint session in the linked worktree.

Opening `BLUEPRINT.md` redirects to its author/companion. Restored detached viewer tabs
close and redirect too. Existing catalog terminals are opened visibly; missing ones
resume only through a recorded agent session and the launcher's resume command. If
there is no recorded session, start a fresh visible author of the recorded agent with
the existing-file instructions. A missing launcher reports which plugin to enable. Never guess a `--continue` session or silently show a detached viewer.
Raw source is an explicit action inside the companion.

The companion stays readable from 160 px up: its toolbars wrap their items onto lines, body text wraps instead of trimming, padding shrinks below 320 px and nothing scrolls sideways.

The companion hydrates the keyed state, follows file changes and reports reader
selections through editor events, on the lines of the passage or comment. Prose is selectable Markdown. One
A2UI session (`BlueprintLive`) holds the tree and every reference is an `A2uiSurfaceView` rooted at its component, so all 18
catalog components work and one value can show in two places. A choice or checkbox is sent at once; text, sliders and dates
are sent when the user leaves the field, after 1.5 seconds without a change, or before a button's action. An update from the
host never takes back a value that is still on its way. Views stay mounted across updates and keep focus and caret.
A button's action goes to the author's terminal; without one, a notification says so.
Nothing loads from the web without a click: images in components and in the prose show their address and a load button, in
every case (the Visualize setting that loads them does not count here). Links open in the browser on a click.
Passage edits commit on blur or Ctrl/Cmd+Enter, and Escape abandons the
draft. Text remains staged until Confirm edits; Revert returns to disk. A conflict shows the user's text to copy.

Changes have dismissible notices, highlighted components and links to surviving components.
Find: Mod+F (Cmd on macOS, Ctrl elsewhere, and the Edit > Find menu item) opens the Kit's shared `FindBar` over the
document, from anywhere in the pane. It searches the visible rendered text: prose, and the
labels, options and texts of components. Enter / Shift+Enter or
Mod+G / Mod+Shift+G step, the bar shows `i/n`, the match is marked and scrolled into view, and Escape closes it and returns
focus. Mod+F inside a text field (a component, a passage) opens the document find, as in
the Markdown preview; the field keeps its own text keys. Labels and options are `SelectableTextBlock`s that take no pointer input,
so Find can mark them while a click still toggles the row. The idea in the header is not searched.
The Markdown preview of the file elsewhere hides the comments and shows the tree as one closed line (`Tereditor.Plugins.UI.Kit/SPEC.md`).
Loading, absent and awaiting-author states remain distinct.

Only registered workspaces are followed. Terminals can belong to other directories, such as
the home directory; those do not trigger Blueprint subscriptions or filesystem watches.
Registering a workspace later starts following its existing terminals.

The core keeps the mounted companion while its selected registration remains the
same. Publishing state must not recreate the pane or interrupt a draft.

The idea field grows to 240 px and then scrolls; it never scrolls sideways. In the pane, the idea in the header is plain wrapped
text in its own scroll box of at most 160 px (a third of the pane's height or less), so the toolbar and the spec stay in view.

## Verification

`BlueprintFormatChecks` covers the words of every component kind, byte-exact changes, every problem with its line, and hostile
files (limits, tags, aliases, self-references). `BlueprintChecks` covers session cases, a write between the host's read and its save,
uses the real plugin runtime, exercises host-side delivery and reported session IDs,
and checks generic WebSocket RPC parity. Its headless UI check opens the file through the
redirect, edits and confirms prose, changes choices, meets a conflict, opens raw source and verifies
the companion's identity, then rewrites the file on disk as a terminal author would and
waits for the mounted pane to show each rewrite through the host's watcher alone. With the Visualize plugin off it shows every catalog component, changes
values in the pane and finds them in the file, and renders a realistic plan to PNG in light, dark and narrow. Start-dialog coverage exercises remote document selection,
source switching and cancellation, then Draft from Project Home into the Default
workspace (`--blueprint-no-git` covers an empty folder, a folder with files and a repository without a commit) with launcher prompts, a recorded terminal author and a visible companion. It also
refuses an outside document with the notification above, and a local check turns the real Claude
Code plugin on and off with the dialog open to show its author chip appearing and leaving.
`BlueprintLargeIdeaChecks` uses a 60 KB Markdown idea (headings, code, CRLF, Unicode): the host writes the exact text and keeps
the opening prompt short; a remote-host dialog scrolls its field at the maximum height inside the window (also 420 by 520),
refuses 200,001 characters with the message, starts with a short launch prompt, and shows the idea in a pane box that scrolls inside the window as
plain wrapped text. It renders both to PNG in light, dark and narrow (`TEREDITOR_BLUEPRINT_SHOTS` names a copy folder).
Recovery coverage through the in-process host and a real WebSocket RPC host checks exact
recorded-session launch options, fresh recovery without a session, companion visibility,
preserved documents and reuse of the author on reopening. A launcher failure reports its actual
error and releases the pending opening so a second file-open can retry exactly once.
Codex coverage checks the author choice, opening prompts, persisted identity, reader-edit
delivery and fresh/recorded-session recovery through local and WebSocket RPC hosts.
Run with `--blueprint`; the plugin and full runners also include these checks.
