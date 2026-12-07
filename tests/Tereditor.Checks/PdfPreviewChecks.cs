using System.Net;
using System.Runtime.InteropServices;
using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Remote;
using Tereditor.UI.Resources.Pdf;

namespace Tereditor.Checks;

// Core PDF preview: PDFium reading and rasterizing the fork's minimal PDF, and the fork's
// pdf-preview e2e (render, zoom re-rasterizing larger, selectable text, no Markdown chrome, following the file's
// bytes through a rewrite and a rename, the reload button) against the app with its in-process host.
internal static class PdfPreviewChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // The fork's e2e fixture: one 200x120pt page with one line of Helvetica, offsets computed for the text given.
    internal static byte[] MinimalPdf(string text = "ThinkRail PDF") => PagesPdf([text]);

    private static byte[] PagesPdf(string[] texts, int rotation = 0, string? cropBox = null, bool unicode = false, bool landmarks = false)
    {
        List<string> objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, texts.Length).Select(index => $"{3 + index * 3} 0 R"))}] /Count {texts.Length} >>"
        ];
        foreach (var text in texts)
        {
            var content = $"BT /F1 18 Tf 20 60 Td ({text}) Tj ET";
            if (landmarks) content += " 1 0 0 rg 20 20 20 20 re f 560 20 20 20 re f 20 760 20 20 re f 560 760 20 20 re f";
            var page = objects.Count + 1;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {(landmarks ? "600 800" : "200 120")}] /Rotate {rotation} {(cropBox is null ? "" : "/CropBox [" + cropBox + "]")} /Contents {page + 1} 0 R /Resources << /Font << /F1 {page + 2} 0 R >> >> >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
            objects.Add($"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica {(unicode ? $"/ToUnicode {3 + texts.Length * 3} 0 R" : "")} >>");
        }
        if (unicode)
        {
            const string map = "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n/CMapName /Fixture def\n/CMapType 2 def\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n2 beginbfchar\n<41> <D83DDE80>\n<42> <00E9>\nendbfchar\nendcmap\nCMapName currentdict /CMap defineresource pop\nend\nend";
            objects.Add($"<< /Length {map.Length} >>\nstream\n{map}\nendstream");
        }
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    internal static void Run(string root)
    {
        Engine();
        PageGeometry(root, 1);
        PageGeometry(root, 2);
        UnicodeSelection();
        LineHighlights();
        DragScrolling();
        EndToEnd(Path.Combine(root, "pdf-preview-local"), remote: false);
        EndToEnd(Path.Combine(root, "pdf-preview-remote"), remote: true);
        DelayedWatch(root);
        LegacyTab(root);
        ForcedRestore(root);
        ProjectSwitch(root);
    }

    /// <summary>
    /// Returning to a project whose active tab is a PDF paints the page in the first frame the preview is on screen:
    /// the same preview, bitmap, zoom and scroll, no loading text and no blank paper. Every pump of the wait is a frame.
    /// </summary>
    private static void ProjectSwitch(string root)
    {
        var first = Path.Combine(root, "pdf-project-switch", "first");
        var second = Path.Combine(root, "pdf-project-switch", "second");
        foreach (var project in new[] { first, second }) { Directory.CreateDirectory(project); File.WriteAllBytes(Path.Combine(project, "doc.pdf"), PagesPdf(["Landmarks"], landmarks: true)); File.WriteAllText(Path.Combine(project, "notes.txt"), "notes"); }
        using var app = new E2eWorkspace(first);
        var window = app.Window;
        window.Width = 1000;
        window.Height = 600;
        app.Open("doc.pdf", keep: true);
        Wait(window, "the first project's PDF to render", () => Rendered(window));
        var preview = window.GetLogicalDescendants().OfType<PdfPreview>().Single();
        app.Click(Find<Button>(window, "PdfZoomIn"));
        Wait(window, "the first project's PDF to settle at its zoom", () => preview.Scale > 1 && Rendered(window));
        var viewport = Find<ScrollViewer>(window, "PdfPreviewScroll");
        viewport.Offset = new Vector(viewport.Offset.X, 10);
        var (offset, scale, renders, image) = (viewport.Offset, preview.Scale, preview.Renders, Find<Image>(window, "PdfPage").Source);
        Require(offset.Y > 0, $"The first project's PDF can scroll (offset {offset}).");

        var opening = window.OpenProjectAsync(second);
        E2eWorkspace.Until(() => opening.IsCompleted && window.WorkspaceMounted && window.ProjectRoot == second);
        opening.GetAwaiter().GetResult();
        app.Open("notes.txt", keep: true);
        Wait(window, "the second project's notes to show", () => window.GetLogicalDescendants().OfType<PdfPreview>().All(item => item == preview && TopLevel.GetTopLevel(item) is null));

        var frames = 0;
        string? blank = null;
        // Each layout pass is a frame about to be drawn: a page without its bitmap, or the loading text, is a blink.
        var gaps = new List<string>();
        void Gap(object? sender, EventArgs e)
        {
            if (TopLevel.GetTopLevel(preview) is null) return;
            var bare = preview.GetLogicalDescendants().OfType<Image>().Count(item => item.Name == "PdfPage" && item.Source is null);
            if (bare > 0 || preview.Loading) gaps.Add($"{bare} pages without a bitmap, loading {preview.Loading}");
        }
        preview.LayoutUpdated += Gap;
        var refreshes = window.WatchRefreshes;
        opening = window.OpenProjectAsync(first);
        Wait(window, "the first project's PDF to show again", () =>
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (TopLevel.GetTopLevel(preview) is null || !preview.IsEffectivelyVisible) return false;
            frames++;
            blank ??= Painted(window, preview) is { } problem ? problem : null;
            return opening.IsCompleted && window.WorkspaceMounted && window.ProjectRoot == first && window.WatchRefreshes > refreshes && preview.Idle;
        });
        opening.GetAwaiter().GetResult();
        Require(frames > 0, "The first project's PDF preview was on screen after the switch.");
        Require(gaps.Count == 0, "No frame after a project switch shows the PDF without its page: " + string.Join("; ", gaps.Distinct()));
        Require(blank is null, "Every frame with the PDF on screen after a project switch shows its page: " + blank);
        Require(window.GetLogicalDescendants().OfType<PdfPreview>().Single() == preview && Find<Image>(window, "PdfPage").Source == image
            && preview.Renders == renders && preview.Scale == scale && viewport.Offset == offset,
            $"A project switch keeps the preview, bitmap, zoom and scroll (renders {renders}->{preview.Renders}, scale {scale}->{preview.Scale}, offset {offset}->{viewport.Offset}).");
        // A rewrite while the PDF is on screen also swaps whole pages: the old ones stay until the new ones are drawn.
        var kept = Find<Image>(window, "PdfPage").Source;
        File.WriteAllBytes(Path.Combine(first, "doc.pdf"), PagesPdf(["Rewritten"], landmarks: true));
        Wait(window, "the rewritten PDF to replace the page", () => Rendered(window, "Rewritten") && !ReferenceEquals(Find<Image>(window, "PdfPage").Source, kept));
        preview.LayoutUpdated -= Gap;
        Require(gaps.Count == 0, "No frame after a rewrite shows the PDF without its page: " + string.Join("; ", gaps.Distinct()));
        Console.WriteLine($"PASS PDF project switch paints the page in every frame ({frames} frames), keeping bitmap, zoom and scroll; a rewrite swaps pages without a blank frame");
    }

    // Null when the frame shows the page: no loading text and the page's red landmark inside the viewport; else what is missing.
    private static string? Painted(Window window, PdfPreview preview)
    {
        if (preview.Loading) return "the loading text is shown";
        var images = preview.GetLogicalDescendants().OfType<Image>().Where(image => image.Name == "PdfPage").ToArray();
        if (images.Length == 0 || images.Any(image => image.Source is not Bitmap)) return "a page has no bitmap";
        var viewport = preview.GetLogicalDescendants().OfType<ScrollViewer>().Single(scroll => scroll.Name == "PdfPreviewScroll");
        var area = new Rect(viewport.TranslatePoint(default, window)!.Value, viewport.Bounds.Size);
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        var pixels = new byte[frame.PixelSize.Width * frame.PixelSize.Height * 4];
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { frame.CopyPixels(new PixelRect(frame.PixelSize), pinned.AddrOfPinnedObject(), pixels.Length, frame.PixelSize.Width * 4); }
        finally { pinned.Free(); }
        var red = frame.Format == Avalonia.Platform.PixelFormat.Rgba8888 ? 0 : 2;
        var blue = 2 - red;
        for (var y = (int)area.Top; y < Math.Min((int)area.Bottom, frame.PixelSize.Height); y++)
            for (var x = (int)area.Left; x < Math.Min((int)area.Right, frame.PixelSize.Width); x++)
            {
                var offset = (y * frame.PixelSize.Width + x) * 4;
                if (pixels[offset + red] > 220 && pixels[offset + 1] < 40 && pixels[offset + blue] < 40) return null;
            }
        return $"the page's red landmark is not in the frame (viewport {area}, offset {viewport.Offset})";
    }

    // The restore of a document tab is forced into each order it could be missed in; every case gates on a completion source.
    private static void ForcedRestore(string root)
    {
        PdfTab(Path.Combine(root, "pdf-restore-held-record"), held: true);
        PdfTab(Path.Combine(root, "pdf-restore-instant-read"), instant: true);
        PdfTab(Path.Combine(root, "pdf-restore-remount"), remount: true);
        Console.WriteLine("PASS legacy PDF tab: its restore lands when the host records the project late, when the read finishes inside the render, and across a remount with the read in flight");
    }

    private static void PdfTab(string workspace, bool held = false, bool instant = false, bool remount = false)
    {
        Directory.CreateDirectory(workspace);
        File.WriteAllBytes(Path.Combine(workspace, "legacy.pdf"), MinimalPdf());
        HeldRecord? record = null;
        using var app = new E2eWorkspace(workspace, state: held ? service => { record = new(service); record.Hold(); return record; } : null);
        TaskCompletionSource? gate = null;
        if (instant)
        {
            // A read that completes before its caller returns, as a small local file or a cached answer does.
            var read = app.Host.ReadFileAsync("legacy.pdf").AsTask();
            E2eWorkspace.Until(() => read.IsCompleted);
            app.Host.ReadAnswer = path => path == "legacy.pdf" ? read.Result : null;
        }
        if (remount) gate = app.Host.Hold("legacy.pdf");
        app.Window.Layout.Open(new("viewer:legacy.pdf", "legacy.pdf", "viewer", "legacy.pdf"), keep: true);
        if (remount)
        {
            // The read is in flight when the window leaves the workspace and mounts it again.
            E2eWorkspace.Until(() => app.Host.Reads.GetValueOrDefault("legacy.pdf") == 1);
            var home = app.Window.OpenProjectHomeAsync(workspace); E2eWorkspace.Until(() => home.IsCompleted);
            var back = app.Window.OpenProjectAsync(workspace); E2eWorkspace.Until(() => back.IsCompleted);
            gate!.SetResult();
        }
        if (held)
        {
            Wait(app.Window, "the legacy PDF tab to render while the host has not recorded the project", () => Rendered(app.Window));
            record!.Release();
        }
        Wait(app.Window, "the legacy PDF tab to render its page", () => Rendered(app.Window));
    }

    private sealed class HeldRecord(Tereditor.Host.Abstractions.IHostStateService inner) : Tereditor.Host.Abstractions.IHostStateService
    {
        private TaskCompletionSource? held;
        internal void Hold() => held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release() => held!.TrySetResult();
        public ValueTask<Tereditor.Host.Abstractions.HostHandshake> GetHandshakeAsync(CancellationToken cancellationToken = default) => inner.GetHandshakeAsync(cancellationToken);
        public ValueTask<Tereditor.Host.Abstractions.HostState> GetStateAsync(CancellationToken cancellationToken = default) => inner.GetStateAsync(cancellationToken);
        public async ValueTask<Tereditor.Host.Abstractions.HostState> ChangeAsync(IReadOnlyList<Tereditor.Host.Abstractions.HostStateChange> changes, CancellationToken cancellationToken = default)
        {
            if (held is { } gate && changes.Any(change => change.Kind == "project-open")) await gate.Task.WaitAsync(cancellationToken);
            return await inner.ChangeAsync(changes, cancellationToken);
        }
        public IAsyncEnumerable<Tereditor.Host.Abstractions.HostState> WatchAsync(CancellationToken cancellationToken = default) => inner.WatchAsync(cancellationToken);
        public IAsyncEnumerable<Tereditor.Host.Abstractions.LifecycleEvent> WatchLifecycleAsync(CancellationToken cancellationToken = default) => inner.WatchLifecycleAsync(cancellationToken);
    }

    private static void LegacyTab(string root)
    {
        var workspace = Path.Combine(root, "pdf-legacy-tab");
        Directory.CreateDirectory(workspace);
        File.WriteAllBytes(Path.Combine(workspace, "legacy.pdf"), MinimalPdf());
        using var app = new E2eWorkspace(workspace);
        app.Window.Layout.Open(new("viewer:legacy.pdf", "legacy.pdf", "viewer", "legacy.pdf"), keep: true);
        Wait(app.Window, "the legacy PDF tab to render its page", () => Rendered(app.Window));
        Require(app.Window.GetLogicalDescendants().OfType<Tereditor.UI.Resources.ResourcePane>().Single().Selected == "tereditor/pdf",
            "A persisted plugin-era viewer tab restores through the core PDF renderer.");
        Console.WriteLine("PASS persisted PDF viewer tabs restore into core preview");
    }

    private static void PageGeometry(string root, double density)
    {
        var workspace = Path.Combine(root, $"pdf-geometry-{density}");
        Directory.CreateDirectory(workspace);
        var bytes = PagesPdf(["Portrait page", "Second portrait"], landmarks: true);
        File.WriteAllBytes(Path.Combine(workspace, "portrait.pdf"), bytes);
        using var app = new E2eWorkspace(workspace);
        app.Window.SetRenderScaling(density);
        app.Window.Width = 1000;
        app.Window.Height = 1100;
        app.Open("portrait.pdf", keep: true);
        Wait(app.Window, "both portrait pages to be rasterized", () => Rendered(app.Window, pageCount: 2));
        var preview = app.Window.GetLogicalDescendants().OfType<PdfPreview>().Single();
        var renders = preview.Renders;
        app.Click(Find<Button>(app.Window, "PdfZoomOut"), freshGesture: false);
        app.Click(Find<Button>(app.Window, "PdfZoomOut"), freshGesture: false);
        app.Click(Find<Button>(app.Window, "PdfZoomOut"), freshGesture: false);
        CheckPage();
        Wait(app.Window, $"both pages to be rasterized again at scale {preview.Scale} and {density}x", () => preview.Renders > renders && preview.Idle && app.Window.GetLogicalDescendants().OfType<Image>()
            .Where(image => image.Name == "PdfPage").All(image => image.Source is Bitmap bitmap && bitmap.PixelSize.Width == (int)Math.Ceiling(600 * preview.Scale * density)));
        CheckPage();
        Console.WriteLine($"PASS PDF page geometry at {density}x DPI: complete portrait rasters and selection alignment during and after reduced zoom");

        void CheckPage()
        {
            app.Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var images = app.Window.GetLogicalDescendants().OfType<Image>().Where(image => image.Name == "PdfPage").ToArray();
            foreach (var image in images)
            {
                var surface = (Grid)image.Parent!;
                var box = (Border)surface.Parent!;
                var text = surface.Children.OfType<PdfTextLayer>().Single();
                Require(Math.Abs(surface.Bounds.Width - (box.Bounds.Width - 2)) < 1.1 && Math.Abs(surface.Bounds.Height - (box.Bounds.Height - 2)) < 1.1 &&
                    image.Bounds == text.Bounds && Math.Abs(image.Bounds.Width - surface.Bounds.Width) < 1.1 && Math.Abs(image.Bounds.Height - surface.Bounds.Height) < 1.1,
                    $"PDF raster and selection fit the page interior at {preview.Scale}: box={box.Bounds}, surface={surface.Bounds}, image={image.Bounds}, text={text.Bounds}.");
                image.BringIntoView();
                app.Window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var origin = image.TranslatePoint(default, app.Window)!.Value;
                using var frame = app.Window.CaptureRenderedFrame()!;
                Require(frame.PixelSize.Width == (int)(app.Window.Bounds.Width * density), "The captured frame uses physical pixels at the requested DPI.");
                var pixels = new byte[frame.PixelSize.Width * frame.PixelSize.Height * 4];
                var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try { frame.CopyPixels(new PixelRect(frame.PixelSize), pinned.AddrOfPinnedObject(), pixels.Length, frame.PixelSize.Width * 4); }
                finally { pinned.Free(); }
                var red = frame.Format == Avalonia.Platform.PixelFormat.Rgba8888 ? 0 : 2;
                var blue = 2 - red;
                foreach (var point in new[] { new Point(30, 30), new Point(570, 30), new Point(30, 770), new Point(570, 770) })
                {
                    var at = origin + new Vector(point.X / 600 * image.Bounds.Width, point.Y / 800 * image.Bounds.Height);
                    var offset = ((int)(at.Y * density) * frame.PixelSize.Width + (int)(at.X * density)) * 4;
                    Require(pixels[offset + red] > 220 && pixels[offset + 1] < 40 && pixels[offset + blue] < 40,
                        $"The complete page's corner marker at {point} remains visible at {preview.Scale} and {density}x DPI: RGB={pixels[offset + red]},{pixels[offset + 1]},{pixels[offset + blue]}.");
                }
            }
        }
    }

    private static void DelayedWatch(string root)
    {
        var workspace = Path.Combine(root, "pdf-delayed-watch");
        Directory.CreateDirectory(workspace);
        var target = Path.Combine(workspace, "built.pdf");
        File.WriteAllBytes(target, MinimalPdf("Before watch"));
        TaskCompletionSource ready = null!;
        using var app = new E2eWorkspace(workspace, openFiles: false, prepare: host => ready = host.HoldWatch());
        var opening = app.Window.OpenDocumentAsync("built.pdf", true);
        Wait(app.Window, "the document to open and show \"Before watch\"", () => opening.IsCompleted && Rendered(app.Window, "Before watch"));
        opening.GetAwaiter().GetResult();
        File.WriteAllBytes(target, MinimalPdf("Built before watch"));
        ready.SetResult();
        Wait(app.Window, "the rewrite made before watch readiness to render", () => Rendered(app.Window, "Built before watch"));
        Console.WriteLine("PASS PDF live preview catches a rewrite between initial read and file-watch readiness");
    }

    // A selection paints one continuous wash per line, spanning letter and word gaps at one height, never overlapping.
    private static void LineHighlights()
    {
        var page = Task.Run(() => PdfEngine.ReadAsync(MinimalPdf(), CancellationToken.None)).GetAwaiter().GetResult().Single();
        var glyphs = page.Boxes.Where(box => box.Width > 0).ToArray();
        var rects = PdfTextLayer.SelectionRects(page.Text, page.Boxes, 0, page.Text.Length - 1);
        Require(rects.Count == 1, $"A one-line multi-word selection paints one highlight, not one per glyph: {rects.Count}.");
        var line = rects[0];
        Require(Math.Abs(line.Left - glyphs.Min(box => box.Left)) < 0.01 && Math.Abs(line.Right - glyphs.Max(box => box.Right)) < 0.01
            && line.Top <= glyphs.Min(box => box.Top) && line.Bottom >= glyphs.Max(box => box.Bottom),
            "The line's highlight spans its first to last glyph, covering the gaps, at the tallest glyph's height.");
        // Two lines of two words each, with ragged glyph heights and a slight overlap between the lines.
        Rect[] boxes =
        [
            new(10, 10, 5, 8), new(16, 12, 5, 6), new(0, 0, 0, 0), new(26, 9, 5, 9), new(32, 11, 5, 7), new(0, 0, 0, 0),
            new(10, 17, 5, 8), new(16, 19, 5, 6), new(0, 0, 0, 0), new(26, 17, 5, 8)
        ];
        var two = PdfTextLayer.SelectionRects("ab cd\nef g", boxes, 0, boxes.Length - 1);
        Require(two.Count == 2, $"Two selected lines paint two highlights: {two.Count}.");
        Require(two[0] == new Rect(10, 9, 27, 9), "The first line spans both words at one height: " + two[0]);
        Require(two[1].Left == 10 && two[1].Right == 31 && two[1].Top >= two[0].Bottom && two[1].Bottom == 25, "The second line spans its words without overlapping the first: " + two[1]);
        Console.WriteLine("PASS PDF selection paints one continuous, non-overlapping highlight per line");
    }

    private static void UnicodeSelection()
    {
        var selection = new PdfSelection();
        var page = new PdfPage(100, 100, "A🚀B", Enumerable.Repeat(new Rect(0, 0, 10, 10), 4).ToArray());
        var layer = new PdfTextLayer(page, selection);
        selection.Start(layer, 1);
        Require(layer.SelectedText == "🚀", "Selecting a surrogate's first unit copies the full Unicode character.");
        selection.Start(layer, 2);
        Require(layer.SelectedText == "🚀", "Selecting a surrogate's second unit cannot copy a broken character.");
    }

    private static void Engine()
    {
        var page = PdfEngine.Read(MinimalPdf()).Single();
        Require(page is { Width: 200, Height: 120 } && page.Text.Contains("ThinkRail PDF", StringComparison.Ordinal), "PDFium reads the page size and its text.");
        var first = page.Text.IndexOf('T');
        Require(page.Boxes[first] is { Width: > 0, Height: > 0 } box && box.Left is > 15 and < 30 && box.Bottom is > 50 and < 65,
            "A character's box is in points from the top-left corner: " + page.Boxes[first]);
        Require(PdfEngine.Render(MinimalPdf(), 2).Single() is { Width: 400, Height: 240 }, "A page rasterizes at the requested scale.");
        using (var stale = new CancellationTokenSource())
        {
            stale.Cancel();
            try { PdfEngine.Render(MinimalPdf(), 6, stale.Token); Require(false, "A canceled render must not draw."); }
            catch (OperationCanceledException) { }
        }
        var rotated = PdfEngine.Read(PagesPdf(["Turned"], rotation: 90)).Single();
        Require(rotated is { Width: 120, Height: 200 } && rotated.Boxes[0] is { Left: > 50 and < 65, Top: > 15 and < 30, Height: > 5, Width: > 5 },
            "Rotated text boxes follow the rendered page: " + rotated.Boxes[0]);
        var cropped = PdfEngine.Read(PagesPdf(["Cropped"], cropBox: "10 20 180 110")).Single();
        Require(cropped is { Width: 170, Height: 90 } && cropped.Boxes[0] is { Left: > 5 and < 20, Bottom: > 40 and < 55 },
            "Cropped text boxes follow the visible page origin: " + cropped.Boxes[0]);
        var unicode = PdfEngine.Read(PagesPdf(["AB"], unicode: true)).Single();
        Require(unicode.Text == "🚀é" && unicode.Boxes.Count == unicode.Text.Length && unicode.Boxes[0] == unicode.Boxes[1] && unicode.Boxes[2].Left > unicode.Boxes[0].Left,
            "Native Unicode extraction preserves astral characters, accents and one box per UTF16 unit: " + unicode.Text);
        var refused = false;
        try { PdfEngine.Read("not a pdf"u8.ToArray()); }
        catch (PdfException error) { refused = error.Message.Length > 0; }
        Require(refused, "Bytes that are not a PDF are refused with a reason.");
        Console.WriteLine("PASS PDF preview engine: page size, text and character boxes, rasterizing at a scale, refusing a non-PDF");
    }

    private static void DragScrolling()
    {
        var selection = new PdfSelection();
        var pages = new StackPanel { Spacing = 12 };
        for (var index = 0; index < 8; index++)
        {
            var text = $"Page {index + 1}";
            pages.Children.Add(new PdfTextLayer(new PdfPage(200, 120, text,
                Enumerable.Range(0, text.Length).Select(character => new Rect(20 + character * 12, 50, 12, 18)).ToArray()), selection)
            { Width = 200, Height = 120 });
        }
        var scroll = new ScrollViewer { Content = pages };
        var window = new Window { Width = 300, Height = 220, Content = scroll };
        try
        {
            window.Show();
            var first = (PdfTextLayer)pages.Children[0];
            E2eWorkspace.Until(() => first.Bounds.Height > 0 && scroll.Viewport.Height > 0 && scroll.Extent.Height > scroll.Viewport.Height,
                $"the eight page layers to be laid out (first {first.Bounds}, viewport {scroll.Viewport}, extent {scroll.Extent})");
            var start = first.TranslatePoint(new Point(20, 60), window)!.Value;
            var below = scroll.TranslatePoint(new Point(100, scroll.Bounds.Height + 30), window)!.Value;
            window.MouseMove(start); window.MouseDown(start, MouseButton.Left); window.MouseMove(below);
            E2eWorkspace.Until(() => scroll.Offset.Y > 500 && selection.SelectedText.Contains("Page 5", StringComparison.Ordinal));
            window.MouseUp(below, MouseButton.Left);
            var stopped = scroll.Offset;
            E2eWorkspace.Settle(100);
            Require(scroll.Offset == stopped, "Releasing a drag stops scrolling.");
            var last = (PdfTextLayer)pages.Children[7];
            var bottom = scroll.Extent.Height - scroll.Viewport.Height;
            scroll.Offset = new Vector(0, bottom);
            E2eWorkspace.Until(() => Math.Abs(scroll.Offset.Y - bottom) < 1,
                $"the scroller to reach the bottom at {bottom} (offset {scroll.Offset}, extent {scroll.Extent}, viewport {scroll.Viewport})");
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var end = last.TranslatePoint(new Point(90, 60), window)!.Value;
            Require(end.Y > 0 && end.Y < window.Bounds.Height, "The backward drag starts on the visible last page.");
            var above = scroll.TranslatePoint(new Point(0, -30), window)!.Value;
            window.MouseMove(end); window.MouseDown(end, MouseButton.Left); window.MouseMove(above);
            E2eWorkspace.Until(() => scroll.Offset.Y < 50 && selection.SelectedText.Contains("Page 1", StringComparison.Ordinal));
            scroll.Content = null;
            E2eWorkspace.Until(() => TopLevel.GetTopLevel(first) is null, "the page layers to detach from the window");
            var detached = scroll.Offset;
            E2eWorkspace.Settle(100);
            Require(scroll.Offset == detached, "Detaching the selection layer stops its scroll timer.");
            window.MouseUp(above, MouseButton.Left);
            Console.WriteLine("PASS PDF selection scrolling: stationary captured pointer crosses hidden pages in both directions, release and detach stop scrolling");
        }
        finally { window.Close(); }
    }

    // Waits for an observable condition and, on a timeout, says what it waited for together with the preview's state.
    private static void Wait(Control scope, string waitingFor, Func<bool> condition)
    {
        try { E2eWorkspace.Until(() => { Dispatcher.UIThread.RunJobs(); return condition(); }, waitingFor); }
        catch (InvalidOperationException timeout) { throw new InvalidOperationException($"{timeout.Message}\nPDF preview state: {State(scope)}", timeout); }
    }

    private static string State(Control scope)
    {
        var all = scope.GetLogicalDescendants().OfType<Control>().ToArray();
        var preview = all.OfType<PdfPreview>().FirstOrDefault();
        var rasters = all.OfType<Image>().Where(image => image.Name == "PdfPage").Select(image => image.Source is Bitmap bitmap ? $"{bitmap.PixelSize.Width}x{bitmap.PixelSize.Height}" : "none");
        var names = all.Where(item => !string.IsNullOrEmpty(item.Name) && item.Name.StartsWith("Pdf", StringComparison.Ordinal)).Select(item => item.Name + (item.IsEffectivelyVisible ? "" : "(hidden)"));
        return $"controls [{string.Join(", ", names)}]; loading {preview?.Loading}; pending stage {preview?.Stage}; idle {preview?.Idle}; scale {preview?.Scale}; renders {preview?.Renders}; text layers {all.OfType<PdfTextLayer>().Count()}; rasters [{string.Join(", ", rasters)}]; first text \"{FirstPageText(scope)}\"";
    }

    private static T Find<T>(Control scope, string name) where T : Control
    {
        Wait(scope, $"{typeof(T).Name} named {name} to exist exactly once", () =>
        {
            (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
            return scope.GetLogicalDescendants().OfType<T>().Count(item => item.Name == name) == 1;
        });
        return scope.GetLogicalDescendants().OfType<T>().Single(item => item.Name == name);
    }

    // Every page has its text layer and its raster, and no read, rasterization or zoom settle is still under way.
    private static bool Rendered(Control window, string? text = null, int? pageCount = null)
    {
        var preview = window.GetLogicalDescendants().OfType<PdfPreview>().FirstOrDefault();
        var layers = window.GetLogicalDescendants().OfType<PdfTextLayer>().ToArray();
        var images = window.GetLogicalDescendants().OfType<Image>().Where(image => image.Name == "PdfPage").ToArray();
        return preview is { Idle: true, Loading: false } && layers.Length > 0 && layers.Length == images.Length && images.All(image => image.Source is Bitmap)
            && (pageCount is null || layers.Length == pageCount) && (text is null || layers[0].Text.Contains(text, StringComparison.Ordinal));
    }

    private static bool Has(Control scope, string name)
    {
        Dispatcher.UIThread.RunJobs(); (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return scope.GetLogicalDescendants().OfType<Control>().Any(item => item.Name == name && item.IsEffectivelyVisible);
    }

    private static int RasterWidth(Control window) => window.GetLogicalDescendants().OfType<Image>().FirstOrDefault(image => image.Name == "PdfPage")?.Source is Bitmap { PixelSize.Width: var width } ? width : 0;

    private static string FirstPageText(Control window) => window.GetLogicalDescendants().OfType<PdfTextLayer>().FirstOrDefault()?.Text ?? "";

    private static void EndToEnd(string root, bool remote)
    {
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        var target = Path.Combine(workspace, "sample.pdf");
        File.WriteAllBytes(target, MinimalPdf());
        File.WriteAllBytes(Path.Combine(workspace, "other.pdf"), MinimalPdf("Other PDF"));
        File.WriteAllText(Path.Combine(workspace, "notes.txt"), "PDF navigation fixture.");
        var server = remote ? RemoteServer.Create(workspace, IPAddress.Loopback, 0, "pdf-ui", Path.Combine(root, "state")) : null;
        try
        {
            if (server is not null) Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
            using var app = server is null ? new E2eWorkspace(workspace, profileRoot: Path.Combine(root, "profile"))
                : new E2eWorkspace(new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
                    "pdf-ui", workspace, Path.Combine(root, "profile"), workspace);
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
            if (remote) app.ShowTool("files");
            EndToEnd(app, target);
            Console.WriteLine($"PASS PDF preview {(remote ? "remote" : "local")} host lifecycle and live file revisions");
        }
        finally
        {
            if (server is not null) Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Switching to another tab and back keeps the loaded document: no loading state, no re-rasterization, the same
    /// page bitmap, zoom and scroll; a change on disk while hidden still reloads on return; closing the tab releases it.
    /// </summary>
    private static void TabSwitch(E2eWorkspace app, string target)
    {
        var window = app.Window;
        var preview = window.GetLogicalDescendants().OfType<PdfPreview>().Single();
        Wait(window, "the PDF to be rendered before the tab switch", () => Rendered(window));
        var unzoomed = RasterWidth(window);
        app.Click(Find<Button>(window, "PdfZoomIn"));
        Wait(window, $"the zoomed raster to grow past {unzoomed}px", () => preview.Scale > 1 && RasterWidth(window) > unzoomed && preview.Idle);
        var viewport = Find<ScrollViewer>(window, "PdfPreviewScroll");
        viewport.Offset = new Vector(viewport.Offset.X, Math.Max(0, viewport.Extent.Height - viewport.Viewport.Height) / 2);
        var (offset, scale, renders, image) = (viewport.Offset, preview.Scale, preview.Renders, Find<Image>(window, "PdfPage").Source);
        app.Open("notes.txt", keep: true);
        E2eWorkspace.Until(() => !preview.IsEffectivelyVisible || TopLevel.GetTopLevel(preview) is null);
        app.Open("sample.pdf", keep: true);
        var sawLoading = false;
        E2eWorkspace.Until(() => { sawLoading |= TopLevel.GetTopLevel(preview) is not null && preview.Loading; return preview.IsEffectivelyVisible && TopLevel.GetTopLevel(preview) is not null; });
        Dispatcher.UIThread.RunJobs();
        sawLoading |= preview.Loading;
        Require(!sawLoading, "Switching back to a PDF tab must not show \"Loading PDF\".");
        Require(window.GetLogicalDescendants().OfType<PdfPreview>().Single() == preview && Find<Image>(window, "PdfPage").Source == image && image is not null
            && preview.Renders == renders && preview.Scale == scale && viewport.Offset == offset,
            $"Switching back keeps the rendered pages, zoom and scroll (renders {renders}->{preview.Renders}, scale {scale}->{preview.Scale}, offset {offset}->{viewport.Offset}).");
        // A change made while the tab is hidden is shown on return.
        app.Open("notes.txt", keep: true);
        E2eWorkspace.Until(() => TopLevel.GetTopLevel(preview) is null);
        File.WriteAllBytes(target, MinimalPdf("Hidden edit"));
        app.Open("sample.pdf", keep: true);
        Wait(window, "the edit made while hidden to show \"Hidden edit\" on return", () => Rendered(window, "Hidden edit"));
        app.Click(Find<Button>(window, "PdfZoomReset"));
        // Closing the tab releases the document, its rasters and its revision watch.
        var tab = app.Find<Button>("Tab_file_sample.pdf").GetLogicalAncestors().OfType<Grid>().First(grid => grid.Name?.StartsWith("DockTab_", StringComparison.Ordinal) == true);
        app.Click(tab.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "CloseTab"));
        E2eWorkspace.Until(() => preview.Released);
        app.Open("sample.pdf", keep: true);
        Wait(window, "the reopened PDF to show \"Hidden edit\"", () => Rendered(window, "Hidden edit"));
        File.WriteAllBytes(target, MinimalPdf("By hand"));
        Wait(window, "the reopened PDF to follow the rewrite to \"By hand\"", () => Rendered(window, "By hand"));
        Require(Find<TextBlock>(window, "PdfZoomLevel").Text == "100%", "A reopened PDF starts at 100%.");
        Console.WriteLine("PASS PDF tab switch keeps the document, pages, zoom and scroll; hidden edits reload; closing releases");
    }

    private static void EndToEnd(E2eWorkspace app, string target)
    {
        var window = app.Window;
        var loader = app.Workbench.PluginLoader;
        Require(!loader.Registry.Active.Contains("pdf-preview"), "PDF is core functionality, absent from the plugin roster.");

        // A PDF renders through PDFium, and zooming rasterizes it again, larger.
        app.Open("sample.pdf", keep: true);
        E2eWorkspace.Until(() => app.Tabs.Any(tab => tab.Kind == "file" && tab.Path == "sample.pdf"));
        Wait(window, "sample.pdf to render its page", () => Rendered(window));
        var before = RasterWidth(window);
        var preview = window.GetLogicalDescendants().OfType<PdfPreview>().Single();
        Require(Find<TextBlock>(window, "PdfZoomLevel").Text == "100%" && Find<TextBlock>(window, "PdfPageCount").Text == "1 page", "The toolbar starts at 100% and counts the page.");
        app.Click(Find<Button>(window, "PdfZoomIn"));
        Require(Find<TextBlock>(window, "PdfZoomLevel").Text != "100%", "Zooming in changes the level.");
        Wait(window, $"the zoomed raster to grow past {before}px", () => RasterWidth(window) > before);
        app.Click(Find<Button>(window, "PdfZoomReset"));
        Require(Find<TextBlock>(window, "PdfZoomLevel").Text == "100%", "Reset returns to 100%.");
        Wait(window, $"the reset raster to return to {before}px", () => RasterWidth(window) == before && preview.Idle);

        var viewport = Find<ScrollViewer>(window, "PdfPreviewScroll");
        var wheelPoint = viewport.TranslatePoint(new Point(viewport.Bounds.Width / 2, 80), window)!.Value;
        window.MouseWheel(wheelPoint, new Vector(0, -1));
        Require(preview.Scale == 1, "An unmodified wheel scrolls without zooming the PDF.");
        var scrollBefore = viewport.Offset;
        window.MouseWheel(wheelPoint, new Vector(0, 1), RawInputModifiers.Control);
        Require(preview.Scale > 1 && preview.Scale < 1.2 && viewport.Offset == scrollBefore, "Control-wheel zooms by a bounded step and consumes scrolling.");
        window.MouseWheel(wheelPoint, new Vector(0, -1), RawInputModifiers.Meta);
        Require(Math.Abs(preview.Scale - 1) < 0.001, "Command-wheel reverses the same zoom step.");
        var appZoom = window.Preferences.Zoom;
        foreach (var pinchTarget in new Control[] { Find<Image>(window, "PdfPage"), Find<Border>(window, "PdfToolbar") })
        {
            var pinch = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, pinchTarget,
                new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, default, 0,
                new PointerPointProperties(), KeyModifiers.None, new Vector(0.2, 0));
            var pdfZoom = preview.Scale;
            pinchTarget.RaiseEvent(pinch);
            Require(pinch.Handled && Math.Abs(preview.Scale - pdfZoom * 1.2) < 0.001 && window.Preferences.Zoom == appZoom,
                "Pinch over PDF content and toolbar must zoom only the PDF, leaving app zoom unchanged.");
        }
        for (var index = 0; index < 20; index++) app.Click(Find<Button>(window, "PdfZoomIn"), freshGesture: false);
        Require(preview.Scale == 6, "Toolbar zoom is capped at 600%.");
        for (var index = 0; index < 45; index++) app.Click(Find<Button>(window, "PdfZoomOut"), freshGesture: false);
        Require(preview.Scale == 0.25, "Toolbar zoom is bounded at 25%.");
        app.Click(Find<Button>(window, "PdfZoomReset"));
        Wait(window, $"the raster to return to {before}px at scale 1", () => RasterWidth(window) == before && preview.Scale == 1 && preview.Idle);

        // The image is a picture of the page; the text a reader copies is the layer over it, selected by dragging.
        Wait(window, "the single page's text layer and raster", () => Rendered(window, "ThinkRail PDF", 1));
        var layer = window.GetLogicalDescendants().OfType<PdfTextLayer>().Single();
        Require(layer.Text.Contains("ThinkRail PDF", StringComparison.Ordinal), "The text layer carries the page's words.");
        var input = TopLevel.GetTopLevel(layer)!;
        layer.BringIntoView();
        Dispatcher.UIThread.RunJobs(); input.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var from = layer.TranslatePoint(new Point(2, layer.Bounds.Height * 0.45), input)!.Value;
        var to = layer.TranslatePoint(new Point(layer.Bounds.Width - 2, layer.Bounds.Height * 0.45), input)!.Value;
        input.MouseMove(from); input.MouseDown(from, MouseButton.Left);
        input.MouseMove(to); input.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Require(layer.SelectedText.Contains("ThinkRail PDF", StringComparison.Ordinal), "Dragging across the line selects its text: " + layer.SelectedText);

        // A PDF is not text: the Markdown chrome does not belong to it, and it owns its own toolbar instead.
        Require(!Has(window, "MarkdownPreviewMode") && !Has(window, "MarkdownPreview") && Has(window, "PdfToolbar"), "A PDF shows its toolbar and no Markdown chrome.");

        // A rewritten PDF shows its new bytes without reopening the tab.
        File.WriteAllBytes(target, MinimalPdf("Recompiled now"));
        Wait(window, "the rewritten PDF to show \"Recompiled now\"", () => Rendered(window, "Recompiled now"));
        // The way a compiler does it: the file goes away and comes back under a rename.
        File.Delete(target);
        File.WriteAllBytes(target + ".tmp", MinimalPdf("Second pass"));
        File.Move(target + ".tmp", target);
        Wait(window, "the renamed-in PDF to show \"Second pass\"", () => Rendered(window, "Second pass"));
        // And the toolbar can ask again, for the bytes a watch never told it about.
        File.WriteAllBytes(target, MinimalPdf("By hand"));
        app.Click(Find<Button>(window, "PdfReload"));
        Wait(window, "Reload from disk to show \"By hand\"", () => Rendered(window, "By hand"));

        TabSwitch(app, target);
        // Bytes that stop being a PDF for a while (a compiler empties the file first) change which fallback view fits,
        // Source or File, but never replace the preview. The toggle follows the document's own reload, so waiting for it
        // proves that reload has landed and not only the preview's revision watch.
        preview = window.GetLogicalDescendants().OfType<PdfPreview>().Single();
        app.Click(Find<Button>(window, "PdfZoomIn"));
        var zoomed = preview.Scale;
        File.WriteAllBytes(target, "not a PDF"u8.ToArray());
        Wait(window, "the unreadable PDF to show the error beside the Source view", () => Has(window, "PdfPreviewError") && Has(window, "ViewToggle_code") && preview.Idle);
        Require(!Has(window, "PdfToolbar"), "An unreadable PDF replaces its toolbar with an error and retry.");
        app.Click(Find<Button>(window, "PdfRetry"));
        Wait(window, "the retry of the unreadable PDF to fail again", () => Has(window, "PdfPreviewError") && preview.Idle);
        File.WriteAllBytes(target, MinimalPdf("Recovered PDF"));
        Wait(window, "the recovered PDF to render beside the File view", () => Has(window, "ViewToggle_binary") && Rendered(window, "Recovered PDF"));
        Require(window.GetLogicalDescendants().OfType<PdfPreview>().Single() == preview && preview.Scale == zoomed && !Has(window, "ViewToggle_code"),
            $"A PDF that was unreadable for a while keeps its preview and zoom (same view {window.GetLogicalDescendants().OfType<PdfPreview>().Single() == preview}, scale {zoomed}->{preview.Scale}).");
        app.Click(Find<Button>(window, "PdfZoomReset"));

        File.WriteAllBytes(target, PagesPdf(["First page", "Second page"]));
        // A write can reach the watch more than once, and each read replaces the page layers: wait until both pages are
        // rasterized and no read is pending, then take the layers that stay.
        Wait(window, "both pages of the rewritten PDF to be shown and rasterized with no read pending", () => Rendered(window, "First page", 2));
        var layers = window.GetLogicalDescendants().OfType<PdfTextLayer>().ToArray();
        Wait(window, "both page layers to be attached and laid out inside the window", () =>
        {
            window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return layers.All(item => TopLevel.GetTopLevel(item) is not null && item.Bounds.Width > 4 && item.Bounds.Height > 0
                && item.TranslatePoint(new Point(2, item.Bounds.Height * 0.45), window) is { } at && window.Bounds.Contains(at));
        });
        var firstPoint = layers[0].TranslatePoint(new Point(2, layers[0].Bounds.Height * 0.45), window)!.Value;
        var lastPoint = layers[1].TranslatePoint(new Point(layers[1].Bounds.Width - 2, layers[1].Bounds.Height * 0.45), window)!.Value;
        window.MouseMove(firstPoint); window.MouseDown(firstPoint, MouseButton.Left);
        window.MouseMove(lastPoint); window.MouseUp(lastPoint, MouseButton.Left);
        Require(layers[0].SelectedText.Contains("First page", StringComparison.Ordinal) && layers[0].SelectedText.Contains("Second page", StringComparison.Ordinal),
            "A captured drag crosses page boundaries and selects both pages: " + layers[0].SelectedText
            + $" [from {firstPoint} to {lastPoint}; layer bounds {layers[0].Bounds} / {layers[1].Bounds}; attached {(TopLevel.GetTopLevel(layers[0]) is not null)}/{(TopLevel.GetTopLevel(layers[1]) is not null)}; layers now {window.GetLogicalDescendants().OfType<PdfTextLayer>().Count()}, same {window.GetLogicalDescendants().OfType<PdfTextLayer>().SequenceEqual(layers)}; text {layers[0].Text.Length}/{layers[1].Text.Length}]");
        window.MouseMove(lastPoint); window.MouseDown(lastPoint, MouseButton.Left);
        window.MouseMove(firstPoint); window.MouseUp(firstPoint, MouseButton.Left);
        Require(layers[1].SelectedText.Contains("First page", StringComparison.Ordinal) && layers[1].SelectedText.Contains("Second page", StringComparison.Ordinal),
            "Backward selection crosses page boundaries too.");
        window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        var copied = window.Clipboard!.TryGetTextAsync();
        E2eWorkspace.Until(() => copied.IsCompleted);
        Require(copied.GetAwaiter().GetResult() == layers[1].SelectedText, "Copy carries the selection across both pages.");
        window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        window.KeyRelease(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        Require(layers[1].SelectedText.Contains("First page", StringComparison.Ordinal) && layers[1].SelectedText.Contains("Second page", StringComparison.Ordinal),
            "Select All includes the entire PDF, not just the focused page.");

        File.WriteAllBytes(target, PagesPdf(["AB"], unicode: true));
        Wait(window, "the Unicode PDF to render", () => Rendered(window, pageCount: 1) && FirstPageText(window) == "🚀é");
        var unicodeLayer = window.GetLogicalDescendants().OfType<PdfTextLayer>().Single();
        unicodeLayer.Focus();
        window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        window.KeyRelease(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        var unicodeCopy = window.Clipboard!.TryGetTextAsync();
        E2eWorkspace.Until(() => unicodeCopy.IsCompleted);
        Require(unicodeCopy.GetAwaiter().GetResult() == "🚀é", "The native PDF's astral character and accent survive selection and clipboard copying.");

        var pane = window.GetLogicalDescendants().OfType<Tereditor.UI.Resources.ResourcePane>().Single();
        Require(pane.Candidates.Contains("tereditor/pdf") && pane.Candidates.Contains("tereditor/binary"),
            "Core PDF preview retains the binary fallback as a renderer choice.");
        pane.Select("tereditor/binary");
        Require(pane.Selected == "tereditor/binary", "The binary fallback can be selected.");
        pane.Select("tereditor/pdf");
        Wait(window, "the PDF renderer to show a page again", () => Rendered(window));
        app.Open("other.pdf", keep: true);
        E2eWorkspace.Until(() => app.Tabs.Any(tab => tab.Kind == "file" && tab.Path == "other.pdf"));
        Wait(window, "other.pdf to render its page", () => Rendered(window, "Other PDF"));
        Console.WriteLine("PASS core PDF preview end to end: render, zoom, selection, live revisions, retry and binary fallback");
    }
}