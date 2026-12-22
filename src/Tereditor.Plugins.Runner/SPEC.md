---
id: module-plugin-runner
type: module-design
status: active
title: Plugin runner — the JIT process an external plugin runs in
parent: module-plugin-security
references: [module-plugin-isolation, module-plugin-isolation-ui, module-plugin-isolation-generator]
tags: [plugins, security]
---

# Plugin runner

## Responsibility

The `Tereditor.PluginRunner` executable. The host starts it with its channel (descriptor 3, or `--channel <handle>`
on Windows) and it exits when the channel ends. It marks the channel close-on-exec (or not inheritable) first, so
nothing it starts holds it.

- `plugin`: one external plugin's process. `Init` names the plugin's directory, its UI and host assemblies (either
  may be absent, and both may be one assembly), its assets and its state directories; one `PluginLoadContext` loads
  both halves, sharing every assembly the runner ships (its trusted platform list) and taking the rest from the
  plugin's directory only (from a copy of it, without its assets, in the plugin's temporary directory, which the host
  empties before each start: `PluginLoadContext.ShadowCopy`), and the runner answers `Ready`, or `Ready` with the reason it could not. The host half
  (`HostHalf`) runs on the thread pool through the generated `IsolatedPluginHostContext`: it implements the plugin's
  own slice itself (`IPluginHostContextLocal`: id, log, directories, state files, settings and their observers,
  methods, channels and tools), keeps the typed handlers, makes each tool's schema from its parameters' type, and
  answers `RunnerPlugin`'s host members; a publish goes to the host and to the UI half's subscriptions in the process.
  Stored settings the plugin's type cannot read (a field renamed or retyped) read as its defaults, with a warning in the
  log, since the host stores an external plugin's settings unchecked. Each client context the host lends gets its own activation through the generated proxy: one-ways
  `Activate` makes on it are kept and answered in the activation's reply, settings arrive as mirrors and reach
  `OnSettings` observers, `ReadAssetAsync` reads inside the assets directory, and the log goes to standard error.
  The plugin's code runs on the Avalonia UI thread of `RunnerPlatform`: tereditor's remote platform backend
  (`RemotePlatform`) with Skia's CPU raster, set up on the main thread, with Fluent, the kit's styles and the theme a client pushed. A factory runs
  only when the host opens a surface for it (`surface.open`); `SurfaceRenderer` shows its control in its own
  top-level, renders it right after input, an ack or a resize and on a timer otherwise (16 ms while busy, 200 ms idle),
  one pass at a time, while the client has taken the last frame, diffs 64-pixel tiles (into a shared frame buffer
  slot, with the changed tiles as damage, when the host lent one for the top-level's size; it asks once per size and
  sends tiles while it waits or after a refusal), sends
  scrolling as moves (a `ScrollViewer.ScrollChanged` class handler) and applies the client's input, focus and size.
  A pass that cannot send its frame closes its surface; a job of the plugin that throws while a pass runs it crashes
  the process, as it does at any other time.
  `RemoteDragSource` (the backend's drag source) sends a drag the plugin starts to the client of its surface.
  A keyframe request (`surface.keyframe`, from a client that reconnected) stops waiting for the frame in flight and
  sends the next frame whole, from transparent, marked as a keyframe; the surface's popups do the same.
  Popups are top-levels of their own, at the surface's scale. Each tick
  `SurfaceRenderer` walks the surface's open popups (a submenu's under its menu's), numbers each new one from 1 and
  sends `surface.popup` with its place from the surface's corner and its size, again when either changes, and its
  closing after its last frame; each popup has its own frames, the first a keyframe, and its own input. A popup that
  asked for its surface's overlay stays inside the surface. `surface.dismiss` (the client hid every popup) closes them
  all, the newest first, a tooltip through its control so hovering opens it again; Escape while a popup that takes
  input is open closes the newest such popup and goes no further. A tooltip is sent as a popup that takes no input.
  A window the plugin opens (the kit's `DialogWindow` or any `Window`) is a dialog of the surface its owner belongs
  to, else of the surface that last had input; with neither it closes again. It is numbered with the popups and
  sent as one marked as a dialog, with its title as plain text of at most 128 characters; it takes keys and text when
  the client sends them to its number, and a close request closes it as the plugin's own close would (its `Closing`
  handlers may keep it open). While a modal dialog is open, the other surfaces, popups and dialogs of the same client
  context take no input, so only the plugin's own views wait for it. Each tick also sends `surface.cursor` when the
  cursor over a top-level changed and `surface.ime` when a text field that composes gained or lost focus there or its
  caret moved; composition the client sends (`Preedit`) goes to that field's `TextInputMethodClient`, and committed
  text ends the composition first. Each tick also reads the automation peers of each top-level, numbers them for as
  long as they are in the tree and sends `surface.automation` as a change against what the client holds (whole at
  first), at most every 100 ms and within the protocol's caps; the accessibility actions the client sends (invoke,
  focus, set value, expand, collapse, toggle) run on the peer of a node the client was told of, and only while it is
  enabled and offers the action. With diagnostics on, a capture carries the tree as the runner reads it.
  `RemotePlatform` is the backend: an `IWindowingPlatform` whose every window and popup is a `RemoteTopLevel`
  (`IWindowImpl`, `IPopupImpl` and a framebuffer surface Skia draws a whole frame into, in memory), a render timer on
  the UI thread that the renderer ticks before it reads a frame, a cursor factory of standard shapes, and a mouse per
  top-level. Each top-level answers an `ITextInputMethodImpl`, which learns the focused text field and its caret.
  Keyboard focus is per client context. Avalonia looks its one keyboard device up at each use, and the backend answers
  with the device of the context it serves: `RemotePlatform.Enter` wraps a context's activation, settings mirrors,
  factories, surface messages, render ticks and disposal, and posted and awaited work keeps it. Plugin code that runs
  for no client (a timer of its own, a callback) gets the device of the client that last gave input. So one client's
  clicks, typing and new views never move another's focus or cancel a button it holds. A surface also opens without
  taking focus: its client's input and focus messages give it.
  Each input event runs the dispatcher's pending jobs and renders before and after it, as Avalonia's
  headless platform did, so what one event changed is drawn before the next.
  Client messages run through one queue in arrival order, because applying input runs the dispatcher's pending
  jobs. With `TEREDITOR_RUNNER_DIAGNOSTICS=1`, which only the checks set, `surface.capture` answers a fresh render
  and named controls' bounds. That call does not wait for the one-way queue: a capture right after a resize can
  render the old size, so the checks accept a capture only at the size the client last sent.

The probe modes load no plugin:

- `probe echo`: the handshake, then the `RunnerProbe` members, including ones that break the protocol on purpose
  so the checks can see the host refuse them.
- `probe avalonia-private`: registers a stub `IWindowingPlatform` through `AvaloniaLocator` and prints whether it
  resolves.
- `probe ui-context`: a UI-only plugin through the generated `IPluginUIContext` proxy, on a context handle the host
  lends: registrations, a notification, a preference, settings, a mirrored read and pending members. Its factories
  make no control, since the probe has no Avalonia platform; the surface they answer names their arguments.

The isolation generator (`TereditorIsolation` = `runner`) writes both contexts' member tables, proxies and callback
invokers into the runner, and `Hello` carries the tables' hashes (`RunnerTables.Hash`: the host context's, a dot, the
UI context's). `PeerRuntime` connects the proxies to the channel and keeps the mirrored values. `plugin` mode
implements `IPluginUIContextLocal` (id, logger, settings observers, assets, and `RequestAsync` and `Subscribe`, which
reach the host half in the same process as the context's client, a state channel's snapshot first and pushes on the
UI thread; `OnReconnect` never fires, since the process never reconnects) except `WatchHost`, which throws until the
host projection is mirrored. A plugin with no UI half answers a UI activation with no registrations. `RemoteClipboard`
is the process's clipboard, text only: a copy goes to the client whose surface last had input, a paste reads the text
that client pushed with its paste shortcut. Drag input from a client is raised as Avalonia drag events
(`RemoteTopLevel.Drag`) carrying text.

## Boundary

- Not NativeAOT-analyzed (`Directory.Build.props` also leaves out the Android and Browser heads, the analyzers and the
  isolation generator): it is the JIT process, and plugin loading (`AssemblyLoadContext`) lives here and nowhere else.
- The only project that compiles against Avalonia's private and unstable API (`AvaloniaAccessUnstablePrivateApis`,
  AVA3001 suppressed), for the remote platform backend (Plugin API spec, UI halves).
- References `Tereditor.Plugins.Isolation`, `Tereditor.Plugins.Isolation.UI`, Avalonia, and the kit and the chat
  contract (`Tereditor.Plugins.Chat`, `Tereditor.Plugins.Chat.UI`), which it shares with the plugins it loads. The
  checks copy its framework-dependent build into `plugin-runner/` of their own build output; packages do not ship it
  yet. `Avalonia.Skia` and `Avalonia.HarfBuzz` draw plugin views on the remote backend; the runner does not reference
  `Avalonia.Headless`.
