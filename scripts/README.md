# Repository scripts

Run the examples from the repository root. Everything is a mise task: `scripts/mise run <task>`
(`scripts\mise.cmd` on Windows); the C# files in `scripts/tasks` are what the tasks run and are not entry
points. Builds use the pinned .NET SDK, which mise puts on PATH. The first task installs the pinned toolchain
(see Toolchain below).

## File icon assets

The UI kit's `BuildFileIcons` target (a skipped build when the generator and table are unchanged) runs `dotnet run --file scripts/generate-file-icons.cs -- --assets-only` to generate the pinned, checksummed Material Icon Theme SVGs and embed them locally. `dotnet run --file scripts/generate-file-icons.cs -- --check` checks the committed mapping and generated assets; omit `--check` to regenerate them. The generated SVGs go to the kit's `obj/file-icons`; the pinned archive is cached in `$TEREDITOR_CACHE_DIR/file-icons`.

## Start the app or a server

### Desktop

```sh
scripts/mise run dev
```

Builds and runs the desktop app in Release by default, installing the SDK if
needed. `TEREDITOR_CONFIGURATION=Debug` selects a Debug build for debugging, `TEREDITOR_ROOT` selects
the initial workspace (default: this checkout), and `TEREDITOR_PROFILE` selects a
separate profile instead of `~/.tereditor`. Additional arguments go to the app.
The script clears inherited Claude Code session identity before launch.
The Release build uses the memory settings in `DesktopGc.props` and the idle memory trim (`performance/README.md`).

### Plugin demo

```sh
scripts/mise run plugins:demo
```

Runs the desktop app as `run dev` does, on a new throwaway folder in the temp directory: a profile with Developer Mode
on and the stress and hello sample plugins added and turned on, and an empty workspace. The checks' build makes the
folder (`--plugin-demo-seed`, the same as the `--plugin-demo` check). The folder's path is printed; delete it when done.

### Optimized local build

```sh
scripts/mise run native
```

Publishes the desktop app as NativeAOT for this machine (OS, architecture and CPU: `IlcInstructionSet=native`, optimization preference Speed) into `artifacts/native` and runs it (on macOS from `artifacts/native/tereditor.app`, so the Dock shows the bundle's icon in the system's icon style); additional arguments go to the app, and the environment is the same as `run dev`. `--no-run` only publishes and prints the executable's path, `--print` prints the commands without running them. It also publishes the plugin runner with its .NET runtime, as the packages do: into `artifacts/native/plugin-runner`, or `Contents/Resources/plugin-runner` of the macOS bundle. The compile takes minutes and several GB of memory and deliberately bypasses the agent queue: agents never run it.

### Instrumented local build

```sh
scripts/mise run instrumented-native [--no-run] [--print] [--malloc-stack-logging]
```

Same as `native`, for looking into the memory of the running app. It publishes into `artifacts/instrumented-native` (on macOS the bundle `tereditor.app` there) with the same app identifier, so settings and state stay shared. It keeps the symbol table in the binary, writes `tereditor.dSYM` beside the bundle on macOS, and links the EventPipe runtime so the diagnostics socket exists. `--malloc-stack-logging` starts the app with `MallocStackLogging=1`, which costs memory and speed, so leave it off unless you hunt small native allocations. The app strips `MallocStackLogging` and the other `MallocStack*` variables from the environment of its terminals and every other process it starts, so those processes print no stack-logging notices and run at normal speed. Agents never run it.

Attach from another terminal. Install the tools once into a private path:

```sh
dotnet tool install dotnet-counters --tool-path ~/.tereditor/diag-tools
dotnet tool install dotnet-trace --tool-path ~/.tereditor/diag-tools
dotnet tool install dotnet-gcdump --tool-path ~/.tereditor/diag-tools
```

The app opens a socket named `dotnet-diagnostic-<pid>-<n>-socket` in `$TMPDIR`. `dotnet-counters`, `dotnet-trace` and `dotnet-gcdump` all attach to the NativeAOT binary through it (checked on the instrumented build). Find it with `ls "$TMPDIR" | grep dotnet-diagnostic`, or list the processes with `~/.tereditor/diag-tools/dotnet-counters ps`, which shows the app. Then:

```sh
~/.tereditor/diag-tools/dotnet-counters monitor --process-id <pid> --counters System.Runtime
~/.tereditor/diag-tools/dotnet-trace collect --process-id <pid> --providers Microsoft-Windows-DotNETRuntime:0x200001:5
~/.tereditor/diag-tools/dotnet-gcdump collect --process-id <pid> -o heap.gcdump
```

To see where the footprint goes, read the app's own memory counters with the runtime's in one command:

```sh
~/.tereditor/diag-tools/dotnet-counters monitor --process-id <pid> --refresh-interval 5 --counters System.Runtime,Tereditor-Memory
```

`Tereditor-Memory` exists only in builds with EventSource support: this one. `native`, the packages and also `dev` and Debug runs turn it off, because the app project publishes NativeAOT. It shows the physical footprint, the owned graphics memory and the footprint peak as macOS accounts them (`footprint` reports the same numbers), the largest footprint sampled every 5 s since launch with its graphics and GC share at that moment (so a late attach still learns the makeup of the startup peak), the GC committed peak, Skia's GPU memory (everything it owns, the budgeted cache and its limit, split into textures and buffers, with the number of textures of exactly 4 MiB and buffers of exactly 32 KiB to compare with footprint's region sizes), Skia's CPU glyph and resource caches, Ghostty's texture views (alive, shown) and the GPU memory of its swap chains (font atlas copies, cell buffers, render targets and the number of surfaces holding one; hidden, detached and never-shown terminals count too), the terminal replay buffers, the opacity masks shown (curtain masks, curtain overlays, masked icons and an upper bound for their scratch layers) and the idle GPU purges (see Memory switches below). Skia is read only while a listener is attached, through a probe drawn in each window; a value the probe feeds reads NaN until the first probe has run (`skia-probes` counts them), never 0. Record at least 30 s: a 12 s capture at a 5 s interval has only two samples. For a record, swap `monitor` for `collect --duration 00:00:30 --format json -o memory.json`.

The trace provider line samples allocations by type (`GCSampledObjectAllocationHigh`) and logs GCs. `dotnet-gcdump` asks the runtime for a heap dump through EventPipe. It works on the NativeAOT binary but gives only the total heap bytes and object counts, with no type names. `dotnet-counters collect --process-id <pid> --duration 00:00:10 --format json -o counters.json` records counters for a fixed time. To see exceptions, trace the runtime exception keyword: `dotnet-trace collect --process-id <pid> --duration 00:00:10 --providers Microsoft-Windows-DotNETRuntime:0x8000:5`. For the native side:

```sh
footprint <pid>        # dirty memory by category
vmmap -summary <pid>   # regions: GC heap, malloc, graphics
heap <pid> -sortBySize # malloc blocks by size
leaks <pid>            # unreferenced blocks; with --malloc-stack-logging it shows their stacks
malloc_history <pid> -callTree -allBySize
```

Limits: `dotnet-dump` does not work on NativeAOT, because there is no CoreCLR dump support to read. There is no per-type live-object histogram: for types, use the allocation sampling from `dotnet-trace`. The instrumented build is its own publish with its own output folder.

This build also records the same readings by itself in `~/.tereditor/logs/memory.log`, with nothing to run: 20 s after start, then every 5 minutes. Each sample has the time, the uptime, the table's rows, the split between managed heap and graphics, and what the app keeps per owner (chats and their tool payloads, documents, editor undo history, side panes, file listings) as counts and estimated MB. It holds no paths, titles or content. The file is rotated to `memory.log.1` at 1 MB.

### Heap by type

```sh
scripts/mise run heap-report [--pid N] [--top N] [--paths N]
```

`dotnet-gcdump report` shows no type names for a NativeAOT app. This task does, for the running instrumented build, without a rebuild. It takes one heap dump (a full GC in the app) and names each type from the binary's `_ZTV` symbols, using the load address from `vmmap` (Linux: `/proc`). It prints types by size and by retained size, and the shortest paths from a GC root to the biggest types. A class's static fields show as `statics of <type>`. A root shown as `unreported` is one the runtime did not list; strings built into the binary are the usual case. It needs `nm` and `objdump` (the Xcode command-line tools on macOS). Names keep the compiler's mangled form: `_` stands for each dot, after the assembly name. Verified on Linux NativeAOT, not yet on macOS.

### Memory switches

Memory levers one Mac run can price with `footprint` and the counters, without a rebuild. Each is an environment variable read once at startup; an unset or invalid value keeps the default, and the app prints `TEREDITOR_MEMORY_SWITCHES` with the ones that differ from it. The idle GPU purge is on by default (30 s); the others are off. The memo `performance/memory-budget.md` prices them.

| Variable | Effect | Counter that moves | Watch for |
| --- | --- | --- | --- |
| `TEREDITOR_MEMORY_SKIA_GPU_MB=<4..1024>` | Skia's GPU resource budget in MB (Avalonia's default is 28.1). | `skia-gpu-limit` shows the value; `skia-gpu-budgeted`, `skia-gpu-owned`, `graphics` should drop. | Scrolling a long chat, diff or Markdown preview: stutter or a blank frame means glyphs and paths are re-uploaded every frame. Try 16, then 8. |
| `TEREDITOR_MEMORY_SKIA_CPU_MB=<4..1024>` | Skia's CPU resource cache limit in MB (decoded images, mipmaps). | `skia-cpu-cache` stays under it. | Image and PDF previews redrawing slowly after scrolling back. |
| `TEREDITOR_MEMORY_GPU_PURGE_SECONDS=<1..3600\|off>` | On by default at 30. When the idle trim runs (30 s without input and work, or 2 min without input while busy), Skia frees GPU resources no frame used for that many seconds. `off` (or `0`) turns it off. | `skia-gpu-purged`, `skia-gpu-purges`; `skia-gpu-budgeted` and `graphics` fall after an idle period. | One slower first frame after coming back to the app (textures are uploaded again). |
| `TEREDITOR_MEMORY_CURTAIN_OVERLAYS=1` | Scroll curtains drawn as a gradient in the background's color over the content instead of an opacity mask, where that background is one opaque color. | `masked-scroll-views` falls, `curtain-overlays` rises, `mask-layers` (an upper bound for mask scratch textures) falls. | The fade at the top and bottom of lists: a band of the wrong color or a hard edge means a background the check did not see. |

Switches combine. To compare runs, build once with `scripts/mise run instrumented-native --no-run`, then:

```sh
scripts/mise run memory-footprint                                         # baseline
scripts/mise run memory-footprint TEREDITOR_MEMORY_SKIA_GPU_MB=16         # one lever
scripts/mise run memory-footprint --label all TEREDITOR_MEMORY_SKIA_GPU_MB=16 TEREDITOR_MEMORY_CURTAIN_OVERLAYS=1
scripts/mise run memory-footprint --label no-purge TEREDITOR_MEMORY_GPU_PURGE_SECONDS=off
```

Each run starts the instrumented app with only the named switches, records `System.Runtime` and `Tereditor-Memory` from launch with `dotnet-counters` (installed as above), takes `footprint` and `vmmap -summary` after `--settle` minutes (default 7: use the app for about 4, then leave it), and after you quit the app prints one table with a column per recorded run (footprint's total, the counters, the switches). The raw files stay in `artifacts/memory-footprint`; `--table` prints the table again, `--clear` deletes the runs, `--print` shows the commands. Use the same profile, tabs and window size in every run, or the columns are not comparable.

### Memory soak

For growth over a long day, without the app or a Mac, run the headless soak (not in the gate; minutes per 10 rounds):

```sh
TEREDITOR_CHECKS_ROOT=/tmp/soak scripts/mise x -- dotnet run --project tests/Tereditor.Checks -c Release -- --memory-soak 30
```

Each round switches workspaces and projects, streams fake Claude Code, Codex, omp and Pi terminals and closes them, runs a chat of 12 turns with tool calls and closes it, opens and closes documents, a diff and Settings, and refreshes the Agent and Forge panes; a Claude Code and a Codex terminal and one chat stay open all day. After every phase it prints a `SOAK` line with the heap after full GCs, then the growth per phase from round 3 on, then an idle minute: process CPU, CPU by thread, thread-pool items, allocation by type and the running dispatcher timers. Two shorter idle windows follow, with a plain terminal left in indeterminate progress (`OSC 9;4;3`): while its tab's bar bounces and after it rests. A second argument runs only that phase. Environment:

| Variable | Effect |
| --- | --- |
| `TEREDITOR_SOAK_IDLE_SECONDS` | Length of the idle measurement (default 60). |
| `TEREDITOR_SOAK_DUMPS=<dir>` | Writes `dotnet-gcdump` files after round 2 and at the end; compare them with `dotnet-gcdump report`. |
| `TEREDITOR_SOAK_HEAPDUMP=1` | Also writes heap dumps there, for `dotnet-dump analyze` and `gcroot`. |
| `TEREDITOR_SOAK_GCDUMP`, `TEREDITOR_SOAK_DOTNET_DUMP` | Paths to the tools (default: on PATH). |

The gate case `memory-leaks` (`--memory-leaks`) holds the leaks the soak found to counts. Results: `performance/memory-budget.md`, "Long-day soak".

### Browser

```sh
TEREDITOR_TOKEN='your-session-token' \
TEREDITOR_ROOT='/absolute/project/path' \
scripts/mise run browser run
```

Builds the browser client and remote host, then serves the client at
`http://localhost:54123`. Enter the same token in the browser. The server binds to
`127.0.0.1` by default; `TEREDITOR_BIND` and `TEREDITOR_PORT` change its address and
port. `TEREDITOR_ROOT` defaults to this checkout and `TEREDITOR_STATE_DIR` defaults
to `~/.tereditor/host`. Stop the foreground server with Ctrl+C.

The `browser` task defaults to `build`; `TEREDITOR_CONFIGURATION` defaults to Release.
Release uses selective hybrid WASM AOT with preserved managed assemblies and reflection;
Debug remains interpreted. Initial native compilation is slower and the runtime download is
larger before compression. Release Build/Publish precompress browser assets as Brotli and gzip;
the standalone host negotiates sidecars without request-time compression. See the
[browser README](../src/Tereditor.Browser/README.md) for measured sizes,
the interpreted diagnostic override and the optional prose performance journey.
It installs the `wasm-tools` workload when the
browser runtime pack is missing. Browser builds install Node and pnpm through
mise (`scripts/tool`), use the Binaryen the workload ships, and need Git and a macOS or Linux build host.

| Command | Purpose and output |
| --- | --- |
| `scripts/mise run browser build` | Publish the bundle into `src/Tereditor.Browser/bin/<configuration>/net11.0-browser/publish/wwwroot`; only a publish is servable. |
| `scripts/mise run browser publish` | Publish the browser bundle and copy it into `artifacts/browser`. |
| `scripts/mise run browser check` | Build the desktop check harness (including the host) and browser test bundle, install Chromium, and run native selection, browser acceptance, local approval and terminal hover. It first runs the compression checks in C# (`tests/Tereditor.Browser.Checks/compression.cs`) and `tailscale.mjs`; every Node script runs on the browser environment's pinned Node (`MISE_ENV=browser`), never a `node` from PATH. |

### Public website

```sh
scripts/mise run site:build
python3 -m http.server -d artifacts/site
```

Assembles the GitHub Pages site into `artifacts/site` (`scripts/tasks/site.cs`). The home page is one designed page,
`src/Tereditor.Browser/pages/site/index.html`, with its stylesheet `site.css`, its script `site.js` (Copy buttons and the
current outline entry), the self-hosted IBM Plex Sans fonts and
`404.html`; edit those files to change the site. The page takes its text from README.md and the documentation by hand, so
update it when they change. The task fills `<!-- outline -->` with links to every `h2` and `h3` in `main`, so each needs
an `id` (`data-outline` gives a different label). In the page, write repository paths as they are in the repository: images (such as
`website/docs/images/...`) are copied next to the page, links to other repository files go to GitHub, and the task fails on
a path that does not exist, a URL attribute it cannot check, or a font the stylesheet cannot find.
The task also checks and builds the documentation (`website/docs`, with the pinned bun) into `docs/`; the page links to a topic
as `docs/#topic-id`, and an id that does not exist fails the task.
The folder has no browser client: the Launch button's `app/` exists only on Pages, where `pages.yml` adds the published
bundle. Serve the folder with any static server to preview it.

### Remote host for desktop or Android clients

```sh
TEREDITOR_ROOT='/absolute/project/path' scripts/mise run host
```

Builds and launches only the remote host in Release by default. It binds to
`0.0.0.0:54123` and prints a connection URI and QR code containing the session
token. The token is generated when `TEREDITOR_TOKEN` is unset. Set
`TEREDITOR_CONNECT_HOST` to override the advertised hostname/IP (without a port),
`TEREDITOR_PORT` to change the port, or `TEREDITOR_CONFIGURATION=Debug` for a diagnostic build.
The default advertised address is the first active non-loopback IPv4 address.
`TEREDITOR_STATE_DIR` defaults to `~/.tereditor/host`. Stop with Ctrl+C.

### One-line host for visitors

`scripts/host.sh` (macOS and Linux) and `scripts/host.ps1` (Windows) start a host from the nightly release, or uninstall it.
They are no mise tasks: the browser's connect page tells visitors to run them from `main`, so a change here is live once it is there.

```sh
curl -fsSL https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.sh | bash
curl -fsSL https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.sh | bash -s -- uninstall
```

```powershell
irm https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.ps1 | iex
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.ps1))) uninstall
```

`--host-launch` checks both files.

## Toolchain: mise

Every command goes through `scripts/mise` (`scripts\mise.cmd` on Windows), a checksum-pinned release of
[mise](https://mise.jdx.dev) that downloads itself on first use and ignores your own mise configuration.
`scripts/mise tasks` lists the tasks, `scripts/mise run targets` prints the artifact matrix (which
native libraries, terminal renderer, publish task and package each target has).

`mise.toml` is the manifest: the .NET SDK (`global.json` must name the same version), both Zig toolchains,
Merman's release SDK per target (macOS, Linux) and its source commit, the Rust that builds Merman on Windows, the
Temurin JDK 21 and the pinned Ghostty commits; `mise.android.toml` pins the NDK and the Rust that builds Merman for
Android, `mise.browser.toml` Node and PDFium's WASM build. `mise.lock`, `mise.android.lock` and
`mise.browser.lock` record the resolved version and SHA-256 of every archive for every platform and are
committed. `scripts/mise` runs in locked mode (`MISE_LOCKED=1`, as CI does): a tool comes only from the lock, and an install never rewrites it. After changing a pin run `MISE_LOCKED=0 scripts/mise-pinned lock` (the pinned release writes the locks; a newer mise on the machine writes different ones) (add `MISE_ENV=android` or `browser` for the other two) and commit the result; the `--mise-lock` check fails when a lock is incomplete. Without locked mode, mise adds the entries it learns on the machine: a Merman SDK pin limited to one OS still has an archive URL that applies to every platform, so `mise lock` records all eight platforms for it, and a Zig install adds `provenance` for its own platform.
The .NET SDK is an `http:dotnet` tool for the same reason: mise's core dotnet tool records no URL or checksum, so
`mise.toml` names Microsoft's per-platform archives (from the 11.0 `releases.json`, whose SHA-512 the pinned SHA-256s
were checked against) and `global.json` pins the same version with `rollForward` disabled.

With a mise installed on the machine, `scripts/mise` runs it as is; without one it downloads the pinned mise release. Either
way tools install into mise's data directory (default `~/.local/share/mise`), one directory per version, which every
checkout and worktree of the user shares, so checkouts at the same pin share one copy and a version bump leaves older
checkouts valid. mise installs into a temporary directory and renames it, under its own lock, so concurrent installs are
safe. There is no bootstrap step and no link in the checkout: a task installs the tools it needs on first use, tasks and
`scripts/mise x -- <command>` get them on PATH, and `scripts/tool <name>` (`scripts\tool.cmd` on Windows) prints a tool's
directory (installing it first when missing): `dotnet`, `zig-0.17.1`, `merman-osx-arm64`, `merman-osx-x64`,
`merman-linux-x64`, `merman-linux-arm64`, `jdk`, `appimagetool`, `appimage-runtime`, and from the android and browser
mise files `android-ndk`, `node`,
`pdfium-wasm`. The SDK directory stays writable because `dotnet workload install` adds packs to it; those
installs are serialized with a lock (`scripts/tasks/workload.cs`).

Caches written during builds live in one machine-wide directory every checkout and worktree shares, never in the
checkout (there is no `.tools`): `TEREDITOR_CACHE_DIR` from `mise.toml`, `${XDG_CACHE_HOME:-~/.cache}/tereditor`
(Windows: `%LOCALAPPDATA%\tereditor\cache`); scripts run outside mise fall back to the same path. The scripts that create the root exclude it from Time Machine on macOS
(`tmutil addexclusion`). Entries:

| Entry | Contents | Key and concurrency |
| --- | --- | --- |
| `zig` (`ZIG_GLOBAL_CACHE_DIR`) | Zig's global package cache | content-addressed; Zig locks per entry |
| `ghostty-avalonia` | pinned Ghostty sources, Zig caches, the patched macOS SDK copy; `results/<platform>-<library>-<key>` | key: hash of the build's fingerprint (pinned commits, Zig, sources, recipe); one `build.lock` |
| `wasm-native` | patched libghostty-vt source, Zig cache; `results/<key>` | key: commit, patch, Zig, Emscripten SDK, sources; `build.lock` |
| `tailscale-go` | `go<version>-<platform>`, Go's build and module caches | per pinned version, installed by rename under `install.lock`; Go locks its caches |
| `tailscale-wasm` | the browser's Tailscale node, its sidecar, `wasm_exec.js`, licenses and manifest; `<key>` | key: hash of go.mod, go.sum, the bridge, the recipe and `lib/Tailscale.cs`; `<key>.lock` |
| `headscale-test` | what `--headscale` runs | version-stamped download, files renamed into place under `headscale-test.lock` |
| `browser-compression` | Brotli/gzip of browser assets | content hash; files written beside and renamed |
| `playwright` (`PLAYWRIGHT_BROWSERS_PATH`) | Chromium for the browser checks | Playwright's own install lock |
| `file-icons` | the pinned Material Icon Theme archive | version and checksum; renamed into place |
| `lsp-validation`, `lsp-shared-cache`, `language-check` | opt-in language integration runs | repositories and managed servers |

A native result is built in `<result>.partial` and published by rename (`scripts/lib/Native.cs`); the recipe then
copies it into the checkout's `obj` (Ghostty: `src/Ghostty.Avalonia/obj/native`, WASM: `src/Tereditor.Browser/obj/wasm-native`,
Tailscale: `src/Tereditor.Android/obj/tailscale`, icons: `src/Tereditor.Plugins.UI.Kit/obj/file-icons`), where MSBuild's
incremental targets see it. Results are keyed, so branches never overwrite each other's and a new worktree reuses one
instead of rebuilding; old results are not pruned (delete the directory to reclaim space). NuGet's cache is NuGet's own.

Native libraries are MSBuild targets in the project that owns them, with their sources, recipe and
lockfile as inputs: `scripts/mise run build` (or any `dotnet build`) rebuilds a library only when one
changed. The recipes (`build-merman.cs`, `build-notifications.cs`, `wasm-native.cs` and the
`build-ghostty-macos`, `build-ghostty-android`, `build-ghostty-linux` and `build-ghostty-windows` scripts) are run by those targets under
`scripts/mise x --`, which supplies the pins in `[env]`; they are not entry points. They serialize on a directory lock taken through `Tasks.AcquireLock` (`scripts/lib/Tasks.cs`), which records the owner's PID: a lock whose owner is gone (a killed build, a machine that slept) is removed instead of waited for, and a wait names the holder. macOS native builds
need clang, the Xcode command-line tools and, for libghostty, the Metal toolchain. The Linux libraries need only the pinned Zig, which
cross-compiles them for `x86_64-linux-gnu` or `aarch64-linux-gnu` against glibc 2.31 from macOS or Linux alike.

Still shell: `headless-cloud-setup.sh` is pasted into a cloud environment before .NET exists (it downloads the nightly release's headless archive, or a dated `nightly-YYYY-MM-DD` one through `TEREDITOR_HEADLESS_URL_BASE`; `headless-cloud-setup.test.sh` tests it against a local `file://` release).

`lib/Native.cs` is the library the native recipes share: the cache root, result keys and atomic publishing, `FetchGit` (a source pinned by commit; archives are pinned by checksum in `mise.toml`) and `RestoreZigDeps`. `lib/Tailscale.cs` installs the pinned Go toolchain; `tailscale-go.cs` prints its GOROOT. Each recipe is a file-based app run with `dotnet run --file` under `scripts/mise x --`; a result's fingerprint hashes the recipe file, so editing one rebuilds its result.

### NuGet packages

Packages are locked: every project commits a `packages.lock.json` (direct and transitive versions with content
hashes), every package comes from one feed (`nuget.config`, with `<clear />` and a source mapping: `nuget.org` only), and mise tasks
restore in locked mode (`RestoreLockedMode` in `mise.toml` `[env]`), so drift fails with NU1004 and a changed package
with NU1403. `scripts/mise run restore:update` is the one task that rewrites the locks: run it after changing a
`PackageReference` or a version in `Directory.Packages.props` and commit the locks with the change. Plain `dotnet`
outside mise is not locked and updates the files itself. The locks list `osx-arm64;osx-x64;win-x64;win-arm64;linux-x64;linux-arm64`
(`RuntimeIdentifiers` in `Directory.Build.props`); because a `-r` restore changes the project's RID list, the package
tasks restore once without `-r` (with `SelfContained` and `PublishReadyToRun`, which also fetches runtime, ILCompiler
and Crossgen packs) and publish with `--no-restore`. Do the same for any new `-r` publish.

Excluded from locking (`RestorePackagesWithLockFile=false`, reason in the project file): `Tereditor.Android` and
`Tereditor.Browser`, whose restores resolve workload packs and per-RID runtime packs from the installed workload
manifest. `benchmarks/` and any project outside `Tereditor.slnx` are locked too if restored; do not commit stray locks
you did not mean to.

Avalonia is pinned to the release 12.2.1 from nuget.org (`AvaloniaVersion` in `Directory.Packages.props`), the first
release with the list auto-scroll fix (#23038, merged as AvaloniaUI/Avalonia#23047), the unreadable-font fix (#22973)
and the Mono AOT fix (#22968). Every Avalonia package uses that one version. Builds from Avalonia's nightly or pull request feeds
document no retention: a dropped build breaks every restore without a filled package cache.

Audit: `NuGetAudit` covers all packages, transitive included, at moderate severity and above. Advisories (NU1901 to
NU1904) are warnings in builds, so a new advisory cannot break an unrelated build such as the nightly; the CI `build`
job runs `scripts/mise run audit`, which restores with them as errors. To resolve one, bump the package and run
`restore:update`.

`RestoreZigDeps(zig)` (`lib/Native.cs`) restores every Zig package a native build fetches (GitHub, Ghostty's
deps.files.ghostty.org and Codeberg) into Zig's global cache before every native Ghostty build. Zig's own HTTP client gets
connection resets through some proxies (cloud sessions) that curl and .NET pass through, so Zig must not fetch them itself.
The restore has two sources, in this order. 1. A mirror archive pinned by SHA-256 in `zig-deps.lock`: a release asset of this
repository (tag `zig-deps-<hash of the package list>`), one `p/<hash>.tar.gz` per package. 2. For each package still absent
(no archive published yet, a corrupt archive, a package added since), the upstream URL in the lock: .NET downloads it and
Zig imports it through a throwaway project that points at a loopback server, so Zig itself checks the package hash and writes
its cache entry. Packages fetched as Git repositories (`git+https`) are left to Zig. Only absent packages are restored, so a
warm cache needs no network. If a package cannot be had, the build fails with the package and URL named. A lock that names an
asset that is not published yet therefore still works, at the price of downloading from upstream.
After changing a Ghostty pin run `scripts/mise run zig-deps:mirror` on macOS (builds the view and the VT library) or Linux
(the VT library) with a network Zig can use; it measures the packages from a real build into `.bench/zig-deps` and rewrites the
lock. Publish the asset it prints a command for, then commit the lock. The `--zig-deps` check mode fails when the lock is stale.
The archive holds the packages of the host that measured it; a package of another platform's build that it lacks is
downloaded from upstream.

`browser-assets.cs` (the browser project's `StageBrowserAssets` target, rerun when `pnpm-lock.yaml`, the PDFium pin or a license changes) stages the browser renderer assets, fonts and licenses into
`src/Tereditor.Browser/wwwroot/vendor`.

## Android

mise installs the pinned Android SDK from `mise.android.toml`, and `scripts/tool android-sdk` prints it. The task installs
the SDK packages it needs into it on first use. It writes the pinned license hash from `scripts/tasks/android.cs`
first, so sdkmanager never asks. A set `ANDROID_HOME` names another SDK, used as it is. The JDK is provisioned like the .NET SDK: mise installs the pinned Temurin 21
from `mise.toml` on first use and `scripts/tool jdk` prints it (on macOS, at the bundle's `Contents/Home`; Windows has no pin, see `mise.toml`); Merman's per-ABI `libTereditorMermaid.so` is built from source by `scripts/build-merman.cs` with the pinned NDK and
Rust (Merman 0.11's Android archive has no C ABI library). The APK's `versionCode` is 1; set
`TEREDITOR_ANDROID_VERSION_CODE` for another one, as the nightly does (below). A
`JAVA_HOME` in the environment, when set, names another JDK 17 or 21 instead. The task installs the .NET
Android workload when missing and the pinned NDK.

| Command | Purpose and output |
| --- | --- |
| `scripts/mise run android build` | Build the client; this is the default mode. Configuration defaults to Debug and can be set with `TEREDITOR_CONFIGURATION`. |
| `scripts/mise run android run` | Build, install on the connected device/emulator with adb, and launch `dev.thinkrail.tereditor`. |
| `scripts/mise run android install` | Rebuild the Release package (MSBuild skips unchanged work) and install it on the connected device; refuses when none or more than one is connected. |
| `scripts/mise run package:android` | Build Release and copy the signed package to `artifacts/android/tereditor.apk`. |

Set `TEREDITOR_ANDROID_KEYSTORE`, `TEREDITOR_ANDROID_KEY_ALIAS` and
`TEREDITOR_ANDROID_KEY_PASSWORD` to sign with your own keystore. The password is
used for both the store and key. Without these settings, the package uses the
machine's debug key.

The nightly signs with one key (the `ANDROID_SIGNING_KEY` secret, certificate `signing/android-cert.pem`), so each night's
package installs over the last. Replacing that key breaks updating from every earlier package. Its `versionCode` is the
minutes since the Unix epoch when the `apk` job runs, because F-Droid clients offer an update only when the code goes up.
"Re-run failed jobs" that skips `apk` publishes that run's earlier APK, whose code is lower than one published since. Use
"Re-run all jobs" instead.

## Packaging and checks

Every desktop package carries the plugin runner, which runs external plugins in Developer Mode, in a folder `plugin-runner`
beside the app (in `Contents/Resources` of the macOS bundle, in `client` of the Windows zip, whose standalone host uses the
same one). It is published for the package's platform only, self-contained and untrimmed, so it starts on its own .NET 11
runtime and needs nothing installed (`PublishPluginRunner` in `lib/Tasks.cs`). The folder is also the plugin SDK: a plugin's
project imports `Tereditor.Plugin.props` there. On Linux it also holds
`tereditor-confine`, a small C program that applies the plugin sandbox. The runner's project builds it: with `cc` for a source
build, with the pinned zig for a package, against glibc 2.31 (the MSBuild
property `TereditorLinuxCc` names another compiler). The headless archives and image have no runner.

```sh
scripts/mise run package:macos        # defaults to osx-arm64; osx-x64 as an argument
scripts/mise run check:packaged
scripts/mise run dmg
```

`package:macos` publishes the Release UI and host as NativeAOT binaries into `artifacts/ui` and
`artifacts/host`, with self-contained ReadyToRun checks in `artifacts/checks` for staging beside the shipped UI. It also assembles and
ad-hoc signs `artifacts/tereditor.app`, the runner's programs and libraries first, and verifies it with `codesign --verify --deep --strict`. Publishing removes the previous outputs and app bundle,
so stop any app using that bundle before replacing it.

`check:packaged [-- check arguments...]` requires the published app and checks, and the .NET SDK for the sample.
It stages a copy under `.bench`, sets the variables that make the gate check and run the shipped NativeAOT binaries
(`--packaged` runs only that), builds the Hello sample outside the checkout against the package's plugin SDK, runs it in the
shipped host with no .NET to find (`tests/Tereditor.Checks/PackagedPlugins.cs`), forwards arguments to the checks executable, and cleans the staging directory on exit.
For example:

```sh
scripts/mise run check:packaged -- --terminals
```

`scripts\mise.cmd run package:windows -- -RuntimeIdentifier win-x64|win-arm64` (on Windows) publishes the
NativeAOT client and host and the self-contained checks to `artifacts/windows` (x64, default) or `artifacts/windows-arm64`
and packages `artifacts/tereditor-<rid>.zip`. Build the ARM64 package on a Windows ARM64 machine: the
SDK, Zig compiler and native cache (`obj/native/<rid>`) follow the host and runtime identifier. NativeAOT links with
Visual Studio's C++ build tools for the target architecture.
`scripts\mise.cmd run check:packaged -- -RuntimeIdentifier <rid> --windows` runs the packaged Windows gate.

`scripts/mise run package:linux [linux-arm64]` (on Linux of the same architecture; x64 by default) builds, publishes the
NativeAOT client (linked by the host's clang, so it needs a Linux host of the target architecture; CI uses Ubuntu 22.04, glibc 2.35) and the checks to `artifacts/linux` and packs the client into
`artifacts/tereditor-linux-x64.AppImage` (`tereditor-linux-arm64.AppImage` for `linux-arm64`, with the aarch64 appimagetool and runtime): an `AppDir` (`AppRun`, a desktop file, the
icon, the client under `usr/lib/tereditor`) written as a squashfs image behind the pinned type 2 runtime by the pinned appimagetool
(`scripts/tool` installs both from checksummed releases). Neither FUSE nor a display is needed to build it. On another host
`TEREDITOR_APPDIR_ONLY=1 scripts/mise run package:linux [linux-arm64]` publishes the Linux client only on a Linux host of the same architecture, and stops at
`artifacts/linux/AppDir`. `scripts/mise run check:packaged -- --linux` unpacks the image with the runtime's own
`--appimage-extract` (the image for the host's architecture), stages the checks beside a copy of that payload and runs the Linux gate. See [Linux](https://commandertvis.github.io/tereditor/docs/#install-linux).

`dmg [output-path]` requires macOS and the existing app bundle. It creates a
compressed disk image with an Applications shortcut, defaulting to
`artifacts/tereditor.dmg`; it replaces an existing image at the chosen path. The image's Finder window
layout is the committed `scripts/dmg/DS_Store`, copied in with `hdiutil` and system tools only: no Python and no
Finder. After changing the layout in `scripts/dmg/settings.py`, regenerate it with
`uv run --script scripts/dmg/layout.py` (uv from your machine; it runs dmgbuild once). The background is drawn by
`uv run --script scripts/dmg/background.py`.

`check:terminal` builds the native Ghostty bridge and a macOS
shell/Metal probe at `.bench/terminal-check`, then runs the probe. It requires
the macOS native build tools and a graphical session. It is separate from the
managed check suite.

For source checks, use the checkout-local SDK:

```sh
dotnet run --project tests/Tereditor.Checks -c Release -- --terminals
```

The available focused modes and verification rules are documented in
[AGENTS.md](../AGENTS.md).

## Development helpers

| File | Invocation and purpose |
| --- | --- |
| `generate-rpc.cs` | `scripts/mise run rpc` (`dotnet run --file scripts/generate-rpc.cs`) regenerates `src/Tereditor.Host.Protocol/RpcServices.Generated.cs` and `src/Tereditor.Host.Remote/RpcDispatch.Generated.cs` (with its list of unary routes, which a stopping listener lets finish) from `*Contract.cs`, and a protobuf payload codec per codec root from every `[ProtoContract]` class in that project: `src/Tereditor.Host.Protocol/RpcCodec.Generated.cs` and the plugin channel's `src/Tereditor.Plugins.Isolation/IsoCodec.Generated.cs`. It stops with an error on a member declaration or type it cannot encode. It edits tracked source; review and format the generated diff, then run the `--rpc-codec` check. |
| `flaky-compare.cs` | `dotnet run --file scripts/flaky-compare.cs -- <dir> [expected-runs]` reads the TRX files of several runs of the checks (one `run-<n>[-seed-<s>]` subdirectory each, as `.github/workflows/flaky.yml` collects them), prints and appends to `$GITHUB_STEP_SUMMARY` the cases whose outcome differs between runs, and exits 1 for flake candidates, a case failing in every run, or a shard that finished fewer runs than expected (the summary says how many each shard finished; a case with no result in a run was not run there and is not compared); 2 with fewer than two runs. No packages. The `--results-selftest` check runs it on fixtures. |
| `pin-dotnet-sdk.cs` | `dotnet run --file scripts/pin-dotnet-sdk.cs -- <sdk versions> [--rids ...]` downloads each .NET SDK archive named in the official release metadata, requires the publisher's SHA-512 to match, deletes the download and prints the `ManagedRuntimes` pin entries with our SHA-256. Paste the reviewed output into `ManagedRuntimes.cs`. |
| `host-link.cs` | `dotnet run --file scripts/host-link.cs` prints the connection URI and QR code using `TEREDITOR_TOKEN`, `TEREDITOR_PORT` and optional `TEREDITOR_CONNECT_HOST`. Used by the `host` task; restores QRCoder as a file-based app dependency, locked in its own `host-link.packages.lock.json` (refreshed by `restore:update`) because `scripts/packages.lock.json` is shared by the other file-based scripts. |
| `benchmark.cs` | `dotnet run --file scripts/benchmark.cs -- [embedded\|remote] [rounds] [workspace]` measures published app startup and process-tree RSS. Defaults: embedded, 10 rounds, current directory. Requires macOS, AC power, clang and published artifacts; run only when measurement is requested. Writes `.bench/results-<mode>-<timestamp>.json` and compiles the helper below. |
| `window-probe.m` | Native CoreGraphics helper compiled by the benchmark as `.bench/window-probe`; reports when CoreGraphics first lists a normal window at least 300 × 200 for a process ID. Not a standalone build/launch entry point. |

Keep `.bench` scratch outputs disposable; record needed evidence in the status
documents and remove scratch files when the task finishes.

For repeatable macOS startup and physical-footprint measurements, use the [.NET performance toolkit](../performance/README.md). The older `benchmark.cs` measures RSS with a different sampling anchor and should not be mixed into those reports.

### Native FSEvents hygiene (macOS)

`scripts/mise run check:fsevents` builds Release, then runs real Blueprint repeated reads, RPC
reconnects and real Git-host teardown (including metadata/refs watchers) under a test-only FSEventStream interposer. `--no-build` reuses built checks.
It proves interception first and fails if stream allocations grow or do not return to baseline.
Generated native code and fixtures are scoped to the subprocess scratch tree and cleaned on exit;
no injection is applied to a user app.

To watch a running host, use `dotnet-counters monitor --process-id <pid> --counters tereditor-WorkspaceWatchers`, or
`dotnet-trace collect --process-id <pid> --providers tereditor-WorkspaceWatchers`. The counters show managed watchers of
one process, not native streams. A pre-warmed workspace has watchers and no subscription; that is no leak.

### Headless language MCP and real-project validation

Set `TEREDITOR_HEADLESS_MCP=1` with the standalone host's existing root, state,
bind/port and token environment variables to enable bearer-authenticated POST
`/mcp` without a terminal or graphical app. The production language tools are
available; license acceptance is not. See
[`tests/Tereditor.Language.Integration/README.md`](../tests/Tereditor.Language.Integration/README.md)
for direct launch instructions and the explicitly opt-in, pinned-project tool-call
matrix, which `scripts/mise run lsp:integration -- --all` (or `--server <id>`) runs. Expensive real-server scenarios are excluded from the full check suite.

The explicit headless MCP host also exposes the tools of the enabled plugins for its fixed workspace,
including Air Context's context_search, context_status and context_index. Enablement and vendor terms must first be
handled by the actual user in the Air Context pane; agent tools cannot enable or
accept them. --context and --context-ui run synthetic provisioning/runtime/transport/
UI fixtures without a JetBrains account or cloud indexing. The checks program itself plays the fake
command and MCP server; no expensive real-provider corpus joins the gate.
A real authenticated Context smoke test remains a separate, user-authorized action.

### Android embedded Tailscale

`dotnet run --file scripts/build-tailscale-android.cs -- [arm64-v8a|x86_64]` builds the app-private
userspace node using checksum-pinned Go and the checkout's Android NDK. It stages
`libTereditorTailscale.so` and dependency licenses under `src/Tereditor.Android/obj/tailscale/<abi>`.
The Android build invokes it for both packaged ABIs. The NDK is the one `scripts/tool android-ndk` prints. See the [bridge README](../src/Tereditor.Android/Tailscale.Native/README.md)
for its ABI and native tests; no system Go installation or separate Android VPN app is required.

### Browser Tailscale node

`dotnet run --file scripts/build-tailscale-wasm.cs` (`scripts/mise run tailscale:wasm`) builds `src/Tereditor.Browser/Tailscale.Wasm` for
js/wasm with the shared pinned Go and stages it under `src/Tereditor.Browser/obj/tailscale-wasm`; the browser build
runs it and deploys the result under `tailscale/` in the bundle. It writes the Brotli sidecar itself. See the [bridge README](../src/Tereditor.Browser/Tailscale.Wasm/README.md).

### Headscale connectivity check

`dotnet run --file scripts/build-headscale-test.cs` provisions what `--headscale` needs under `$TEREDITOR_CACHE_DIR/headscale-test`:
the checksum-pinned Headscale v0.29.5 release for this platform (macOS or Linux, arm64 or x64), the
`tsforward` userspace node and a desktop build of the embedded Tailscale library. The Go toolchain comes
from `scripts/tailscale-go.cs`, which the Android build shares. Then
`dotnet run --project tests/Tereditor.Checks -c Release -- --headscale` runs the slow check.
