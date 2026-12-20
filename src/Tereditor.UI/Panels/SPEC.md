---
id: submodule-ui-settings
type: submodule-design
status: active
title: "Panels: Settings and shared dialogs"
parent: module-ui
---

# Panels: Settings and shared dialogs

## Responsibility

The modal surfaces the workbench opens: the Settings overlay (`SettingsView.axaml` / `.cs` with its partials
`SettingsView.Keymap.cs`, `HostSettings.cs`, `HighlightingSettings.cs` and `PluginsSettings.cs`, a control shown in the
workbench's `OverlayHost`), the dialog factory `Dialogs` over the shared Kit card (`DialogWindow`, in
[Tereditor.Plugins.UI.Kit](../../Tereditor.Plugins.UI.Kit/SPEC.md)), the Start work dialog (`NewWorkspaceDialog`), the
workspace search dialog (`SearchDialog`), the first-run guide (`OnboardingView`) and the Code Intelligence tool pane
(`LanguagePanel`). Static layout, page templates and styles live in compiled `.axaml`; C# fills content and wires host
interaction. The workbench panels that open these surfaces are specified in [../Panels.SPEC.md](../Panels.SPEC.md).

Compact numeric settings retain a complete outline and vertically centered content; their nested
Fluent template controls fit the compact height instead of clipping at the default input minimum.

## Boundary

- Settings reads and changes shared settings only through `SharedState` / `IHostStateService` and re-renders
  when the snapshot broadcast arrives; it writes window-local and app-local preferences through
  `ProfileStore`. It never keeps a local copy of host state.
- Dialogs are presentational: they return the user's choice and the caller performs the operation.
- Forbidden: host project or Git calls from a dialog, and reaching into docking beyond the `LayoutSession`
  handed to Settings.

## Dialog card

- One borderless, transparent `DialogWindow` centered on its owner: an elevated card with an 8px radius,
  the strong border, 16px padding and gaps, and a large appearance-dependent shadow. The owner window dims
  behind it while it is open.
- Heading, optional explanation, optional fields and right-aligned actions. An empty field area is hidden so
  it adds no gap. `DialogWindow.Create(title, width)` caps a requested width of 520 or less at a 448px card.
- Buttons are 32px tall; the confirming action is the solid primary (`primary` class: `PrimaryFill`,
  `PrimaryFillHover` on hover, `OnPrimary` label), others are outlined in the text color. A button whose content is
  taller (the About frog, 48px) sets its own height locally, so the content is not cut.
- Every dialog is content in the window overlay, like Settings. Over a workbench window a `DialogWindow` is not an owned
  window but a layer of the window's own (`WorkbenchWindow.Present`, one `OverlayHost` per dialog, stacked above Settings
  and each other), so clicking the owner cannot re-order or re-create it (an owned window flickers on macOS). The scrim
  takes every press, so a click outside does nothing. Escape and Mod+W close, focus goes
  to the dialog's first control when its code focuses none, focus returns to the control that had it (also when one dialog
  follows another at once), and the window's commands stay out of reach while one is open. The layer clamps the card to
  the window (height first, then width): the heading and the actions stay in view and the fields scroll in between, so no
  dialog can outgrow the window. Callers keep `Opened`, `Closed`, `Close(result)` and `ShowDialog<T>`; on Android the card
  docks to the bottom edge, and in the browser the dialog is drawn in the page canvas like everything else. This covers
  Create project, Open by path, Clone repository, Notice, Confirm, Prompt, PathName, AskToSave, the save-conflict and
  discard-unsaved dialogs, the local-browser approval, New workspace, Search, Existing worktree, the path browser, About,
  and plugin dialogs (GitHub, Claude Code, Codex, Air Context enable, Blueprint, setting-value and chat dialogs).
- Native windows that stay: the Mermaid full-screen viewer (`DialogWindow.InWindow = false`: a resizable viewer sized from
  its window), the Code Intelligence logs, terms and license activation windows and the Air Context consent and logs
  windows (own `Window` classes, deliberately separate), and a dialog with no owner or an owner that cannot host one
  (About from the macOS menu with no window). Those use the owned-window path, which in the browser is still placed by
  `.tereditor-dialog`.
- Escape closes as a dismissal. `Dialogs.Confirm` focuses Cancel initially; `Dialogs.Prompt` and
  `Dialogs.HostPath` focus their first field; `Dialogs.AskToSave` focuses Save.
- `Dialogs.HostPath` is the Open project by path dialog: it says the path belongs to the computer
  running tereditor, shows the native picker's failure when there was one, and returns the trimmed path.
- `Dialogs.Notice` is the single-button surface for a failure with no recovery inside it: a 384px card
  with an alert glyph beside the heading, the reason, and one focused default action (OK). Opening a project
  the user asked for by picker, path or recent entry that the host cannot open says “Couldn't open project”
  there with the host's reason, and leaves the shown project in place. Confirmation stays `Dialogs.Confirm`.
- A rejected workspace creation whose dialog has already closed is an error toast titled “Couldn't create
  workspace” (the branch catalog read or the creation, with Git's own error), never the window's error line.
- The pull request compose and setup dialogs belong to the GitHub plugin; their behavior is specified with the
  Review panel in [../Panels.SPEC.md](../Panels.SPEC.md#review).

## Create project

The Add project menu exposes Create project… before the existing open/path/clone actions. The compiled
`NewProjectFields` asks for an existing parent folder and a new folder name; local hosts offer the native
folder picker and remote hosts accept a path on the host. The caller performs creation off the dispatcher.
Failures stay in the dialog with fields preserved; success opens Project Home. Existing targets are
rejected without altering their contents. Dismissing before submission creates nothing.

## Search

A query field over a results list. Typing searches after 150ms of quiet and cancels a superseded query;
results are grouped under their file, one row per matching line with its number and text. An empty result
says “No matches”, a truncated one says “Showing the first N matches”, and a failed search shows the host's error.
Clicking a row closes the dialog with that hit; Escape closes it with none. Deliberately absent: regular
expressions, a case toggle, a glob filter and replace.

## Start work

- The title is the constant “Start work”; the dialog never renames itself under the user. A two-option
  target segment sits directly under it: New worktree or Project folder for Git projects. The
  only mode-aware prose is one line below it: “A separate git worktree on its own new branch.” or “No
  isolation: work lands in your project folder's current checkout.” The submit reads Create or Start.
- Git projects open on the worktree side. Plain folders open in Project folder mode with New worktree
  hidden and an explanation that there is no Git repository to isolate. All Start work entry points,
  including the rail's plus and project menu, remain available. Submitting enters Default without
  creating a repository; file and terminal tabs are available there. Branch discovery is skipped for
  plain folders. The worktree name and base picker are hidden in folder mode.
  Project Home hides its Create workspace card until Git discovery confirms a repository;
  Work in project folder and plugin project actions remain available for plain folders.
- The dialog names its project. When the host lists several open projects that row is a picker over them,
  checked on the dialog's own. Picking another project loads its branch catalog through a separate
  project session, so the window does not move and the base returns to that project's default; a project
  whose branches cannot be read is reported and leaves the dialog where it was. Submitting for another
  project opens its Project Home first, then creates or enters the workspace there.
- Worktree mode shows the project and a base-branch trigger reading “From {base}” on one row,
  wrapping on narrow screens. The starting command has a visible label naming the selected agent
  and its arguments, or Terminal command for a plain shell. The base-branch flyout is a searchable
  list grouped Local, then Remote with one subgroup per remote whose rows show the branch name without the
  remote; the full ref stays each row's identity and automation name. The host's default base is marked
  `default`. Enter in the search picks the first match, Escape returns to the trigger.
- Each remote subgroup's heading collapses and expands it; a collapsed remote's rows are not built, so search
  skips them. The choice is remembered per remote name in the profile (`CollapsedRemotes`), one preference
  for every branch picker rather than one per surface.
- The dialog opens from a cached branch catalog and a fresh catalog is prefetched in the background;
  when it lands it replaces the list and, unless the user already picked, the default base. The default base
  is whatever the host reports, never a literal `HEAD` sentinel that would be believed and persisted.
- Worktree mode has a Name field prefilled with the host's next free `workspace-N`, so the name is visible
  before creation and follows a prefetched catalog while untouched. Prompt text never replaces this
  suggestion. An agent's first task title names an untouched generated workspace after launch through
  the host's `set_title`; creation does not wait for a separate AI request. Editing Name takes precedence.
  A manually entered name is stored as the new workspace's label and supplies its branch:
  lowercase ASCII letters and digits, other runs replaced by hyphens, trimmed to 60 characters,
  with `workspace` as the empty-slug fallback. Existing local branches (including branch directories)
  receive a numeric suffix starting at `-2`. Later label renames do not rename branches.
- Folder mode hides the base picker and the name, and says where the work lands with an “On {branch}” line
  read from the catalog's checked-out branch (absent when HEAD is detached); submitting enters the
  project's Default workspace, creating nothing.
- A “Start in a terminal with” row offers Nothing, Terminal and each registered agent launcher (W9),
  using the launcher's icon factory for plugin assets. An unavailable launcher is disabled with its reason
  as the tooltip. The row starts on the user's default agent (host setting `default-agent`) when its
  launcher is registered and available, otherwise on Nothing. The chosen launcher's command is typed into a new
  terminal of the workspace once it opens, with the optional starting prompt.
- A multiline prompt above the launcher row uses “What do you want to work on?” and a 160-pixel
  minimum height. It is disabled with Nothing selected and
  focused when an agent is selected. Switching agents or targets preserves the draft. Enter submits;
  Shift+Enter inserts a newline. Both targets pass trimmed, nonempty text through the launcher's
  initial-prompt option; blank text or Nothing omits it.
- Terminal opens a shell with an optional starting command. Agents show
  their generated starting command in an editable field; edits retain the prompt and images as launcher
  arguments. Switching launchers preserves each command draft.
- Pasting an image into the prompt adds a removable preview. Up to eight PNG attachments of 8 MB each
  remain in memory until submission. Canceled or removed drafts write no files. Submission uploads
  attachments to the host clipboard directory before starting the agent; both local and remote agents
  receive paths on their own host. Switching launchers preserves attachments. Codex attaches them with
  `--image`; Claude Code receives instructions to read the image files.
- Selected target and launcher choices have an accent outline and subtle primary fill, distinct from hover.
- Worktree submit returns the choice, and the workbench creates the worktree with the host-suggested path and
  the name-derived branch (or the suggested branch for an untouched name), persists the base as the
  workspace's comparison target, and opens it. A failed create reports the error and keeps the rail consistent.

## Settings

### Frame and navigation

A modal two-pane card: a section rail under uppercase muted group headers, INTERFACE (Appearance, Highlighting, Editor,
Layout, Keymap, Terminal, Projects) then SYSTEM (Notifications, Host, Plugins, About). Active plugins' own sections
(`SettingsSectionRegistration`, keys `plugin:<id>:<section>`) are nested right under Plugins, indented behind a guide line,
in registration order; when a plugin leaves, an open section of it falls back to Plugins. The old section name
`Code Intelligence` still opens that plugin's page. The selected section is tinted. The navigation column is 224 wide; a
section label takes the row after its icon and ends in an ellipsis when it does not fit, with its full text as a tooltip,
and the icon, label and highlight never pass the item (`--settings-navigation`).

Page section headings share one `settings-heading` style: small, muted and uppercase (the text is uppercased wherever the
class is applied, plugin pages included), under a short muted intro line. A row with a single control or status (a
switch, a status line) is a `settings-row` border: name and description on the left, the control on the right, one 1 px
hairline below. About keeps its own fields, shared with the About window, and adds Open the setup guide.

Settings first opens on Appearance and afterwards on the section it was last left on in that window. Choosing the page
already open does nothing: no rebuild, no reload, scroll and focus stay (on a phone, with the section list in front, it
still opens the page). Another page and back, and a refresh for a relevant host broadcast, rebuild as usual. Unrelated
broadcasts (terminal titles, agent activity) leave the mounted page and its input state alone; changes to settings,
keymap presets or the project list reconcile the affected controls.

Settings is not a window: it is content in the workbench window's `OverlayHost` (`OverlayHost.axaml` / `.axaml.cs`), a
small reusable top layer over the workbench. The host shows one surface at a time over a dimming scrim that takes every
pointer press (nothing behind is reachable), confines Tab to the surface, closes it on Escape, pulls back focus that lands
behind it, and returns focus to the control that had it. While Settings is open the workbench's commands (close tab and
the other window chords) stay out of reach except the Settings chord, which only focuses the open overlay (and
`ShowSettings(section)` switches section); interface zoom still applies, since Settings sits inside the zoomed layout.
The card is 90% of the window in both directions (up to 1600 by 1200, never under 832 by 440, never past the window) and
centered in it (`SettingsView.FitSize`). A grip in its bottom-right corner resizes it (the card is centered, so each edge
follows the pointer at half the change); double-click resets. The dragged size is kept in the profile
(`Preferences.SettingsWidth`/`SettingsHeight`, 0 for none), kept between 560 by 440 and the window less 16 px a side, and
yields to a smaller window. The navigation scrollbar never auto-hides; while the list overflows it takes its width from the rows. Plugins is a page and a group: its label is semibold
and a chevron beside it folds its pages (choosing one unfolds them); the close button, Escape and Mod+W dismiss, and `Closed` fires once. A compact workbench keeps its
page: the overlay leaves the page bar uncovered, fills the rest with no scrim, shows the sections as a list with a one-line
summary each, and the system Back returns from a section to the list and from the list closes Settings. On Android the
card fills the screen.
Shared-setting writes go to the host and the view converges on the broadcast; a rejection shows “The host
could not save this change: …” inline and re-renders from host state.

### Pages

- Appearance explains that mode and pair are shared by every window and client while each device reads its
  own light or dark setting, then offers two top-level cards, Fixed (“Use one theme everywhere.”) and Match
  system. Fixed shows the theme list. Match system shows Light theme and Dark theme selectors filtered to
  that appearance plus a “Current on this device” row reading `<Light|Dark> → <palette> <theme>`; either slot
  may be normal or high contrast. First enable sends mode and the derived pair atomically; slot edits send the
  complete pair; returning to Fixed changes only the mode, keeping both choices. An unavailable or
  wrong-appearance configured theme is disclosed beside the fallback and never written back. Exactly one
  theme mutation may be in flight from this page: the mode cards, the theme list and both slot selectors
  take their real disabled state, painted from the disabled roles, until the request settles, so rapid
  complete-pair writes cannot overwrite one another with stale sibling slots. The page
  re-renders when the device appearance changes. All catalog, resolution and pair logic comes from
  `Rendering/Themes` ([Themes](../Rendering/Themes.SPEC.md)).
- Appearance also holds, in order:
  - Accent color (host setting `accent`): a row of named swatches (Frog is the default and first), the selection
    checked, plus a custom `#rrggbb` field applied with Use custom color or Enter; a malformed value shows a hint and
    sends nothing. The app itself is the preview: a choice applies to open windows at once, and each theme adjusts the
    lightness so the accent stays legible ([Themes](../Rendering/Themes.SPEC.md#accent-color)).
  - File type icons (host settings `file-type-icons` and `file-type-icon-style`): Plain (default, single-color),
    Colored, Material, None (generic glyphs) and Hidden (no icon at all; offered only by a host at protocol 20). It
    controls the core bundled icon set independently of Settings › Plugins. Hidden also hides plugin file icons, and
    names start where the icon was, with no blank slot. Choosing None keeps the style, so returning to a style restores
    it; changing the choice redraws Files, tabs and Changes in place.
  - Agent icons (host setting `agent-icons-colored`, protocol 26, `HostProtocol.AgentIconColors`; disabled on an older
    host): Plain (default) or Colored. Colored draws Claude Code's mark in its brand orange, Pi's in its three block
    colors, omp's in its gradient, the ACP mark in white on a dark theme (the text color on a light one) and a registry
    ACP agent's icon in its own colors, wherever the app draws them (chat tabs, New chat menus, rails, the agent chips,
    the agent pages). Plain draws every mark in the text color, registry icons included. Codex, OpenAI and Air Gateway
    ship no colored logo, so they stay plain. Open icons redraw on the broadcast through `Ui.AgentIconsChanged`; no
    view is rebuilt.
  - Window decorations, on Linux only: Automatic (recommended), Integrated header or System title bar over the host's
    shared `window-decorations`, following the broadcast. An active `TEREDITOR_WINDOW_DECORATIONS` environment override
    is named under the choices, since it wins. Open windows switch at once; the copy tells a user whose window manager
    keeps the old frame to open a new window.
  - Interface font size (this app; no subtitle, so the app does not name its fonts) and a Zoom row (−, the factor, +,
    Reset) that steps and resets this device's page zoom with the window's zoom command; on the phone pages it is the
    phone's own zoom.
- Small-number fields (font sizes, tab width, group limits) are sized from the digits of their maximum plus the stepper
  and padding, centered, on the row's right edge.
- Highlighting imports a TextMate JSON grammar from a file (Choose grammar file…) or pasted text, with comma-separated
  filename patterns, and lists custom entries with Remove actions. Adding an existing scope replaces it. Validation and
  file reads run off the dispatcher; errors preserve the form and leave host settings unchanged. The grammar payloads
  and patterns are shared through host state (`CustomHighlighting`), at most 512 Ki characters per grammar and 2 Mi in
  all, and apply to attached file/source/diff editors without restarting or changing documents. “Want some
  highlighting?” offers “Ask Claude to add it” and “Ask Codex to add it”: each uses the registered agent launcher in the
  current workspace with an initial prompt explicitly invoking the builtin `add-highlighting` skill. Buttons are
  disabled when the corresponding launcher or workspace is unavailable; opening Settings starts no agent.
- Editor is one section: Editor font size (this device; separate from the interface size; pinch changes it too), Font,
  Line height, Indent with, Indent size, Detect from file and Line numbers rows, then the zoom and wrapping rows. Everything
  but the size is shared host state and follows the broadcast. Font (`editor-font-family`) is an editable list: “JetBrains
  Mono” (bundled, sent as empty, the default) first, then this device's fixed-pitch families, listed off the UI thread when
  the page opens; picking one, or typing a family and pressing Enter or leaving the field, sends it, and Escape restores
  the host's value. A family this device lacks keeps its name in the field with a warning line, and editors draw with the
  bundled font. Line height (`editor-line-height`) is 1.0–2.0 in 0.1 steps (default 1.0, the font's natural line height).
  Indent with (`editor-indent-tabs`) is Spaces (default) or Tabs; Indent size (`editor-tab-width`) is 1–8 (default 4) and
  is also the tab display width; Detect from file (`editor-detect-indent`) is on by default; Line numbers is
  `editor-line-numbers`. A file editor resolves each key on its own: the `.editorconfig` files from its directory up to the
  workspace root (`indent_style`, `indent_size`, `tab_width`; `root = true` stops), then the file's own clear
  indentation, then these settings. Font and line height reach every file editor, diff and Markdown source live;
  indentation applies to file editors; terminals keep their own font. Show-whitespace is not offered.
  - The “Zoom the editor with pinch or Ctrl/Cmd + wheel” checkbox (`editor-zoom-gestures`, default on, live in every
    editor) decides whether a trackpad or touch pinch and Ctrl/Cmd with the wheel change the text size. Off, the editor
    still claims those gestures and ignores them, so the window's page zoom does not change either; plain and
    two-finger scrolling and the keyboard zoom shortcuts are untouched.
  - A Soft wrap group has two host-shared checkboxes, “Wrap editor lines at the pane edge” and “Wrap diff lines at the
    pane edge” (both default off): on, file editors or diffs (Changes in Stacked, One file, Split and Inline, and diff
    tabs) wrap long lines at the pane edge; a bounded line width still wraps at its column. A change applies in place
    to open editors and diffs without rebuilding other panes.
  - The Wrapping rows are two compact `settings-row` rows, File and Markdown. Each has a name and muted detail, then a
    wrapping line of controls in a stable order: the “Limit lines to this width” switch, then a “Limit lines to” 40–240
    integer field with a `symbols` suffix. The field is disabled while the switch is off. No label is truncated at a
    narrow width. Defaults are 120 and 78, bounded. The field commits on Enter or focus loss (no Save button); an
    invalid draft is marked with a range error, never sent, and reverts on focus loss; Escape restores the host value.
    A broadcast updates an untouched field and the switch in place, but keeps an edited draft.
- Layout holds the side group limit (window-local, 1–32, with its own Save button; in a window with unified chrome the
  left side is not customizable, so it reads “Right side groups”), “Tabs shown together open as” Columns or Rows (an
  app preference for a new pair from a tab's menu), and the app-local “Preview tabs” switch, on by default, which
  controls the preview slot: off, every file or spec open keeps its own tab and no open waits out the double-click
  window. It offers no layouts, tab modes, bottom zone or reset: tabs always live under their workspace in Projects
  ([Default layout](../Docking/SPEC.md#default-layout)).
- Keymap (`KeymapSettings`, `KeymapPage` in `SettingsView`): a preset ComboBox (IntelliJ first, then custom presets) with
  New preset… (a copy of the selected preset under a typed name), Rename…, Duplicate and Delete (Rename… and Delete only
  for custom presets; deleting the active one, after a confirmation, falls back to IntelliJ). Choosing a preset makes it
  active for every window. The picker and the four buttons share one left-aligned row with 8px gaps; where they do not
  fit, the buttons move under the picker together, and split two and two on a narrower page, so none wraps alone. Under
  it a search box filters the actions, listed in collapsible groups with counts (the whole header row toggles, with no
  triangle, and a group without an icon has no icon slot; built-in: General, Navigation, View, Tabs and windows,
  Language; then a Plugins section with one subheading per plugin, showing its icon and name). Search filters across
  every group and expands the matches. A conflicts line counts the chords two actions share (“No conflicts”, “N shortcuts
  are used twice”) and jumps to the first; a conflicting row is marked Conflict. Custom presets get a per-group Reset
  group, and a Plugin not available group holds stored bindings of plugins that are off. Each row shows the action name,
  its category (none for a plugin whose group is its own name; never “Built in” and never the plugin name twice) and its
  one or two chords in the platform's symbols; the row's Edit button or a double-click records a chord for the first
  chord, a second Edit for the second, each shows “Press the shortcut…” and the pressed chord live, Escape cancels,
  Backspace or Delete clears. A taken chord names the other action and offers Reassign or Cancel; a terminal-reserved
  chord is refused with the reason. Reset to preset restores a row from the preset it was duplicated from (custom
  presets). IntelliJ is never edited in place: the first edit creates `My keymap` (numbered when taken) without a
  dialog, selects it and records into the copy. Changes are host-state changes; the page and every window refresh from
  the broadcast. `--keymap` checks it.
- Terminal:
  - Terminal renderer, on macOS only: Metal (default; it may use more RAM, and the option says so) or Skia, an app-local
    preference. A change reattaches terminal views in every window without ending their host shells. Windows and Linux
    terminals always use Skia, so Settings never offers Metal there.
  - Replayed output (`terminal-replay`): Off, 16 KB, 64 KB (default), 256 KB or 1 MB in a drop-down list with the
    selected size's description beside it; a stored size outside the list gets an item of its own. The selection moves
    when the broadcast arrives.
  - Programs: “Desktop notifications from programs” (`terminal-notifications`, OSC 9 and OSC 777; turning it on asks the
    system for permission) and, on macOS, “Option key acts as Alt” (`terminal-option-as-alt`).
  - Bell (`bell-features`): mark the tab until viewed, request attention while in the background, play the system alert
    sound; none checked is `none`.
  - When the shell exits (`terminal-keep-after-exit`): close the tab (default) or keep it with an exit notice.
  - Undo close (`terminal-undo-close`): Off, 5 seconds (default), 15 seconds or 1 minute.
  - Shell integration (`shell-integration`, disabled on a host without `HostProtocol.ShellIntegration`).
  - Secure keyboard entry, on macOS only: “Secure input for password prompts (macOS)”, an app preference
    (`SecureInputForPasswords`).
  All but the renderer and secure input are host settings that follow the broadcast.
- Projects holds the host setting “Group workspaces under the terminal or chat that created them”
  (`group-workspaces-under-creator`; against a host below protocol 25 it edits this app's profile value, see
  [../Panels.SPEC.md](../Panels.SPEC.md#projects)) and the shared list of open projects, each with a remove button
  (“Remove from open projects”) that sends `ForgetProject`, under the label “Open projects”.
- Notifications: one “Enable notifications” switch over the host's shared `notifications` setting (default on),
  following the broadcast rather than the click. Turning it on also asks the system for notification permission, while
  the user is present. The line below says the operating system delivers them, or that this platform has none.
- Host separates “Connect to another host” from “Share this app as a host”. Connect to a Tailscale host starts a
  separate app instance as a Tailscale client (`--tailscale`), keeping this one's local host; the plugin-owned Settings ›
  Tailscale shows verified pairing requests and remembered-device revocation ([Tailscale](../../Tereditor.Plugins.Tailscale/SPEC.md)).
  The connect card follows the Tailscale plugin: with it off, the button gives way to “Turn on the Tailscale plugin to
  use this.” and an “Open Plugins” button (Settings › Plugins), and the plugin's own Settings page and pairing listener
  are gone with it (`--tailscale-settings` pins both states).
  `HostSettings.cs` is desktop-only (excluded from Android and Browser), so `TailscaleOn` exists only there. The shared
  Settings change check in `SettingsView.SharedChanged` reads it under `#if !ANDROID && !BROWSER`; the other builds have
  no Tailscale rows to refresh.
  Listener fields, status and actions belong only to the sharing card. Client-only Android/browser
  views instead head their current-host details and Disconnect action “Connected host”, and a desktop app connected to a
  remote host explains that serving must be started at the app running the embedded host.
  - The sharing card controls the app-owned embedded listener shared by all its windows. Bind address defaults
    to 127.0.0.1 and port to 54123 (0 requests an available port); the random session token is masked.
    Start listening / Stop listening runs off the dispatcher, disables fields while pending or listening, reports errors
    inline with drafts preserved, and updates all open Host pages. Copy endpoint and Copy token are
    available while the shared listener runs. While [Tailscale pairing](../../Tereditor.Plugins.Tailscale/SPEC.md)
    has its own listener, the status says what it is and its address, and Stop listening stops
    every listener; starting the shared one is offered again after that. Closing Settings retains serving; app exit
    stops it. Address, port and token stay in memory.
  - Serve on start (`serve-on-start`, default off) starts serving at launch with the default loopback address and
    port and a new token; a failed automatic start shows in the status line as “Not listening. The host could not
    start when the app started: …”.
  - While listening, a QR button beside the copy buttons draws the connect link (`State/HostLink.cs`: the address
    another device can reach, and the session token) with `QrCodeView` only while asked for, and hides it again when
    listening stops, because the code is the credential. A listener on every interface is named by the computer's
    first network address; one on loopback says it cannot be reached from another device.
  - Local browser access lists approved browser origins with Revoke access, or “No approved browsers.” (see Local
    browser consent below).
- Plugins (`PluginsSettings.cs`) lists every roster row of the host this window is connected to, under one heading per
  manifest category (`PluginCategories.Order` first, other names alphabetically, “Other” last; refused and failed rows
  gather under Unavailable) with a row of jump links to the headings: icon (Claude Code and Discord in their brand
  colors, other marks in the text color), label, the version of an external plugin, origin, status, description, a
  contribution summary, the reason of a failed or refused row (an external plugin switched on is refused, since external
  plugins do not run), and the enabled plugins that depend on it.
  A failed or refused row's switch shows off and cannot be used, except a refused row still switched on in host
  state: its switch shows on, so the user can turn it off. A window connected through Tailscale locks the plugins
  Tailscale needs. The switch disables at once (the host cascades
  dependents off) and enables after a “Also turn on …?” confirmation when disabled dependencies must come too,
  sent as one batch (`PluginSwitches`); when a dependency in the chain is missing, failed or refused, it refuses
  instead: nothing is sent, the switch stays off and the page's notice line names the dependency and why. Failed rows
  offer Retry; Rescan re-reads the plugin roots; the External plugin directories editor adds and removes roots as one
  `plugin-paths` change each. The card list is virtualized: only cards near the viewport are realized, and a card
  (`PluginCard.axaml`) is recycled across plugins rather than rebuilt. Each plugin keeps one card model for the page's
  life; a roster change updates that model in place, so a broadcast never recreates a card or moves the scroll, and
  unrelated broadcasts (roster and roots unchanged) do nothing. `--plugins-settings` checks a 48-plugin roster. A
  remote host's plugins' UI halves run in this app.
- A plugin section shows the plugin's own control under its label. Settings › Code Intelligence is the Code
  Intelligence plugin's page, built by the plugin with a slot below it for what other plugins add (Air Context); it
  has its own heading ([Code Intelligence](../../Tereditor.Plugins.CodeIntelligence/SPEC.md)). Its Java/Kotlin provider
  applies to every project on the connected host; provider-specific project JDK, installation and importer
  configuration remain workspace-scoped. The memory guard's settings are the Processes plugin's section, Settings ›
  Processes ([Processes](../../Tereditor.Plugins.Processes/SPEC.md); behavior in the Terminals spec, “Memory guard”).

### Local browser consent

A local browser can request access without copying a session token. The owning app presents
Allow/Deny with the exact requesting Origin and the scope of access. Deny has initial keyboard
focus; Escape, closing the prompt, browser cancellation and listener shutdown never grant access.
The prompt uses the compiled local-browser fields (`LocalBrowserApprovalFields`) inside the shared dialog frame and is
owned by the current app window or its visible dialog. Settings › Host lists approved origins and offers
Revoke access; credentials are never displayed there. This is ephemeral listener management,
not a persistent host setting or a remote-client approval surface.

## First-run guide

`OnboardingView` is a large card in its own dialog layer over the workbench (and over Settings), with the frog and the tereditor
name, a four-bar progress line with "n of 4", an eyebrow, a heading, one explaining line, Set up later on the left and Back and
Continue (Finish on the last step) with the Mod+Enter hint on the right. Its static layout is compiled XAML; rows built from the
plugin roster are C#.

- When: a desktop window offers it once per run, after its startup routing ended and the dispatcher is idle, while the host's
  `onboarding-done` setting is off (protocol 29). Only the first window offers it, never over Settings or a dialog, and never in a
  phone layout, the browser or Android, where the guide's choices (local agents, desktop notifications) do not apply. A host below
  protocol 29 cannot keep the flag, so it never offers it. Set up later, Escape and Finish set the flag. Help › Set Up tereditor…
  (macOS), Set up tereditor… in the window menu (unified chrome) and Settings › About's Open the setup guide open it again on every
  platform.
- Step 1, where new agents open: Chat or Terminal, two equal cards with no badge or recommendation, each with a small preview drawn
  in the theme's colors. The selected card is what Claude Code does now: its stored `mode`, else Claude Code's own default, Terminal
  (a fresh profile starts on Terminal). Pi's stored `presentation` (default Chat) decides the card only when Pi is the default agent
  (`default-agent` = `pi`); otherwise it is not read (`OnboardingView.CurrentMode`). Continue with the card unchanged writes nothing;
  a changed card writes Claude Code's `mode` and Pi's `presentation`, and each stays changeable in its plugin's Settings page. Codex
  and omp only run in a terminal and ACP only in a chat, and the cards say so.
- Step 2, the default agent: agents grouped by whether they open in the chosen place (chat or terminal), with "Found on this
  computer" or "Not found on PATH" (an enabled plugin's launcher answers first; otherwise, on a local host only, a PATH scan off the
  UI thread that only checks files exist). An agent that is not on PATH but whose manifest sets `ManagedDownload` (Pi and omp, which
  tereditor can download as a pinned copy; carried in the roster and over the wire as `PluginRosterMessage` member 19) reads "Not on
  PATH, but we can download it for you"; Claude Code, Codex and ACP agents cannot be downloaded, so they keep the plain line. The line
  only informs: the guide has no download button. The picked card's mark is the primary fill with the on-accent check, held to 3:1 or
  more (the pair is gated at 4.5:1 in the theme checks). Continue saves `default-agent` and turns the picked agent's plugin on only if the user
  clicked its card, through `PluginSwitches` (dependencies are asked about, as in Settings). The default agent comes first in the
  Agent pane, starts selected in New workspace, and authors blueprints when it is Claude Code or Codex.
- Step 3, plugins: every plugin the host can run (refused and failed ones are left out), under its category in
  `PluginCategories.Order`, with early-support badges, one switch each and a switch per category. Each row shows the plugin's manifest
  description (wrapped, so none is cut off); outside the language rows, which show none, every builtin row either has a name that says
  what it does (Claude Code, GitHub, Discord, Tailscale, Codex, Pi, omp) or a description of 1 to 60 characters that no other row repeats,
  so the manifest text is short at the source and Settings › Plugins shows the same words. The jump buttons sit in a bar above the
  scrolling list (`PluginJumpBar`), so they stay in view while the list scrolls; each scrolls its category to the top, and the
  button of the section at the top of the list is marked (`CurrentCategory`). Their names are `Go to <category>`, and the bar wraps at
  the narrow width. The language
  categories fold into one Languages section, closed until opened. Plugins that act as soon as they are on (Tailscale's pairing
  listener, Discord's presence, Claude Code's account check, Codex's skills, omp's profile) say what turning them on does and are
  skipped by category switches. Switches save at once through `PluginSwitches`, the path Settings › Plugins uses.
- Step 4, notifications: the `notifications` and `terminal-notifications` settings, Allow (asks the system for permission and turns
  notifications on), Send test notification, and Open System Settings on macOS only. The system is asked only on a click.
- Narrow: below 680 pixels the choice cards stack, agent cards take one column and the margins shrink; the body scrolls inside the
  card. `--onboarding` covers the flow and renders every step.

## Code Intelligence pane

The Code Intelligence tool pane (`LanguagePanel`, tool id `lsp`) is one control for every workspace and project of a
window: a switch calls its `Retarget`, which drops the old workspace's inventory, rows, added or expanded servers, status
line and plugin-slot sections, cancels its requests (the pane's lifetime is replaced, so replies are rejected), closes its
settings windows and reads the new inventory at once. Configuration views (`LanguageConfigurationView`) are kept per
workspace and server, so an unsaved draft stays with its workspace and returns with it, and is never saved into another;
views of workspaces that no longer exist are dropped. Each configuration view also offers the project-wide “Start before
first agent in this project” checkbox; it saves immediately and does not alter workspace settings
([language services](../../Tereditor.Host.Core/Language/SPEC.md)). The Settings page is the plugin's
([Code Intelligence](../../Tereditor.Plugins.CodeIntelligence/SPEC.md)); the pane keeps its own copies of the views the two
share.

The pane and the Settings page both state, in one muted line (`LanguageNotes.Lifetime`: “Servers start on demand within
the limits below. Agents can start the ones they need and manage this configuration.”), how servers start. A headless
check (`--lsp-ui`, `--lsp-settings`) asserts the text in both places. Rows of running servers show who started them and the
agent call count with the time of the latest call. Server rows abbreviate “Language Server” and “LSP” to “LS” in display
names and convey runtime status only with the left-hand vector mark or spinner, with a status tooltip and accessible name.
Error and configuration details and actions remain visible. Protocol names, server identifiers and acquisition metadata
retain their original spelling.

Quiet states of the Language servers section are one short line plus at most one action, in plain words, with no internal state name. Language services off (the host answers `disabled`): the section is "Language services are off." and a Turn on link that saves the `lsp-enabled` setting through host state (the same switch as Settings › Code Intelligence; no link without shared state). The limits note, status, server list, Add language server, hidden toggle, Running servers and the no-plugins block are hidden meanwhile. No plugin enabled: "No language server plugins are enabled. Turn one on in Settings › Plugins." with Open Plugins settings, and no limits note. A host reply shows its detail without the `state:` prefix; "Reading language servers…" ends with the first inventory. Covered by `--lsp-narrow` (at most one text line in the off and no-plugins states, Turn on works); `--lsp-render <dir>` writes PNGs of these states.

A collapsible "Running servers" list (`LanguageRunningView`) is the last part of the Language servers section, under the server list and above the Air Context section; it is hidden while nothing runs. It lists every running
server on the host, grouped by workspace folder (full path in the tooltip) with the current workspace first, each
with its server, state, memory, idle time and a Stop that releases it (it restarts on its next request). The
header is the one-line summary ("Running servers · 20 · 28 MiB"); the section starts collapsed when more than five run.
It polls the host's `running` operation every 5 s off the UI thread while shown.

Server rows are a grid at every width (static, in `LanguagePanel.axaml`): one header line holds the
status mark, the language icon, the name, settings and Start/Retry, with the status, icon and action
columns fixed-width (20, 28, 28 and 56 px) so they line up across rows; shared-size scopes are not used, because Avalonia's scope retains the column definitions, and through their bindings every row ever shown. Rows are dense: 4 px vertical padding, 2 px between detail lines, a 1 px hairline between rows. Every detail line (needs, install text, links, suggested-by, provenance, version) starts at the name's left edge: link buttons in rows use `0,2` padding so their text aligns, and Hide/Unhide share the suggested-by line, beside it when it fits and on a line of their own when it does not. The suggested-by reason wraps onto as many lines as the file name needs and is never trimmed with an ellipsis; `--lsp-narrow` asserts this at 300 and 700 px. A plain suggested row stays within 56 px (`--lsp-narrow`). The pane has no Refresh button: it re-reads the inventory when mounted, on host broadcasts about tool paths, hidden servers and configuration, and by the polling rule below, with one request in flight at a time and stale replies for another workspace rejected. The workspace line is the Kit `PathLine` (folder icon, code font, middle-trimmed, full path as tooltip), the same control the Claude Code pane's scope uses. `RefreshRows` reconciles the list by server id, replacing only rows whose state changed, and `--lsp-narrow` asserts that 50 refreshes of 20 servers release replaced rows. The name fills the remaining width on one
line, trims with an ellipsis and shows itself as a tooltip; suggestion, status and exit details sit
below it, aligned to the name column, and only long free text wraps. The shared pane header trims its
title before its buttons, so no pane title runs under + or −. `--lsp-narrow` (also part of
`--lsp-ui`) asserts at 160, 220, 320 and 480px that status, icon, name and actions share one line,
action columns align across rows, the name stays on one line, detail text is no narrower than its
longest word, row actions stay visible inside the row, and pane titles end before their buttons.

The pane re-reads the host every 3 s while a server is installing, initializing or starting, after an action of its own, or until the first inventory arrives, and every 30 s otherwise (host broadcasts cover settings changes). The host reuses its file census and tool probes for 30 s. A row is replaced only when its content changed (presentation and dependency lists compare by content, since every reply builds new ones), so a poll never rebuilds unchanged rows under a click or drag; `--lsp-narrow` asserts it.

Start never fails silently. When the provider choice or the license terms block a server (IntelliJ for Java and Kotlin), the pane and the server's configuration dialog show one shared notice (`LanguageBlockedNotice`): a short reason and inline buttons, "Use <server>" (writes the provider through the host as `setJavaKotlinProvider`, then starts again) and "Review and accept terms" (the terms window; accepting starts the server). Start with unaccepted terms opens that window itself. A start the host refuses keeps its error in the status line through the list refresh that follows. `--settings-terms-ui` covers it.

A row whose server declares host tools lists them when expanded, and always while a required one is missing: the row
then reads `Needs <name>` once, in red, before any start: the tool list leaves out that line in the pane
(Settings, which has no row status, keeps it), and both build it with one helper. Each tool the next launch needs shows where it was found, that it is downloaded on first use (Bun, no error), or its install hint (selectable, with
Copy install hint), and offers Use path… (a file picker; the chosen path becomes the host-wide `language-tool:` setting,
changed off the UI thread) and Clear path when a path is set. Rows re-read the servers when the setting's broadcast
arrives, so Retry works without a restart. The rows are one shared control (`LanguageDependencyList`), which inherits
the host state from its pane and reports status through a bubbling event. `--lsp-dependencies` asserts the pane and the
page. An http(s) URL in an install hint or a server's detail is a link (`LinkedTextBlock`, trailing punctuation excluded) that opens through the same launcher as the other links, so on a remote host or the web client it opens on the client machine; Copy install hint still copies the plain text.

Rows can be hidden per project. Suggested, idle or unavailable rows show an inline Hide link; every row's context menu
offers Hide, or Stop and hide for a running server (it is stopped first, since a hidden server is not shown, suggested
or started for agents). Hidden rows leave the list and the Add dropdown, and a footer link reads `N hidden · Show`;
Show lists them again with Unhide, and the link then reads `N hidden · Collapse`. Hiding is a personal preference, so it
is host state (`ProjectLanguageHidden`, project root to server ids, changed through the `setProjectHidden` language
operation off the UI thread), never the shared `language.toml`; panes follow its broadcast. `--lsp-narrow` (also run by
`--lsp-ui`) asserts Hide, the footer, persistence across a reload, that a hidden server is not offered, Show and
Unhide, and that no row reads `Needs` twice.

Every host call of the pane is bounded (20 s to read or stop, 120 s to start): a call that never answers or throws leaves the status line with the reason and a Retry button, and the request slot is released, so a later refresh is never swallowed by a dead one. A workspace switch makes the retained panes inert while it runs, and the Code Intelligence pane is made clickable and scrollable again when the switch settles or fails. `--lsp-narrow` asserts the timeout, the throwing call, the bounded log and the lag watchdog.

The Code Intelligence lifecycle log is `~/.tereditor/logs/code-intelligence.log` (about 2 MB, then moved to `.1`, one copy kept), written by a background thread so no caller waits for the disk; it holds names, ids and durations, never file contents. One line per event, `UTC-timestamp LEVEL tid=<thread> evt=<name> key=value ...`; operations log `<name>.begin` and `<name>.end` sharing an `id=` with `outcome=` and `durationMs=` (`pane.refresh` and `pane.rpc` in the pane, `host.language`, `host.server-start`, `host.initialize`, `host.project-graph`, `host.server-stop`, `host.server-exit`, `host.slot-wait`, `host.inventory-scan` in the host), `pane.state` names who changed the pane's enabled or hit-test state, `pane.layout` its size, viewport, extent and the ancestor that blocks input (`blockedBy`), `still-waiting` repeats every 5 s for any operation pending longer, and `ui-lag` is a WARN when the UI thread ran a no-op more than 250 ms late. To read a freeze: grep `ui-lag` (UI thread stalled), then `still-waiting` and `.begin` lines without a matching `.end` for the same `id` (a call that never completed), then the last `pane.layout` `hitTest`, `enabled` and `blockedBy` fields.

## Not built

- Shared Settings primitives: pages keep their own control shapes rather than shared row, group,
  segmented-control and notice primitives. Appearance has no Theme mode (System, Light, Dark) and Contrast
  (Default, High) controls with the specific theme behind a collapsed disclosure, and the editor line width is
  not a group of Appearance. Notifications has no permission notices.
- A Windows shell picker.
- Keeping the Create workspace dialog open to retry after a rejected creation; the dialog has closed by
  then and the failure is a toast.
- Toasts for the remaining rejections that follow a confirmation (closing a project, removing a worktree,
  initializing a repository, closing busy terminals); they still use the window's error line.
