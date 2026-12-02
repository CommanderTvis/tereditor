# macOS memory budget

Where the desktop app's physical footprint goes on an Apple-silicon Mac with a Retina display, and what each part could
give back. Source: one instrumented NativeAOT run on 2026-12-01 (macOS 26.7.3, commit 3ceeec7e8, restored profile, two
agent terminals, one streaming): `footprint` and `vmmap` at 1 min 45 s (643 MB) and later readings down to 612 MB at
5 min 31 s; `dotnet-counters` System.Runtime at about 5 min 20 s. The startup peak (`phys_footprint_peak`) was 2430 MB.

"Measured" means `--memory-workload` on a Linux VM (managed paths only) or the Mac files above; "estimated" means arithmetic
from code. Nothing on the GPU side was measured after a change: a Linux session cannot see Metal or IOSurface memory.

## Settled footprint (about 612 to 643 MB)

| Category | MB | What fills it (evidence) | Lever | Saving | Tradeoff |
| --- | --- | --- | --- | --- | --- |
| Owned unmapped (graphics) | 211, 113 regions | Metal private storage. Known parts: Avalonia composites each window into a full-window offscreen layer (`ServerCompositionTarget` takes a layer when the render target neither retains frames nor supports partial presentation; `SkiaMetalRenderTarget` reports neither), 2880x1840x4 = 21.2 MB per window, unbudgeted (`SKSurface.Create(gpu, false, …)`). Skia's budgeted cache, at most 28.1 MB (Avalonia's `SkiaOptions.MaxGpuResourceSizeBytes` default 29 491 200; the app sets none). Scratch layers for opacity masks: every scroll view with clipped content puts a gradient `OpacityMask` on its whole presenter (`QuietScroll`), and every icon is an opacity-masked border; these are budgeted. Ghostty's renderer state per terminal (atlases, buffers; Terminal SPEC: about 35 MB per kept terminal frame with IOSurface). About 140 MB is not attributed. | Read `skia-gpu-owned`, `skia-gpu-budgeted` and `graphics` (`Tereditor-Memory`) to split Skia from the rest. Then: lower the Skia budget; draw scroll curtains as an overlay instead of a mask; drop the window layer. The first two are switches now (below). | Budget to 16 MB: at most 12 MB (estimated). Curtains: the scratch layers of large scroll views, unknown until measured. Window layer: 21 MB per window (estimated). | Smaller budget re-uploads glyphs and paths (slower scrolling possible). Overlay curtains need a solid background under each scroll view. The window layer needs an Avalonia.Native change: closed by the user, a decision. None built. |
| VM_ALLOCATE (managed heap and native mmap) | 184 to 216 | GC committed 188 MB: gen2 93.5 (25.7 free), LOH 65.2 (27.5 free), gen0/1 about 4, POH 1.8, so about 111 MB live and 53 MB fragmentation. The rest (about 24 MB) is native mmap, Ghostty's terminal pages likely (unverified). Live set, from code: chat items keep every tool input and the full text of outputs over 16 KB; an open editor document exists 4 to 6 times (UTF-8 cell buffer, `FileDocument.Text`, original, semantic text, TextMate line cache); each terminal holds a 1 MB resume ring plus its replay buffer. | Done: the idle trim now also runs when nobody has typed for 2 min while the app is busy. Done: stored terminal screens load on attach. Done: token usage streams transcripts; one string per tool output; interrupt polls stop throwing. Not built: keep tool payloads on disk; one document copy; lazy resume ring. | Trim on a heap shaped like the Mac's: committed 241 to 102 MB, 102 ms pause (measured, Linux). On the Mac: about 50 to 75 MB of the 188 (estimated from the free space). Stored screens: 1 MB each up to 256 (40 screens: 40 to 0 MB, measured). | The busy trim stalls a streaming terminal once for about 0.1 s, only after 2 min without input, then at most every 10 min: a decision for the user. The refactors not built touch chat replay and the editor. |
| IOSurface | 75 | Three window drawables 2880x1840 at 20.5 MB (61.5) and three Ghostty swap-chain targets 698x1667 at 4.6 MB (13.8, one shown terminal; hidden ones reclaim to 1 after 5 s and 0 after 30 s). | Two drawables (`maximumDrawableCount`). | 20.5 MB (estimated). | Closed by the user; an upstream issue is filed. A decision, not built. |
| MALLOC_SMALL | 53 | 40.5 MB allocated, 12.7 MB fragmented (vmmap zone table). Skia's CPU glyph and resource caches, HarfBuzz, AppKit, Ghostty's VT state. Not attributed further. | Read `skia-font-cache` and `skia-cpu-cache`. `MallocStackLogging` run for the rest. | Unknown. | None. |
| __DATA | 38 | 36.4 MB is the `tereditor` NativeAOT image itself (method tables, statics, preinitialized data; dyld fixups dirty every page). Other images are under 1 MB. | A smaller binary: fewer generic instantiations, builtin plugins loaded as separate images. | Proportional to the image; large work. | Startup and packaging changes. Not built. |
| IOAccelerator (graphics) | 27 to 32 | Mapped Metal buffers: 125 regions of 128 KB and a few of 1 MB (Skia vertex and uniform buffers, Ghostty cell buffers). | None without a per-owner measurement. | Unknown. | None. |
| Other | about 25 | Owned unmapped 12, stacks, metadata, page tables. | None. | None. | None. |

## Switchable levers toward 300 to 350 MB (2026-12-02)

The user set the target at 300 to 350 MB settled, from about 540 to 590 MB after two idle minutes (610 to 650 MB in use).
Two drawables and no window layer stay closed. Every GPU lever below is built behind an environment variable, off by
default, so one Mac run can price each (`scripts/README.md`, "Memory switches"; `scripts/mise run memory-footprint`
prints the table). Nothing changed by default: no GPU saving can be proven without a Mac, and the managed levers measured
under the 10 MB bar.

| Lever | Switch | Evidence | Expected saving | Risk to watch |
| --- | --- | --- | --- | --- |
| Smaller Skia GPU budget | `TEREDITOR_MEMORY_SKIA_GPU_MB` | Avalonia's Metal context takes `SkiaOptions.MaxGpuResourceSizeBytes` (read from the decompiled `SkiaMetalGpu`). | 28.1 to 16 MB: at most 12 MB; to 8 MB: at most 20 MB (estimated, only if the cache is full). | Re-uploads while scrolling. |
| Idle GPU purge | `TEREDITOR_MEMORY_GPU_PURGE_SECONDS` | Avalonia.Skia never purges Skia's cache (no purge call in the assembly), so textures of closed or hidden content stay until the budget pushes them out. The purge runs with the idle trim, on the render thread. | Part of the budgeted cache when idle: up to the 28 MB pool, overlapping the budget lever (estimated). | One slower frame when coming back. |
| Overlay curtains | `TEREDITOR_MEMORY_CURTAIN_OVERLAYS` | An opacity mask is `SaveLayer(bounds)`: a scratch texture the size of the viewport. `--memory-switches` shows the overlay draws the mask's pixels over a solid background (largest channel difference 2 or less). | Budgeted, so inside the same 28 MB pool. A 700x900 pt chat list at 2x takes a 1536x2048 layer, 12 MB; two such views fill the pool. A session of terminals only has few or none: read `masked-scroll-views` first. | A wrong-colored band where a background was not found. |
| Smaller Skia CPU cache | `TEREDITOR_MEMORY_SKIA_CPU_MB` | `skia-cpu-cache` reads the use. | Unknown until read (Skia's default limit is 32 MB, from its source, not read on this build). | Slower image redraws. |

Measured or listed headlessly, not built:

- Opacity masks in a headless workbench at 1440x920: 20 masked icons, at most 0.1 MB of layers; the explorer is drawn,
  not a scroll view, so it has no curtain. Curtain masks come from the chat list, Markdown and notebook previews,
  Settings, the changes review and language panels. Icons stay masks: replacing them saves under 1 MB.
- Chat tool payloads on disk: a restored chat tab of 300 tool calls (3.2 MB transcript) retains 8.6 MB on the host,
  0.5 MB with empty payloads, so at most 8.2 MB a tab (2.5 MB per MB of transcript; `--memory-workload`). Under the bar,
  and the measured Mac session had agent terminals, not chat tabs. Not built.
- `dotnet-counters` 10.0 ignores providers given as plain arguments and records only `System.Runtime` (it says
  "--counters is unspecified"), so every command here now passes `--counters System.Runtime,Tereditor-Memory`. Seen on a
  Linux VM with the tool's 10.0.750501 release; the earlier Mac run may have used an older release.
- One text copy per editor document: estimated, not measured. Five copies of a 30 KB file are about 0.3 MB; ten open
  files give back under 2 MB. Not built.
- Hidden surfaces (from code, nothing run): closing a tab disposes its bitmaps (`DocumentCache.DropDocumentContent`); hidden Ghostty views
  release their targets. Kept while hidden, by design and for every workspace until the tab closes: PDF pages (all
  pages at zoom times scale, about 7.8 MB per letter page at 2x), image and image-diff views at full size, Markdown and
  notebook images, and a plugin surface's frame twice (about 41 MB for a full 2x pane, kept in a collapsed phone
  drawer). The Forge avatar cache keeps up to 128 decoded avatars for the process. None was in the measured session;
  releasing them would slow showing the tab again, so none is built.
- The window layer and drawables: nothing reachable without the closed Avalonia.Native changes.

Expected total with every switch on: about 15 to 40 MB below today (estimated), so 500 to 575 MB settled. The switches
draw on one pool (Skia's budgeted cache, 28 MB) plus the CPU cache; they cannot reach 300 to 350 MB alone. The rest
depends on numbers the next run gives: whether `skia-gpu-owned` and `ghostty-targets` explain the 140 MB of
unattributed graphics memory, and how much the busy trim gives back of the 188 MB GC commit (estimated 50 to 75 MB).

## The 200 MB question

The orchestrator's 150 MB (drawables 61.5 + `__DATA` 38 + malloc 53) leaves out two fixed GPU costs: the window's offscreen
layer (21 MB) and the shown terminal's targets (13.8 MB). With those, and with nothing else on screen, about 185 MB is spent
before any managed heap, Skia cache or terminal state. Adding today's live managed set (111 MB), a full Skia budget (28 MB)
and the mapped Metal buffers (about 30 MB) gives about 355 MB.

So 200 MB is not reachable with a Retina window and two agent terminals open under the current constraints. A realistic
floor is 300 to 350 MB after the trim, if the unattributed GPU memory turns out to be Ghostty and Skia working sets. About
250 MB would need all of: two drawables and no window layer (Avalonia.Native changes, about 41 MB), a managed live set near
60 MB (tool payloads on disk, one copy per document), and the unattributed GPU memory found and cut.

## Startup peak (2430 MB)

Not explained by the Mac files. Evidenced candidates, from code: the token usage read held each agent transcript about five
times (bytes, UTF-16 text, lines; fixed); every stored terminal screen was loaded at host start (fixed); chat replay parses
each transcript line into its own string, one chat per task. The new counters `sampled-peak-footprint`, `graphics-at-peak`
and `gc-committed-at-peak` record the makeup of the largest footprint seen every 5 s from launch, so the next run says
whether the peak was managed, graphics or neither.

## CPU while one terminal streams

The counters showed 2 `JsonReaderException` a second: the interrupt poll parsed the empty piece after the transcript's last
newline and the line cut by its 16 KB tail (fixed). Also running all the time, from code: a `ps` snapshot every 2.5 s from
each agent plugin's `AgentWatch` (Claude Code, Codex, Pi and omp construct one each; whether they share a snapshot was not checked), a 1 s UI lag probe, a 3 s folder
sweep and terminal memory guard. The 16 lock contentions a second and the 100 % CPU at 2 min 38 s were not explained.

## The next Mac measurement

1. `scripts/mise run instrumented-native` with the same profile and two agent terminals, one streaming.
2. From launch, record the counters (scripts/README.md): `~/.tereditor/diag-tools/dotnet-counters collect --process-id <pid> --refresh-interval 5 --duration 00:08:00 --format json -o memory.json --counters System.Runtime,Tereditor-Memory`.
3. Use the app for 4 minutes, then stop typing and clicking. At 7 minutes (3 minutes without input, so the busy trim has run
   once) run `footprint <pid>` and `vmmap -summary <pid>`.
4. Compare `graphics` with footprint's "Owned physical footprint (unmapped) (graphics)" line (confirms the counter), and
   `skia-gpu-owned` and `ghostty-targets` with it (splits the 211 MB).
   With `scripts/mise run memory-footprint`, a baseline run and one run per switch give this as one table.
5. A/B the same point with Settings › terminal renderer Skia instead of Metal, and with the streaming terminal's tab closed.
6. The gen0 budget follows the CPU cache size, so a Linux run says nothing about it: an A/B with `DOTNET_GCgen0size` set
   (hex bytes) is the test, after confirming that NativeAOT honors the variable (not checked).
