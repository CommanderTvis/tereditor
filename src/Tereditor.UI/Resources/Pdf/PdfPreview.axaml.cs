using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

using Tereditor.Plugins.UI.Kit;
using Tereditor.Plugins.UI.Kit.Visualization;

namespace Tereditor.UI.Resources.Pdf;

/// <summary>
/// A PDF file's pages, rasterized by PDFium at the zoom they are shown at so text stays sharp, with a selectable text
/// layer over each page, its own toolbar, pinch and Command-wheel zoom, and a reload whenever the file's bytes change.
/// </summary>
internal sealed partial class PdfPreview : UserControl, IResourceBody, IDisposable
{
    // How long the scale has to hold still before the pages are drawn again at it.
    private static readonly TimeSpan RasterSettle = TimeSpan.FromMilliseconds(120);
    private readonly Func<CancellationToken, Task<byte[]>> read;
    private readonly Func<Action<int>, IDisposable> observe;
    private readonly TextBlock pageCount, zoomLevel, loadingText, errorText;
    private readonly StackPanel pages, error;
    private readonly Border toolbar;
    private readonly ScrollViewer scroll;
    private readonly DispatcherTimer settle;
    private readonly List<(PdfPage Page, Border Box, Image Image)> shown = [];
    private CancellationTokenSource? loading, rendering;
    private string loadStage = "read";
    private IDisposable? revisionWatch;
    private byte[]? bytes;
    private double scale = 1;
    private int renders, rasterizing;
    private bool stale, disposed;

    public PdfPreview(Func<CancellationToken, Task<byte[]>> read, Func<Action<int>, IDisposable> observe)
    {
        this.read = read;
        this.observe = observe;
        AvaloniaXamlLoader.Load(this);
        pageCount = this.FindControl<TextBlock>("PdfPageCount")!;
        zoomLevel = this.FindControl<TextBlock>("PdfZoomLevel")!;
        loadingText = this.FindControl<TextBlock>("PdfLoading")!;
        errorText = this.FindControl<TextBlock>("PdfErrorText")!;
        pages = this.FindControl<StackPanel>("PdfPages")!;
        error = this.FindControl<StackPanel>("PdfPreviewError")!;
        toolbar = this.FindControl<Border>("PdfToolbar")!;
        scroll = this.FindControl<ScrollViewer>("PdfPreviewScroll")!;
        WireAction("PdfReload", "refresh", Load);
        WireAction("PdfZoomOut", "subtract", () => ZoomTo(scale / ZoomGesture.ScaleStep));
        WireAction("PdfZoomIn", "add", () => ZoomTo(scale * ZoomGesture.ScaleStep));
        WireAction("PdfZoomReset", "arrowGoBack", () => ZoomTo(1));
        this.FindControl<Button>("PdfRetry")!.Click += (_, _) => Load();
        settle = new DispatcherTimer { Interval = RasterSettle };
        settle.Tick += (_, _) => { settle.Stop(); _ = RasterizeAsync(); };
        // Tunnelled, so the zoom is taken before the scroller treats the same wheel as a scroll.
        scroll.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (!ZoomGesture.IsZoom(e.KeyModifiers)) return;
            e.Handled = true;
            ZoomTo(ZoomGesture.ForWheel(scale, e.Delta.Y));
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerTouchPadGestureMagnifyEvent, (_, e) =>
        {
            e.Handled = true;
            ZoomTo(scale * (1 + e.Delta.X));
        });
        AttachedToVisualTree += (_, _) =>
        {
            if (disposed) return;
            // A compiler rewriting the file is the reason this pane exists: the file's own revision, not the
            // workspace's, so a build writing a dozen other files beside it does not redraw an unchanged document.
            // The watch lives as long as the tab, so a change made while it is hidden is noticed on return.
            revisionWatch ??= observe(_ => { if (TopLevel.GetTopLevel(this) is null) stale = true; else Load(); });
            // Switching back to a tab shows what it held; only a change on disk, or a load the detach cut short, reads again.
            if (stale || (bytes is null && (loading is null || loading.IsCancellationRequested))) { stale = false; Load(); }
        };
        // A hidden tab keeps its document and pages; closing it (Dispose) releases them.
        DetachedFromVisualTree += (_, _) =>
        {
            loading?.Cancel();
            rendering?.Cancel();
            settle.Stop();
        };
    }

    /// <summary>Releases the document, its rasters and the revision watch when the tab closes.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        loading?.Cancel();
        rendering?.Cancel();
        revisionWatch?.Dispose();
        revisionWatch = null;
        settle.Stop();
        bytes = null;
        ClearPages();
    }

    internal bool Loading => loadingText.IsVisible;
    /// <summary>No read, rasterization or pending re-rasterization is under way, for the checks.</summary>
    /// <summary>Which step is pending, for the checks' timeout messages: the file read, the PDF parse, a page render, or none.</summary>
    internal string Stage => rasterizing > 0 ? "render" : loading is null ? "idle" : loadStage;
    internal bool Idle => loading is null && rasterizing == 0 && !settle.IsEnabled;
    internal bool Released => disposed && bytes is null && shown.Count == 0 && revisionWatch is null;

    /// <summary>How many times the pages have been rasterized, for the checks.</summary>
    public object? ViewState => null;

    // The shared revision subscription reloads bytes while preserving zoom and selection controls.
    public bool Reload(ResourceContent content) => true;

    internal int Renders => renders;
    internal double Scale => scale;

    private void WireAction(string name, string icon, Action action)
    {
        var button = this.FindControl<Button>(name)!;
        button.Content = Ui.Icon(icon);
        button.Click += (_, _) => action();
    }

    private void ZoomTo(double next)
    {
        next = ZoomGesture.Clamp(next);
        if (next == scale) return;
        scale = next;
        zoomLevel.Text = $"{Math.Round(scale * 100)}%";
        // The pixels drawn last are stretched at once; the sharp ones arrive when the scale stops moving.
        foreach (var (page, box, _) in shown) (box.Width, box.Height) = (page.Width * scale, page.Height * scale);
        rendering?.Cancel();
        settle.Stop();
        settle.Start();
    }

#pragma warning disable TDT001 // The preview starts a load; nothing awaits it, and it handles its own failures.
    private async void Load()
#pragma warning restore TDT001
    {
        loading?.Cancel();
        var cancel = loading = new CancellationTokenSource();
        error.IsVisible = false;
        toolbar.IsVisible = true;
        loadingText.IsVisible = shown.Count == 0;
        try
        {
            loadStage = "read";
            var read = await this.read(cancel.Token);
            loadStage = "parse";
            // Bytes that did not change keep the pages, bitmaps, zoom and scroll on screen: a project switch or a watch that
            // restarts reports every open file as changed, and redrawing an identical document would only blink.
            if (shown.Count > 0 && bytes is { } current && await Task.Run(() => current.AsSpan().SequenceEqual(read), cancel.Token)) return;
            var parsed = await PdfEngine.ReadAsync(read, cancel.Token);
            // The new pages are drawn before they replace the old ones, so the swap never presents blank paper.
            double target;
            IReadOnlyList<PdfRaster>? rasters;
            // A zoom while the pages are drawn cancels that render; only this load's own cancel ends it.
            do { target = scale; rasters = await RenderAsync(read, target); }
            while (rasters is null && !cancel.IsCancellationRequested);
            if (cancel.IsCancellationRequested || rasters is null) return;
            bytes = read;
            Show(parsed);
            Apply(rasters);
            if (target != scale) await RasterizeAsync();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (DllNotFoundException) { Fail("PDF rendering is not available on this platform."); }
        catch (Exception failure) { Fail(failure.Message); }
        finally
        {
            if (ReferenceEquals(loading, cancel)) loading = null;
            cancel.Dispose();
        }

        void Fail(string message)
        {
            if (cancel.IsCancellationRequested) return;
            errorText.Text = "This PDF could not be read: " + message;
            error.IsVisible = true;
            toolbar.IsVisible = false;
            loadingText.IsVisible = false;
            ClearPages();
        }
    }

    private void ClearPages()
    {
        foreach (var (_, _, image) in shown)
        {
            (image.Source as Bitmap)?.Dispose();
            image.Source = null;
        }
        pages.Children.Clear();
        shown.Clear();
    }

    private void Show(IReadOnlyList<PdfPage> parsed)
    {
        pageCount.Text = parsed.Count == 1 ? "1 page" : $"{parsed.Count} pages";
        loadingText.IsVisible = false;
        ClearPages();
        var selection = new PdfSelection();
        foreach (var page in parsed)
        {
            var image = new Image { Name = "PdfPage", Stretch = Stretch.Fill };
            var surface = new Grid();
            surface.Children.Add(image);
            surface.Children.Add(new PdfTextLayer(page, selection));
            var box = new Border
            {
                Width = page.Width * scale,
                Height = page.Height * scale,
                Background = Ui.PdfPaper,
                BorderBrush = Ui.BorderBrush,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Child = surface
            };
            pages.Children.Add(box);
            shown.Add((page, box, image));
        }
    }

    // Renders every page of source at a zoom, null when a newer render, zoom or detach canceled it.
    private async Task<IReadOnlyList<PdfRaster>?> RenderAsync(byte[] source, double target)
    {
        var density = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        // A render for a scale or a file that has moved on would only hold the PDFium lock against the next read.
        rendering?.Cancel();
        var cancel = rendering = new CancellationTokenSource();
        rasterizing++;
        try { return await PdfEngine.RenderAsync(source, target * density, cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return null; }
        finally
        {
            rasterizing--;
            if (ReferenceEquals(rendering, cancel)) rendering = null;
            cancel.Dispose();
        }
    }

    private async Task RasterizeAsync()
    {
        if (bytes is not { } source || shown.Count == 0) return;
        var target = scale;
        if (await RenderAsync(source, target) is not { } rasters) return;
        // A newer read or zoom has superseded this one.
        if (!ReferenceEquals(source, bytes) || target != scale || rasters.Count != shown.Count) return;
        Apply(rasters);
    }

    private void Apply(IReadOnlyList<PdfRaster> rasters)
    {
        if (rasters.Count != shown.Count) return;
        for (var index = 0; index < rasters.Count; index++)
        {
            var raster = rasters[index];
            var handle = GCHandle.Alloc(raster.Pixels, GCHandleType.Pinned);
            try
            {
                var previous = shown[index].Image.Source as Bitmap;
                // 96 DPI whatever the display's density: the pixel size already carries it, and saying it twice crops the page.
                shown[index].Image.Source = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, handle.AddrOfPinnedObject(),
                    new PixelSize(raster.Width, raster.Height), new Vector(96, 96), raster.Stride);
                previous?.Dispose();
            }
            finally { handle.Free(); }
        }
        renders++;
    }
}