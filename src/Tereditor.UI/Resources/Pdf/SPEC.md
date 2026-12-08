---
id: submodule-core-pdf-preview
type: submodule-design
status: active
title: PDF Preview — core PDF resource viewing
depends-on: [module-plugin-ui-kit]
references: [submodule-ui-panels]
tags: [ui, resources]
parent: group-clients
---

# PDF Preview — core PDF resource viewing

## Responsibility

Renders `.pdf` files opened from the Files tree or anywhere else a file opens: each page rasterized at the zoom it
is shown at, a selectable text layer over it, its own toolbar (page count, zoom level, Reload from disk, zoom out,
zoom in, reset), pinch and Command- or Control-wheel zoom, and a reload whenever the file's bytes change. It is always available as a core resource renderer, independent of plugin enablement.

## Core composition

`Tereditor.UI/Resources/Pdf` owns the viewer (`PdfPreview`, compiled XAML), the selection layer (`PdfTextLayer`,
`PdfSelection`) and the PDFium engine (`PdfEngine`, `PdfPlatform`). It is a core resource renderer
(`tereditor/pdf`, registered in `ResourceDocuments.cs`), offered ahead of the binary file card, which stays
selectable. There is no PDF plugin; a saved tab of the old `viewer` kind restores into this preview. External
file viewers keep their override behavior.

The workbench supplies byte reads and file-revision observation directly. These use the same
embedded/remote host services and shared revision stream as other documents; the viewer creates
no filesystem watcher of its own. The browser supplies its PDFium WASM adapter through `PdfPlatform`; Android uses
the `bblanchon.PDFium.Android` package. File icons remain core UI-kit assets, controlled by Appearance.

## Rendering: PDFium, not pdf.js, PDFKit or a native view

The fork renders with pdf.js because a browser `<iframe>` hides the macOS pinch from the page. The desktop app
has no browser engine, so the choice was between macOS's PDFKit and a managed binding to a cross-platform renderer:

- PDFKit's `PDFView` is a native `NSView`. Embedding it would need the Ghostty bridge's native-control path, which
  cannot run in the headless checks (so the fork's e2e could not be translated), and it would leave Linux, where
  tereditor's CI runs the checks, with no viewer at all. Rasterizing through CoreGraphics' `CGPDFDocument` avoids
  the view but has no text extraction, so selection would need PDFKit through the Objective-C runtime anyway.
- PDFium, the renderer Chrome uses, through its C API: page rasterization at any scale into a buffer Avalonia draws,
  and per-character text with boxes for a selection layer, on macOS and Linux alike, in-process and headless. The
  prebuilt libraries come from bblanchon/pdfium-binaries through the NuGet packages `bblanchon.PDFium.macOS`,
  `bblanchon.PDFium.Linux` and `bblanchon.PDFium.Android`, exact-pinned at `[156.0.8076]` in `Directory.Packages.props`.
  `PdfEngine` binds the twenty-one functions it uses with `LibraryImport` rather than taking a wrapper package, so the only dependency is
  the native library itself.

PDFium is not thread-safe: every call runs under one lock, on a background thread. A document is opened from the
file's bytes for each read or rasterization and closed in the same call, so no native handle outlives it and a
closed tab retains no native PDF document handle; the bytes stay in the viewer for the next zoom. Where the native library is absent
(Windows; Linux ships bblanchon.PDFium.Linux), the viewer says rendering is not available on this platform.
The viewer releases replaced raster bitmaps and cancels in-flight reads on detach. A tab switch detaches the
viewer without closing it: the bytes, page boxes, rasters, zoom and scroll stay, so switching back shows them at
once with no loading state and no new rasterization. The revision watch lives until the tab closes; a change while
hidden marks the viewer stale and it reloads on return, as it does for a read the detach cut short. Closing the tab
disposes the viewer, which releases bytes, bitmaps and the watch. Memory while open is the file's bytes plus one
raster per page at the current zoom, the same as while visible.
A reload never presents blank paper. Switching project restarts the workspace watch, whose first batch reports every
open file as changed, so the viewer reads the file again; bytes equal to the ones shown (compared off the UI thread)
end the load with the pages, bitmaps, zoom and scroll untouched. Changed bytes are parsed and rasterized first, at
the current zoom, and the pages replace the old ones together with their bitmaps in one UI turn; a zoom during that
render restarts the render, not the load. The cost is the old and new rasters alive together for that moment (one extra
set of page bitmaps), and no rendering runs on the UI thread.
Text and character boxes are indexed together from PDFium's Unicode values so omitted characters do
not shift the selection geometry.

## How the fork's viewer maps

- `PdfPage` (canvas plus pdf.js `TextLayer`) becomes a bordered page box holding an `Image` of the rasterized page
  and a `PdfTextLayer` over it. The image is rasterized at the zoom times the window's render scaling, so a page is
  sharp on a Retina display, which is the reason to render rather than scale a finished image.
  Raster dimensions carry the backing density; bitmap metadata stays at 96 DPI so Avalonia's image
  source rectangle addresses the full pixel buffer. The explicit page bounds supply the logical size.
  Encoding the backing density in both places crops the raster on high-DPI displays.
- The text layer is a control rather than positioned spans: it keeps each character's box in points from the top
  left, scales them by its own width, selects by dragging (the character under the pointer, or the nearest one, so
  a drag from the margin still selects), paints the selection as a 40% wash of the kit's `TextSelection` with one rectangle per text line (selected glyph
  boxes on the line united across letter and word gaps at the tallest glyph's height, a line overlapping the one above
  trimmed so the wash never doubles), and copies
  with Command or Control+C (Command or Control+A selects the document).
  Selection spans the document: a drag can cross pages in either direction, Copy includes the whole
  range, and Select All covers every page. UTF-16 boundaries expand to preserve a complete Unicode
  character. PDFium maps character boxes through the rendered page's crop and rotation transform.
  A captured drag at the viewport edge scrolls continuously and updates its selection even while the
  pointer is stationary. Release, capture loss and detach stop scrolling. PDFium's UTF-16 surrogate
  pairs are combined before converting to a Unicode scalar; both units share the glyph's box.
- Zoom: the toolbar steps by `ZoomGesture.ScaleStep`; a Command- or Control-wheel and a trackpad pinch
  (`PointerTouchPadGestureMagnify`) zoom continuously, clamped by `ZoomGesture.Clamp`. These come from the kit's
  `Visualization.ZoomGesture`, the counterpart of the fork kit's `zoomGesture` (`clampZoomScale`,
  `zoomScaleForWheel`, `isZoomGesture`, `ZOOM_SCALE_STEP`). The preview claims bubbling pinch gestures over its pages and toolbar so they never change application zoom.
- The live scale stretches the pixels rasterized last; the pages are rasterized again once the scale holds still
  for 120 ms (`RasterSettle`, the fork's `PDF_RASTER_SETTLE_MS`), so a continuous pinch never asks for a render per event. A rasterization
  superseded by a newer read or zoom is dropped rather than shown.
- `?t={byteRevision}.{reloads}`: the viewer observes the file's own revision (`ObserveFileRevision`), not the
  workspace's, so a LaTeX build writing a dozen files beside the PDF does not redraw an unchanged document, and
  Reload from disk reads again for a change no watch reported. Revisions advance through the host's file-change
  stream for both embedded and remote workspaces.
  Watch readiness rechecks open document paths so a compiler rewrite between the first read and
  watch registration cannot leave the initially rendered PDF stale.
- An unreadable file shows "This PDF could not be read: …" with Try again, in place of the toolbar and pages.

## Checks

`tests/Tereditor.Checks/PdfPreviewChecks.cs`, run by the full suite, `-- --plugins` and `-- --pdf-preview`, with the fork's
minimal one-page fixture generated with correct offsets for each text:

- drawn portrait pages at 1× and 2× backing density: all four corner landmarks remain visible on both
  pages during reduced zoom and after raster replacement; image and selection bounds stay aligned;
- the engine: page size and text, a character's box from the top left, rasterizing at a scale, and a non-PDF
  refused with a reason;
- the PDF preview scenario through embedded and real WebSocket RPC hosts: the page rasterizes, zooming in rasterizes it
  larger and reset returns to 100%, a pointer drag across the line selects "ThinkRail PDF", the toolbar shows and
  no Markdown chrome does; a rewrite, a delete-and-rename and a Reload each show the new text without reopening the
  tab;
- PDF remains available independently of the plugin roster; the resource toggle offers the binary file card.
- bytes that stop being a PDF and come back keep the same preview and zoom while the fallback toggle changes;
- a tab switch away and back keeps the same page bitmap, render count and zoom with no loading state; an edit
  while hidden reloads on return; closing the tab releases bytes, rasters and the watch;
- a project switch away and back: every layout pass with the PDF on screen has its page bitmaps and no loading text,
  the first frames show the page's landmark pixels, and the same preview, bitmap, render count, zoom and scroll
  remain once the workspace watch has reported (waited on by `WatchRefreshes`, no sleeps); a rewrite while visible
  swaps pages without a bitmap-less layout pass;
- a selection across a multi-word line paints one rectangle spanning first to last glyph; two ragged lines paint
  two non-overlapping rectangles;
- a held file-watch subscription: render the original PDF, rewrite before watching starts, then
  release registration and show the fresh bytes without another edit or Reload gesture.

## Remaining port gates

Selection across pages, clipboard copying, Unicode selection boundaries, rotated and cropped geometry, drag
autoscroll, ToUnicode extraction, Control/Command-wheel, ordinary scrolling and toolbar zoom bounds have checks.
Not verified: trackpad magnify and load races on a real machine, native appearance, packaged output, Windows
(which ships no PDFium) and the browser and Android adapters beyond compiling. PDFium notices are in
`licenses/PDFium.txt`, which the package scripts copy.

PDF paper is an invariant white design effect; selection uses the theme selection color at 40% alpha. Toolbar padding follows the shared spacing scale.
