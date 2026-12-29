# Ghostty.Avalonia

Avalonia terminal controls with three rendering paths, independent of tereditor.
The project contains its managed controls, native bridges, pinned build script
and Ghostty license. It references no tereditor project.

| Control | Rendering | Process ownership |
| --- | --- | --- |
| `GhosttyView` | Ghostty's AppKit view and Metal renderer, hosted by `NativeControlHost` | Ghostty starts the configured child, or the caller supplies external I/O |
| `GhosttyTextureView` | Ghostty's Metal output sampled directly by Avalonia's Skia compositor; no hosted native view | Ghostty starts the configured child, or the caller supplies external I/O |
| `GhosttySkiaView` | libghostty-vt cells and cursor recorded into Skia pictures, composed by Avalonia | The caller supplies output, consumes input and resizes its PTY |

Both native libraries build on macOS, on the target architecture; the VT library
behind the Skia control also builds for Windows x64 and ARM64 and Linux x64 and ARM64, and cross-builds for Android.
The Skia control uses Avalonia input, selection and clipboard APIs and participates
in normal Avalonia clipping and overlays. The native view draws above Avalonia
content. Skia rendering uses Avalonia's chosen Skia backend.

## Build and reuse

Windows invokes `scripts/build-ghostty-windows.cs` and produces `GhosttyAvaloniaVt.dll` from the
same pinned VT source using Zig 0.17.1. Only `GhosttySkiaView` is supported there;
clipboard writes use the Avalonia callback. The build needs Git and
Windows' tar, and downloads its compiler and source into the machine-wide cache described below. When reusing the
directory outside tereditor, also copy `scripts/lib/Native.cs` and `scripts/lib/Tasks.cs`
to the matching relative location for the recipes' download and locking helpers.

Linux invokes `scripts/build-ghostty-linux.cs linux-x64` or `linux-arm64`, which builds the same pinned VT source with Zig 0.17.1 for `x86_64-linux-gnu.2.31` or `aarch64-linux-gnu.2.31` from
any macOS or Linux host and links `libGhosttyAvaloniaVt.so` (stripped, exporting only `gav_*`; it needs libc only). Only
`GhosttySkiaView` is supported there, with the Avalonia clipboard callback as on Windows.

Copy this directory into an Avalonia application and add a project reference to
`Ghostty.Avalonia.csproj`. It supplies .NET 11 settings and default dependency
versions when the application does not use central package management. With
central package management, add Avalonia 12.2.0, Avalonia.Skia 12.2.0,
SkiaSharp 4.156.3 and HarfBuzzSharp 14.4.0.103 to the application's package versions.

Build on macOS with Xcode command line tools, Git and curl. The script downloads pinned Ghostty
sources and Zig toolchains into a machine-wide cache (`$TEREDITOR_CACHE_DIR/ghostty-avalonia`, default
`~/.cache/tereditor`; Windows `%LOCALAPPDATA%\tereditor\cache`) that every checkout and worktree shares. Each
finished library is kept there under `results/<key>`, the key hashing the pinned commits, Zig version, native sources
and script, and is built beside its final name and renamed into place under one lock, so concurrent builds and
different branches never corrupt or overwrite each other's. The script copies the result into its output directory,
`obj/native` by default (`GhosttyNativeCache`). Libraries and Ghostty's terminfo are copied from there to the consuming
application's output and publish directory. Ghostty's own shell-integration scripts (`share/ghostty`, partly GPL-3.0
as derived from kitty) are not shipped: `ExternalIo.patch` starts Ghostty's children with `shell-integration = none`,
and tereditor's host injects its own scripts.

Every native build (macOS, Linux, Windows, Android, WASM) first restores the Zig packages it fetches (from github.com,
deps.files.ghostty.org and Codeberg) into Zig's global cache with `RestoreZigDeps` in `scripts/lib/Native.cs`, from a mirror
archive pinned by SHA-256 in `scripts/zig-deps.lock`. Zig's own HTTP client fails through some proxies, and the mirror also
keeps CI independent of those hosts. It restores only absent packages; a package the mirror lacks is downloaded from its
upstream URL and checked by Zig. See `scripts/README.md`.
The native view and the VT library are built from the one Ghostty commit
`0fa3d577a5614150ff8e2c152de5fb9d5c6d2dec` (`vt-1.0.0`, the first libghostty-vt release) with the one Zig of `mise.toml`. See `licenses/Ghostty-MIT.txt`.

`scripts/build-ghostty-android.cs <arm64-v8a|x86_64> [output-directory]` cross-builds the same pinned
VT source for Android API 24 with the NDK from `ANDROID_NDK_HOME` (in tereditor,
`scripts/tool android-ndk`), from macOS or Linux. It writes
`android/<abi>/libGhosttyAvaloniaVt.so` into the output directory, 16 KB page aligned and
depending only on bionic. Package it for its ABI, for example as an
`AndroidNativeLibrary` item; the runtime loads it from the APK by name. Android has
only the Skia control.

## Skia control

```csharp
var terminal = new GhosttySkiaView { FontFamily = "Menlo", FontSize = 13 };
terminal.Input += (_, bytes) => QueuePtyWrite(bytes);
terminal.GridResized += (_, size) => ResizePty(size.Columns, size.Rows);
// Feed output from your reader thread; it is parsed there and the control redraws on the UI thread.
terminal.Write(output.Span);
```

The terminal has no right-click menu. The Skia control's long-press (touch) clipboard menu offers Copy, Paste and Select All,
and `MenuExtras` appends caller items to it. The texture control's
`FontSizeOffset` changes its surface's font with Ghostty's `increase_font_size`, `decrease_font_size` and
`reset_font_size` actions; the Skia control takes `FontSize` directly. Either refits the grid and raises the
usual resize.

The caller owns PTY startup, lifetime, reconnects and ordered asynchronous writes.
Wait for layout before starting the PTY at `Size`. Set `FixedGrid` to show a program
whose size another viewer decides: the control then measures to exactly that grid
instead of fitting one, so its parent scrolls or clips it. Use `FocusTerminal()` when
activating a tab. Dispose the control on the UI thread when releasing the view.
Appearance changes and input operations also belong on the UI thread. `Write` may be called from
any one thread at a time: `Input` then raises the terminal's replies on that thread.
A supplied `SKTypeface` remains caller-owned and must outlive the control.

`Colors` supplies background, foreground, 16 ANSI colors, cursor, selection and
minimum contrast. The Skia path supports wide cells, combining clusters, HarfBuzz
shaping within a cell, font fallback, procedural box drawing, SGR decorations,
cursor styles, scrollback, mouse reporting, bracketed paste and IME preedit.
The screen and its history take at most 10 MB for each terminal (the constructor takes another
limit). At 80 columns that is about 13,000 lines.
Shift-click extends the selection. Option-drag (Control-Alt-drag off macOS) selects a block.
Command shortcuts bubble to the application; Option composes characters (Option+Shift+- types an em dash, Option+E is a dead key) unless `TerminalKeyboard.OptionAsAlt` is set, which the host setting `terminal-option-as-alt` drives; Option+Backspace and Option+arrows keep their word encodings.
Set `ClipboardImageDirectory` to save pasted images and send their quoted paths.

All three controls support OSC 52 text clipboard writes and reads on macOS,
including terminal output received from remote hosts. Writes are allowed; reads
require an AppKit confirmation each time. Skia uses synchronous native clipboard
callbacks because libghostty-vt requests cannot outlive their callback. Clipboard
selectors map to the system pasteboard on macOS. Invalid UTF-8 writes are ignored.
The Skia library preserves embedded NULs; the full libghostty callback uses a
NUL-terminated string. Both return an empty clipboard on denied reads, completing
the pending request without disclosing data. Skia preserves the query's BEL/ST
terminator; full libghostty uses ST. Ordinary Skia copy/paste still uses Avalonia.
Off macOS the Skia control passes OSC 52 text writes to Avalonia's clipboard and
leaves reads unanswered.

A finger scrolls the Skia control by dragging and taps to focus it and raise the soft
keyboard; a tap is a click for a program that tracks the mouse. Holding selects the
word under the finger, dragging on extends the selection, and lifting opens a Copy,
Paste and Select All menu. The control gives Android's input connection a text field
of what was typed since the last key that was not text, so replaced composing text
and deletions reach the program as Backspace and retyped text; suggestions and
automatic capitals are turned off.

## Native control

```csharp
var terminal = new GhosttyView(new GhosttyLaunch(workspaceDirectory));
terminal.Exited += (_, exitCode) => OnExit(exitCode);
terminal.Shortcut += (_, shortcut) => HandleShortcut(shortcut);
```

`GhosttyLaunch` accepts a command, one environment variable and an optional image
paste directory. `Colors` updates the live view. Dispose it when its view is no
longer needed; its direct child belongs to Ghostty.

## Metal texture control

```csharp
// Configure the application to use Avalonia's Metal backend on macOS.
builder.With(new AvaloniaNativePlatformOptions
{
    RenderingMode = [AvaloniaNativeRenderingMode.Metal]
});
var terminal = new GhosttyTextureView(new GhosttyLaunch(workspaceDirectory));
container.Child = terminal;
await terminal.Ready;
terminal.FocusTerminal();
```

This control keeps Ghostty's full Metal renderer, including its shaping and image
support, while Avalonia owns presentation, clipping, overlays and input. The
platform NSView required internally by libghostty stays unparented; no
`NativeControlHost` or Ghostty NSView is inserted into the window. `Colors`,
`Exited` and `GhosttyLaunch` work as for the native control. Application Command
shortcuts bubble through Avalonia; text and image paste use Ghostty's callbacks.
Subscribe to `OperationFailed` for compositor errors and dispose on the UI thread.
Theme colors are written to the texture as given (Ghostty takes them as Display P3, its output
space, instead of converting from sRGB), so they match Avalonia brushes of the same color.

The pinned `MetalTexture.patch` exposes completed source textures and guards each
target before Ghostty reuses it. An Avalonia custom draw operation wraps the
leased Metal texture as a Skia image and samples it directly, preserving the
canvas clip, transform and opacity. No export surfaces, snapshot textures, GPU
blits or CPU pixel readback are needed. Coalesced frame-ready notifications
invalidate the control without a polling timer or an unbounded frame queue: one
allocation-free post per composited frame, re-armed when the compositor samples the
texture, and none while the view is hidden.

The compositor flushes and waits for its GPU read before returning the lease.
This explicit completion wait trades some GPU overlap for bounded memory and
safe reuse. Only the latest source and in-flight readers are retained; resize
and disposal release old sources. Native leases keep their source alive even
if the view is disposed during a draw. Avalonia must use a Metal-backed Skia
context; other backends fail explicitly. The Skia cell control is the fallback.

When the three-target swap chain catches up to the latest completed texture,
Ghostty's encoding worker waits for a replacement before reusing it. The compositor
can keep acquiring the completed frame throughout that interval, including redraws
caused by wheel input at the scrollback boundary. It never waits for this handoff.
GPU failure and disposal release a waiting producer; outstanding GPU-read leases
still protect their textures until returned.

Supply `GhosttyLaunch.ExternalIo` to use an existing PTY without starting a Ghostty child.
`GhosttyExternalIo.Input` and `GridResized` run on Ghostty's I/O thread; enqueue
work and return without reentering the surface. Input bytes are already copied;
callback failures fault `Failure`.
Feed output with `GhosttyTextureView.WriteOutput` (safe against disposal), and read
`Size` on the UI thread after layout. All other view operations remain on the UI thread.
The caller owns session lifetime and exit status. Disposing the surface stops its I/O
thread before releasing callback state; it does not close the caller's PTY.

`Reclaim.patch` (with `reclaim.zig` and `reclaim-surface.zig`, appended to Ghostty's embedded apprt and `Surface.zig`) adds
`gav_ghostty_reclaim_targets`, wrapped as `gav_texture_reclaim`: a renderer-thread message that, only while the surface is
occluded, replaces the swap chain's targets other than the last presented one with 1x1 targets. The next draws recreate
them at the surface size, so no grid, PTY or terminal state changes. `GhosttyTextureView` occludes a hidden or detached
view and requests the reclaim after five seconds (`DefaultReclaimDelay`), canceling it on show.
The view occludes itself when it, any ancestor (`IsVisible` flags are watched while attached) or its window (minimized) hides it,
not only when it detaches. Ghostty then releases its whole swap chain; after `DefaultDropDelay` (30 s) hidden the view also
calls `gav_texture_drop`, which lets go of the last presented frame (`GhosttyTexture.m`), the one pane-sized texture a hidden
surface still held. The next visible draw presents a new frame; until then nothing is painted.
A view occludes its surface from construction until it is first attached, so a surface created for a tab that is never
shown draws nothing. `Reclaim.patch` also adds `gavDisplayDraw`, which `MetalTexture.patch` makes the layer's display
callback: a bounds change draws synchronously only while the swap chain exists, so it cannot rebuild one released while the
surface is hidden (only the render thread, which checks visibility, rebuilds it). After every draw, reclaim and release, each
renderer publishes what its swap chain holds (font atlas copies, cell and uniform buffers, targets) to process-wide totals
(`gpu-bytes.zig`, copied to `src/renderer/gav_gpu_bytes.zig`); `gav_texture_gpu_bytes` reads them from any thread and
`GhosttyMemory` exposes them with the live views to a host's memory counters.

`ExternalIo.patch` adds this backend to pinned Ghostty and exposes its existing
locked output parser through the C ABI. It creates no subprocess, socket or RPC
transport. tereditor's app uses only the Skia control. Its Metal factories, for checks and benchmarks,
attach directly to the app-owned host service locally and through an authenticated relay remotely.

## Prompts

Both texture and Skia controls offer Ghostty's prompt features over OSC 133 marks: `JumpToPrompt` and its default keys
(Command+Up/Down on macOS, Ctrl+Shift+Up/Down elsewhere); Command/Ctrl+triple-click selects a command's output. `GhosttyView.ReadViewport` reads the rows on view
and `GhosttyTextureView.SelectedText` the selection. `ClickToMoveCursor` (default true) turns a plain click on the shell's
input line into the arrow keys that move its cursor there, only between OSC 133 B and C.

## Limits and verification

The Skia path shapes a word of ASCII as one run, so the font's ligatures form across cells; they
break at the cursor and at a change of style or color. Text in a fallback font is shaped cell by
cell, so a script that joins its letters (such as Arabic) is not joined across cells. Ghostty does
not implement OSC 66 text sizing at the pinned commit, in either renderer: the sized text is not
shown. An accessibility text provider is not implemented.

Kitty graphics, the one image protocol Ghostty draws (not Sixel or iTerm2 images), works as in the
Ghostty app: inline, file, temporary-file and shared-memory transmission, placements under or over
text, placeholder cells and animation. The terminal stores up to 320 MB of decoded pixels for each
screen, the app's `image-storage-limit`, and nothing until a program sends an image. Each image on
screen also has a Skia copy (four bytes a pixel) and its GPU texture. An image scrolled out of view
gives them back; a hidden terminal keeps the copies of what it last showed, like its row pictures.
Physical macOS IME behavior and font raster
parity require native validation; headless input does not establish those.
Windows and Linux build only the Skia control's library. The Android library, touch
and soft-keyboard paths are built and covered by headless checks here, and have run in
tereditor's Android client on an arm64 emulator, not on a physical device.

The texture and Skia controls rasterize at the window's render scaling times any ancestor scale, so a
zoomed `LayoutTransformControl` shows sharp cells rather than a resampled frame. The hosted native control
follows only the window's backing scale.

Both texture and Skia controls support Command-hover underlining and
Command-click to open URLs with the system (Ctrl on other platforms).
Soft-wrapped URLs remain clickable across rows; dragging still selects text. Holding a drag above or below the grid scrolls the
history (up to ten rows every 50 ms, faster the farther out) and keeps extending the selection; both controls stop on release.
The texture control uses Ghostty's built-in link detection; Skia detects the same URL
schemes (`mailto:`, `ssh:`, `magnet:` and the rest, never `file:`) from VT cells and soft-wrap metadata.
Right-click opens no menu: a mouse-tracking program receives it, otherwise it is ignored (also with Shift, and over links).
Both controls also follow OSC 8 hyperlinks: Metal through Ghostty, Skia from the hyperlink libghostty-vt records per
cell (`gav_vt_hyperlink`), overriding text-detected URLs on those cells. Command-hover underlines the whole target and
shows it as a tooltip; Command-click opens it like any other link. OSC 22 pointer shapes map to Avalonia cursors in
both (`gav_vt_mouse_shape`; Ghostty's `mouse_shape` action through `gav_texture_mouse_shape`).

In tereditor, `--ghostty-skia` runs focused real-pixel/input and host PTY checks;
`--terminals` additionally checks local/remote host behavior and terminal docking.
`scripts/mise run check:terminal` and `--native-terminal` cover the native Metal path.
`--native-texture` checks a real Metal-backed Avalonia window: imported pixels,
theme, overlays, clipping, input, clipboard, resize, remounting and local/remote
shell retention when switching between texture and Skia rendering.
`--native-scroll` isolates the completed-texture handoff and bottom-edge scrolling
checks in a real Metal window, including ordinary upward scrolling and return to
the bottom. The handoff check forces target reuse while the compositor acquires
the previous completed texture, and checks lease, failure and disposal wakeups.

## Skia rendering design

The retained framebuffer, dirty-row redraw, cached text blobs, ASCII batching and
bounded output-slice designs are adapted from Royal Apps' **RoyalTerminal**,
Copyright (c) 2026 Royal Apps, MIT licensed, at commit
`b740171f3d0ff6e97a1fcc1f58cc311f5dd4507f`. This is an implementation for our
Ghostty/Avalonia boundary, not a RoyalTerminal runtime dependency.

- [Retained framebuffer and cursor-row invalidation](https://github.com/royalapplications/RoyalTerminal/blob/b740171f3d0ff6e97a1fcc1f58cc311f5dd4507f/src/RoyalTerminal.Avalonia/Rendering/TerminalDrawHandler.cs).
- [Text batching and blob caches](https://github.com/royalapplications/RoyalTerminal/blob/b740171f3d0ff6e97a1fcc1f58cc311f5dd4507f/src/RoyalTerminal.Rendering.Skia/Rendering/SkiaTerminalRenderer.cs).
- [Bounded shaped-run cache](https://github.com/royalapplications/RoyalTerminal/blob/b740171f3d0ff6e97a1fcc1f58cc311f5dd4507f/src/RoyalTerminal.Rendering.Text/TextShaping/ShapedRunCache.cs).
- [Output backlog and processing budgets](https://github.com/royalapplications/RoyalTerminal/blob/b740171f3d0ff6e97a1fcc1f58cc311f5dd4507f/src/RoyalTerminal.Avalonia/Controls/TerminalControl.cs).

The original [MIT notice](licenses/RoyalTerminal-MIT.txt) accompanies this library
and is copied to consuming build/publish outputs.

`GhosttySkiaView` compares viewport row content and cursor/preedit state on the UI
thread, then records only changed rows. Immutable row pictures are reference
counted across queued draw operations. `TerminalFramebuffer` retains pixels on a
Skia surface (GPU when available, raster otherwise); the render thread draws only
replaced rows before compositing the image. Font, scale, size, padding and theme
changes invalidate the relevant cache. ASCII runs use fixed grid positions;
complex graphemes retain cell-local shaping. Cross-cell ligatures are not added.
Cursor blink and focus changes reuse the last VT snapshot; other VT snapshot
extraction still traverses the viewport.

Text blobs are cached up to 4096 entries and explicitly disposed on eviction or
font disposal. A recorded picture retains its native drawing resources, so cache
eviction cannot invalidate a queued frame.

Parsing runs off the UI thread. tereditor's Skia adapter reads the session on a background task and
parses each read there, so a slow parser backpressures the host and no output queue is kept. One lock
guards the terminal: `Write` takes it for 4 KiB at a time and lets a waiting UI thread go first, and
no callback runs under it. The UI thread waits at most for one slice, or for a Kitty image the slice
carries. One redraw is queued at a time. Exit follows the last parsed byte. A macOS clipboard-read
prompt is the exception to the lock: the UI thread then leaves the terminal alone and keeps showing its
last rows.
Single ASCII glyphs use a separate, bounded style-indexed blob cache owned by the
font set, avoiding per-cell string allocation when adjacent colors differ.
In the browser, plain ASCII rows pass their VT cells and font-owned glyph handles through
one native WASM call. Eligibility checks, default/inverse/faint colors, background runs
and glyph positioning execute in that native loop, avoiding interpreted per-cell work.
Skia still draws the same glyphs in the same order; no glyph
raster atlas or replacement font renderer is involved. Cursor, composition, wide
text, combining characters, selection, contrast correction, decorations and hovered links retain the shared path.
Retained rows keep their original text offsets and a base offset instead of rewriting
every copied cell. Equality still compares cell attributes and exact grapheme contents.
Hover bookkeeping traverses cells only when links are highlighted or cleared.

`--native-skia` verifies the GPU framebuffer in a real macOS window with
own-window pixels, incremental redraw, theme parity with an Avalonia swatch,
Retina resize and disposal. `--ghostty-skia` also checks sparse redraw against a
full repaint, replay yielding to input, cancellation, split UTF-8 and exit ordering.

### File references

`GhosttySkiaView` and `GhosttyTextureView` accept `ResolveFileLinks` and `OpenFileLink` callbacks.
Resolution receives one logical line off the dispatcher and returns UTF-16 spans with file targets
and one-based positions. The embedding host owns filesystem checks and navigation. Modifier-hover
underlines resolved files; modifier-click revalidates before navigation. Activation rechecks
it. Existing URL actions take precedence. The embedding application may
use private non-file targets in the same callback without adding domain logic to this library. Soft wraps and Unicode cell
mapping are preserved. The Metal bridge snapshots only the hovered line under the renderer lock.
The pinned native URL matcher excludes file paths and `file:` URLs so it cannot bypass the host's
existence check. Ghostty's own link opening (Command-click on an OSC 8 hyperlink or a matched URL)
never reaches NSWorkspace: the bridge hands the URL to `GhosttyView.OpenUrl`, and the texture view opens
a `file:` URL (any host name, as `ls --hyperlink` writes it) through `ResolveFileLinks` and
`OpenFileLink`, or not at all, so a file never opens in Finder or a default app. HTTP(S) and the other
schemes go to the system launcher.

Browser builds link libghostty-vt and the existing C bridge into WASM. The bridge uses the Emscripten
allocator to share the managed runtime heap. `GhosttySkiaView.SaveClipboardImage` can store PNG bytes
on a remote host and paste the returned shell path instead of writing a client-local file.

Both renderers also accept `ResolveHighlightedLinks` for background resolution of visible references. Valid ranges are underlined independently of hover, and a plain click (no drag) on one opens it through `OpenFileLink`; the press still reaches selection or a mouse-tracking program. Resolution is debounced, bounded, canceled on detach/disposal, and never runs on the UI thread.

Underlines are drawn by the renderer in the frame that shows their text, never as an overlay. Resolved
links are attached to the text of the logical line they were found on (trailing blanks ignored), as
IntelliJ's terminal keeps filter results on its output model: a line keeps its links wherever it scrolls
and however often the view rebuilds or reflows, and only a later resolution covering that line replaces
them. A failed or pending resolution never removes links; new lines underline once their resolution
arrives, and until then a changed line shows the names still whole on it from the lines it replaced, so the
line being edited keeps its underlines. Skia marks the cells of the snapshot it paints from that line map,
and holds back a snapshot with never-resolved lines (other than the visible cursor's) for up to
`HoldLimit` (150 ms), keeping the previous rows, so a new line is presented already underlined. Metal follows
the same rules inside Ghostty's renderer (`Native/line-links.zig`, wired by `Native/LinkUnderlines.patch`).
The view hands `gav_ghostty_set_line_links` every cell it read (viewport index and base codepoint, marked when
linked); the renderer takes only the lines still showing what was read, keys their links by the line's cell
codes (also when there are none), and keeps the names of the last resolution. While copying terminal state for
each frame it underlines every visible line it knows, and gives an unknown line the names it shows whole from
resolved lines that are no longer shown. The build runs the file's tests before it builds the library; they
also run alone with `"$(scripts/tool zig-0.17.1)/zig" test src/Ghostty.Avalonia/Native/line-links.zig`. At
112x34 a frame's pass takes about 11 µs, and about 40 µs in the worst case measured (34 unknown lines against
33 lent names), timed on an Apple silicon Mac against a real terminal state outside the app.
Modifier-hover underlines are transient: `gav_ghostty_set_link_underlines` keeps them in screen
coordinates and drops a cell in the frame where it shows another codepoint.
