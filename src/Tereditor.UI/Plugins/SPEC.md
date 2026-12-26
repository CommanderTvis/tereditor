---
id: submodule-ui-plugins
type: submodule-design
status: active
title: Plugins — the app-side plugin runtime
depends-on: [module-plugin-api, module-plugin-ui-kit, module-host-abstractions]
references: [submodule-ui-panels, submodule-host-plugins]
parent: module-ui
---

# Plugins — the app-side plugin runtime

## Responsibility

Owns the edge between two parts. The registry is the state a plugin's UI half fills in and the workbench,
panels and Settings read back from; the loader is the composition root that turns the host's roster into
activated (or dormant) UI halves. See [the plugin API](../../Tereditor.Plugins.Api/SPEC.md#ui-capabilities) for the
capability contract (the W rows) this implements. The runtime is app-owned: one per `Workbench`, created from
`Workbench.Plugins` (the host's `IPluginService`), shared by every window. Window-scoped capabilities (the
active workspace and editor, opening, revealing, notifying) act on the app's active window.

## Dependency graph

- The registry (`PluginRegistry.cs`, `PluginIcons.cs`) references the API assemblies and the UI kit. It is a
  pure leaf: no `Workbench`, `WorkbenchWindow`, `SharedState`, docking or host reference, so any of them can
  read it back without a cycle.
- The loader (`PluginLoader.cs`, `BuiltinPlugins.cs`, `PluginUIContext.cs`, `EditorEvents.cs`) references the registry, the API assemblies, `IPluginService`, `SharedState`, the
  profile, and the workbench's own operations it binds context members to. Only `Workbench` creates it, with
  the builtin array unless its composer hands it another list (the checks add their fixture this way).
- The window-side views the workbench mounts: `PluginProjection.cs` (the read-only app state a UI half sees),
  `PluginSlot.cs` and `PluginHeaderItems.cs` (slot sections and header items), the companion host
  (`CompanionPane`, `CompanionSplit.cs`, `CompanionStrip.cs`, `CompanionChipRow.cs`, `CompanionDocument.cs`, `EmbeddedTerminal.cs`),
  `PluginWorkspaceWatches.cs`, and the isolated plugin views (`RemoteSurface.cs`, `RemoteSurfaceAutomation.cs`).

## Boundary

State subscriptions hydrate a scoped snapshot before consuming pushes. A snapshot may return a single
payload or a list of payloads; list rows are individually filtered by the subscription's key fields.
An unscoped subscription to a keyed channel consumes pushes without requesting a snapshot whose
required scope is absent. Payloads that are themselves collections retain their collection shape.

- Owns: the registry (manifests and roster, the active set, one append-only, plugin-tagged list per
  contribution kind, and the read selectors the workbench consumes) and the loader (the builtin array, the
  `IPluginUIContext` binding, the editor-event emitter, and the roster-to-activation reconciler).
- The workbench reads registered contributions and icons and controls plugin loading through
  the runtime boundary; it does not reach into individual plugins.
- Forbidden: the registry reaching into the loader, `SharedState`, the host, or any window. Every live host or
  window edge is the loader's job, so the registry stays checkable with a fake roster and no app.

## The registry

- Tables are `Manifests`/`Roster`, `Active` (the loader's per-plugin activation flag), and one list per kind:
  `SideTools`, `AgentPanes`, `SettingsSections`, `Companions`, `FileViewers`, `Documents`, `TabDecorators`,
  `Launchers`, `LaunchContributors`, `WorkspaceActions`, `ProjectActions`, `TerminalAccessories`, `FileIconSlots`,
  `DocumentLinkSlots`, `FileActions`, `TerminalTabActions`, `KeymapActions`, `SlotSections`, `HeaderItems`,
  `RepoHostUis`. Every
  row is tagged with its plugin id. `RemovePlugin(id)` drops every row tagged with that id, across every
  table, in one write. Workspace and project actions are separate tables, so a reader never hands a
  project-scoped factory a workspace's arguments.
- Every table is an append-only list, not a dictionary per kind, so removal is one filter per table and
  "registration order, first eligible wins" (file viewers, tab decorators, slots) falls out without a
  second ordering index.
- Core registers its own image and Markdown viewers into the file-viewer table under the synthetic id
  `core`, after every plugin's, always with an explicit predicate, so the open path has one dispatcher.
- `ToolCatalog` reads `Roster[].Contributes.SideTools`, not the runtime side-tool table: a dormant plugin's
  tool tab must render (as a placeholder) even though its UI half never registered a control. It lists only
  plugin-declared entries in roster order; core's five tools stay owned by `DockState`, and the docking layer
  composes the two. A declared tool stays in the catalog, marked dormant, whether or not its UI half is
  active: `Active` and the row's `Status` both gate it, so a tool never blinks out of a layout. `SideTool(id)`
  is the other lookup, over the runtime table, for the control a non-dormant tab renders.
- `FileViewer(path)` resolves in registration order, first eligible entry wins: eligibility is the
  registration's own `Matches` when it supplied one, else the manifest's declared extensions and names for
  that plugin, read off the roster.
- `PluginIcons.Resolve(name, entry)` maps a Remix Icon name to a bundled icon (the kit's icon set carries the
  Remix glyphs core uses plus `puzzle-2-line`), draws `asset:<path>` from the plugin's assets through the kit's
  `SvgAsset`, and falls back to the puzzle glyph for anything unknown or an asset name on a plugin with no
  assets.

### Rebuild only on change

The registry raises one `Changed` notification per write, naming the tables it touched, and derived results
(the tool catalog, companions by availability, the launcher list, slot resolver lists) are computed once in
the write and stored, so reading them is a property read. A consumer refreshes only the region whose table
changed, and only when its projection differs from what it shows: rebuilding unchanged rows closes open menus,
drops focus, and sends clicks to detached controls. The same rule holds one level up:
`IPluginUIContext.WatchHost` compares each selection with `EqualityComparer<T>.Default` and calls back only when
it changes, never for the initial value.

## The loader

UI reconciliation is queued at background dispatcher priority, including when startup schedules it
from the UI thread. Activating UI halves must not run inline inside workbench construction. Manifest
and roster registration still precede reconciliation, preserving dormant tools and eventual activation.

- Builtin UI halves are a literal array in `BuiltinPlugins.cs`: a manifest and a factory for its
  `PluginUIModule` per plugin, including Blueprint, Claude Code and Discord. The manifests are registered before any roster arrives,
  so a persisted `plugin:<id>:<tool>` tab renders its placeholder with the right label and icon. Beside it,
  `BuiltinPlugins.Contracts` lists their contracts, whose JSON contexts the loader registers with `PluginJson`
  when it is built: a UI half may read its settings or call a method before anything has created its contract,
  as in an app connected only to a remote host.
- No assembly loads into the app at runtime. An external plugin's UI half is never loaded: the host refuses an
  enabled external plugin, and an external row a host reports active anyway stays dormant and logged, unless the
  workbench has `IsolatedPlugins` (null in `App.cs`, set only by the checks), which opens the UI half running in its
  own process on the host. Then the row's activation is pending at once, so the next pass sees it, while the
  session opens off the UI thread; on the UI thread, if the activation is still current, the module the session
  gives (`RemotePluginUIModule`) activates with the guard open, replaying what the plugin registered. An unmount
  cancels an opening session, and a session that opens after its activation ended is closed. A session that fails
  to open leaves the plugin dormant and logged until its row changes. A session the host ends (the process ended
  or was replaced) unmounts its activation and schedules a pass, so a row that is still or again active opens a new
  session even when the app never saw it leave `active`. The plugin's views are `RemoteSurface`s
  (shared by desktop, Android and Browser): each draws a shared frame straight from its slot (no copy; snapped to whole
  device pixels) or decodes a surface's tiles off the UI thread into a bitmap drawn 1:1 at device pixels, applies moves
  before tiles, acknowledges each frame once the renderer drew the frame before it, carries a drag the plugin starts on as the app's own
  while a press on it is held, pushes its size, scale and the
  kit theme, forwards pointer, wheel, key and text input, moves focus in on Tab or a click and on when the plugin's
  last element is tabbed past, sizes itself to what the plugin's control asks for, closes its surface after 2
  seconds detached and opens a new one when shown again, since the workbench keeps a tool's control while it is
  hidden, and clears its pixels at a keyframe. A window moved to a monitor of another scale pushes the new scale,
  and the plugin renders again at it. The plugin's popups (menus, flyouts, tooltips) are controls of their own in a
  canvas the surface adds to the panel that holds the app's overlays, over the cell of the child holding the surface
  and clipped to it, at that child's z-order and after it: they reach past the surface's slot but not past that
  cell, and stay under Settings, dialogs and toasts raised above that child. A popup never takes focus, so keys
  still go to the surface; a tooltip lets the pointer through. A popup shows only when it opens within 2 seconds of
  input to the surface or its popups; a dialog shows whenever it opens, since its frame names the plugin. A press anywhere else in the window, focus leaving the surface, the window
  deactivating or the surface detaching hides them all at once and tells the plugin; Escape while one that takes
  input shows stays with the plugin and hides the newest such one. A hidden popup never shows again under its
  number. A window the plugin opens shows in the same layer as a dialog, centered, in a frame the app draws that
  names the plugin (the seam passes its label) and the dialog, never larger than the layer, with a close button that
  removes it at once and tells the plugin, after which that number never shows again;
  the dialog takes focus and its own keys, a press elsewhere does not close it, and the rest of the app stays usable,
  since only the plugin's views wait for it. The accessibility tree the plugin reports for the surface, a popup or a
  dialog shows as peers under the control that shows it (a pane whose children are the plugin's nodes, at the places
  the plugin gave them), and the actions a client asks of them go to the plugin. The cursor the plugin reports over its surface or a popup shows there.
  While a text field of the plugin has focus (in the surface, a popup or a dialog) the surface or dialog offers the
  app's input method a `TextInputMethodClient` at the caret the plugin reported, asks the input method to look
  again whenever that changes, and sends the composition to the plugin; committed text arrives as text input. A surface the plugin
  breaks or the host ends shows why. On a remote
  host the session is the client adapter's (`RemoteIsolatedUIHost`), which keeps it across a dropped connection. This keeps
  the app free of dynamic code loading, so it can be published as NativeAOT, until external plugins can run
  isolated from tereditor's processes. Activation runs on the UI thread.
- A plugin declares its contributions synchronously, during `Activate`. An activation guard is open only while
  `Activate` runs (closed in a `finally`, so a throwing activation still closes it), and every registration
  member checks it first and throws otherwise. This is what makes `RemovePlugin(id)` a complete cleanup: a
  plugin's whole surface exists when `Activate` returns. Observers a plugin starts through the context
  (`WatchHost`, `OnSettings`, `Subscribe`, `OnReconnect`, `OnWorkspaceRemoved`, `ObserveFileRevision`,
  `Editors.OnEvent`, `OnLaunchersChanged`) may be started later, and are also recorded against the activation and
  disposed when it ends, alongside whatever `Activate` returned.
- The reconciler runs from one serialized queue fed by every roster change (each `SharedState.Changed` whose
  `Plugins` differ, and every reconnect), so an unmount still running a plugin's disposer can never race a mount
  for the same id that a rapid toggle would otherwise trigger.
- A failed activation, or a wire-version mismatch, leaves the plugin out of the active set: dormant, logged, not
  thrown at the caller. For a builtin plugin the mismatch check compares its array manifest's `WireVersion` with
  the roster row's before anything loads. A broken plugin degrades to inert placeholders instead
  of taking the reconciler down and blocking every other plugin.
- `Settings<T>()` and `Host().AppSettings` read from the latest `HostState` snapshot through one projection;
  `UpdateSettingsAsync` sends a `plugin-settings` change and completes when a snapshot carrying the new value
  arrives. It refuses settings that name `enabled`: only the user turns a plugin on or off, and `Settings<T>()`
  never shows that key.
- A plugin writes whole settings records built from `Settings<T>()`, so the writing context also reads what it has
  written and no snapshot has shown yet (also in `OnSettings<T>`): a second change made before the broadcast keeps
  the first. That ends with the first snapshot at or past the revision the host answered with, with a failed write,
  or with a reconnect. The context sends its writes one at a time, in the order made. Other contexts and clients see
  broadcasts only, and so does the mirror an external plugin reads in the isolated runner.
- Shown terminal keys include terminals displayed beside the selected editor in a pane, with the last-focused
  center group first. Hidden tabs outside that selected pane do not become the configuration context.
- The workspace projection includes host-published catalogs and each mounted window's host-resolved
  project/workspace identity. A directly opened worktree is routable by plugin actions before a catalog
  refresh; this requires no Git scan or extra persisted workspace list.
- `OpenTerminalAsync` with a tab key already open in the target workspace selects that tab without changing it;
  an unknown key places a new terminal tab with that key in the requested or last-focused center group and
  has the host run the command as the new shell's program (then an interactive shell in the same directory), so
  nothing is typed; the program runs once, and restarting the tab later opens a plain shell. Plugin-opened terminals are center resources unless the caller names
  another group.
- Terminal accessory mounts survive shared-state updates while their registration remains the same;
  removing or replacing a registration unmounts only its control. This preserves an active picker,
  draft and session-only UI state while agent records and other projections change.
- `Subscribe` on a state channel is snapshot-then-stream: it calls the snapshot method the roster names with
  the scope as params on subscribe and after every reconnect, delivers the result, then delivers pushes; a push
  that arrives while the snapshot is read is held and delivered after it (also when the read fails), so an older
  snapshot never lands on newer state. A push whose key fields disagree with the scope is dropped even if the host sent it.
- A `PluginCallException` with `Disabled` arriving while its plugin is being unmounted is expected and dropped
  rather than reported.
- The client key every call and subscription carries is one id per app run and host, so a publish addressed to
  a call's client reaches this app.
- `Invalidate()` re-evaluates the calling plugin's predicates and refreshes only the regions whose result
  changed.

## Where contributions render

- Side tools (W5): the tool body switch in `WorkbenchWindow` falls through to the registry for a `plugin:` id:
  the registered control inside a per-plugin host control, or a dormant placeholder ("*label* is off", with
  the manifest icon and a button to open Settings › Plugins). `LayoutSession.IsValid` accepts `plugin:` ids;
  name, icon, default side and the reveal menus read the composed catalog. Git-required tools follow the
  workspace capability policy in `submodule-ui-panels`, including restored tabs and direct reveal requests.
  When deferred Git discovery changes the
  catalog, rebuilding the dock retains keyboard focus on the equivalent named control. A plugin view is tagged with
  its plugin's id, so focus on a view that closed or restarted never moves to another plugin's view (`--plugin-stress`). An open dock
  menu defers roster catalog refresh until it closes, then the window applies the latest catalog. Repository
  capability changes apply immediately, so an already-open menu cannot activate a newly unavailable tool.
- File actions (W21) are read from the registry as a context menu opens, so labels and availability are current:
  after a separator in a Files row's menu, as the code editor's whole menu (it opens only when one is offered),
  and beside Copy in the Markdown preview's. The editor and the preview pass the one-based source lines of the
  selection; without one the action is for the file.
- `Editors.OpenAsync` opens in the window showing the file's workspace, falling back to the active window.
- Attention notifications (W20) go to the workbench's `AttentionNotifications`, which decides whether and
  how they leave the app ([Away notifications](../SPEC.md)); the context adds nothing of its own.
- Settings sections (W4) are grouped under Settings › Plugins in `SettingsView`, indented behind a rule
  directly below it, as the fork's navigation nests them; Settings › Plugins is core's own section. Every plugin's page is nested there, Model providers included; no plugin page is a top-level section.
- Companions (W6) open beside a terminal tab in an embedded split inside the terminal's body, never as a tab of
  their own; the open companion per terminal is window view state. The pane has a small close
  × in a slim row of its own above the content, never over it, so a right-aligned header control cannot sit under it (a content that sets `CompanionChrome.OwnsClose` draws the one × in its own
  header and the frame draws none; the content may change that while it shows). Stacked below a narrow tab's body, the × is at the right end of the selector's row instead and the pane has no row for it. It clears that selection, leaving its terminal and its strip available to reopen it.
  A companion shows as a slim strip, the selector, at the very top of the tab body while the pane is closed or beside the body, full width (a pane header strip tall, so its divider meets the neighboring pane header's), above the transcript or terminal: its icon, the
  drawing's title and "· N visualizations", in muted text on the tab's own background with a divider below. Pressing the strip
  opens or closes the pane. While a tab's companions hold one item between them the strip looks exactly so. With two or more,
  across every companion (a visualization and Claude Code's teammates, say), one row of chips replaces the strips: one chip per
  item (the Agent pane's chip: icon and name, `ItemDetails`/`Items` or the companion's title), with a status dot for Running,
  Waiting for input or Done (the words are in its tooltip and accessible name). The item the pane shows is selected
  (`CompanionItem.Current`; a companion that lists several titles without `ItemDetails` selects none). A click opens that
  companion and item at once; a click on the selected chip does nothing. A name is cut with an ellipsis at 200 px, whole in the
  tooltip. A companion whose pane shows all its items at once (`CompanionRegistration.ShowsAllItems`, Visualize) is one
  entry in either form, named by its latest item. Chips that do not fit one line are left out of the row (not reachable by pointer, Tab or screen reader) behind a "+N"
  chip: the current chip always stays (cut shorter if it must), the others show in order while they fit. The row decides this
  during layout (`CompanionChipRow.cs`), so a resize draws no half state. The "+N" menu lists the left-out items with icon and
  status and opens below that chip at the page zoom's size, left edges together; near the window's edge it slides in and never flips to the chip's right edge. Left, Up, Right and Down on a chip switch to
  the neighboring item, left-out ones included, stop at the ends, and keep the keyboard on the selected chip. While the pane is
  open, a right click on either form of the strip offers Close Pane; the pane's own × stays the one close button.
  `IPluginUIContext.EmbedTerminal` gives a
  companion a view of a terminal tab's host session: its own client id, always yielding, so a tab of the same session keeps it
  and the view watches; it attaches when shown and only detaches when removed. The strip exists only
  while the tab has something to show (no strip, no gap), and is the same on terminals and chat tabs; there is no chip.
  The pane's width is saved per tab with the open state, and below 600 px the pane stacks below the body instead of squeezing it.
  `CompanionSplit` is this arrangement for terminal and document tabs. Stacked, from top to bottom: the body's notices, the
  body's box (a terminal with its exit or detached line and its chips; a chat with its composer), the splitter, the selector,
  the pane. The splitter resizes the body's box against the selector and pane; the rows keep their height, and the minimum
  heights (surface 200 px and 40% of the tab, pane 80 px) are the surface's and the pane content's own. In a tab too short for
  all of them the pane gives way first. The selector changes rows but not its parent, and a change of the companions updates
  its row in place (`CompanionStrip.Update`, `UpdateSelector`; a new row only when an item comes or goes), so its menus, the
  keyboard and a press survive opening, closing and resizing. The second press of a double click that moved the selector is
  swallowed. The place is decided while measuring, so crossing the limit gives the surface one new size. `--companion-layout`
  covers it for a terminal and a chat. A pane belongs to its tab: it can be closed but not moved elsewhere (a drawing the agent detaches opens as its own tab instead).
  The companion frame clips its content to keep oversized plugin drawings inside its split.
  A plugin's focus request selects that companion in every window holding the named terminal, including when another window is active.
  Selecting a companion changes the embedded pane, preserving keyboard focus in the terminal or
  active window, as the fork's embedded-pane state action does.
  A plugin document registered with `HostsCompanions` (the chat tabs) is a companion host too: its body is wrapped in
  the same split (`CompanionSplit`) and the selection is keyed by workspace plus the
  document id, so it survives restarts when the id does. The companions registered for terminals are offered there
  through the same `IsAvailable`/`Create` calls with the document id as the tab key; each registration's optional
  `HostChanged` hears when such a body mounts and when its tab goes away (terminals are never reported).
  Closing a plugin document's tab drops its control but disposes none of the images inside it: they are the plugin's
  (the GitHub avatars are one cache shared by every GitHub tab), and a disposed image drawn by another tab or a later open
  fails the render.
- File viewers (W7) are consulted by the document open path and by tab restoration; a viewer with read
  strategy `None` gets no text read, and a tab whose viewer has gone shows a placeholder offering to open the
  file as text.
- Tab decorations (W8) apply to every tab strip's tabs; the first non-null decoration wins.
- Launchers (W9) are offered in the create-workspace flow as "Start in a terminal with …" and by
  `OpenTerminalAsync`'s callers; an unavailable launcher shows its reason.
- Workspace-scoped actions (W10) render in the workspace's start-actions row beside New terminal; project-scoped
  ones on Project Home.
- The Agent pane (core tool `agent`, robot icon) is one control per window that composes agent plugins' `AgentPaneRegistration`s (Plugin API W5a):
  a chip row with one chip per enabled and usable agent: the user's default agent (host setting `default-agent`) first, then the fixed order Claude Code, Codex, Pi, omp, ACP, then others, so with no chip chosen the default agent's pane shows.
  A registration with `Agents` (ACP) is one chip per agent it lists, in its order, each with the agent's own name and icon, on a par with the other agents; there is no chip for the plugin and no second row. The list is re-read on the plugin's `Invalidate`, so agents appear, are renamed and disappear at runtime; a key listed twice keeps one chip, and the content of a chip that is gone is let go. A chip's content is made only when the chip is shown (then `SelectAgent` names its agent once), so a chip appearing starts, downloads and asks nothing. The chip row always ends with one gear (`AgentPlugins`, 24 by 24) that opens Settings, Plugins, whatever plugins are on and however many can add agents. A registration's `AddLabel` is not in the row: with no chip at all the pane says no agent is set up yet and shows that button with its label, which opens the plugin's settings section (`UiPages.PluginSection(pluginId)`), instead of pointing to Settings, Plugins. The chips wrap; a name wider than the pane is cut with an ellipsis and whole in the tooltip.
  Then the four tabs Context, Settings, Capabilities and Account, always present. The agent chips are filled pills; the four tabs are a different level: plain underlined text on a 1 px divider across the strip (no fill, no box; muted text, the text color on hover, and for the selected tab with a 2 px accent underline over its full width). The underline's row is always reserved, so selecting a tab moves nothing. `--agent-pane` checks that no tab or chip but the selected chip has a fill, and that only the selected tab has the underline.
  A plugin supplies one control per workspace and shows the tab it is told to show; a tab it has nothing for says so in the control.
  The pane follows the focused document: when the selected tab of the last-focused document group is owned by an agent (`Owns`: a
  terminal running it or a chat document of it), its chip shows (for a registration with `Agents`, the chip of the agent `AgentOf` names; a tab whose agent is not known yet moves nothing, and takes its chip when the plugin learns it while it is still focused, unless a chip was clicked since) and a manual choice ends. A click on another chip is kept while focus moves between tabs no agent owns, and ends when focus reaches an agent's tab. Focusing the same tab
  again changes nothing, and so does a click on the selected chip (it stays selected; no path leaves the pane with no chip selected), and a tab no agent owns keeps the last chip. The content follows the focused tab too: when the shown chip's agent owns the focused tab, the pane calls its `Focus` once with that tab (only the content of the agent the tab names, for a registration with `Agents`) (again after the content is created or retargeted) so the four tabs describe that session, and keeps it while focus is on other tabs, as long as that session is still shown (a terminal hidden behind an editor falls back to the first shown session). Claude Code and Codex use the terminal key for their per-session reads; Pi, omp and ACP read workspace-level state only, so they have no `Focus`. The chip, tab and manual flag are window state per
  workspace and are not saved. Pane ids of the former Claude Code, Codex, Pi and omp panes are retired layout ids.
- The Forge pane (core tool `forge`, cloud icon, in the default right pane after Agent) is one control per window (`Panels/ForgePane.cs`) that composes the
  `Forge` parts of active repo hosting providers (W28; [Forge](../../Tereditor.Plugins.Forge/SPEC.md)). It asks each, off the UI
  thread with a deadline, which of the workspace's remotes it serves; a workspace or plugin change cancels the questions and drops late
  answers. Several served remotes get a row of choice chips (`ForgeChoice_<plugin>_<remote>`, origin first), those of submodules a part of their own (`ForgeSubmodules`); the choice is kept
  per project in the host state. None, or no forge plugin on, shows one plain line (`ForgeMessage`). It replaces the GitHub side tool.
- Side-tool bodies and workspace actions are retained per window/workspace rather than recreated on
  navigation or unchanged host updates. Tools may opt into `Retarget` to serve every workspace with
  one control: repository history across worktrees of a project (Git Graph). The agents' content in the Agent pane
  is retargeted the same way, across projects too. A retargeted control shows only the new workspace's data: work in flight for the old one is rejected by a
  generation check, drafts, search text, expanded rows and the surface selection are dropped (never written into the new
  workspace), the account surface (not workspace data) stays, and host watches are registered once, re-registered only for
  the new workspace. Pending routing retains the previous tool body; unregistering a
  contribution or closing its workspace/project releases its cache, as do appearance and window changes.
- Terminal accessories (W11) render as rows below the terminal surface, inside `TerminalView`; `Write` types
  into the Ghostty surface, `Focus` gives it the keyboard, and `HoldInput` holds the user's keys out meanwhile.
- Editor events (W12) are fed by the Scintilla editor (open, close, activate, save, selection) and the Markdown
  preview (selection).
- File icons (W17) are consulted for tabs, Files rows, Changes rows and the diff header's path chip; core's
  bundled file-type icon or generic glyph is the fallback.
- Slot sections (W23) render in `PluginSlot`, a named place in one of core's pages, each section under a rule; header
  items (W24) sit at the trailing end of the window header (`PluginHeaderItems`). Both follow the registry while shown
  and rebuild an item only when the set of contributing registrations changes.

## Settings › Plugins

`Panels/PluginsSettings.cs` is the core Settings section that manages the roster: one row per roster entry,
with icon, label, version (external plugins only; a builtin's version is the app's), origin, status, a reason
line for failed and refused rows, a contribution summary, a switch, Retry on failed rows
(`IPluginService.RetryAsync`), a Reload button (`RescanAsync`: reads the plugin folders again and restarts each running
external plugin whose files changed), the Developer Mode switch (the `developer-mode` host setting, with a plain line
saying these plugins run with the user's full trust; disabled on a host below protocol 31) and an editor for the plugin
folders (add and remove, each change a `plugin-paths` host change; a folder holds plugins or is one). An external
plugin's row also offers Restart while it runs (`RetryAsync`, which ends its process and starts a new one) and Log,
which shows its last 200 log lines (`IPluginService.LogAsync`, read off the UI thread when shown and again on each roster
change while shown, and dropped if the row has moved on to another plugin). The chip row above the list has one chip per heading, each with its category's icon (`PluginCategories.Icons`, monochrome, following the chip's text color; the letter languages C & C++, C#, CSS, Go, JavaScript & TypeScript, PHP and R have none). Rows sit under one heading per manifest
category (`PluginCategories.Order` first: the languages alphabetically, then the tool groups; other names alphabetically;
`Other` for plugins without one, last), by label inside a group, so a language's server and its environment plugin are
neighbors. Each row is its
own control keyed by plugin id, and a roster change updates rows and headings in place.

Enabling and disabling walk the roster's `DependsOn` edges rather than touching one row:

- Enable: first the same closure is checked for a dependency that cannot come on: one missing from the roster,
  failed, or refused for a reason of its own (a dependency refused only because one of its own dependencies is off
  does not count, since enabling the chain fixes it; a deeper cause is named before the row it refuses). If there is
  one, nothing is sent and nothing asked: the switch stays off and the page's notice line says "Can't turn on X: it
  needs Y, which is not installed / failed to load / is unavailable (reason)." Otherwise the transitive `DependsOn`
  closure of the plugin, filtered to disabled entries. Empty: one `plugin-settings` change enabling it, at once.
  Otherwise a confirmation ("Also turn on X, Y?") first, and accepting sends one batch enabling the plugin and every
  listed dependency. This is a rule of the switch, not of the host: a stored `enabled` over an unavailable
  dependency still reaches the host from elsewhere and is refused there with a reason, as before.
- Disable: at once (the host's reconciler cascades dependents off); the row names the enabled plugins that
  depend on it, the same walk in reverse, before the switch is used, so the cascade is never a surprise.

The walks are pure functions over the roster, and the checks call them directly on constructed rosters.

## Checks

`tests/Tereditor.Checks/PluginUiChecks.cs`: the registry's removal and ordering rules on a fake roster; the two
dependency walks; the loader against builtin modules on a stand-in host (`E2E/FakePluginHost.cs`), which alone can
list builtin UI halves with another wire version or a throwing activation and push off-scope channel values;
activation outside `Activate` refused. The fixture plugin, composed as a check-only builtin on both sides, then
runs end to end through the real host, once in process and once remote over WebSocket RPC, beside two external
plugins in the host's state directory: one built for another generation, and one listed as external and
disabled, refused with its plain reason when switched on with nothing mounted, its switch still on, and back to
disabled once switched off from its card.
The fixture's dormant tool placeholder turns live with the tab instance kept; its side tool, Settings section
(with a settings update reaching the host half) and file viewer mount; a call and a state subscription
round-trip; every contribution goes after disabling it from Settings › Plugins; and Rescan drops an external
plugin deleted from disk.

## Implementation notes

- Contribution mounts: `WorkbenchWindow.Mount` is the per-plugin host control (`PluginMount_<id>`); a throwing
  factory shows its failure in place.
- Viewer tabs use the kind `viewer` (`viewer:<path>`). The open path consults `FileViewer` before core's kinds, and
  a registration's `Open` may take the open over; core's image and Markdown handling stays in the open path rather
  than registering under `core`, which keeps the existing behavior for every file no plugin claims.
- File icons (W17) override core's bundled file-type icons in tabs and Files rows. Changes rows gain an icon when either a plugin or the enabled core set answers.
- Workspace actions follow New terminal in every center group's tab strip, as the fork's `renderCenterActions`
  does; project actions render beside Create workspace on Project Home.
- Terminal projections include filesystem workspaces only. Synthetic Project Home layout keys do not
  describe host workspaces and must not trigger plugin state or spec subscriptions.
  Terminal tab decorations use the layout's active workspace during switches, before the window's
  asynchronous project open completes, so existing agent marks survive without another host update.
- `Host().Terminals` lists the windows' terminal tabs, then every terminal in the host's catalog that no window
  placed, each with the host's agent record and title; only window tabs count as shown. A rail row of a terminal
  this client never opened (a phone's Projects page lists the desktop's) therefore wears the same agent icon as on
  the host: the agent kind is host state every client already receives, and the decorators answer from it.
- `Workbench.ActiveWindow` is the last activated window; `ProjectionChanged` is raised on shared-state snapshots,
  window activation, layout and selection changes, terminal catalog snapshots and revision bumps, and `WatchHost` filters it.
- Local and remote file revisions advance from the host's workspace change stream. Reconnecting or a
  rescan invalidates open document paths; workspace switches cancel the old stream and reject stale events.
  Git-only batches advance workspace revisions while leaving file revisions unchanged, so a PDF does not
  reread identical bytes. `Host().GitRevisions` advance only for a repository change (a ref, any worktree's
  `HEAD`, the index), a rescan, readiness or a restored stream, and at once on the batch rather than after
  the window's 250 ms refresh debounce; a file edit alone leaves them. Git Graph follows these.
- `WatchWorkspaceAsync` keeps a workspace watched for the calling plugin's activation, like the fork's
  `watchWorkspaceForLiveContent`. The app owns one watch per workspace on its own project session from the
  workbench's session factory, never a mounted window's host; concurrent and repeated calls share it, and it
  stops when every activation holding it has ended. The call completes once the host's first, ready batch
  has arrived; changes that happened before that cannot be told apart, so readiness, like a restored stream
  after a dropped connection, advances the workspace revision and every file revision known for it. The
  Workbench revision dictionaries stay the only record: while a window has the workspace mounted, that
  window's watcher delivers its revisions and the plugin watch delivers nothing. A failure before readiness
  faults the call and a later call retries. A workbench composed without project sessions (headless
  fixtures) watches only mounted workspaces and completes at once.
- `DeleteBranchAsync` runs the branch list's own delete flow for a local branch of the active window's project and reports
  whether it was deleted, declined, refused or failed; remote-tracking branches are not handled.
- `OpenCommitChanges` opens a kept, commit-keyed continuous review in the active workspace without
  changing the Changes sidebar scope; mismatched workspaces are ignored.
- `OpenRepoHostLinkAsync` hands an https link the repo host gave out to the active provider's `RepoHostUIRegistration.OpenLink` and answers whether it opened it;
  false when no provider is on or it does not know the link, and the caller then opens the browser.
- Branch Graph exercises `SetDiffScope` with explicit commit ids. Changes uses the host's independent
  commit lookup rather than requiring the id to occur in its current comparison menu.

Visualize registers a terminal companion through the same contribution slot as Blueprint. It subscribes
to keyed workspace snapshots, derives availability and title from the tab's drawing and surfaces, opens for the first
of each and reports the exact rendered revision through the plugin adapter. Its frames and shared
drawing controls are compiled XAML; no app dependency is introduced into the plugin.

## Not built

- The fork's chat parts of the API (`openChat`, chat tool renderers, the `writtenPathGroup` slot); see
  [the plugin API](../../Tereditor.Plugins.Api/SPEC.md). Chat documents do host companions (`HostsCompanions` above).

The code editor, the Markdown preview and `ReportSelection` report selections (W12); a collapsed code-editor selection
reports presence only, and a preview selection's lines are counted within the selected text.

The bundled file-type icon set is [core UI functionality](../../Tereditor.Plugins.UI.Kit/FileIcons/SPEC.md), not a builtin plugin. External file-icon slots still override it; plugin asset icons retain their fallback glyph until a valid SVG is available.

## Builtins disabled by default

Builtin plugins whose manifest sets `EnabledByDefault = false` (Claude Code, Codex, Pi, omp, ACP, Review, Discord,
Air Gateway, Air Context, Tailscale, [Blueprint](../../Tereditor.Plugins.Blueprint/SPEC.md)
and the [EPUB Reader](../../Tereditor.Plugins.Epub/SPEC.md)) are listed in Settings › Plugins but
contribute nothing until enabled there. The EPUB Reader is the builtin file viewer for `.epub`: while it is
disabled no viewer claims the extension and the open path is unchanged.

## Tailscale before connection

The builtin [Tailscale plugin](../../Tereditor.Plugins.Tailscale/SPEC.md) contributes approval Settings
through ordinary activation, and exposes a client-local picker for discovery and bootstrap before any
host projection exists. Desktop and Android composition mount that picker directly; discovery never
uses an unconnected host's RPC. Other plugin activation remains roster-driven.

Diff and continuous Changes selections participate in W12 through the owning document tab. The active editor reference carries the selected file and original/modified source path; closing the owner drops that reference. Only the active workspace and selected document may publish selections.
