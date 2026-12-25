---
id: tereditor-browser
title: Browser — the workbench as a remote host client
type: module
status: implemented
parent: group-clients
---

# Browser client

The browser runs the same workbench as the desktop remote client. Feature parity is the contract: projects
and workspaces, docking and windows, files and editable source, resource previews, Git and Review,
terminal sharing and agent integrations, settings, and builtin plugin UI. External plugins are listed and
refused, as in the desktop app. The browser compiles what shows an isolated external plugin's views
(`RemoteSurface` and the client's `RemoteIsolatedUIHost`), but its composition leaves the seam null, and no browser
check runs one yet.
Workspace files, Git, native processes, plugin hosts and shells run on the connected host.
The browser contributes connection, browser window surfaces, view-state persistence and platform services.

The one exception is the Playground ("Open Playground" on the connect screen, also what `pages.yml` deploys under `app/` of the public website): the tab
runs its own host (`TabHost`), the desktop app's in-process composition on the runtime's virtual disk kept in the
page's IndexedDB, with no processes. Git (`TabGit`), terminals (`TabTerminals`, a simulated bash over the tab's file
system), language servers in Web Workers (`TabLanguage`) and Pi (`TabPi`, below) come from `tabhost.js`; plugins
that need the operating system are refused as unavailable on a pure web host.

The client compiles the existing UI sources, XAML and assets under the same assembly identity, following
the Android composition. It excludes desktop host-serving entry points and composes remote adapters only.
The browser project is built separately so desktop builds need no WebAssembly workload. There is no second
implementation of the workbench and no reduced browser feature set.

## Build and startup on .NET 11

The client builds on `Microsoft.NET.Sdk.WebAssembly` with Mono, on one thread. Only a publish is servable: its
`publish/wwwroot` is the bundle that the host serves, the checks load and Pages deploys. `scripts/mise run browser`
publishes for build, run and check, and deletes the earlier publish first so no old fingerprinted file stays. The
SDK's static web assets carry `wwwroot`, the staged vendor files and the Tailscale node. Skia and HarfBuzz link
through their own WASM packages. The project links Onigwrap's newest WASM library itself, and the workload's
Binaryen does the optimizing. `Program.cs` starts Avalonia with `StartBrowserAppAsync`, which runs the dispatcher
with or without threads, gives the entry point's own view a hidden element, and posts `BrowserSession.Start`.

One thread is a workaround. Mono's threaded browser runtime corrupts its heap when two threads allocate
`WeakReference`s or finalizable objects at once
([dotnet/runtime#137903](https://github.com/dotnet/runtime/issues/137903), open, and reproduced here on 11.0.0).
SkiaSharp keeps a `WeakReference` for every native object, and Avalonia creates them on the UI and render threads.
So `WasmEnableThreads` is off. The UI, drawing, the Playground's host and its plugins share the page's thread, and
nothing can wait for a task: `BrowserSession` keeps the task of a stopping tab host and awaits it before it starts
the next one.

Threads need more than the property: Onigwrap's `mt` library, `atomics` and `-pthread` in
`scripts/wasm-native.cs`, the `Microsoft.NET.WebAssembly.Threading` package, and a worker pool larger than all the
threads the app starts. The default of 7 is too small, and on 11.0.0 a thread that finds the pool full never runs
([dotnet/runtime#136492](https://github.com/dotnet/runtime/issues/136492)). Delete `src/Tereditor.Browser/obj` after
changing the property: an incremental build links old native objects, and the runtime stops at "function signature
mismatch".

libghostty-vt's default allocator grows WebAssembly memory itself, behind the back of Emscripten's heap.
`GhosttyVt.c` therefore gives every object it creates the Emscripten allocator.

## Transport and state

Browser, desktop and Android share the protobuf WebSocket RPC transport at the host's normal endpoint.
Calls dispatch directly to host adapters with multiplexing, receive-credit flow control, cancellation,
deadlines, structured errors and mutation replay. See Host.Protocol's spec for wire limits and lifetime.
The Error indicator opens actual failure details and a Retry action for the current workspace restore or refresh; subscription failures remain visible while the automatic reconnect loop continues. Browser connection tokens are removed from displayed failure text. Successful connections retain Change host.
The host address starts empty, showing only a `localhost:54123` placeholder: the page's own origin is never taken
for a host, and only an address remembered from an earlier connection fills it in. Connect stays disabled until an
address is entered; Open Playground needs none.
For loopback hosts, the connect form permits a blank token and requests approval in the desktop
app. It shows pending/cancel, denial, expiry and unsupported-host states; manual tokens remain
available. The app approval names the page’s actual Origin and describes access to projects, files,
settings, plugins and terminals. The browser stores its temporary credential only in session storage,
separate from the visible token field. Reload/reconnect reuses it; listener restart or revocation
rejects it and immediately returns the user to requesting approval when the state subscription
reports authentication rejection. Ordinary transport outages retain the existing reconnect behavior. Nonloopback hosts still require a token.
A page served from the published origin (`LocalBrowserOrigins.Published`) is treated like a loopback page for this: it may ask a loopback host for approval. The connect form then also takes a pairing code,
which a host without a window prints on its terminal; the code goes to the host in the request body, and the reply is the same origin-bound credential, kept in session storage only (never local storage, never a URL).
Without a code the request asks the app for approval.

"Start a host on this computer" shows commands for starting a host (`HostLaunch`, `HostLaunchView`, shared UI sources). The visitor's system is read from `navigator.userAgentData.platform`, then `navigator.platform`
and the user agent; its options come first and the others sit under Other options, which is open when the system is unknown. Uninstall commands and the browser-permission help are collapsed below.
Layout (`ConnectColumns`): with room for 680 pixels of instructions beside the 360-pixel form, the two sit side by side, instructions first; otherwise they stack in one column, instructions above the form, and opening them scrolls to the top.
Instructions are at most 820 pixels wide and prose 540; command blocks use the whole width, wrap instead of scrolling sideways, and are at most 440 high.
Each command has a Copy button (icon and label) at its top right that uses the clipboard API and falls back to a hidden textarea and `execCommand`, and says "Copied" or that the copy failed.
Only what the nightly release publishes is listed. Windows: a PowerShell script (it picks x64 or ARM64 itself, checks the archive against the release's `SHA256SUMS`, refuses to run as administrator, and runs
`host/tereditor-host.exe`). macOS and Linux: a shell script that downloads the existing `tereditor-nightly.dmg` or `tereditor-nightly-linux-<x64|arm64>.AppImage`, checks it against `SHA256SUMS`, refuses root and runs the desktop
binary with `--host-only` (`HostMain`, the code of `tereditor-host`; no window, no Avalonia). No container row: the host accepts pairing only from a loopback peer, and a published container port reaches it from the
container network's gateway, so a container command would need that rule relaxed, which is a security decision, not a packaging one. A new release file is one more entry in `HostLaunch.All`.
Every start script installs into one per-user folder (`%LOCALAPPDATA%\tereditor-host\` or `~/.tereditor/host-install/`, never the current directory) and writes `manifest.txt` whose first line is a marker, then the source URL, release, date, SHA-256, the host's state folder and every path it created (downloads that are no longer needed are deleted, the macOS image is unmounted after the app is copied, the AppImage is unpacked into the folder instead of a temp cache, the host's pid goes to `host.pid`). Nothing needs root or administrator rights; there is no service, login item, PATH or registry change. `HostLaunch.Uninstall` has one copyable command per system, shown right under the start commands ("Uninstall the host started from this page"): it checks the marker (refuses otherwise, never follows a symlinked folder), stops only the process whose pid is recorded and whose command line is inside the folder, deletes only manifest paths inside the folder (quoted, non-empty, no `..`), detaches a leftover volume, prints what it removed, and is idempotent. No script has a line to edit first. After the host is removed, the uninstall asks whether to delete the host's state folder (`~/.tereditor/host`: settings, projects list, and the workspaces it created with their uncommitted work); only `y` or `yes` deletes it, and without a terminal it is kept.
The shell script is one subshell function called on its last line, so a paste is parsed whole, `exit` and `set -e` stay out of the visitor's shell, and the answer is read from `/dev/tty`; it uses no `!` pattern, which interactive zsh would expand as history. The PowerShell script is one `& { }` block and asks with `Read-Host`. The start commands are wrapped the same way, so pasting one never closes the visitor's shell or changes its options. On PowerShell the block also keeps `$ErrorActionPreference` local and stops at the first failed line. The shell start scripts run the host as a foreground job, so Ctrl+C stops it and `host.pid` holds its id. A failure after the install folder exists names the step that failed and says to uninstall before trying again; a host that ends with an error prints its exit code. Grants and pairing codes exist only in the host's memory, so stopping it ends them. Checks (`--host-launch`) cover the texts, `sh -n`, runs of the shell start scripts with fake `curl`, `hdiutil` and `ditto` (pasted into interactive shells: failed download, failed checksum, start then uninstall, Ctrl+C), runs of the shell uninstall against a fake install under a temp HOME (the question answered on a real PTY in sh, bash and zsh where present, piped, and with no terminal) and the layout at 390, 1000 and 1800 pixels; PowerShell is not parsed by the checks. The view also tells the visitor to allow the tab to reach their own computer (Chrome, Edge and Brave: "Local network access" or "Access other apps and services on
this device") and what to click if it was blocked; Safari and Firefox may not ask. Checks: `--host-launch`.

The token is never included in a URL. The endpoint and token live in session storage; client-local view
state lives in local storage. Shared settings and workspace lifecycle belong to the host.
Tabs live under their workspace in Projects on every client. Pane geometry, direction, selection and
open documents remain client-local. Legacy tab-mode settings have no effect. Older browser frames drop
their bottom zone and its automatic terminal before validation; the bottom placement repair marker is retired.

The standalone host serves a built bundle from `TEREDITOR_BROWSER_ROOT` on `TEREDITOR_PORT`, including
cross-origin isolation headers, which threads will need again. macOS browser platform detection accepts
both `MacIntel` and `macOS`, so standard fields, editors and terminal shortcuts use Command consistently.
The page reads three strings, in this order: `navigator.userAgentData.platform`, `navigator.platform`, then the user agent; the first
non-empty one decides, and a name with `mac`, `iphone` or `ipad` is macOS (iPadOS reports `MacIntel`). That choice, made once at
startup, sets the hotkey configuration and the keymap platform (`ActiveKeymap.SetPlatform`): on macOS the IntelliJ preset's variant for
macOS applies, chords show as ⌘⌥⇧⌃ and the command key is `metaKey`; Ctrl chords such as the terminal's stay Ctrl. Windows and Linux
keep Ctrl. Chords the browser keeps (Command+N, T, W, Q) cannot reach the page; Settings › Keymap marks their rows, the preset is unchanged.

## Phone layout

A narrow touch viewport gets the Android client's phone shell: the workbench composed compact, one page at a time
(Projects, the current terminal or editor, Tools, Settings) from a bottom bar, with touch affordances always shown.
It is the same shared workbench code as Android; only the decision and the page's own viewport handling are the
browser's. The page is a phone when its layout viewport is narrower than 600 CSS pixels, or when its primary pointer
is coarse and the screen's smallest side is under 600 (so a phone turned sideways stays a phone and a tablet keeps
the desktop frame). Once a phone, the page leaves the shell only past 640 pixels, so dragging a desktop window around
the breakpoint does not rebuild it. Pinch zoom on a phone does not change the layout viewport; browser zoom on a
desktop does.

Crossing the rule on resize or rotation rebuilds the workbench in the other shell. The windows, workspace, tabs and
open documents come back from the saved view state and the host, and a Playground tab's own host is kept. The
switch waits while a document has unsaved edits, an agent is working or the workbench owns processes, so a resize
never raises their close questions.

The page fits the visible area: the soft keyboard and the address bar resize the layout (`interactive-widget`) and
the visual viewport sets the window's height and top, notch and gesture-bar insets pad the workbench, and
pull-to-refresh is off. The browser Back button does not step out of a page. What only a real phone can show:
keyboard and address-bar behavior on iOS and Android, safe-area insets, touch scrolling and long press in the
canvas, pinch, and the on-screen keyboard over terminals.

The host-less Playground greets a newcomer with a getting-started card, in the Default workspace's empty view (under
the workspace's name, branch and Open file) and on Welcome, and never in a hosted or desktop session. It opens with a short, truthful account of the tab: no server
or account; files, git history and keys are saved in the browser's storage and survive a reload but not cleared
site data; keys go only to the chosen model provider; the terminal is a
simulated shell without node or npm; only Pi runs in a tab, while Claude Code and Codex need a host. Three steps
follow, with links that open the clone dialog and the model providers settings. The wording changes with what the
tab really does.

The rail header keeps a small inset from the page's top edge where there is no window title row to clear.

## Pi in the tab

`tabpi` runs @earendil-works/pi-agent-core and pi-ai (both pinned in `package.json`; the version Pi shows is
pi-agent-core's) with tereditor's own file, bash and Git tools over the tab's file system. The tools declare plain JSON
Schema. Models are picked and streamed through pi-ai's `/compat` entry point, which takes a provider, a model id and a
key; upstream calls it temporary, so a later update may have to move to its `Models` collection. No attribution headers
are sent. A gateway (a local proxy address given as the key) and JetBrains AI get no `anthropic-beta` header, so their
Claude models are asked for no feature that needs one. Pi's packages ship no license file, so `licenses/Pi-MIT.txt`
carries it.

Keys. The tab's host, Model providers and Pi all run in this page, and a key saved in Settings stays on the tab's disk
(`~/.tereditor/providers/keys/<id>`; the runtime's home is under `/home`, so the tab disk keeps it in the page's
IndexedDB database `tereditor-tabhost`, as the Playground guide says). That is the only copy, and nothing outside this
page ever receives the key: the page's origin keeps other sites from reading it, and the browser's own storage is the
only protection beyond that, as for the files and Git history. Model providers' launch contribution names the store and
Pi's models file (`PI_TAB_PROVIDER_KEYS`, `PI_TAB_PROVIDER_MODELS`, paths only); `PiLinks.InTab` receives them, whatever
the Pi command setting says, and each chat keeps its own pair. Pi reads the files again on every use: a changed or
removed key counts at once in an open chat, and a key is sent only to its own provider, in the provider's key header.
A removed key leaves the disk at once and the IndexedDB copy at the next save (every 1.5 s, and when the page is
hidden). With no model source every provider with a key is offered; saving a key is enough. A conversation does not
move to another provider by itself: when its key is removed it sends nothing until the user picks a model. A chosen
source leaves only its provider. A source pi-ai does not know by id (a custom provider) is not usable in the tab yet:
the chat says so and sends nothing. With Model providers off, a new chat gets no saved key. An `auth.json` the user puts
in `/home/tab/.pi/agent` (`{"<provider>": {"type": "api_key", "key": "…"}}`) counts too, under the saved keys;
tereditor never writes it. Pi's tools and the tab's shell work on the same disk, so the model can read a key file, as a
desktop Pi can; the shell has no network command, and Git can push to a remote the user or the model names. A browser
connected to a remote host runs Pi on that host and receives no key: there the key stays in the host's key store and
reaches Pi only through a chosen model source (Model providers spec, Launch seams).

`tests/Tereditor.Browser.Checks/tabpi-keys.mjs` (part of `browser check`) bundles the agent and drives it with fake keys
and a fetch that records each request and refuses the network; it fails on the agent before the fix. `tabpi-browser.mjs`
(also `browser check`) does the same from the real page: it saves, chooses and removes keys through the plugins, chats
with Pi, records and refuses every request leaving the page, and reads the tab's IndexedDB, web storage and console.

## Tailscale

The connect screen offers "Connect over Tailscale" beside the address form. The tab then joins the tailnet as
its own device, like the Android embedded node, and reaches hosts only through it. The node is a Go-to-WASM build
of Tailscale v1.104.1 (`Tailscale.Wasm`, adapted from upstream `cmd/tsconnect`), roughly 29 MB raw and 4.7 MB
Brotli. It is never in the initial bundle: the host serves it under `tailscale/` beside the app, and
`tailscale/manifest.json` names the build, its files and sizes. `tailscale.js` is imported only when the option
opens. The option reads the manifest and Cache Storage, then shows "Download Tailscale (~N MB)"; nothing is
fetched until it is pressed. The download shows progress and can be canceled; only a complete, size-checked
download is cached, under `tereditor-tailscale-<version>-<build>` (a new pin or bridge change gets a new cache and
older builds' caches are deleted). Later visits start from the cache. A server without the module, a failed
download and a node that cannot start show the reason with retry.

The node's identity (machine key, prefs) is kept in IndexedDB (`tereditor-tailscale`), read into a synchronous
map before start and written through in order, so a browser signs in once and rejoins as the same device
(non-ephemeral). One tab owns the node through a Web Lock; a second tab says Tailscale is already running.
A control server (Headscale, experimental, untested) can be chosen on the same screen; it is passed to the node as
`controlURL` only when set, and a change after the node started needs a reload (see the
[Tailscale spec](../Tereditor.Plugins.Tailscale/SPEC.md#headscale-experimental-untested)). With a control server
set, the screen tests `GET /key` itself and says plainly when the page could not reach or read the server, naming the page's
origin and linking the documentation; Tailscale's own server is never tested (details in the Tailscale spec).
Sign-in opens Tailscale's HTTPS login page in a new tab after an explicit click; if the browser blocks it, the
button reopens it from a fresh click. Administrator approval and connection states show as on Android. Once
running, the shared Tailscale picker lists online netmap peers that answer tereditor bootstrap and runs the
host-approved comparison-code pairing. Discovery, pairing HTTP and every RPC channel dial numeric tailnet
addresses through the node (`StreamHttpHandler` and `RpcTransports.RegisterStreamTransport`, registered
before the adapters and removed after them); names never reach system DNS and CORS does not apply, since the
traffic never uses the browser's fetch. Bytes cross the JavaScript bridge as base64 on the dispatcher. The
pairing secret is mirrored from the in-memory file system to local storage; the endpoint is remembered with a
tailnet flag, so a reload re-pairs through the node instead of connecting directly. Sign-out logs the node out,
wipes its IndexedDB state and forgets the pairing secret; Disconnect also forgets the secret. The module runs
without log uploads, SSH or exit-node support. Real tailnet sign-in, pairing and RPC from a browser need a
manual check with a Tailscale account.

## Native components and platform services

Pinned libghostty-vt and its existing bridge compile into a static WASM library
linked into the managed runtime alongside matching Skia and HarfBuzz assets. Ghostty allocations use the
runtime's allocator, including terminal pages, rather than growing an independent heap. Native draw callbacks use unmanaged function
pointers. The browser retains the shared Skia terminal renderer as a loading fallback, with host-owned session lifetime and replay. Read-only attachments receive recorded live alternate-screen
contents before incremental output, without resizing, taking over, or sending input to the holder.
Plain ASCII rows batch existing Skia text-blob calls inside native WASM, preserving glyph rasterisation,
positions, colors and draw order while reducing managed/native transitions. Rows with a cursor,
composition, complex text, selection, contrast correction, decorations or hovered links use the shared drawing path.
The native path also scans cells, resolves ordinary/inverse/faint colors and draws background runs,
so the managed interpreter does not process each cell of a common ASCII row. Browser checks
compare the batched and shared paths pixel for pixel. The browser keeps its untrimmed managed
runtime.

A Release publish uses hybrid WASM AOT for the assemblies in `BrowserAotAssemblies`
(`BrowserAot.targets`) and their shared generic instances; other assemblies remain interpreted.
This is not NativeAOT. The build fails when the selected or compiled set differs from that list.
Debug remains interpreted; TereditorBrowserAot=false explicitly opts out for diagnostics. The pinned
SDK requires the linker pipeline for Publish, but every resolved managed assembly is rooted and
uses copy mode, with IL stripping disabled. A mandatory SHA-256 comparison verifies every linked
assembly against its original bytes. JSON reflection remains enabled, though the tab's own JSON (the saved
endpoint, PDF pages, Git answers, Tailscale status) comes from source-generated metadata or JSON nodes.
Copy mode still performs trim analysis, so only this browser copy-only configuration disables the
trim analyzer and linker trim-analysis warnings; ordinary warnings and referenced-project analyzers
remain enabled. Build guards reject trimming, IL stripping, disabled reflection or a non-hybrid runtime,
and verify both selected and compiled AOT assembly sets. SDK upgrades must retain these guarantees.

### Browser AOT assemblies

| Assembly | Why it is compiled |
|---|---|
| System.Private.CoreLib, System.Collections, System.Linq | Strings, spans, collections and LINQ under every other hot path. |
| Avalonia.Base, Avalonia.Controls, Avalonia.Browser | Layout, rendering, input and the browser platform loop on every frame. |
| Avalonia.Skia, SkiaSharp, Avalonia.HarfBuzz, HarfBuzzSharp | Drawing and text shaping wrappers called per glyph run. |
| Tereditor.Scintilla | The managed code editor: document, layout, shaping and painting. |
| Tereditor.UI, Tereditor.Plugins.UI.Kit | Workbench, diff, Markdown, tree and terminal glue drawing. |
| Markdig, TextMateSharp, System.Text.RegularExpressions | Markdown parsing and syntax highlighting of whole documents. |
| Tereditor.Host.Protocol, Tereditor.Host.Client, System.Text.Json | Every host RPC message is serialized and dispatched through them. |
| System.Runtime.InteropServices.JavaScript | Terminal output and every other JS interop call cross it. |

Everything else stays interpreted: plugins (cold, activated on demand, many), the host core, XAML
loading, Fluent theme, SVG, YAML/TOML, XML and data serialization, and TextMateSharp.Grammars
(6.7 MB of grammar data with little code).
`restty.mjs --perf` (test-only bundle) prints startup, terminal, editor and diff timings for
comparing sets; pass `-p:BrowserAotAssemblies="..."` to build a candidate.

Normal published-bundle acceptance also opens restored prose and Mermaid, Settings and the Branch
graph builtin plugin performing a typed JSON request; test-only exports must be absent.

### Build and transfer settings

Release is selected by the `browser` task for build, run, publish and checks. Selective hybrid AOT, preserved IL/reflection,
SIMD and WASM exception handling stay enabled. Release runs the post-link wasm-opt pass at `-Oz`
(`WasmOptConfigurationFlags`; `-p:TereditorWasmOz=false` turns it off for comparisons) and sets `WasmDebugLevel=0`, which drops the
browser-debugger component and the `.pdb` files from the boot config (browsers download every listed `.pdb` at start). Pages serves gzip
only, so `dotnet.native.wasm` is the largest single transfer.
Rejected after inspection: trimming (the preserved-assembly policy above is what keeps JSON reflection, plugin loading
and XAML working, and a trimmed set cannot be proven without a browser run), `InvariantGlobalization` (saves one
0.8 MB ICU shard but changes culture and normalization behavior) and lazy-loading plugin assemblies (all plugins
total 4.3 MB gzip and are referenced statically). Pi's JavaScript (`vendor/tabpi.js`, 0.75 MB gzip) is a dynamic
import fetched when Pi first starts. The Pi plugin's status request at every start reads only the one-line
`vendor/tabpi-version.js` for the version number. The Tailscale node is fetched only on
download. The standalone `host` task builds Release (Debug on Windows) unless `TEREDITOR_CONFIGURATION` says otherwise.

The SDK's own compression is off. A Release publish runs `scripts/browser-compress.cs`, which writes Brotli
quality 11 and gzip level 9 sidecars for compressible runtime and vendor assets. Files below 1 KiB and
representations that would grow use identity. SHA-256 keyed compressed bytes under
`$TEREDITOR_CACHE_DIR/browser-compression` survive republishing; complete sidecars and cache entries
are published by atomic rename. The original
bundle remains deployable. Compression adds bundling CPU time and disk space, avoiding
compression CPU on every request. The standalone host negotiates fresh sidecars at original
URLs, preserving MIME types, COOP/COEP, HEAD and conditional caching with encoding variation.
Other deployment servers must implement equivalent sidecar serving. Managed assembly preservation
and selective AOT retain their existing policies. Unfingerprinted assets
retain normal conditional caching.

The restty DOM surface forwards file drag events to its Avalonia container with window-relative
coordinates. The shared terminal drop flow uploads browser-local bytes before invoking the active
agent accessory. Restty's own input handlers do not process these drops. Forwarding listeners are
removed with the surface.

The restty DOM surface sits above the canvas that draws popups (menus, flyouts). The window tells the page where
its open popups are (`cutNative`), and the page clips each terminal around them, so a popup over a terminal shows and
takes the click. A modal dims the terminal instead (`dimNative`). `restty.mjs --hover` checks a click on a menu item
over the terminal.

## Recorded rendering evidence

Dated Chromium samples (GPU memory return after Restty open/close cycles, about 60 GPU draws per second against a higher output rate) are
not budgets and do not show 120 Hz presentation, physical-display or other-engine acceptance. Output throughput, GPU draw cadence and
presentation are different measurements; the browser checks are the evidence, and a rerun replaces any number a past run produced.
