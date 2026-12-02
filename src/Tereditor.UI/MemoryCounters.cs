#if !ANDROID && !BROWSER
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Ghostty.Avalonia;

using SkiaSharp;

namespace Tereditor.UI;

/// <summary>
/// Memory counters for `dotnet-counters` (provider <c>Tereditor-Memory</c>, scripts/README.md): the process footprint and its
/// graphics share as macOS accounts them, their high-water marks since launch, Skia's GPU memory, Ghostty's render targets and
/// the terminal replay buffers. Only builds with EventSource support have them (the instrumented NativeAOT build, Debug and JIT
/// runs): the packaged and `native` builds publish with EventSource off, so <see cref="Start"/> returns at once and nothing is
/// sampled. Skia and Ghostty are read only while a listener is attached: each poll asks the UI thread to redraw a 1x1 probe in
/// every window, whose draw reads the Skia context on the render thread, so an unwatched app never wakes for them.
/// </summary>
[EventSource(Name = "Tereditor-Memory")]
internal sealed class MemoryCounters : EventSource
{
    private const double Mb = 1024 * 1024;

    private static MemoryCounters? log;
    private static long peakCommitted, sampledPeakFootprint, graphicsAtPeak, committedAtPeak;
    private static long skiaBudgeted, skiaLimit, skiaOwned, ghosttyViews, ghosttyVisible, ghosttyTargets;
    private static long maskedViews, maskedIcons, maskBytes, curtainOverlays;
    private static int probing;
    private DiagnosticCounter[]? counters;

    /// <summary>The local terminal host's replay and resume buffers in bytes; null when the terminals are remote.</summary>
    internal static Func<long>? TerminalReplayBytes;

    private MemoryCounters() { }

    internal static bool Enabled { get; } = AppContext.TryGetSwitch("System.Diagnostics.Tracing.EventSource.IsSupported", out var on) ? on : true;

    internal static void Start()
    {
        if (Enabled) log ??= new MemoryCounters();
    }

    /// <summary>Records high-water marks; called every few seconds from launch by the idle trim's timer (a pool thread).</summary>
    internal static void Sample(long committed)
    {
        if (log is null) return;
        if (committed > Volatile.Read(ref peakCommitted)) Volatile.Write(ref peakCommitted, committed);
        if (MacMemory.Read() is not { } mac || mac.Footprint <= Volatile.Read(ref sampledPeakFootprint)) return;
        // The category split at the largest footprint this sampling saw, so a run attached after the peak still learns its makeup.
        Volatile.Write(ref sampledPeakFootprint, mac.Footprint);
        Volatile.Write(ref graphicsAtPeak, mac.Graphics);
        Volatile.Write(ref committedAtPeak, committed);
    }

    protected override void OnEventCommand(EventCommandEventArgs command)
    {
        if (command.Command != EventCommand.Enable || counters is not null) return;
        static double Mega(long bytes) => bytes / Mb;
        PollingCounter Counter(string name, string display, Func<double> read) => new(name, this, read) { DisplayName = display, DisplayUnits = "MB" };
        counters =
        [
            Counter("footprint", "Physical footprint (macOS)", () => MacMemory.Read() is { } mac ? Mega(mac.Footprint) : double.NaN),
            Counter("footprint-peak", "Physical footprint peak since launch (macOS)", () => MacMemory.Read() is { } mac ? Mega(mac.FootprintPeak) : double.NaN),
            Counter("graphics", "Owned graphics memory (macOS)", () => MacMemory.Read() is { } mac ? Mega(mac.Graphics) : double.NaN),
            Counter("sampled-peak-footprint", "Largest footprint sampled every 5 s since launch", () => Mega(Volatile.Read(ref sampledPeakFootprint))),
            Counter("graphics-at-peak", "Owned graphics memory at that sample", () => Mega(Volatile.Read(ref graphicsAtPeak))),
            Counter("gc-committed-at-peak", "GC committed at that sample", () => Mega(Volatile.Read(ref committedAtPeak))),
            Counter("gc-committed", "GC committed now", () => Mega(GC.GetGCMemoryInfo().TotalCommittedBytes)),
            Counter("gc-committed-peak", "GC committed peak since launch (5 s samples)", () => Mega(Volatile.Read(ref peakCommitted))),
            Counter("skia-gpu-owned", "Skia GPU memory it owns (cache, layers, atlases)", () => { RequestProbe(); return Mega(Volatile.Read(ref skiaOwned)); }),
            Counter("skia-gpu-budgeted", "Skia GPU resource cache in use", () => Mega(Volatile.Read(ref skiaBudgeted))),
            Counter("skia-gpu-limit", "Skia GPU resource cache limit", () => Mega(Volatile.Read(ref skiaLimit))),
            Counter("skia-font-cache", "Skia glyph cache (CPU)", () => Mega(SKGraphics.GetFontCacheUsed())),
            Counter("skia-cpu-cache", "Skia resource cache (CPU)", () => Mega(SKGraphics.GetResourceCacheTotalBytesUsed())),
            Counter("skia-cpu-limit", "Skia resource cache limit (CPU)", () => Mega(SKGraphics.GetResourceCacheTotalByteLimit())),
            Counter("ghostty-targets", "Ghostty render targets, upper bound (3 shown, 1 hidden)", () => Mega(Volatile.Read(ref ghosttyTargets))),
            new PollingCounter("ghostty-views", this, () => Volatile.Read(ref ghosttyViews)) { DisplayName = "Ghostty texture views" },
            new PollingCounter("ghostty-visible", this, () => Volatile.Read(ref ghosttyVisible)) { DisplayName = "Ghostty texture views shown" },
            Counter("terminal-replay", "Terminal replay and resume buffers", () => TerminalReplayBytes is { } read ? Mega(read()) : double.NaN),
            Counter("mask-layers", "Opacity mask layers shown, upper bound (Skia scratch textures)", () => Mega(Volatile.Read(ref maskBytes))),
            new PollingCounter("masked-scroll-views", this, () => Volatile.Read(ref maskedViews)) { DisplayName = "Scroll views with a curtain mask shown" },
            new PollingCounter("curtain-overlays", this, () => Volatile.Read(ref curtainOverlays)) { DisplayName = "Scroll views with curtain overlays shown" },
            new PollingCounter("masked-icons", this, () => Volatile.Read(ref maskedIcons)) { DisplayName = "Masked icons shown" },
            Counter("skia-gpu-purged", "Skia GPU memory the last idle purge freed", () => Mega(SkiaGpuPurge.LastPurgedBytes)),
            new PollingCounter("skia-gpu-purges", this, () => SkiaGpuPurge.Count) { DisplayName = "Idle GPU purges since launch" },
        ];
    }

    // Called from the counters' timer thread: one probe at a time, all UI work posted.
    private static void RequestProbe()
    {
        if (Application.Current is null || Interlocked.Exchange(ref probing, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref probing, 0);
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            long views = 0, visible = 0, targets = 0;
            var masks = new MaskCount();
            foreach (var window in desktop.Windows)
            {
                if (window.IsVisible) CountMasks(window, ref masks);
                if (OverlayLayer.GetOverlayLayer(window) is { } overlay)
                {
                    if (overlay.Children.OfType<SkiaProbe>().FirstOrDefault() is not { } probe) overlay.Children.Add(probe = new SkiaProbe());
                    probe.InvalidateVisual();
                }
                if (OperatingSystem.IsMacOS()) CountGhostty(window, ref views, ref visible, ref targets);
            }
            Volatile.Write(ref ghosttyViews, views);
            Volatile.Write(ref ghosttyVisible, visible);
            Volatile.Write(ref ghosttyTargets, targets);
            Volatile.Write(ref maskedViews, masks.Views);
            Volatile.Write(ref maskedIcons, masks.Icons);
            Volatile.Write(ref maskBytes, masks.Bytes);
            Volatile.Write(ref curtainOverlays, masks.Overlays);
        }, DispatcherPriority.Background);
    }

    internal struct MaskCount
    {
        public long Views, Icons, Bytes, Overlays;
    }

    /// <summary>Counts the opacity masks a window shows and the scratch textures they take, as an upper bound: Skia gives each
    /// mask a layer of its bounds in device pixels for the frame, rounded up as <see cref="ScratchSize"/> does, and keeps it in
    /// its budgeted cache afterwards. Layers of the same size share a texture, so the real number is lower.</summary>
    internal static void CountMasks(Window window, ref MaskCount count, double? scale = null)
    {
        var factor = scale ?? window.RenderScaling;
        foreach (var visual in window.GetVisualDescendants())
        {
            if (!visual.IsEffectivelyVisible) continue;
            if (Tereditor.Plugins.UI.Kit.QuietScroll.IsOverlay(visual)) count.Overlays++;
            if (visual is not Visual { OpacityMask: not null } masked) continue;
            var size = masked.Bounds.Size;
            count.Bytes += (long)ScratchSize(size.Width * factor) * ScratchSize(size.Height * factor) * 4;
            if (masked is Avalonia.Controls.Presenters.ScrollContentPresenter) count.Views++;
            else count.Icons++;
        }
    }

    /// <summary>Skia's approximate-fit size for a scratch texture side (GrResourceProvider::MakeApprox): the next power of two up
    /// to 1024, then the next of 1.5 and 2 times a power of two; at least 16.</summary>
    internal static int ScratchSize(double pixels)
    {
        var value = Math.Max(16, (int)Math.Ceiling(pixels));
        var ceiling = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)value);
        if (ceiling == value || value <= 1024) return ceiling;
        var middle = ceiling / 2 + ceiling / 4;
        return value <= middle ? middle : ceiling;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static void CountGhostty(Window window, ref long views, ref long visible, ref long targets)
    {
        foreach (var view in window.GetVisualDescendants().OfType<GhosttyTextureView>())
        {
            var shown = view.IsEffectivelyVisible;
            views++;
            if (shown) visible++;
            targets += (long)view.TextureSize.Width * view.TextureSize.Height * 4 * (shown ? 3 : 1);
        }
    }

    private sealed class SkiaProbe : Control
    {
        public SkiaProbe()
        {
            Width = 1;
            Height = 1;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context) => context.Custom(new Operation());
    }

    // Runs on the render thread with the Skia context current.
    private sealed class Operation : ICustomDrawOperation
    {
        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (lease.GrContext is not { } gpu) return;
            gpu.GetResourceCacheUsage(out _, out var budgeted);
            using var dump = new Dump();
            gpu.DumpMemoryStatistics(dump);
            Volatile.Write(ref skiaBudgeted, budgeted);
            Volatile.Write(ref skiaLimit, gpu.GetResourceCacheLimit());
            Volatile.Write(ref skiaOwned, dump.Bytes);
        }
    }

    // Sums the size of every GPU resource the context owns, budgeted or not; textures it only wraps (window drawables,
    // Ghostty's IOSurfaces) are left out.
    private sealed class Dump() : SKTraceMemoryDump(detailedDump: false, dumpWrappedObjects: false)
    {
        public long Bytes;

        protected override void OnDumpNumericValue(string dumpName, string valueName, string units, ulong value)
        {
            if (valueName == "size" && units == "bytes") Bytes += (long)value;
        }
    }

    /// <summary>The kernel's accounting of this process, as <c>footprint</c> and <c>vmmap</c> report it.</summary>
    internal static class MacMemory
    {
        // task_info(TASK_VM_INFO): struct task_vm_info in osfmk/mach/task_info.h.
        private const int TaskVmInfo = 22;
        private const int PhysFootprintOffset = 144, FootprintPeakOffset = 168, GraphicsFootprintOffset = 272;
        private const int RequiredWords = (GraphicsFootprintOffset + 8) / 4;
        private const int BufferWords = 128;
        private static readonly uint task = OperatingSystem.IsMacOS() ? TaskSelf() : 0;

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "task_info")]
        private static extern unsafe int TaskInfo(uint task, int flavor, int* info, ref uint count);

        private static uint TaskSelf()
        {
            try
            {
                var library = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
                return NativeLibrary.TryGetExport(library, "mach_task_self_", out var self) ? (uint)Marshal.ReadInt32(self) : 0;
            }
            catch (DllNotFoundException) { return 0; }
        }

        internal static unsafe (long Footprint, long FootprintPeak, long Graphics)? Read()
        {
            if (task == 0) return null;
            var info = stackalloc int[BufferWords];
            var count = (uint)BufferWords;
            // An older kernel returns a shorter struct: no numbers rather than wrong ones.
            if (TaskInfo(task, TaskVmInfo, info, ref count) != 0 || count < RequiredWords) return null;
            var bytes = (byte*)info;
            return (*(long*)(bytes + PhysFootprintOffset), *(long*)(bytes + FootprintPeakOffset), *(long*)(bytes + GraphicsFootprintOffset));
        }
    }
}
#endif