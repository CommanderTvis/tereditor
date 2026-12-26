---
id: module-plugin-ui-kit
type: module-design
status: active
title: Plugin UI kit — the shared controls
parent: module-plugin-api
tags: [ui, plugins]
---

# Plugin UI kit — the shared controls

## Responsibility

The primitives, Markdown renderer, code editor frame and diagram view every plugin's UI half needs, moved out
of `Tereditor.UI/Rendering` so a plugin can render UI without reaching into the app's state, host, themes
catalog, workbench or panels. The app uses the same controls from here; there is one copy.

Small shared helpers live here too: `FindBar`, `DrawnTree` (the virtualized tree below), `RegistryRow` (a row of a
registry-style list on fixed columns, as in Settings › Code Intelligence), `DownloadStrip` (a running job with an
endless bar and Cancel), `HoverLink` and `LinkedTextBlock` (link-like text and plain text with inline web links),
`InterfaceZoom` and `ZoomChords` (page zoom for every window, and the chords a self-zooming view keeps), `TabNames`
(how running text quotes a tab's title), `Units` (a number and its unit joined by a no-break space) and `ViewerLimits`
(the sizes past which a viewer degrades).

`FindBar` searches the controls under a root (editors and rendered text), or, given an `IFindSource`, is only the input and
the count while the source finds, highlights and reveals matches itself and reports the count; the drawn, virtualized chat
transcript uses that form. The count reads `3/17` everywhere, and its automation name "3 of 17". `IFindScope` and
`FindScopes.Focused` let a window command open the find bar of the view that holds the focus.

## List and pane

`MasterDetail` is a list on the left and the selected item's pane on the right. The list is 280 px wide by default (`RailWidth`) and the user drags the divider to resize it. Rows come from `Row`: icon, name, a small note after the name (a version), one trimmed line of description, an optional trailing action (an Install button, a check mark) and an optional red problem dot. `Group` adds a heading between groups of rows; a heading is never selected and never reported. The list takes the height it is given and scrolls on its own, and the pane scrolls on its own when it is taller; the header above the list and the footer under it stay put. `SetRows` keeps the selection and does not raise `Selected`. A list that sets `RowMenu` (a menu by row id) gets row context menus: a right click or a long press selects the row and opens its menu at the pointer; the menu key and Shift+F10 open the selected row's menu under it. Headings and empty space have none. `SettingsBody.FillHeight(page)` gives a page the height of the settings body (at least 360 px) and follows it, so a master-detail page never grows past the body: the body does not scroll, and only the list and the pane do. The ACP settings and the Model providers page use both.

## Provider key row

`ApiKeyRow` is one provider in a key list: a title row with Add key or Replace key and Remove key, hints under it, and a masked key form. The form is one line (field, Save, Cancel) and the field takes the remaining width; when the row is too narrow to keep the field at least 200 px, Save and Cancel wrap under it. Model providers and the plugins that fill it share it.

## Option cards

`OptionCards` is the shared choice control for a setting with a few fixed values: a vertical group of bordered cards, each a title and a one-line description, the selected one with the accent wash, accent border and a check at the right (the Appearance theme choices). Each card is a radio item for assistive technology (its name is the title, its help text the description); Up/Left and Down/Right pick the previous and next card and move focus, Space and Enter pick the focused one. `Chosen` is raised only by the user, `Show` moves the selection without raising it, so a host broadcast never loops. `Columns` = 2 lays the cards out as a compact grid for many short options. Settings pages use it instead of a drop-down when every option can carry a description; long or dynamic lists (models, fonts, languages, servers) stay drop-downs, and so does the terminal replay size, which shows the selected size's description beside the box. `OptionCards.Card` builds one card for pages that rebuild their list.

## Core file icons

[File-type icons](FileIcons/SPEC.md) are bundled here for every app client; the host holds only their shared enabled setting. They require no builtin plugin or asset RPC.

## Menu action icons

[Menu action icons](ActionIcons/SPEC.md): every menu icon is chosen by meaning through one registry, so a meaning such as Delete has a single icon everywhere.

## Frontmatter editor

`FrontmatterEditor` is the one editor for YAML frontmatter, used by the Markdown preview (any `.md`
file starting with a frontmatter block); plugins pass a `FrontmatterBlock`, a commit
callback receiving the whole ordered property list, and optional per-key suggestions. One line per
property: aligned key column, inline value fields that read as text until hovered or focused, a list as
small removable chips with a trailing add field, a one-level mapping as nested rows, and a small
remove button shown only on row hover or focus. There is no type selector: the shape follows the value
and a row's context menu converts text, list and mapping. `Frontmatter.WithProperties` writes edits back
keeping the body, leading comments and the exact source lines (quoting, comments, spacing) of every
unchanged property; only changed or new properties are re-serialized. A block using any construct the
editor cannot round-trip (nested mappings deeper than one level, block scalars `|`/`>`, anchors and
aliases, nested or structured flow items, duplicate keys, lines that are not `key: value`) is shown as
raw read-only text and never rewritten. Parsing and edits are in-memory; the host owns file I/O.

## Shared control states

`ControlStyles.axaml` (a compiled XAML class that `Ui.ApplyResources` adds to the application once) and
`Ui.ApplyResources` own button, toggle and checkbox states for the entire app
and its plugins, including compiled layouts and controls created from code. Primary, link, quiet and
Welcome card variants share these rules; panes do not copy Fluent state resources. Button content
is vertically centered by default (Fluent leaves it stretched, which tops the text of fixed-height buttons);
a control that wants otherwise sets it locally. Italic text in a `TextBlock` is not clipped to its layout box, so the
slant of its last letter stays visible; its width, and every indicator after it, is the same as upright text. A number box (`NumericUpDown`) centers its value vertically and keeps
a text box's padding, so its digits start where a text box's text does; its inner text box and spinner take no minimum
height of their own, so a fixed-height box holds them, and an unconstrained one is as high as a text box. A number
box is one field with one rounded outline around its value and its stepper buttons: the inner text box draws no frame
or fill of its own, a stepper paints a fill only under the pointer, and the outline itself takes the active border color
with focus and the disabled colors when disabled. `--number-box-centering` compares its corners, and those of an editable
combo box and a text box with a button, with a plain border at 1x and 2x. An `Expander` header is plain text with a chevron and a hover fill only; the expanded (checked)
toggle never takes the primary fill. Selected toggles
retain an accent outline when hovered or pressed. Checkbox glyphs use the same contrast-safe foreground
as primary buttons: retain the manifest foreground when readable, otherwise use the more readable
black or white against both normal and hovered fills. Button factory labels and icons follow the
control foreground. Disabled controls use the shared disabled colors.

## Where menus open

A menu a button opens sits below the button with their left edges together, or their right edges when the button is at a panel's right edge. A button at the bottom of the window or of a panel (composer, status bar, a pane's footer) opens it above. A right-click menu opens at the pointer. The popup may flip or slide to stay in the window. Every `ContextMenu`, `MenuFlyout` and `Flyout` made in `src` states its `Placement` where it is made (`PlacementMode.Pointer` for right-click menus), because a flyout left to its default opens centered on its button. `--menu-placement` fails on one that does not. Popup offsets and custom placements are in window units: a flyout placed by hand measures its anchor in the window, never inside the zoomed page. A flyout that must not move with its button uses `PinnedFlyout` (the terminal's and the chat view's chip menus): it opens over the button with their left edges in line, under it when only that side has the room, with right edges in line at the window's right edge, and scrolls when neither side is tall enough.

## Menus filled before opening

A native popup keeps the size it measured when it opened, so items added or changed afterwards are clipped.
A context menu whose items need off-UI-thread work registers through `MenuFill.FillBeforeOpening`: an open
request (a context request, or `MenuFill.Open` from code, since `ContextMenu.Open` raises no `Opening`) keeps
the menu closed, gathers on the thread pool, applies the result on the UI thread and then opens the menu once
on the control that asked. A request made while a read is running is ignored, so the running read is never restarted;
the optional `busy` callback is told when a read starts and ends so the holder can show it (the Changes pill dims). A canceled lifetime or a holder that left the visual tree drops
the result, and a menu with no items stays closed. The editor menu, the Changes scope and comparison-branch
menus and the Projects workspace menu (its Open in editors) use it; Ghostty's terminal menu, which cannot depend
on this kit, follows the same rule itself. Checks record each menu's items when it opens and require them unchanged
once its read has landed (`MenuFillProbe`).

## Quiet scrollbars

Adapted from ThinkRail's quiet scroll area. The same
stylesheet replaces Fluent's scrollbar presentation for every `ScrollBar` in the app and its plugins: a 6px
transparent track with no arrow buttons, a thumb that is transparent at rest, the border color while its
`ScrollViewer` carries intent, and the muted text color under the pointer or while dragged. Intent is
pointer hover, keyboard focus within, or scrolling with a 700 ms grace period (`QuietScroll` adds the
`quiet-scroll-intent` class); an ancestor's intent never reveals a nested viewer's bars, because each
selector reaches only its own template's bars. The editor frame's bars, which sit outside a viewer, take
the frame's hover as intent. High contrast themes keep a 2px resting hairline in the hint color. Clipped
directions of every viewer fade through pointer-transparent 16px edge curtains, an opacity mask on the
content presenter so the fade reveals whichever surface lies beneath without a per-surface color; when
both axes are clipped only the vertical curtains show. Terminals keep Ghostty's own scrollbar. The mask is
a Skia layer the size of the whole viewport, so the memory switch `TEREDITOR_MEMORY_CURTAIN_OVERLAYS=1`
(off by default, scripts/README.md) draws the curtains instead as two gradient strips in the background's
color, in a pointer-transparent control inserted right above the presenter and below the scroll bars of the
template panel (a `Grid` or plain `Panel`); it applies only where the first painted background at or above the
presenter is one opaque solid color, keeps the mask elsewhere, and takes the new color after a theme change.
`--memory-switches` checks that both draw the same pixels over a solid background.

## SegmentToggle

`SegmentToggle` is one option of a segmented switch (`Ui.Segment` builds it; the Files and Changes toggles, the review
pane's Stacked | One file, Split | Inline and List | Tree, and the resource views' switches use it). A group of mutually
exclusive options always has one selected: a click, Space or Enter on the selected option runs nothing (no `Click`, no
saved setting), and Left/Up and Right/Down choose the previous or next enabled option of the same parent panel, focus it
and run its click handlers; the ends do not wrap. It is styled as a plain `ToggleButton`. `Standalone()` turns an option
into an on/off toggle that looks like a segment (the diff's Outline). Do not hand-roll a `ToggleButton` group.
`--segmented` checks click, Space, Enter and arrow keys on the shared control, the review pane's three switches and that
no setting is written when the selected option is activated.

## Switch

The fork's shared `Switch` is Avalonia's `ToggleSwitch` with a label and controlled checked state,
without visible On/Off text. Its compiled template keeps a 40×24 target, 36×20 track and 16×16 thumb.
Mouse, keyboard and automation activation request the next value exactly once instead of flipping it;
the caller updates the checked value. Dragging the thumb is a click, never a state change of its own.
Disabled switches and handled click events make no request. ToggleSwitch's own automation peer reports
the label and toggle state. Checked, unchecked, hover, focus and disabled colors follow the shared theme brushes.
The parameterless constructor, bindable label/state and change-request event support compiled plugin
layouts; the convenience constructor supplies the same contract from code. Programmatic state updates
publish toggle automation changes without requesting another update.

## Boundary

- Owns, in `Tereditor.Plugins.UI.Kit`:
  - Shared theme brushes, interface and code fonts, live theme updates, color composition
    and primitive controls. All consumers use the same palette and control factories.
    `Ui.Text` is a one-line label that ends in an ellipsis; `Ui.Note` is a pane body's note (loading, empty, a hint): top-aligned and
    wrapped.
  - Semantic typography and layout roles are generated from the app’s authored design files.
  - `Switch`, the controlled boolean primitive: a `ToggleSwitch` with a compiled target/track/thumb
    template and ToggleSwitch's own toggle automation. Browser transition/reduced-motion behavior and native appearance
    remain to be audited against the fork.
  - `DialogWindow` (compiled XAML card shared by every dialog), owned by a `Window` rather than a
    `WorkbenchWindow`. Choice toggles use an accent outline and subtle primary fill for selection,
    including while hovered or pressed, so selection stays distinct from pointer feedback.
  - Search and bounded document presentation. Find searches rendered text blocks or a Scintilla
    buffer within the supplied scope, selects and scrolls the current match, and restores the
    opening control's focus on Escape. Enter / Shift+Enter and, while the bar is open, Mod+G / Mod+Shift+G step.
  - `Visualization.ZoomGesture` shares the fork's zoom bounds, toolbar step, Control/Command detection
    and bounded wheel delta math; Avalonia's upward-positive line delta is converted to pixels.
  - `ScopedSetting` provides configuration scope/source rows and their filter toolbar;
    `SettingValueDialog` composes typed setting values, with either a closed set of choices or open
    suggestions shown as chips over a text field that accepts any value. Agent account and terminal components
    live in `Tereditor.Plugins.Agent.UI`, which depends on this kit.
  - `SvgAsset.Agent` names the agent a mark belongs to; while `Ui.ColoredAgentIcons` is on, `claude` takes `Ui.AgentColor` (orange `#D97757`), `acp` takes white on a dark theme (the text color on a light one, because white would vanish; the ACP site's own light treatment is not confirmed) and `pi` takes `Ui.AgentPalette` (its `currentColor` paths in order: salmon `#E39586`, yellow `#E9C069`, blue `#6198BB`, one set for every theme), `omp` is replaced by `Ui.AgentDrawing` (its gradient mark, one for every theme), and the mark reloads on `Ui.AgentIconsChanged` and theme changes. `acp-registry` marks a registry agent's own icon: its hard-coded fill, stroke and stop colors stay while Colored is on and become the text color while it is off (`currentColor` is always the text color). Codex and OpenAI ship no colored logo here and stay plain. The app applies the host's `agent-icons-colored` setting through `Ui.ApplyAgentIcons`.
  - `SvgAsset` can tint `currentColor` from a shared solid brush and reloads on theme changes while
    attached. Mounted icons with identical byte-array assets and tint share a parsed SVG; the last
    detach releases it. This avoids repeated parsing during tree scrolling without retaining a cache
    of offscreen SVGs. Different tints remain independent. Its original two-argument constructor
    remains available to compiled plugins.
  - Core glyphs use original Remix SVG paths as shared vector masks with a full 24×24 viewbox.
    `Ui.Icon` retains its Border and live Background tint, so geometry stays sharp at fractional sizes
    and display scales without caching raster or tint variants. The cache holds only bundled geometry,
    never mounted controls.
    Workbench tree expanders use the same original chevron mask, rotated when expanded, in their
    existing compact slot; stock Fluent's thin stretched chevrons do not substitute for the icon set.
  - `Assets/Icons` and `Assets/Fonts`, with their license files, as `avares://Tereditor.Plugins.UI.Kit/Assets/…`.
- Owns Markdown preview and source views, frontmatter presentation, links and the heading outline.
  Markdown panes below 640 logical pixels hide Split and fall back from Split to Preview, including restored views.
  The document view accepts a lazy source-control factory so its owner can supply an editable buffer;
  `RefreshPreviewAsync` debounces and parses edits off the dispatcher, rejecting stale results.
  `PreviewChanged` lets the owner reconnect selection observers after replacement.
  The app can enable preview frontmatter editing against its source buffer. Compiled property rows expose
  text/sequence/mapping conversion, key and value edits, list chips, mapping entries and add/remove.
  List chips and the Add field share a vertical center within each wrapped row.
  Supported edits canonicalize only the frontmatter; the body and its line endings remain intact.
  Enter/blur commit and Escape cancels. Status/type suggestions are optional vocabulary, and unsupported
  YAML or a rendered diff stays read-only. Preview refresh keeps folding and active property inputs.
  Rendered diff context and expanded unchanged runs omit the YAML source block already represented by
  Properties, keeping following prose source ranges intact.
  Split follows the source caret by default, keeping its rendered block visible with minimal scrolling.
  Nested blocks use the smallest visible source range; blank lines use the nearest block, folded details
  stay folded, and blocks taller than the viewport reveal their beginning. The toolbar’s Follow cursor
  toggle is available in Split with an editor and is retained in the document’s view state. Cursor moves
  and edited-preview replacement request following after layout; preview scrolling never moves the source
  caret. Disabling following preserves independent scrolling through edits and mode changes.
  Cursor tracking does not change the source ranges reported for selections in the preview.
- Owns, in `Tereditor.Plugins.UI.Kit.Editor`: `EditorFrame` (the Scintilla host with theme colors, fonts and
  line styles) and `EditorFonts`, the process-wide editor font family: empty or a family this device lacks (Skia's
  substitute face does not count) is the bundled JetBrains Mono; every live frame switches typeface when it changes, and
  `LineWidths.File`/`Code` scale symbol counts by the chosen font's column width.
- Owns, in `Tereditor.Plugins.UI.Kit.Visualization`: `MermaidRenderer` and `MermaidDialog` (inline and
  full-screen diagram rendering, pan and zoom). The full-screen viewer claims trackpad magnify gestures
  and clamps their scale through `ZoomGesture`.
  `MermanNative` binds Merman's C ABI 3: `merman_get_native_api` hands out a function table, and a pool of
  engines serves concurrent renders (an engine admits one operation at a time). Merman 0.11.0 renders on every
  platform; where its library cannot load, the unavailable view shows the source.
  `MermaidRenderer` removes the implicit "/" root row that Mermaid's tree view (and Merman, matching it)
  draws above the source's first node, shifting the drawing up a row and left a level. Merman 0.11 draws
  directory names without their trailing "/" and supports tree view annotations (`:::class`).
  It themes diagrams with Merman's `editor` theme preset (`Visualization/Merman/editor-theme.json`, the
  library's own export, which `--mermaid-render` compares): Options() sets the preset's tokens for the current
  appearance (canvas, surface, text, line, border, note, actor and critical colors) from the design tokens, and
  the preset's rules carry them into every diagram type; a translucent token is composited over the surface.
  Plain base-theme variables are not enough: Merman does not derive sequence, gantt and similar variables from
  them, and its tree view reads only its own variables. It also corrects Merman's output for Svg.Skia: label
  viewports (nested `<svg>` sized by Merman's text estimate) let text overflow instead of clipping its first and
  last letters; a treemap label's inline color wins over its class rule, as in browsers; on a dark theme the
  near-black ink Merman still writes as literals (gantt ticks, packet text, sequence markers, timeline and journey
  lines) becomes the theme text color, except in treemaps and kanban boards, whose dark labels sit on bright
  tiles on purpose. Timeline and journey titles (`font-size="4ex"`) and timeline event text (stacked `dy`)
  still draw wrongly in Svg.Skia, as with Merman 0.7. `--visualize-selection` holds text at 4.5:1 and connecting lines at 3:1 in dark and light themes
  in the Visualize card, Markdown preview and their full-screen viewers.
- Public API analyzers validate declarations against committed API baselines during compilation.
- Allowed deps: Avalonia and Avalonia.Themes.Fluent, SkiaSharp, Markdig, Svg.Controls.Skia.Avalonia, TextMateSharp
  and TextMateSharp.Grammars, the public API analyzers, and `Tereditor.Scintilla`. The Merman native library stays copied by the app's project (the Android project packages its
  source-built `.so` per ABI under the same name); the kit binds it by name.
- Forbidden: any `Tereditor.Host.*` project, `Tereditor.UI`, and the plugin API assemblies. A parameter or
  callback replaces every reach the moved code had: `MarkdownPreview` takes an image reader
  (`Func<string, CancellationToken, ValueTask<byte[]?>>`) instead of `IProjectServices`, and its line width and bound instead of `Preferences`; `LineWidths`
  takes the width and bound it converts; `DialogWindow` takes its owner window.

## Drawn tree

The Files tree is an internal virtualized row list. Hierarchy, expansion and
row actions stay in data; only rows near the viewport acquire controls. Row text, chevrons,
and selection use Avalonia's drawing surface, with plugin icons retained as
small child controls. Containers recycle without carrying the previous entry's menu or actions.
Each container retains its label across the presenter's template clearing during recycling.
Callers can supply an icon identity to reuse the child icon across equivalent entries; a different
identity or explicit plugin invalidation replaces it. Retention stays bounded by recycled containers,
not the number of entries visited.
The list preserves keyboard navigation and exposes tree/tree-item automation identities,
selection and expand/collapse providers. File operations remain callbacks
owned by the app.
A list that keeps a selection and is edited in place (this tree, the chat debug log) turns
auto-scroll to the selection off during the edit and back on after it: Avalonia since 12.2.0 otherwise
scrolls from inside the collection change and shows rows twice or out of place. `FilesE2E` and
the chat debug panel check cover it.

## Large Markdown documents

Markdown documents with more than 32 top-level blocks, or with any split block, keep block content
outside the mounted control tree and arrange only the viewport through a virtualizing panel.
Top-level tables with more than 50 body rows, lists with more than 100 items and code blocks with
more than 100 lines render as consecutive chunks of that size, so virtualization reaches inside a
single large block. Table chunks share fixed column widths estimated from cell text (100–360 px) and
the header row stays in the first chunk; list numbering continues across chunks; a code block keeps
one Copy, on its first chunk, that copies the whole block, and every chunk is as wide as the longest
line. Chunks of one table or code block share their horizontal offset; only the last shows the
horizontal scroll bar. Nested blocks never split. A table carries the same 12 px block margin as a paragraph on
its own outermost control, so it keeps the paragraph gap above and below and the paragraph column.

A preview constructed with `progressive: true` builds its top-level blocks in 8 ms dispatcher slices at
background priority instead of all at once: the first slice is built in the constructor and the rest are
appended below it, with the same margin collapsing, into the virtualizing panel. `RenderComplete` turns
true and `Rendered` fires after the last block; until then line offsets, anchors, selection and Find see
only the blocks built so far. Constructing every block of a book-sized document (thousands of
paragraphs) took 100–150 ms on the UI thread locally, which the default constructor still does.

Opening and width changes measure nothing offscreen. A layout pass visits only the blocks the viewport overlaps (found by binary search over the block
tops) and keeps each unrealized block's estimate until the width changes, so a scroll or page turn in a
6,000-block book costs the viewport, not the document. Unrealized blocks use estimates: a chunk's
row or line count times its line height, otherwise the block's text length at the current width,
or the height measured at the previous width. Realized blocks are measured and replace their
estimates, so scrolling may revise heights and the document extent. Realized blocks are scroll-anchor
candidates: a correction above the reader moves the extent, not the visible text. Completed images and
diagrams mark heights for remeasurement when next realized. Detached document text releases its
shaped-text layout cache. Code text collects its runs before attaching them, so building a chunk
stays linear in its length. Content remains available to whole-document selection, source-line
reporting and Find; each chunk reports its own source lines, and selected code chunks join with one
line break rather than a paragraph break. Anchors, search results and source-line reveals realize
their block or chunk before scrolling to text. Preview and rendered diffs share this path; an
expanded run of unchanged blocks joins the document as its own top-level blocks and chunks.
This reuses the existing rich-text drawing and interaction behavior rather than introducing a
second Markdown renderer. Content and media storage is not bounded by the viewport.

Selection gestures index document blocks once at the start. Pointer hit-testing visits mounted
text only; extending or shrinking a drag updates changed ranges, while selected text and source
lines read the tracked selection instead of rescanning the document. Offscreen blocks still
participate in Shift-click, Copy and Select All. Content added by diff expansion or revealed by
Find joins the selection index before interaction.

Document text retains shaped runs across selection changes when the selection keeps the normal
foreground. Inline/content and styling changes invalidate this cache; detaching releases it.
Themes that replace the selected foreground keep Avalonia's existing styled-selection layout.

## Reaches replaced by parameters, and Markdown details

- `MarkdownContext` carries what a rendered document reaches outside the kit for: the image reader, navigation, and the font size, reading
  measure and bound. The app builds it with `Rendering/MarkdownContexts.For(host, preferences, navigate)`.
- `CommandKeys` shares platform and keyboard-layout matching between app commands and dialogs.
- `RowActivation.OnActivate` activates a list or tree row on a mouse's press and on a finger's tap, since a
  finger's press also begins a scroll.
  Dialogs close on Escape or the platform close chord without referencing the app assembly.
- `IDialogOwner.Dim` is how `DialogWindow` dims the window that owns it, and `IDialogOwner.Present` hosts the card in that window's overlay for a dialog with `InWindow` set (see the Panels spec); `DialogWindow.Create(title, width)` is the
  standard card the app's `Dialogs` and `MermaidDialog` build on.
  Closing a dialog shown as a card releases the window behind it (it is never shown, but subscribes to app-wide
  input when built), so the dialog and its card can be collected; `Closed` is raised once (`--memory-leaks`).
- `MarkdownPreview.LineOffset`, `ScrollToLine` and `SourceAt` address the rendered document by one-based source
  line: the offset a top-level block (or chunk) starts at, optionally a share of its height into it and optionally
  mounting it first; and, for an offset, the covering mounted block's first line and share. Readers built on the
  preview (the EPUB Reader) jump by line and keep a location across re-layout with them.
- `MarkdownDocumentView.Preview` exposes the rendered document, and `MarkdownPreview.SelectionChanged` reports the
  selected text, which the app feeds into the plugin editor-event stream. Each rendered block remembers the source
  lines it came from, so `SelectedLines` names a selection in the file; `ContextActions` supplies extra items for the
  preview's context menu, shown beside Copy, and with none the text keeps its own menu.
- A right click (or the platform's context gesture) on a link opens the preview's menu with "Copy link" above Copy and
  any `ContextActions`; elsewhere the menu is as above. A web or other absolute address copies as written. A relative link
  copies the worktree-relative file the preview opens, with its anchor (for example, a link `../SPEC.md#intro` in a
  document at `docs/guide.md` copies `SPEC.md#intro`). An anchor alone copies the document's path and the anchor when
  `MarkdownContext.DocumentIsWorkspaceFile` is set (file previews, diffs, Blueprint), else the anchor as written (GitHub
  bodies, Visualize cards, chat requests, EPUB). The paragraph captures the press, so the link is found under the
  pointer. `--markdown-copy-link` (also in `--ui`) checks it.
- Inline links inherit rendered diff insertion/deletion colors and backgrounds;
  deleted links and links inside Markdown strikethrough carry the strike decoration.
  Paragraphs reserve the full height of wrapped link labels, including inline HTML links, so long
  URLs cannot overlap following unchanged, inserted or deleted prose. Labels stay readable, clickable
  and selectable at narrow widths and larger font sizes.
- Markdown images in SVG draw: the app's image reader answers an SVG as the inert drawing (`VectorPictures`, off the UI
  thread) rendered to PNG, since the host serves SVG as text. An image that cannot load (unreadable, malformed, unsupported
  scheme) is replaced by a visible `MarkdownImageError` line naming the source and the reason, never a blank gap. The
  drawing is light-themed; a stylesheet's dark media rule is not applied.
- `MarkdownContext.WebImagesOnClick` makes an image from the web wait: a button names its host, the tooltip its address, and
  only a click loads it. Blueprint sets it, since an agent writes the text.
- A document whose first block is a ```yaml fence with a top-level `surfaceId:` is a `BLUEPRINT.md`: that block shows as the closed line
  "Components and values (YAML)" and opens on a click. HTML comments never show, in any document.
- Paragraphs containing Markdown images or inline HTML images reserve the full image height,
  including inside table cells, rather than clipping pictures to a fixed text line height.
- A zoom gesture over a Markdown table scales that table alone (`ZoomableTable`, `MarkdownTableZoom.cs`): trackpad pinch,
  Control or Command with the wheel, and a two-finger pinch on touch (Android; the browser build gets the same
  recognizer from touch pointer events but is unchecked on a device). It uses the diagrams' `ZoomGesture` step and the
  25% to 600% limits, and scales layout through a `LayoutTransformControl`, so text stays vector, selection, find and
  links work, and zooming out fits a wide table to the pane. Zoomed in, the table scrolls inside its own block; the page
  never moves sideways and a plain wheel still scrolls the page. A small level chip (top right of a zoomed table) resets
  it to 100%. Scales are kept per table position in the document and adopted by the preview that replaces one after an
  edit or reload; a table inserted above shifts the positions. Chunks of a split table share one scale and virtualized
  chunks take it when realized. Shown wherever `MarkdownPreview` renders: Markdown file previews and split view,
  rendered diffs, Blueprint, Forge Markdown, Visualize cards, the EPUB viewer and chat request previews. Chat replies use
  the chat view's own renderer and do not zoom tables. HTML tables zoom unless they use percentage widths.
- Rendered Markdown diffs align pipe tables as complete blocks, then compare their rows and cell text.
  Insertion/deletion marks belong inside cells; pipes, alignment separators and container prefixes stay
  outside the marks so added and removed tables still render as tables. Changed headers and paired cells
  use word-level marks, while added/removed rows mark each cell. Tables whose column counts differ render
  as separate removed and added tables, preserving each layout. Unequal cell counts in paired body rows
  likewise retain both rows so removed cell text is never lost. Fenced table-like text stays code.
  This avoids wrapping structural Markdown in HTML tags, which makes the parser treat an added table
  as an ordinary paragraph of pipe-separated text.
- Rendered Markdown diffs treat each link, image, reference link, autolink and bare web address as one word, paired by
  what it points to. A link that keeps its address has its label compared word by word inside it, so removed words are
  struck in the removed color and added words take the added color within one working link, also inside emphasis. A
  link whose address changed is shown removed and added whole, so both labels show and each hover names its own address;
  links added or removed whole are marked whole. A linked image whose picture changed stays one link around the removed
  and the added picture; a changed alt text alone is not marked, as it is not drawn. A bare address in a changed region is
  written as an autolink, which the preview draws as a link (angle-bracket autolinks now render). Link reference
  definitions (a label, one destination and an optional title) draw nothing and are never marked, so a changed
  definition is not visible in the diff; footnotes and prose shaped like one are marked as usual. A changed `[[name]]`
  is marked as one word. This applies to the
  full and the focused rendered diff. `--markdown-link-diffs` checks each case under every theme.
- `LineWidths.File(width, bounded)` and `Markdown(width, bounded, fontSize)` take the values a preference holds.
- The kit's XAML uses `FindControl` rather than the Avalonia name generator, whose generated members would join
  the public listing.

## What moved, mapped from the fork

| fork `@thinkrail/plugin-ui` | tereditor |
| --- | --- |
| shadcn primitives: `button`, `dialog`, `dropdown-menu`, `context-menu`, `tooltip`/`IconTooltip` | `Ui.Button`/`Ui.IconButton` (tooltip and automation name from one string; an icon button's highlight is a `Ui.ChipRadius` rectangle inset `Ui.IconButtonInset` from its edges, see `Ui.AsIconButton`), `DialogWindow`, `Ui.Menu` items in Avalonia `ContextMenu`s |
| `popover`, `resizable`, `command`, `textarea` | absent: Avalonia's own `Popup`, `GridSplitter`, `TextBox`; the command palette is the app's `SearchDialog` |
| `toast` | absent: the app reports through the window's notification line (`IPluginUIContext.Notify`) |
| `cn`, `menu-styles`, `tokens.css` | the brush tokens on `Ui`; there are no class names to merge |
| `useThemeSwap` | `Ui.ThemeChanged` |
| `Outline`, `OutlineColumn`, `OutlineToggle`, `outlineTree` | `Markdown.Outline`, extracted from `MarkdownDocumentView` |
| `ToggleSegment` | `Ui.Segment`, extracted from `DiffView`'s private segment factory; `MarkdownDocumentView`'s Preview \| Source \| Split uses the same selected-state rule |
| `path-text` | `PathText`: a path (or a command that starts with one) printed as plain text on one line, cut in the middle to the width it is given: the start and the file name stay, whole middle segments become one `…` (`/Users/…/1.5.2/agy_acp_server.par`), and a file name that alone is too wide is cut in its own middle. An optional `Prefix` (`Runs: `) is never cut. It fits in measure and again in arrange, so a stretching parent is honored. The full text is the tooltip and the context menu's "Copy path" copies the path. Used for every long path shown as plain text: the ACP agent's Runs, Folder and Location lines, the Pi agent folder, Context rows without an open action, `ScopedSetting.SourcePath` (so every agent's Context list), the existing-worktree list and a chat permission's diff path. Not used for editable path boxes, code blocks, `PathLine` (its own control for a directory, which trims by segments) or tooltips. `--shared-controls` lays it out at 600 down to 70 px and asserts one line, the kept start and file name, and the tooltip |
| `path-line` | `PathLine`: the muted folder icon and the code-font directory, trimmed to the line's width by whole middle segments (Avalonia's path-segment ellipsis), with the full path as tooltip, shared by the Claude Code and Code Intelligence panes; `PathLine.Label` (also `TerminalFacts.CwdLabel`) shortens a path by characters for one-line facts. Both, and the tooltips of the path chips (the terminal's and the chat's folder chip, a branch's worktree), show the home folder as `~` through the one `ScopedSetting.AbbreviateHomePath` (only the connected host's own home, `HostState.HomeDirectory`, which the app keeps in `ScopedSetting.HostHome`, and only as a whole-segment prefix; another user's home, `<home>2` and paths outside stay in full, and with no home known, e.g. from an older host, nothing is abbreviated); display only, stored values, copies and agent-facing text keep the absolute path. A Windows path (drive letter or backslash) is left as it is: `ScopedSetting.AbbreviateWindowsHome` is the one switch that would make it `~\Projects\x` |
| `chips` (`CHIP*`) | `Chips` (terminal accessory chips: label, tooltip, button, `ChipGap`), `TerminalChips` (a chip's stable id and the kinds a row declares, read by the strip's gear menu), `Ui.Chip`, the chip border `MarkdownProperties` and `DiffView`'s path chip share |
| `SvgAsset` | `SvgAsset`, a control drawing SVG bytes through Svg.Skia, used for `asset:` icons |
| `./markdown`: `Markdown`, `FrontmatterProperties`, frontmatter parsing, alerts, heading ids | `Markdown.MarkdownPreview`, `MarkdownDocumentView`, `MarkdownProperties`, `Frontmatter`, `MarkdownLink` |
| `./markdown`: `CodeBlock`, `highlightCode`, Shiki theme | absent as separate pieces: code blocks are part of `MarkdownPreview`'s minimal tinting |
| `./editor`: `MonacoEditor`, `monacoSetup`, `editorFont`, `editorWrapping` | `Editor.EditorFrame` over `Tereditor.Scintilla`; `CodeDocumentView`, which binds host saving, stays in the app |
| `./editor`: review gutter and widgets | absent: tereditor has no review commenting |
| `./visualization`: `MermaidView`, `PanZoomView`, `renderMermaid`, `zoomGesture` | `Visualization.MermaidRenderer`, `MermaidDialog` |
| `./visualization`: `VisualizationCard`, `DiagramCard`, `ComparisonCard` | `Visualization.VisualizationCard` with `DiagramView` and `ComparisonView` ([Agent visualizations](#agent-visualizations)) |
| `ToolFileLink` | absent: a chat tool card's file link |
| `ScopedSetting`, `SettingWords`, `SettingValueDialog`, `SettingsToolbar` | shared configuration rows that read as words, not `key = value`: `SettingRow` takes a `SettingEntry` (exact key as tag, tooltip and Copy key; a hand-written title, or none and the key is the heading in the code font; the value control; `ValueBelow` for a list or map; `ShowKey` only for a written title that should still show its key) and draws the title linked to its reference entry, the value, summary and default, then the footer (Remove and the scope chip keep the right edge, the path trims and is a link only when something opens it; no footer without a file, scope or action); `SettingGroup` draws a family of keys once (title, summary, the file and scope most lines share) with one compact line per key (label, muted field, value, actions; its own summary, file and scope only where they differ); every row and line has a right-click menu to copy the exact key or value and open the file at the key; an overridden key gets a small info mark after its value. `ValueView` and `Pairs` show a value with no JSON punctuation (a list one item per line, a map as name and value pairs); `SettingWords` has no key-to-title conversion (titles are written by hand per pane, never generated from keys); it gives closed-set values as words, numbers with separators, plain one-line values and the filter match (`Matches`, which takes the exact key with the words). The typed value composer shows booleans as On and Off; `ScopedSetting.SettingsToolbar` filters by name, key or value |

Stays in the app: the theme catalog and resolution (`Rendering/Themes.cs`, `Themes.SPEC.md`, `Assets/Themes`),
`DiffView`, `MarkdownDiff`, `RenderedDiffs.cs`, `CodeDocumentView`, `Panels/Dialogs.cs` (built on
`DialogWindow`), and the color and spacing documents `Rendering/COLOR.md` and `Rendering/SPACING.md`, which
document the token contract below.

## The token contract

Nothing in this assembly declares a color. Every visual property is one of `Ui`'s brushes, a font from `Ui`,
or a spacing value from `Rendering/SPACING.md`. The brushes are mutable `SolidColorBrush` instances shared by
every control, and `Ui.Apply(ThemeManifest)` rewrites all of them and then raises `ThemeChanged`, so no consumer
observes half a palette. That makes the brush names, and the manifest color keys `Apply` reads (`accent`,
`accentHover`, `accentSolid`, `onAccent`, `content`, `sidebar`, `header`, `elevated`, `hover`, `borderStrong`,
`text`, `muted`, `hint`, `selection`, `selectionForeground`, `editorSelection`, `editorSelectionForeground`,
`info`, `success`, `danger`, `warning`), a contract this kit depends on, wherever it is mounted.

- Surfaces that bake color (Mermaid SVG, the Scintilla editor) read `Ui.Theme` when they render and render again
  on `ThemeChanged`, subscribing on attach and unsubscribing on detach.
- The app applies a theme before anything reads the kit: the catalog's default from `App.Initialize`, then the
  host's settings. The kit has no default of its own, because it cannot see the catalog.
- A plugin that paints a literal color stops following theme changes, and nothing reports it.

## Get right

- `Ui.Icon` caches original SVG geometry per standard icon name and draws it as an opacity mask over a brush, so a glyph sizes with its
  box and colors with a brush exactly like text; the icon set includes `puzzle`, the plugin fallback glyph.
- Moving a type keeps its behavior: the Markdown, editor and diagram rules in `Rendering/SPEC.md` apply
  unchanged, and that spec points here for where the code lives.
- The kit's checks are the app's existing Markdown, editor, diagram and theme checks, which keep passing
  against the moved controls.

## Agent visualizations

`VisualizationCard` renders raw JSON diagram, SVG or comparison arguments, with tolerant comparison reads. Hand-written SVG goes through `SvgSanitizer` (refusals and theme placeholders: the Visualize spec) into `MermaidView.FromSvg`. `WhenDrawn` says when every diagram in a card shows, and `Keep` carries zoom, pan, scroll position, keyboard focus and marked comparison text from a card to the one that replaces it (used by the Visualize pane).
Its frames, options, bullet rows, loading/error states and pan/zoom chrome are compiled XAML. Interactive
diagrams fill a companion; inline diagrams are capped and offer a fullscreen button. The kit owns no
terminal or plugin state. A consumer supplies a render-verdict callback. Comparisons settle immediately;
Mermaid renders through Merman off the UI thread and reports its native parser error. Merman draws HTML labels as
text in a group that carries the node's classes, so a `classDef` or `style` rule that sets `fill`, `stroke` and
`stroke-width` would also hit the label. `MermaidRenderer` pins each such label text to no stroke and to the fill
Merman gave it (the node's `color`): strokes belong to shapes only, as in Mermaid. Checked by `--mermaid-stroke`. Theme rerenders
retain the mounted navigation control and its zoom/scroll. The pan/zoom surface clips oversized diagrams
to its bounds, including when resized or panned beside other content. Toolbar and wheel use `ZoomGesture`, shared
with PDF Preview, with 25–600% bounds. Native trackpad magnify and further lifecycle/appearance cases
remain verification gates in the Visualize plugin spec.
The pan/zoom surface reads the drawn text runs (with per-character boxes) from the parsed SVG's drawing commands
once per render, off the UI thread, so diagram labels select like document text: a press on a label selects
(drag, Shift-click, double-click for the label), a press elsewhere pans and a plain click clears; Cmd/Ctrl+A and
Cmd/Ctrl+C select and copy in reading order (a tree view as an indented outline), and the context menu adds
Copy All Text and Copy Mermaid Source. The highlight is drawn over the picture in the theme selection color and
follows zoom. Comparison card text is selectable text.

The agents' account presentation is not in the kit: it lives in
[`Tereditor.Plugins.Agent.UI`](../Tereditor.Plugins.Agent.UI/SPEC.md).

## Syntax highlighting

Editor horizontal scrolling is clamped to the rendered text extent. Soft wrap resets
the horizontal offset and rejects horizontal wheel/API scrolling. Edits reset tracked
widths and a wider viewport clamps an obsolete offset, keeping vertical trackpad motion.

File editors and Markdown Source use TextMateSharp with the bundled language grammars,
plus pinned MIT Kotlin, Scala, TOML and Fish grammars. Common ignore files use the bundled Git ignore
grammar; filename detection includes Dockerfile variants, Makefiles, Git configuration
dotfiles, Gradle/Kotlin scripts, properties, shell scripts and shell startup dotfiles.

Syntax auto-detection (`Editor/SyntaxDetection.cs`, `TextMateHighlighter.Detect`) picks a grammar in this order: the
user's choice for the file (`EditorFrame.LanguageOverride`; `plain` forces plain text; a choice whose grammar is gone falls
back to detection), custom grammars from Settings › Highlighting, the bundled names and extensions, the extra table
(`.canvas`, `.geojson`, `.webmanifest`, `.ipynb` as JSON; `.jsonc`, `.json5`, `bun.lock` as JSON with Comments; `.base`
as YAML; `.mdx`; `.env*`; `.editorconfig`; `Containerfile`; `Cargo.lock`, `poetry.lock`, `uv.lock` as TOML), then a look at the start of
the text for files with no known name. The sniff reads at most the first 8 KiB, runs in the background pass (never on the UI
thread) and only for full-file editors (`EditorFrame.Highlight` without diff rows); diffs and snippets use names only. It
reads a shebang line, JSON (strict, or with comments and trailing commas; a prefix cut at 8 KiB counts), an XML or HTML
prolog or root tag, YAML (`---`, `%YAML`, or lines that are all `key:` or `- item`), Markdown (a first heading with no code-like
lines after it, also after front matter) and INI sections. A sniffed grammar stays until the path changes, so typing
never flips it. `SyntaxDetection.DisplayName` names a scope for the editor's syntax strip. `EditorFrame.DetectedLanguage` and
`LanguageDetected` report the scope each pass used; checks in `SyntaxHighlightChecks.Detection` cover every rule and that each
scope the table returns has a grammar.
`.slnx` solution files select the XML grammar.
`.kotlin_builtins` files, the Kotlin standard library stubs a Kotlin-aware server opens, select the Kotlin grammar and icon.
Git attributes have a dedicated grammar for paths, macros, attribute flags and assigned values.
Standalone patches use the bundled diff grammar with distinct inserted/deleted colors. Unknown files
stay plain. The tokenizer consumes source and returns UTF-8 style indices independently
of the editor; Scintilla applies the ranges without changing text, selections or undo.
Scope categories map to the applied manifest's syntax palette. Property and key scopes
(`support.type.property-name*`, `variable.other.property*`) take the property color, ahead of the
generic `support.type` type color, so TOML, JSON and CSS keys and TOML table names are not colored
as types. `--syntax` tokenizes a mise.toml-like sample (quoted table segment, inline table, string
arrays, literal and multi-line strings, escapes, numbers, booleans, dates, comments, array tables)
and asserts the role of each token and that keys, strings and comments differ in the dark and light themes.

Grammar loading and tokenization run off the dispatcher. Each document caches line
text and incoming/outgoing tokenizer state, so unchanged lines with unchanged incoming
state reuse their tokens; lines shifted by an inserted or deleted line are matched at their
shifted index, so an edit retokenizes from the edited line until the state converges (`--syntax`
reports lines tokenized per keystroke on 5000 lines: one for a character, two for a newline).
Lines tokenize without a time limit, because a line stopped early would hand its mid-line state, such as
still inside a string, to every later line and make styles depend on machine load. A line over
10 000 characters stays plain and passes the tokenizer state through unchanged, so the lines after it keep their colors. `--syntax` checks the repository's `mise.toml` opened line by line and
after edits against fresh passes, with digits inside basic strings staying strings.
Edits coalesce for 60 ms, superseded requests cancel, and
results apply only to the still-attached document version, in one styling pass without clearing.
Colors never blink off while typing: typed bytes take the neighboring token's style
(the previous byte's, or the next byte's at a line start) until the pass lands, stale results are
dropped without restyling or hiding the editor, and `--syntax` types into a string and a comment
with a frame between keystrokes, faster than the debounce, requiring every byte outside the typed
range to keep its style in every frame and the settled styles to equal a fresh tokenization. Detaching cancels work
and discards cached style bytes; reattaching highlights the current buffer, including
edits made while detached, before any cached syntax styles can be recolored.
Theme changes recolor existing tokens.
Highlighting is bounded to 1 Mi characters per document and 10 000 UTF-16 units per
line. Larger inputs remain readable with plain text and existing diff line styles.
A pass has a time budget of 250 ms, checked between lines, until the document has had one whole pass; after that a pass runs to the end,
so an edit that changes the tokenizer state never blanks colors the file already has. A pass that runs out shows the colors it has and the next
pass resumes after the lines it cached, so a large file takes its colors in steps and never holds the window; passes cut
by the budget color exactly as one whole pass does (`--large-file-open`). A text of up to 100 000 bytes stays hidden until
its first colors land, to avoid a flash of plain text; a larger one shows at once and `HighlightingReady` completes at once.
The editor reads the size from `ScintillaEditor.ByteLength`, so a file that is too large is not copied to find out. TextMateSharp does not support cross-grammar
injections; embedded-language coverage follows the grammar's ordinary includes.

Inline and split diffs project displayed source rows into independent old/new streams.
Diff prefixes, metadata and filler rows are not source. Hunk headers and omitted
context reset tokenizer state, so highlighting at a hunk boundary can be approximate
when the omitted source opened a multiline construct. Syntax colors compose with
added/deleted whole-line background bands; metadata keeps its existing foreground.
Acceptance covers all RedMonk January 2025 top-20 languages, development-file
selection, multiline edits, Unicode/line endings, stale replies, attachment, theme
changes and both diff presentations with preserved background bands.

Custom JSON TextMate grammars override bundled filename selection. Comma-separated
filename globs match case-insensitively without directory components; up to 32 patterns
of 200 characters and 512 Ki characters of grammar are accepted per entry. Replacing
the same scope invalidates cached grammar/state; removal restores bundled detection.
The app applies validated host snapshots off the dispatcher and refreshes attached
editors after applying a new catalog. Settings owns import/removal and agent launch UI.

TextMateSharp's extension helper returns a package's first grammar; detection instead
resolves the matched language ID to its grammar, keeping C++ distinct from C and
TSX distinct from TypeScript. The bundled Swift grammar uses nested repositories,
but TextMateSharp's repository merge drops the parent scope. Before loading Swift,
the adapter flattens scoped repositories into uniquely named rules and rewrites local
includes, preserving lexical references and ordinary self-includes. This compatibility
transform is restricted to Swift and exercised by real keyword/comment/string samples.

Merman can be supplied through `MermaidRenderer.PlatformRender`, retaining the same source/options/SVG
contract for a browser WASM instance. Native desktop rendering remains the default.
Markdown preview, rendered Markdown diffs and visualization views all use this asynchronous platform
contract; no Markdown path bypasses it for a native-only call. SVG parsing remains off the dispatcher,
and canceled or superseded renders do not replace the current view.

Markdown diff merging can report the original and modified source-block ranges for every emitted merged line, without changing merged output. Unchanged and paired blocks retain both sides; deletion-only and insertion-only blocks retain their own side. Table ranges cover the source table block. Consumers use these ranges for read-only IDE selection context.

Rendered Markdown diff merging aligns Mermaid fences as complete blocks. Unchanged diagrams appear once; changed diagrams retain separate Before/After sources, while added/removed diagrams retain the available side. Labels and fences preserve their own source-side ranges for IDE context. Native diagram rendering and error fallback are shared with normal Markdown preview.

`FileDrop` provides attached acceptance and attachment callbacks on an agent accessory control.
It owns no host or plugin state; the workbench passes resolved paths and the plugin formats the prompt.
The drawn tree supports a threshold drag callback separately from row activation and a highlighted drop target.

Markdown code blocks place Copy beside the source without a separate header row.
The source scrolls horizontally in its own column so long lines never overlap Copy.

## Recorded large-document measurement limits

Large-document work is measured with `--rendering-bench` in a headless Skia window (open time, scroll steps, allocation). The results
are directional for one fixture on one machine: not whole-app memory, browser speed or native presentation latency. Construction and
parsing stay proportional to document size; virtualization moves work from construction to scrolling.

## Semantic editor colors

`EditorFrame.ApplySemanticTokensAsync` converts zero-based UTF-16 `SemanticToken` spans to UTF-8
style bytes off the dispatcher. Semantic colors use the theme palette; syntax and theme refreshes
preserve semantic precedence. Edits, detach and disposal invalidate old tokens. The kit knows no
host or language-server protocol.

When supported semantic tokens arrive, semantic roles override TextMate colors only on their
reported spans. Uncovered spans retain syntax colors, including keywords, comments and literals;
sparse server responses must not erase lexical highlighting. Empty/unsupported tokens, edits and stopped
servers retain or restore TextMate fallback. Subsequent syntax refreshes cannot overwrite semantics.
Edits keep semantic roles on bytes outside the edited span (common prefix and suffix) until fresh tokens
arrive, and semantic results wait for the current syntax pass rather than painting over unstyled syntax.

Token types map to palette roles: namespace, class, struct, interface, enum, typeParameter, delegate and
record to `type`; parameter and variable to `variable`; property, field and event to `property`;
function and method to `function`. Every bundled theme gives `type` a color different from `variable`,
`property` and `function` (guarded in the language checks), so a type name never reads like a parameter,
local or member; the TextMate fallback uses the same roles.


Initial syntax highlighting exposes a completion signal and keeps the editor body hidden until
its first pass finishes or reports a failure. Attached editors reuse completed syntax styles
for unchanged text; identical semantic responses do not restyle the document. Cached syntax
and semantic bytes survive temporary detachment, while in-flight results remain version-gated.
Tree row icon layout measures the supplied control's width so adjacent provider marks do not
overlap labels; standard icons retain their original spacing.

EditorFrame.DeferSyntaxColors holds lexical style application while a semantic pass is pending; it retains native style bytes until a replacement is ready. SemanticToken.Italic selects a matching italic palette without changing the semantic color role. Diff line palettes retain their existing bounds.

Static-member italic styling follows the FONT_TYPE=2 defaults in IntelliJ Community's
[default color schemes](https://github.com/JetBrains/intellij-community/blob/master/platform/platform-resources/src/DefaultColorSchemesManager.xml).

Settings pages show a boolean as a `CheckBox` holding a label and a muted description, never a bordered toggle row. A control that only opens a web page is a link, never a bordered button: `Ui.WebLink` gives the `Button.link` style (accent text, no border, a hand cursor, ↗ after the label), and it stays focusable, so Tab reaches it and Enter or Space opens it. Anything that acts in the app stays a button. `Button.link` has no left or right padding, and an expander header has none either, so the text or arrow of a collapsible section header or link starts at the same left edge as the content under it and as sibling headers.

### Large files

`--large-file-open` opens generated HTML of 1.6 M characters (normal lines, 20 000-character lines and one minified
line, wrapped and not) and of 20 M characters in a 1000×700 headless window. Each must show its text, take a key at the
start and in the middle, and scroll, each under a 5 s ceiling that a loaded runner meets with a wide margin (this
machine takes 50 to 800 ms to open; a key takes about 230 ms at every size, a 2 000-character file too, so that cost is not the file). The
check also counts work, which does not stretch with load: a file with long lines shapes less than 256 KiB of text, so it fails when a
line is shaped whole. The colorer's line limit and pass budget are checked without a window. The old code took 20 s to open
300 K characters of 20 000-character lines with the default wrap, and did not finish 1.6 M. `--large-file-open-report [sizes]` prints the phases.
