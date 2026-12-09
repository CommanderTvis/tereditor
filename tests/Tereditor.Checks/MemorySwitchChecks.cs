using System.Globalization;
using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Core;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI;
using Tereditor.UI.State;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The memory switches (scripts/README.md, "Memory switches"): unset or invalid values keep today's behavior, curtain overlays
/// draw the same pixels as the opacity mask over a solid background and leave the mask where the background is not solid, and the
/// mask counter's arithmetic. Also prints the opacity masks a headless workbench shows, with the scratch layer each takes at 2x.
/// </summary>
internal static class MemorySwitchChecks
{
    internal static void Run(string root)
    {
        Parsing();
        ScratchSizes();
        SkiaDump();
        var original = QuietScroll.OverlayCurtains;
        try
        {
            Curtains();
            Inventory(root);
        }
        finally { QuietScroll.OverlayCurtains = original; }
        Console.WriteLine("PASS memory switches");
    }

    private static void Parsing()
    {
        Require(MemorySwitches.Read(_ => null) == MemorySwitches.Default && MemorySwitches.Default.Active().Count == 0 && MemorySwitches.Default.SkiaGpuBytes is null
            && MemorySwitches.Default is { GpuPurgeSeconds: MemorySwitches.DefaultPurgeSeconds, CurtainOverlays: false, SkiaCpuMegabytes: null },
            "Unset memory switches must keep the defaults: the idle GPU purge on, the rest off.");
        foreach (var off in new[] { "off", "0", " off " })
        {
            var read = MemorySwitches.Read(name => name == MemorySwitches.GpuPurgeVariable ? off : null);
            Require(read.GpuPurgeSeconds is null && read.Active().SequenceEqual([MemorySwitches.GpuPurgeVariable + "=off"]), $"'{off}' must turn the idle GPU purge off: {read}.");
        }
        var values = new Dictionary<string, string>
        {
            [MemorySwitches.SkiaGpuVariable] = "16",
            [MemorySwitches.SkiaCpuVariable] = " 8 ",
            [MemorySwitches.GpuPurgeVariable] = "60",
            [MemorySwitches.CurtainOverlaysVariable] = "1",
        };
        var on = MemorySwitches.Read(values.GetValueOrDefault);
        Require(on == new MemorySwitches(16, 8, 60, true) && on.SkiaGpuBytes == 16L << 20 && on.Active().Count == 4, "The memory switches did not read their values: " + on);
        var small = MemorySwitches.Read(_ => "3");
        Require(small is { SkiaGpuMegabytes: null, SkiaCpuMegabytes: null, GpuPurgeSeconds: 3 }, "A cache budget under 4 MB must be ignored; 3 seconds is a valid purge age: " + small);
        foreach (var bad in new[] { "", "abc", "-5", "1e3", "16.5", "99999", "0x10" })
        {
            var read = MemorySwitches.Read(_ => bad);
            Require(read == MemorySwitches.Default, $"The memory switch value '{bad}' must be ignored, not read as {read}.");
        }
        Require(MemorySwitches.Variables.All(name => name.StartsWith("TEREDITOR_MEMORY_", StringComparison.Ordinal)), "Every memory switch is named TEREDITOR_MEMORY_*.");
    }

    private static void ScratchSizes()
    {
        foreach (var (pixels, expected) in new[] { (1.0, 16), (16.0, 16), (17.0, 32), (600.0, 1024), (1024.0, 1024), (1025.0, 1536), (1536.0, 1536), (1537.0, 2048), (3000.0, 3072), (3200.0, 4096) })
            Require(MemoryCounters.ScratchSize(pixels) == expected, $"A scratch side of {pixels} px must round to {expected}, not {MemoryCounters.ScratchSize(pixels)}.");
    }

    // One scrolled list over a solid background, drawn with the mask and then with the overlay: the pixels must match.
    private static void Curtains()
    {
        var background = Color.FromRgb(0x1E, 0x22, 0x2A);
        static (Window Window, ScrollViewer Viewer) Open(IBrush brush, IBrush? viewerBackground = null)
        {
            // Rows narrower than the viewer, so its own background shows beside them and fades with them.
            var rows = new StackPanel { Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
            for (var index = 0; index < 60; index++)
                rows.Children.Add(new Border { Height = 20, Background = new SolidColorBrush(Color.FromRgb((byte)(index * 4), (byte)(200 - index * 3), 0x90)) });
            // Hidden scroll bars still scroll and clip; shown ones fade in on a timer, which two frames would catch at different points.
            var viewer = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Background = viewerBackground };
            var window = new Window { Width = 300, Height = 400, Content = new Border { Background = brush, Child = viewer } };
            window.Show();
            Settle(window);
            viewer.Offset = new Vector(0, 300);
            Settle(window);
            return (window, viewer);
        }

        QuietScroll.OverlayCurtains = false;
        var (masked, maskedViewer) = Open(new SolidColorBrush(background));
        Require(maskedViewer.Presenter is ScrollContentPresenter { OpacityMask: not null }, "A clipped list draws its curtains as a mask by default.");
        var count = new MemoryCounters.MaskCount();
        MemoryCounters.CountMasks(masked, ref count, scale: 2);
        Require(count is { Views: 1, Overlays: 0 } && count.Bytes == 1024L * 1024 * 4, "The mask counter must see one 600x800 px layer (a 1024x1024 scratch texture): " + Describe(count));
        var expected = Pixels(masked);
        masked.Close();

        QuietScroll.OverlayCurtains = true;
        var (overlaid, overlaidViewer) = Open(new SolidColorBrush(background));
        var presenter = (ScrollContentPresenter)overlaidViewer.Presenter!;
        Require(presenter.OpacityMask is null, "With overlay curtains on, a list over a solid background has no mask.");
        var panel = (Panel)presenter.Parent!;
        var overlay = panel.Children.FirstOrDefault(QuietScroll.IsOverlay);
        Require(overlay is not null && panel.Children.IndexOf(overlay) == panel.Children.IndexOf(presenter) + 1 && !overlay.IsHitTestVisible,
            "The curtain overlay sits right above the content, below the scroll bars, and takes no input.");
        Require(panel.Children.Skip(panel.Children.IndexOf(overlay!) + 1).OfType<ScrollBar>().Any(), "The scroll bars stay above the curtain overlay.");
        count = new MemoryCounters.MaskCount();
        MemoryCounters.CountMasks(overlaid, ref count, scale: 2);
        Require(count is { Views: 0, Overlays: 1 }, "The counters must see the overlay instead of the mask: " + Describe(count));
        var actual = Pixels(overlaid);
        var worst = 0;
        for (var index = 0; index < expected.Length; index++) worst = Math.Max(worst, Math.Abs(expected[index] - actual[index]));
        Require(expected.Length == actual.Length && worst <= 2, $"Overlay curtains must draw what the mask draws over a solid background; the largest channel difference is {worst}.");
        // Scrolled to the top: the top curtain goes, the bottom one stays.
        overlaidViewer.Offset = default;
        Settle(overlaid);
        Require(presenter.OpacityMask is null && QuietScroll.IsOverlay(overlay!), "At the top the overlay keeps the bottom curtain.");
        overlaid.Close();

        // A viewer with its own background over a different pane: the mask fades both into the pane's color, so must the overlay.
        QuietScroll.OverlayCurtains = false;
        var (ownMasked, _) = Open(new SolidColorBrush(background), Brushes.DarkRed);
        var ownExpected = Pixels(ownMasked);
        ownMasked.Close();
        QuietScroll.OverlayCurtains = true;
        var (ownOverlaid, ownViewer) = Open(new SolidColorBrush(background), Brushes.DarkRed);
        Require(ownViewer.Presenter is ScrollContentPresenter { OpacityMask: null }, "A viewer with its own background over a solid pane takes the overlay.");
        var ownActual = Pixels(ownOverlaid);
        worst = 0;
        for (var index = 0; index < ownExpected.Length; index++) worst = Math.Max(worst, Math.Abs(ownExpected[index] - ownActual[index]));
        Require(ownExpected.Length == ownActual.Length && worst <= 2, $"Overlay curtains over a viewer with its own background must fade into the pane's color as the mask does; the largest channel difference is {worst}.");
        ownOverlaid.Close();

        var gradient = new LinearGradientBrush { GradientStops = { new GradientStop(Colors.Black, 0), new GradientStop(Colors.White, 1) } };
        var (fallback, fallbackViewer) = Open(gradient);
        Require(fallbackViewer.Presenter is ScrollContentPresenter { OpacityMask: not null }, "Over a gradient background the curtains stay a mask, even with overlays on.");
        fallback.Close();
        var (translucent, translucentViewer) = Open(new SolidColorBrush(Color.FromArgb(0x80, 0x10, 0x10, 0x10)));
        Require(translucentViewer.Presenter is ScrollContentPresenter { OpacityMask: not null }, "Over a translucent background the curtains stay a mask.");
        translucent.Close();
    }

    // A workbench at the Mac's window size (1440x920 points, 2x), with an explorer long enough to scroll: every opacity mask it
    // shows and the scratch layer each takes, once with masks and once with overlay curtains.
    private static void Inventory(string root)
    {
        var directory = Path.Combine(root, "memory-switches");
        Directory.CreateDirectory(directory);
        for (var index = 0; index < 120; index++) File.WriteAllText(Path.Combine(directory, $"file-{index:000}.txt"), "text");
        foreach (var overlays in new[] { false, true })
        {
            QuietScroll.OverlayCurtains = overlays;
            var window = new WorkbenchWindow(new ProjectServices(directory), directory, new ProfileStore(directory + (overlays ? "-overlay" : "-mask") + "-profile"), E2E.E2eTerminals.Plain);
            window.Width = 1440; window.Height = 920; window.Show();
            Until(() => window.WorkspaceMounted);
            for (var pass = 0; pass < 20; pass++) Settle(window);
            var count = new MemoryCounters.MaskCount();
            MemoryCounters.CountMasks(window, ref count, scale: 2);
            Console.WriteLine($"MASKS {(overlays ? "overlay curtains" : "default")}: {Describe(count)}");
            if (!overlays) Probe(window);
            foreach (var visual in window.GetVisualDescendants().Where(visual => visual.IsEffectivelyVisible && visual.OpacityMask is not null))
            {
                var size = visual.Bounds.Size;
                var bytes = (long)MemoryCounters.ScratchSize(size.Width * 2) * MemoryCounters.ScratchSize(size.Height * 2) * 4;
                if (visual is ScrollContentPresenter)
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"MASK curtain {Owner(visual)} {size.Width:0}x{size.Height:0} pt, layer {bytes / 1048576.0:0.0} MB"));
            }
            window.Close();
            Settle(window);
        }
    }

    // The counters' probe reaches a real workbench window: it walks the tree, and the 1x1 probe in the overlay layer is drawn by
    // the next frame. Headless Skia has no GPU context, so the Skia values stay unmeasured (NaN in the counters), never 0.
    private static void Probe(WorkbenchWindow window)
    {
        var (walks, draws, gpu) = (MemoryCounters.TreeProbes, MemoryCounters.ProbeDraws, MemoryCounters.SkiaProbes);
        MemoryCounters.Probe([window]);
        Require(MemoryCounters.TreeProbes == walks + 1, "The memory probe did not walk the window.");
        for (var pass = 0; pass < 20 && MemoryCounters.ProbeDraws == draws; pass++) { using (window.CaptureRenderedFrame()) { } Settle(window); }
        Require(MemoryCounters.ProbeDraws > draws, "The memory probe in the window's overlay layer was never drawn.");
        Require(MemoryCounters.SkiaProbes == gpu, "A headless probe has no GPU context and must not report Skia GPU values.");
    }

    // Skia's memory dump is split by resource type, and exact 4 MiB textures and 32 KiB buffers are counted to compare with the
    // region sizes footprint shows; untyped entries (CPU caches) count only toward the total.
    private static void SkiaDump()
    {
        using var dump = new MemoryCounters.Dump();
        dump.Numeric("skia/gpu_resources/resource_1", "size", "bytes", 4 << 20);
        dump.Text("skia/gpu_resources/resource_1", "type", "Texture");
        dump.Numeric("skia/gpu_resources/resource_1", "purgeable_size", "bytes", 4 << 20);
        dump.Numeric("skia/gpu_resources/resource_2", "size", "bytes", 32 << 10);
        dump.Text("skia/gpu_resources/resource_2", "type", "Buffer");
        dump.Text("skia/gpu_resources/resource_3", "type", "RenderTarget");
        dump.Numeric("skia/gpu_resources/resource_3", "size", "bytes", 1000);
        dump.Numeric("skia/gr_text_blob_cache", "size", "bytes", 100);
        dump.Numeric("skia/gpu_resources/resource_4", "size", "count", 7);
        var totals = dump.Totals();
        Require(totals == ((4 << 20) + (32 << 10) + 1100, (4 << 20) + 1000, 32 << 10, 4 << 20, 1, 1), "The Skia memory dump was summed wrong: " + totals);
    }

    private static string Owner(Visual visual)
    {
        var named = visual.GetVisualAncestors().OfType<Control>().FirstOrDefault(control => !string.IsNullOrEmpty(control.Name) && !control.Name.StartsWith("PART_", StringComparison.Ordinal));
        return named is null ? visual.GetVisualParent()?.GetType().Name ?? "?" : named.GetType().Name + "#" + named.Name;
    }

    private static string Describe(MemoryCounters.MaskCount count) => string.Create(CultureInfo.InvariantCulture,
        $"{count.Views} curtain masks, {count.Overlays} curtain overlays, {count.Icons} masked icons, mask layers at most {count.Bytes / 1048576.0:0.0} MB");

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static byte[] Pixels(Window window)
    {
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
        var pixels = new byte[frame.PixelSize.Width * frame.PixelSize.Height * 4];
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { frame.CopyPixels(new PixelRect(frame.PixelSize), pinned.AddrOfPinnedObject(), pixels.Length, frame.PixelSize.Width * 4); }
        finally { pinned.Free(); }
        return pixels;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}