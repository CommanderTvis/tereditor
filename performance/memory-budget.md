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
Two drawables and no window layer stay closed. Every GPU lever below is built behind an environment variable, so one Mac
run can price each (`scripts/README.md`, "Memory switches"; `scripts/mise run memory-footprint` prints the table). All
were off by default on 2026-12-02; since 2026-12-08 the idle GPU purge is on (see the 2026-12-08 section).

| Lever | Switch | Evidence | Expected saving | Risk to watch |
| --- | --- | --- | --- | --- |
| Smaller Skia GPU budget | `TEREDITOR_MEMORY_SKIA_GPU_MB` | Avalonia's Metal context takes `SkiaOptions.MaxGpuResourceSizeBytes` (read from the decompiled `SkiaMetalGpu`). | 28.1 to 16 MB: at most 12 MB; to 8 MB: at most 20 MB (estimated, only if the cache is full). | Re-uploads while scrolling. |
| Idle GPU purge (on by default at 30 s since 2026-12-08; `off` turns it off) | `TEREDITOR_MEMORY_GPU_PURGE_SECONDS` | Avalonia.Skia never purges Skia's cache (no purge call in the assembly), so textures of closed or hidden content stay until the budget pushes them out. The purge runs with the idle trim, on the render thread. | Part of the budgeted cache when idle: up to the 28 MB pool, overlapping the budget lever (estimated). | One slower frame when coming back. |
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
each agent plugin's `AgentWatch` (Claude Code, Codex, Pi and omp construct one each, and they do not share a snapshot: see Long-day soak), a 1 s UI lag probe, a 3 s folder
sweep and terminal memory guard. The 16 lock contentions a second and the 100 % CPU at 2 min 38 s were not explained.

## Long-day soak (2026-12-03)

The Mac reading: 1335 MB footprint after 16 h 22 min at 87 % CPU, with VM_ALLOCATE (untagged) 712 MB, owned unmapped
graphics 272 MB and MALLOC_SMALL 155 MB; the managed heap seemed to grow from about 190 to 700 MB over a day. The headless
`--memory-soak` (`scripts/README.md`, "Memory soak") replays such a day in rounds on a Linux VM. Each round switches
workspaces and projects, streams four fake agent terminals and closes them, runs a 12-turn chat with tool calls and closes
it, opens and closes six files, a diff and Settings, and refreshes the Agent and Forge panes. A Claude Code terminal, a Codex
terminal and one chat stay open and get more output and turns every round. The heap is read after three full GCs and a
compacting one.

| Build | Heap after round 1 | Round 10 | Round 30 | Growth a round |
| --- | --- | --- | --- | --- |
| Before | 55.0 MB | 141.7 MB | 299.1 MB | 8.4 MB |
| Closed dialog cards free their window | 48.1 MB | 126.8 MB | not run | 8.7 MB (rounds 1 to 10; before: 9.6) |
| Closed tabs forget their tab tails | 50.2 MB | 120.5 MB | not run | 7.8 MB (rounds 1 to 10) |
| Environment chips subscribe only while shown | 51.4 MB | 122.7 MB | not run | 7.9 MB (rounds 1 to 10) |
| The three together | 47.4 MB | 100.0 MB | 217.5 MB | 5.9 MB |
| And closed Claude Code chats leave the host | 42.6 MB | 56.5 MB | 89.7 MB | 1.6 MB |
| Final build (also the progress bar fix) | 47.4 MB | 58.7 MB | 91.1 MB | 1.5 MB |

What each leak kept, from `dotnet-gcdump` diffs and `dotnet-dump gcroot`:

- Tab tails: rebuilding one dock group (a tab closing, a title change) left every tab's tail in the window's map, and each
  tail kept the old strip with all its tabs, menus, progress strips, bell and failed marks. Only a full layout rebuild (a
  workspace switch) cleared them, which is why the soak's switch phase gave memory back. Biggest in the documents phase.
- Environment chips: the chips row under a chat or terminal subscribed to the Env plugin's channel when built and never
  let go, so every closed chat view stayed reachable from the plugin runtime.
- Dialog cards: a dialog shown as a card over the window never closed its hidden window, which Avalonia subscribes to
  app-wide input when built; each busy-terminal close confirmation stayed with its card.
- Claude Code chats: closing a chat ended its process but kept the session with every item (tool inputs as JSON,
  outputs as strings) for the app's life. Most of the remaining growth; Pi and ACP chats already dropped theirs.

The gate case `memory-leaks` holds the first three to counts; `--claude-chat-host` checks the fourth. The 1.6 MB a round
left is mostly the chat kept open all day (4 turns of 8 tool calls of 2 to 32 KB each round), which is by design, plus
Avalonia's style and composition objects of that chat's rows. Phase sums are not a reliable split: objects released late
(on the next layout pass or dispatcher turn) are credited to the next phase, so a phase can show negative growth.

Idle minute after 30 rounds (two agent terminals and one chat open, all quiet), final build: 0.6 % of one core.
Thread-pool workers 140 ms a minute, the two PTY readers 70 ms, the UI thread 20 ms; 6 thread-pool items a second;
55 MB a minute allocated, mostly char arrays, strings and regex matches from the process polls below; one dispatcher
timer (the Files panel's 15 s refresh). After 3 rounds the same minute took 0.9 %, so idle work does not grow with the
length of the day. (An earlier version of the soak pumped the dispatcher in 10 ms slices and counted its own timer
callbacks: about 92 items a second and 2 to 3 % of a core. That was the harness, not the app.) The four agent watchers
(Claude Code, Codex, Pi, omp) each start their own `ps -A` every 2.5 s while a terminal is open: 96 launches a minute,
about 100 with the Processes table. They do not share a snapshot; that costs `ps` its own CPU and the app little.

The one idle CPU sink found: a terminal left in indeterminate progress (`OSC 9;4;3`, sent by a program that never clears
it; agent terminals drop it). Its tab's progress strip bounced for good on a 33 ms timer, so the compositor rendered the
whole window 30 times a second. Headless, after 30 rounds: 35.6 % of a core (5.8 s of UI thread and 1.2 s of
background GC in 20 s; a 3-round run: 41.9 %), against 0.6 % once the strip rests. A `dotnet-trace` sample puts the UI
thread's time in `DefaultRenderLoop.TimerTick`, `ServerCompositionTarget.Render` and the full-window blit. Fixed: a
report that stays the same bounces for 30 s, then the segment rests mid-track. On the Mac the same loop drives Metal
and a Retina-sized window, so this is the leading candidate for the 87 %, but it is not confirmed: whether the user's
session had such a terminal is unknown.

Not explained, and not measurable here: the rest of the 87 % if that was not the cause, and most of the 1335 MB.
Headless runs have no Metal, Ghostty renderer or real compositor surface, so render CPU, owned graphics memory
(272 MB) and native mmap inside VM_ALLOCATE are unchecked. The managed leaks found grew the heap by about 8 MB a round
of this workload; whether the Mac's 500 MB of heap growth came from them depends on how many tabs, chats and
confirmations a real day closes, which only a Mac run with the fixes can tell. Also seen and left alone: Svg.Skia's text
caches gain about 3 KB a round (840 entries over 28 rounds). Next on the Mac: `sample <pid> 10` (or an Instruments time
profile) during the high-CPU idle, checking every tab for a bouncing bar first, and `footprint` after a day with these
fixes.

## 2026-12-08: 680 MB after 83 minutes, and the 4 MB graphics regions

The Mac reading (instrumented NativeAOT, 3024x1898 window, one terminal shown): footprint 680 MB, peak 754 MB (1.18 GB
seen once in Activity Monitor, not captured). Owned unmapped graphics about 245 MB, up from 211 MB in 113 regions on
2026-12-01: 41 regions of exactly 4096K (164 MB), 1530 of 32K (48 MB) and the window layer (22.8 MB). IOSurface 99 MB:
three drawables at 22.2 MB and three Ghostty targets of 1552x1820 at 10.9 MB. GC committed 208 MB (gen2 116 with 37 free,
LOH 68 with 17 free).

The hypothesis that hidden terminals keep Ghostty's glyph atlases is not confirmed by the code. Read from the pinned
Ghostty (`GHOSTTY_VIEW_COMMIT`) with this repo's patches applied:

- Occluding a surface already frees its whole swap chain at once (`setVisible(false)` calls `releaseGpuResources`):
  render targets, the three per-frame copies of both atlases (grayscale R8 and color BGRA, sized as the shared font
  atlas, which starts at 512 and doubles) and the cell and uniform buffers. Images (kitty graphics) stay, by design.
- A rebuilt swap chain always comes with full-size targets, and the IOSurface reading shows targets for the one shown
  terminal only. So "large atlases but no targets" is not a state the code reaches, and hidden surfaces most likely held
  nothing on 2026-12-08.
- Atlases use shared storage (unified memory), and 4096K fits other textures as well: a 2048x2048 R8 atlas, a 1024x1024
  BGRA atlas, a 1024x1024 BGRA Skia scratch layer (the approximate fit of any layer side from 513 to 1024 px) or a Skia
  A8 glyph atlas page.

Two paths could still give a hidden surface GPU memory. Both are closed now: the layer's
display callback rebuilt a released swap chain on any bounds change whatever the visibility, and a view built for a tab
never shown drew at its default 640x360 points. A display-callback rebuild draws one frame: one pane-sized target
(11.3 MB at this window size) and one atlas pair (8 MB at 2048 grayscale and 1024 color), about 19 MB. A never-shown
view draws at 1280x720 px: targets of 3.7 MB, up to about 11 MB, plus up to three atlas pairs (24 MB). Whether any
surface was in either state is unknown; most likely none was in the measured state (the IOSurface reading shows no hidden
targets), so the expected saving there is 0 MB, and at most the 164 MB of 4 MB regions if they were such surfaces
(estimated).

Who allocates the 32K regions is not answered by the code. Ghostty holds 12 buffers per surface with a swap chain (three
frames of uniforms, cells, backgrounds and background image), so at most a few dozen, not 1530. Skia's vertex and index
pools use 32 KiB blocks by default; that is a candidate, not a finding. The new counters decide it.

### What the counters showed and what changed

The `Tereditor-Memory` probe values read 0 for two reasons visible in the code. A probe-fed counter returned the
previous probe's value, so the first sample after attaching was always 0, and a 12 s capture at 5 s has only two
samples. The Ghostty counts walked the visual trees, so detached hidden tabs were never counted. Now Ghostty's numbers
come from a registry of live views and from native totals that each renderer publishes after every draw, reclaim and
release (`ghostty-atlas`, `ghostty-buffers`, `ghostty-targets`, `ghostty-swap-chains`); the Skia probe runs as soon as the
provider is enabled, posts at normal priority, and its values read NaN until it has drawn once (`skia-probes`). Skia's
memory is split into textures and buffers, with counts of textures of exactly 4 MiB and buffers of exactly 32 KiB to set
against footprint's regions. Whether the old probe also failed to draw on the Mac is not known: headless, it draws in a
workbench window (`--memory-switches`), but headless Skia has no GPU context.

### Next savings, with expected MB

| Lever | State | Expected saving | Evidence |
| --- | --- | --- | --- |
| Hidden or never-shown terminals hold no swap chain | Built | Most likely 0 MB in the measured state; about 19 MB per display-callback rebuild, up to about 35 MB per never-shown view | Estimated from code; only a Mac run says whether any surface was affected. |
| Idle GPU purge on by default (30 s) | Built, `off` turns it off | Up to the 28 MB Skia budget after an idle period, 0 while in use | Estimated. The purge runs only with the idle trim, on the render thread; risk is one slower frame on return. |
| Resume ring grows with output | Built | Up to about 1 MB per open terminal that printed under 1 MB; 0 for agent terminals that stream more | Measured on Linux: the soak's open terminals stream, so replay stayed 2.3 MB and the heap moved about 1 MB (noise). |
| `ConserveMemory` 5 to 7 | Not changed | None measured | Linux soak, 6 rounds each: committed after the round-6 phases averaged about 123 MB both ways. The soak forces full GCs, so it cannot show steady-state fragmentation; the Mac's 54 MB of free space between trims is the target only a Mac run can price. |
| Skia GPU budget 16 MB | Not changed | At most 12 MB | Estimated. Off by default because its risk (re-upload stutter while scrolling) cannot be checked without a Mac. |
| Overlay curtains | Not changed | Inside the same 28 MB pool | A wrong-colored band cannot be checked here. |
| Chat tool payloads on disk, one copy per document | Not built | At most 8.2 MB per chat tab; under 2 MB for ten documents | Measured and estimated earlier (above); both touch chat replay or the editor. |

The GPU levers share Skia's one 28 MB pool, so their savings do not add up. Without the 4 MB regions being terminals, these
changes do not reach 300 to 350 MB: the unattributed graphics memory (about 164 MB of 4 MB regions and 48 MB of 32K
regions) is the part to find, and the counters above are built to find it.

### What only a Mac run can verify

Nothing on the GPU side was compiled or run here: the patched Ghostty passed `zig ast-check` and the new Zig unit test,
and the patches apply in the recipe's order on a fresh checkout, but neither the Metal build nor the Objective-C wrapper
was compiled. On the Mac:

1. `scripts/mise run instrumented-native`, same profile, several terminals in different workspaces, one shown.
2. Record at least 30 s of counters after 7 minutes (`--duration 00:00:30`), then `footprint` and `vmmap -summary`.
3. Check `ghostty-swap-chains` equals `ghostty-visible`, and set `ghostty-atlas` against the 4096K regions.
4. Set `skia-gpu-4mb-textures` and `skia-gpu-32k-buffers` against footprint's 4096K and 32K region counts.
5. Close hidden terminal tabs one at a time and count the 4096K regions after each; then A/B the Metal and Skia terminal
   renderers.

## What the 17 h Mac session kept (2026-12-29)

The Mac figures are the user's: footprint 1207 MB, committed 575 MB, live 330 MB. Everything below was measured on Linux with
`--memory-soak 8`, before and after, one run each. Heaps are after full collections.

| Measure | Before | After |
| --- | ---: | ---: |
| Live heap after round 8 | 59.0 MB | 45.5 MB |
| Committed after round 8 | 81.8 MB | 62.6 MB |
| Strings in the end dump | 17.7 MB | 11.2 MB |
| Byte arrays in the end dump | 8.0 MB | 6.0 MB |
| Terminal replay and resume buffers | 2.3 MB | 0.3 MB |
| Settings controls alive after closing it (`--memory-leaks`) | 3395 of 3646 | 0 |

- Settings: `Grid.touch-projects :is(Control)` made every control listen to its ancestors' classes. A `Viewbox` inside a
  check box never detaches its inner container's styles, so one check box kept the whole page it was on. The style repeated an
  inherited property and is gone. The Bedrock and Vertex views also watched their settings for life. Never add a style whose
  target is any control and whose ancestor is matched by a class.
- Claude Code usage: 64 messages per transcript keep their own record and the rest are one sum. The Mac had 125,600 records.
- Terminals: only a client that can reconnect (over the network) makes the host keep the 1 MB resume ring.
- Chat: whole outputs over 16 KB are held compressed, script logs and values are cut at 16 KB and fetched on demand, sent
  images that came from a file are read again on recall, and pasted ones share 16 MB instead of 64 MB.

The soak still grows about 0.8 MB a round. Most of that is the chat it keeps open: tool rows hold up to 16 KB of output each.
Find in chat searches that text, so a lower limit would make Find miss more.

`ConserveMemory` was tried on a synthetic heap (about 240 MB live, random replacement of small objects, strings and large
buffers, no forced collections, 25 s, two runs each):

| Value | Average committed | Blocking full collections, longest |
| --- | ---: | --- |
| 5 (shipped) | 538 MB | none |
| 6 | 456 MB | 1, 433 to 488 ms |
| 7 | 379 MB | 3, 689 to 698 ms |

6 and 7 buy memory with half-second freezes, so 5 stays. The compaction `IdleMemoryTrim` already runs brought every value back to
the live size (237 to 241 MB) in 0.5 to 0.6 s, when nobody is typing. How much of the Mac's 245 MB goes away with less garbage
from the changes above is for the next Mac run to say.

## The next Mac measurement

The app now draws every terminal with Skia, so the Metal numbers above describe the renderer it no longer starts, and the
`ghostty-*` counters are gone. `terminal-surfaces` and `terminal-surface-count` report the Skia framebuffers instead.

1. `scripts/mise run instrumented-native` with the same profile and two agent terminals, one streaming.
2. From launch, record the counters (scripts/README.md): `~/.tereditor/diag-tools/dotnet-counters collect --process-id <pid> --refresh-interval 5 --duration 00:08:00 --format json -o memory.json --counters System.Runtime,Tereditor-Memory`.
3. Use the app for 4 minutes, then stop typing and clicking. At 7 minutes (3 minutes without input, so the busy trim has run
   once) run `footprint <pid>` and `vmmap -summary <pid>`.
4. Compare `graphics` with footprint's "Owned physical footprint (unmapped) (graphics)" line (confirms the counter), and
   `skia-gpu-owned` and `terminal-surfaces` with it.
   With `scripts/mise run memory-footprint`, a baseline run and one run per switch give this as one table.
5. A/B the same point with the streaming terminal's tab closed.
6. The gen0 budget follows the CPU cache size, so a Linux run says nothing about it: an A/B with `DOTNET_GCgen0size` set
   (hex bytes) is the test, after confirming that NativeAOT honors the variable (not checked).
