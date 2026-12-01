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
| Owned unmapped (graphics) | 211, 113 regions | Metal private storage. Known parts: Avalonia composites each window into a full-window offscreen layer (`ServerCompositionTarget` takes a layer when the render target neither retains frames nor supports partial presentation; `SkiaMetalRenderTarget` reports neither), 2880x1840x4 = 21.2 MB per window, unbudgeted (`SKSurface.Create(gpu, false, …)`). Skia's budgeted cache, at most 28.1 MB (Avalonia's `SkiaOptions.MaxGpuResourceSizeBytes` default 29 491 200; the app sets none). Scratch layers for opacity masks: every scroll view with clipped content puts a gradient `OpacityMask` on its whole presenter (`QuietScroll`), and every icon is an opacity-masked border; these are budgeted. Ghostty's renderer state per terminal (atlases, buffers; Terminal SPEC: about 35 MB per kept terminal frame with IOSurface). About 140 MB is not attributed. | Read `skia-gpu-owned`, `skia-gpu-budgeted` and `graphics` (`Tereditor-Memory`) to split Skia from the rest. Then: lower the Skia budget; draw scroll curtains as an overlay instead of a mask; drop the window layer. | Budget to 16 MB: at most 12 MB (estimated). Curtains: the scratch layers of large scroll views, unknown until measured. Window layer: 21 MB per window (estimated). | Smaller budget re-uploads glyphs and paths (slower scrolling possible). Overlay curtains need a solid background under each scroll view. The window layer needs an Avalonia.Native change: closed by the user, a decision. None built. |
| VM_ALLOCATE (managed heap and native mmap) | 184 to 216 | GC committed 188 MB: gen2 93.5 (25.7 free), LOH 65.2 (27.5 free), gen0/1 about 4, POH 1.8, so about 111 MB live and 53 MB fragmentation. The rest (about 24 MB) is native mmap, Ghostty's terminal pages likely (unverified). Live set, from code: chat items keep every tool input and the full text of outputs over 16 KB; an open editor document exists 4 to 6 times (UTF-8 cell buffer, `FileDocument.Text`, original, semantic text, TextMate line cache); each terminal holds a 1 MB resume ring plus its replay buffer. | Done: the idle trim now also runs when nobody has typed for 2 min while the app is busy. Done: stored terminal screens load on attach. Done: token usage streams transcripts; one string per tool output; interrupt polls stop throwing. Not built: keep tool payloads on disk; one document copy; lazy resume ring. | Trim on a heap shaped like the Mac's: committed 241 to 102 MB, 102 ms pause (measured, Linux). On the Mac: about 50 to 75 MB of the 188 (estimated from the free space). Stored screens: 1 MB each up to 256 (40 screens: 40 to 0 MB, measured). | The busy trim stalls a streaming terminal once for about 0.1 s, only after 2 min without input, then at most every 10 min: a decision for the user. The refactors not built touch chat replay and the editor. |
| IOSurface | 75 | Three window drawables 2880x1840 at 20.5 MB (61.5) and three Ghostty swap-chain targets 698x1667 at 4.6 MB (13.8, one shown terminal; hidden ones reclaim to 1 after 5 s and 0 after 30 s). | Two drawables (`maximumDrawableCount`). | 20.5 MB (estimated). | Closed by the user; an upstream issue is filed. A decision, not built. |
| MALLOC_SMALL | 53 | 40.5 MB allocated, 12.7 MB fragmented (vmmap zone table). Skia's CPU glyph and resource caches, HarfBuzz, AppKit, Ghostty's VT state. Not attributed further. | Read `skia-font-cache` and `skia-cpu-cache`. `MallocStackLogging` run for the rest. | Unknown. | None. |
| __DATA | 38 | 36.4 MB is the `tereditor` NativeAOT image itself (method tables, statics, preinitialized data; dyld fixups dirty every page). Other images are under 1 MB. | A smaller binary: fewer generic instantiations, builtin plugins loaded as separate images. | Proportional to the image; large work. | Startup and packaging changes. Not built. |
| IOAccelerator (graphics) | 27 to 32 | Mapped Metal buffers: 125 regions of 128 KB and a few of 1 MB (Skia vertex and uniform buffers, Ghostty cell buffers). | None without a per-owner measurement. | Unknown. | None. |
| Other | about 25 | Owned unmapped 12, stacks, metadata, page tables. | None. | None. | None. |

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
2. From launch, record the counters (scripts/README.md): `~/.tereditor/diag-tools/dotnet-counters collect --process-id <pid> --refresh-interval 5 --duration 00:08:00 --format json -o memory.json System.Runtime Tereditor-Memory`.
3. Use the app for 4 minutes, then stop typing and clicking. At 7 minutes (3 minutes without input, so the busy trim has run
   once) run `footprint <pid>` and `vmmap -summary <pid>`.
4. Compare `graphics` with footprint's "Owned physical footprint (unmapped) (graphics)" line (confirms the counter), and
   `skia-gpu-owned` and `ghostty-targets` with it (splits the 211 MB).
5. A/B the same point with Settings › terminal renderer Skia instead of Metal, and with the streaming terminal's tab closed.
6. The gen0 budget follows the CPU cache size, so a Linux run says nothing about it: an A/B with `DOTNET_GCgen0size` set
   (hex bytes) is the test, after confirming that NativeAOT honors the variable (not checked).
