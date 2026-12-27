---
id: module-android
type: module-design
status: active
title: Android — the workbench as a client of a remote host
parent: group-clients
---

# Android — the workbench as a client of a remote host

## Responsibility

The Android application: the workbench of `Tereditor.UI` compiled for Android and composed as a client of a
host that runs elsewhere. It owns the application and activity entry points, the windowing layer Avalonia's
Android backend lacks, the connect screen, the remembered host endpoint and the packaging of the native
terminal, editor, PDF and embedded Tailscale libraries. It adds no workbench behavior of its own; the one screen it contributes
is the connect screen, and the one page it replaces is Settings › Host.

## Boundary

- Owns: `MainApplication` (starts Avalonia and installs the windowing platform before any activity exists),
  `MainActivity` (the single activity), `ClientSession` (connect screen or workbench, never both),
  `ConnectWindow`, `HostEndpoint` (`host.json`, written from source-generated metadata like the embedded node's
  status it reads), the Android half of `SettingsView` (`HostSettings.cs`),
  `Windowing/` and the project's native-library build hook.
- Forbidden: an embedded host, a local PTY, a terminal relay child or a served endpoint; a second copy of
  workbench sources; behavior that only Android has outside this folder, other than a platform test in the
  shared code that owns it (`TerminalBackends`, `ScintillaEditor.IsSupported`, the Ghostty Skia control's
  touch and soft-keyboard input).

## Composition

`Tereditor.Android.csproj` targets `net11.0-android` (CoreCLR, API 37 SDK, no ReadyToRun since the app is not
trimmed), package id `dev.thinkrail.tereditor`, minimum Android 7.0
(API 24), ABIs `android-arm64` and `android-x64`. It is not in `Tereditor.slnx`, so desktop builds and CI need
no Android workload.

It compiles the sources, XAML and assets of `src/Tereditor.UI` by link, under the same assembly name and root
namespace (`Tereditor.UI`), instead of referencing that project: `Tereditor.UI.csproj` references
`Tereditor.Host.Remote` and the ASP.NET Core shared framework for its host-serving half, and neither exists
for Android. Four sources are excluded: `Program.cs`, `Terminal/LoopbackTerminals.cs`,
`Panels/HostSettings.cs` and the desktop Tailscale picker window (`TailscaleDesktopWindow.axaml` and its code). The remaining host-serving members are compiled out with `#if !ANDROID`: the desktop
composition in `App.OnFrameworkInitializationCompleted`, `Workbench.Listener` and the two listener
subscriptions in `SettingsView`. `HostSettings.cs` in this folder supplies the `ServingSettings` partial the
excluded file otherwise provides.

Consequences the shared sources must keep honoring:

- Every file under `src/Tereditor.UI` is an Android source unless the project excludes it. Code that needs
  `Tereditor.Host.Remote`, ASP.NET Core or a desktop lifetime goes under `#if !ANDROID` or into an excluded
  file; anything else must compile for both targets.
- The project still references `Tereditor.Host.Core`, `Tereditor.Host.Client`, the plugin API's UI entry, the
  kit, Scintilla, Ghostty.Avalonia and every builtin plugin's UI half, as the desktop app does. Core, the
  relay and the Metal terminal paths are therefore in the package, and never reached. `CA1416` is suppressed
  for that reason.
- Android's implicit usings `Android.App`, `Android.Widget` and `Android.OS.Bundle` are removed because they
  collide with Avalonia's control names throughout the shared sources.
- The managed HTTP handler is used for WebSocket connections (`UseNativeHttpHandler=false`).
- The package is untrimmed and runs on the JIT. `Directory.Build.props` builds the solution untrimmed, and
  Android compiles ahead of time only what it trims, so `RunAOTCompilation` is off. Marshal methods are
  disabled; Java peers register at run time.

`MainApplication.OnCreate` configures `App` with `UseAndroid()`, installs the windowing platform after
platform services are set up and calls `SetupWithoutStarting()`. `MainActivity` attaches itself to the
windowing platform, routes the system Back gesture to it and starts a `ClientSession` on the app's private
files directory. The activity is single-task, resizes for the soft keyboard and handles every configuration
change itself, so a rotation or a keyboard resizes the workbench instead of recreating it. It is also a share target (`SEND`/`SEND_MULTIPLE`, any type):
a shared item's streams are read off the UI thread (64 MB total) and queued for a running Claude Code or Codex terminal, see
[Terminal/SPEC.md](../Tereditor.UI/Terminal/SPEC.md#dropped-attachments); the queue survives the connect
screen, so an item shared before connecting is attached once an agent terminal is ready. An agent terminal's
Attach button offers uploading a phone file, browsing the host for a file or picking a workspace file (same section). Destroying the
activity disposes the session and closes every window.

## Windowing

Avalonia's Android backend has a single embedded view and no `Window`. The workbench, its dialogs and Settings
are `Window`s on every platform, so `Windowing/` registers an `IWindowingPlatform` (`AndroidWindows`) whose
windows (`AndroidWindow`, an `IWindowImpl`) each own an `AvaloniaView` and take over its surface, input and
text input.

Contract:

- A window needs a running activity; creating one without it throws. Windows cannot outlive the activity.
- The window shown without an owner while no other window fills the activity becomes the root. Its view
  replaces the activity's content inside a frame padded by the status bar, navigation bar, display cutout and
  soft keyboard, and the frame is painted in the window's background color so the bars sit over it.
  Avalonia's automatic safe-area padding is turned off for its content, since the frame already applies it.
- In an Android desktop window (desktop windowing, Android 15 / API 35 and later) the desktop frame's header is the
  window's title bar, as on a Mac. A wide workbench wears the unified chrome (`UnifiedChrome`): the same rail header, fixed Projects rail, single main group and right side as the Mac and browser windows, with the add button and a Settings gear at the left of the rail header's first row, after the room the system's app chip takes. When the root is a wide workbench and the window has a caption bar
  (`WindowInsets.Type.captionBar()` of the decor view's root insets), the activity's caption bar turns transparent
  (`WindowInsetsController.setSystemBarsAppearance` with `APPEARANCE_TRANSPARENT_CAPTION_BAR_BACKGROUND`), the frame
  drops the caption from its top padding, and the header takes its row: never shorter than the caption, and clear
  of the system's controls by their bounding rects (`WindowInsets.getBoundingRects(captionBar())`, relative to the
  window frame): a rect left of the center line reserves room at the left (the app chip), one right of it at the
  right (minimize, maximize, close); with several rects on a side the outermost edge counts. When the system
  reports a caption height but no rects, the header still draws into the caption and reserves 140 dp at the left and
  180 dp at the right (each at most 40% of the width), a wide guess for the chip and the buttons. Only a rect across
  the center line, or no caption at all, keeps the header below it. The window turns the caption transparent as soon
  as its decor view has a caption bar, and not when the frame sees one: while the caption is opaque the decor view takes
  the caption out of the insets the views get (`DecorView.updateColorViews`, `FLAG_FORCE_CONSUMING_OPAQUE_CAPTION_BAR`), so the frame
  sees a height of 0 until the background is transparent. It also makes the activity's window edge-to-edge, and asks for the insets again after a
  layout when its shell changed since they arrived. One log line (tag `tereditor`, starting `Caption:`) records, on
  each change, the API level, caption height (the frame's and the window's own), raw rects, frame, density, the branch taken and the result. There is no
  About page on Android to show it in.
  `APPEARANCE_LIGHT_CAPTION_BARS` follows the header's color (set on a light header, cleared on a dark one) and
  follows theme changes, so the system's buttons stay readable. The system keeps the caption's touches and drags
  the window from them, so the header's buttons and text boxes claim theirs, cut to the caption's height, with
  `View.setSystemGestureExclusionRects` on the root's view; the header's blank space stays the system's and drags
  the window; double-clicks there are the system's, and a right-click there may reach the system rather than
  the header's View menu. Dialogs and Settings are still placed below the caption. Phones, full screen, the phone pages, the
  connect screen and Android before 15 keep the caption bar above the window, untouched; a root that does not
  draw into it clears the transparent appearance a previous one set, since the appearance belongs to the activity.
  The margins and row height are shared code (`CaptionBar`, ShellChecks' chrome case); the platform calls, the
  touch routing and the button colors are verified only on a device.
- The shell follows the activity's window, not the screen (`ShellSwitch`): a window at least 600 dp wide (the
  activity configuration's `ScreenWidthDp`) and at least 480 dp high (`ScreenHeightDp`) gets the desktop frame, the
  same one the desktop app uses, with the project rail, the center and the side tools, Settings in the top bar and no
  page bar. On a display whose smallest side is at least 600 dp (a tablet's, or the external monitor of Android's
  desktop mode; read from the window manager's largest window, since the configuration's smallest width follows the
  window) 360 dp of height is enough, so a 1280×720 px desktop-mode window at density 2 (640×360 dp) is wide. That
  covers a tablet in either orientation, an unfolded foldable and a desktop-mode window on a monitor. A phone on its
  own screen stays compact in either orientation, since held sideways it is under 480 dp high, and so does any window
  under 600 dp wide (`Workbench.Compact`): the
  workbench is one page at a time from a bar at the bottom, and Settings is a list of sections that only choosing one leaves (a host broadcast or a theme change redraws
  the current page behind the list); see
  [Docking/SPEC.md](../Tereditor.UI/Docking/SPEC.md#phone-pages). The browser client composes the same phone shell for narrow touch viewports
  (see [Browser](../Tereditor.Browser/SPEC.md#phone-layout)) by its own threshold; nothing in this client changes for it.
- The activity handles size changes itself, so a resize, rotation, unfold or move to another display reaches the
  session as a configuration change. Crossing the threshold closes the workbench and opens it again over the same
  profile and host in the other shell, on the same workspace and tab; a wide shell stays until the window falls
  below a threshold by 32 dp, so dragging a desktop-mode window does not rebuild it on every step. The soft keyboard
  does not change these sizes. While an editor has unsaved edits the swap waits and is tried again every two
  seconds, since closing would ask about them. Agents mid-turn and reported processes do not hold it back: they run
  on the host, and the swap closes the workbench without asking to quit. The phone pages hide both side
  panels whenever the current page shows, so the side panels the desktop frame showed are remembered for the session
  and restored with it; a frame with none remembered and both hidden shows both. Scroll positions are not carried
  across the swap. Each shell keeps its own interface zoom in the device's profile, so a Ctrl+= zoom made in the
  desktop frame does not follow the window onto the phone pages, and the frame gets its zoom back after the trip.
  The phone has no keyboard, so Settings › Appearance has a Zoom row (−, value, +, Reset) on the same command.
  `DrawerChecks.Wide` covers the decision, the reopen and the zoom headlessly.
- On every Android screen center tabs live in Projects, under their workspace (as on every client):
  the center shows no tab strip even while Projects is hidden, and Settings › Layout offers no other place
  for them. Split groups list their tabs there too. A terminal listed there that this device never opened wears the
  icon its agent wears on the host (Claude Code, Codex, omp), read from the host's agent records
  ([Plugins/SPEC.md](../Tereditor.UI/Plugins/SPEC.md)); the browser client renders the same rail the same way.
- Any other window is a transparent, undimmed Android dialog with its own view, laid out in the area the
  system bars and soft keyboard leave visible. A window sized to its content (`SizeToContent` with height:
  every `DialogWindow`) is a sheet across the bottom of that area, at the height it asks for and at most
  640 dp wide; a tap outside it or Back asks it to close. Any other window (Settings, the Mermaid viewer) is
  a page over all of it, or over as much as its `MaxHeight` allows from the top: a page shorter than the
  screen lets touches below it through to the window beneath, which is how the workbench's page bar stays
  in use under Settings. Windows are placed again whenever the insets change, so a sheet with a focused text
  field stays above the keyboard. The kit draws a `DialogWindow`'s card as a sheet on Android (no shadow
  margin, top corners only) and Settings drops its card frame there.
- The screen decides sizes: a window's minimum width and height are cleared when it is shown. Until its
  surface exists a window reports the size it will get (the screen for a filling window, the requested size
  for a modal one), so its first layout is not against an empty surface.
- A window renders only while it is shown and Android has given its view a surface.
- Popups are not native windows (`CreatePopup` returns null); Avalonia draws menus and flyouts in the owning
  window's overlay layer.
- Z-order is show order. Showing a window activates it and deactivates the others.
- Each view's own Back listener is disposed and the windows report no system navigation manager: it would
  answer the press again after the window acted on it and report it unhandled, finishing the activity.
- System Back raises `TopLevel.BackRequested` on the window. Unhandled, a dialog is asked to close and may
  cancel; unhandled on the root, the activity moves the task to the background.
- Storage provider, launcher and clipboard requests from a dialog are answered by the root window, whose
  view was created in the activity.
- Hiding or closing detaches the Android view on a later dispatcher turn, because a window usually closes
  inside a touch event its own view is still dispatching.
- Title, icon, position, window state, move and resize drags, min/max size, topmost and decorations are
  accepted and ignored.

Invariants:

- Only the root's view is created in the bare activity. A view created there installs itself as the
  activity's insets listener, which a dialog's view must not take from the window beneath it; dialog views
  are created in a themed wrapper of the activity.
- The embedded root the Avalonia view creates for itself is closed and removed, so the window is the
  surface's only top level.
- One window fills the activity at a time. `ClientSession` closes the connect screen before it creates the
  workbench and the reverse on disconnect.

The layer depends on Avalonia internals and is pinned to the Avalonia version in `Directory.Packages.props`. Any
Avalonia version change must recheck it:

- Krafs.Publicizer exposes `TopLevelImpl`, its `InternalView`, `InvalidationAwareSurfaceView`, and
  `AvaloniaView.TopLevelImpl`, `_root` and `Dispose` from `Avalonia.Android`.
- `TopLevel.StartRendering`, `StopRendering` and `EnsureClosed` are non-public and bound by reflection.
- The project compiles against Avalonia's implementation assemblies rather than its reference assemblies
  (`UseAvaloniaImplementationAssemblies`), because the reference assemblies make the platform interfaces
  unimplementable.

## Connecting

The host is any tereditor WebSocket RPC endpoint: a desktop app listening from Settings › Host, or
`Tereditor.Host.Remote`. The client speaks the same protocol and bearer token as a desktop remote client.

- `HostEndpoint` holds the address as typed and the session token. An address without a scheme is read as
  `http://`; one without a port uses 54123. Only `http` and `https` parse; whitespace or an empty host is
  rejected before any network call.
- `ConnectWindow` asks for both values. Connect probes the host's handshake through a `RemoteStateAdapter`
  off the UI thread with a ten-second limit; while it runs the fields are disabled and the button reads
  Cancel. A rejected token and an unreachable host are reported separately in the window, and the fields stay
  editable for a retry.
- On success the endpoint is saved, the connect window closes and `ClientSession` composes one `Workbench`
  with `remote: true`: remote state, terminal, terminal catalog, plugin and per-window project adapters over
  one `HostConnection`, and a terminal factory fixed to the Skia renderer. The catalog is what makes the phone
  show the host's existing terminal tabs, in the center and so in Projects under their workspace; one a
  desktop holds is shown live and read-only with Take over rather than taken
  ([Terminal/SPEC.md](../Tereditor.UI/Terminal/SPEC.md#shared-terminals)). Only the profile's first window entry
  is opened; later entries are dropped.
- The endpoint is stored as `files/.tereditor/host.json` in the app's private storage, beside the
  `profile.json` `ProfileStore` keeps in the same directory. On launch a remembered address with a token
  connects without a tap; the connect screen shows meanwhile and keeps any failure.
- The connect screen also scans the QR code a serving desktop app shows under Settings › Host
  (`HostLink`: `tereditor://connect?host=…&token=…`), through Play services' code scanner, which owns the
  camera, so the app declares no camera permission. A device without Play services reports that and keeps
  the typed fields.
- A workbench whose host stays unreachable for 45 seconds of running time closes and returns to the
  connect screen with the endpoint still filled in and remembered. Only time in the foreground counts,
  and returning to the app starts the count again, since Android cuts a background app's connections.
- The header's connection status opens a menu naming the host with Change host…, which returns to the
  connect screen with the endpoint still filled in and remembered (`Workbench.ChangeHost`).
- Touch rules the client adds: a button stops being pressed once the finger has moved 12 px, so a scroll
  or flick that ends on it does not click (`TouchClicks`). Inside a scroller, cancellation hands capture to
  its scroll presenter so the pending scroll recognizer survives; clearing capture outright also canceled
  scrolling. Settings navigation and page content scroll on the first movement past the gesture threshold,
  without a hold. A tap activates on release, and mouse input retains desktop behavior. Tree rows open on a tap, not a press
  (`RowActivation` in the kit); and the terminal and the editor take text, and so raise the keyboard, only
  after a tap in them, never because focus reached them.
- Editors wrap at the screen's edge whatever the shared line width says (`ScintillaEditor.WrapAlways`),
  and a pinch sizes their text; the size is kept in the profile (`Preferences.CodeFontSize`), on desktop
  too.
- Settings › Host shows the connected host's authority and a Disconnect button. Disconnect rewrites
  `host.json` with an empty token, closes the workbench's windows, disposes the adapters and shows the
  connect screen with the address still filled in.

Projects, settings, plugins' host halves and shells live on the host. The device holds only view state (the
profile) and the endpoint.

## Native libraries

| Library | Source | Built by |
| --- | --- | --- |
| `libGhosttyAvaloniaVt.so` | libghostty-vt at the commit pinned in `mise.toml`, behind the Skia control's C shim | `scripts/build-ghostty-android.cs` |
| `libTereditorTailscale.so` | pinned Tailscale `tsnet` behind the app-private C ABI | `scripts/build-tailscale-android.cs` |
| `libpdfium.so` | `bblanchon.PDFium.Android`, pinned with the desktop PDFium packages | NuGet |
| `libTereditorMermaid.so` | Merman 0.11.0's `merman-ffi` (the desktop's C ABI 3) at `MERMAN_COMMIT`, with the release SDK's recipe narrowed to SVG rendering (`all-diagrams,layout-cytoscape,svg`), built with the Rust of `mise.android.toml` | `scripts/build-merman.cs` |

The `BuildNativeLibraries` target runs the native scripts (Tailscale, Ghostty, Merman) for `arm64-v8a` and `x86_64` before every build
and adds their outputs as `AndroidNativeLibrary` items. Merman 0.11's own Android archive carries only a JNI library, so
`scripts/build-merman.cs` (under `MISE_ENV=android`) builds `merman-ffi` from source into
`obj/native/android/<abi>/libTereditorMermaid.so` (the name `MermaidRenderer`'s P/Invoke loads, also its SONAME; it depends
only on libc, libm and libdl). A cold build takes about 11 minutes per ABI on four cores; the result is cached by its inputs. All use the NDK r27d that mise installs on first use (`scripts/tool android-ndk`), target API 24 and align segments to 16 KB pages. The Ghostty library lands in the
checkout's `src/Ghostty.Avalonia/obj/native/android/<abi>`, copied from the machine-wide cache. PDF Preview's desktop PDFium packages are referenced with
their assets excluded.

Terminals draw with `GhosttySkiaView` only: `TerminalBackends` returns the Skia terminal on Android whatever
the renderer preference says, and Settings › Terminal does not offer the choice. The Claude Code and Codex
start buttons open their launch menus on a tap, each led by the plain start a click gives on a desktop. Text files open in Scintilla wherever `ScintillaEditor.IsSupported` holds, which
includes Android. Mermaid fences and the Visualize pane render through the same Merman C ABI as the desktop;
`--android-package` checks that the built APK carries it for both ABIs, aligned to 16 KB.

While the soft keyboard is open and a terminal has focus, the terminal shows one compact row of touch
keys (32 dp, like Termux's extra keys) below its screen: Esc, Tab, Ctrl, Alt, the four arrows grouped
together, Home, End, PgUp and PgDn, scrolling horizontally when the screen is too narrow. It hides
when the keyboard closes or the terminal loses focus. Ctrl and Alt toggle one-shot modifiers for the
next key or committed text and show as checked while pending.
The keys preserve terminal focus and use Ghostty's negotiated encoding. Read-only watched terminals
show no key bar.

A hardware keyboard reaches the same window chords as on a desktop, Ctrl being the command key. Avalonia.Android
has no key for KEYCODE_EQUALS, so Ctrl+= and Ctrl+Shift+= arrive as no key on the Equal physical key and the
keymap reads that as the plus key: Ctrl+=, Ctrl+-, the numpad's plus and minus and Ctrl+0 zoom the interface
whatever has focus ([../Tereditor.UI/SPEC.md](../Tereditor.UI/SPEC.md)). With Ctrl held Android gives the key no
character, so no text reaches a focused terminal.

On Android, every terminal-tab removal asks for confirmation, including idle, exited,
failed or unmounted terminals. Cancel keeps the tab and session; confirmation permits
the requested close. Desktop terminals retain their foreground-process confirmation.

The Projects rail has no pointer-hover colors, tooltips, workspace action reveal or
workspace prewarming on Android. Workspace actions remain available by long press;
selection and deliberate taps retain their feedback and behavior.

## Build

`scripts/mise run android [build|run|apk]` is the entry point (see [scripts/SPEC.md](../../scripts/SPEC.md)). It
uses the pinned Android SDK (`scripts/tool android-sdk`; a set `ANDROID_HOME` overrides it), installs the platform, build
and platform tools it needs into it, and runs with the pinned Temurin JDK 21 that mise installs on first use (`scripts/tool jdk`) (a set `JAVA_HOME` overrides it), and installs the `android` workload
into the shared SDK when missing. `build` and `run` use Debug unless `TEREDITOR_CONFIGURATION` says
otherwise; `run` also installs on the connected device or emulator and launches the app. `apk` builds Release
and copies the signed package to `artifacts/android/tereditor.apk`. It signs with the key that
`TEREDITOR_ANDROID_KEYSTORE`, `TEREDITOR_ANDROID_KEY_ALIAS` and `TEREDITOR_ANDROID_KEY_PASSWORD` name (the nightly's
key, see [scripts/SPEC.md](../../scripts/SPEC.md)); without them the package carries the machine's debug key.

`versionName` is `ApplicationDisplayVersion` in the project file. `versionCode` is 1 unless
`TEREDITOR_ANDROID_VERSION_CODE` names another positive integer up to 2100000000; the nightly sets it
(see [scripts/SPEC.md](../../scripts/SPEC.md)).

## Limits

- Cleartext HTTP is allowed (`usesCleartextTraffic`), as desktop remote connections use; the network must
  supply encryption. `https` addresses parse but have not been exercised.
- The session token is stored unencrypted in app-private storage. Backup is disabled in the manifest.
- One workbench window. New window is not adapted to Android.
- No automated on-device tests; the headless checks cover the shared touch and soft-keyboard input only.
- The Release package is about 84 MB, untrimmed, with unreachable desktop code inside.
- Existing desktop `licenses/` notices are not packaged; the embedded Tailscale/Go dependency notices are included as Android assets.

## Validation

Checked on emulators (tablet and phone-sized) and briefly on a Pixel 8: connect screen with the soft keyboard, automatic
reconnect, workbench, menus, dialogs, file tree, Markdown, editor, terminal, Settings and Back. A fresh profile on a screen
narrower than 600 dp starts with both sides hidden, with the panels behind their toggles.

Not verified: a recorded physical-device acceptance pass, input methods other than Gboard, TalkBack and other
accessibility services, plugin UI beyond what the default workbench shows, HTTPS endpoints and CI.

## Tailscale pairing

The connect screen can mount the builtin [Tailscale picker](../Tereditor.Plugins.Tailscale/SPEC.md). Android
runs its own embedded userspace Tailscale node, with a separate tailnet device identity in app-private
`tailscale-node` storage. A system browser handles Tailscale sign-in; no OAuth implementation, embedded
web view, Tailscale application or system VPN interface is needed. The embedded native netmap supplies
online peers and address resolution. Discovery probes only eligible numeric tailnet IPv4 addresses,
then the existing pairing flow handles host approval and remembers its own token. A pinned Go/C bridge
provides finite local API calls, status/authentication notifications and a credential-protected IPv4
loopback SOCKS5 listener backed by `tsnet.Server.Dial`. Android restricts raw netlink interface
enumeration, so the bridge uses Tailscale's supported interface-getter hook. `ConnectivityManager`
supplies the active link's addresses, index, MTU and default route before node startup and on network
changes; updates notify the existing native monitor. Offline snapshots are empty rather than errors. Pairing HTTP and WebSocket RPC use explicit managed
HTTP handlers over this proxy; ordinary sockets are never assumed to route through the embedded node.
The approved endpoint's disposable RPC route is registered before creating adapters and removed after
closing them. Proxy credentials are never persisted, displayed or logged. Browser login URLs are restricted
to HTTPS Tailscale domains, or with a control server (Headscale, experimental, untested) to its exact https host and
port; the choice, its marker and identity separation are in the [Tailscale spec](../Tereditor.Plugins.Tailscale/SPEC.md#headscale-experimental-untested). The node stays alive across connect-screen/workbench changes and backgrounding;
activity/session disposal stops it while retaining identity. Sign-out revokes login and clears matching
pairing and endpoint tokens. Cancellation stops UI polling and pairing, without revoking node identity. Launching a remembered Tailscale connection bootstraps again to obtain the
host's current port. Manual entry and QR scanning remain available. Desktop picker window source and XAML
are excluded from the linked UI sources.

The native bridge pins Tailscale and Go versions/checksums in its source/build script, compiles both
packaged ABIs for API 24 with the checkout NDK and stages dependency licenses. Its README documents
the C ABI and standalone native checks. No real-account authentication is performed by automated tests.

The combined source fixture carries discovery, pending approval, pairing and an authenticated WebSocket RPC handshake through the
same credential-checked SOCKS5 proxy. Actual account enrollment, real-tailnet discovery and host approval, and workbench RPC over
that tailnet still need a user's sign-in on a device; the automated checks establish the routing seams, not that acceptance.
